using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>Which pads of a part to lead to vias.</summary>
public sealed record FanOutOptions
{
    /// <summary>How many rows of pads from the part's edge can be left without a via, since tracks reach them. Supply pads always get one.</summary>
    public int OpenRows { get; init; } = 2;

    /// <summary>How far a via may be from its pad's centre.</summary>
    public Coord Reach { get; init; } = Coord.FromMm(1.5);

    /// <summary>
    /// Whether the vias may be in the pads. <see cref="Layout.ViaInPad.Freely"/> puts them in the middle of each, for boards made with
    /// filled and capped vias, and beside it only where that is not possible. Otherwise they are beside.
    /// </summary>
    public ViaInPad ViaInPad { get; init; } = ViaInPad.LastResort;

    /// <summary>The pads to look at; null for all of the part's surface pads.</summary>
    public Func<IPcbPad, bool>? Pads { get; init; }

    /// <summary>How wide to make the tracks of supplies, as far as their pads and rules allow.</summary>
    public Coord SupplyWidth { get; init; } = Coord.FromMm(0.5);

    /// <summary>The currents of nets in amperes, where they are known: a large pad of such a net gets a via that carries it, where there is room for one.</summary>
    public Func<string, double?>? Amperes { get; init; }

    /// <summary>What each part draws of nets, where that is known and <see cref="Amperes"/> does not tell of all of a net: a pad's via is then for what goes by that pad.</summary>
    public Func<string, NetCurrents?>? Supplies { get; init; }

    /// <summary>
    /// How many vias' widths across a supply's pad has to be to get vias all over it, for its current and its heat, in place of one
    /// beside it. That is for <see cref="FanOut.Supplies"/>.
    /// </summary>
    public double WidePad { get; init; } = 3;

    // Areas that may be closed to some nets.
    internal IReadOnlyList<RoutingArea> Areas { get; init; } = [];
}

/// <summary>A pad that could not be led to a via.</summary>
/// <param name="Pad">The pad.</param>
/// <param name="Reason">Why.</param>
public sealed record RefusedPad(IPcbPad Pad, string Reason);

/// <summary>The short tracks and vias to add. Nothing is on the board until <see cref="Apply"/>.</summary>
/// <param name="Tracks">The tracks.</param>
/// <param name="Vias">The vias.</param>
/// <param name="Refused">The pads with no room for a via.</param>
public sealed record FanOutResult(IReadOnlyList<RoutedTrack> Tracks, IReadOnlyList<RoutedVia> Vias, IReadOnlyList<RefusedPad> Refused)
{
    /// <summary>Puts the tracks and vias on the board.</summary>
    /// <param name="board">The board.</param>
    /// <returns>What was added.</returns>
    public IReadOnlyList<object> Apply(IPcbDocument board) => new RoutingResult(Tracks, Vias, [], 0, 0).Apply(board);
}

/// <summary>
/// Leads pads to vias beside them before the rest of a board is routed, so that the pads in the middle of a part keep a way
/// out: for ball grids, and for the supply pads of any part.
/// </summary>
public static class FanOut
{
    /// <summary>Finds a via for each pad that needs one.</summary>
    /// <param name="board">The board.</param>
    /// <param name="part">The part.</param>
    /// <param name="options">Which pads; null for the defaults.</param>
    /// <returns>The tracks and vias, all within the rules, and the pads there was no room beside.</returns>
    public static FanOutResult Plan(IPcbDocument board, IPcbComponent part, FanOutOptions? options = null) => Plan(board, [part], options);

    /// <summary>
    /// Leads the pads of grounds and supplies down to the copper they have on other layers, each by a via of its own and wide pads by
    /// many. Copper poured round a pad on its own layer does not count: tracks laid later cut it up, and a capacitor is no use
    /// far from the plane. This goes before all other routing.
    /// </summary>
    /// <param name="board">The board, with its zones; they need not be poured.</param>
    /// <param name="options">Which pads; null for the defaults.</param>
    /// <returns>The tracks and vias, all within the rules, and the pads there was no room beside.</returns>
    public static FanOutResult Supplies(IPcbDocument board, FanOutOptions? options = null)
    {
        options ??= new FanOutOptions();
        var layout = new LayoutBoard(board, new BoardRules(board));
        var uses = LayerUses.Read(board);
        var areas = board.Zones.Where(z => z.NetName is not null && z.Outline.Count >= 3).Select(z => (Net: z.NetName!, z.Layers, Area: new CopperArea(LayoutBoard.Flatten(z.Outline)))).ToLookup(z => z.Net, StringComparer.OrdinalIgnoreCase);
        // Down to a layer given to supplies, or where there is none to any other.
        bool HasCopper(IPcbPad pad)
        {
            if (pad.NetName is not { } net || pad.HoleSize > Coord.Zero || layout.Rules.RoleOf(net) is not (NetRole.Ground or NetRole.Power) || options.Pads?.Invoke(pad) == false) return false;
            if (layout.Planes.ContainsValue(net)) return true;
            var beneath = areas[net].Where(z => z.Layers.Any(l => l != pad.Layer) && z.Area.Contains(Pt.Of(pad.Location))).SelectMany(z => z.Layers).Where(l => l != pad.Layer).ToList();
            return beneath.Any(l => uses.GetValueOrDefault(l) is LayerUse.Ground or LayerUse.Power) || beneath.Count > 0 && !areas[net].SelectMany(z => z.Layers).Any(l => uses.GetValueOrDefault(l) is LayerUse.Ground or LayerUse.Power);
        }
        // Chips first, then what has the smallest pads: a small capacitor's work is the fastest.
        double Size(IPcbComponent part) => part.Pads.Where(HasCopper).Min(p => p.Size.X.ToMm() * p.Size.Y.ToMm());
        var parts = board.Components.Where(c => c.Pads.Any(HasCopper)).OrderBy(c => c.Pads.Count <= 3).ThenBy(Size).ThenBy(c => c.Designator, StringComparer.OrdinalIgnoreCase).ToList();

        var filled = new List<RoutedVia>();
        if (options.ViaInPad != ViaInPad.Never && options.WidePad > 0)
        {
            var stitcher = new ViaStitcher(board);
            foreach (var pad in parts.SelectMany(p => p.Pads).Where(HasCopper))
            {
                var (diameter, _) = layout.Rules.ViaToUse(pad.NetName!);
                if (Math.Min(pad.Size.X.ToRaw(), pad.Size.Y.ToRaw()) >= options.WidePad * diameter.ToRaw() && !layout.Holes.Any(h => h.IsPlated && layout.ByNet[pad.NetName!].First(s => ReferenceEquals(s.Source, pad)) is var on
                    && Pt.Of(h.Start) is var at && at.X > on.MinX && at.X < on.MaxX && at.Y > on.MinY && at.Y < on.MaxY)) filled.AddRange(stitcher.Stitch(pad, new StitchOptions { Pitch = Coord.FromRaw(Math.Max(2 * diameter.ToRaw(), StitchPitch.ToRaw())) }).Vias);
            }
        }
        var rest = Plan(board, parts, options with { Pads = HasCopper }, filled);
        return rest with { Vias = [.. filled, .. rest.Vias] };
    }

    private const double BeforeFastPad = 1.5 * LayoutBoard.Millimetre;   // how much farther off a via had better be than in front of one
    private const double ExitLength = 2.5 * LayoutBoard.Millimetre;

    // The way out of a fast net's pad: straight on from the part's middle, as wide as the pad.
    private sealed record Exit(CopperShape Pad, Pt From, Pt To, double Half)
    {
        public bool IsNear(Pt at, double radius, CopperShape via, BoardRules rules) =>
            Math.Abs(at.X - From.X) < 3 * ExitLength && Math.Abs(at.Y - From.Y) < 3 * ExitLength && !string.Equals(Pad.Net, via.Net, StringComparison.OrdinalIgnoreCase)
            && CopperShape.SegmentDistance(at, at, From, To).D < Half + radius + rules.Clearance(via, Pad);
    }

    private static List<Exit> Exits(LayoutBoard layout)
    {
        var ways = new List<Exit>();
        foreach (var part in layout.Board.Components.Where(c => c.Pads.Count > 2))
        {
            var fast = part.Pads.Where(p => p.NetName is { } n && p.HoleSize <= Coord.Zero && layout.Rules.IsFast(n)).ToList();
            if (fast.Count == 0) continue;
            var shapes = part.Pads.Select(p => Pt.Of(p.Location)).ToList();
            var middle = new Pt((shapes.Min(p => p.X) + shapes.Max(p => p.X)) / 2, (shapes.Min(p => p.Y) + shapes.Max(p => p.Y)) / 2);
            foreach (var pad in fast)
            {
                if (layout.ByNet[pad.NetName!].FirstOrDefault(s => ReferenceEquals(s.Source, pad)) is not { } shape) continue;
                Pt at = Pt.Of(pad.Location), from = at - middle;
                double w = shape.MaxX - shape.MinX, h = shape.MaxY - shape.MinY;
                // Only long pads say which way they are left; the balls of a grid are left in between.
                Pt way;
                if (w > 1.5 * h) way = new Pt(from.X < 0 ? -1 : 1, 0);
                else if (h > 1.5 * w) way = new Pt(0, from.Y < 0 ? -1 : 1);
                else continue;
                ways.Add(new Exit(shape, at, at + way * (Math.Max(w, h) / 2 + ExitLength), Math.Min(w, h) / 2));
            }
        }
        return ways;
    }

    // Vias in one pad nearer together than this share each other's heat and current, and only take its solder.
    private static readonly Coord StitchPitch = Coord.FromMm(1.1);

    /// <summary>Finds a via for each pad that needs one, for several parts.</summary>
    /// <param name="board">The board.</param>
    /// <param name="parts">The parts, the most important first.</param>
    /// <param name="options">Which pads; null for the defaults.</param>
    /// <returns>The tracks and vias, all within the rules, and the pads there was no room beside.</returns>
    public static FanOutResult Plan(IPcbDocument board, IReadOnlyList<IPcbComponent> parts, FanOutOptions? options = null) => Plan(board, parts, options ?? new FanOutOptions(), null);

    // With the vias of supplies' wide pads, when it is only about supplies: those have their way down.
    private static FanOutResult Plan(IPcbDocument board, IReadOnlyList<IPcbComponent> parts, FanOutOptions options, List<RoutedVia>? filled)
    {
        var probe = new ClearanceProbe(board);
        foreach (var via in filled ?? []) probe.Add(via);
        var layout = probe.Board;
        var counts = board.Pads.Where(p => p.NetName is not null).GroupBy(p => p.NetName!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var islands = new Dictionary<string, List<List<CopperShape>>>(StringComparer.OrdinalIgnoreCase);
        var currents = new Dictionary<string, PadCurrents?>(StringComparer.OrdinalIgnoreCase);
        double? ByPad(IPcbPad pad, string net) => options.Supplies is null ? null : (currents.TryGetValue(net, out var known) ? known : currents[net] = PadCurrents.Of(board, options.Supplies(net)))?.At(pad);
        var tracks = new List<RoutedTrack>();
        var vias = new List<RoutedVia>();
        var refused = new List<RefusedPad>();
        var exits = Exits(layout);
        foreach (var part in parts)
        {
            var pads = part.Pads.Select(p => (Pad: p, Shape: p.NetName is { } n ? layout.ByNet[n].FirstOrDefault(s => ReferenceEquals(s.Source, p)) : null, At: Pt.Of(p.Location))).ToList();
            if (pads.Count == 0) continue;
            var middle = new Pt((pads.Min(p => p.At.X) + pads.Max(p => p.At.X)) / 2, (pads.Min(p => p.At.Y) + pads.Max(p => p.At.Y)) / 2);
            // From the middle out: the inner pads have the fewest ways to go.
            foreach (var (pad, shape, at) in pads.OrderBy(p => Math.Round(NetGraph.Length(p.At, middle))).ThenBy(p => p.At.Y).ThenBy(p => p.At.X))
            {
                if (shape is not { Kind: PcbScopeTest.SmdPad } || pad.NetName is not { } net || options.Pads?.Invoke(pad) == false || counts[net] < 2 && !layout.Planes.ContainsValue(net)) continue;
                var supply = layout.Rules.RoleOf(net) is NetRole.Ground or NetRole.Power;
                if (!supply && Depth(at) < options.OpenRows) continue;
                // One that is joined to a via or another pad already has its way out.
                if (!islands.TryGetValue(net, out var pieces)) islands[net] = pieces = BoardConnectivity.Islands(layout, net, [], filled is null);
                if (pieces.First(i => i.Any(s => ReferenceEquals(s.Source, pad))).Any(s => s.Source is IPcbVia || s.Source is IPcbPad other && !ReferenceEquals(other, pad) && (filled is null || other.HoleSize > Coord.Zero))) continue;
                if (filled?.Any(v => Pt.Of(v.Location) is var p && p.X > shape.MinX && p.X < shape.MaxX && p.Y > shape.MinY && p.Y < shape.MaxY) == true) continue;
                if (Lead(pad, shape, at, net) is { } why) refused.Add(new RefusedPad(pad, why));
            }

            // How many pads are between a place and the edge of the part, the nearest way out.
            int Depth(Pt at)
            {
                var half = 0.2 * LayoutBoard.Millimetre;
                int left = 0, right = 0, up = 0, down = 0;
                foreach (var (_, _, p) in pads)
                {
                    double dx = p.X - at.X, dy = p.Y - at.Y;
                    if (Math.Abs(dy) < half) { if (dx < -half) left++; else if (dx > half) right++; }
                    if (Math.Abs(dx) < half) { if (dy < -half) down++; else if (dy > half) up++; }
                }
                return Math.Min(Math.Min(left, right), Math.Min(up, down));
            }

            string? Lead(IPcbPad pad, CopperShape shape, Pt at, string net)
            {
                var usual = layout.Grids.For(pad) ?? layout.Rules.ViaToUse(net);
                // Small ones, as of a ball grid, have only their share of it.
                if ((options.Amperes?.Invoke(net) ?? ByPad(pad, net)) is > 0 and var amperes && Math.Min(shape.MaxX - shape.MinX, shape.MaxY - shape.MinY) >= 2 * usual.Diameter.ToRaw()
                    && Autorouter.ViaFor(layout.Rules, net, amperes, usual) is { } large && LeadBy(pad, shape, at, net, large) is null) return null;
                return LeadBy(pad, shape, at, net, usual);
            }

            string? LeadBy(IPcbPad pad, CopperShape shape, Pt at, string net, (Coord Diameter, Coord Hole) size)
            {
                var (diameter, hole) = size;
                var rule = layout.Rules.TrackWidth(net, shape.Layer);
                double w = shape.MaxX - shape.MinX, h = shape.MaxY - shape.MinY;
                // No wider than the pad.
                var width = Coord.FromRaw((int)Math.Max(rule?.Min.ToRaw() ?? 0, Math.Min(filled is null ? rule?.Preferred.ToRaw() ?? 0.2 * LayoutBoard.Millimetre
                    : Math.Min(rule?.Max.ToRaw() ?? double.PositiveInfinity, Math.Max(rule?.Preferred.ToRaw() ?? 0, options.SupplyWidth.ToRaw())), Math.Min(w, h))));
                // Round pads lead off slantwise, between the rows; long ones along their length. Either way out from the middle first.
                var from = at - middle;
                var way = w > 1.5 * h ? new Pt(Math.Sign(from.X), 0) : h > 1.5 * w ? new Pt(0, Math.Sign(from.Y)) : new Pt(from.X < 0 ? -1 : 1, from.Y < 0 ? -1 : 1);
                var heading = Math.Atan2(way.Y, way.X) * 180 / Math.PI;
                var step = 0.05 * LayoutBoard.Millimetre;
                var places = new List<(double Cost, Pt At)>();
                double Off(double angle) => Math.Abs(((angle - heading) % 360 + 540) % 360 - 180);
                // Half way to another pad is as far from the pads between as can be.
                foreach (var (_, _, p) in pads)
                    if (NetGraph.Length(p, at) / 2 is var half && half > 1 && half <= options.Reach.ToRaw())
                        places.Add((half * (1 + Off(Math.Atan2(p.Y - at.Y, p.X - at.X) * 180 / Math.PI) / 360) - step, (p + at) * 0.5));
                for (var r = diameter.ToRaw() / 2.0 + Math.Min(w, h) / 2; r <= options.Reach.ToRaw(); r += step)
                    for (var k = 0; k < 24; k++)
                    {
                        var angle = k * 15.0;
                        places.Add((r * (1 + Off(angle) / 360) + (k % 3 == 0 ? 0 : step), at + new Pt(r, 0).Rotate(angle)));
                    }
                // A via in front of a fast pad would send that net round it, or down through vias of its own.
                var drawn = new CopperShape { Source = pads, Kind = PcbScopeTest.Via, Layer = shape.Layer, Net = net, Ring = (diameter - hole).ToRaw() / 2.0 };
                foreach (var i in Enumerable.Range(0, places.Count).Where(i => exits.Any(e => e.IsNear(places[i].At, diameter.ToRaw() / 2.0, drawn, layout.Rules)))) places[i] = (places[i].Cost + BeforeFastPad, places[i].At);
                string? why = null;
                var closed = options.Areas.Where(a => a.Closes(net, null)).Select(a => new CopperArea(a.Outline.Select(Pt.Of).ToArray())).ToList();
                if (options.ViaInPad == ViaInPad.Freely && !closed.Any(a => a.Contains(at)) && probe.Via(pad.Location, diameter, hole, net).Count == 0)
                {
                    var drop = new RoutedVia(net, pad.Location, diameter, hole, layout.Copper[0].Id, layout.Copper[^1].Id, true);
                    probe.Add(drop);
                    vias.Add(drop);
                    return null;
                }
                foreach (var (_, place) in places.OrderBy(p => p.Cost))
                {
                    var disc = new CopperShape { Source = pads, Kind = PcbScopeTest.Via, Layer = shape.Layer, Net = net, Lines = [(place, place)], Radius = diameter.ToRaw() / 2.0 }.Measure();
                    if (CopperShape.Gap(disc, shape, 1).Gap < 0) continue;      // on the pad it would draw the solder away
                    if (closed.Any(a => a.Contains(place) || a.GapToEdges(disc, 0).Gap < -2)) continue;
                    if (probe.Via(place.ToCoordPoint(), diameter, hole, net) is { Count: > 0 } hits)
                    {
                        why ??= $"The via would be too near {hits[0].Description}.";
                        continue;
                    }
                    if (probe.Track(pad.Location, place.ToCoordPoint(), width, shape.Layer, net).Count > 0) continue;
                    if (layout.Index.Near(disc, 1).ToList().Any(s => s.Kind == PcbScopeTest.SmdPad && !ReferenceEquals(s.Source, pad) && CopperShape.Gap(disc, s, 1).Gap <= 0)) continue;
                    var via = new RoutedVia(net, place.ToCoordPoint(), diameter, hole, layout.Copper[0].Id, layout.Copper[^1].Id);
                    var track = new RoutedTrack(net, shape.Layer, pad.Location, place.ToCoordPoint(), width);
                    probe.Add(via);
                    probe.Add(track);
                    vias.Add(via);
                    tracks.Add(track);
                    return null;
                }
                return why ?? "There is no room for a track to a via.";
            }
        }
        return new FanOutResult(tracks, vias, refused);
    }
}
