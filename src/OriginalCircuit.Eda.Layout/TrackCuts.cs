using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout;

// Cuts stretches out of a net's straight tracks where they are too near something, and a little more on either side, so that there is room
// to turn off in good time. That goes on round a corner into the next track, but not past a pad, a via or a branch.
internal sealed class TrackCuts(LayoutBoard board, Func<CopperShape, bool> isThere, Func<CopperShape, bool> mayCut)
{
    private const double Step = 0.02 * LayoutBoard.Millimetre;
    private const double More = 1.5 * LayoutBoard.Millimetre;       // how much more on either side
    private const double Least = 0.1 * LayoutBoard.Millimetre;      // what is shorter is not left

    private readonly Dictionary<object, (CopperShape Shape, List<(double From, double To)> Out)> _cut = new(ReferenceEqualityComparer.Instance);

    public IEnumerable<object> Tracks => _cut.Keys;

    // Cuts a track where it clashes with these.
    public void Cut(CopperShape track, IReadOnlyList<(CopperShape Other, double Required)> clashes)
    {
        var (a, b) = track.Lines[0];
        var length = NetGraph.Length(a, b);
        var steps = Math.Max(1, (int)Math.Ceiling(length / Step));
        bool IsNear(int i)
        {
            var tip = Tip(track, Pt.Lerp(a, b, (double)i / steps));
            return clashes.Any(c => CopperShape.Gap(tip, c.Other, c.Required + 1).Gap < c.Required + 1);
        }
        Take(track, 0, 0);
        for (var i = 0; i <= steps; i++)
        {
            if (!IsNear(i)) continue;
            var first = i;
            while (i < steps && IsNear(i + 1)) i++;
            double from = length * first / steps, to = length * i / steps;
            Take(track, from, to);
            GoOn(track, from, false, More);
            GoOn(track, to, true, More);
        }
    }

    // How much was cut out.
    public double Length => _cut.Values.Sum(c => NetGraph.Length(c.Shape.Lines[0].A, c.Shape.Lines[0].B)) - Left().Sum(t => NetGraph.Length(t.From, t.To));

    // What is left of the tracks that were cut.
    public IEnumerable<(IPcbTrack Track, Pt From, Pt To)> Left()
    {
        foreach (var (shape, cuts) in _cut.Values)
        {
            var (a, b) = shape.Lines[0];
            var length = NetGraph.Length(a, b);
            var at = 0.0;
            foreach (var (from, to) in cuts.Where(c => c.To > c.From).OrderBy(c => c.From).Append((length, length)))
            {
                if (from - at >= Least) yield return ((IPcbTrack)shape.Source, Pt.Lerp(a, b, at / length), Pt.Lerp(a, b, from / length));
                at = Math.Max(at, to);
            }
        }
    }

    private void Take(CopperShape track, double from, double to)
    {
        if (!_cut.TryGetValue(track.Source, out var cut)) _cut[track.Source] = cut = (track, []);
        cut.Out.Add((from, to));
    }

    // Takes a length more of a track from a place on it towards one of its ends, and of the next track after it.
    private void GoOn(CopperShape track, double at, bool toEnd, double more)
    {
        while (true)
        {
            var (a, b) = track.Lines[0];
            var length = NetGraph.Length(a, b);
            var end = toEnd ? length : 0;
            var stop = toEnd ? Math.Min(length, at + more) : Math.Max(0, at - more);
            // A branch from somewhere along it stays joined.
            foreach (var o in Touching(track))
            {
                var place = Place(track, o);
                if (place > Least && place < length - Least && (toEnd ? place >= at && place < stop : place <= at && place > stop)) stop = place;
            }
            Take(track, Math.Min(at, stop), Math.Max(at, stop));
            more -= Math.Abs(stop - at);
            if (stop != end || more <= 0) return;

            var corner = toEnd ? b : a;
            var next = Touching(Tip(track, corner)).DistinctBy(o => o.Source, ReferenceEqualityComparer.Instance).ToList();
            if (next.Count != 1 || next[0] is not { Source: IPcbTrack on, Lines.Length: 1 } other || !mayCut(other) || on.Width != ((IPcbTrack)track.Source).Width || _cut.ContainsKey(on)) return;
            var (c, d) = other.Lines[0];
            if (Math.Min(NetGraph.Length(c, corner), NetGraph.Length(d, corner)) > 1) return;
            (track, toEnd) = (other, NetGraph.Length(c, corner) <= NetGraph.Length(d, corner));
            at = toEnd ? 0 : NetGraph.Length(c, d);
        }
    }

    // What else of the net there is on it.
    private List<CopperShape> Touching(CopperShape s) => board.Index.Near(s, s.Slack + 1).ToList()
        .Where(o => !ReferenceEquals(o.Source, s.Source) && !o.IsBareHole && isThere(o) && CopperShape.Gap(s, o, s.Slack + o.Slack + 1).Gap <= s.Slack + o.Slack + 1).ToList();

    // How far along a track another shape touches it.
    private static double Place(CopperShape track, CopperShape other)
    {
        var (a, b) = track.Lines[0];
        var at = CopperShape.Gap(track, other, track.Slack + other.Slack + 1).At;
        return NetGraph.Length(a, CopperShape.Closest(at, a, b));
    }

    private static CopperShape Tip(CopperShape track, Pt at) =>
        new CopperShape { Source = track.Source, Kind = track.Kind, Layer = track.Layer, Lines = [(at, at)], Radius = track.Radius, Slack = track.Slack }.Measure();
}
