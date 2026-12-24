using System.Globalization;
using System.Text.RegularExpressions;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Nets;

namespace OriginalCircuit.Eda.Layout;

// Follows supplies from what makes them, through what they pass, to what draws from them, and adds up from there back.
internal sealed partial class PowerTreeReader
{
    private const double MostInSeries = 0.5;        // ohms: a resistor of more than that is no way for a supply
    private const double WorthTelling = 1.02;

    // What makes a supply. Where current comes in to its output, and where it draws it from its input, are not always the same part.
    private sealed record Source(INetlistPart Maker, INetlistPart At, INet Output, INetlistPart Drawer, INet? Input, bool Switches)
    {
        public SwitchingLoop? Loop { get; init; }

        // Of a drive, how many half bridges its current goes by in turn; 0 for what makes a supply.
        public int Legs { get; init; }
    }

    // A part a supply goes on through.
    private sealed record Link(INetlistPart Part, INet A, INet B)
    {
        public INet Beyond(INet from) => from == A ? B : A;
    }

    // Nets joined by ferrites, fuses and shunts: one supply.
    private sealed class Supply
    {
        public List<INet> Nets { get; } = [];
        public List<Source> Sources { get; } = [];
        public List<INetlistPart> Entries { get; } = [];                                    // connectors it comes in by
        public List<(INetlistPart Part, Supply From, INet Before, INet Behind)> Feeds { get; } = [];     // diodes and transistors it comes in by
        public bool IsFed => Sources.Count + Entries.Count + Feeds.Count > 0;
        public Dictionary<INet, List<SupplyLoad>> Loads { get; } = [];
        public Dictionary<INet, List<INetlistPart>> Untold { get; } = [];
        public double? Total { get; set; }
        public double Rest { get; set; }
        public bool IsOpen { get; set; }
    }

    private readonly DesignIntent _intent;
    private readonly PowerTreeOptions _options;
    private readonly Dictionary<INetlistPart, List<(string? Of, double Amperes, bool IsTold)>> _stated = [];
    private readonly Dictionary<INet, Supply> _supplyOf = [];
    private readonly List<Supply> _supplies = [];
    private readonly List<Link> _links = [];
    private readonly HashSet<INet> _asked = [];

    private readonly Dictionary<INet, (double Low, double High)> _volts;

    public PowerTreeReader(DesignIntent intent, PowerTreeOptions options)
    {
        (_intent, _options) = (intent, options);
        _volts = intent.Voltages(options.Volts.ToDictionary(v => intent.Netlist.Nets.FirstOrDefault(n => Same(n.Name, v.Key)) ?? throw new ArgumentException($"The design has no net {v.Key}."), v => v.Value));
    }

    public List<RuleRemark> Remarks { get; } = [];

    public List<SupplyFlow> Read()
    {
        ReadStated();
        var sources = FindSources();
        FindSupplies(sources);
        foreach (var s in sources) _supplyOf[s.Output].Sources.Add(s);
        FindFeeds();
        foreach (var supply in _supplies) Total(supply);
        var flows = _supplies.SelectMany(Spread).Concat(Nodes(sources)).OrderByDescending(f => f.Amperes).ThenBy(f => f.Net.Name, StringComparer.OrdinalIgnoreCase).ToList();
        CheckRatings(flows, sources);
        TellUntold(flows);
        return flows;
    }

    // ----- What is stated -----

    private void ReadStated()
    {
        foreach (var part in _intent.Netlist.Parts)
            foreach (var name in part.ParameterNames)
            {
                if (StatedName().Match(name) is not { Success: true } m || part.Parameter(name) is not { Length: > 0 } text) continue;
                var of = m.Groups[1].Success ? m.Groups[1].Value.Trim() : null;
                if (of is not null && !HasOne(part, of))
                {
                    Remarks.Add(new RuleRemark(part.Designator, $"it states {name}, and has neither a pin nor a net {of}", true));
                    continue;
                }
                if (PartKinds.Amperes(text) is not { } amperes) Remarks.Add(new RuleRemark(part.Designator, $"its {name} is {text}, which is no current such as 250mA", true));
                else State(part, of, amperes, false);
            }
        foreach (var (key, amperes) in _options.Loads)
        {
            var dot = key.IndexOf('.');
            var (name, of) = dot > 0 ? (key[..dot], key[(dot + 1)..]) : (key, null);
            var part = _intent.Netlist.Parts.FirstOrDefault(p => Same(p.Designator, name)) ?? throw new ArgumentException($"The design has no part {name}.");
            if (of is not null && !HasOne(part, of)) throw new ArgumentException($"{name} has neither a pin nor a net {of}.");
            if (!(amperes >= 0)) throw new ArgumentException($"{key} cannot draw {amperes.ToString(CultureInfo.InvariantCulture)} A.");
            State(part, of, amperes, true);
        }

        void State(INetlistPart part, string? of, double amperes, bool isTold) => (_stated.TryGetValue(part, out var those) ? those : _stated[part] = []).Add((of, amperes, isTold));
        bool HasOne(INetlistPart part, string of) => part.Pins.Any(p => IsOf(p, of));
    }

    // Whether a pin is what a name is for: its own name, its number or its net.
    private bool IsOf(INetPin pin, string of) => InterfaceFinder.Names(pin).Any(n => Same(n.TrimEnd('#'), of)) || Same(pin.PinName, of) || Same(pin.PinDesignator, of) || Same(_intent.NetOf(pin)?.Name, of);

    // What a part is stated to draw from a net, or to give to one. What is told in the options goes before the drawing, and a pin or net before the part as a whole.
    private (double Amperes, string How)? Stated(INetlistPart part, INet net, bool isOnly)
    {
        if (!_stated.TryGetValue(part, out var all)) return null;
        foreach (var isTold in new[] { true, false })
        {
            var on = all.Where(s => s.IsTold == isTold).ToList();
            // Several pins on one net each have their own; the same one named as a pin and as a net is one.
            var byPin = on.Where(s => s.Of is not null && !Same(s.Of, net.Name) && part.Pins.Any(p => _intent.NetOf(p) == net && IsOf(p, s.Of!))).ToList();
            var byNet = on.Where(s => s.Of is not null && Same(s.Of, net.Name)).ToList();
            var how = isTold ? "as given" : "stated";
            if (byNet.Count > 0) return (byNet[^1].Amperes, how);
            if (byPin.Count > 0) return (byPin.Sum(s => s.Amperes), how);
            if (isOnly && on.Where(s => s.Of is null).Select(s => (double?)s.Amperes).LastOrDefault() is { } whole) return (whole, how);
        }
        return null;
    }

    // ----- What makes supplies -----

    private List<Source> FindSources()
    {
        var sources = new List<Source>();
        foreach (var loop in _intent.Loops)
        {
            INetlistPart On(INet net) => loop.Switches.FirstOrDefault(s => _intent.PinsOn(s, net).Count > 0) ?? loop.Switches[0];
            if (loop.Inductor is null && loop.Output is null && loop.Node.Pins.Any(p => _intent.KindOf(p) == PartKind.Connector))
            {
                var bridge = On(loop.Supply);
                var legs = _intent.Loops.Count(l => l.Inductor is null && l.Output is null && l.Supply == loop.Supply && l.Return == loop.Return);
                sources.Add(new Source(bridge, bridge, loop.Node, bridge, loop.Supply, true) { Loop = loop, Legs = legs });
                continue;
            }
            if (loop.Inductor is not { } coil || loop.Output is not { } output || _intent.NetsOf(coil).FirstOrDefault(n => n != loop.Node) is not { } beyond) continue;
            var maker = loop.Switches.FirstOrDefault(s => _intent.KindOf(s) == PartKind.Chip) ?? loop.Switches[0];
            // A step-down converter gives its current by the inductor, a step-up one takes it by that, and one that turns the voltage over does neither.
            sources.Add((_intent.RoleOf(beyond) == NetRole.Ground ? new Source(maker, On(output), output, On(loop.Supply), loop.Supply, true)
                : beyond == output || loop.Shunt is not null ? new Source(maker, coil, beyond, On(loop.Supply), loop.Supply, true)
                : new Source(maker, On(output), output, coil, beyond, true)) with { Loop = loop });
        }
        foreach (var chip in _intent.Netlist.Parts.Where(p => _intent.KindOf(p) == PartKind.Chip))
        {
            var outputs = _intent.NetsOf(chip).Where(n => IsSupplyNet(n) && _intent.PinsOn(chip, n).Any(PartKinds.IsOutput))
                .Concat(_intent.Rails.Where(r => r.Sources.Contains(chip)).Select(r => r.Net)).Distinct()
                .Where(n => !sources.Any(s => s.Loop is { } l && l.Switches.Contains(chip) && (s.Output == n || l.Output == n || l.Supply == n))).ToList();
            foreach (var output in outputs)
            {
                var input = InputFor(chip, output, outputs);
                sources.Add(new Source(chip, chip, output, chip, input, IsSwitching(chip)));
            }
        }
        return sources;
    }

    // A supply, or what one is made of before its filter.
    private bool IsSupplyNet(INet net) => _intent.RoleOf(net) == NetRole.Power
        || _intent.RoleOf(net) == NetRole.Signal && net.Pins.Select(_intent.PartOf).Distinct().Any(p => Joins(p) is { } l && _intent.RoleOf(l.Beyond(net)) == NetRole.Power);

    // What a regulator runs from: the pin that is named for it, of the same number where there are several, before those that only feed its own circuits.
    private INet? InputFor(INetlistPart chip, INet output, List<INet> outputs)
    {
        var number = _intent.PinsOn(chip, output).Where(PartKinds.IsOutput).Select(p => Number(p.PinName)).FirstOrDefault(n => n.Length > 0) ?? "";
        return _intent.NetsOf(chip).Where(n => !outputs.Contains(n) && _intent.RoleOf(n) == NetRole.Power)
            .Select(n => (Net: n, Rank: _intent.PinsOn(chip, n).Min(p => p.PinName is not { } name ? 2 : PowerInput().IsMatch(name) ? 0 : Input().IsMatch(name) ? 1 : 2),
                Same: number.Length > 0 && _intent.PinsOn(chip, n).Any(p => Number(p.PinName) == number), Pins: _intent.PinsOn(chip, n).Count))
            .OrderByDescending(n => n.Same && n.Rank < 2).ThenBy(n => n.Rank).ThenByDescending(n => n.Pins).ThenBy(n => n.Net.Name, StringComparer.Ordinal).Select(n => n.Net).FirstOrDefault();

        static string Number(string? name) => name is null ? "" : string.Concat(name.Reverse().TakeWhile(char.IsAsciiDigit).Reverse());
    }

    private static bool IsSwitching(INetlistPart part) =>
        Switching().IsMatch(string.Join(" | ", new[] { part.Comment, part.Description, part.Parameter("Function"), part.Parameter("Topology"), part.Parameter("Output Type"), part.Parameter("Type") }.Where(t => t is not null)));

    // ----- What a supply is -----

    // The two nets a part joins, when a supply goes through it.
    private Link? Joins(INetlistPart part)
    {
        if (_intent.NetsOf(part) is not [var a, var b] || _intent.RoleOf(a) == NetRole.Ground || _intent.RoleOf(b) == NetRole.Ground) return null;
        var isWay = _intent.KindOf(part) switch
        {
            PartKind.Inductor => !_intent.Loops.Any(l => l.Inductor == part),
            PartKind.Resistor => PartKinds.Ohms(part) <= MostInSeries,
            _ => PartKinds.IsFuse(part) || NetTie().IsMatch(part.Designator),
        };
        return isWay ? new Link(part, a, b) : null;
    }

    private void FindSupplies(List<Source> sources)
    {
        var links = _intent.Netlist.Parts.Select(Joins).OfType<Link>().ToList();
        var nets = _intent.Netlist.Nets.Where(n => _intent.RoleOf(n) == NetRole.Power).Concat(sources.Select(s => s.Output)).Concat(sources.Select(s => s.Input).OfType<INet>()).ToHashSet();
        for (var more = true; more;)
        {
            more = false;
            foreach (var l in links)
                foreach (var (from, to) in new[] { (l.A, l.B), (l.B, l.A) })
                    if (nets.Contains(from) && !nets.Contains(to) && _intent.IsHeldUp(to)) more |= nets.Add(to);
        }
        _links.AddRange(links.Where(l => nets.Contains(l.A) && nets.Contains(l.B)));
        foreach (var start in _intent.Netlist.Nets.Where(nets.Contains))
        {
            if (_supplyOf.ContainsKey(start)) continue;
            var supply = new Supply();
            _supplies.Add(supply);
            var open = new Queue<INet>([start]);
            _supplyOf[start] = supply;
            while (open.TryDequeue(out var net))
            {
                supply.Nets.Add(net);
                foreach (var l in _links.Where(l => l.A == net || l.B == net))
                    if (_supplyOf.TryAdd(l.Beyond(net), supply)) open.Enqueue(l.Beyond(net));
            }
        }
    }

    // What nothing makes comes in by a connector, or through a diode or a transistor from another supply.
    private void FindFeeds()
    {
        foreach (var supply in _supplies.Where(s => !s.IsFed))
        {
            var connectors = supply.Nets.SelectMany(n => n.Pins).Where(p => _intent.KindOf(p) == PartKind.Connector).GroupBy(_intent.PartOf).Where(g => !_stated.ContainsKey(g.Key)).ToList();
            if (connectors.Count > 0) supply.Entries.AddRange(connectors.Where(c => c.Count() == connectors.Max(o => o.Count())).Select(c => c.Key));
            // One that states a current, where converters run from the supply, tells what comes in by it.
            else if (_supplies.SelectMany(s => s.Sources).Any(s => s.Input is { } input && supply.Nets.Contains(input))
                && supply.Nets.SelectMany(n => n.Pins.Where(p => _intent.KindOf(p) == PartKind.Connector).Select(_intent.PartOf).Distinct().Select(c => (Part: c, Brings: Stated(c, n, true)?.Amperes ?? 0)))
                    .OrderByDescending(c => c.Brings).Select(c => c.Part).FirstOrDefault() is { } entry) supply.Entries.Add(entry);
        }
        // What comes in by a connector may be no supply by its name until it is past a diode or a transistor that guards it.
        var ways = _intent.Netlist.Parts.Select(p => (Part: p, Ends: EndsOf(p))).Where(w => w.Ends.Count == 2 && w.Ends.All(n => _intent.RoleOf(n) != NetRole.Ground)).ToList();
        foreach (var (_, ends) in ways)
            foreach (var (outer, inner) in new[] { (ends[0], ends[1]), (ends[1], ends[0]) })
            {
                if (_supplyOf.ContainsKey(outer) || !_supplyOf.TryGetValue(inner, out var into) || into.IsFed) continue;
                var connectors = outer.Pins.Where(p => _intent.KindOf(p) == PartKind.Connector).Select(_intent.PartOf).Distinct().ToList();
                if (connectors.Count == 0) continue;
                var supply = _supplyOf[outer] = new Supply();
                supply.Nets.Add(outer);
                supply.Entries.AddRange(connectors);
                _supplies.Add(supply);
            }
        var gates = new List<(INetlistPart Part, INet A, INet B)>();
        foreach (var (part, ends) in ways)
        {
            if (ends is [var a, var b] && _supplyOf.TryGetValue(a, out var one) && _supplyOf.TryGetValue(b, out var other) && one != other) gates.Add((part, a, b));
        }
        for (var more = true; more;)
        {
            more = false;
            foreach (var (part, a, b) in gates)
                foreach (var (from, to) in new[] { (a, b), (b, a) })
                    if (_supplyOf[from].IsFed && !_supplyOf[to].IsFed)
                    {
                        _supplyOf[to].Feeds.Add((part, _supplyOf[from], from, to));
                        more = true;
                    }
        }
        // Several may lead from one supply to another side by side, and from several to one, of which any may have to do.
        foreach (var (part, a, b) in gates)
            foreach (var (from, to) in new[] { (a, b), (b, a) })
                if (_supplyOf[to] is { Feeds.Count: > 0 } fed && _supplyOf[from] is { IsFed: true } feeder && !fed.Feeds.Any(f => f.Part == part) && !feeder.Feeds.Any(f => f.Part == part || f.From == fed))
                    fed.Feeds.Add((part, feeder, from, to));

        // The two nets a diode or a transistor that passes a supply on is between.
        IReadOnlyList<INet> EndsOf(INetlistPart part) => _intent.KindOf(part) switch
        {
            PartKind.Diode => _intent.NetsOf(part),
            PartKind.Transistor when !_intent.Loops.Any(l => l.Switches.Contains(part)) => part.Pins.Where(p => PartKinds.IsDrain(p) || PartKinds.IsSource(p)).Select(_intent.NetOf).OfType<INet>().Distinct().ToList(),
            _ => [],
        };
    }

    // ----- Adding up -----

    // All that is drawn from a supply.
    private double Total(Supply supply)
    {
        if (supply.Total is { } known) return known;
        if (supply.IsOpen) return 0;            // it feeds itself, by way of another
        supply.IsOpen = true;
        var makers = supply.Sources.Select(s => s.Maker).ToHashSet();
        foreach (var net in supply.Nets)
        {
            var loads = supply.Loads[net] = [];
            var untold = supply.Untold[net] = [];
            foreach (var source in _supplies.SelectMany(s => s.Sources).Where(s => s.Input == net)) Add(loads, source.Drawer, net, Drawn(source));
            foreach (var (part, target) in _supplies.SelectMany(s => s.Feeds.Where(f => f.Before == net).Select(f => (f.Part, Supply: s))))
                if (Total(target) / target.Feeds.Count(f => f.From == supply) is > 0 and var through) Add(loads, part, net, (through, CurrentOrigin.WorkedOut, $"on to {target.Nets[0].Name}"));
            foreach (var (coil, chip, own) in FedByOutput(net)) Add(loads, coil, net, (own.Amperes, own.Origin, $"to {chip.Designator} by its output, {own.How}"));
            foreach (var part in net.Pins.Where(p => _intent.KindOf(p) is PartKind.Chip or PartKind.Connector or PartKind.Transistor).Select(_intent.PartOf).Distinct())
            {
                if (loads.Any(l => l.Part == part) || makers.Contains(part) || supply.Entries.Contains(part) || supply.Feeds.Any(f => f.Part == part)) continue;
                if (OwnDraw(part, net) is { } own) Add(loads, part, net, own);
                // What a regulator draws is told by what is behind it.
                else if (_intent.KindOf(part) == PartKind.Chip && IsFedAt(part, net) && !_supplies.Any(s => s.Sources.Any(o => o.Drawer == part && o.Input == net))) untold.Add(part);
            }
        }
        var sum = supply.Loads.Values.SelectMany(l => l).Sum(l => l.Amperes);
        // What a regulator is stated to give is what the supply is made for.
        var made = supply.Sources.Select(s => StatedOutput(s, supply)).Concat(supply.Entries.Select(e => supply.Nets.Select(n => Stated(e, n, true)).FirstOrDefault(x => x is not null)?.Amperes)).OfType<double>().ToList();
        if (made.Count > 0)
        {
            if (sum > made.Sum() * WorthTelling) Remarks.Add(new RuleRemark(supply.Nets[0].Name, $"its parts draw {F(sum)} A together, and {string.Join(", ", supply.Sources.Select(s => s.Maker).Concat(supply.Entries).Select(p => p.Designator).Distinct())} is stated to give {F(made.Sum())}", true));
            supply.Rest = Math.Max(0, made.Sum() - sum);
        }
        supply.IsOpen = false;
        supply.Total = sum + supply.Rest;
        return supply.Total.Value;

        void Add(List<SupplyLoad> loads, INetlistPart part, INet net, (double Amperes, CurrentOrigin Origin, string Reason)? draw)
        {
            if (draw is not { Amperes: > 0 } d) return;
            // A converter with several outputs draws for each.
            if (loads.FindIndex(l => l.Part == part) is >= 0 and var i) loads[i] = loads[i] with { Amperes = loads[i].Amperes + d.Amperes, Reason = $"{loads[i].Reason}; {d.Reason}" };
            else loads.Add(new SupplyLoad(part, d.Amperes, d.Origin, d.Reason));
        }
    }

    private double? StatedOutput(Source s, Supply supply) => supply.Nets.Select(n => Stated(s.Maker, n, false)).FirstOrDefault(x => x is not null)?.Amperes;

    // What a converter takes in for what it gives.
    private (double, CurrentOrigin, string)? Drawn(Source s)
    {
        if (Stated(s.Maker, s.Input!, false) is var (stated, how)) return (stated, CurrentOrigin.Stated, how);
        var supply = _supplyOf[s.Output];
        var given = Total(supply) / supply.Sources.Count;
        if (given <= 0) return null;
        var (vIn, vOut) = (Volts(_supplyOf[s.Input!]), Volts(supply));
        // The phases of a motor take what comes in by turns: together no more than one of them carries.
        if (s.Legs > 0) return (given / s.Legs, CurrentOrigin.WorkedOut, s.Legs > 1 ? $"one of {s.Legs} that carry {F(given)} A by turns" : $"for {F(given)} A of {s.Output.Name}");
        var what = $"for {F(given)} A of {supply.Nets.OrderByDescending(n => _intent.RoleOf(n) == NetRole.Power).ThenByDescending(n => n.Pins.Count).First().Name}";
        if (!s.Switches) return (given, CurrentOrigin.WorkedOut, what);
        if (vIn is not { } a || vOut is not { } b || a == 0)
        {
            var unknown = (vIn is null ? _supplyOf[s.Input!] : supply).Nets.MaxBy(n => n.Pins.Count)!;
            if (_asked.Add(unknown)) Remarks.Add(new RuleRemark(unknown.Name, $"its voltage is not told, and what {s.Maker.Designator} draws depends on that: it is taken to be what it gives", true));
            return (given, CurrentOrigin.WorkedOut, $"{what}, and as much, for its voltages are not told");
        }
        var efficiency = EfficiencyOf(s.Maker);
        return (Math.Abs(b) * given / (Math.Abs(a) * efficiency), CurrentOrigin.WorkedOut, $"{what} at {F(Math.Round(efficiency * 100))} %");
    }

    private double EfficiencyOf(INetlistPart part) =>
        part.Parameter("Efficiency") is { } text && Percent().Match(text) is { Success: true } m && double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) is > 1 and <= 100 and var percent ? percent / 100 : _options.Efficiency;

    // The highest of what its nets are said to have, all of them being one.
    private double? Volts(Supply supply) => supply.Nets.Select(n => _volts.TryGetValue(n, out var v) ? v.High : PartKinds.VoltsOf(n.Name)).OfType<double>().OrderByDescending(Math.Abs).Select(v => (double?)v).FirstOrDefault();

    private (double, CurrentOrigin, string)? OwnDraw(INetlistPart part, INet net)
    {
        var supplies = _intent.NetsOf(part).Where(n => _supplyOf.ContainsKey(n) && IsFedAt(part, n)).ToList();
        if (Stated(part, net, supplies.Count == 0 || supplies is [var only] && only == net) is var (stated, how)) return (stated, CurrentOrigin.Stated, how);
        if (!_options.UseLibrary || _intent.KindOf(part) != PartKind.Chip || !IsFedAt(part, net)) return null;
        if (Typical(part) is not { } typical) return null;
        return (typical, CurrentOrigin.Library, supplies.Count > 1 ? $"by its library, which does not say from which of {supplies.Count} supplies" : "by its library");
    }

    // Amplifiers get their supply by an inductor at their output.
    private IEnumerable<(INetlistPart Coil, INetlistPart Chip, (double Amperes, CurrentOrigin Origin, string How) Own)> FedByOutput(INet net)
    {
        foreach (var coil in net.Pins.Where(p => _intent.KindOf(p) == PartKind.Inductor).Select(_intent.PartOf).Distinct())
        {
            if (_intent.NetsOf(coil) is not [var a, var b] || (a == net ? b : a) is var beyond && (_supplyOf.ContainsKey(beyond) || _intent.RoleOf(beyond) != NetRole.Signal) || _intent.Loops.Any(l => l.Inductor == coil)) continue;
            foreach (var chip in beyond.Pins.Where(p => _intent.KindOf(p) == PartKind.Chip).Select(_intent.PartOf).Distinct())
            {
                if (_intent.NetsOf(chip).Any(n => _supplyOf.ContainsKey(n) && IsFedAt(chip, n)) || Own(chip) is not var (amperes, origin, how)) continue;
                // One with two outputs has an inductor at each.
                var coils = _intent.NetsOf(chip).Sum(n => n.Pins.Where(p => _intent.KindOf(p) == PartKind.Inductor).Select(_intent.PartOf).Distinct()
                    .Count(c => _intent.NetsOf(c).Any(o => o != n && _supplyOf.ContainsKey(o))));
                yield return (coil, chip, (amperes / Math.Max(1, coils), origin, how));
            }
        }

        (double Amperes, CurrentOrigin Origin, string How)? Own(INetlistPart chip) => Stated(chip, net, true) is var (stated, how) ? (stated, CurrentOrigin.Stated, how)
            : _options.UseLibrary && Typical(chip) is { } typical ? (typical, CurrentOrigin.Library, "by its library") : null;
    }

    private static double? Typical(INetlistPart part) =>
        part.ParameterNames.Where(n => LibraryName().IsMatch(n)).Select(n => PartKinds.Amperes(part.Parameter(n))).OfType<double>().Select(a => (double?)a).DefaultIfEmpty(null).Max();

    // Whether a part is supplied from a net, and not only told something by it.
    private bool IsFedAt(INetlistPart part, INet net) => _intent.PinsOn(part, net).Any(p => p.ElectricalType is PinElectricalType.PowerIn or PinElectricalType.PowerOut
        || p.PinName is not { } name || !name.Any(char.IsLetter) || SupplyPin().IsMatch(name));

    // ----- What flows on each net -----

    private IEnumerable<SupplyFlow> Spread(Supply supply)
    {
        // From where it comes in outward; what is further is behind.
        var starts = supply.Sources.Select(s => s.Output).Concat(supply.Feeds.Select(f => f.Behind)).Concat(supply.Nets.Where(n => n.Pins.Any(p => supply.Entries.Contains(_intent.PartOf(p))))).Distinct().ToList();
        if (starts.Count == 0) starts.Add(supply.Nets.MaxBy(n => n.Pins.Count)!);
        var before = new Dictionary<INet, (INet? From, List<Link> By)>();
        var order = new List<INet>();
        var open = new Queue<INet>();
        foreach (var s in starts)
        {
            before[s] = (null, []);
            open.Enqueue(s);
        }
        while (open.TryDequeue(out var net))
        {
            order.Add(net);
            foreach (var side in _links.Where(l => l.A == net || l.B == net).GroupBy(l => l.Beyond(net)))
                if (before.TryAdd(side.Key, (net, side.ToList()))) open.Enqueue(side.Key);
        }

        // What is made for more than is told goes as far as there is but one way.
        var rest = new Dictionary<INet, double>();
        if (supply.Rest > 0)
        {
            var at = order[0];
            while (supply.Loads[at].Count == 0 && supply.Untold[at].Count == 0 && order.Where(n => before[n].From == at).ToList() is [var only]) at = only;
            rest[at] = supply.Rest;
        }
        var through = new Dictionary<INet, double>();
        for (var i = order.Count - 1; i >= 0; i--)
            through[order[i]] = supply.Loads[order[i]].Sum(l => l.Amperes) + rest.GetValueOrDefault(order[i]) + order.Where(n => before[n].From == order[i]).Sum(n => through[n]);
        foreach (var net in order)
        {
            var on = order.Where(n => before[n].From == net && through[n] > 0)
                .SelectMany(n => before[n].By.Select(l => new SupplyLoad(l.Part, through[n] / before[n].By.Count, CurrentOrigin.WorkedOut, $"on to {n.Name}")));
            var from = before[net].By.Select(l => l.Part).Concat(supply.Sources.Where(s => s.Output == net).Select(s => s.At)).Concat(supply.Feeds.Where(f => f.Behind == net).Select(f => f.Part))
                .Concat(supply.Entries.Where(e => _intent.PinsOn(e, net).Count > 0)).Distinct().ToList();
            yield return new SupplyFlow(net, Volts(supply), from, [.. supply.Loads[net], .. on]) { Rest = rest.GetValueOrDefault(net), Untold = supply.Untold[net] };
        }
    }

    // The nodes of converters carry what their inductors do.
    private IEnumerable<SupplyFlow> Nodes(List<Source> sources)
    {
        foreach (var s in sources)
        {
            if (s.Loop is not { Inductor: { } coil } loop) continue;
            var supply = _supplyOf[s.Output];
            var given = Total(supply) / supply.Sources.Count;
            // An inductor with an end on ground carries what goes in and what comes out by turns.
            var amperes = s.At == coil ? given : s.Drawer == coil ? Drawn(s)?.Item1 ?? 0 : given + (Drawn(s)?.Item1 ?? 0);
            if (amperes > 0) yield return new SupplyFlow(loop.Node, null, loop.Switches.Where(w => _intent.PinsOn(w, loop.Node).Count > 0).ToList(), [new SupplyLoad(coil, amperes, CurrentOrigin.WorkedOut, $"for {supply.Nets[0].Name}")]);
        }
    }

    // ----- What to tell -----

    private void CheckRatings(List<SupplyFlow> flows, List<Source> sources)
    {
        foreach (var load in flows.SelectMany(f => f.To).Where(l => _intent.KindOf(l.Part) == PartKind.Inductor || PartKinds.IsFuse(l.Part)).GroupBy(l => l.Part).Select(g => g.MaxBy(l => l.Amperes)!))
            if (Rating(load.Part, Rated()) is { } rated && load.Amperes > rated * WorthTelling)
                Remarks.Add(new RuleRemark(load.Part.Designator, $"it carries {F(load.Amperes)} A and is rated for {F(rated)}", true));
        foreach (var maker in sources.GroupBy(s => s.Maker))
        {
            var given = maker.Sum(s => _supplyOf[s.Output] is var supply ? Total(supply) / supply.Sources.Count : 0);
            if (Rating(maker.Key, Gives()) is { } most && given > most * WorthTelling) Remarks.Add(new RuleRemark(maker.Key.Designator, $"it gives {F(given)} A and is rated for {F(most)}", true));
        }

        static double? Rating(INetlistPart part, Regex name) => part.ParameterNames.Where(n => name.IsMatch(n)).Select(n => PartKinds.Amperes(part.Parameter(n))).OfType<double>().Where(a => a > 0).Select(a => (double?)a).DefaultIfEmpty(null).Max();
    }

    private void TellUntold(List<SupplyFlow> flows)
    {
        foreach (var legs in _supplies.SelectMany(s => s.Sources).Where(s => s.Legs > 0 && Total(_supplyOf[s.Output]) == 0).GroupBy(s => s.Input))
        {
            var ends = legs.SelectMany(l => l.Output.Pins).Where(p => _intent.KindOf(p) == PartKind.Connector).Select(_intent.PartOf).Distinct().ToList();
            Remarks.Add(new RuleRemark(string.Join(", ", legs.Select(l => l.Output.Name)), $"nothing tells what they carry: state it at {string.Join(", ", ends.Select(e => e.Designator))}, such as Current = 20A", true));
        }
        // One that names no pin says nothing where there are several.
        foreach (var (part, those) in _stated.Where(s => s.Value.Any(v => v.Of is null)))
            if (_supplies.SelectMany(s => s.Sources).FirstOrDefault(s => s.Maker == part && s.Input is not null) is { } source)
                Remarks.Add(new RuleRemark(part.Designator, $"it states a current, and both takes and gives one: say which, such as Current {source.Input!.Name} or Current {source.Output.Name}", true));
            else if (_intent.NetsOf(part).Where(n => _supplyOf.ContainsKey(n) && IsFedAt(part, n)).Select(n => _supplyOf[n]).Distinct().ToList() is { Count: > 1 } several)
                Remarks.Add(new RuleRemark(part.Designator, $"it states a current and has {several.Count} supplies: say of which, such as Current {several[0].Nets[0].Name}", true));
        var untold = flows.SelectMany(f => f.Untold.Select(p => (Part: p, f.Net))).GroupBy(u => u.Part)
            .OrderByDescending(g => g.Sum(u => _intent.PinsOn(g.Key, u.Net).Count)).ThenBy(g => g.Key.Designator, StringComparer.OrdinalIgnoreCase).ToList();
        if (untold.Count == 0) return;
        Remarks.Add(new RuleRemark("Currents", $"nothing tells what {string.Join(", ", untold.Take(6).Select(g => $"{g.Key.Designator} draws from {string.Join(" and ", g.Select(u => u.Net.Name).Distinct().Take(3))}"))}"
            + $"{(untold.Count > 6 ? $", and {untold.Count - 6} parts more" : "")}: state it in the schematic by a parameter of the part, such as Current {untold[0].First().Net.Name} = 250mA", true));
        foreach (var load in flows.SelectMany(f => f.To.Where(l => l.Origin == CurrentOrigin.Library && l.Reason.Contains("does not say", StringComparison.Ordinal))).GroupBy(l => l.Part))
            Remarks.Add(new RuleRemark(load.Key.Designator, $"its library gives {F(load.First().Amperes)} A without telling from which supply: it is reckoned with on each"));
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string F(double v) => v.ToString(v < 0.1 ? "0.####" : "0.##", CultureInfo.InvariantCulture);

    // Not what libraries call Current Rating, Current - Supply and the like.
    [GeneratedRegex(@"^Current(?:\s+(?!Rating|Limit|Sense|Over|Transfer|Max|Per)(?![-(,])(.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex StatedName();

    [GeneratedRegex(@"^(?:Current - Supply|Supply Current|Current Consumption)", RegexOptions.IgnoreCase)]
    private static partial Regex LibraryName();

    [GeneratedRegex(@"^(?:Current Rating|Rated Current|Current - Rated)", RegexOptions.IgnoreCase)]
    private static partial Regex Rated();

    [GeneratedRegex(@"^(?:Current - Output|Output Current)(?:\s*\(Max\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex Gives();

    [GeneratedRegex(@"BUCK|BOOST|STEP.?(?:DOWN|UP)|SWITCHING|SWITCHER|DC.?DC|CONVERTER|SMPS|CHARGE PUMP", RegexOptions.IgnoreCase)]
    private static partial Regex Switching();

    [GeneratedRegex(@"^(?:V?LDO_?V?IN|P_?V_?IN|PVDD|PVCC|VPWR)\d*$", RegexOptions.IgnoreCase)]
    private static partial Regex PowerInput();

    [GeneratedRegex(@"^(?:V?_?IN\d*|IN\d*[PA+]?|VI|VSUP\w*|VBAT\w*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Input();

    [GeneratedRegex(@"V(?:CC|DD|IN|BAT|BUS|PP|EE|IO|AA|PWR|SUP|LDO|S(?![SE])|M\b|P\b|N\b)|^V[+\-S]?$|^[+\-]?V[+\-]|^VCCO|^IN\d*$|PWR|POWER|SUPPLY|^\+|^LDO_?IN|^BAT", RegexOptions.IgnoreCase)]
    private static partial Regex SupplyPin();

    [GeneratedRegex(@"^NT\d", RegexOptions.IgnoreCase)]
    private static partial Regex NetTie();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*%")]
    private static partial Regex Percent();
}
