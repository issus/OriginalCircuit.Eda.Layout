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
        return found;
    }

    private static Coord Middle(Coord a, Coord b) => Coord.FromRaw((int)(((long)a.ToRaw() + b.ToRaw()) / 2));
    private static Coord Whole(double raw) => Coord.FromRaw((int)Math.Round(raw));
    private static string Mm(Coord c) => c.ToMm().ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
}
