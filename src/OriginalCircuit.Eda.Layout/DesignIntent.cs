using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Nets;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What tells that parts belong together, the surest first.</summary>
public enum Evidence
{
    /// <summary>It was said outright, in the options.</summary>
    Told,

    /// <summary>They are joined on one sheet by wires.</summary>
    Drawn,

    /// <summary>The circuit alone tells: they share a net that joins little else.</summary>
    Circuit,

    /// <summary>They are on one sheet, and a net of many parts joins them by name.</summary>
    Sheet,
}

/// <summary>What a small part does for the one it is attached to.</summary>
public enum AttachmentKind
{
    /// <summary>It holds up a supply where it is used: a capacitor to ground. The nearer the better.</summary>
    Decoupling,

    /// <summary>It holds up what a converter makes: a capacitor to ground where the current comes out.</summary>
    Output,

    /// <summary>It carries a converter's current: the inductor at the switches, the resistor that measures the current behind it.</summary>
    Power,

    /// <summary>It guards what comes from outside, so it belongs at the connector, before all that it guards.</summary>
    Protection,

    /// <summary>It sets something up, or filters: it is on a net that joins little but the two.</summary>
    Support,

    /// <summary>It is in the way of a signal, at the end that drives it: a series resistor, a coupling capacitor.</summary>
    Series,

    /// <summary>It holds a signal high or low. It may be anywhere along the signal.</summary>
    Pull,
}

/// <summary>A small part that belongs beside another one's pins.</summary>
/// <param name="Part">The small part.</param>
/// <param name="Anchor">The part it belongs to.</param>
/// <param name="Pins">The anchor's pins it is for. A capacitor that serves several of them is best near any one.</param>
/// <param name="Net">The net they share.</param>
/// <param name="Kind">What it does there.</param>
/// <param name="Evidence">What tells so.</param>
/// <param name="Steps">How many small parts lie between it and the anchor, itself counted: 1 when it is at the pin.</param>
public sealed record Attachment(INetlistPart Part, INetlistPart Anchor, IReadOnlyList<INetPin> Pins, INet Net, AttachmentKind Kind, Evidence Evidence, int Steps)
{
    /// <inheritdoc/>
    public override string ToString() =>
        $"{Part.Designator} at {Anchor.Designator}.{string.Join('/', Pins.Select(p => p.PinDesignator).Distinct())} on {Net.Name}: {Kind}, {Evidence}{(Steps > 1 ? $", {Steps} parts away" : "")}";
}

/// <summary>
/// A loop whose current is switched on and off: from capacitors through the switches and back. The smaller it is, the less it
/// rings and radiates, so its parts go together before anything else, joined by areas of copper.
/// </summary>
/// <param name="Node">The net that swings.</param>
/// <param name="Supply">The net the loop's current comes from.</param>
/// <param name="Return">The net it goes back to.</param>
/// <param name="Switches">The converter, transistors and diodes it goes through.</param>
/// <param name="Pins">Their pins on the three nets.</param>
/// <param name="Capacitors">The capacitors between supply and return that serve it, the smallest, which is to be nearest, first.</param>
/// <param name="Evidence">What tells that the capacitors are its own: when only the circuit does, others on the two nets share them.</param>
public sealed record SwitchingLoop(INet Node, INet Supply, INet Return, IReadOnlyList<INetlistPart> Switches, IReadOnlyList<INetPin> Pins,
    IReadOnlyList<INetlistPart> Capacitors, Evidence Evidence)
{
    /// <summary>The inductor at the node; null where the load is one, as a motor is.</summary>
    public INetlistPart? Inductor { get; init; }

    /// <summary>The resistor that measures the current between the inductor and the output; null for none.</summary>
    public INetlistPart? Shunt { get; init; }

    /// <summary>The supply that is made; null when none is, or it is not told.</summary>
    public INet? Output { get; init; }

    /// <summary>The capacitors drawn where the current comes out: at the inductor, the shunt or the diode.</summary>
    public IReadOnlyList<INetlistPart> OutputCapacitors { get; init; } = [];

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Node.Name}: {string.Join(", ", Switches.Select(s => s.Designator))} between {Supply.Name} and {Return.Name}, {Capacitors.Count} capacitors ({Evidence}){(Output is null ? "" : $", makes {Output.Name} through {string.Join(" and ", new[] { Inductor, Shunt }.OfType<INetlistPart>().Select(p => p.Designator))}")}";
}

/// <summary>A supply, from what makes it to what it feeds.</summary>
/// <param name="Net">The net.</param>
/// <param name="Volts">Its voltage, from the schematic or its name; null when neither tells.</param>
/// <param name="Sources">The parts that make it, as far as the circuit tells; empty for one that is not made on the board, or not told.</param>
/// <param name="Loads">The other chips, transistors and connectors on it.</param>
/// <param name="Capacitors">The capacitors that hold it up.</param>
/// <param name="Farads">Their capacitance together, of those whose value is known.</param>
public sealed record SupplyRail(INet Net, double? Volts, IReadOnlyList<INetlistPart> Sources, IReadOnlyList<INetlistPart> Loads, IReadOnlyList<INetlistPart> Capacitors, double Farads)
{
    /// <inheritdoc/>
    public override string ToString() =>
        $"{Net.Name}{(Volts is { } v ? $" ({v:0.##} V)" : "")}: {(Sources.Count == 0 ? "" : $"from {string.Join(", ", Sources.Select(s => s.Designator))}, ")}{Loads.Count} loads, {Capacitors.Count} capacitors, {Farads * 1e6:0.##} µF";
}

/// <summary>A signal from end to end, through the resistors and capacitors in its way.</summary>
/// <param name="Nets">Its nets, in no order.</param>
/// <param name="Through">The small parts between them.</param>
/// <param name="Ends">The pins of chips, transistors and connectors on it.</param>
public sealed record SignalPath(IReadOnlyList<INet> Nets, IReadOnlyList<INetlistPart> Through, IReadOnlyList<INetPin> Ends);

/// <summary>Signals that go the same way, and so are best planned and routed together.</summary>
/// <param name="Between">The parts, or the sheets, they all go between.</param>
/// <param name="Paths">The signals.</param>
/// <param name="ByParts">Whether they join the same parts; when not, the same sheets.</param>
public sealed record NetBundle(IReadOnlyList<string> Between, IReadOnlyList<SignalPath> Paths, bool ByParts)
{
    /// <inheritdoc/>
    public override string ToString() => $"{string.Join(" to ", Between)}: {Paths.Count} signals";
}

/// <summary>What to correct in what a <see cref="DesignIntent"/> would read by itself.</summary>
public sealed record IntentOptions
{
    /// <summary>Tells kinds of parts; null, or a null answer, for <see cref="PartKinds.Of"/>.</summary>
    public Func<INetlistPart, PartKind?>? Kind { get; init; }

    /// <summary>Tells what nets are for, of which only <see cref="NetRole.Power"/>, <see cref="NetRole.Ground"/> and <see cref="NetRole.Signal"/> count; null, or a null answer, for what the schematic tells.</summary>
    public Func<INet, NetRole?>? Role { get; init; }

    /// <summary>Small parts and the part each belongs to, by designator; an empty text for a part that belongs to none.</summary>
    public IReadOnlyDictionary<string, string> Attach { get; init; } = new Dictionary<string, string>();

    /// <summary>How many signals have to go the same way to be a bundle.</summary>
    public int BundleOf { get; init; } = 3;
}

/// <summary>
/// What a design's schematics tell of how it is to be laid out, by the way circuits are drawn: which small parts belong at which
/// pins, which loops are to be tight, what the supplies feed, and which signals go together.
/// </summary>
/// <remarks>
/// It is worked out from the circuit and the drawing, so it can be wrong where a drawing is unusual. Every answer tells what it
/// rests on (<see cref="Evidence"/>), and <see cref="IntentOptions"/> corrects it.
/// </remarks>
public sealed class DesignIntent
{
    private readonly INetlist _list;
    private readonly Dictionary<string, INetlistPart> _parts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<INetlistPart, PartKind> _kinds = [];
    private readonly Dictionary<INet, NetRole> _roles = [];
    private readonly Dictionary<INetPin, INet> _netOf = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<INetPin, INetlistPart> _partOf = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<INetlistPart, List<INet>> _netsOf = [];
    private readonly Dictionary<INetPin, INetPin> _across = new(ReferenceEqualityComparer.Instance);

    private DesignIntent(INetlist list, IntentOptions options)
    {
        _list = list;
        foreach (var net in list.Nets)
            foreach (var pin in net.Pins) _netOf[pin] = net;
        foreach (var part in list.Parts)
        {
            _parts.TryAdd(part.Designator, part);
            _kinds[part] = options.Kind?.Invoke(part) ?? PartKinds.Of(part);
            _netsOf[part] = part.Pins.Select(p => _netOf.GetValueOrDefault(p)).OfType<INet>().Distinct().ToList();
            foreach (var pin in part.Pins) _partOf[pin] = part;
        }
        foreach (var part in list.Parts)
            // A part of two nets joins them whatever its pins are; of the others, only arrays and chokes do.
            if (_netsOf[part].Count == 2 && _kinds[part] is PartKind.Resistor or PartKind.Capacitor or PartKind.Inductor)
            {
                var ends = _netsOf[part].Select(n => part.Pins.First(p => _netOf.GetValueOrDefault(p) == n)).ToList();
                (_across[ends[0]], _across[ends[1]]) = (ends[1], ends[0]);
            }
            else foreach (var (a, b) in PartKinds.Channels(part)) (_across[a], _across[b]) = (b, a);
        foreach (var net in list.Nets) _roles[net] = options.Role?.Invoke(net) ?? (IsGround(net) ? NetRole.Ground : NetRole.Signal);
        foreach (var net in list.Nets.Where(n => _roles[n] == NetRole.Signal && options.Role?.Invoke(n) is null && IsSupply(n)).ToList()) _roles[net] = NetRole.Power;
        // What is behind a fuse, or behind an inductor and held up by a capacitor, is a supply as well.
        var joins = list.Parts.Where(p => _netsOf[p].Count == 2 && (_kinds[p] == PartKind.Inductor || PartKinds.IsFuse(p))).ToList();
        for (var more = true; more;)
        {
            more = false;
            foreach (var part in joins)
                foreach (var (from, to) in new[] { (_netsOf[part][0], _netsOf[part][1]), (_netsOf[part][1], _netsOf[part][0]) })
                    if (_roles[from] == NetRole.Power && _roles[to] == NetRole.Signal && options.Role?.Invoke(to) is null && (_kinds[part] != PartKind.Inductor || IsHeldUp(to)))
                    {
                        _roles[to] = NetRole.Power;
                        more = true;
                    }
        }

        Loops = FindLoops();
        Attachments = FindAttachments(options);
        Rails = FindRails();
        Bundles = FindBundles(Math.Max(2, options.BundleOf));
    }

    /// <summary>The loops to be kept tight.</summary>
    public IReadOnlyList<SwitchingLoop> Loops { get; }

    /// <summary>The small parts and where they belong, those at pins before those behind them.</summary>
    public IReadOnlyList<Attachment> Attachments { get; }

    /// <summary>The supplies, those with the most capacitance first.</summary>
    public IReadOnlyList<SupplyRail> Rails { get; }

    /// <summary>The signals that go together, the largest groups first.</summary>
    public IReadOnlyList<NetBundle> Bundles { get; }

    /// <summary>Reads a design.</summary>
    /// <param name="list">What its schematics join.</param>
    /// <param name="options">Corrections; null for none.</param>
    /// <returns>What it tells.</returns>
    public static DesignIntent Read(INetlist list, IntentOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(list);
        return new DesignIntent(list, options ?? new IntentOptions());
    }

    /// <summary>What kind of component a part was taken for.</summary>
    /// <param name="part">The part, of the design read.</param>
    /// <returns>Its kind.</returns>
    public PartKind KindOf(INetlistPart part) => _kinds.GetValueOrDefault(part);

    /// <summary>What a net was taken to be for: a supply, a ground or a signal.</summary>
    /// <param name="net">The net, of the design read.</param>
    /// <returns>Its role.</returns>
    public NetRole RoleOf(INet net) => _roles.GetValueOrDefault(net);

    /// <summary>The netlist it was read from.</summary>
    public INetlist Netlist => _list;

    /// <summary>
    /// The voltages a net goes between, against ground: twice the same for a steady one. A supply's is what its directive or its name
    /// gives; a net that switches between a supply and ground has both; what an inductor or a fuse joins to a steady one has the same.
    /// </summary>
    /// <param name="net">The net, of the design read.</param>
    /// <returns>The lowest and the highest; null when the schematics do not tell.</returns>
    public (double Low, double High)? VoltageOf(INet net) => (_volts ??= Voltages(new Dictionary<INet, double>())).TryGetValue(net, out var range) ? range : null;

    private Dictionary<INet, (double Low, double High)>? _volts;

    private Dictionary<INet, INet>? _riding;

    /// <summary>
    /// The nets that ride on one that swings, with the net they ride on: what a bootstrap capacitor holds above it, and the gate of the
    /// transistor that pulls it up. They go as high as it does and stay near it.
    /// </summary>
    public IReadOnlyDictionary<INet, INet> Riding => _riding ??= FindRiding();

    private Dictionary<INet, INet> FindRiding()
    {
        var riding = new Dictionary<INet, INet>();
        foreach (var loop in Loops)
        {
            bool IsFree(INet? net) => net is not null && net != loop.Node && net != loop.Output && _roles[net] is not (NetRole.Ground or NetRole.Power) && !Loops.Any(l => l.Node == net);
            foreach (var net in On(loop.Node, PartKind.Capacitor).Select(c => Across(c, loop.Node)))
                if (IsFree(net) && On(net!, PartKind.Chip).Any()) riding.TryAdd(net!, loop.Node);
            foreach (var gate in loop.Switches.Where(s => _kinds[s] == PartKind.Transistor && s.Pins.Any(p => PartKinds.IsSource(p) && _netOf.GetValueOrDefault(p) == loop.Node))
                .SelectMany(s => s.Pins.Where(PartKinds.IsGate)).Select(p => _netOf.GetValueOrDefault(p)))
            {
                if (!IsFree(gate)) continue;
                riding.TryAdd(gate!, loop.Node);
                foreach (var before in On(gate!, PartKind.Resistor).Select(r => Across(r, gate!)))
                    if (IsFree(before) && On(before!, PartKind.Chip).Any()) riding.TryAdd(before!, loop.Node);
            }
        }
        return riding;
    }

    // What drives a gate, above the source.
    private const double GateVolts = 15;

    // The voltages of nets, some of them given by someone who knows better than the drawing.
    internal Dictionary<INet, (double Low, double High)> Voltages(IReadOnlyDictionary<INet, double> given)
    {
        var volts = new Dictionary<INet, (double Low, double High)>();
        foreach (var net in _list.Nets)
            if (given.TryGetValue(net, out var better)) volts[net] = (better, better);
            else if (net.Directives.FirstOrDefault(d => d.Voltage is not null)?.Voltage is { } told) volts[net] = (told, told);
            else if (_roles[net] == NetRole.Ground) volts[net] = (0, 0);
            else if (_roles[net] == NetRole.Power && PartKinds.VoltsOf(net.Name) is { } named) volts[net] = (named, named);

        // An output before its converter's node is known, and a node after its supply.
        var nodes = Loops.Select(l => l.Node).ToHashSet();
        var joins = _list.Parts.Where(p => _netsOf[p].Count == 2 && (_kinds[p] == PartKind.Inductor || PartKinds.IsFuse(p))).Select(p => _netsOf[p]).ToList();
        for (var more = true; more;)
        {
            more = false;
            foreach (var pair in joins)
                foreach (var (from, to) in new[] { (pair[0], pair[1]), (pair[1], pair[0]) })
                    if (!nodes.Contains(from) && !nodes.Contains(to) && volts.TryGetValue(from, out var v) && v.Low == v.High && v.High != 0) more |= volts.TryAdd(to, v);
            foreach (var loop in Loops)
                if (!volts.ContainsKey(loop.Node) && volts.TryGetValue(loop.Supply, out var supply))
                {
                    var back = volts.GetValueOrDefault(loop.Return);
                    volts[loop.Node] = (Math.Min(supply.Low, back.Low), Math.Max(supply.High, back.High));
                    more = true;
                }
        }
        foreach (var (net, node) in Riding)
            if (volts.TryGetValue(node, out var on)) volts.TryAdd(net, (on.Low, on.High + GateVolts));
        return volts;
    }

    /// <summary>The net a pin is on.</summary>
    /// <param name="pin">The pin, of the design read.</param>
    /// <returns>Its net; null when it is on none.</returns>
    public INet? NetOf(INetPin pin) => _netOf.GetValueOrDefault(pin);

    private PartKind KindOf(INetPin pin) => _partOf.TryGetValue(pin, out var part) ? _kinds[part] : PartKind.Other;

    // The parts of a kind on a net.
    private IEnumerable<INetlistPart> On(INet net, PartKind kind) => net.Pins.Where(p => KindOf(p) == kind).Select(p => _partOf[p]).Distinct();

    private List<INetPin> PinsOn(INetlistPart part, INet net) => part.Pins.Where(p => _netOf.GetValueOrDefault(p) == net).ToList();

    private bool IsGrounded(INetlistPart part) => _netsOf[part].Any(n => _roles[n] == NetRole.Ground);

    // Where a signal goes on to from a net, through each small part in its way, with the pins it enters and leaves that by. A part
    // between two nets that end at the same part is in no signal's way: it joins the two of a pair, or feeds something back.
    internal IEnumerable<(INetPin In, INetPin Out, INet Net)> Onward(INet net)
    {
        foreach (var pin in net.Pins)
            if (_across.TryGetValue(pin, out var other) && _netOf.GetValueOrDefault(other) is { } next && next != net && _roles[next] == NetRole.Signal && !Ends(net).Intersect(Ends(next)).Any())
                yield return (pin, other, next);
        IEnumerable<INetlistPart> Ends(INet n) => n.Pins.Where(IsEnd).Select(p => _partOf[p]);
    }

    // What a signal ends at.
    internal bool IsEnd(INetPin pin) => IsAnchor(pin) && !_across.ContainsKey(pin);

    // The pin a small part joins one of its pins to; null when it is in nothing's way.
    internal INetPin? Across(INetPin pin) => _across.GetValueOrDefault(pin);

    internal INetlistPart PartOf(INetPin pin) => _partOf[pin];

    // Parts that others gather round.
    private bool IsAnchor(INetPin pin) => KindOf(pin) is PartKind.Chip or PartKind.Transistor or PartKind.Connector;

    private static bool IsSmall(PartKind kind) => kind is PartKind.Capacitor or PartKind.Resistor or PartKind.Inductor or PartKind.Diode or PartKind.Crystal;

    private static double? VoltsOf(INet net) => net.Directives.FirstOrDefault(d => d.Voltage is not null)?.Voltage ?? PartKinds.VoltsOf(net.Name);

    private static bool IsGround(INet net) => net.Directives.Any(d => d.Voltage == 0) || BoardRules.IsNamedGround(net.Name) && (net.HasPowerSymbol || net.Pins.Count > 2);

    // A power symbol is also drawn for a signal that goes everywhere, so something else has to tell a supply as well.
    private bool IsSupply(INet net) => net.Directives.Any(d => d.Voltage is not null)
        || net.HasPowerSymbol && (PartKinds.VoltsOf(net.Name) is not null || net.Name.TrimStart('+', '-').StartsWith('V') || IsHeldUp(net));

    private bool IsHeldUp(INet net) => On(net, PartKind.Capacitor).Any(IsGrounded);

    private static double SheetDistance(INetPin a, INetPin b) => a.Sheet == b.Sheet
        ? Math.Sqrt(Math.Pow((a.Location.X - b.Location.X).ToMm(), 2) + Math.Pow((a.Location.Y - b.Location.Y).ToMm(), 2)) : double.MaxValue;

    private static readonly Comparer<string> Natural = Comparer<string>.Create(BoardChannels.Natural);

    // Capacitors of the two nets that wires join to one of the pins are the pins' own. Where there are none, all that lie between
    // the two nets serve them, wherever they are drawn.
    private (List<INetlistPart> Capacitors, Evidence Evidence) CapacitorsAt(INet supply, INet back, IReadOnlyCollection<INetPin> pins)
    {
        var all = On(supply, PartKind.Capacitor).Where(c => _netsOf[c].Contains(back)).OrderBy(c => PartKinds.Farads(c) ?? double.MaxValue).ThenBy(c => c.Designator, Natural).ToList();
        var groups = pins.Where(p => _netOf[p] == supply).Select(p => p.WireGroup).ToHashSet();
        var drawn = all.Where(c => PinsOn(c, supply).Any(p => groups.Contains(p.WireGroup))).ToList();
        return drawn.Count > 0 ? (drawn, Evidence.Drawn) : (all, Evidence.Circuit);
    }

    private INet? Across(INetlistPart part, INet from) => _netsOf[part].Count == 2 ? _netsOf[part].FirstOrDefault(n => n != from) : null;

    private List<SwitchingLoop> FindLoops()
    {
        var loops = new List<SwitchingLoop>();
        foreach (var node in _list.Nets.Where(n => _roles[n] == NetRole.Signal && n.Pins.Count >= 2 && !IsHeldUp(n)))
            if ((HalfBridge(node) ?? Converter(node)) is { } loop) loops.Add(loop);
        return loops;
    }

    // Two transistors one above the other, the node between them.
    private SwitchingLoop? HalfBridge(INet node)
    {
        var there = On(node, PartKind.Transistor).Where(t => t.Pins.Any(p => Carries(p) && _netOf.GetValueOrDefault(p) == node))
            .Select(t => (Part: t, Across: t.Pins.Where(Carries).Select(p => _netOf.GetValueOrDefault(p)).OfType<INet>().FirstOrDefault(n => n != node))).ToList();
        var high = there.FirstOrDefault(t => t.Across is { } n && _roles[n] == NetRole.Power);
        var low = there.FirstOrDefault(t => t.Across is { } n && _roles[n] == NetRole.Ground);
        if (high.Part is null || low.Part is null) return null;

        // The capacitors may be drawn at the chip that drives the two.
        var drivers = new[] { high.Part, low.Part }.SelectMany(t => t.Pins).Where(p => !Carries(p)).Select(p => _netOf.GetValueOrDefault(p)).OfType<INet>()
            .SelectMany(g => On(g, PartKind.Resistor).Select(r => Across(r, g)).OfType<INet>().Append(g)).Where(n => _roles[n] == NetRole.Signal && n != node)
            .SelectMany(n => On(n, PartKind.Chip)).Distinct().ToList();
        var inductor = On(node, PartKind.Inductor).FirstOrDefault(l => Across(l, node) is not null);
        return Loop(node, high.Across!, low.Across!, [high.Part, low.Part], drivers, inductor, null);

        static bool Carries(INetPin pin) => PartKinds.IsDrain(pin) || PartKinds.IsSource(pin);
    }

    // A chip and an inductor on a net that nothing holds up.
    private SwitchingLoop? Converter(INet node)
    {
        var inductor = On(node, PartKind.Inductor).FirstOrDefault(l => Across(l, node) is not null);
        var chip = On(node, PartKind.Chip).FirstOrDefault(IsGrounded);
        if (inductor is null || chip is null) return null;

        // The pin's name tells, as the inductor's other end may be at the chip as well. Without a name the value has to: the coils
        // of radio circuits are much smaller.
        var names = PinsOn(chip, node).Select(p => p.PinName).Where(IsTelling).ToList();
        if (names.Count > 0 ? !names.Any(n => SwitchNames.Any(s => n!.Contains(s, StringComparison.OrdinalIgnoreCase)) || n!.ToUpperInvariant() is "L" or "L1" or "L2" or "PH") : PartKinds.Henries(inductor) is not >= 90e-9) return null;

        var beyond = Across(inductor, node)!;
        var ground = _netsOf[chip].Where(n => _roles[n] == NetRole.Ground).MaxBy(n => PinsOn(chip, n).Count)!;
        var diodes = On(node, PartKind.Diode).Where(d => Across(d, node) is not null).ToList();
        var rectifier = diodes.FirstOrDefault(d => Across(d, node) is { } n && _roles[n] != NetRole.Ground && IsHeldUp(n));
        var supplies = _netsOf[chip].Where(n => n != beyond && n != node && _roles[n] == NetRole.Power && (rectifier is null || n != Across(rectifier, node)))
            .Select(n => (Net: n, Named: InputPins(chip, n).Count > 0, At: CapacitorsAt(n, ground, InputPins(chip, n) is { Count: > 0 } named ? named : PinsOn(chip, n)))).Where(s => s.At.Capacitors.Count > 0)
            .OrderByDescending(s => s.Named).ThenBy(s => s.At.Evidence).ThenByDescending(s => s.At.Capacitors.Sum(c => PartKinds.Farads(c) ?? 0)).Select(s => s.Net).ToList();

        // A step-up converter switches its output, by way of a diode or a switch of the chip's own; any other its input.
        if (_roles[beyond] != NetRole.Ground)
        {
            if (rectifier is not null) return Loop(node, Across(rectifier, node)!, ground, [chip, rectifier], [], inductor, rectifier);
            if (!IsFedBack(beyond, chip) && supplies.FirstOrDefault(n => IsFedBack(n, chip)) is { } raised) return Loop(node, raised, ground, [chip], [], inductor, chip);
        }
        return supplies.Count == 0 ? null : Loop(node, supplies[0], ground, [chip, .. diodes.Where(d => d == rectifier || Across(d, node) == ground)], [], inductor, rectifier);
    }

    // The pins whose name says that a converter runs from them, which a chip with several supplies has.
    private List<INetPin> InputPins(INetlistPart chip, INet net) =>
        PinsOn(chip, net).Where(p => p.PinName is { } n && (n.Contains("VIN", StringComparison.OrdinalIgnoreCase) || n.Contains("SMPS", StringComparison.OrdinalIgnoreCase))).ToList();

    private static readonly string[] SwitchNames = ["SW", "LX", "PHASE", "SMPS"];

    private static readonly string[] FeedbackNames = ["FB", "ADJ", "SENSE", "SNS", "FEEDBACK", "SET"];

    // Whether a pin's name says more than its number does.
    private static bool IsTelling(string? name) => name is not null && name.Any(char.IsLetter);

    // Whether a divider takes the net to a pin of the chip that watches it. Dividers also turn chips on, and set what they start as.
    private bool IsFedBack(INet net, INetlistPart chip) => On(net, PartKind.Resistor).SelectMany(r => _netsOf[r])
        .Any(n => n != net && _roles[n] == NetRole.Signal && On(n, PartKind.Resistor).Any(IsGrounded)
            && PinsOn(chip, n).Any(p => !IsTelling(p.PinName) || FeedbackNames.Any(f => p.PinName!.Contains(f, StringComparison.OrdinalIgnoreCase))));

    // The loop, with what comes out of it: through a diode or the chip when that is where the current leaves, or else the inductor.
    private SwitchingLoop? Loop(INet node, INet supply, INet back, IReadOnlyList<INetlistPart> switches, IReadOnlyList<INetlistPart> drivers, INetlistPart? inductor, INetlistPart? exit)
    {
        List<INetPin> On3(IEnumerable<INetlistPart> parts) => parts.SelectMany(s => s.Pins).Where(p => _netOf.GetValueOrDefault(p) is { } n && (n == node || n == supply || n == back)).ToList();
        var pins = On3(switches);
        var inputs = switches.SelectMany(s => InputPins(s, supply)).ToList();
        var (capacitors, evidence) = CapacitorsAt(supply, back, inputs.Count > 0 ? inputs : [.. pins, .. On3(drivers)]);
        if (capacitors.Count == 0) return null;

        INetlistPart? shunt = null;
        INet? output = null;
        if (exit is not null) output = _kinds[exit] == PartKind.Diode ? Across(exit, node) : supply;
        else if (inductor is not null && Across(inductor, node) is { } beyond && _roles[beyond] != NetRole.Ground)
        {
            exit = inductor;
            if (IsHeldUp(beyond)) output = beyond;
            else if (On(beyond, PartKind.Resistor).FirstOrDefault(r => Across(r, beyond) is { } n && _roles[n] == NetRole.Power && IsHeldUp(n)) is { } r) (shunt, output, exit) = (r, Across(r, beyond), r);
        }
        var made = output is null || output == supply ? [] : CapacitorsAt(output, back, PinsOn(exit!, output)) is (var c, Evidence.Drawn) ? c : [];
        return new SwitchingLoop(node, supply, back, switches, pins, capacitors, evidence) { Inductor = inductor, Shunt = shunt, Output = output, OutputCapacitors = made };
    }

    private List<Attachment> FindAttachments(IntentOptions options)
    {
        var found = new Dictionary<INetlistPart, Attachment>();
        var small = _list.Parts.Where(p => IsSmall(_kinds[p]) && _netsOf[p].Count >= 2).ToList();
        foreach (var loop in Loops)
        {
            if (loop.Evidence == Evidence.Drawn && loop.Switches.FirstOrDefault(s => PinsOn(s, loop.Supply).Count > 0) is { } at)
                foreach (var c in loop.Capacitors) found.TryAdd(c, new Attachment(c, at, PinsOn(at, loop.Supply), loop.Supply, AttachmentKind.Decoupling, Evidence.Drawn, 1));
            // The inductor goes to the switch that has most pins at the node, and what measures its current to the inductor.
            if (loop.Inductor is { } coil && loop.Switches.MaxBy(s => PinsOn(s, loop.Node).Count) is { } swings)
            {
                found.TryAdd(coil, new Attachment(coil, swings, PinsOn(swings, loop.Node), loop.Node, AttachmentKind.Power, Evidence.Circuit, 1));
                if (loop.Shunt is { } shunt && Across(coil, loop.Node) is { } between) found.TryAdd(shunt, new Attachment(shunt, coil, PinsOn(coil, between), between, AttachmentKind.Power, Evidence.Circuit, 2));
            }
            foreach (var d in loop.Switches.Where(s => _kinds[s] == PartKind.Diode))
                if (loop.Switches.FirstOrDefault(s => s != d && PinsOn(s, loop.Node).Count > 0) is { } beside) found.TryAdd(d, new Attachment(d, beside, PinsOn(beside, loop.Node), loop.Node, AttachmentKind.Power, Evidence.Circuit, 1));
            var exit = loop.Shunt ?? loop.Switches.FirstOrDefault(s => _kinds[s] == PartKind.Diode && _netsOf[s].Contains(loop.Output!)) ?? loop.Inductor;
            foreach (var c in loop.OutputCapacitors) found.TryAdd(c, new Attachment(c, exit!, PinsOn(exit!, loop.Output!), loop.Output!, AttachmentKind.Output, Evidence.Drawn, 1));
        }
        var shared = Loops.Where(l => l.Evidence != Evidence.Drawn).SelectMany(l => l.Capacitors).ToHashSet();
        foreach (var part in small)
        {
            if (options.Attach.TryGetValue(part.Designator, out var told))
            {
                found.Remove(part);
                if (_parts.TryGetValue(told, out var anchor)) found[part] = Told(part, anchor);
            }
            else if (!found.ContainsKey(part) && AtAnchor(part) is { } direct && (direct.Evidence == Evidence.Drawn || !shared.Contains(part))) found[part] = direct;
        }

        // What hangs behind one that is placed goes with it, as a capacitor and a resistor in a row do.
        for (var steps = 2; steps <= 5; steps++)
        {
            var next = small.Where(p => !found.ContainsKey(p) && !shared.Contains(p) && !options.Attach.ContainsKey(p.Designator)).Select(p => Behind(p, steps)).OfType<Attachment>().ToList();
            foreach (var a in next) found[a.Part] = a;
        }
        return found.Values.OrderBy(a => a.Steps).ThenBy(a => a.Anchor.Designator, Natural).ThenBy(a => a.Part.Designator, Natural).ToList();

        Attachment? Behind(INetlistPart part, int steps) =>
            _netsOf[part].Where(n => _roles[n] == NetRole.Signal && n.Pins.Count <= 8).OrderBy(n => n.Pins.Count)
                .SelectMany(n => n.Pins.Select(p => _partOf.GetValueOrDefault(p)).Where(p => p is not null && p != part && found.TryGetValue(p, out var a) && a.Steps == steps - 1).Select(p => (Net: n, At: found[p!])))
                .Select(x => new Attachment(part, x.At.Anchor, x.At.Pins, x.Net, AttachmentKind.Support, x.At.Evidence, steps)).FirstOrDefault();
    }

    private Attachment Told(INetlistPart part, INetlistPart anchor)
    {
        var net = _netsOf[part].OrderByDescending(n => PinsOn(anchor, n).Count > 0).ThenBy(n => _roles[n] == NetRole.Ground).ThenBy(n => n.Pins.Count).First();
        return new Attachment(part, anchor, PinsOn(anchor, net), net, KindFor(part, anchor, net), Evidence.Told, 1);
    }

    private AttachmentKind KindFor(INetlistPart part, INetlistPart anchor, INet net)
    {
        var others = _netsOf[part].Where(n => n != net).ToList();
        if (_kinds[part] == PartKind.Diode && _kinds[anchor] == PartKind.Connector) return AttachmentKind.Protection;
        if (_roles[net] == NetRole.Power) return _kinds[part] == PartKind.Capacitor && IsGrounded(part) ? AttachmentKind.Decoupling : AttachmentKind.Support;
        if (IsInTheWay(part)) return AttachmentKind.Series;
        return _kinds[part] == PartKind.Resistor && others.All(n => _roles[n] != NetRole.Signal) && net.Pins.Any(p => IsAnchor(p) && _partOf[p] != anchor) ? AttachmentKind.Pull : AttachmentKind.Support;
    }

    // Whether a part is between two signals, with different parts at either.
    private bool IsInTheWay(INetlistPart part) => _kinds[part] is PartKind.Resistor or PartKind.Capacitor or PartKind.Inductor && _netsOf[part] is [var a, var b]
        && _roles[a] == NetRole.Signal && _roles[b] == NetRole.Signal && Ends(a) is { Count: > 0 } one && Ends(b) is { Count: > 0 } other && !one.Overlaps(other);

    private HashSet<INetlistPart> Ends(INet net) => net.Pins.Where(IsAnchor).Select(p => _partOf[p]).ToHashSet();

    // How likely a pin is to be what a signal comes from: 0 when it says so, 2 when it says that the signal goes into it.
    private int Drive(INetPin pin)
    {
        if (KindOf(pin) == PartKind.Transistor && !PartKinds.IsDrain(pin) && !PartKinds.IsSource(pin)) return 2;
        if (pin.ElectricalType is PinElectricalType.Output or PinElectricalType.TriState or PinElectricalType.OpenCollector or PinElectricalType.OpenEmitter or PinElectricalType.PowerOut) return 0;
        if (pin.ElectricalType is PinElectricalType.Input or PinElectricalType.PowerIn) return 2;
        if (pin.PinName is not { } name) return 1;
        return OutputNames.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase)) || name.Trim('0', '1', '2', '3', '4', '5', '6', '7', '8', '9') is "Y" or "Q" ? 0 : InputNames.Any(n => name.StartsWith(n, StringComparison.OrdinalIgnoreCase)) ? 2 : 1;
    }

    private static readonly string[] OutputNames = ["OUT", "TX", "SDO"];
    private static readonly string[] InputNames = ["IN", "RX", "SDI", "DIN"];

    // Which part a small one is at. What guards a signal is at the connector, and what is in its way at the end that drives it.
    // Otherwise a signal tells more than a supply that goes everywhere does, wires more than names, and few pins more than many;
    // among several, the nearest on the sheet.
    private Attachment? AtAnchor(INetlistPart part)
    {
        Attachment? best = null;
        var least = (int.MaxValue, 0, 0, 0, 0.0);
        var series = IsInTheWay(part);
        foreach (var own in part.Pins)
        {
            if (!_netOf.TryGetValue(own, out var net) || _roles[net] == NetRole.Ground) continue;
            var supply = _roles[net] == NetRole.Power;
            foreach (var anchor in net.Pins.Where(IsAnchor).GroupBy(p => _partOf[p]))
            {
                var wired = anchor.Where(p => p.WireGroup == own.WireGroup).ToList();
                var sheet = anchor.Where(p => p.Sheet == own.Sheet).ToList();
                var few = !supply && net.Pins.Count <= 8;
                if (wired.Count == 0 && sheet.Count == 0 && !few) continue;
                var evidence = wired.Count > 0 ? Evidence.Drawn : few ? Evidence.Circuit : Evidence.Sheet;
                var pins = wired.Count > 0 ? wired : sheet.Count > 0 ? sheet : anchor.ToList();
                var outside = _kinds[anchor.Key] == PartKind.Connector;
                var place = _kinds[part] == PartKind.Diode ? outside ? 0 : 1 : series ? pins.Min(Drive) * 2 + (outside ? 1 : 0) : 0;
                var rank = (place, (int)evidence * 2 + (supply ? 1 : 0), outside ? 1 : 0, net.Pins.Count, pins.Min(p => SheetDistance(own, p)));
                if (rank.CompareTo(least) >= 0) continue;
                least = rank;
                best = new Attachment(part, anchor.Key, pins, net, KindFor(part, anchor.Key, net), evidence, 1);
            }
        }
        return best;
    }

    private List<SupplyRail> FindRails()
    {
        var made = Loops.Where(l => l.Output is not null).ToLookup(l => l.Output!, l => l.Switches[0]);
        var taken = Loops.Where(l => l.Output != l.Supply).SelectMany(l => l.Switches.Select(s => (l.Supply, s))).ToHashSet();
        var rails = new List<SupplyRail>();
        foreach (var net in _list.Nets.Where(n => _roles[n] == NetRole.Power))
        {
            var capacitors = On(net, PartKind.Capacitor).Where(IsGrounded).ToList();
            var there = net.Pins.Where(IsAnchor).GroupBy(p => _partOf[p]).ToList();
            var sources = made[net].Concat(there.Where(g => _kinds[g.Key] == PartKind.Chip && !taken.Contains((net, g.Key)) && (g.Any(IsOutput) || IsFedBack(net, g.Key))).Select(g => g.Key)).Distinct().ToList();
            rails.Add(new SupplyRail(net, VoltsOf(net), sources,
                there.Select(g => g.Key).Except(sources).ToList(), capacitors, capacitors.Sum(c => PartKinds.Farads(c) ?? 0)));
        }
        return rails.OrderByDescending(r => r.Farads).ThenBy(r => r.Net.Name, StringComparer.OrdinalIgnoreCase).ToList();

        static bool IsOutput(INetPin pin) => pin.ElectricalType == PinElectricalType.PowerOut
            || pin.PinName is { } n && n.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9').ToUpperInvariant() is "OUT" or "VOUT" or "OUTP" or "OUTN" or "VREG";
    }

    private List<NetBundle> FindBundles(int least)
    {
        // Signals, joined through what is in their way.
        var seen = new HashSet<INet>();
        var paths = new List<SignalPath>();
        foreach (var start in _list.Nets.Where(n => _roles[n] == NetRole.Signal))
        {
            if (!seen.Add(start)) continue;
            var nets = new List<INet> { start };
            var through = new List<INetlistPart>();
            for (var i = 0; i < nets.Count; i++)
                foreach (var (pin, _, next) in Onward(nets[i]))
                {
                    if (!seen.Add(next)) continue;
                    if (!through.Contains(_partOf[pin])) through.Add(_partOf[pin]);
                    nets.Add(next);
                }
            paths.Add(new SignalPath(nets, through, nets.SelectMany(n => n.Pins).Where(IsEnd).ToList()));
        }

        var bundles = new List<NetBundle>();
        var rest = new List<SignalPath>();
        foreach (var group in paths.Select(p => (Path: p, Between: Names(p.Ends.Select(e => e.Designator)))).Where(p => p.Between.Count is >= 2 and <= 6).GroupBy(p => string.Join('|', p.Between)))
        {
            if (group.Count() >= least) bundles.Add(new NetBundle(group.First().Between, group.Select(p => p.Path).ToList(), true));
            else rest.AddRange(group.Select(p => p.Path));
        }
        foreach (var group in rest.Select(p => (Path: p, Between: Names(p.Ends.Select(e => _list.Sheets[e.Sheet].Path)))).Where(p => p.Between.Count == 2).GroupBy(p => string.Join('|', p.Between)).Where(g => g.Count() >= least))
            bundles.Add(new NetBundle(group.First().Between, group.Select(p => p.Path).ToList(), false));
        return bundles.OrderByDescending(b => b.Paths.Count).ThenBy(b => b.Between[0], StringComparer.OrdinalIgnoreCase).ToList();

        static List<string> Names(IEnumerable<string> names) => names.Distinct(StringComparer.OrdinalIgnoreCase).Order(Natural).ToList();
    }
}
