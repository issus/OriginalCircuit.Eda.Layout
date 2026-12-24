using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Nets;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// The room nets need for their voltages, as clearance rules.
internal sealed partial class RulePlanner
{
    private const double Ordinary = 30;

    private sealed record Band(string Name, double Volts, bool IsNegative, List<string> Nets);

    private void PlanVoltages()
    {
        var ranges = new Dictionary<string, (double Low, double High)>(StringComparer.OrdinalIgnoreCase);
        var given = new Dictionary<INet, double>();
        foreach (var (net, volts) in _options.Volts)
        {
            if (!_board.Nets.Any(n => Same(n.Name, net))) throw new ArgumentException($"The board has no net {net} to have {F(volts)} V.");
            ranges[net] = (volts, volts);
            if (_netOf.TryGetValue(net, out var drawn)) given[drawn] = volts;
        }
        foreach (var (net, range) in _intent.Voltages(given))
            if (_nameOf.TryGetValue(net, out var name)) ranges.TryAdd(name, range);

        static double Far((double Low, double High) r) => Math.Max(Math.Abs(r.Low), Math.Abs(r.High));
        static bool IsNegative((double Low, double High) r) => r.Low < 0 && -r.Low >= r.High;
        var (most, least) = (ranges.Values.Select(r => r.High).Append(0).Max(), ranges.Values.Select(r => r.Low).Append(0).Min());
        double Apart((double Low, double High) r) => Math.Max(r.High - least, most - r.Low);     // to whatever is farthest from it
        // Up to 30 V the table asks no more than it does of any two nets.
        var needy = ranges.Where(r => _rules.RoleOf(r.Key) != NetRole.Ground && (Far(r.Value) > Ordinary && IsShort(r.Key, Far(r.Value)) || Far(r.Value) > 0 && least < 0 && Apart(r.Value) > Ordinary && IsShort(r.Key, Apart(r.Value)))).ToList();
        var bands = new List<Band>();
        foreach (var group in needy.GroupBy(r => (Band: VoltageSpacing.BandOf(Far(r.Value)), IsNegative: IsNegative(r.Value))).OrderBy(g => g.Key.Band).ThenBy(g => g.Key.IsNegative))
        {
            var own = new List<string>();
            foreach (var (net, range) in group.OrderBy(r => r.Key, StringComparer.OrdinalIgnoreCase))
                // Someone has thought of this net: that stands.
                if (OwnClearance(net) is { } rule) Remarks.Add(new RuleRemark(net, $"it has {F(Far(range))} V, for which IPC-2221 asks {Asked(Far(range))}, and rule {rule.Name} keeps {BoardReport.InWords(rule)}", true));
                else own.Add(net);
            if (own.Count > 0) bands.Add(new Band($"Voltage_{(group.Key.IsNegative ? "-" : "")}{F(group.Key.Band)}V", group.Key.Band, group.Key.IsNegative, own));
        }

        foreach (var band in bands)
        {
            Class(PcbClassKind.Net, band.Name, band.Nets);
            if (band.Volts > Ordinary) Room(band.Name, InNetClass(band.Name), new PcbRuleScope.All(), band.Volts, $"nets with up to {F(band.Volts)} V{(band.IsNegative ? " below ground" : "")}");
        }
        // Between one above ground and one below there is the sum of both.
        foreach (var up in bands.Where(b => !b.IsNegative))
            foreach (var down in bands.Where(b => b.IsNegative && up.Volts + b.Volts > Ordinary))
                Room($"{up.Name}_to_{down.Name["Voltage_".Length..]}", InNetClass(up.Name), InNetClass(down.Name), up.Volts + down.Volts, $"up to {F(up.Volts)} V above ground beside up to {F(down.Volts)} V below it");

        // What rides on a net that swings is as far from ground as it is, but not far from it.
        var rides = _intent.Riding.Keys.Select(n => _nameOf.GetValueOrDefault(n)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var high = bands.Where(b => b.Volts > Ordinary).SelectMany(b => b.Nets).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var group in _intent.Riding.Where(r => _nameOf.ContainsKey(r.Key) && _nameOf.ContainsKey(r.Value)).GroupBy(r => _nameOf[r.Value], r => _nameOf[r.Key], StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!group.Append(group.Key).Any(high.Contains)) continue;
            var name = $"Riding_on_{group.Key}";
            Class(PcbClassKind.Net, name, group.Append(group.Key));
            var usual = _board.DesignRules.Where(r => r is { Enabled: true, Constraint: PcbRuleConstraint.Clearance, Scope: PcbRuleScope.All, SecondScope: PcbRuleScope.All }).MinBy(r => r.Priority)?.Constraint as PcbRuleConstraint.Clearance;
            Rule(new PcbDesignRule(name, (usual ?? new PcbRuleConstraint.Clearance(Coord.FromMm(0.2))) with { IgnoresPadsInOneComponent = true }, InNetClass(name))
                { SecondScope = InNetClass(name), Comment = $"These rise and fall with {group.Key} and are never far from its voltage" }, r => IsVoltage(r) || IsAll(r));
        }

        foreach (var (net, range) in ranges.Where(r => Far(r.Value) > VoltageSpacing.Dangerous && _rules.RoleOf(r.Key) != NetRole.Ground && !rides.Contains(r.Key)).OrderByDescending(r => Far(r.Value)).Take(1))
            Remarks.Add(new RuleRemark(net, $"it has {F(Far(range))} V. The room it is given keeps the board working. More than {F(VoltageSpacing.Dangerous)} V can hurt a person, and what keeps people safe from it is more and depends on the product: someone has to settle that by the safety standard that applies", true));
        Unknown(ranges, high);
    }

    private static bool IsAll(PcbDesignRule r) => r is { Scope: PcbRuleScope.All, SecondScope: PcbRuleScope.All };
    private static bool IsVoltage(PcbDesignRule r) => r.Name.StartsWith("Voltage_", StringComparison.OrdinalIgnoreCase);

    private static string Asked(double volts) => $"{Mm(VoltageSpacing.Between(volts, Insulation.Covered))} mm between tracks on the outside, {Mm(VoltageSpacing.Between(volts, Insulation.Bare))} between pads and {Mm(VoltageSpacing.Between(volts, Insulation.Inside))} inside";

    private int? Inner => _copper.Count > 2 ? _copper[1].Id : null;

    // Whether the board's rules leave a net less room than its voltage needs.
    private bool IsShort(string net, double volts)
    {
        bool Less(PcbScopeTest kind, int layer, Insulation insulation) => Kept(net, kind, layer) < VoltageSpacing.Between(volts, insulation).ToRaw();
        return Less(PcbScopeTest.Track, _copper[0].Id, Insulation.Covered) || Less(PcbScopeTest.SmdPad, _copper[0].Id, Insulation.Bare)
            || Less(PcbScopeTest.Zone, _copper[0].Id, Insulation.Covered) || Inner is { } inner && Less(PcbScopeTest.Track, inner, Insulation.Inside);
    }

    // The distance the board's rules keep between a net and one that no rule singles out.
    private double Kept(string net, PcbScopeTest kind, int layer)
    {
        CopperShape Shape(string name) => new() { Source = this, Kind = kind, Layer = layer, Net = name };
        return _rules.Clearance(Shape(net), Shape(""));
    }

    // The clearance rule that was made for a net, if there is one that asks for its distance to everything.
    private PcbDesignRule? OwnClearance(string net) =>
        _rules.RuleBetween<PcbRuleConstraint.Clearance>(new BoardRules.Subject(PcbScopeTest.Track, net, _copper[0].Id), new BoardRules.Subject(PcbScopeTest.Track, "", _copper[0].Id)) is { } rule
            && (NamesNet(rule.Scope) || NamesNet(rule.SecondScope)) ? rule : null;

    private static bool NamesNet(PcbRuleScope s) => s switch
    {
        PcbRuleScope.Test t => t.Kind is PcbScopeTest.Net or PcbScopeTest.NetClass,
        PcbRuleScope.And a => NamesNet(a.Left) || NamesNet(a.Right),
        PcbRuleScope.Or o => NamesNet(o.Left) || NamesNet(o.Right),
        _ => false,
    };

    private void Room(string name, PcbRuleScope first, PcbRuleScope second, double volts, string what)
    {
        var why = $"Room for {what}, by table 6-1 of IPC-2221";
        var inner = _copper.Skip(1).SkipLast(1).Select(l => l.Id).ToList();
        PcbRuleConstraint.Clearance Outside() => new(VoltageSpacing.Between(volts, Insulation.Covered))
        {
            // Where a part has its pads is not for the layout to say.
            ByKind = [new PcbRuleConstraint.KindClearance(PcbScopeTest.Pad, PcbScopeTest.Pad, VoltageSpacing.Between(volts, Insulation.Bare))], IgnoresPadsInOneComponent = true,
        };
        var outside = inner.Count > 0 ? $"{name}_Outside" : name;
        Clearance(new PcbDesignRule(outside, Outside(), inner.Count > 0 ? new PcbRuleScope.And(first, new PcbRuleScope.Not(On(inner))) : first)
            { SecondScope = second, Comment = $"{why}: under solder mask {Mm(VoltageSpacing.Between(volts, Insulation.Covered))} mm, between bare pads {Mm(VoltageSpacing.Between(volts, Insulation.Bare))}" });
        if (inner.Count == 0) return;
        // What goes through the board, as vias do, is on the outside too. From what is on inner layers it need not be as far, so that comes first.
        var inside = new PcbRuleConstraint.Clearance(VoltageSpacing.Between(volts, Insulation.Inside)) { IgnoresPadsInOneComponent = true };
        if (Rules.Any(r => r.Name == outside) || _board.DesignRules.Any(r => Same(r.Name, outside)))
            Clearance(new PcbDesignRule($"{name}_Inside", inside, first)
                { SecondScope = second is PcbRuleScope.All ? On(inner) : new PcbRuleScope.And(second, On(inner)), Comment = $"{why}: from what is on inner layers" }, outside);
        Clearance(new PcbDesignRule($"{name}_Inside_vias", inside, new PcbRuleScope.And(first, On(inner))) { SecondScope = second, Comment = $"{why}: on inner layers" });
    }

    // Of two clearance rules on the same things the more important one counts, so one that asks for more stays before the new one,
    // and that asks for no less than the board does of everything. "Ahead" names a rule it is to come before in any case.
    private void Clearance(PcbDesignRule rule, string? ahead = null)
    {
        static PcbRuleConstraint.Clearance Of(PcbDesignRule r) => (PcbRuleConstraint.Clearance)r.Constraint;
        static Coord Least(PcbRuleConstraint.Clearance c) => c.ByKind.Select(k => k.Gap).Append(c.Gap).Min();
        var asked = Of(rule);
        if (_board.DesignRules.Where(r => r.Enabled && r.Constraint is PcbRuleConstraint.Clearance && IsAll(r)).MinBy(r => r.Priority) is { } usual)
        {
            if (ahead is null && Least(Of(usual)) >= asked.ByKind.Select(k => k.Gap).Append(asked.Gap).Max()) return;
            asked = asked with { Gap = Coord.Max(asked.Gap, Of(usual).Gap), ByKind = asked.ByKind.Select(k => k with { Gap = Coord.Max(k.Gap, Of(usual).Gap) }).ToList() };
        }
        Rule(rule with { Constraint = asked }, r => ahead is not null && Same(r.Name, ahead) || IsAll(r) || Least(Of(r)) < asked.Gap);
    }

    // What nobody has told the voltage of, where it may matter.
    private void Unknown(Dictionary<string, (double Low, double High)> ranges, HashSet<string> high)
    {
        var supplies = _nameOf.Where(n => _intent.RoleOf(n.Key) == NetRole.Power && !ranges.ContainsKey(n.Value)).Select(n => n.Value).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (supplies.Count > 0) Remarks.Add(new RuleRemark(Few(supplies), $"neither the schematics nor the name tell the voltage: if it can be more than {F(Ordinary)} V, give it with a Voltage directive on the net, or in the options", true));
        if (high.Count == 0) return;
        var beside = _intent.Netlist.Parts.Where(p => p.Pins.Count == 2 && _intent.KindOf(p) is PartKind.Resistor or PartKind.Capacitor or PartKind.Diode)
            .Select(p => p.Pins.Select(pin => _intent.NetOf(pin)).OfType<INet>().Select(n => _nameOf.GetValueOrDefault(n)).OfType<string>().ToList())
            .Where(n => n.Count == 2 && n.Count(high.Contains) == 1).Select(n => n.First(x => !high.Contains(x)))
            .Where(n => !ranges.ContainsKey(n) && _rules.RoleOf(n) != NetRole.Ground).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (beside.Count > 0) Remarks.Add(new RuleRemark(Few(beside), $"{(beside.Count == 1 ? "it is" : "they are")} joined to a net with a high voltage by one small part, and taken to be near ground: give {(beside.Count == 1 ? "it its" : "them their")} voltage where that is wrong", true));
    }
}
