using System.Globalization;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What is wrong at a place on a board.</summary>
public enum ProblemKind
{
    /// <summary>Copper of two nets touches.</summary>
    Short,

    /// <summary>A net is in pieces.</summary>
    Unrouted,

    /// <summary>Copper of two nets is too near.</summary>
    Clearance,

    /// <summary>A track is too narrow or too wide.</summary>
    Width,

    /// <summary>A track is on a layer its net may not be routed on.</summary>
    RoutingLayer,

    /// <summary>A via is too small or too large.</summary>
    ViaSize,

    /// <summary>A hole is too small or too large.</summary>
    HoleSize,

    /// <summary>There is too little copper round a hole.</summary>
    AnnularRing,

    /// <summary>Two holes are too near.</summary>
    HoleToHole,

    /// <summary>Copper is too near the board's edge.</summary>
    EdgeClearance,

    /// <summary>A net is too short or too long.</summary>
    Length,

    /// <summary>Nets or pairs that should match differ.</summary>
    MatchedLength,

    /// <summary>The two tracks of a pair are too near each other, or apart for too long.</summary>
    Pair,

    /// <summary>A pad is on a branch of a net whose pads are to be joined one after another.</summary>
    Topology,

    /// <summary>A track has no whole copper beneath or above it where a rule asks for it.</summary>
    ReturnPath,

    /// <summary>A net's copper carries less than the current asked for.</summary>
    Current,

    /// <summary>A part cannot be where it is.</summary>
    Placement,

    /// <summary>A track or via leads nowhere.</summary>
    DeadEnd,

    /// <summary>A track ends on a via beside its centre, where some programs stop measuring the net.</summary>
    OffCentre,

    /// <summary>A pour is in more than one piece.</summary>
    SplitZone,

    /// <summary>A zone has no copper poured.</summary>
    UnpouredZone,
}

/// <summary>Something wrong with a board.</summary>
/// <param name="Kind">What.</param>
/// <param name="Subject">What it is about, by name: the same problem has the same subject before and after an edit.</param>
/// <param name="Message">The problem in words.</param>
/// <param name="At">Where; null when it is not at one place.</param>
public sealed record BoardProblem(ProblemKind Kind, string Subject, string Message, CoordPoint? At = null)
{
    /// <summary>Whether a rule is broken or a net is open. The others may be meant.</summary>
    public bool IsError => Kind < ProblemKind.Placement;
}

/// <summary>What a net was like when the board was measured.</summary>
/// <param name="Net">The net.</param>
/// <param name="Length">Its length, as <see cref="NetLength.Length"/>.</param>
/// <param name="Delay">Its delay in picoseconds, vias left out.</param>
/// <param name="Vias">How many vias it has.</param>
/// <param name="Copper">Its tracks, arcs and vias, one text each.</param>
public sealed record NetState(string Net, Coord Length, double Delay, int Vias, IReadOnlyList<string> Copper);

/// <summary>Nets, pairs or signal paths that a rule wants alike, as they were when the board was measured.</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Limit">The most they may differ by: millimetres, or picoseconds.</param>
/// <param name="IsDelay">Whether it is delay that must match.</param>
/// <param name="Members">The length or delay of each.</param>
public sealed record MatchedGroup(string Rule, double Limit, bool IsDelay, IReadOnlyDictionary<string, double> Members)
{
    /// <summary>How much the shortest is short of the longest.</summary>
    public double Spread => Members.Count == 0 ? 0 : Members.Values.Max() - Members.Values.Min();
}

/// <summary>A via that is not part of a component, and the sides of the board on which solder mask covers it.</summary>
/// <param name="Net">Its net; null for none.</param>
/// <param name="At">Its centre.</param>
/// <param name="Top">Whether it is covered on the top.</param>
/// <param name="Bottom">Whether it is covered on the bottom.</param>
public sealed record ViaCover(string? Net, CoordPoint At, bool Top, bool Bottom)
{
    internal string InWords => (Top, Bottom) switch { (true, true) => "covered with solder mask", (false, false) => "open on both sides", (true, false) => "covered on the top only", _ => "covered on the bottom only" };
}

/// <summary>What to measure of a board.</summary>
public sealed record ReportOptions
{
    /// <summary>The currents to check, in amperes, by net.</summary>
    public IReadOnlyDictionary<string, double> Currents { get; init; } = new Dictionary<string, double>();

    /// <summary>
    /// What flows on supplies and what each part draws of it, by net: <see cref="PowerTree.On"/> gives it from the schematics. Each
    /// branch is checked for what is behind it, and not, as with <see cref="Currents"/>, for all of the net's.
    /// </summary>
    public IReadOnlyDictionary<string, NetCurrents> Supplies { get; init; } = new Dictionary<string, NetCurrents>();

    /// <summary>What is wrong with <see cref="Currents"/> on a board: a net that no part there is on, or no current at all.</summary>
    /// <param name="board">The board.</param>
    /// <returns>It in words; null when they can be checked.</returns>
    public string? WrongCurrent(IPcbDocument board)
    {
        foreach (var (net, amperes) in Currents)
        {
            if (amperes is not > 0) return $"A current is to be more than nothing, and that of {net} is {amperes.ToString(System.Globalization.CultureInfo.InvariantCulture)} A";
            if (!board.Components.Any(c => c.Pads.Any(p => string.Equals(p.NetName, net, StringComparison.OrdinalIgnoreCase)))) return $"No part has a pad on {net}, so its current cannot be checked";
        }
        return null;
    }
}

/// <summary>
/// Everything the checks find on a board, and enough of its nets, parts and zones to say afterwards what has changed. It holds
/// nothing of the board itself, so the board can go on to be edited.
/// </summary>
public sealed class BoardReport
{
    private static readonly CultureInfo Plain = CultureInfo.InvariantCulture;

    private BoardReport()
    {
    }

    /// <summary>What is wrong, the errors first.</summary>
    public IReadOnlyList<BoardProblem> Problems { get; private init; } = [];

    /// <summary>The nets, by name.</summary>
    public IReadOnlyDictionary<string, NetState> Nets { get; private init; } = new Dictionary<string, NetState>();

    /// <summary>The vias, but for those of components.</summary>
    public IReadOnlyList<ViaCover> Vias { get; private init; } = [];

    /// <summary>The groups the matched length rules make.</summary>
    public IReadOnlyList<MatchedGroup> Matched { get; private init; } = [];

    /// <summary>Where each part stands, by designator.</summary>
    public IReadOnlyDictionary<string, PartPose> Parts { get; private init; } = new Dictionary<string, PartPose>();

    /// <summary>The poured copper of each zone in square millimetres, by its name, net and layer.</summary>
    public IReadOnlyDictionary<string, double> Zones { get; private init; } = new Dictionary<string, double>();

    /// <summary>The design rules, by name, each in words.</summary>
    public IReadOnlyDictionary<string, string> Rules { get; private init; } = new Dictionary<string, string>();

    /// <summary>What the board's rules ask that these checks do not look at: kinds of rule, and rules whose scope is not understood.</summary>
    public IReadOnlyList<string> NotChecked { get; private init; } = [];

    // The copper layers' names, from the top down.
    internal IReadOnlyList<string> LayerNames { get; private init; } = [];

    /// <summary>The point its own program shows coordinates from; those in texts count from it.</summary>
    public CoordPoint Origin { get; private init; }

    /// <summary>How many problems there are of a kind.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The number.</returns>
    public int Count(ProblemKind kind) => Problems.Count(p => p.Kind == kind);

    /// <summary>How many of the problems are errors.</summary>
    public int Errors => Problems.Count(p => p.IsError);

    /// <summary>Checks and measures a board.</summary>
    /// <param name="board">The board.</param>
    /// <param name="options">What to measure; null for the defaults.</param>
    /// <returns>The report.</returns>
    public static BoardReport Of(IPcbDocument board, ReportOptions? options = null)
    {
        options ??= new ReportOptions();
        var rules = new BoardRules(board);
        var layout = new LayoutBoard(board, rules);
        var problems = new List<BoardProblem>();
        string Layer(int id) => layout.LayerName(id);
        // In subjects a layer goes by its place among the copper: it is the same one under another name.
        string On(int id) => PlaceOf(id, layout);
        static string F(double v) => v.ToString("0.###", Plain);
        static string Short(double gap, double required) => F(gap / LayoutBoard.Millimetre) is var g && g != F(required / LayoutBoard.Millimetre) ? g : (gap / LayoutBoard.Millimetre).ToString("0.######", Plain);   // one a hair too small has to look it

        foreach (var (a, b, gap, at, required) in ClearanceCheck.Find(layout))
        {
            var (one, two) = (LayoutBoard.Describe(a), LayoutBoard.Describe(b));
            if (string.CompareOrdinal(one, two) > 0) (one, two) = (two, one);
            problems.Add(gap <= 0
                ? new BoardProblem(ProblemKind.Short, $"{one} / {two} / {On(a.Layer)}", $"{one} and {two} touch on {Layer(a.Layer)}", at.ToCoordPoint())
                : new BoardProblem(ProblemKind.Clearance, $"{one} / {two} / {On(a.Layer)}", $"{one} and {two} are {Short(gap, required)} mm apart on {Layer(a.Layer)}, not {F(required / LayoutBoard.Millimetre)}{(rules.ClearanceRule(a, b) is { } rule ? $" ({rule})" : "")}", at.ToCoordPoint()));
        }
        foreach (var m in Ratsnest.Find(layout))
            problems.Add(new BoardProblem(ProblemKind.Unrouted, m.NetName, m.Length.ToMm() < 0.001 ? $"{m.NetName} is open between copper that lies over each other on different layers" : $"{m.NetName} is open over {F(m.Length.ToMm())} mm, to {Place(m.To, board.Origin)}", m.From));
        foreach (var f in RuleCheck.Run(layout))
            problems.Add(new BoardProblem(Enum.Parse<ProblemKind>(f.Kind.ToString()), $"{f.Net} {(f.Layer is { } l ? On(l) : "")} {(f.Object is IPcbPad p ? p.Designator : "")}".Trim(), f.Message, f.At));

        var lengths = new BoardLengths(board);
        foreach (var f in lengths.Check())
            problems.Add(new BoardProblem(f.Kind switch
            {
                LengthFindingKind.TooShort or LengthFindingKind.TooLong => ProblemKind.Length,
                LengthFindingKind.PairGap or LengthFindingKind.Uncoupled => ProblemKind.Pair,
                _ => ProblemKind.MatchedLength,
            }, $"{f.Subjects[0]} {f.Kind}", f.Kind == LengthFindingKind.PairGap ? $"The tracks of {f.Subjects[0]} are {F(f.Actual)} mm apart, under {F(f.Limit)} mm ({f.Rule})" : f.Message, f.At));
        foreach (var (net, current) in options.Currents)
            foreach (var path in CurrentCheck.Run(board, net, current).Where(c => !c.IsEnough))
                problems.Add(new BoardProblem(ProblemKind.Current, $"{path.Net} {path.From} {path.To}", $"{path.Net} carries {F(Math.Round(path.Capacity, 2))} A from {path.From} to {path.To}, not {F(current)}"
                    + (path.Limits.Count > 0 ? $": {path.Limits[0].Description}" : ""), path.Limits.Count > 0 ? path.Limits[0].At : null));

        foreach (var supply in options.Supplies.Values.Where(s => !options.Currents.ContainsKey(s.Net)))
            foreach (var neck in CurrentCheck.Supply(layout, supply, new CurrentOptions()))
                problems.Add(new BoardProblem(ProblemKind.Current, $"{neck.Net} {string.Join(' ', neck.From)} {string.Join(' ', neck.Parts)}",
                    $"{neck.Net} is to bring {F(Math.Round(neck.Needed, 2))} A from {string.Join(", ", neck.From)} to {string.Join(", ", neck.Parts.Take(5))}{(neck.Parts.Count > 5 ? $" and {neck.Parts.Count - 5} more" : "")}, and {F(Math.Round(neck.Capacity, 2))} A go through"
                    + (neck.Limits.Count > 0 ? $" {neck.Limits[0].Description}{(neck.Limits.Count > 1 ? $" and {neck.Limits.Count - 1} more beside" : "")}" : ""), neck.Limits.Count > 0 ? neck.Limits[0].At : null));

        // A pad too near copper is among the clearances already.
        foreach (var f in new BoardPlacement(board).Check().Where(f => f.Kind is not (PlacementFindingKind.PadsTooNear or PlacementFindingKind.OnCopper or PlacementFindingKind.HolesTooNear or PlacementFindingKind.NearEdge)))
            problems.Add(new BoardProblem(ProblemKind.Placement, $"{f.Kind} {f.Component?.Designator} {(f.Other as IPcbComponent)?.Designator}".Trim(), f.Message, f.At));
        foreach (var o in RoutingRepair.FindDeadEnds(layout))
        {
            var (net, at, what, layer) = o switch
            {
                IPcbTrack t => (t.NetName, t.Start, "track", (int?)t.Layer), IPcbArc a => (a.NetName, a.Center, "arc", a.Layer),
                IPcbVia v => (v.NetName, v.Location, "via", null), _ => (null, default, "copper", null),
            };
            problems.Add(new BoardProblem(ProblemKind.DeadEnd, $"{net} {what}{(layer is { } on ? " " + On(on) : "")}", $"A {what}{(layer is { } l ? " on " + Layer(l) : "")} ({net ?? "no net"}) leads nowhere", at));
        }
        foreach (var (via, ends, off) in OffCentre(board))
            problems.Add(new BoardProblem(ProblemKind.OffCentre, $"{via.NetName}", $"{(ends == 1 ? "A track" : $"{ends} tracks")} of {via.NetName ?? "no net"} end{(ends == 1 ? "s" : "")} {(ends == 1 ? "" : "up to ")}{F(off / LayoutBoard.Millimetre)} mm beside the centre of a via", via.Location));
        foreach (var z in ZoneCheck.FindSplits(board))
            problems.Add(new BoardProblem(ProblemKind.SplitZone, $"{z.Zone.Name} {z.Zone.NetName} {On(z.Layer)}", z.Description, z.Pieces.Count > 1 ? z.Pieces[1].At : null));

        var zones = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var poured = layout.Shapes.Where(s => s.Zone is not null).GroupBy(s => (object)s.Zone!, ReferenceEqualityComparer.Instance).ToDictionary(g => g.Key!, g => g.ToList(), ReferenceEqualityComparer.Instance);
        foreach (var z in board.Zones)
            foreach (var layer in z.Layers)
            {
                var name = $"{z.Name ?? "zone"} ({z.NetName ?? "no net"}) on {Layer(layer)}";
                var area = poured.GetValueOrDefault(z)?.Where(s => s.Layer == layer).SelectMany(s => s.Areas).Sum(ZoneCheck.Size) ?? 0;
                zones[name] = zones.GetValueOrDefault(name) + area;
                if (area == 0) problems.Add(new BoardProblem(ProblemKind.UnpouredZone, $"{z.Name ?? "zone"} {z.NetName} {On(layer)}", $"{name} has no copper poured", z.Outline.Count > 0 ? z.Outline[0].Start : null));
            }

        var copper = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var vias = new List<ViaCover>();
        void Has(string? net, string what) => (copper.TryGetValue(net ?? "", out var list) ? list : copper[net ?? ""] = []).Add(what);
        foreach (var o in layout.Shapes.Where(s => s.Component is null && s.Zone is null).Select(s => s.Source).Distinct(ReferenceEqualityComparer.Instance))   // what belongs to parts moves with them
            switch (o)
            {
                case IPcbTrack t: Has(t.NetName, Text(t, layout)); break;
                case IPcbArc a: Has(a.NetName, Text(a, layout)); break;
                case IPcbVia v:
                    Has(v.NetName, Text(v, layout));
                    vias.Add(new ViaCover(v.NetName, v.Location, v.IsTentedTop, v.IsTentedBottom));
                    break;
            }
        var nets = board.Nets.Select(n => n.Name).Concat(copper.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(n => n, n =>
        {
            var (length, delay, count) = n.Length == 0 ? (Coord.Zero, 0, 0) : lengths.Net(n) is var l ? (l.Length, l.Delay, l.Vias) : default;
            return new NetState(n, length, delay, count, (IReadOnlyList<string>?)copper.GetValueOrDefault(n) ?? []);
        }, StringComparer.OrdinalIgnoreCase);

        var placement = new Dictionary<string, PartPose>(StringComparer.OrdinalIgnoreCase);
        var bottom = layout.Copper.Count > 0 ? layout.Copper[^1].Id : 0;
        foreach (var c in board.Components) if (c.Designator is { Length: > 0 } d) placement.TryAdd(d, new PartPose(c.Location, c.Rotation, c.Layer == bottom ? PcbSide.Bottom : PcbSide.Top));

        return new BoardReport
        {
            Problems = problems.OrderBy(p => p.Kind).ThenBy(p => p.Subject, StringComparer.OrdinalIgnoreCase).ToList(),
            Nets = nets, Vias = vias, Parts = placement, Zones = zones, Origin = board.Origin, LayerNames = layout.Copper.Select(l => l.Name).ToList(),
            Matched = lengths.Matched().Where(g => g.Members.Count > 1).Select(g => new MatchedGroup(g.Rule, g.Tolerance, g.ByDelay,
                g.Members.ToDictionary(m => m, m => lengths.Measure(g, m, g.ByDelay), StringComparer.OrdinalIgnoreCase))).ToList(),
            Rules = board.DesignRules.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => string.Join("; ", g.Select(r => InWords(r))), StringComparer.OrdinalIgnoreCase),
            NotChecked = Unchecked(rules),
        };
    }

    // Vias with tracks and arcs of their own net that end on their copper and not at their centre. A corner within the via is no
    // end when the track goes on to the centre from there.
    private static IEnumerable<(IPcbVia Via, int Ends, double Most)> OffCentre(IPcbDocument board)
    {
        const double cell = LayoutBoard.Millimetre, near = 0.01 * LayoutBoard.Millimetre;
        static (long, long) CellOf(Pt p) => ((long)Math.Floor(p.X / cell), (long)Math.Floor(p.Y / cell));
        var all = board.Tracks.SelectMany(t => new[] { (t.Layer, At: t.Start, t.NetName, Other: (CoordPoint?)t.End), (t.Layer, At: t.End, t.NetName, Other: (CoordPoint?)t.Start) })
            .Concat(board.Arcs.SelectMany(a => new[] { a.StartAngle, a.EndAngle }.Select(d => (a.Layer, At: new CoordPoint(a.Center.X + a.Radius, a.Center.Y).RotateAround(a.Center, d), a.NetName, Other: (CoordPoint?)null)))).ToList();
        var ends = all.ToLookup(e => CellOf(Pt.Of(e.At)));
        foreach (var v in board.Vias)
        {
            var at = Pt.Of(v.Location);
            var (x, y) = CellOf(at);
            var r = v.Diameter.ToRaw() / 2.0;
            var reach = (int)Math.Ceiling(r / cell);
            var here = new List<(int Layer, Pt At, double Off, bool GoesThere)>();
            for (var i = -reach; i <= reach; i++)
                for (var j = -reach; j <= reach; j++)
                    foreach (var e in ends[(x + i, y + j)])
                        if (string.Equals(e.NetName, v.NetName, StringComparison.OrdinalIgnoreCase) && NetGraph.Length(at, Pt.Of(e.At)) is var off && off < r)
                            // A short piece to the centre, from a pad's say, may begin within the via as well.
                            here.Add((e.Layer, Pt.Of(e.At), off, e.Other is { } other && NetGraph.Length(at, Pt.Of(other)) <= near));
            var (count, most) = (0, 0.0);
            foreach (var layer in here.GroupBy(e => e.Layer))
            {
                var reached = layer.Any(e => e.Off <= near);
                foreach (var e in layer.Where(e => e.Off > near && !e.GoesThere && !(reached && layer.Count(o => NetGraph.Length(o.At, e.At) <= near) > 1))) (count, most) = (count + 1, Math.Max(most, e.Off));
            }
            if (count > 0) yield return (v, count, most);
        }
    }

    // What the checks above look at; a rule of another kind goes unchecked, and it is better to say so.
    private static List<string> Unchecked(BoardRules rules)
    {
        var result = new List<string>();
        string[] known = ["ShortCircuit", "UnRoutedNet", "NetAntennae", "UnpouredPolygon"];   // other names for what is looked at
        foreach (var kind in rules.InForce.Select(r => r.Constraint).OfType<PcbRuleConstraint.Other>().Select(o => o.Kind).Where(k => !known.Contains(k, StringComparer.OrdinalIgnoreCase)).Distinct().Order(StringComparer.OrdinalIgnoreCase))
            result.Add(kind);
        foreach (var r in rules.InForce.Where(r => r.Constraint is not PcbRuleConstraint.Other && (Unclear(r.Scope) || Unclear(r.SecondScope)))) result.Add($"{r.Name} (its scope is not understood)");
        return result;
        static bool Unclear(PcbRuleScope s) => s switch
        {
            PcbRuleScope.Unknown => true, PcbRuleScope.Not n => Unclear(n.Inner), PcbRuleScope.And a => Unclear(a.Left) || Unclear(a.Right), PcbRuleScope.Or o => Unclear(o.Left) || Unclear(o.Right), _ => false,
        };
    }

    internal static string InWords(PcbDesignRule r)
    {
        static string R(PcbValueRange v) => $"{v.Min.ToMm().ToString("0.###", Plain)}/{v.Preferred.ToMm().ToString("0.###", Plain)}/{v.Max.ToMm().ToString("0.###", Plain)}";
        static string M(Coord c) => c.ToMm().ToString("0.###", Plain);
        static bool IsOfHoles(PcbRuleConstraint.KindClearance k) => k.First == PcbScopeTest.Hole || k.Second == PcbScopeTest.Hole;
        var what = r.Constraint switch
        {
            PcbRuleConstraint.Clearance c => $"clearance {M(c.Gap)}" + string.Concat(c.ByKind.Where(k => !IsOfHoles(k)).Select(k => $" {k.First}-{k.Second} {M(k.Gap)}"))
                + (c.ByKind.Where(IsOfHoles).ToList() is { Count: > 0 } holes ? holes.Select(k => k.Gap).Distinct().Count() == 1 ? $" from holes {M(holes[0].Gap)}" : string.Concat(holes.Select(k => $" {k.First}-{k.Second} {M(k.Gap)}")) : ""),
            PcbRuleConstraint.TrackWidth w => $"width {R(w.Width)}" + string.Concat(w.ByLayer.OrderBy(l => l.Key).Select(l => $" {l.Key}:{R(l.Value)}")),
            PcbRuleConstraint.PairGap g => $"pair gap {R(g.Gap)}" + string.Concat(g.ByLayer.OrderBy(l => l.Key).Select(l => $" {l.Key}:{R(l.Value)}")) + (g.MaxUncoupledLength is { } u ? $" uncoupled {M(u)}" : ""),
            PcbRuleConstraint.ViaSize v => $"via {R(v.Diameter)} hole {R(v.Hole)}",
            PcbRuleConstraint.RoutingLayers l => $"layers {string.Join(",", l.Layers)}",
            PcbRuleConstraint.MatchedLength m => $"matched {(m.DelayTolerance is { } ps ? $"{ps.ToString("0.###", Plain)} ps" : $"{M(m.Tolerance)} mm")}",
            PcbRuleConstraint.Length l => $"length {M(l.Min)} to {M(l.Max)}",
            PcbRuleConstraint.Topology t => t.Order == PcbTopology.DaisyChain ? "pads joined one after another" : "pads joined the shortest way",
            PcbRuleConstraint.ReturnPath p => $"return path {M(p.Margin)} past its edges",
            PcbRuleConstraint.Other o => o.Kind + string.Concat(o.Values.Where(v => v.Key is not ("PRIORITY" or "UNIQUEID")).Select(v => $" {v.Key}={v.Value}")),
            var c => c.ToString(),
        };
        return $"{what}{(r.Enabled ? "" : " (off)")}";
    }

    // Net by net, so that what is compared does not hang on the order objects are kept in.
    private static string Text(IPcbTrack t, LayoutBoard b)
    {
        var (one, two) = (Raw(t.Start), Raw(t.End));
        return $"track {PlaceOf(t.Layer, b)} {(string.CompareOrdinal(one, two) <= 0 ? $"{one} {two}" : $"{two} {one}")} {t.Width.ToRaw()}";
    }

    private static string Text(IPcbArc a, LayoutBoard b) => $"arc {PlaceOf(a.Layer, b)} {Raw(a.Center)} {a.Radius.ToRaw()} {a.StartAngle.ToString("0.##", Plain)} {a.EndAngle.ToString("0.##", Plain)} {a.Width.ToRaw()}";
    private static string Text(IPcbVia v, LayoutBoard b) => $"via {PlaceOf(v.StartLayer, b)}-{PlaceOf(v.EndLayer, b)} {Raw(v.Location)} {v.Diameter.ToRaw()} {v.HoleSize.ToRaw()}";
    private static string PlaceOf(int layer, LayoutBoard b) => b.Copper.FindIndex(c => c.Id == layer) is >= 0 and var at ? $"L{at + 1}" : b.LayerName(layer);
    private static string Raw(CoordPoint p) => $"{p.X.ToRaw()},{p.Y.ToRaw()}";

    // A place in millimetres from the board's origin.
    internal static string Place(CoordPoint p, CoordPoint origin) => $"({(p.X - origin.X).ToMm().ToString("0.###", Plain)}, {(p.Y - origin.Y).ToMm().ToString("0.###", Plain)})";

    /// <summary>The report in words: how many problems of each kind, then the first of each.</summary>
    /// <param name="each">How many of a kind to list.</param>
    /// <returns>The text.</returns>
    public string ToText(int each = 10)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine(Problems.Count == 0 ? "Nothing is wrong." : $"{Errors} errors, {Problems.Count - Errors} warnings");
        foreach (var kind in Problems.GroupBy(p => p.Kind))
        {
            text.AppendLine($"{kind.Key}: {kind.Count()}");
            foreach (var p in kind.Take(each)) text.AppendLine($"  {p.Message}{(p.At is { } at ? " at " + Place(at, Origin) : "")}");
            if (kind.Count() > each && each > 0) text.AppendLine($"  … and {kind.Count() - each} more");
        }
        if (NotChecked.Count > 0) text.AppendLine($"Not checked: {string.Join(", ", NotChecked)}");
        return text.ToString();
    }
}
