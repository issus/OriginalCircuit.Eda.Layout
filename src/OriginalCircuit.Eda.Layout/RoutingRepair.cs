using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>How to repair a board's routing.</summary>
public sealed record RepairOptions
{
    /// <summary>
    /// Whether the two nets of a differential pair go together: where one has a track to come up, all the tracks of both do,
    /// so that they are routed again as a pair.
    /// </summary>
    public bool KeepPairsWhole { get; init; } = true;

    /// <summary>The tracks, arcs and vias that must stay, whatever they clash with; null for none.</summary>
    public Func<object, bool>? Keep { get; init; }
}

/// <summary>A clash that keeps routing from standing as it is.</summary>
/// <param name="First">One object.</param>
/// <param name="Second">The other.</param>
/// <param name="Layer">The layer's id.</param>
/// <param name="At">Where they come nearest.</param>
/// <param name="Gap">How near; zero where they touch.</param>
/// <param name="Required">The distance to keep.</param>
/// <param name="Remove">Which of the two the plan takes up; null when neither is routing it may.</param>
/// <param name="Description">The clash in words.</param>
public sealed record RepairClash(object First, object Second, int Layer, CoordPoint At, Coord Gap, Coord Required, object? Remove, string Description)
{
    /// <summary>The differential pair whose track is in the clash; null for none. Moving the other object may spare both its nets.</summary>
    public string? Pair { get; init; }
}

/// <summary>
/// What it takes to repair a board's routing after parts have moved. Nothing is changed until <see cref="Apply"/>; look at
/// <see cref="Clashes"/> first, as moving a part a little may be better than routing again.
/// </summary>
public sealed class RepairPlan
{
    private readonly IPcbDocument _board;

    internal RepairPlan(IPcbDocument board) => _board = board;

    /// <summary>What clashes, and what is to go for it.</summary>
    public IReadOnlyList<RepairClash> Clashes { get; internal init; } = [];

    /// <summary>The tracks, arcs and vias to take up: those that clash, the rest of their pairs, and what then leads nowhere.</summary>
    public IReadOnlyList<object> Remove { get; internal init; } = [];

    /// <summary>The differential pairs taken up whole, by name.</summary>
    public IReadOnlyList<string> Pairs { get; internal init; } = [];

    /// <summary>The tracks, arcs and vias that have lost their net, with the one the pads they join are on.</summary>
    public IReadOnlyList<(object Object, string Net)> Restore { get; internal init; } = [];

    /// <summary>The nets to route again.</summary>
    public IReadOnlyList<string> Nets { get; internal init; } = [];

    /// <summary>Carries the plan out on the board.</summary>
    public void Apply()
    {
        foreach (var (o, net) in Restore)
            switch (o)
            {
                case IPcbTrack t: t.NetName = net; break;
                case IPcbArc a: a.NetName = net; break;
                case IPcbVia v: v.NetName = net; break;
            }
        RoutingRepair.Take(_board, Remove);
    }
}

/// <summary>Finds which of a board's routing no longer fits it, as when parts have moved, and takes up no more than that.</summary>
public static class RoutingRepair
{
    /// <summary>Works out what to do.</summary>
    /// <param name="board">The board.</param>
    /// <param name="options">How; null for the defaults.</param>
    /// <returns>The plan. It changes nothing by itself.</returns>
    public static RepairPlan Plan(IPcbDocument board, RepairOptions? options = null)
    {
        options ??= new RepairOptions();
        var layout = new LayoutBoard(board, new BoardRules(board));
        bool IsRouting(CopperShape s) => s.Component is null && s.Zone is null && !s.IsBareHole && s.Source is IPcbTrack or IPcbArc or IPcbVia && options.Keep?.Invoke(s.Source) != true;

        var restored = LostNets(layout);
        string? NetOf(CopperShape s) => s.Net ?? restored.GetValueOrDefault(s.Source);
        var pairOf = new Dictionary<string, IPcbDifferentialPair>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in board.DifferentialPairs) pairOf[p.PositiveNetName] = pairOf[p.NegativeNetName] = p;

        // Poured copper makes way when it is poured again.
        var clashes = ClearanceCheck.Find(layout).Where(c => c.A.Zone is null && c.B.Zone is null)
            .Where(c => c.A.IsBareHole || c.B.IsBareHole || NetOf(c.A) is not { } one || !string.Equals(one, NetOf(c.B), StringComparison.OrdinalIgnoreCase)).ToList();

        // Routing against what cannot go has to; of two tracks the one that is in more clashes, then the shorter.
        var gone = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var c in clashes)
            if (IsRouting(c.A) != IsRouting(c.B)) gone.Add(IsRouting(c.A) ? c.A.Source : c.B.Source);
        while (true)
        {
            var open = clashes.Where(c => IsRouting(c.A) && IsRouting(c.B) && !gone.Contains(c.A.Source) && !gone.Contains(c.B.Source)).ToList();
            if (open.Count == 0) break;
            var worst = open.SelectMany(c => new[] { c.A, c.B }).GroupBy(s => s.Source, ReferenceEqualityComparer.Instance)
                .OrderBy(g => NetOf(g.First()) is { } n && pairOf.ContainsKey(n) ? 1 : 0).ThenByDescending(g => g.Count()).ThenBy(g => Size(g.First())).First();
            gone.Add(worst.Key!);
        }

        var nets = layout.Shapes.Where(s => gone.Contains(s.Source)).Select(NetOf).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pairs = options.KeepPairsWhole ? nets.Where(pairOf.ContainsKey).Select(n => pairOf[n]).Distinct().ToList() : [];
        foreach (var pair in pairs)
            foreach (var net in new[] { pair.PositiveNetName, pair.NegativeNetName })
            {
                nets.Add(net);
                foreach (var s in layout.ByNet[net].Where(IsRouting)) gone.Add(s.Source);
            }
        foreach (var net in nets) gone.UnionWith(Hanging(layout, net, IsRouting, gone));

        return new RepairPlan(board)
        {
            Clashes = clashes.Select(c =>
            {
                var remove = gone.Contains(c.A.Source) ? c.A : gone.Contains(c.B.Source) ? c.B : null;
                var pair = new[] { remove, c.A, c.B }.Where(s => s?.Source is not IPcbPad).Select(s => s is null ? null : NetOf(s)).Where(n => n is not null && pairOf.ContainsKey(n)).Select(n => pairOf[n!].Name).FirstOrDefault();
                var gap = Raw(Math.Max(c.Gap, 0));
                return new RepairClash(c.A.Source, c.B.Source, c.A.Layer, c.At.ToCoordPoint(), gap, Raw(c.Required), remove?.Source,
                    $"{LayoutBoard.Describe(c.A)} is {gap.ToMm():0.###} mm from {LayoutBoard.Describe(c.B)} on {layout.LayerName(c.A.Layer)}, not {Raw(c.Required).ToMm():0.###}"
                    + (remove is null ? "; neither is routing that can go" : "")) { Pair = pair };
            }).ToList(),
            Remove = gone.ToList(), Pairs = pairs.Select(p => p.Name).ToList(),
            Restore = restored.Where(r => !gone.Contains(r.Key)).Select(r => (r.Key, r.Value)).ToList(),
            Nets = nets.Order(StringComparer.OrdinalIgnoreCase).ToList(),
        };
        static Coord Raw(double v) => Coord.FromRaw((int)Math.Round(v));
    }

    /// <summary>
    /// Finds the routing that leads nowhere: tracks with an end that touches nothing of their net, what that leaves hanging in
    /// turn, and vias that join nothing. Poured copper counts as something to touch.
    /// </summary>
    /// <param name="board">The board.</param>
    /// <param name="nets">The nets to look at; null for all.</param>
    /// <returns>The tracks, arcs and vias.</returns>
    public static IReadOnlyList<object> FindDeadEnds(IPcbDocument board, IReadOnlyCollection<string>? nets = null)
        => FindDeadEnds(new LayoutBoard(board, new BoardRules(board)), nets);

    internal static IReadOnlyList<object> FindDeadEnds(LayoutBoard layout, IReadOnlyCollection<string>? nets = null)
    {
        return (nets ?? layout.ByNet.Select(n => n.Key).ToList())
            .SelectMany(n => Hanging(layout, n, s => s.Component is null && s.Zone is null && s.Source is IPcbTrack or IPcbArc or IPcbVia, new HashSet<object>(ReferenceEqualityComparer.Instance))).ToList();
    }

    /// <summary>
    /// Leads tracks that end on a via's copper, but beside its centre, on to the centre by a short piece. They are joined either way, but
    /// what moves the via later or measures the net goes by where tracks end.
    /// </summary>
    /// <param name="board">The board.</param>
    /// <param name="which">The tracks to look at; null for all.</param>
    /// <returns>The pieces added.</returns>
    public static IReadOnlyList<IPcbTrack> EndAtCentres(IPcbDocument board, Func<IPcbTrack, bool>? which = null)
    {
        ArgumentNullException.ThrowIfNull(board);
        var vias = board.Vias.Where(v => v.NetName is not null).ToLookup(v => v.NetName!, StringComparer.OrdinalIgnoreCase);
        var copper = board.Layers.Where(l => l.IsCopper).Select(l => l.Id).ToList();
        var ends = board.Tracks.Where(t => t.NetName is not null).SelectMany(t => new[] { (Track: t, At: t.Start), (Track: t, At: t.End) }).ToList();
        var there = ends.Select(e => (e.Track.Layer, e.At, Net: e.Track.NetName!.ToUpperInvariant())).ToHashSet();
        var lines = board.Tracks.Where(t => t.NetName is not null).ToLookup(t => (t.Layer, Net: t.NetName!.ToUpperInvariant()));
        ClearanceProbe? probe = null;
        var added = new List<IPcbTrack>();
        var done = new HashSet<(int, CoordPoint, string)>();
        foreach (var (track, at) in ends.Where(e => which?.Invoke(e.Track) != false))
        {
            var net = track.NetName!;
            double Off(IPcbVia v) => NetGraph.Length(Pt.Of(at), Pt.Of(v.Location));
            var level = copper.IndexOf(track.Layer);
            if (vias[net].Where(v => copper.IndexOf(v.StartLayer) <= level && level <= copper.IndexOf(v.EndLayer) && Off(v) < v.Diameter.ToRaw() / 2.0).MinBy(Off) is not { } via || at == via.Location) continue;
            var key = (track.Layer, net.ToUpperInvariant());
            // It may go there already, from here.
            if (there.Contains((track.Layer, via.Location, key.Item2)) && lines[key].Any(t => t.Start == at && t.End == via.Location || t.End == at && t.Start == via.Location)) continue;
            if (!done.Add((track.Layer, at, key.Item2))) continue;
            if (Off(via) + track.Width.ToRaw() / 2.0 > via.Diameter.ToRaw() / 2.0 && (probe ??= new ClearanceProbe(board)).Track(at, via.Location, track.Width, track.Layer, net).Count > 0) continue;
            added.Add(board.CreateTrack(at, via.Location, track.Width, track.Layer, net));
        }
        return added;
    }

    /// <summary>
    /// Takes away the routing that leads nowhere: what joins nothing goes, and a track that runs on past the last thing it joins is cut
    /// back to there. What is left joins all that was joined.
    /// </summary>
    /// <param name="board">The board, with its zones poured, as a track may end on one.</param>
    /// <param name="which">The tracks, arcs and vias it may be; null for all.</param>
    /// <param name="nets">The nets to look at; null for all.</param>
    /// <returns>What was taken off the board, and the shorter tracks in place of some of it.</returns>
    public static (IReadOnlyList<object> Taken, IReadOnlyList<IPcbTrack> Added) TakeDeadEnds(IPcbDocument board, Func<object, bool>? which = null, IReadOnlyCollection<string>? nets = null)
    {
        ArgumentNullException.ThrowIfNull(board);
        var taken = new List<object>();
        var added = new HashSet<IPcbTrack>(ReferenceEqualityComparer.Instance);
        for (var look = nets?.ToHashSet(StringComparer.OrdinalIgnoreCase); ;)
        {
            var layout = new LayoutBoard(board, new BoardRules(board));
            var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var net in layout.ByNet.Where(n => look?.Contains(n.Key) != false))
            {
                var index = new ShapeIndex(LayoutBoard.Millimetre);
                foreach (var s in net.Where(s => !s.IsBareHole)) index.Add(s);
                // Only what hangs as it is: when that has gone, what hangs then may be of use as far as somewhere on its way.
                var ends = Hanging(layout, net.Key, s => s.Component is null && s.Zone is null && s.Source is IPcbTrack or IPcbArc or IPcbVia && (which?.Invoke(s.Source) != false || s.Source is IPcbTrack t && added.Contains(t)),
                    new HashSet<object>(ReferenceEqualityComparer.Instance), once: true);
                foreach (var end in ends)
                {
                    var shapes = net.Where(s => ReferenceEquals(s.Source, end) && !s.IsBareHole).ToList();
                    var others = shapes.SelectMany(s => index.Near(s, s.Slack + 1).ToList().Where(o => !ReferenceEquals(o.Source, end) && Joins(s, o))).Distinct().ToList();
                    // It may be all that joins two others, though both at the same end of it.
                    var bridges = others.Any(o => !ReferenceEquals(o.Source, others[0].Source) && !Joins(o, others[0]));
                    if (end is IPcbTrack track && (Shorter(shapes[0], others, false) ?? (bridges ? Shorter(shapes[0], others, true) : null)) is var (from, to))
                        added.Add(board.CreateTrack(from, to, track.Width, track.Layer, track.NetName));
                    else if (bridges) continue;
                    Take(board, [end]);
                    if (end is not IPcbTrack own || !added.Remove(own)) taken.Add(end);
                    changed.Add(net.Key);
                }
            }
            if (changed.Count == 0) return (taken, added.ToList());
            look = changed;
        }

        static bool Joins(CopperShape a, CopperShape b) => a.Layer == b.Layer && CopperShape.Gap(a, b, a.Slack + b.Slack + 1).Gap <= a.Slack + b.Slack + 1;

        // A track from the first to the last place where it joins something; null when there are no two such places, or it goes no farther anyway.
        static (CoordPoint From, CoordPoint To)? Shorter(CopperShape shape, List<CopperShape> others, bool atOneEnd)
        {
            if (shape.Lines.Length != 1) return null;
            var (a, b) = shape.Lines[0];
            if (Last(b, a) is not { } first || Last(a, b) is not { } last) return null;
            var (from, to) = (first.ToCoordPoint(), last.ToCoordPoint());
            return from == to || from == a.ToCoordPoint() && to == b.ToCoordPoint() ? null : (from, to);

            CopperShape Tip(Pt p) => new CopperShape { Source = shape.Source, Kind = shape.Kind, Layer = shape.Layer, Lines = [(p, p)], Radius = shape.Radius, Slack = shape.Slack }.Measure();

            // The place nearest to an end of it where it joins something: the end itself if there is something there.
            Pt? Last(Pt other, Pt tip)
            {
                var (here, there) = (Tip(tip), Tip(other));
                if (others.Any(o => Joins(here, o))) return tip;
                // What it joins at its other end is no second joint, though the track may lie on that for a while.
                return others.Where(o => atOneEnd || !Joins(there, o)).SelectMany(Places).Cast<Pt?>().MinBy(p => NetGraph.Length(p!.Value, tip));

                IEnumerable<Pt> Places(CopperShape o)
                {
                    foreach (var (c, d) in o.Lines)
                        foreach (var p in new[] { CopperShape.Closest(c, other, tip), CopperShape.Closest(d, other, tip), CopperShape.SegmentDistance(other, tip, c, d).A })
                            if (Joins(Tip(p), o)) yield return p;
                    if (o.Areas.Length == 0) yield break;
                    var steps = Math.Max(1, (int)(NetGraph.Length(tip, other) / (0.05 * LayoutBoard.Millimetre)));
                    for (var i = 1; i <= steps; i++)
                        if (Pt.Lerp(tip, other, (double)i / steps) is var p && Joins(Tip(p), o)) { yield return p; break; }
                }
            }
        }
    }

    /// <summary>Takes tracks, arcs and vias off a board.</summary>
    /// <param name="board">The board.</param>
    /// <param name="objects">The objects.</param>
    public static void Take(IPcbDocument board, IEnumerable<object> objects)
    {
        foreach (var o in objects)
            _ = o switch { IPcbTrack t => board.RemoveTrack(t), IPcbArc a => board.RemoveArc(a), IPcbVia v => board.RemoveVia(v), _ => false };
    }

    private static double Size(CopperShape s) => Math.Max(s.MaxX - s.MinX, s.MaxY - s.MinY);

    // What of a net leads nowhere once some of it is gone.
    internal static List<object> Hanging(LayoutBoard layout, string net, Func<CopperShape, bool> mayGo, IReadOnlySet<object> gone, bool once = false)
    {
        var left = layout.ByNet[net].Where(s => !s.IsBareHole && !gone.Contains(s.Source)).ToList();
        if (!left.Any(mayGo)) return [];
        var index = new ShapeIndex(LayoutBoard.Millimetre);
        foreach (var s in left) index.Add(s);
        var bySource = left.GroupBy(s => s.Source, ReferenceEqualityComparer.Instance).ToDictionary(g => g.Key!, g => g.ToList(), ReferenceEqualityComparer.Instance);
        var onPlane = layout.Planes.Values.Any(p => string.Equals(p, net, StringComparison.OrdinalIgnoreCase));

        List<CopperShape> TouchedAt(CopperShape s, Pt at)
        {
            var tip = new CopperShape { Source = s.Source, Kind = s.Kind, Layer = s.Layer, Lines = [(at, at)], Radius = s.Radius }.Measure();
            return index.Near(tip, s.Slack + 1).ToList().Where(o => !ReferenceEquals(o.Source, s.Source) && CopperShape.Gap(tip, o, s.Slack + o.Slack + 1).Gap <= s.Slack + o.Slack + 1).ToList();
        }
        bool Hangs(List<CopperShape> shapes)
        {
            if (shapes[0].Source is IPcbVia)
                return !onPlane && shapes.Count(s => TouchedAt(s, s.Lines[0].A).Count > 0) < 2;
            // The ends of a track, or of the lines an arc is made of.
            var s = shapes[0];
            return s.Lines.Length > 0 && (TouchedAt(s, s.Lines[0].A).Count == 0 || TouchedAt(s, s.Lines[^1].B).Count == 0);
        }

        var found = new List<object>();
        var queue = new Queue<object>(bySource.Where(s => mayGo(s.Value[0])).Select(s => s.Key));
        var waiting = new HashSet<object>(queue, ReferenceEqualityComparer.Instance);
        while (queue.TryDequeue(out var o))
        {
            waiting.Remove(o);
            if (!bySource.TryGetValue(o, out var shapes) || !Hangs(shapes)) continue;
            found.Add(o);
            if (once) continue;
            bySource.Remove(o);
            foreach (var s in shapes) index.Remove(s);
            foreach (var s in shapes)
                foreach (var next in index.Near(s, 2).ToList())
                    if (mayGo(next) && waiting.Add(next.Source)) queue.Enqueue(next.Source);
        }
        return found;
    }

    // The net of each track, arc and via that has none, from the pads the copper it is joined to reaches, where those agree.
    private static Dictionary<object, string> LostNets(LayoutBoard layout)
    {
        var lost = layout.Shapes.Where(s => s.Net is null && s.Component is null && s.Zone is null && !s.IsBareHole && s.Source is IPcbTrack or IPcbArc or IPcbVia).ToList();
        var result = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
        var bySource = lost.GroupBy(s => s.Source, ReferenceEqualityComparer.Instance).ToDictionary(g => g.Key!, g => g.ToList(), ReferenceEqualityComparer.Instance);
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var start in bySource.Keys)
        {
            if (!seen.Add(start)) continue;
            var group = new List<object> { start };
            var nets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < group.Count; i++)
                foreach (var s in bySource[group[i]])
                    foreach (var other in layout.Index.Near(s, s.Slack + 1).ToList())
                    {
                        if (ReferenceEquals(other.Source, s.Source) || CopperShape.Gap(s, other, s.Slack + other.Slack + 1).Gap > s.Slack + other.Slack + 1) continue;
                        if (other.Net is null) { if (bySource.ContainsKey(other.Source) && seen.Add(other.Source)) group.Add(other.Source); }
                        else if (other.Zone is null) nets.Add(other.Net);
                    }
            if (nets.Count == 1) foreach (var o in group) result[o] = nets.First();
        }
        return result;
    }
}
