using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>A corner of a net's tracks, and what became of it.</summary>
/// <param name="NetName">The net.</param>
/// <param name="Location">Where the two tracks met.</param>
/// <param name="Layer">The layer's id.</param>
/// <param name="Radius">The radius of the arc there now, along its middle; null where the corner stays.</param>
/// <param name="Reason">Why the arc is smaller than asked for, or there is none; null when it is as asked.</param>
public sealed record RoundedCorner(string NetName, CoordPoint Location, int Layer, Coord? Radius, string? Reason);

/// <summary>Corners made into arcs. Nothing changes on the board until <see cref="Apply"/>.</summary>
/// <param name="Corners">Every corner found.</param>
/// <param name="Removed">The tracks to take off the board.</param>
/// <param name="Tracks">The tracks to put in their place, shortened to where the arcs start.</param>
/// <param name="Arcs">The arcs.</param>
public sealed record RoundingResult(IReadOnlyList<RoundedCorner> Corners, IReadOnlyList<IPcbTrack> Removed, IReadOnlyList<RoutedTrack> Tracks, IReadOnlyList<RoutedArc> Arcs)
{
    /// <summary>Puts the arcs on the board. Zones are to be poured again after it.</summary>
    /// <param name="board">The board.</param>
    public void Apply(IPcbDocument board)
    {
        foreach (var t in Removed) board.RemoveTrack(t);
        foreach (var t in Tracks) board.CreateTrack(t.Start, t.End, t.Width, t.Layer, t.NetName);
        foreach (var a in Arcs) board.CreateArc(a.Center, a.Radius, a.StartAngle, a.EndAngle, a.Width, a.Layer, a.NetName);
    }
}

/// <summary>
/// Makes the corners of tracks into arcs, for signals so fast that a corner's extra copper shows. An arc of three times the
/// track's width or more is to such a signal as good as a straight line.
/// </summary>
public static class CornerRounding
{
    /// <summary>Rounds the corners where two tracks of one width meet and nothing else does.</summary>
    /// <param name="board">The board.</param>
    /// <param name="nets">The nets.</param>
    /// <param name="radius">The radius along the middle of the track; null for three times its width. Where there is no room for it the arc is smaller, down to the track's width.</param>
    /// <param name="keep">Tracks to leave alone; null for none.</param>
    /// <returns>The arcs, and what became of every corner.</returns>
    public static RoundingResult Plan(IPcbDocument board, IReadOnlyCollection<string> nets, Coord? radius = null, Func<IPcbTrack, bool>? keep = null)
    {
        if (radius is { } asked && asked <= Coord.Zero) throw new ArgumentException("The radius has to be more than nothing.", nameof(radius));
        var names = nets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var probe = new ClearanceProbe(board);
        var corners = new List<RoundedCorner>();
        var arcs = new List<RoutedArc>();
        // How much each track loses at either end.
        var cut = new Dictionary<IPcbTrack, (double Start, double End)>(ReferenceEqualityComparer.Instance);

        foreach (var group in board.Tracks.Where(t => t.NetName is { } n && names.Contains(n) && t.Start != t.End).GroupBy(t => (Net: t.NetName!.ToUpperInvariant(), t.Layer)).OrderBy(g => g.Key.Net, StringComparer.Ordinal).ThenBy(g => g.Key.Layer))
        {
            var ends = group.SelectMany(t => new[] { (At: t.Start, Track: t), (At: t.End, Track: t) }).GroupBy(e => e.At).ToDictionary(g => g.Key, g => g.Select(e => e.Track).ToList());
            var found = ends.Where(e => IsCorner(e.Key, e.Value)).Select(e => e.Key).ToHashSet();
            foreach (var at in found.OrderBy(p => p.X.ToRaw()).ThenBy(p => p.Y.ToRaw()))
            {
                var (one, two) = (ends[at][0], ends[at][1]);
                Pt p = Pt.Of(at), a = Pt.Of(Other(one, at)), b = Pt.Of(Other(two, at)), u = Unit(a - p), v = Unit(b - p);
                double width = one.Width.ToRaw(), wanted = radius?.ToRaw() ?? 3 * width;
                // Half the angle between the two: the arc starts r / tan of it from the corner.
                var half = Math.Acos(Math.Clamp(u.X * v.X + u.Y * v.Y, -1, 1)) / 2;
                double Share(IPcbTrack t, Pt from, Pt to) => NetGraph.Length(from, to) / (found.Contains(Other(t, at)) ? 2 : 1);
                var most = Math.Min(Share(one, p, a), Share(two, p, b)) * Math.Tan(half);
                var (r, why) = most < wanted - 1 ? (most, "The tracks are too short for more.") : (wanted, null);
                string? hit = null;
                while (r >= width - 1)
                {
                    hit = Hit(p, u, v, half, r, one);
                    if (hit is null) break;
                    (r, why) = (r * 0.8, hit);
                }
                if (r < width - 1)
                {
                    corners.Add(new RoundedCorner(one.NetName!, at, one.Layer, null, hit ?? "The tracks are too short for an arc as wide as the track."));
                    continue;
                }
                var back = r / Math.Tan(half);
                Cut(one, at, back);
                Cut(two, at, back);
                var (centre, start, end) = Arc(p, u, v, half, r);
                arcs.Add(new RoutedArc(one.NetName!, one.Layer, centre.ToCoordPoint(), Whole(r), start, end, one.Width));
                corners.Add(new RoundedCorner(one.NetName!, at, one.Layer, Whole(r), why));
            }
        }

        var tracks = new List<RoutedTrack>();
        foreach (var (t, (atStart, atEnd)) in cut)
        {
            Pt a = Pt.Of(t.Start), b = Pt.Of(t.End), along = Unit(b - a);
            if (NetGraph.Length(a, b) - atStart - atEnd > 2) tracks.Add(new RoutedTrack(t.NetName!, t.Layer, (a + along * atStart).ToCoordPoint(), (b - along * atEnd).ToCoordPoint(), t.Width));
        }
        return new RoundingResult(corners, cut.Keys.ToList(), tracks, arcs);

        bool IsCorner(CoordPoint at, List<IPcbTrack> tracks)
        {
            if (tracks.Count != 2 || tracks[0].Width != tracks[1].Width || tracks.Any(t => keep?.Invoke(t) == true)) return false;
            Pt p = Pt.Of(at), u = Unit(Pt.Of(Other(tracks[0], at)) - p), v = Unit(Pt.Of(Other(tracks[1], at)) - p);
            var cosine = u.X * v.X + u.Y * v.Y;
            if (cosine is < -0.9999 or > 0.9999) return false;       // straight on, or straight back
            // Not where they meet anything else of the net: a pad, a via, an arc or another track passing.
            var dot = new CopperShape { Source = tracks, Kind = PcbScopeTest.Track, Layer = tracks[0].Layer, Net = tracks[0].NetName, Lines = [(p, p)], Radius = 1 }.Measure();
            return !probe.Board.Index.Near(dot, 1).Any(s => s.Zone is null && s.Kind != PcbScopeTest.Zone && !ReferenceEquals(s.Source, tracks[0]) && !ReferenceEquals(s.Source, tracks[1])
                && string.Equals(s.Net, tracks[0].NetName, StringComparison.OrdinalIgnoreCase) && CopperShape.Gap(dot, s, 1).Gap <= 0);
        }

        void Cut(IPcbTrack t, CoordPoint at, double much)
        {
            var (s, e) = cut.GetValueOrDefault(t);
            cut[t] = t.Start == at ? (much, e) : (s, much);
        }

        // What the arc would be too near, in words.
        string? Hit(Pt p, Pt u, Pt v, double half, double r, IPcbTrack like)
        {
            var (centre, start, end) = Arc(p, u, v, half, r);
            var steps = Math.Max(2, (int)Math.Ceiling((end - start) / 10));
            Pt On(int i) => centre + new Pt(r, 0).Rotate(start + (end - start) * i / steps);
            for (var i = 0; i < steps; i++)
                if (probe.Track(On(i).ToCoordPoint(), On(i + 1).ToCoordPoint(), like.Width, like.Layer, like.NetName) is { Count: > 0 } hits)
                    return $"More would be {hits[0].Gap.ToMm():0.###} mm from {hits[0].Description}, not {hits[0].Required.ToMm():0.###}.";
            return null;
        }
    }

    private static CoordPoint Other(IPcbTrack t, CoordPoint at) => t.Start == at ? t.End : t.Start;

    private static Pt Unit(Pt d) => d * (1 / Math.Sqrt(d.X * d.X + d.Y * d.Y));

    private static Coord Whole(double raw) => Coord.FromRaw(checked((int)Math.Round(raw)));

    // The arc that touches both arms of a corner: its centre, and its angles anticlockwise, the second the greater.
    private static (Pt Centre, double Start, double End) Arc(Pt p, Pt u, Pt v, double half, double r)
    {
        var centre = p + Unit(u + v) * (r / Math.Sin(half));
        var back = r / Math.Tan(half);
        static double Angle(Pt d) => (Math.Atan2(d.Y, d.X) * 180 / Math.PI + 360) % 360;
        double one = Angle(p + u * back - centre), two = Angle(p + v * back - centre);
        var sweep = (two - one + 360) % 360;
        return sweep <= 180 ? (centre, one, one + sweep) : (centre, two, two + 360 - sweep);
    }
}
