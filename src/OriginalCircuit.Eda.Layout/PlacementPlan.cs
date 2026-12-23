using System.Globalization;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Nets;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What a <see cref="PlacementPlan"/> may move, and how far.</summary>
public sealed record PlacementOptions
{
    /// <summary>What the schematics tell, so that small parts go to the pins they are drawn at; null to go by the board's nets alone.</summary>
    public DesignIntent? Intent { get; init; }

    /// <summary>
    /// The parts that may move, of those that are not locked (<see cref="IPcbComponent.Locked"/>); null for all but connectors, buttons,
    /// test points and what has no net, which are where they are for a reason the board does not tell.
    /// </summary>
    public Func<IPcbComponent, bool>? MayMove { get; init; }

    /// <summary>How far a part may go from where it stands. A supply's capacitor or a converter's part that stands far from the pins it is for may go to them all the same.</summary>
    public Coord Within { get; init; } = Coord.FromMm(3);

    /// <summary>How far from its pins a part may stand that has to be near them, such as a supply's capacitor, before that alone is reason to move it.</summary>
    public Coord Far { get; init; } = Coord.FromMm(5);

    /// <summary>
    /// How much a move must gain for each part it moves: in length of the board's planned routing, where a via counts as a way round and
    /// a track too many as more than that, and in distance to the pins it is for. Less is not worth disturbing a placement for.
    /// </summary>
    public Coord LeastGain { get; init; } = Coord.FromMm(3);

    /// <summary>How the board is to be routed, for the plans the moves are judged by.</summary>
    public RoutingOptions Routing { get; init; } = new();

    /// <summary>When to stop looking for better places for routing; null for no limit. What stands far from its pins is moved in any case.</summary>
    public TimeSpan? TimeLimit { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Whether parts may be turned, by quarters.</summary>
    public bool Turn { get; init; } = true;

    /// <summary>Whether two parts of the same footprint may change places.</summary>
    public bool Swap { get; init; } = true;

    /// <summary>Whether chips may move as well, together with the small parts that belong to them.</summary>
    public bool Blocks { get; init; } = true;

    /// <summary>How often to go through all parts at most: where one has moved, another may find a better place.</summary>
    public int Rounds { get; init; } = 4;
}

/// <summary>A part that is better placed elsewhere.</summary>
/// <param name="Component">The part.</param>
/// <param name="From">Where it stands.</param>
/// <param name="To">Where it is to stand.</param>
/// <param name="Before">What its connections come to where it stands, in millimetres, the important ones counting several times.</param>
/// <param name="After">What they would come to.</param>
/// <param name="Reason">What it gains, in words.</param>
public sealed record PlacedPart(IPcbComponent Component, PartPose From, PartPose To, double Before, double After, string Reason)
{
    /// <inheritdoc/>
    public override string ToString() => $"{Component.Designator}: {Reason}";
}

/// <summary>
/// Looks for better places for a board's parts before it is routed: small parts by the pins they are for, the capacitors of a
/// converter round its switches, and what stands in the way of routing or is turned the wrong way for it. Every move is judged by a plan
/// of the whole board's routing (<see cref="BoardPlan"/>), and only those that make it better are kept. Parts are nudged, turned and
/// swapped, not placed anew: what is placed well stays where it is, and without a schematic to tell what a part is for, none goes a long
/// way. Channels laid out alike stay alike.
/// </summary>
/// <remarks>
/// Tracks and vias are taken as not there, so those of the parts that move, and those under where they go, have to be routed again.
/// </remarks>
public sealed class PlacementPlan
{
    private const double Millimetre = LayoutBoard.Millimetre;

    // A pad as it is taken to stand.
    private sealed class Pin
    {
        public required IPcbComponent Part;
        public required IPcbPad Pad;
        public required string Net;
        public Pt At;
        public double HalfX, HalfY;
        public PcbSide Side;           // None for one that goes through
    }

    // Pads that are to be near each other: one of a part's, and any one of some others.
    private sealed record Bond(Pin Own, Pin[] Others, double Weight, string? What);

    private readonly PlacementOptions _options;
    private readonly BoardPlacement _placement;
    private readonly BoardRules _rules;
    private readonly Dictionary<IPcbComponent, Pin[]> _pins = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, List<Pin>> _nets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IPcbComponent, List<Bond>> _bonds = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IPcbComponent, List<IPcbComponent>> _blocks = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IPcbComponent, PartPose> _from = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IPcbComponent, (double Before, string Was)> _was = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _poured;
    private readonly HashSet<IPcbComponent> _fixed = new(ReferenceEqualityComparer.Instance);
    private readonly List<PlacedPart> _moves = [];
    private List<(Pin A, Pin B)> _wires = [];

    private readonly IPcbDocument _document;

    private PlacementPlan(IPcbDocument board, PlacementOptions options)
    {
        (_document, _options) = (board, options);
        _placement = new BoardPlacement(board, IsRouting(board));
        _rules = new BoardRules(board);
        // What is joined through a plane or a pour is as near everywhere.
        _poured = board.Zones.Select(z => z.NetName).OfType<string>().Concat(_placement.Board.Planes.Values).Concat(board.Nets.Select(n => n.Name).Where(n => _rules.RoleOf(n) is NetRole.Ground or NetRole.Power))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var c in board.Components)
        {
            var pins = _placement.Board.Shapes.Where(s => ReferenceEquals(s.Component, c) && s is { Source: IPcbPad, Net: not null }).GroupBy(s => s.Source, ReferenceEqualityComparer.Instance).Select(g => g.First())
                .Select(s => new Pin { Part = c, Pad = (IPcbPad)s.Source, Net = s.Net!, At = new Pt((s.MinX + s.MaxX) / 2, (s.MinY + s.MaxY) / 2), HalfX = (s.MaxX - s.MinX) / 2, HalfY = (s.MaxY - s.MinY) / 2, Side = ((IPcbPad)s.Source).HoleSize > Coord.Zero ? PcbSide.None : _placement.PoseOf(c).Side }).ToArray();
            _pins[c] = pins;
            foreach (var p in pins) (_nets.TryGetValue(p.Net, out var net) ? net : _nets[p.Net] = []).Add(p);
            if (c.Locked || pins.Length == 0 || !(_options.MayMove?.Invoke(c) ?? !IsPlacedForAReason(c))) _fixed.Add(c);
        }
        _hot = _pins.Values.Where(p => p.Length > MostPins).SelectMany(p => p).Where(p => p.Side != PcbSide.None && Math.Min(p.HalfX, p.HalfY) >= LargePad / 2 * Millimetre).ToList();
        if (_options.Intent is { } intent) Read(intent, board);
        else Guess(board);
    }

    /// <summary>The parts to move, in the order they were settled.</summary>
    public IReadOnlyList<PlacedPart> Moves => _moves;

    /// <summary>Looks for better places. Nothing is moved on the board until <see cref="Apply"/>.</summary>
    /// <param name="board">The board, its parts placed.</param>
    /// <param name="options">What may move, and how far; null for the defaults.</param>
    /// <returns>What to move.</returns>
    public static PlacementPlan Make(IPcbDocument board, PlacementOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(board);
        var plan = new PlacementPlan(board, options ?? new PlacementOptions());
        plan.Improve();
        return plan;
    }

    /// <summary>Moves the parts. What they were joined to stays behind; see <see cref="RoutingRepair"/>.</summary>
    /// <param name="board">The board the plan was made for.</param>
    public void Apply(IPcbDocument board)
    {
        ArgumentNullException.ThrowIfNull(board);
        foreach (var m in _moves) BoardPlacement.Put(m.Component, m.From, m.To);
    }

    /// <summary>
    /// Tells what of a board's copper is routing, to be done again when parts move: its tracks, and its vias but for those in large pads,
    /// which are there for the heat and stay with the part.
    /// </summary>
    /// <param name="board">The board.</param>
    /// <returns>Whether an object is routing.</returns>
    public static Func<object, bool> IsRouting(IPcbDocument board)
    {
        ArgumentNullException.ThrowIfNull(board);
        var large = board.Pads.Where(p => p.NetName is not null && Coord.Min(p.Size.X, p.Size.Y) >= Coord.FromMm(LargePad)).ToLookup(p => p.NetName!, StringComparer.OrdinalIgnoreCase);
        var hot = board.Vias.Where(v => v.NetName is { } net && large[net].Any(p => p.Bounds is var b && v.Location.X > b.Min.X && v.Location.X < b.Max.X && v.Location.Y > b.Min.Y && v.Location.Y < b.Max.Y))
            .ToHashSet<object>(ReferenceEqualityComparer.Instance);
        return o => o is IPcbTrack or IPcbArc || o is IPcbVia && !hot.Contains(o);
    }

    private const double LargePad = 1.5;
    private readonly List<Pin> _hot;          // the large pads of chips, by which their heat goes

    // Connectors, buttons, test points, lamps and mounting holes: told by the letters of their designators, as there may be no schematic.
    private static bool IsPlacedForAReason(IPcbComponent c)
    {
        var letters = new string((c.Designator ?? "").TakeWhile(char.IsLetter).ToArray()).ToUpperInvariant();
        return (c.Name + " " + c.Description).Contains("LED", StringComparison.Ordinal) || letters is "" or "J" or "P" or "CN" or "CON" or "X" or "SW" or "S" or "K" or "TP" or "FID" or "H" or "MH" or "LED" or "BT" or "ANT" or "F" || c.Pads.Any(p => p.HoleSize > Coord.Zero && !p.IsPlated)
            // What goes through the board is large, or is wired to.
            || c.Pads.All(p => p.HoleSize > Coord.Zero);
    }

    // ----- What belongs together -----

    private void Read(DesignIntent intent, IPcbDocument board)
    {
        var parts = board.Components.Where(c => c.Designator is not null).GroupBy(c => c.Designator!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        IPcbComponent? Of(INetlistPart p) => parts.GetValueOrDefault(p.Designator);
        Pin[] PinsOf(IPcbComponent c, string net) => _pins[c].Where(p => Same(p.Net, net)).ToArray();

        foreach (var a in intent.Attachments)
        {
            if (Of(a.Part) is not { } part || Of(a.Anchor) is not { } anchor || ReferenceEquals(part, anchor)) continue;
            var asked = a.Pins.Select(p => p.PinDesignator).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var own = PinsOf(part, a.Net.Name);
            var at = PinsOf(anchor, a.Net.Name) is { Length: > 0 } on ? on.Where(p => asked.Contains(p.Pad.Designator ?? "")).ToArray() is { Length: > 0 } named ? named : on
                // It is a few small parts away: the pins they lead to.
                : _pins[anchor].Where(p => asked.Contains(p.Pad.Designator ?? "")).ToArray();
            if (own.Length == 0 || at.Length == 0) continue;
            var weight = a.Kind switch
            {
                AttachmentKind.Decoupling => 3, AttachmentKind.Output or AttachmentKind.Power or AttachmentKind.Protection => 2, AttachmentKind.Pull => 0.2, _ => 1.0,
            } / a.Steps * (a.Evidence == Evidence.Sheet ? 0.3 : 1);
            // The larger a capacitor, the less a millimetre matters to it.
            if (a.Kind == AttachmentKind.Decoupling && PartKinds.Farads(a.Part) is > 2e-6) weight /= 2;
            foreach (var p in own) Bind(new Bond(p, at, weight / own.Length, $"{anchor.Designator}.{string.Join('/', at.Take(3).Select(x => x.Pad.Designator))}"));
            // And back again, though there is copper all over for that.
            if (a.Kind is AttachmentKind.Decoupling or AttachmentKind.Output)
                foreach (var p in _pins[part].Where(p => !Same(p.Net, a.Net.Name)))
                    if (PinsOf(anchor, p.Net) is { Length: > 0 } back) Bind(new Bond(p, back, weight * 0.3, null));
            if (a.Evidence != Evidence.Sheet && !_fixed.Contains(part)) (_blocks.TryGetValue(anchor, out var block) ? block : _blocks[anchor] = []).Add(part);
        }
        // Those that serve several loops, as the bank of a motor's three phases does, are to be at any one of them.
        var served = new Dictionary<IPcbComponent, List<(double Weight, string Net, Pin[] At, string What)>>(ReferenceEqualityComparer.Instance);
        foreach (var loop in intent.Loops)
        {
            var switches = loop.Switches.Select(Of).OfType<IPcbComponent>().ToList();
            Pin[] On(string net) => switches.SelectMany(s => PinsOf(s, net)).ToArray();
            var swings = On(loop.Node.Name);
            // Of a processor with a converter of its own, only the pads by those that switch.
            Pin[] Near(string net) => On(net) is { Length: > 8 } many && swings.Length > 0 ? many.OrderBy(p => swings.Min(s => NetGraph.Length(s.At, p.At))).Take(4).ToArray() : On(net);
            var (supply, back) = (Near(loop.Supply.Name), Near(loop.Return.Name));
            var place = 0;
            foreach (var capacitor in loop.Capacitors.Select(Of).OfType<IPcbComponent>())
            {
                var weight = Math.Max(1, 4.0 / ++place);
                foreach (var (net, at) in new[] { (loop.Supply.Name, supply), (loop.Return.Name, back) })
                    if (at.Length > 0) (served.TryGetValue(capacitor, out var its) ? its : served[capacitor] = []).Add((weight, net, at, $"the switches of {loop.Node.Name}"));
            }
            if (loop.Inductor is { } coil && Of(coil) is { } l && swings.Length > 0) foreach (var p in PinsOf(l, loop.Node.Name)) Bind(new Bond(p, swings, 3, $"the switches of {loop.Node.Name}"));
        }
        foreach (var (capacitor, those) in served)
            foreach (var net in those.GroupBy(t => t.Net, StringComparer.OrdinalIgnoreCase))
                foreach (var p in PinsOf(capacitor, net.Key))
                    Bind(new Bond(p, net.SelectMany(t => t.At).Distinct().ToArray(), net.Max(t => t.Weight), string.Join(" or ", net.Select(t => t.What).Distinct().Take(3))));
    }

    // Without a schematic: a capacitor from a supply to ground is taken to serve the chip it stands at. That is a guess, and no reason to move it a long way.
    private void Guess(IPcbDocument board)
    {
        foreach (var c in board.Components.Where(c => (c.Designator ?? "").StartsWith('C') && _pins[c].Length == 2 && _pins[c].Any(p => _rules.RoleOf(p.Net) == NetRole.Ground)))
            foreach (var p in _pins[c].Where(p => _rules.RoleOf(p.Net) == NetRole.Power))
                if (_nets[p.Net].Where(o => _pins[o.Part].Length > 3).GroupBy(o => o.Part, ReferenceEqualityComparer.Instance).MinBy(g => g.Min(o => Apart(p, p.At, o))) is { } chip && chip.Min(o => Apart(p, p.At, o)) <= 10)
                    Bind(new Bond(p, chip.ToArray(), 1, chip.First().Part.Designator));
    }

    private void Bind(Bond bond) => (_bonds.TryGetValue(bond.Own.Part, out var those) ? those : _bonds[bond.Own.Part] = []).Add(bond);

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ----- What a place costs -----

    // From a pad's middle to another's edge, in millimetres.
    private static double Flat(Pt at, Pin other) => double.Hypot(Math.Max(0, Math.Abs(at.X - other.At.X) - other.HalfX), Math.Max(0, Math.Abs(at.Y - other.At.Y) - other.HalfY)) / Millimetre;

    // And with the way through the board, where they are on different sides.
    private static double Apart(Pin own, Pt at, Pin other) => Flat(at, other)
        + (own.Side != other.Side && own.Side != PcbSide.None && other.Side != PcbSide.None ? Through : 0);

    private const double Through = 1;      // what the way through the board counts, in millimetres

    private IEnumerable<Pin> OthersOn(string net, Func<IPcbComponent, bool> own) => _poured.Contains(net) ? [] : _nets[net].Where(p => !own(p.Part));

    // What the connections of some parts come to if each of their pads were where it is moved to, and which of them there are.
    private double Cost(IReadOnlyCollection<IPcbComponent> parts, Func<Pin, Pt> at, List<(Pin A, Pin B)> wires)
    {
        bool Own(IPcbComponent c) => parts.Any(p => ReferenceEquals(p, c));
        double cost = 0;
        var mine = new List<(Pt A, Pt B, string Net)>();
        foreach (var net in parts.SelectMany(p => _pins[p]).GroupBy(p => p.Net, StringComparer.OrdinalIgnoreCase))
        {
            // Each net by its shortest way out.
            var best = (Length: double.MaxValue, From: default(Pt), To: default(Pt));
            foreach (var other in OthersOn(net.Key, Own))
                foreach (var p in net)
                    if (Apart(p, at(p), other) is var d && d < best.Length) best = (d, at(p), other.At);
            if (best.Length == double.MaxValue) continue;
            cost += best.Length * (_rules.IsFast(net.Key) ? 2 : 1);
            mine.Add((best.From, best.To, net.Key));
        }
        foreach (var part in parts)
            if (_bonds.TryGetValue(part, out var bonds))
                foreach (var b in bonds)
                    if (!(parts.Count > 1 && Own(b.Others[0].Part))) cost += Worth(b, b.Others.Min(o => Apart(b.Own, at(b.Own), o)));
        // Every crossing is a via or two, or a way round.
        foreach (var (a, b, net) in mine)
            cost += CrossingCost * wires.Count(w => !Same(w.A.Net, net) && Cross(a, b, w.A.At, w.B.At));
        for (var i = 0; i < mine.Count; i++)
            for (var j = 0; j < i; j++)
                if (Cross(mine[i].A, mine[i].B, mine[j].A, mine[j].B)) cost += CrossingCost;
        return cost;
    }

    private const double CrossingCost = 1;

    private static bool Cross(Pt a, Pt b, Pt c, Pt d)
    {
        static double Side(Pt p, Pt q, Pt r) => (q.X - p.X) * (r.Y - p.Y) - (q.Y - p.Y) * (r.X - p.X);
        return Side(a, b, c) * Side(a, b, d) < 0 && Side(c, d, a) * Side(c, d, b) < 0;
    }

    // The shortest straight lines that join each net's pads.
    private List<(Pin A, Pin B)> Wires(IEnumerable<string>? changed = null)
    {
        var wires = changed is null ? [] : _wires.Where(w => !changed.Contains(w.A.Net, StringComparer.OrdinalIgnoreCase)).ToList();
        foreach (var name in changed ?? _nets.Keys)
        {
            var pins = _nets[name];
            if (_poured.Contains(name) || pins.Count < 2) continue;
            var best = pins.Skip(1).ToDictionary(p => p, p => (From: pins[0], Length: NetGraph.Length(p.At, pins[0].At)));
            while (best.Count > 0)
            {
                var (next, (from, _)) = best.MinBy(b => b.Value.Length);
                best.Remove(next);
                wires.Add((from, next));
                foreach (var p in best.Keys.ToList()) if (NetGraph.Length(p.At, next.At) is var d && d < best[p].Length) best[p] = (next, d);
            }
        }
        return wires;
    }

    // ----- Better places -----

    private void Improve()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool IsLate() => _options.TimeLimit is { } limit && clock.Elapsed > limit;
        _wires = Wires();
        FindTwins();
        Before = After = Plan();
        var all = _pins.Keys.Where(c => !_fixed.Contains(c)).OrderBy(c => c.Designator, StringComparer.OrdinalIgnoreCase).ToList();
        var small = all.Where(c => _pins[c].Length <= MostPins).ToList();

        // First what stands far from the pins it is to be near, the worst first: that is wrong however well it can be routed.
        foreach (var part in small.Where(c => Farness(c) > 0).OrderByDescending(Farness).ToList())
            if (Farness(part) > 0) Attempt(Places(part, LeastGain).Concat(Swaps(part, small)).ToList());
        // Then whole chips, which the small parts follow.
        if (_options.Blocks) foreach (var chip in all.Where(c => _pins[c].Length > MostPins).OrderByDescending(c => _pins[c].Length)) if (!IsLate()) Attempt(Turns(chip));
        // Then what is in the way at a tight place, and what would have much shorter connections close by.
        for (var round = 0; round < _options.Rounds && !IsLate(); round++)
        {
            var moved = 0;
            var near = After.TightSpots.SelectMany(s => s.Near.Take(4)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var part in small.Where(c => near.Contains(c.Designator, StringComparer.OrdinalIgnoreCase)))
                if (!IsLate() && Attempt(Nudges(part))) moved++;
            var gains = small.Select(c => (Part: c, Ideas: Places(c, _bonds.ContainsKey(c) ? LeastGain : 3 * LeastGain))).Where(g => g.Ideas.Count > 0).OrderByDescending(g => g.Ideas.Max(i => i.Gain)).ToList();
            foreach (var (part, _) in gains)
                if (!IsLate() && Attempt(Places(part, LeastGain))) moved++;
            if (moved == 0) break;
        }

        foreach (var (c, from) in _from)
        {
            var to = _placement.PoseOf(c);
            if (to != from) _moves.Add(new PlacedPart(c, from, to, _was[c].Before, Cost([c], p => p.At, _wires), $"{_was[c].Was}{Words(c)}"));
        }
    }

    private const int MostPins = 8;        // a part with more than this is moved with those that belong to it

    private double LeastGain => _options.LeastGain.ToMm();

    /// <summary>Where all nets would run with the parts as they stand.</summary>
    public BoardPlan Before { get; private set; } = null!;

    /// <summary>Where they would run with the parts moved.</summary>
    public BoardPlan After { get; private set; } = null!;

    private BoardPlan Plan() => BoardPlan.Make(_document, _placement.AsPlaced(), new PlanOptions { Intent = _options.Intent, Routing = _options.Routing });

    // What a plan comes to, in millimetres: a via is as good as a way round, and a track too many costs more than that.
    private double Worth(BoardPlan plan) => plan.Length.ToMm() + _options.Routing.ViaCost.ToMm() * plan.Vias + 4 * plan.Excess + 20 * plan.Cut.Count;

    // How far its most important connection reaches.
    private string Words(IPcbComponent c)
    {
        static string F(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
        if (_bonds.TryGetValue(c, out var bonds) && bonds.Where(b => b.What is not null).MaxBy(b => b.Weight) is { } first) return $"{F(Reach(first))} mm from {first.What}";
        return $"{F(_pins[c].GroupBy(p => p.Net, StringComparer.OrdinalIgnoreCase).Sum(n => OthersOn(n.Key, p => ReferenceEquals(p, c)).SelectMany(o => n.Select(p => Apart(p, p.At, o))).DefaultIfEmpty(0).Min()))} mm of connections";
    }

    // How far a part's pad is from those it is for, as seen from above.
    private static double Reach(Bond b) => b.Others.Min(o => Flat(b.Own.At, o));

    // What makes a part stand too far off: 0 when nothing that matters does.
    private double Farness(IPcbComponent c) => _bonds.TryGetValue(c, out var bonds) ? bonds.Where(b => b is { Weight: >= FarWeight, What: not null }).Select(b => Reach(b) is var d && d > _options.Far.ToMm() ? d * b.Weight : 0).DefaultIfEmpty(0).Max() : 0;

    // Whether a part fits somewhere, and leaves room for the vias under a chip that lead its heat away.
    private bool Fits(IPcbComponent part, PartPose to)
    {
        if (_placement.Try(part, to).Count > 0) return false;
        var move = BoardPlacement.Between(_placement.PoseOf(part), to);
        var turned = Math.Abs(Math.IEEERemainder(to.Rotation - _placement.PoseOf(part).Rotation, 180)) > 45;
        return !_pins[part].Any(p => move.Of(p.At) is var at && _hot.Any(h => h.Side != to.Side && !ReferenceEquals(h.Part, part)
            && Math.Abs(at.X - h.At.X) < h.HalfX + (turned ? p.HalfY : p.HalfX) && Math.Abs(at.Y - h.At.Y) < h.HalfY + (turned ? p.HalfX : p.HalfY)));
    }

    // Only for what has to be near is a part moved a long way: a pull-up may well stand among its like at the other end.
    private const double FarWeight = 1.5;

    private double BondCost(IEnumerable<IPcbComponent> parts) => parts.Sum(p => _bonds.TryGetValue(p, out var bonds) ? bonds.Sum(b => Worth(b, b.Others.Min(o => Apart(b.Own, b.Own.At, o)))) : 0);

    // What a distance to the pins a part is for counts: once it is near, a little nearer matters little.
    private static double Worth(Bond b, double apart) => b.Weight * (Math.Max(0, apart - Close) + Math.Min(apart, Close) / 3);

    private const double Close = 2;        // in millimetres

    // ----- Ideas -----

    // Parts to move together, and what that promises by the distances alone.
    private sealed record Idea(IReadOnlyList<(IPcbComponent Part, PartPose To)> Moves, double Gain);

    // Tries ideas out one by one, with the same done to the same parts of other channels, and keeps the best if it is worth it.
    private bool Attempt(IReadOnlyList<Idea> ideas)
    {
        (double Gain, List<(IPcbComponent Part, PartPose To)> Moves, BoardPlan Plan)? best = null;
        var worth = Worth(After);
        foreach (var idea in ideas)
        {
            if (WithTwins(idea.Moves) is not { } moves) continue;
            var back = moves.Select(m => (m.Part, _placement.PoseOf(m.Part))).ToList();
            var bonds = BondCost(moves.Select(m => m.Part));
            Pretend(moves);
            if (moves.All(m => Fits(m.Part, m.To)))
            {
                var plan = Plan();
                var gain = worth + bonds - Worth(plan) - BondCost(moves.Select(m => m.Part));
                if (gain >= LeastGain * back.Count && gain > (best?.Gain ?? 0)) best = (gain, moves, plan);
            }
            Pretend(back);
        }
        if (best is not { } chosen) return false;
        foreach (var (part, _) in chosen.Moves)
            if (_from.TryAdd(part, _placement.PoseOf(part))) _was[part] = (Cost([part], p => p.At, _wires), Words(part) + " before, now ");
        Pretend(chosen.Moves);
        After = chosen.Plan;
        return true;
    }

    // The best places for a part within reach, by its connections alone: some that are not all but the same.
    private List<Idea> Places(IPcbComponent part, double least)
    {
        var pose = _placement.PoseOf(part);
        var wires = _wires.Where(w => !ReferenceEquals(w.A.Part, part) && !ReferenceEquals(w.B.Part, part)).ToList();
        var before = Cost([part], p => p.At, wires);
        bool IsWorthIt(double after) => before - after >= least && after <= 0.8 * before;
        if (before < least) return [];

        // Round where it stands, and round the pins it is too far from.
        var step = 0.25 * Millimetre;
        var reach = _options.Within.ToRaw();
        var centres = new List<(CoordPoint At, double Within, double Step)> { (pose.Location, reach, step) };
        if (_bonds.TryGetValue(part, out var bonds))
            foreach (var b in bonds.Where(b => b is { Weight: >= FarWeight, What: not null } && Reach(b) > _options.Far.ToMm()))
                foreach (var o in b.Others.OrderBy(o => Apart(b.Own, b.Own.At, o)).Take(4))
                    centres.Add(((Pt.Of(pose.Location) + o.At - b.Own.At).ToCoordPoint(), 5 * Millimetre, 2 * step));
        var places = new HashSet<(long, long)>();
        foreach (var (at, within, by) in centres)
            for (var dx = -within; dx <= within; dx += by)
                for (var dy = -within; dy <= within; dy += by)
                    if (dx * dx + dy * dy <= within * within) places.Add(((long)Math.Round((at.X.ToRaw() + dx) / (step / 5)), (long)Math.Round((at.Y.ToRaw() + dy) / (step / 5))));

        var like = _pins.Keys.Where(o => !ReferenceEquals(o, part) && o.Name == part.Name).Select(_placement.PoseOf).Where(p => p.Side == pose.Side).ToList();
        var found = new List<(PartPose Pose, double Cost)>();
        foreach (var turn in _options.Turn ? new[] { 0.0, 90, 180, 270 } : [0.0])
            foreach (var (x, y) in places)
            {
                var to = new PartPose(new CoordPoint(Coord.FromRaw((int)(x * step / 5)), Coord.FromRaw((int)(y * step / 5))), (pose.Rotation + turn) % 360, pose.Side);
                var move = BoardPlacement.Between(pose, to);
                // The distances alone first: most places are out by those.
                if (Cost([part], p => move.Of(p.At), []) is var rough && IsWorthIt(rough)) found.Add((to, rough - (LinesUp(like, to) ? LineUpGain : 0)));
            }
        var ideas = new List<Idea>();
        foreach (var (to, _) in found.OrderBy(f => f.Cost).Take(300)
            .Select(f => (f.Pose, Cost: BoardPlacement.Between(pose, f.Pose) is var move ? Cost([part], p => move.Of(p.At), wires) - (LinesUp(like, f.Pose) ? LineUpGain : 0) : 0)).OrderBy(f => f.Cost).ToList())
        {
            if (ideas.Count == Tries) break;
            if (ideas.Any(i => i.Moves[0].To is var other && NetGraph.Length(Pt.Of(other.Location), Pt.Of(to.Location)) < Millimetre) || !Fits(part, to)) continue;
            var move = BoardPlacement.Between(pose, to);
            if (Cost([part], p => move.Of(p.At), wires) is var cost && IsWorthIt(cost)) ideas.Add(new Idea([(part, to)], before - cost));
        }
        return ideas;
    }

    private const int Tries = 4;           // how many ways of moving a part are planned with
    private const double LineUpGain = 0.5;

    // Whether it would stand in line with another of its kind close by, as a person would place it.
    private static bool LinesUp(List<PartPose> like, PartPose to) => like.Any(at => Math.Abs(Math.IEEERemainder(at.Rotation - to.Rotation, 180)) < 0.1 && (at.Location.X - to.Location.X, at.Location.Y - to.Location.Y) is var (dx, dy)
        && (Math.Abs(dx.ToMm()) < 0.03 && Math.Abs(dy.ToMm()) < 3 || Math.Abs(dy.ToMm()) < 0.03 && Math.Abs(dx.ToMm()) < 3));

    // Another of the same footprint to change places with, where that leaves neither badly off.
    private List<Idea> Swaps(IPcbComponent part, List<IPcbComponent> parts)
    {
        if (!_options.Swap) return [];
        var ideas = new List<Idea>();
        var pa = _placement.PoseOf(part);
        var nets = _pins[part].Select(p => p.Net).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var other in parts.Where(o => !ReferenceEquals(o, part) && o.Name == part.Name && _placement.PoseOf(o).Side == pa.Side))
        {
            if (nets.SetEquals(_pins[other].Select(p => p.Net))) continue;       // one is as good as the other
            var pb = _placement.PoseOf(other);
            var before = Cost([part], p => p.At, []) + Cost([other], p => p.At, []);
            foreach (var turnA in _options.Turn ? new[] { 0.0, 180 } : [0.0])
                foreach (var turnB in _options.Turn ? new[] { 0.0, 180 } : [0.0])
                {
                    var (ta, tb) = (pb with { Rotation = (pb.Rotation + turnA) % 360 }, pa with { Rotation = (pa.Rotation + turnB) % 360 });
                    var (ma, mb) = (BoardPlacement.Between(pa, ta), BoardPlacement.Between(pb, tb));
                    if (_bonds.TryGetValue(other, out var bonds) && bonds.Any(b => b is { Weight: >= FarWeight, What: not null } && b.Others.Min(o => Flat(mb.Of(b.Own.At), o)) is var d && d > _options.Far.ToMm() && d > Reach(b))) continue;
                    var gain = before - Cost([part], p => ma.Of(p.At), []) - Cost([other], p => mb.Of(p.At), []);
                    if (gain >= LeastGain) ideas.Add(new Idea([(part, ta), (other, tb)], gain));
                }
        }
        return ideas.OrderByDescending(i => i.Gain).DistinctBy(i => i.Moves[1].Part, ReferenceEqualityComparer.Instance).Take(Tries).ToList();
    }

    // Small steps out of the way that cost the part itself next to nothing.
    private List<Idea> Nudges(IPcbComponent part)
    {
        var pose = _placement.PoseOf(part);
        var before = Cost([part], p => p.At, []);
        var ideas = new List<Idea>();
        foreach (var far in new[] { 0.5, 1, 1.5 }.Where(f => f <= _options.Within.ToMm()))
            for (var k = 0; k < 8; k++)
            {
                var to = pose with { Location = (Pt.Of(pose.Location) + new Pt(far * Millimetre, 0).Rotate(k * 45)).ToCoordPoint() };
                var move = BoardPlacement.Between(pose, to);
                var gain = before - Cost([part], p => move.Of(p.At), []);
                if (gain > -2 && Fits(part, to)) ideas.Add(new Idea([(part, to)], gain));
            }
        return ideas.OrderByDescending(i => i.Gain).Take(2 * Tries).ToList();
    }

    // A chip and what belongs to it turned or moved as one, where that makes the ways to the rest much shorter or less tangled.
    private List<Idea> Turns(IPcbComponent chip)
    {
        var block = new List<IPcbComponent> { chip };
        if (_blocks.TryGetValue(chip, out var those)) block.AddRange(those.Distinct<IPcbComponent>(ReferenceEqualityComparer.Instance).Where(p => _pins[p].Length <= MostPins && NetGraph.Length(Pt.Of(_placement.PoseOf(p).Location), Pt.Of(_placement.PoseOf(chip).Location)) < 15 * Millimetre));
        bool Own(IPcbComponent c) => block.Any(p => ReferenceEquals(p, c));
        var others = _wires.Where(w => !Own(w.A.Part) && !Own(w.B.Part)).ToList();
        var before = Cost(block, p => p.At, others);
        var ideas = new List<Idea>();
        if (before < 10) return ideas;
        var about = Pt.Of(_placement.PoseOf(chip).Location);
        foreach (var turn in _options.Turn ? new[] { 0.0, 90, 180, 270 } : [0.0])
            foreach (var shift in Shifts())
            {
                if (turn == 0 && shift is { X: 0, Y: 0 }) continue;
                Pt Of(Pt p) => about + (p - about).Rotate(turn) + shift;
                var cost = Cost(block, p => Of(p.At), others);
                if (before - cost < LeastGain * block.Count) continue;
                if (_placement.TryGroup(block, Whole(shift.X), Whole(shift.Y), turn, about.ToCoordPoint(), withCopper: false).Count > 0) continue;
                ideas.Add(new Idea(block.Select(p => (p, _placement.PoseOf(p) is var at ? new PartPose(Of(Pt.Of(at.Location)).ToCoordPoint(), (at.Rotation + turn) % 360, at.Side) : default)).ToList(), before - cost));
            }
        return ideas.OrderByDescending(i => i.Gain).Take(Tries).ToList();

        IEnumerable<Pt> Shifts()
        {
            yield return default;
            for (var r = 1.0; r <= _options.Within.ToMm(); r++) for (var k = 0; k < 8; k++) yield return new Pt(r * Millimetre, 0).Rotate(k * 45);
        }
        static Coord Whole(double raw) => Coord.FromRaw((int)Math.Round(raw));
    }

    // Takes parts as moved, though not on the board.
    private void Pretend(IReadOnlyList<(IPcbComponent Part, PartPose To)> moves)
    {
        foreach (var (part, to) in moves)
        {
            var from = _placement.PoseOf(part);
            var move = BoardPlacement.Between(from, to);
            var turned = Math.Abs(Math.IEEERemainder(to.Rotation - from.Rotation, 180)) > 45;
            foreach (var p in _pins[part])
            {
                p.At = move.Of(p.At);
                if (turned) (p.HalfX, p.HalfY) = (p.HalfY, p.HalfX);
            }
        }
        _placement.Pretend(moves, [], []);
        _wires = Wires(moves.SelectMany(m => _pins[m.Part]).Select(p => p.Net).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    // ----- Channels -----

    // For each part of a circuit that is there several times, laid out alike: the same part of the others, with the chip each is placed by.
    private void FindTwins()
    {
        foreach (var set in BoardChannels.Find(_document).OrderBy(s => s.Channels.Max(c => c.Parts.Count)))
        {
            var key = set.Channels[0].Parts.Where(p => set.Channels.All(c => c.Parts.ContainsKey(p.Key))).OrderByDescending(p => p.Value.Pads.Count).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key).FirstOrDefault();
            if (key is null) continue;
            foreach (var channel in set.Channels)
                foreach (var (place, part) in channel.Parts)
                    if (!_twins.ContainsKey(part))
                        _twins[part] = (channel.Parts[key], set.Channels.Where(c => !ReferenceEquals(c, channel) && c.Parts.ContainsKey(place)).Select(c => (c.Parts[place], c.Parts[key])).ToList());
        }
    }

    private static PartPose Alike(PartPose pose, PartPose from, PartPose to)
    {
        var turn = to.Rotation - from.Rotation;
        return new PartPose((Pt.Of(to.Location) + (Pt.Of(pose.Location) - Pt.Of(from.Location)).Rotate(turn)).ToCoordPoint(), ((pose.Rotation + turn) % 360 + 360) % 360, pose.Side);
    }

    // The same moves for the same parts of other channels, of those that stand alike now. Null when one of them may not move.
    private List<(IPcbComponent Part, PartPose To)>? WithTwins(IReadOnlyList<(IPcbComponent Part, PartPose To)> moves)
    {
        var all = moves.ToList();
        foreach (var (part, to) in moves)
        {
            if (!_twins.TryGetValue(part, out var its) || moves.Any(m => ReferenceEquals(m.Part, its.Chip))) continue;
            var (pose, chip) = (_placement.PoseOf(part), _placement.PoseOf(its.Chip));
            foreach (var (twin, other) in its.Others)
            {
                var (at, by) = (_placement.PoseOf(twin), _placement.PoseOf(other));
                if (by.Side != chip.Side || at.Side != pose.Side) continue;
                var alike = Alike(pose, chip, by);
                if (NetGraph.Length(Pt.Of(alike.Location), Pt.Of(at.Location)) > 0.3 * Millimetre || Math.Abs(Math.IEEERemainder(alike.Rotation - at.Rotation, 360)) > 1) continue;
                if (_fixed.Contains(twin)) return null;
                if (all.All(m => !ReferenceEquals(m.Part, twin))) all.Add((twin, Alike(to, chip, by)));
            }
        }
        return all;
    }

    private readonly Dictionary<IPcbComponent, (IPcbComponent Chip, List<(IPcbComponent Part, IPcbComponent Chip)> Others)> _twins = new(ReferenceEqualityComparer.Instance);
}
