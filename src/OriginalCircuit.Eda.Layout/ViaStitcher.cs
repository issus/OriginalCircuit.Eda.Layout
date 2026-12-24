using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>How to stitch copper together with vias.</summary>
public sealed record StitchOptions
{
    /// <summary>The copper's diameter; null for what the net's via rule prefers.</summary>
    public Coord? Diameter { get; init; }

    /// <summary>The hole's; null for what the net's via rule prefers.</summary>
    public Coord? HoleSize { get; init; }

    /// <summary>From via to via; null for twice the diameter.</summary>
    public Coord? Pitch { get; init; }

    /// <summary>How many to place at most, those nearest the middle; null for as many as there is room for.</summary>
    public int? Count { get; init; }

    /// <summary>Whether vias may touch surface pads of their net that they were not asked to be in.</summary>
    public bool TouchPads { get; init; }
}

/// <summary>A place a via was tried and could not be.</summary>
/// <param name="Location">The place.</param>
/// <param name="Reason">Why.</param>
public sealed record RefusedVia(CoordPoint Location, string Reason)
{
    /// <summary>Whether there is room, but too little copper of the net for a via to join: it has to be poured or routed first.</summary>
    public bool LacksCopper { get; init; }
}

/// <summary>The vias to add. Nothing is on the board until <see cref="Apply"/>.</summary>
/// <param name="Vias">The vias.</param>
/// <param name="Refused">The places that would not do.</param>
public sealed record StitchResult(IReadOnlyList<RoutedVia> Vias, IReadOnlyList<RefusedVia> Refused)
{
    /// <summary>For return vias: the signals' vias that had no ground via near, whether one could be placed or not.</summary>
    public IReadOnlyList<(string NetName, CoordPoint Location)> Beside { get; init; } = [];

    /// <summary>Puts the vias on the board. Zones are to be poured again after it.</summary>
    /// <param name="board">The board.</param>
    /// <returns>The vias added.</returns>
    public IReadOnlyList<IPcbVia> Apply(IPcbDocument board) =>
        Vias.Select(v => board.CreateVia(v.Location, v.Diameter, v.HoleSize, v.StartLayer, v.EndLayer, v.NetName)).ToList();
}

/// <summary>
/// Places vias that join a net's copper from layer to layer: in thermal pads, in pours, and beside signal vias for the return
/// current. All that one stitcher places keeps clear of what it placed before.
/// </summary>
public sealed partial class ViaStitcher
{
    private readonly ClearanceProbe _probe;
    private readonly LayoutBoard _board;
    private readonly List<(int Layer, string Net, CopperArea Area)> _zones;

    /// <summary>Reads a board.</summary>
    /// <param name="board">The board.</param>
    public ViaStitcher(IPcbDocument board)
    {
        _probe = new ClearanceProbe(board);
        _board = _probe.Board;
        // Where a zone is not poured yet, its outline is where its copper will be.
        var poured = _board.Shapes.Select(s => s.Zone).OfType<IPcbZone>().ToHashSet<object>(ReferenceEqualityComparer.Instance);
        _zones = board.Zones.Where(z => z.NetName is not null && z.Outline.Count >= 2 && !poured.Contains(z))
            .SelectMany(z => z.Layers.Select(l => (l, z.NetName!, new CopperArea(LayoutBoard.Flatten(z.Outline))))).ToList();
    }

    /// <summary>Places vias on a square grid over an area.</summary>
    /// <param name="area">The area's corners.</param>
    /// <param name="net">The net to join.</param>
    /// <param name="options">Sizes, pitch and count; null for the defaults.</param>
    /// <returns>The vias, and the places refused with the reason for each.</returns>
    public StitchResult Stitch(IReadOnlyList<CoordPoint> area, string net, StitchOptions? options = null) => Stitch(new CopperArea(area.Select(Pt.Of).ToArray()), net, options, null);

    /// <summary>Places vias in a pad, such as the thermal pad under a part.</summary>
    /// <param name="pad">The pad. It has to have a net.</param>
    /// <param name="options">Sizes, pitch and count; null for the defaults.</param>
    /// <returns>The vias, and the places refused with the reason for each.</returns>
    public StitchResult Stitch(IPcbPad pad, StitchOptions? options = null)
    {
        if (pad.NetName is not { } net) throw new ArgumentException("The pad is on no net.", nameof(pad));
        var shape = _board.ByNet[net].First(s => ReferenceEquals(s.Source, pad));
        // An outline of the pad as it lies: its area, or a box round it when it has none.
        var area = shape.Areas.Length > 0 && shape.Radius < 1 ? shape.Areas[0]
            : new CopperArea([new(shape.MinX, shape.MinY), new(shape.MaxX, shape.MinY), new(shape.MaxX, shape.MaxY), new(shape.MinX, shape.MaxY)]);
        return Stitch(area, net, options, pad);
    }

    private (Coord Diameter, Coord Hole) SizeOf(string net, StitchOptions? options)
    {
        var (diameter, hole) = _board.Rules.ViaToUse(net);
        return (options?.Diameter ?? diameter, options?.HoleSize ?? hole);
    }

    private StitchResult Stitch(CopperArea area, string net, StitchOptions? options, IPcbPad? within)
    {
        var (diameter, hole) = SizeOf(net, options);
        double size = diameter.ToRaw(), pitch = options?.Pitch?.ToRaw() ?? 2 * size;
        if (pitch < 1) throw new ArgumentException("The pitch has to be more than nothing.", nameof(options));
        var (x0, y0, x1, y1) = (area.Outer.Min(p => p.X), area.Outer.Min(p => p.Y), area.Outer.Max(p => p.X), area.Outer.Max(p => p.Y));
        var middle = new Pt((x0 + x1) / 2, (y0 + y1) / 2);

        // The grid may have a via in the middle or the middle between vias, either way: the one that takes the most is best.
        var best = (Good: new List<Pt>(), Bad: new List<RefusedVia>());
        var first = true;
        foreach (var (px, py) in new[] { (0.0, 0.0), (0.5, 0.5), (0.5, 0.0), (0.0, 0.5) })
        {
            var good = new List<Pt>();
            var bad = new List<RefusedVia>();
            var places = new List<Pt>();
            for (var i = -(int)((x1 - x0) / 2 / pitch) - 1; i <= (x1 - x0) / 2 / pitch + 1; i++)
                for (var j = -(int)((y1 - y0) / 2 / pitch) - 1; j <= (y1 - y0) / 2 / pitch + 1; j++)
                {
                    var p = middle + new Pt((i + px) * pitch, (j + py) * pitch);
                    var disc = new CopperShape { Source = this, Kind = PcbScopeTest.Via, Layer = 0, Lines = [(p, p)], Radius = size / 2 };
                    if (area.Contains(p) && area.GapToEdges(disc.Measure(), 0).Gap > -2) places.Add(p);
                }
            foreach (var p in places.OrderBy(p => Math.Round(NetGraph.Length(p, middle))).ThenBy(p => p.Y).ThenBy(p => p.X))
            {
                if (good.Count >= (options?.Count ?? int.MaxValue)) break;
                if (Refusal(p.ToCoordPoint(), diameter, hole, net, options?.TouchPads == true, within) is { } reason) bad.Add(new RefusedVia(p.ToCoordPoint(), reason) { LacksCopper = LacksCopper(reason) });
                else good.Add(p);
            }
            if (first || good.Count > best.Good.Count || good.Count > 0 && good.Count == best.Good.Count && bad.Count < best.Bad.Count) best = (good, bad);
            first = false;
        }
        return new StitchResult(best.Good.Select(p => Place(p, diameter, hole, net, within is not null)).ToList(), best.Bad);
    }

    private RoutedVia Place(Pt at, Coord diameter, Coord hole, string net, bool touchesPad = false)
    {
        var via = new RoutedVia(net, at.ToCoordPoint(), diameter, hole, _board.Copper[0].Id, _board.Copper[^1].Id, touchesPad);
        _probe.Add(via);
        return via;
    }

    // Why a via cannot be at a place, or has no use there; null when it can.
    private string? Refusal(CoordPoint at, Coord diameter, Coord hole, string net, bool touchPads, IPcbPad? within)
    {
        if (_probe.Via(at, diameter, hole, net) is { Count: > 0 } hits)
            return hits[0] is { Gap: var gap, Required: var required, Description: var what } && required > Coord.Zero
                ? $"It would be {gap.ToMm():0.###} mm from {what}, not {required.ToMm():0.###}." : $"It would be in {hits[0].Description}.";
        // What was cut out of the pours of any layer, such as round a line's end, is to stay without copper.
        if (within is null)
            foreach (var (keepout, area) in _board.Keepouts.Where(k => k.Keepout is { BlocksPours: true, BlocksVias: false }))
            {
                var spot = new CopperShape { Source = this, Kind = PcbScopeTest.Via, Layer = keepout.Layers.FirstOrDefault(), Lines = [(Pt.Of(at), Pt.Of(at))], Radius = diameter.ToRaw() / 2.0 }.Measure();
                if (area.Contains(Pt.Of(at)) || area.GapToEdges(spot, 0).Gap < -2) return $"It would be in a cutout of the pours{(keepout.Layers.Count == 1 ? " on " + _board.LayerName(keepout.Layers[0]) : "")}.";
            }
        var layers = 0;
        foreach (var layer in _board.Copper)
        {
            var disc = new CopperShape { Source = this, Kind = PcbScopeTest.Via, Layer = layer.Id, Net = net, Lines = [(Pt.Of(at), Pt.Of(at))], Radius = diameter.ToRaw() / 2.0 }.Measure();
            var joins = _board.Planes.TryGetValue(layer.Id, out var plane) && Same(plane, net) || _zones.Any(z => z.Layer == layer.Id && Same(z.Net, net) && z.Area.Contains(Pt.Of(at)));
            foreach (var s in _board.Index.Near(disc, 1).ToList())
            {
                if (s.Source is RoutedVia || s.IsBareHole || !Same(s.Net, net) || CopperShape.Gap(disc, s, 1).Gap > s.Slack) continue;
                if (s.Kind == PcbScopeTest.SmdPad && !touchPads && !ReferenceEquals(s.Source, within)) return $"It would touch {LayoutBoard.Describe(s)}, and draw its solder away.";
                joins = true;
            }
            if (joins) layers++;
        }
        return layers switch { 0 => $"{NoCopper} {net} here to join.", 1 => $"{LittleCopper} {net} on one layer only here, so it would join nothing.", _ => null };
    }

    private const string NoCopper = "There is no copper of", LittleCopper = "There is copper of";
    private static bool LacksCopper(string reason) => reason.StartsWith(NoCopper, StringComparison.Ordinal) || reason.StartsWith(LittleCopper, StringComparison.Ordinal);

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gives the return current of signals a way between layers. Where a signal goes through a via to a layer that has another
    /// supply layer beside it, a ground via is to be near.
    /// </summary>
    /// <param name="nets">The signals; null for all that are fast (see <see cref="BoardRules.IsFast"/>), differential pairs among them.</param>
    /// <param name="within">How far from the signal's via the ground via may be, centre to centre; null for 1.5 mm.</param>
    /// <param name="options">The vias' sizes; null for those of the ground's rule.</param>
    /// <returns>The vias to add, and the signal vias none could be placed beside.</returns>
    public StitchResult ReturnVias(IReadOnlyCollection<string>? nets = null, Coord? within = null, StitchOptions? options = null)
    {
        var reach = (within ?? Coord.FromMm(1.5)).ToRaw();
        var added = new List<RoutedVia>();
        var refused = new List<RefusedVia>();
        var lone = new List<(string, CoordPoint)>();
        var asked = (nets ?? _board.ByNet.Select(g => g.Key).Where(_board.Rules.IsFast)).Order(StringComparer.OrdinalIgnoreCase);
        foreach (var net in asked)
            foreach (var via in _board.ByNet[net].Select(s => s.Source).OfType<IPcbVia>().Distinct().ToList())
            {
                var at = Pt.Of(via.Location);
                var used = _board.ByNet[net].Where(s => ReferenceEquals(s.Source, via)).Where(s => _board.Index.Near(s, 1).ToList()
                    .Any(o => o.Source is IPcbTrack or IPcbArc or IPcbPad && Same(o.Net, net) && CopperShape.Gap(s, o, 1).Gap <= o.Slack)).Select(s => s.Layer).ToList();
                if (used.Count < 2) continue;
                var beside = used.Select(l => Beside(l, at, reach)).ToList();
                if (beside.Any(b => b.Count == 0)) continue;       // nothing the current could return in: no via helps that
                if (beside.Skip(1).All(b => b.Any(r => beside[0].Contains(r)))) continue;      // the same layer is beside all of them
                var grounds = beside.Select(b => b.Where(r => _board.Rules.RoleOf(r.Net) == NetRole.Ground).Select(r => r.Net).ToHashSet(StringComparer.OrdinalIgnoreCase)).ToList();
                var ground = grounds[0].Where(g => grounds.All(o => o.Contains(g))).Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                if (ground is null)
                {
                    lone.Add((net, via.Location));
                    refused.Add(new RefusedVia(via.Location, $"{net} goes from beside {string.Join(" and ", beside[0].Select(r => r.Net).Distinct())} to beside {string.Join(" and ", beside[^1].Select(r => r.Net).Distinct())}: that takes a capacitor between them, not a via."));
                    continue;
                }
                if (_board.Holes.Any(h => h.IsPlated && Same(h.NetName, ground) && NetGraph.Length((Pt.Of(h.Start) + Pt.Of(h.End)) * 0.5, at) <= reach + 1)
                    || added.Any(v => Same(v.NetName, ground) && NetGraph.Length(Pt.Of(v.Location), at) <= reach + 1)) continue;

                lone.Add((net, via.Location));
                var (diameter, hole) = SizeOf(ground, options);
                var step = 0.1 * LayoutBoard.Millimetre;
                Pt? found = null;
                string? reason = null;
                for (var r = (via.Diameter.ToRaw() + diameter.ToRaw()) / 2.0; r <= reach && found is null; r += step)
                    for (var k = 0; k < 24 && found is null; k++)
                    {
                        var p = at + new Pt(r, 0).Rotate(k * 15);
                        if (Refusal(p.ToCoordPoint(), diameter, hole, ground, false, null) is { } why) reason = why;
                        else found = p;
                    }
                if (found is { } place) added.Add(Place(place, diameter, hole, ground));
                else refused.Add(new RefusedVia(via.Location, $"There is no room for a {ground} via beside this one of {net}. The last place tried: {reason}"));
            }
        return new StitchResult(added, refused) { Beside = lone };
    }

    // The supply copper on the layers next to one, round a place.
    private HashSet<(int Layer, string Net)> Beside(int layer, Pt at, double reach)
    {
        var found = new HashSet<(int, string)>();
        var i = _board.Copper.FindIndex(c => c.Id == layer);
        foreach (var next in new[] { i - 1, i + 1 })
        {
            if (next < 0 || next >= _board.Copper.Count) continue;
            var id = _board.Copper[next].Id;
            if (_board.Planes.TryGetValue(id, out var plane)) found.Add((id, plane));
            var disc = new CopperShape { Source = this, Kind = PcbScopeTest.Zone, Layer = id, Lines = [(at, at)], Radius = reach / 2 }.Measure();
            foreach (var s in _board.Index.Near(disc, 1))
                if (s is { Net: { } n, Areas.Length: > 0 } && (s.Zone is not null || s.Kind == PcbScopeTest.Zone) && _board.Rules.RoleOf(n) is NetRole.Ground or NetRole.Power && CopperShape.Gap(disc, s, 1).Gap <= 0) found.Add((id, s.Net!));
        }
        return found;
    }
}
