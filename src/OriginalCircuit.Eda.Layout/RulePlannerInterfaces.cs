using System.Text.RegularExpressions;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Nets;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// What interfaces ask of their tracks, as rules on classes of nets, pairs and signal paths.
internal sealed partial class RulePlanner
{
    private const double SlowestDelay = 7;          // picoseconds a millimetre on usual laminate, inside: a length worked out with it is on the safe side
    private const double UsualNarrowest = 0.1;      // millimetres: what any maker can etch
    private const double ReturnMargin = 0.1;
    private const double Trifling = 5;              // picoseconds: a rule that allows this much more than asked is not worth a word

    private ImpedanceTracks? _tracks;

    public List<DesignInterface> Interfaces { get; } = [];
    public List<PlannedPair> Pairs { get; } = [];
    public List<PcbSignalPath> Paths { get; } = [];

    private ImpedanceTracks Tracks => _tracks ??= new ImpedanceTracks(_board, _options.Solver, _options.LayerUses);

    private void PlanInterfaces()
    {
        Interfaces.AddRange(InterfaceFinder.Find(_intent, _options.Library ?? InterfaceLibrary.Default, _options.PartInterfaces));
        foreach (var kind in Interfaces.GroupBy(i => i.Kind.Name))
        {
            // What the same is asked of has one set of rules.
            var sets = kind.GroupBy(i => (i.Limits.Single, i.Limits.Pair, i.Limits.Longest)).ToList();
            foreach (var set in sets) PlanTracks(sets.Count == 1 ? kind.Key : set.First().Name, set.ToList());
        }
        foreach (var i in Interfaces)
        {
            foreach (var group in i.Limits.Groups) PlanGroup(i, group);
            var crossed = i.Signals.Where(s => s is { IsCrossed: true, IsNegative: false }).ToList();
            if (crossed.Count > 0)
                Remarks.Add(new RuleRemark(i.Name, $"by the names of the pins the halves of {(crossed.Count == 1 ? "a pair" : $"{crossed.Count} pairs")} are crossed: {Few(crossed.Select(s => $"{Pin(s.Pins[0])} goes to {Pin(s.Pins[^1])}").ToList(), 3)}. Some chips can swap them back; see that this is meant", true));
            foreach (var note in i.Limits.Notes) Remarks.Add(new RuleRemark(i.Name, note));
        }
        CheckPaths();

        static string Pin(INetPin p) => $"{p.PinName ?? p.PinDesignator} of {p.Designator}";
    }

    // The impedances of an interface's tracks, how alike the halves of its pairs are, and how long they may be.
    private void PlanTracks(string name, List<DesignInterface> those)
    {
        var limits = those[0].Limits;
        var signals = those.SelectMany(i => i.Signals).ToList();
        var pairs = PairsOf(name, those);
        var paired = pairs.SelectMany(p => new[] { p.PositiveNet, p.NegativeNet }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var single = signals.Where(s => s.IsNegative is null).SelectMany(s => s.Nets).Select(n => _nameOf.GetValueOrDefault(n)).OfType<string>().Where(n => !paired.Contains(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var layer = _copper[0].Id;
        var scopes = new List<PcbRuleScope>();

        if (limits.Single is { Ohms: { } ohms } one)
        {
            var free = Free<PcbRuleConstraint.TrackWidth>(single, $"{name}_Single", (rule, nets) => CompareOhms(name, rule, nets, ohms, false, one.From), rule => IsGiven(rule, ohms, false));
            if (free.Count > 0 && Track(name, those[0].Kind.Name, ohms, false) is var (made, how, layers, profile))
            {
                Class(PcbClassKind.Net, $"{name}_Single", free);
                var scope = InNetClass($"{name}_Single");
                Rule(new PcbDesignRule($"{name}_Single", new PcbRuleConstraint.TrackWidth(made.Values.First().Width)
                    { ByLayer = made.ToDictionary(m => m.Key, m => m.Value.Width), Impedance = ohms, Profile = profile?.Name }, scope) { Comment = $"{F(ohms)} ohm, from {one.From}{how}" }, IsGeneral);
                Around(name, "Single", free, scope, layers, profile);
            }
        }
        if (pairs.Count > 0 && limits.Pair is { } two)
        {
            var byNet = pairs.ToDictionary(p => p.PositiveNet, StringComparer.OrdinalIgnoreCase);
            if (two.Ohms is { } twice)
            {
                var free = Free<PcbRuleConstraint.PairGap>(byNet.Keys.ToList(), $"{name}_Pairs", (rule, nets) => CompareOhms(name, rule, nets, twice, true, two.From), rule => IsGiven(rule, twice, true));
                if (free.Count > 0 && Track(name, those[0].Kind.Name, twice, true) is var (made, how, layers, profile))
                {
                    Class(PcbClassKind.DifferentialPair, $"{name}_Pairs", free.Select(n => byNet[n].Name));
                    var scope = InPairClass($"{name}_Pairs");
                    Rule(new PcbDesignRule($"{name}_Pairs", new PcbRuleConstraint.PairGap(made.Values.First().Gap)
                    {
                        ByLayer = made.ToDictionary(m => m.Key, m => m.Value.Gap), WidthByLayer = made.ToDictionary(m => m.Key, m => m.Value.Width), Impedance = twice, Profile = profile?.Name,
                    }, scope) { Comment = $"{F(twice)} ohm between the two, from {two.From}{how}" }, IsGeneral);
                    Around(name, "Pairs", free, scope, layers, profile);
                }
            }
            if (two.Within is { } within) PlanSkew(name, signals.Where(s => s.IsNegative is not null).ToList(), pairs, within, two.WithinFrom);
        }
        if (limits.Longest is var (length, from) && InterfaceLibrary.Amount(length).Length is { } most)
        {
            var free = Free<PcbRuleConstraint.Length>([.. single, .. paired], $"{name}_Length", (rule, nets) =>
            {
                if (((PcbRuleConstraint.Length)rule.Constraint).Max.ToMm() > most.ToMm() * 1.05)
                    Remarks.Add(new RuleRemark(name, $"rule {rule.Name} has {BoardReport.InWords(rule)} for {Few(nets, 3)}, and {length} is the most {from} allows", true));
            });
            if (free.Count == 0) return;
            Class(PcbClassKind.Net, $"{name}_Nets", free);
            Rule(new PcbDesignRule($"{name}_Length", new PcbRuleConstraint.Length(Coord.Zero, most), InNetClass($"{name}_Nets")) { Comment = $"No longer than {length}, from {from}" }, IsGeneral);
        }

        // Where the tracks may be and what is to be under them.
        void Around(string set, string what, List<string> nets, PcbRuleScope scope, IReadOnlyList<int> layers, PcbImpedanceProfile? profile)
        {
            var signalLayers = LayerUses.Read(_board, _options.LayerUses).Where(u => u.Value is LayerUse.Signal or LayerUse.HighSpeed).Select(u => u.Key).ToList();
            if (signalLayers.Except(layers).ToList() is { Count: > 0 } without && Free<PcbRuleConstraint.RoutingLayers>(nets, $"{set}_{what}_Layers", (_, _) => { }).Count == nets.Count)
                Rule(new PcbDesignRule($"{set}_{what}_Layers", new PcbRuleConstraint.RoutingLayers(layers), scope)
                    { Comment = $"There is no track of the impedance on {Few(without.Select(l => _copper.First(c => c.Id == l).Name).ToList())}" }, IsGeneral);
            if (profile is not null && Free<PcbRuleConstraint.ReturnPath>(nets, $"{set}_{what}_Return", (_, _) => { }).Count == nets.Count)
                Rule(new PcbDesignRule($"{set}_{what}_Return", new PcbRuleConstraint.ReturnPath(Coord.FromMm(ReturnMargin)) { Profile = profile.Name, IgnoresOwnOpenings = true }, scope)
                    { Comment = "The copper its impedance is against is to go on under the whole of a track" }, IsGeneral);
        }
    }

    // The pairs of an interface, on every net they go over: the board's own where it has them.
    private List<PlannedPair> PairsOf(string name, List<DesignInterface> those)
    {
        var found = new List<PlannedPair>();
        foreach (var both in those.SelectMany(i => i.Signals.Where(s => s.IsNegative is not null).GroupBy(s => (i, s.Pins[^1].Designator, s.Signal, s.Key))))
        {
            if (both.FirstOrDefault(s => s.IsNegative == false) is not { } positive || both.FirstOrDefault(s => s.IsNegative == true) is not { } negative || positive.Nets.Count != negative.Nets.Count) continue;
            foreach (var (p, n) in positive.Nets.Zip(negative.Nets))
            {
                if (_nameOf.GetValueOrDefault(p) is not { } up || _nameOf.GetValueOrDefault(n) is not { } down || Same(up, down)) continue;
                if (found.Any(f => Same(f.PositiveNet, up) || Same(f.NegativeNet, up))) continue;
                bool Has(IPcbDifferentialPair d, string net) => Same(d.PositiveNetName, net) || Same(d.NegativeNetName, net);
                if (_board.DifferentialPairs.FirstOrDefault(d => Has(d, up) || Has(d, down)) is { } own)
                {
                    if (Has(own, up) && Has(own, down)) found.Add(new PlannedPair(own.Name, own.PositiveNetName, own.NegativeNetName));
                    else Remarks.Add(new RuleRemark(name, $"{up} and {down} are a pair by their pins, and the board's pair {own.Name} is {own.PositiveNetName} and {own.NegativeNetName}", true));
                    continue;
                }
                // Crossed on the way, a net's name tells its half better than the pin does.
                if (NegativeName().IsMatch(up) && !NegativeName().IsMatch(down)) (up, down) = (down, up);
                var common = up[..up.Zip(down).TakeWhile(c => char.ToUpperInvariant(c.First) == char.ToUpperInvariant(c.Second)).Count()].TrimEnd('_', '-', '+', '.', '/');
                var free = common.Length >= 3 ? common : $"{name}_{positive.Signal}{positive.Key}";
                for (var i = 2; _board.DifferentialPairs.Any(d => Same(d.Name, free)) || Pairs.Any(d => Same(d.Name, free)); i++) free = $"{(common.Length >= 3 ? common : $"{name}_{positive.Signal}{positive.Key}")}_{i}";
                var pair = new PlannedPair(free, up, down);
                Pairs.Add(pair);
                found.Add(pair);
            }
        }
        return found;
    }

    // How alike the halves of pairs are: of the pairs, or where something is in series with them, of the whole ways.
    private void PlanSkew(string name, List<InterfaceSignal> halves, List<PlannedPair> pairs, string within, string? from)
    {
        var rule = $"{name}_Skew";
        var free = Unmatched(name, halves, rule, true, within, from);
        if (free.Count == 0) return;
        PcbRuleScope scope;
        if (free.All(s => s.Nets.Count == 1))
        {
            var nets = free.SelectMany(s => s.Nets).Select(n => _nameOf.GetValueOrDefault(n)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var members = pairs.Where(p => nets.Contains(p.PositiveNet)).Select(p => p.Name).ToList();
            // The class that sets their widths does as well, when it has the same pairs.
            var known = Classes.Concat(_board.Classes).FirstOrDefault(c => c.Kind == PcbClassKind.DifferentialPair && Same(c.Name, $"{name}_Pairs") && c.Members.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(members));
            if (known is null) Class(PcbClassKind.DifferentialPair, rule, members);
            scope = InPairClass(known?.Name ?? rule);
        }
        else
        {
            Class(PcbClassKind.SignalPath, rule, PathsOf(name, free));
            scope = InPathClass(rule);
        }
        Rule(new PcbDesignRule(rule, Matched(within, free) with { BetweenNets = false, WithinPairs = true }, scope) { Comment = $"The two of a pair within {within}, from {from}" }, IsGeneral);
    }

    // What is to be as long as each other, and in what order it goes to several parts.
    private void PlanGroup(DesignInterface i, MatchLimit group)
    {
        var those = i.Signals.Where(s => group.Of.Contains(s.Signal) && s.Nets.All(_nameOf.ContainsKey)).ToList();
        var sets = (group.ByLane ? those.GroupBy(s => s.Lane) : group.ByChannel ? those.GroupBy(s => s.Channel) : those.GroupBy(s => s.Pins[^1].Designator))
            .Select(g => (g.Key, Signals: g.ToList())).Where(g => g.Signals.Count > 1).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(g => string.Join('|', g.Signals.SelectMany(s => s.Pins.Take(1)).Select(p => $"{p.Designator}-{p.PinDesignator}").Order(StringComparer.Ordinal)) + (group.ByLane ? "" : g.Key)).ToList();
        foreach (var (at, (key, signals)) in sets.Select((s, at) => (at, s)))
        {
            var name = $"{i.Name}_{group.Name}{(sets.Count == 1 ? "" : group.ByLane ? $"{at}" : $"_{key[(key.IndexOf('/') + 1)..]}")}";
            if (group.Within is { } within && Unmatched(i.Name, signals, name, false, within, group.From) is { Count: > 1 } free)
            {
                // A net that goes to these two pins only is as long as the signal is; of others only the way from pin to pin counts.
                var isPlain = free.All(s => s.Nets.Count == 1 && s.Nets[0].Pins.DistinctBy(p => (p.Designator, p.PinDesignator)).Count() == 2);
                if (isPlain) Class(PcbClassKind.Net, name, free.SelectMany(s => s.Nets).Select(n => _nameOf[n]));
                else Class(PcbClassKind.SignalPath, name, PathsOf(i.Name, free));
                Rule(new PcbDesignRule(name, Matched(within, free) with { BetweenPairs = true }, isPlain ? InNetClass(name) : InPathClass(name)) { Comment = $"Within {within} of each other, from {group.From}" }, IsGeneral);
            }
        }
        if (!group.Chain || i.Devices.Count < 2) return;
        var shared = those.SelectMany(s => s.Nets).Distinct().Where(n => n.Pins.Where(_intent.IsEnd).Select(p => p.Designator).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 2).Select(n => _nameOf[n]).ToList();
        var chain = $"{i.Name}_{group.Name}_Chain";
        var open = Free<PcbRuleConstraint.Topology>(shared, chain, (_, _) => { });
        if (open.Count == 0) return;
        Class(PcbClassKind.Net, chain, open);
        Rule(new PcbDesignRule(chain, new PcbRuleConstraint.Topology(PcbTopology.DaisyChain), InNetClass(chain)) { Comment = $"From one device to the next, without branches, from {group.From}" }, IsGeneral);
    }

    // Tracks of an impedance on each signal layer: of the board's own profile, or worked out.
    private (Dictionary<int, (PcbValueRange Width, PcbValueRange Gap)> Made, string How, IReadOnlyList<int> Layers, PcbImpedanceProfile? Profile)? Track(string name, string kind, double ohms, bool isPair)
    {
        static PcbValueRange Just(Coord? c) => c is { } v ? new PcbValueRange(v, v, v) : default;
        var word = kind.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
        var profiles = _board.ImpedanceProfiles.Where(p => p.IsDifferential == isPair && p.ByLayer.Count > 0).ToList();
        var own = profiles.Where(p => p.Name.Contains(word, StringComparison.OrdinalIgnoreCase)).MinBy(p => Math.Abs(p.Impedance - ohms))
            ?? profiles.Where(p => Math.Abs(p.Impedance - ohms) <= ohms * 0.03).MinBy(p => Math.Abs(p.Impedance - ohms));
        if (own is not null)
        {
            if (Math.Abs(own.Impedance - ohms) > ohms * 0.1) Remarks.Add(new RuleRemark(name, $"the board's impedance profile {own.Name} is used, which is for {F(own.Impedance)} ohm where {F(ohms)} is asked", true));
            return (own.ByLayer.ToDictionary(l => l.Key, l => (Just(l.Value.Width), Just(l.Value.Gap))), $"; widths from the board's impedance profile {own.Name}", own.ByLayer.Keys.Order().ToList(), own);
        }

        var uses = LayerUses.Read(_board, _options.LayerUses);
        var least = _options.Narrowest ?? Coord.Min(Coord.FromMm(UsualNarrowest), _rules.TrackWidth("", _copper[0].Id)?.Min is { } min && min > Coord.Zero ? min : Coord.FromMm(UsualNarrowest));
        var made = new Dictionary<int, (PcbValueRange, PcbValueRange)>();
        foreach (var (layer, use) in uses)
            if (use is LayerUse.Signal or LayerUse.HighSpeed && Tracks.For(layer, ohms, isPair, least) is var (track, narrowest, widest))
                made[layer] = (new PcbValueRange(narrowest, track.Width, widest), Just(track.Gap));
        if (made.Count > 0) return (made, "; widths worked out from the board's layers, for its maker to confirm", made.Keys.ToList(), null);
        Remarks.Add(new RuleRemark(name, !Tracks.IsKnown ? $"{F(ohms)} ohm is asked, and the board does not tell what its layers are made of"
            : uses.Values.Any(u => u is LayerUse.Ground or LayerUse.Power) ? $"{F(ohms)} ohm is asked, and no signal layer can have a track of that which is {Mm(least)} mm wide or more"
            : $"{F(ohms)} ohm is asked, and no layer is whole ground or supply for it to be against", true));
        return null;
    }

    private PcbRuleConstraint.MatchedLength Matched(string within, IReadOnlyList<InterfaceSignal> signals)
    {
        var (ps, length) = InterfaceLibrary.Amount(within);
        if (length is { } mm) return new PcbRuleConstraint.MatchedLength(mm);
        // Delays are known where the tracks are of a profile that tells them; elsewhere it is a length that is surely no longer.
        var tolerance = Coord.FromMm(Math.Floor(ps!.Value / SlowestDelay * 1000) / 1000);
        var knows = signals.SelectMany(s => s.Nets).Select(n => _nameOf.GetValueOrDefault(n)).OfType<string>().All(net => ProfileOf(net)?.ByLayer.Values.All(t => t.Delay is > 0) == true);
        return new PcbRuleConstraint.MatchedLength(tolerance) { DelayTolerance = knows ? ps : null };
    }

    private PcbImpedanceProfile? ProfileOf(string net) => _board.ImpedanceProfiles.FirstOrDefault(p => Same(p.Name, _rules.Profile(net, _copper[0].Id)))
        ?? Rules.Where(r => r.Scope is PcbRuleScope.Test t && Classes.Any(c => Same(c.Name, t.Name) && (c.Kind == PcbClassKind.Net && c.Members.Contains(net, StringComparer.OrdinalIgnoreCase)
                || c.Kind == PcbClassKind.DifferentialPair && c.Members.Any(m => IsOf(m, net)))))
            .Select(r => r.Constraint switch { PcbRuleConstraint.TrackWidth w => w.Profile, PcbRuleConstraint.PairGap g => g.Profile, _ => null }).OfType<string>()
            .Select(n => _board.ImpedanceProfiles.FirstOrDefault(p => Same(p.Name, n))).FirstOrDefault();

    private bool IsOf(string pair, string net) => Pairs.Any(p => Same(p.Name, pair) && (Same(p.PositiveNet, net) || Same(p.NegativeNet, net)))
        || _board.DifferentialPairs.Any(p => Same(p.Name, pair) && (Same(p.PositiveNetName, net) || Same(p.NegativeNetName, net)));

    // The nets no rule of the board singles out for this. Of the others it is told what their rule does.
    private List<string> Free<T>(IReadOnlyCollection<string> nets, string name, Action<PcbDesignRule, List<string>> others, Func<PcbDesignRule, bool>? does = null) where T : PcbRuleConstraint
    {
        var free = new List<string>();
        var own = new Dictionary<PcbDesignRule, List<string>>();
        foreach (var net in nets.Order(StringComparer.OrdinalIgnoreCase))
        {
            var rule = _rules.RuleFor<T>(new BoardRules.Subject(PcbScopeTest.Track, net, _copper[0].Id));
            if (rule is null || Same(rule.Name, name)) free.Add(net);
            else if (!IsGeneral(rule)) (own.TryGetValue(rule, out var those) ? those : own[rule] = []).Add(net);
            else if (does?.Invoke(rule) != true) free.Add(net);      // one for everything will do where it gives what is asked
        }
        foreach (var (rule, those) in own) others(rule, those);
        if (free.Count > 0 && free.Count < nets.Count / 2 && own.Count > 0)
            Remarks.Add(new RuleRemark(name, $"{Few(free)} {(free.Count == 1 ? "is" : "are")} not in what rule {own.MaxBy(o => o.Value.Count).Key.Name} is on, as the others are, and {(free.Count == 1 ? "gets" : "get")} a rule of {(free.Count == 1 ? "its" : "their")} own"));
        return free;
    }

    // The signals no rule of the board matches to each other already.
    private List<InterfaceSignal> Unmatched(string name, List<InterfaceSignal> signals, string rule, bool isWithin, string within, string? from)
    {
        var (ps, length) = InterfaceLibrary.Amount(within);
        var asked = ps ?? length!.Value.ToMm() * SlowestDelay;
        var left = signals.ToList();
        PcbDesignRule? some = null;
        foreach (var own in _rules.InForce.Where(r => r.Constraint is PcbRuleConstraint.MatchedLength m && (isWithin ? m.WithinPairs : m.BetweenNets) && !Same(r.Name, rule)))
        {
            var limit = (PcbRuleConstraint.MatchedLength)own.Constraint;
            var has = limit.DelayTolerance ?? limit.Tolerance.ToMm() * SlowestDelay;
            var isLoose = has > asked * 1.5 && has - asked > Trifling;
            // One for everything does where it asks enough. Where it does not, another beside it counts as well.
            if (isLoose && IsGeneral(own)) continue;
            var on = left.Where(s => IsOn(own, s)).ToList();
            // A rule on one of them matches nothing.
            if (on.Count < 2) continue;
            some ??= own;
            if (isLoose)
                Remarks.Add(new RuleRemark(name, $"rule {own.Name} lets {Few(on.SelectMany(s => s.Nets).Select(n => _nameOf.GetValueOrDefault(n)).OfType<string>().Distinct().ToList(), 3)} differ by {(limit.DelayTolerance is { } d ? $"{F(d)} ps" : $"{Mm(limit.Tolerance)} mm")}, and {within} is asked by {from}", true));
            left.RemoveAll(on.Contains);
        }
        // A few that a rule leaves out belong in it: matched among themselves they would still be unlike the others.
        if (isWithin || some is null || left.Count == 0 || left.Count * 3 > signals.Count * 2) return left;
        Remarks.Add(new RuleRemark(name, $"rule {some.Name} matches the others of {rule}, and leaves out {Few(left.Select(s => _nameOf.GetValueOrDefault(s.Nets[^1], s.Nets[^1].Name)).Distinct().ToList())}", true));
        return [];

        bool IsOn(PcbDesignRule own, InterfaceSignal s) => _rules.IsAboutPaths(own)
            ? PathOf(s) is { } path && _rules.Covers(own.Scope, BoardRules.Subject.OfPath(path.Name)) == true
            : s.Nets.Any(n => _nameOf.TryGetValue(n, out var net) && _rules.Covers(own.Scope, new BoardRules.Subject(PcbScopeTest.Track, net, _copper[0].Id)) == true);
    }

    private void CompareOhms(string name, PcbDesignRule rule, List<string> nets, double asked, bool isPair, string? from)
    {
        var (profile, ohms, width, gap) = rule.Constraint switch
        {
            PcbRuleConstraint.TrackWidth w => (w.Profile, w.Impedance, w.ByLayer.GetValueOrDefault(_copper[0].Id, w.Width).Preferred, (Coord?)null),
            PcbRuleConstraint.PairGap g => (g.Profile, g.Impedance, g.WidthByLayer.GetValueOrDefault(_copper[0].Id).Preferred, g.ByLayer.GetValueOrDefault(_copper[0].Id, g.Gap).Preferred),
            _ => (null, null, default, null),
        };
        var has = _board.ImpedanceProfiles.FirstOrDefault(p => profile is not null && Same(p.Name, profile) && p.IsDifferential == isPair)?.Impedance ?? ohms;
        var isWorkedOut = has is null && width > Coord.Zero && (!isPair || gap > Coord.Zero);
        if (isWorkedOut) has = Tracks.Section(_copper[0].Id, width, isPair ? gap : null) is { } section ? Tracks.Of(section).Ohms : null;
        if (has is { } z && Math.Abs(z - asked) > asked * (isWorkedOut ? 0.15 : 0.1))
            Remarks.Add(new RuleRemark(name, $"rule {rule.Name} makes {Few(nets, 3)} {(isWorkedOut ? "about " : "")}{F(Math.Round(z, 1))} ohm{(isWorkedOut ? $" on {_copper[0].Name}" : "")}, and {F(asked)} is asked by {from}", true));
    }

    // Whether a rule states an impedance near the one asked.
    private bool IsGiven(PcbDesignRule rule, double asked, bool isPair)
    {
        var (profile, ohms) = rule.Constraint switch { PcbRuleConstraint.TrackWidth w => (w.Profile, w.Impedance), PcbRuleConstraint.PairGap g => (g.Profile, g.Impedance), _ => (null, null) };
        return (_board.ImpedanceProfiles.FirstOrDefault(p => profile is not null && Same(p.Name, profile) && p.IsDifferential == isPair)?.Impedance ?? ohms) is { } has && Math.Abs(has - asked) <= asked * 0.1;
    }

    // The board's path from the one end of a signal to the other, if it has it.
    private PcbSignalPath? PathOf(InterfaceSignal s)
    {
        var (first, last) = (PadOf(s.Pins[0]), PadOf(s.Pins[^1]));
        return _board.SignalPaths.Concat(Paths).FirstOrDefault(p => p.Pads.Count > 1 && (Same(p.Pads[0], first) && Same(p.Pads[^1], last) || Same(p.Pads[0], last) && Same(p.Pads[^1], first)));
    }

    private static string PadOf(INetPin pin) => $"{pin.Designator}-{pin.PinDesignator}";

    private List<string> PathsOf(string name, List<InterfaceSignal> signals)
    {
        var names = new List<string>();
        // With several devices a signal goes to each, by ways of their own.
        var areMany = signals.Select(s => s.Pins[^1].Designator).Distinct().Count() > 1 || Interfaces.Any(i => i.Devices.Count > 1 && signals.Any(i.Signals.Contains));
        foreach (var s in signals)
        {
            if (PathOf(s) is not { } path)
            {
                var wanted = $"{name}_{(s.Key.Length > 0 && char.IsLetter(s.Key[0]) && s.Key.Length > 1 ? s.Key : s.Signal + s.Key)}{(s.IsNegative is { } n ? n ? "_N" : "_P" : "")}{(areMany ? $"_{s.Pins[^1].Designator}" : "")}";
                var free = wanted;
                for (var i = 2; _board.SignalPaths.Concat(Paths).Any(p => Same(p.Name, free)); i++) free = $"{wanted}_{i}";
                Paths.Add(path = new PcbSignalPath(free, s.Pins.Select(PadOf).ToList()));
            }
            names.Add(path.Name);
        }
        return names;
    }

    // A path goes into a part by one pad and out by another, and what is between them has to be one resistor.
    private void CheckPaths()
    {
        var pins = new Dictionary<string, INetPin>(StringComparer.OrdinalIgnoreCase);
        foreach (var pin in _intent.Netlist.Parts.SelectMany(p => p.Pins)) pins.TryAdd(PadOf(pin), pin);
        var wrong = new List<(string Path, INetPin In, INetPin Out)>();
        foreach (var path in _board.SignalPaths)
            for (var i = 1; i + 1 < path.Pads.Count - 1; i += 2)
                if (pins.TryGetValue(path.Pads[i], out var into) && pins.TryGetValue(path.Pads[i + 1], out var outOf) && Same(into.Designator, outOf.Designator)
                    && _intent.Across(into) is { } other && _intent.NetOf(other) != _intent.NetOf(outOf)) wrong.Add((path.Name, into, outOf));
        foreach (var part in wrong.GroupBy(w => w.In.Designator, StringComparer.OrdinalIgnoreCase))
            Remarks.Add(new RuleRemark(part.Key, $"signal paths go in and out of it by pads that do not belong together, so their lengths are measured to the wrong pins: {Few(part.Select(w => $"{w.Path} by {w.In.PinDesignator} and {w.Out.PinDesignator}").ToList(), 4)}", true));
    }

    private static PcbRuleScope InPairClass(string name) => new PcbRuleScope.Test(PcbScopeTest.DifferentialPairClass, name);

    private static PcbRuleScope InPathClass(string name) => new PcbRuleScope.Test(PcbScopeTest.SignalPathClass, name);

    // Whether a rule is for everything, or for all of some layer or kind, and singles out no net.
    private static bool IsGeneral(PcbDesignRule rule) => !BoardRules.SinglesOut(rule.Scope);

    [GeneratedRegex("(?:_N|-|_M|DM|DN|#)$", RegexOptions.IgnoreCase)]
    private static partial Regex NegativeName();
}
