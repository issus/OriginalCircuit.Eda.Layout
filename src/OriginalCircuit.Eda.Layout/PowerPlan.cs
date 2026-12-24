using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Nets;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What an area of copper is for.</summary>
public enum PowerAreaUse
{
    /// <summary>Part of a loop whose current is switched, beside the parts it goes through.</summary>
    Loop,

    /// <summary>A supply on a layer given to supplies.</summary>
    Supply,

    /// <summary>Ground over a layer of its own.</summary>
    Ground,

    /// <summary>Ground on an outer layer, round everything else there.</summary>
    Flood,
}

/// <summary>An area to be filled with a net's copper.</summary>
/// <param name="NetName">The net.</param>
/// <param name="Layer">The layer's id.</param>
/// <param name="Use">What it is for.</param>
/// <param name="Outline">Its corners.</param>
/// <param name="Size">How large it is, in square millimetres, before anything is cut out of it.</param>
public sealed record PowerArea(string NetName, int Layer, PowerAreaUse Use, IReadOnlyList<CoordPoint> Outline, double Size);

/// <summary>Pads an area could not be led to without crossing another's: those are left for tracks.</summary>
/// <param name="NetName">The net.</param>
/// <param name="Layer">The layer's id.</param>
/// <param name="Use">What the area is for.</param>
/// <param name="At">Where the pads are.</param>
public sealed record PowerGap(string NetName, int Layer, PowerAreaUse Use, IReadOnlyList<CoordPoint> At);

/// <summary>How to plan a board's power copper.</summary>
public sealed record PowerPlanOptions
{
    /// <summary>What the schematics tell, for the loops of converters and motor drives; null to leave those out.</summary>
    public DesignIntent? Intent { get; init; }

    /// <summary>What some layers are for, by id, where their names do not tell; null for what <see cref="Layout.LayerUses.Read"/> says.</summary>
    public IReadOnlyDictionary<int, LayerUse>? LayerUses { get; init; }

    /// <summary>The nets to give copper to; null for all grounds and supplies.</summary>
    public Func<string, bool>? Nets { get; init; }

    /// <summary>A supply's current in amperes, for how wide its area has to be everywhere; null, or a null answer, for <see cref="Width"/>.</summary>
    public Func<string, double?>? Amperes { get; init; }

    /// <summary>What flows on supplies as their parts state it, where <see cref="Amperes"/> does not tell. As not every part may have stated its own, no area gets narrower than <see cref="Width"/> for it.</summary>
    public Func<string, NetCurrents?>? Supplies { get; init; }

    /// <summary>How wide an area is to be at its narrowest where the current is not told, where there is room.</summary>
    public Coord Width { get; init; } = Coord.FromMm(1.5);

    /// <summary>How far apart a supply's pads have to be for it to get an area on a supply layer. A supply all in one place needs none.</summary>
    public Coord LeastSpan { get; init; } = Coord.FromMm(8);

    /// <summary>How far copper of a loop reaches past the pads it joins.</summary>
    public Coord LoopReach { get; init; } = Coord.FromMm(2.5);

    /// <summary>The same for the net that swings, whose copper is to be no larger than its current and heat need: it couples into all near it.</summary>
    public Coord NodeReach { get; init; } = Coord.FromMm(1);

    /// <summary>How far from a loop's switches its other parts may be. One farther off is not in its place yet.</summary>
    public Coord LoopWithin { get; init; } = Coord.FromMm(12);

    /// <summary>Whether to fill what is left of the outer layers with ground.</summary>
    public bool Flood { get; init; } = true;

    /// <summary>How many vias at most lead a net that swings from one side of the board to the other, as far as its current does not ask for more.</summary>
    public int NodeVias { get; init; } = 12;

    /// <summary>How the width for a current is worked out; null for the usual.</summary>
    public CurrentOptions? Current { get; init; }
}

/// <summary>
/// Where a board's grounds, supplies and switched currents get their copper: whole layers of ground, supplies dividing the layers
/// given to them, and the loops of converters as areas right at their parts. It goes before the routing, which then finds its
/// way round it. What already has zones is left as it is. Nothing is on the board until <see cref="Apply"/>.
/// </summary>
/// <remarks>It goes by where the parts are now. An area is only as good as their places: see <see cref="Gaps"/>.</remarks>
public sealed class PowerPlan
{
    private readonly LayoutBoard _board;
    private readonly PowerPlanOptions _options;
    private readonly IReadOnlyDictionary<int, LayerUse> _uses;
    private readonly List<PowerArea> _areas = [];
    private readonly List<PowerGap> _gaps = [];
    private readonly List<RoutedVia> _vias = [];
    private readonly List<RoutingArea> _keepOff = [];

    private PowerPlan(IPcbDocument board, PowerPlanOptions options)
    {
        (_board, _options) = (new LayoutBoard(board, new BoardRules(board)), options);
        _uses = Layout.LayerUses.Read(board, options.LayerUses);
    }

    /// <summary>The areas, in the order to pour them: one inside another goes first.</summary>
    public IReadOnlyList<PowerArea> Areas => _areas;

    /// <summary>
    /// The vias that lead a net that swings from its copper on one side to that on the other, where they lie over each other. Those in
    /// pads are marked: they want filling. Supplies get theirs from <see cref="FanOut.Supplies"/>.
    /// </summary>
    public IReadOnlyList<RoutedVia> Vias => _vias;

    /// <summary>What the areas do not reach.</summary>
    public IReadOnlyList<PowerGap> Gaps => _gaps;

    /// <summary>Where tracks of other nets had better not go, for <see cref="RoutingOptions.Areas"/>: through the loops, on their side of the board.</summary>
    public IReadOnlyList<RoutingArea> KeepOff => _keepOff;

    /// <summary>Plans the power copper of a board.</summary>
    /// <param name="board">The board, its parts placed.</param>
    /// <param name="options">How; null for the usual.</param>
    /// <returns>The areas, and what they do not reach.</returns>
    public static PowerPlan Make(IPcbDocument board, PowerPlanOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(board);
        var plan = new PowerPlan(board, options ?? new PowerPlanOptions());
        if (plan._board.Edge is null) throw new ArgumentException("The board has no outline.", nameof(board));
        if (plan._options.Intent is { } intent) plan.PlanLoops(intent);
        if (plan._options.Intent is { } told) foreach (var net in told.Loops.Select(l => l.Node.Name).Distinct(StringComparer.OrdinalIgnoreCase)) plan.PlanVias(net);
        plan.PlanSupplies();
        plan.PlanGrounds();
        var order = plan._areas.OrderBy(a => a.Use).ThenBy(a => a.Size).ToList();
        plan._areas.Clear();
        plan._areas.AddRange(order);
        return plan;
    }

    /// <summary>Puts the vias on the board, and the areas as zones, not yet poured. Zones that are there and share a layer with them are poured after them.</summary>
    /// <param name="board">The board.</param>
    /// <param name="like">A zone whose settings the new ones get; null for the usual ones.</param>
    /// <returns>The zones added, in the order of <see cref="Areas"/>.</returns>
    public IReadOnlyList<IPcbZone> Apply(IPcbDocument board, IPcbZone? like = null)
    {
        ArgumentNullException.ThrowIfNull(board);
        foreach (var v in _vias) board.CreateVia(v.Location, v.Diameter, v.HoleSize, v.StartLayer, v.EndLayer, v.NetName);
        if (_areas.Count == 0) return [];
        var first = board.Zones.Select(z => z.PourOrder).DefaultIfEmpty(-1).Max() + 1;
        // A pour of what is there would take the ground from an area within it.
        var layers = _areas.Where(a => a.Use != PowerAreaUse.Flood).Select(a => a.Layer).ToHashSet();
        var there = board.Zones.Where(z => z.Layers.Count == 1 && layers.Contains(z.Layers[0])).OrderBy(z => z.PourOrder).ToList();
        IPcbZone Add(PowerArea a) => board.CreateZone(a.Outline.Select(PcbOutlineEdge.Line).ToList(), a.Layer, a.NetName, $"{a.NetName} {_board.LayerName(a.Layer)}{(a.Use == PowerAreaUse.Loop ? " loop" : "")}", first++, like);
        var added = _areas.Where(a => a.Use != PowerAreaUse.Flood).Select(Add).ToList();
        foreach (var zone in there)
        {
            board.CreateZone(zone.Outline, zone.Layers[0], zone.NetName, zone.Name, first++, zone);
            board.RemoveZone(zone);
        }
        added.AddRange(_areas.Where(a => a.Use == PowerAreaUse.Flood).Select(Add));
        return added;
    }

    private bool IsAsked(string net) => _options.Nets?.Invoke(net) != false;

    // ----- Layers -----

    private void PlanGrounds()
    {
        var pads = _board.Board.Pads.Where(p => p.NetName is { } n && _board.Rules.RoleOf(n) == NetRole.Ground && IsAsked(n)).GroupBy(p => p.NetName!, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ToList();
        if (pads.Count == 0) return;
        var free = _board.Copper.Where(l => l.Kind == PcbLayerKind.Signal && !_board.Board.Zones.Any(z => z.Layers.Contains(l.Id) && z.NetName is { } n && _board.Rules.RoleOf(n) == NetRole.Ground)).ToList();
        var wanted = free.Where(l => _uses[l.Id] == LayerUse.Ground || _options.Flood && (l.Id == _board.Copper[0].Id || l.Id == _board.Copper[^1].Id)).ToList();
        if (wanted.Count == 0) return;
        List<(string Net, IReadOnlyList<CoordPoint> Outline, double Size)> parts = [(pads[0].Key, _board.Edge!.Outer.Select(p => p.ToCoordPoint()).ToList(), LayerUses.Size(_board.Edge.Outer) / Square)];
        if (pads.Count > 1)
        {
            // Each ground its own part of the board, about where its pads are, and the same part on all layers: a track over the one has no
            // business over the other.
            var before = _areas.Count;
            var on = wanted.FirstOrDefault(l => _uses[l.Id] == LayerUse.Ground) ?? _board.Copper.FirstOrDefault(l => l.Id != _board.Copper[0].Id && l.Id != _board.Copper[^1].Id) ?? wanted[0];
            Divide([on.Id], pads.Select(g => g.Key).ToList(), PowerAreaUse.Ground);
            parts = _areas.Skip(before).Select(a => (a.NetName, a.Outline, a.Size)).ToList();
            _areas.RemoveRange(before, _areas.Count - before);
        }
        foreach (var layer in wanted)
            foreach (var (net, outline, size) in parts) _areas.Add(new PowerArea(net, layer.Id, _uses[layer.Id] == LayerUse.Ground ? PowerAreaUse.Ground : PowerAreaUse.Flood, outline, size));
    }

    private void PlanSupplies()
    {
        var layers = _board.Copper.Where(l => l.Kind == PcbLayerKind.Signal && _uses[l.Id] == LayerUse.Power).Select(l => l.Id).ToArray();
        if (layers.Length == 0) return;
        var served = _board.Planes.Values.Concat(_board.Board.Zones.Where(z => z.Layers.Any(l => _uses.GetValueOrDefault(l) == LayerUse.Power)).Select(z => z.NetName).OfType<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var supplies = _board.Board.Pads.Where(p => p.NetName is { } n && _board.Rules.RoleOf(n) == NetRole.Power && IsAsked(n) && !served.Contains(n)).GroupBy(p => p.NetName!, StringComparer.OrdinalIgnoreCase)
            .Where(g => _options.Amperes?.Invoke(g.Key) is not null || WidthOf(g.Key, layers[0]) > _options.Width.ToRaw() + 1
                || Math.Max((g.Max(p => p.Location.X) - g.Min(p => p.Location.X)).ToRaw(), (g.Max(p => p.Location.Y) - g.Min(p => p.Location.Y)).ToRaw()) >= _options.LeastSpan.ToRaw())
            .Select(g => g.Key).ToList();
        if (supplies.Count > 0) Divide(layers, supplies, PowerAreaUse.Supply);
    }

    // Shares out layers between nets, all of them to the edge of the board.
    private void Divide(int[] layers, List<string> nets, PowerAreaUse use)
    {
        var edge = _board.Edge!;
        var (low, high) = (new Pt(edge.Outer.Min(p => p.X), edge.Outer.Min(p => p.Y)), new Pt(edge.Outer.Max(p => p.X), edge.Outer.Max(p => p.Y)));
        var cell = Math.Max(0.25 * LayoutBoard.Millimetre, Math.Sqrt((high.X - low.X) * (high.Y - low.Y) / 200_000));
        var shares = new CopperShares(low, high, cell, layers.Length);
        var claims = new List<CopperShares.Claim>();
        foreach (var net in nets)
        {
            var places = PlacesOf(shares, net, layers).ToList();
            if (places.Count == 0) continue;
            claims.Add(new CopperShares.Claim { Net = net, Number = claims.Count + 1, Slots = Enumerable.Range(0, layers.Length).ToArray(), Radius = Math.Max(0.5, WidthOf(net, layers[0]) / 2 / cell), Places = places });
        }
        var numbers = claims.ToDictionary(c => c.Net, c => c.Number, StringComparer.OrdinalIgnoreCase);
        for (var slot = 0; slot < layers.Length; slot++) Close(shares, slot, layers[slot], low, high, numbers, use == PowerAreaUse.Ground);
        shares.Share(claims, 40);
        Report(shares, claims, layers, use);
    }

    // Where a net comes to layers: at what it has there, or for a pad on another layer, near it, where a via can go down.
    private IEnumerable<CopperShares.Place> PlacesOf(CopperShares shares, string net, int[] layers)
    {
        foreach (var island in BoardConnectivity.Islands(_board, net, [], withPours: false))
        {
            if (island.FirstOrDefault(s => s.Source is IPcbPad) is not { } pad) continue;
            var squares = layers.Select(layer =>
            {
                var here = island.Where(s => s.Layer == layer).ToList();
                return here.Count > 0 ? here.SelectMany(s => On(shares, s)).Distinct().ToArray()
                    : island.Where(s => s.Source is IPcbPad).SelectMany(s => shares.Near(Disc(Middle(s), layer), ViaReach * LayoutBoard.Millimetre).Append(shares.At(Middle(s)))).Distinct().ToArray();
            }).ToArray();
            yield return new CopperShares.Place(Middle(pad), squares);
        }
    }

    // The squares on a piece of copper; for one too small to have any, the one it is in.
    private static int[] On(CopperShares shares, CopperShape s) => shares.Near(s, 0).ToArray() is { Length: > 0 } on ? on : [shares.At(Middle(s))];

    private const double ViaReach = 0.8;                            // how far from a pad its via may be, in millimetres
    private const double Square = LayoutBoard.Millimetre * LayoutBoard.Millimetre;

    private double WidthOf(string net, int layer)
    {
        double For(double amperes) => CurrentCheck.WidthFor(_board, amperes, layer, _options.Current ?? new CurrentOptions());
        return _options.Amperes?.Invoke(net) is { } told and > 0 ? For(told) : _options.Supplies?.Invoke(net)?.Amperes is { } drawn and > 0 ? Math.Max(For(drawn), _options.Width.ToRaw()) : _options.Width.ToRaw();
    }

    // Closes what no copper can be in: past the edge, in cutouts, keepouts and others' zones, and round others' copper and holes. What
    // is poured flows round the tracks and vias of others: where a ground is to be they are no walls, on a board that is routed already.
    private void Close(CopperShares shares, int slot, int layer, Pt low, Pt high, IReadOnlyDictionary<string, int> numbers, bool isGround)
    {
        var shapes = _board.Shapes.Where(s => s.Layer == layer && s.Kind != PcbScopeTest.Zone && !(isGround && s.Source is (IPcbTrack or IPcbArc or IPcbVia) && !(s.Net is { } n && numbers.ContainsKey(n)))).ToList();
        var margin = numbers.Keys.Select(n => (double)(_board.Rules.EdgeClearance(n, layer, PcbScopeTest.Zone) ?? 0)).DefaultIfEmpty(0).Max();
        var zones = _board.Board.Zones.Where(z => z.Layers.Contains(layer) && z.Outline.Count >= 3 && z.NetName is { } n && _board.Rules.RoleOf(n) != NetRole.Ground)
            .Select(z => new CopperArea(LayoutBoard.Flatten(z.Outline))).ToList();
        var keepouts = _board.Keepouts.Where(k => k.Keepout.BlocksPours && k.Keepout.Layers.Contains(layer)).Select(k => k.Area).ToList();
        foreach (var square in shares.In(low.X, low.Y, high.X, high.Y))
        {
            var at = shares.Middle(square);
            if (!_board.Edge!.Contains(at) || _board.Edge.GapToEdges(Disc(at, layer), margin + 1).Gap < margin || _board.Cutouts.Any(c => c.Contains(at) || c.GapToEdges(Disc(at, layer), margin + 1).Gap < margin)
                || keepouts.Any(k => k.Contains(at)) || zones.Any(z => z.Contains(at))) shares.Shut(slot, square);
        }
        foreach (var s in shapes)
        {
            var number = s.Net is { } net && !s.IsBareHole ? numbers.GetValueOrDefault(net) : 0;
            var gap = numbers.Keys.Where(n => !string.Equals(n, s.Net, StringComparison.OrdinalIgnoreCase)).Select(n => _board.Rules.Clearance(new CopperShape { Source = this, Kind = PcbScopeTest.Zone, Layer = layer, Net = n }, s)).DefaultIfEmpty(0).Max();
            foreach (var square in shares.Near(s, gap + (number == 0 ? shares.Cell / 2 : 0)))
                if (number > 0) shares.Reserve(slot, square, number);
                else shares.Shut(slot, square);
        }
        foreach (var s in shapes.Where(s => !s.IsBareHole && s.Net is not null && numbers.ContainsKey(s.Net)))
            foreach (var square in shares.Near(s, 0)) shares.Give(slot, square, numbers[s.Net!]);
    }

    private void Report(CopperShares shares, List<CopperShares.Claim> claims, int[] layers, PowerAreaUse use)
    {
        for (var slot = 0; slot < layers.Length; slot++)
            foreach (var (claim, outline) in shares.Outlines(slot))
            {
                if (claims[claim].Places.Count == claims[claim].Missed.Count) continue;
                Add(new PowerArea(claims[claim].Net, layers[slot], use, outline.Select(p => p.ToCoordPoint()).ToList(), LayerUses.Size(outline) / Square));
            }
        foreach (var claim in claims.Where(c => c.Missed.Count > 0))
            _gaps.Add(new PowerGap(claim.Net, layers[Math.Max(0, claim.Slot)], use, claim.Missed.Select(p => p.At.ToCoordPoint()).ToList()));
    }

    private void Add(PowerArea area) => _areas.Add(area);

    private static Pt Middle(CopperShape s) => new((s.MinX + s.MaxX) / 2, (s.MinY + s.MaxY) / 2);

    private CopperShape Disc(Pt at, int layer) => new CopperShape { Source = this, Kind = PcbScopeTest.Via, Layer = layer, Lines = [(at, at)] }.Measure();

    // ----- Loops -----

    // Pads of a net that switched current goes through, to be joined by one area.
    private sealed record Want(string Net, HashSet<CopperShape> Pads, double Reach)
    {
        public (double X0, double Y0, double X1, double Y1) Box => (Pads.Min(s => s.MinX), Pads.Min(s => s.MinY), Pads.Max(s => s.MaxX), Pads.Max(s => s.MaxY));

        public bool IsNear(Want other, double reach)
        {
            var (a, b) = (Box, other.Box);
            return a.X0 <= b.X1 + reach && b.X0 <= a.X1 + reach && a.Y0 <= b.Y1 + reach && b.Y0 <= a.Y1 + reach;
        }
    }

    // The copper of switched currents, on each side their parts are on: what joins the switches to the capacitors, the net that swings,
    // and what the current comes out on. Loops beside each other share the room.
    private void PlanLoops(DesignIntent intent)
    {
        var parts = _board.Board.Components.Where(c => c.Designator is not null).GroupBy(c => c.Designator!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var layer in new[] { _board.Copper[0].Id, _board.Copper[^1].Id }.Distinct())
        {
            var wants = new List<Want>();
            foreach (var want in intent.Loops.SelectMany(l => WantsOf(intent, l, layer, parts)))
            {
                // The same capacitors may serve several switches, and one's output be another's supply.
                var one = want;
                foreach (var same in wants.Where(w => string.Equals(w.Net, want.Net, StringComparison.OrdinalIgnoreCase) && w.IsNear(one, 0)).ToList())
                {
                    wants.Remove(same);
                    one = one with { Pads = [.. one.Pads, .. same.Pads], Reach = Math.Max(one.Reach, same.Reach) };
                }
                wants.Add(one);
            }
            wants.RemoveAll(w => IsCovered(w.Net, w.Pads, layer));
            while (wants.Count > 0)
            {
                var group = new List<Want> { wants[0] };
                for (var i = 0; i < group.Count; i++) group.AddRange(wants.Where(w => !group.Contains(w) && w.IsNear(group[i], 2 * _options.LoopReach.ToRaw())).ToList());
                wants.RemoveAll(group.Contains);
                PlanLoops(group, layer);
            }
        }
    }

    private IEnumerable<Want> WantsOf(DesignIntent intent, SwitchingLoop loop, int layer, Dictionary<string, IPcbComponent> parts)
    {
        List<CopperShape> Pads(IEnumerable<INetlistPart?> of, string net)
        {
            var asked = of.OfType<INetlistPart>().Select(p => parts.GetValueOrDefault(p.Designator)).OfType<IPcbComponent>().ToHashSet();
            return _board.ByNet[net].Where(s => s.Layer == layer && s.Source is IPcbPad && s.Component is { } c && asked.Contains(c)).ToList();
        }

        // A processor with a converter of its own has the same supply and ground on pads all over. Only those next to the ones that switch are the converter's.
        var swings = Pads(loop.Switches, loop.Node.Name);
        double within = _options.LoopWithin.ToRaw();
        List<CopperShape> OfSwitches(string net)
        {
            var pads = Pads(loop.Switches, net);
            if (pads.Count <= ManyPads || swings.Count == 0) return pads;
            within = Math.Min(within, NearChip * LayoutBoard.Millimetre);
            var nearest = pads.Min(p => Between(p, swings));
            return pads.Where(p => Between(p, swings) <= Math.Max(2 * nearest, nearest + LayoutBoard.Millimetre)).ToList();
        }
        var (supplies, returns) = (OfSwitches(loop.Supply.Name), OfSwitches(loop.Return.Name));
        List<CopperShape> switches = [.. swings, .. supplies, .. returns];
        if (switches.Count == 0) yield break;
        static double Between(CopperShape s, List<CopperShape> others) => others.Min(o => double.Hypot(Math.Max(0, Math.Max(s.MinX - o.MaxX, o.MinX - s.MaxX)), Math.Max(0, Math.Max(s.MinY - o.MaxY, o.MinY - s.MaxY))));
        // All that is large on the net that swings carries its current, such as where a motor's wire goes; what is small only looks at it.
        var node = Pads(loop.Switches.Append(loop.Inductor), loop.Node.Name).Concat(_board.ByNet[loop.Node.Name].Where(s => s.Layer == layer && s.Source is IPcbPad && Math.Min(s.MaxX - s.MinX, s.MaxY - s.MinY) >= LargePad * LayoutBoard.Millimetre));
        (string Net, IEnumerable<CopperShape> Pads, Coord Reach)[] ends =
        [
            (loop.Node.Name, node, _options.NodeReach),
            (loop.Supply.Name, supplies.Concat(Pads(loop.Capacitors, loop.Supply.Name)), _options.LoopReach),
            (loop.Return.Name, returns.Concat(Pads(loop.Capacitors, loop.Return.Name)), _options.LoopReach),
            (loop.Output?.Name ?? "", loop.Output is { } o ? Pads(loop.OutputCapacitors.Append(loop.Inductor).Append(loop.Shunt), o.Name) : [], _options.LoopReach),
        ];
        // Where nearly all of a supply goes through a loop, as through a motor's, its copper goes on to where the current enters and leaves the
        // board: that is no place for others'. A small converter's share comes by a way of its own.
        var entries = !TakesMost(loop) ? [] : intent.Netlist.Parts.Where(p => intent.KindOf(p) == PartKind.Connector).Select(p => (INetlistPart?)p).ToList();
        bool IsEntry(CopperShape s) => Math.Min(s.MaxX - s.MinX, s.MaxY - s.MinY) >= LargePad * LayoutBoard.Millimetre && Between(s, switches) <= EntryWithin * _options.LoopWithin.ToRaw();
        foreach (var (net, pads, reach) in ends)
        {
            if (!IsAsked(net)) continue;
            var near = pads.Where(s => Between(s, switches) <= within).ToHashSet();
            if (near.Count > 0 && (net == loop.Supply.Name || net == loop.Return.Name)) near.UnionWith(Pads(entries, net).Where(IsEntry));
            if (near.Count > 1) yield return new Want(net, near, reach.ToRaw());
        }
    }

    // Whether a loop has at least half of what its supply brings, as far as that is told. What leaves the board again, as a motor's current
    // does, is taken to when its own is not; and the legs of its bridge share it.
    private bool TakesMost(SwitchingLoop loop)
    {
        var told = _options.Supplies?.Invoke(loop.Supply.Name);
        var mine = told is null ? 0 : loop.Switches.Sum(s => told.To.GetValueOrDefault(s.Designator));
        return mine > 0 ? mine >= told!.Amperes / (loop.Inductor is null ? 6 : 2) : loop.Inductor is null;
    }

    private const double EntryWithin = 3;   // how many times as far from the switches as other parts of a loop the connector may be

    private const double LargePad = 1.2;
    private const int ManyPads = 8;         // more of one net than this, and a part is no converter as a whole
    private const double NearChip = 3;      // how far from such a part's pads its converter's capacitors may be, in millimetres

    private void PlanLoops(List<Want> wants, int layer)
    {
        var margin = _options.LoopReach.ToRaw() + 3 * LayoutBoard.Millimetre;
        var edge = _board.Edge!.Outer;
        var low = new Pt(Math.Max(edge.Min(p => p.X), wants.Min(w => w.Box.X0) - margin), Math.Max(edge.Min(p => p.Y), wants.Min(w => w.Box.Y0) - margin));
        var high = new Pt(Math.Min(edge.Max(p => p.X), wants.Max(w => w.Box.X1) + margin), Math.Min(edge.Max(p => p.Y), wants.Max(w => w.Box.Y1) + margin));
        var cell = Math.Max(0.1 * LayoutBoard.Millimetre, Math.Sqrt((high.X - low.X) * (high.Y - low.Y) / 150_000));
        var shares = new CopperShares(low, high, cell, 1);
        var numbers = wants.Select(w => w.Net).Distinct(StringComparer.OrdinalIgnoreCase).Select((n, i) => (n, i)).ToDictionary(n => n.n, n => n.i + 1, StringComparer.OrdinalIgnoreCase);
        var claims = wants.Select(w => new CopperShares.Claim
        {
            Net = w.Net, Number = numbers[w.Net], Slots = [0], Radius = Math.Max(1, WidthOf(w.Net, layer) / 2 / cell), Reach = w.Reach / cell,
            Places = w.Pads.Select(s => new CopperShares.Place(Middle(s), [IsWide(s, w.Reach) ? [shares.At(Middle(s))] : On(shares, s)])).ToList(),
        }).ToList();
        // A pad that would stick out of copper led to its edge is led to by its middle.
        bool IsWide(CopperShape s, double reach) => reach >= _options.LoopReach.ToRaw() && double.Hypot(s.MaxX - s.MinX, s.MaxY - s.MinY) / 2 > reach;
        Close(shares, 0, layer, low, high, numbers, false);
        shares.Share(claims, 40);
        var before = _areas.Count;
        Report(shares, claims, [layer], PowerAreaUse.Loop);
        foreach (var area in _areas.Skip(before)) _keepOff.Add(new RoutingArea(area.Outline, LoopCost) { Layers = [layer], AppliesTo = n => !numbers.ContainsKey(n) });
    }

    // Leads a net's copper through the board where it lies on both sides, as large pads or areas: near the middle of that, on a grid.
    private void PlanVias(string net)
    {
        if (!IsAsked(net) || _board.Copper.Count < 2) return;
        var sides = new[] { _board.Copper[0].Id, _board.Copper[^1].Id }.Select(layer => _areas.Where(a => a.Layer == layer && string.Equals(a.NetName, net, StringComparison.OrdinalIgnoreCase)).Select(a => new CopperArea(a.Outline.Select(Pt.Of).ToArray()))
            .Concat(_board.ByNet[net].Where(s => s.Layer == layer && s.Kind == PcbScopeTest.SmdPad && Math.Min(s.MaxX - s.MinX, s.MaxY - s.MinY) >= LargePad * LayoutBoard.Millimetre).SelectMany(s => s.Areas)).ToList()).ToList();
        if (sides.Any(s => s.Count == 0)) return;
        _probe ??= new ClearanceProbe(_board.Board);
        var (diameter, hole) = _board.Rules.ViaToUse(net);
        double radius = diameter.ToRaw() / 2.0, pitch = Math.Max(2 * diameter.ToRaw(), LayoutBoard.Millimetre);
        double Low(Func<Pt, double> of) => sides.Max(s => s.Min(a => a.Outer.Min(of)));
        double High(Func<Pt, double> of) => sides.Min(s => s.Max(a => a.Outer.Max(of)));
        var (x0, y0, x1, y1) = (Low(p => p.X), Low(p => p.Y), High(p => p.X), High(p => p.Y));
        var most = Math.Max(_options.NodeVias, (_options.Amperes?.Invoke(net) ?? _options.Supplies?.Invoke(net)?.Amperes) is { } amperes ? (int)Math.Ceiling(1.25 * amperes / CurrentCheck.ViaCarries(hole, _options.Current ?? new CurrentOptions())) : 0);

        var best = new List<Pt>();
        foreach (var (px, py) in new[] { (0.0, 0.0), (0.5, 0.5), (0.5, 0.0), (0.0, 0.5) })
        {
            var good = new List<Pt>();
            for (var y = y0 + py * pitch; y <= y1; y += pitch)
                for (var x = x0 + px * pitch; x <= x1; x += pitch)
                {
                    var at = new Pt(x, y);
                    var round = new[] { at, at + new Pt(radius, 0), at + new Pt(-radius, 0), at + new Pt(0, radius), at + new Pt(0, -radius) };
                    if (sides.All(s => round.All(p => s.Any(a => a.Contains(p)))) && _probe.Via(at.ToCoordPoint(), diameter, hole, net).Count == 0) good.Add(at);
                }
            if (good.Count > best.Count) best = good;
        }
        if (best.Count == 0) return;
        var middle = new Pt(best.Average(p => p.X), best.Average(p => p.Y));
        foreach (var at in best.OrderBy(p => NetGraph.Length(p, middle)).ThenBy(p => p.Y).ThenBy(p => p.X).Take(most))
        {
            var touches = _board.ByNet[net].Any(s => s.Kind == PcbScopeTest.SmdPad && CopperShape.Gap(Disc(at, s.Layer), s, radius).Gap < radius);
            var via = new RoutedVia(net, at.ToCoordPoint(), diameter, hole, _board.Copper[0].Id, _board.Copper[^1].Id, touches);
            _probe.Add(via);
            _vias.Add(via);
        }
    }

    private ClearanceProbe? _probe;

    private const double LoopCost = 8;                              // how many times as dear a foreign track is through a loop

    // Whether a net's pads lie in a zone of it as they are.
    private bool IsCovered(string net, IEnumerable<CopperShape> pads, int layer)
    {
        var zones = _board.Board.Zones.Where(z => z.Layers.Contains(layer) && z.Outline.Count >= 3 && string.Equals(z.NetName, net, StringComparison.OrdinalIgnoreCase)).Select(z => new CopperArea(LayoutBoard.Flatten(z.Outline))).ToList();
        return pads.All(s => zones.Any(z => z.Contains(Middle(s))));
    }
}
