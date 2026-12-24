using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What an object breaks.</summary>
public enum RuleFindingKind
{
    /// <summary>A track or arc is narrower or wider than its rule allows.</summary>
    Width,

    /// <summary>A track or arc is on a layer its net may not be routed on.</summary>
    RoutingLayer,

    /// <summary>A via's copper or hole is smaller or larger than its rule allows.</summary>
    ViaSize,

    /// <summary>A hole is smaller or larger than its rule allows.</summary>
    HoleSize,

    /// <summary>There is less copper round a hole than its rule asks for.</summary>
    AnnularRing,

    /// <summary>Two holes are too near each other.</summary>
    HoleToHole,

    /// <summary>Copper is too near the board's edge, or beyond it.</summary>
    EdgeClearance,

    /// <summary>A net whose pads are to be joined one after another has a pad on a branch.</summary>
    Topology,

    /// <summary>Tracks run where the copper their return current should have beneath or above them is missing.</summary>
    ReturnPath,
}

/// <summary>An object that breaks a rule by itself, or against another hole or the board's edge.</summary>
/// <param name="Kind">What is wrong.</param>
/// <param name="Object">The object.</param>
/// <param name="Other">The other hole's object; null for none.</param>
/// <param name="Net">The object's net; null for none.</param>
/// <param name="Layer">The layer's id; null when it is not about one.</param>
/// <param name="At">Where.</param>
/// <param name="Actual">What was found.</param>
/// <param name="Required">What the rule asks for.</param>
/// <param name="Message">The finding in words.</param>
public sealed record RuleFinding(RuleFindingKind Kind, object Object, object? Other, string? Net, int? Layer, CoordPoint At, Coord Actual, Coord Required, string Message);

/// <summary>
/// Checks tracks, arcs, vias and holes against the rules for widths, sizes, layers, holes and the board's edge. The distances
/// between copper are <see cref="ClearanceCheck"/>'s.
/// </summary>
public static class RuleCheck
{
    // Widths worked out for an impedance are rounded, half a micrometre up or down.
    private const int Rounding = 200;

    // The way from a pad to a via beside it, or from a ball to an inner layer, is no branch yet.
    private const double LongestStub = 2.5;

    // Less than this at a stretch without copper beneath is the opening round a via that a track passes.
    private const double ShortestGap = 1;

    /// <summary>Checks a board.</summary>
    /// <param name="board">The board.</param>
    /// <returns>What breaks a rule.</returns>
    public static IReadOnlyList<RuleFinding> Run(IPcbDocument board) => Run(new LayoutBoard(board, new BoardRules(board)));

    internal static IReadOnlyList<RuleFinding> Run(LayoutBoard layout)
    {
        var (board, rules, found) = (layout.Board, layout.Rules, new List<RuleFinding>());

        // Widths and layers. The sizes that apply to a net on a layer are looked up once.
        var asked = new Dictionary<(string, int), (PcbValueRange? Width, bool MayRoute)>();
        void Line(object o, string? net, int layer, Coord width, CoordPoint at, string what)
        {
            if (net is null || !layout.Signal.Contains(layer)) return;
            if (!asked.TryGetValue((net, layer), out var rule)) asked[(net, layer)] = rule = (rules.PairGap(net, layer)?.Width ?? rules.TrackWidth(net, layer), rules.MayRoute(net, layer));
            if (!rule.MayRoute) found.Add(new RuleFinding(RuleFindingKind.RoutingLayer, o, null, net, layer, at, Coord.Zero, Coord.Zero, $"{what} ({net}) is on {layout.LayerName(layer)}, where the net may not be routed"));
            if (rule.Width is not { } w) return;
            if (width.ToRaw() + Rounding < w.Min.ToRaw() || width.ToRaw() - Rounding > w.Max.ToRaw())
            {
                var (limit, word) = width < w.Min ? (w.Min, "under") : (w.Max, "over");
                found.Add(new RuleFinding(RuleFindingKind.Width, o, null, net, layer, at, width, limit, $"{what} ({net}) on {layout.LayerName(layer)} is {Mm(width)} mm wide, {word} {Mm(limit)}"));
            }
        }
        foreach (var t in board.Tracks) Line(t, t.NetName, t.Layer, t.Width, new CoordPoint(Middle(t.Start.X, t.End.X), Middle(t.Start.Y, t.End.Y)), "track");
        foreach (var a in board.Arcs) Line(a, a.NetName, a.Layer, a.Width, a.Center, "arc");

        // Vias and holes.
        foreach (var v in board.Vias)
        {
            if (v.NetName is { } net && rules.ViaSize(net) is var (diameter, hole))
            {
                void Size(Coord actual, PcbValueRange range, string what)
                {
                    if (actual.ToRaw() + 2 >= range.Min.ToRaw() && actual.ToRaw() - 2 <= range.Max.ToRaw()) return;
                    var (limit, word) = actual < range.Min ? (range.Min, "under") : (range.Max, "over");
                    found.Add(new RuleFinding(RuleFindingKind.ViaSize, v, null, net, null, v.Location, actual, limit, $"via ({net}): its {what} is {Mm(actual)} mm, {word} {Mm(limit)}"));
                }
                Size(v.Diameter, diameter, "copper");
                Size(v.HoleSize, hole, "hole");
            }
            if (rules.AnnularRing(v.NetName ?? "") is { } ring && (v.Diameter - v.HoleSize).ToRaw() / 2.0 + 2 < ring.ToRaw())
                found.Add(new RuleFinding(RuleFindingKind.AnnularRing, v, null, v.NetName, null, v.Location, (v.Diameter - v.HoleSize) / 2, ring, $"via ({v.NetName ?? "no net"}) has {Mm((v.Diameter - v.HoleSize) / 2)} mm of copper round its hole, not {Mm(ring)}"));
        }
        var owner = new Dictionary<object, IPcbComponent>(ReferenceEqualityComparer.Instance);
        foreach (var c in board.Components) foreach (var p in c.Pads) owner[p] = c;
        string Name(PcbHole h) => h.Source is IPcbPad p ? $"pad {(owner.GetValueOrDefault(p)?.Designator is { } d ? d + "." : "")}{p.Designator} ({h.NetName ?? "no net"})" : $"via ({h.NetName ?? "no net"})";
        foreach (var h in layout.Holes)
            if (rules.HoleSize(h.Source is IPcbVia ? PcbScopeTest.Via : PcbScopeTest.ThroughHolePad, h.NetName) is var (size, _)
                && (h.Diameter.ToRaw() + 2 < size.Min.ToRaw() || size.Max > Coord.Zero && h.Diameter.ToRaw() - 2 > size.Max.ToRaw()))
            {
                var (limit, word) = h.Diameter < size.Min ? (size.Min, "under") : (size.Max, "over");
                found.Add(new RuleFinding(RuleFindingKind.HoleSize, h.Source, null, h.NetName, null, h.Start, h.Diameter, limit, $"The hole of {Name(h)} is {Mm(h.Diameter)} mm, {word} {Mm(limit)}"));
            }

        // Each two holes once: sorted by their left ends, so that only near ones meet.
        var apart = layout.Holes.Select(h => h.NetName ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(n => n, n => rules.HoleToHole(n) ?? 0, StringComparer.OrdinalIgnoreCase);
        var most = apart.Values.DefaultIfEmpty(0).Max();
        if (most > 0)
        {
            var holes = layout.Holes.Select(h => (Hole: h, A: Pt.Of(h.Start), B: Pt.Of(h.End), R: h.Diameter.ToRaw() / 2.0)).OrderBy(h => Math.Min(h.A.X, h.B.X) - h.R).ToList();
            for (var i = 0; i < holes.Count; i++)
            {
                var reach = Math.Max(holes[i].A.X, holes[i].B.X) + holes[i].R + most;
                for (var j = i + 1; j < holes.Count && Math.Min(holes[j].A.X, holes[j].B.X) - holes[j].R < reach; j++)
                {
                    var (g, h) = (holes[i], holes[j]);
                    if (owner.TryGetValue(g.Hole.Source, out var one) && owner.TryGetValue(h.Hole.Source, out var two) && ReferenceEquals(one, two)) continue;
                    var limit = Math.Max(apart[g.Hole.NetName ?? ""], apart[h.Hole.NetName ?? ""]);
                    if (Math.Abs(g.A.Y - h.A.Y) > limit + g.R + h.R + NetGraph.Length(g.A, g.B) + NetGraph.Length(h.A, h.B)) continue;
                    var (d, a, b) = CopperShape.SegmentDistance(g.A, g.B, h.A, h.B);
                    var gap = d - g.R - h.R;
                    if (gap + 2 < limit)
                        found.Add(new RuleFinding(RuleFindingKind.HoleToHole, g.Hole.Source, h.Hole.Source, g.Hole.NetName, null, ((a + b) * 0.5).ToCoordPoint(), Whole(Math.Max(gap, 0)), Whole(limit),
                            $"The holes of {Name(g.Hole)} and {Name(h.Hole)} are {Mm(Whole(Math.Max(gap, 0)))} mm apart, not {Mm(Whole(limit))}"));
                }
            }
        }

        // The edge, and the cut-outs. Pours keep off it by themselves.
        if (layout.Edge is { } edge)
        {
            var told = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var limits = new Dictionary<(string?, int, PcbScopeTest), double>();
            foreach (var s in layout.Shapes)
            {
                if (s.Zone is not null || s.IsBareHole || told.Contains(s.Source)) continue;
                if (!limits.TryGetValue((s.Net, s.Layer, s.Kind), out var need)) limits[(s.Net, s.Layer, s.Kind)] = need = rules.EdgeClearance(s.Net, s.Layer, s.Kind) ?? 0;
                var at = s.Lines.Length > 0 ? s.Lines[0].A : s.Areas.Length > 0 && s.Areas[0].Outer.Length > 0 ? s.Areas[0].Outer[0] : new Pt(s.MinX, s.MinY);
                var gap = edge.Contains(at) && !layout.Cutouts.Any(c => c.Contains(at)) ? double.MaxValue : 0;
                foreach (var area in layout.Cutouts.Append(edge))
                    if (gap > 0 && area.GapToEdges(s, need) is var (g, where) && g + s.Slack + 2 < need && g < gap) (gap, at) = (g, where);
                if (gap == double.MaxValue) continue;
                told.Add(s.Source);
                found.Add(new RuleFinding(RuleFindingKind.EdgeClearance, s.Source, null, s.Net, s.Layer, at.ToCoordPoint(), Whole(Math.Max(gap, 0)), Whole(need),
                    $"{LayoutBoard.Describe(s)} is {(gap <= 0 ? "on or over" : $"{Mm(Whole(gap))} mm from")} the board's edge, not {Mm(Whole(need))} mm inside"));
            }
        }
        foreach (var net in board.Nets.Select(n => n.Name).Where(rules.IsChain))
        {
            if (rules.RoleOf(net) is NetRole.Power or NetRole.Ground || NetChain.Stubs(layout, net) is not { } stubs) continue;
            var rule = rules.RuleFor<PcbRuleConstraint.Topology>(new(PcbScopeTest.Track, net, 0))!.Name;
            foreach (var (pad, stub) in stubs)
                if (stub > LongestStub * LayoutBoard.Millimetre)
                    found.Add(new RuleFinding(RuleFindingKind.Topology, pad, null, net, null, pad.Location, Whole(stub), Coord.FromMm(LongestStub),
                        $"pad {(owner.GetValueOrDefault(pad)?.Designator is { } d ? d + "." : "")}{pad.Designator} ({net}) is on a branch {Mm(Whole(stub))} mm long, where the net's pads are to be joined one after another ({rule})"));
        }
        ReturnPaths(layout, found);
        return found;
    }

    // Whether tracks have the copper their return current runs in on both their edges and as far beyond as asked.
    private static void ReturnPaths(LayoutBoard layout, List<RuleFinding> found)
    {
        var (board, rules) = (layout.Board, layout.Rules);
        if (!rules.InForce.Any(r => r.Constraint is PcbRuleConstraint.ReturnPath)) return;
        var profiles = board.ImpedanceProfiles.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var supplies = layout.Shapes.Where(s => s is { Kind: PcbScopeTest.Zone or PcbScopeTest.Region or PcbScopeTest.Fill, Net: not null } && rules.RoleOf(s.Net) is NetRole.Ground or NetRole.Power).ToLookup(s => s.Layer);
        // Where nothing is poured yet there is nothing to tell.
        bool IsKnown(int layer) => layout.Planes.ContainsKey(layer) || supplies[layer].Any() || !board.Zones.Any(z => z.Layers.Contains(layer));
        foreach (var net in layout.ByNet.Select(n => n.Key).Where(n => rules.RoleOf(n) is not (NetRole.Power or NetRole.Ground)).Order(StringComparer.OrdinalIgnoreCase))
            foreach (var layer in layout.ByNet[net].Where(s => s.Kind is PcbScopeTest.Track or PcbScopeTest.Arc && s.Component is null).GroupBy(s => s.Layer).OrderBy(g => g.Key))
            {
                var at = layout.Copper.FindIndex(c => c.Id == layer.Key);
                if (at < 0 || rules.RuleFor<PcbRuleConstraint.ReturnPath>(new(PcbScopeTest.Track, net, layer.Key)) is not { Constraint: PcbRuleConstraint.ReturnPath asked } rule) continue;
                // The layers its impedance is against, or else those next to it. A profile that leaves the layer out has nothing to say of it.
                PcbImpedanceTrack? made = null;
                if (asked.Profile is { } name && profiles.TryGetValue(name, out var profile) && !profile.ByLayer.TryGetValue(layer.Key, out made)) continue;
                var beside = made is { References.Count: > 0 } ? made.References : new[] { at - 1, at + 1 }.Where(i => i >= 0 && i < layout.Copper.Count).Select(i => layout.Copper[i].Id).ToList();
                if (beside.Count == 0 || !beside.All(IsKnown)) continue;
                var places = asked.IgnoresOwnOpenings ? layout.ByNet[net].Where(s => s.Kind is PcbScopeTest.Via or PcbScopeTest.ThroughHolePad).ToList() : [];
                double worst = 0, whole = 0;
                var where = default(Pt);
                foreach (var s in layer)
                {
                    double here = 0;
                    var margin = s.Radius + asked.Margin.ToRaw();
                    foreach (var (a, b) in s.Lines)
                    {
                        var length = NetGraph.Length(a, b);
                        if (length < 1) continue;
                        var side = new Pt(-(b.Y - a.Y), b.X - a.X) * (margin / length);
                        var steps = Math.Max(1, (int)Math.Ceiling(length / (0.1 * LayoutBoard.Millimetre)));
                        for (var k = 0; k < steps; k++)
                        {
                            var p = Pt.Lerp(a, b, (k + 0.5) / steps);
                            var isBare = !beside.Any(l => layout.Planes.ContainsKey(l) || new[] { p, p + side, p - side }.All(q => supplies[l].Any(z => Over(z, q))))
                                && !places.Any(o => CopperShape.Gap(new CopperShape { Source = o, Kind = s.Kind, Layer = o.Layer, Lines = [(p, p)] }.Measure(), o, margin + 0.5 * LayoutBoard.Millimetre).Gap < margin + 0.5 * LayoutBoard.Millimetre);
                            if (!isBare) { here = 0; continue; }
                            whole += length / steps;
                            if ((here += length / steps) > worst) (worst, where) = (here, p);
                        }
                    }
                }
                if (worst <= ShortestGap * LayoutBoard.Millimetre) continue;
                found.Add(new RuleFinding(RuleFindingKind.ReturnPath, layer.First().Source, null, net, layer.Key, where.ToCoordPoint(), Whole(whole), Coord.Zero,
                    $"{net} runs {Mm(Whole(whole))} mm on {layout.LayerName(layer.Key)} without whole copper for its return current, {Mm(asked.Margin)} mm past its edges, on {string.Join(" or ", beside.Select(layout.LayerName))} ({rule.Name})"));
            }

        static bool Over(CopperShape s, Pt at) => at.X >= s.MinX && at.X <= s.MaxX && at.Y >= s.MinY && at.Y <= s.MaxY && s.Areas.Any(a => a.Contains(at));
    }

    private static Coord Middle(Coord a, Coord b) => Coord.FromRaw((int)(((long)a.ToRaw() + b.ToRaw()) / 2));
    private static Coord Whole(double raw) => Coord.FromRaw((int)Math.Round(raw));
    private static string Mm(Coord c) => c.ToMm().ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
}
