using System.Text.RegularExpressions;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>
/// What a board's design rules say about its nets. Of the rules of a kind that cover something, the most important
/// counts, but for matched lengths: every one of those makes a group of its own. A rule whose scope is not understood might
/// cover it, so its clearance is kept as well.
/// </summary>
public sealed partial class BoardRules
{
    private readonly Dictionary<(PcbClassKind, string), HashSet<string>> _classes = new();
    private readonly Dictionary<string, string> _pairOfNet = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<PcbDesignRule> _aboutPaths = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, PcbImpedanceProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _nets;
    private readonly List<IPcbDifferentialPair> _pairs;
    private readonly Lazy<Dictionary<string, NetRole>> _roles;
    private readonly Lazy<HashSet<string>> _fast;
    private readonly List<PcbDesignRule> _rules;
    private readonly List<PcbDesignRule> _clearances;
    private readonly bool _padsMatter;
    private readonly Dictionary<Subject, int> _subjects = new();
    private readonly Dictionary<string, int> _signatures = new();
    private readonly List<(bool?[] First, bool?[] Second, PcbScopeTest Kind)> _seen = [];
    private readonly Dictionary<(int, int, bool), double> _gaps = new();
    private readonly double _default;

    // What a scope can ask about.
    internal readonly record struct Subject(PcbScopeTest Kind, string? Net, int Layer, IPcbComponent? Component = null, IPcbZone? Zone = null, string? Pad = null, string? Pair = null, bool IsBareHole = false)
    {
        // The name of a signal path, for a question about the whole of it.
        public string? Path { get; init; }

        public static Subject OfPath(string name) => new(PcbScopeTest.SignalPath, null, 0) { Path = name };
    }

    /// <summary>Reads a board's rules.</summary>
    /// <param name="board">The board.</param>
    /// <param name="defaultClearance">The distance to keep where no clearance rule applies; 0.2 mm when not given.</param>
    public BoardRules(IPcbDocument board, Coord? defaultClearance = null)
    {
        foreach (var c in board.Classes)
        {
            var key = (c.Kind, c.Name.ToUpperInvariant());
            if (!_classes.TryGetValue(key, out var members)) _classes[key] = members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            members.UnionWith(c.Members);
        }
        foreach (var pair in board.DifferentialPairs)
        {
            _pairOfNet[pair.PositiveNetName] = pair.Name;
            _pairOfNet[pair.NegativeNetName] = pair.Name;
        }
        foreach (var p in board.ImpedanceProfiles) _profiles.TryAdd(p.Name, p);
        _nets = board.Nets.Select(n => n.Name).ToList();
        _pairs = board.DifferentialPairs.ToList();
        _roles = new Lazy<Dictionary<string, NetRole>>(() => Roles(board));
        _fast = new Lazy<HashSet<string>>(() => Fast(board));
        _rules = board.DesignRules.Where(r => r.Enabled).OrderBy(r => r.Priority).ToList();
        Ways = new SignalWays(board);
        foreach (var r in _rules) if (AsksForPaths(r.Scope)) _aboutPaths.Add(r);
        _clearances = _rules.Where(r => r.Constraint is PcbRuleConstraint.Clearance).ToList();
        _padsMatter = _clearances.Any(r => Asks(r.Scope) || Asks(r.SecondScope));
        _default = (defaultClearance ?? Coord.FromMm(0.2)).ToRaw();
        HolesMatter = _clearances.Any(r => ((PcbRuleConstraint.Clearance)r.Constraint).ByKind.Any(k => k.First == PcbScopeTest.Hole || k.Second == PcbScopeTest.Hole));
        LargestClearance = _clearances.Select(r => (PcbRuleConstraint.Clearance)r.Constraint)
            .SelectMany(c => c.ByKind.Select(k => (double)k.Gap.ToRaw()).Append(c.Gap.ToRaw())).Append(_default).Max();

        static bool Asks(PcbRuleScope s) => s switch
        {
            PcbRuleScope.Test t => t.Kind == PcbScopeTest.PadClass,
            PcbRuleScope.Not n => Asks(n.Inner),
            PcbRuleScope.And a => Asks(a.Left) || Asks(a.Right),
            PcbRuleScope.Or o => Asks(o.Left) || Asks(o.Right),
            _ => false,
        };
    }

    // The board's signal paths.
    internal SignalWays Ways { get; }

    private static bool AsksForPaths(PcbRuleScope s) => s switch
    {
        PcbRuleScope.Test t => t.Kind is PcbScopeTest.SignalPath or PcbScopeTest.SignalPathClass,
        PcbRuleScope.Not n => AsksForPaths(n.Inner),
        PcbRuleScope.And a => AsksForPaths(a.Left) || AsksForPaths(a.Right),
        PcbRuleScope.Or o => AsksForPaths(o.Left) || AsksForPaths(o.Right),
        _ => false,
    };

    // Whether a rule's lengths are those of whole signal paths, and not of nets.
    internal bool IsAboutPaths(PcbDesignRule rule) => _aboutPaths.Contains(rule);

    // No two objects are to be kept farther apart than this.
    internal double LargestClearance { get; }

    // Whether a rule has a distance from drilled holes to copper, which then goes for those with copper round them too.
    internal bool HolesMatter { get; }

    private bool In(PcbClassKind kind, string? name, string? member) =>
        name is not null && member is not null && _classes.TryGetValue((kind, name.ToUpperInvariant()), out var members) && members.Contains(member);

    // The pair something is, or is one net of.
    private string? PairOf(Subject s) => s.Pair ?? (s.Net is null ? null : _pairOfNet.GetValueOrDefault(s.Net));

    // Whether a scope covers something; null when that cannot be told.
    internal bool? Covers(PcbRuleScope scope, Subject s)
    {
        static bool Same(string? a, string? b) => a is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        switch (scope)
        {
            case PcbRuleScope.All:
                return true;
            case PcbRuleScope.Not n:
                return !Covers(n.Inner, s);
            case PcbRuleScope.And a:
                var l = Covers(a.Left, s);
                if (l == false) return false;
                var r = Covers(a.Right, s);
                return r == false ? false : l is null || r is null ? null : true;
            case PcbRuleScope.Or o:
                l = Covers(o.Left, s);
                if (l == true) return true;
                r = Covers(o.Right, s);
                return r == true ? true : l is null || r is null ? null : false;
            case PcbRuleScope.Test t:
                return t.Kind switch
                {
                    PcbScopeTest.Net => Same(t.Name, s.Net),
                    PcbScopeTest.NetClass => In(PcbClassKind.Net, t.Name, s.Net),
                    PcbScopeTest.DifferentialPair => t.Name is null ? PairOf(s) is not null : Same(t.Name, PairOf(s)),
                    PcbScopeTest.DifferentialPairClass => In(PcbClassKind.DifferentialPair, t.Name, PairOf(s)),
                    PcbScopeTest.SignalPath => s.Path is not null ? Same(t.Name, s.Path) : s.Net is not null && Ways.ByNet[s.Net].Any(w => Same(t.Name, w.Name)),
                    PcbScopeTest.SignalPathClass => s.Path is not null ? In(PcbClassKind.SignalPath, t.Name, s.Path) : s.Net is not null && Ways.ByNet[s.Net].Any(w => In(PcbClassKind.SignalPath, t.Name, w.Name)),
                    PcbScopeTest.Component => Same(t.Name, s.Component?.Designator),
                    PcbScopeTest.ComponentClass => In(PcbClassKind.Component, t.Name, s.Component?.Designator),
                    PcbScopeTest.Footprint => Same(t.Name, s.Component?.Name),
                    PcbScopeTest.AnyComponent => s.Component is not null,
                    PcbScopeTest.PadClass => In(PcbClassKind.Pad, t.Name, s.Pad),
                    PcbScopeTest.Layer => t.Layers.Count == 0 ? null : s.Kind is not (PcbScopeTest.Via or PcbScopeTest.ThroughHolePad) && t.Layers.Contains(s.Layer),
                    PcbScopeTest.ExistsOnLayer => t.Layers.Count == 0 ? null : t.Layers.Contains(s.Layer),
                    PcbScopeTest.Zone => s.Kind == PcbScopeTest.Zone && (t.Name is null || Same(t.Name, s.Zone?.Name)),
                    PcbScopeTest.Pad => s.Kind is PcbScopeTest.SmdPad or PcbScopeTest.ThroughHolePad,
                    _ => t.Kind == s.Kind,
                };
            default:
                return null;
        }
    }

    // The most important rule of a kind that surely covers something.
    private TConstraint? First<TConstraint>(Subject s) where TConstraint : PcbRuleConstraint => RuleFor<TConstraint>(s)?.Constraint as TConstraint;

    // The most important rule of a kind that surely covers something, by itself.
    internal PcbDesignRule? RuleFor<TConstraint>(Subject s) where TConstraint : PcbRuleConstraint =>
        RulesFor<TConstraint>(s).FirstOrDefault();

    // Every rule of a kind that surely covers something, the most important first. A limit to lengths is on whole signal paths when
    // its scope names them, and else on nets.
    internal IEnumerable<PcbDesignRule> RulesFor<TConstraint>(Subject s) where TConstraint : PcbRuleConstraint =>
        _rules.Where(rule => rule.Constraint is TConstraint
            && (rule.Constraint is not (PcbRuleConstraint.Length or PcbRuleConstraint.MatchedLength) || _aboutPaths.Contains(rule) == s.Path is not null)
            && Covers(rule.Scope, s) == true);

    // The most important rule of a kind that surely covers two things, one by each of its scopes.
    internal PcbDesignRule? RuleBetween<TConstraint>(Subject a, Subject b) where TConstraint : PcbRuleConstraint =>
        _rules.FirstOrDefault(rule => rule.Constraint is TConstraint
            && (Covers(rule.Scope, a) == true && Covers(rule.SecondScope, b) == true || Covers(rule.Scope, b) == true && Covers(rule.SecondScope, a) == true));

    // The impedance profile a net's tracks are made to on a layer: its pair's, or its own.
    internal string? Profile(string net, int layer) =>
        (_pairOfNet.ContainsKey(net) ? First<PcbRuleConstraint.PairGap>(new Subject(PcbScopeTest.Track, net, layer))?.Profile : null)
        ?? First<PcbRuleConstraint.TrackWidth>(new Subject(PcbScopeTest.Track, net, layer))?.Profile;

    private int SignatureOf(Subject s)
    {
        if (_subjects.TryGetValue(s, out var id)) return id;
        var first = _clearances.Select(r => Covers(r.Scope, s)).ToArray();
        var second = _clearances.Select(r => Covers(r.SecondScope, s)).ToArray();
        static char Mark(bool? b) => b is null ? '?' : b.Value ? '1' : '0';
        // A hole is no pad: it keeps the rule's distance for holes, or the plain gap where there is none, whatever is asked between pads and tracks.
        var kind = s.IsBareHole ? PcbScopeTest.Hole : s.Kind;
        var key = $"{(int)kind}:{string.Concat(first.Select(Mark))}{string.Concat(second.Select(Mark))}";
        if (!_signatures.TryGetValue(key, out id))
        {
            _signatures[key] = id = _seen.Count;
            _seen.Add((first, second, kind));
        }
        return _subjects[s] = id;
    }

    // Whether two pads of one component are left to its footprint, as the rule that covers them says.
    internal bool LeftToFootprint(CopperShape a, CopperShape b)
    {
        if (a.Component is null || !ReferenceEquals(a.Component, b.Component) || a.Source is not IPcbPad || b.Source is not IPcbPad) return false;
        var (a1, a2, _) = _seen[SignatureOf(a)];
        var (b1, b2, _) = _seen[SignatureOf(b)];
        for (var i = 0; i < _clearances.Count; i++)
            if (a1[i] == true && b2[i] == true || a2[i] == true && b1[i] == true) return ((PcbRuleConstraint.Clearance)_clearances[i].Constraint).IgnoresPadsInOneComponent;
        return false;
    }

    private int SignatureOf(CopperShape s) => s.Rules >= 0 ? s.Rules
        : s.Rules = SignatureOf(SubjectOf(s));

    private Subject SubjectOf(CopperShape s) => new(s.Kind, s.Net, s.Layer, s.Component, s.Zone, _padsMatter && s.Source is IPcbPad p ? $"{s.Component?.Designator}-{p.Designator}" : null, IsBareHole: s.IsBareHole);

    private readonly Dictionary<(string, int), double> _pairLeast = new();

    // The distance to keep between two shapes on different nets, in raw units, with what the holes through them ask for.
    internal double Clearance(CopperShape a, CopperShape b)
    {
        var gap = CopperGap(a, b);
        if (!HolesMatter) return gap;
        if (a.Ring is { } round) gap = Math.Max(gap, HoleGap(a, b) - round);
        if (b.Ring is { } other) gap = Math.Max(gap, HoleGap(b, a) - other);
        return gap;
    }

    // The distance from the edge of the hole through one shape to another shape; 0 where no rule has one.
    internal double HoleGap(CopperShape drilled, CopperShape other)
    {
        if (!HolesMatter || drilled.IsBareHole || other.IsBareHole) return 0;
        if (drilled.HoleRules < 0) drilled.HoleRules = SignatureOf(SubjectOf(drilled) with { IsBareHole = true });
        return Between(drilled.HoleRules, SignatureOf(other), true);
    }

    // The distance to keep between the copper of two shapes on different nets. The tracks and vias of a pair keep to the pair's
    // own gap where that is less.
    internal double CopperGap(CopperShape a, CopperShape b)
    {
        var gap = Between(SignatureOf(a), SignatureOf(b), false);
        if (_pairOfNet.Count == 0 || a.Net is null || b.Net is null || !Runs(a) || !Runs(b) || !_pairOfNet.TryGetValue(a.Net, out var pair)
            || !string.Equals(pair, _pairOfNet.GetValueOrDefault(b.Net), StringComparison.OrdinalIgnoreCase)) return gap;
        if (!_pairLeast.TryGetValue((pair, a.Layer), out var least))
            _pairLeast[(pair, a.Layer)] = least = PairGap(a.Net, a.Layer)?.Gap.Min.ToRaw() ?? double.MaxValue;
        return Math.Min(gap, least);
        static bool Runs(CopperShape s) => s.Kind is PcbScopeTest.Track or PcbScopeTest.Arc or PcbScopeTest.Via;
    }

    // For the hole of something with copper round it, only what a rule has for holes: its copper keeps the plain gap.
    private double Between(int x, int y, bool isForHole)
    {
        if (x > y) (x, y) = (y, x);
        var key = (x, y, isForHole);
        if (_gaps.TryGetValue(key, out var gap)) return gap;
        var (a1, a2, kindA) = _seen[x];
        var (b1, b2, kindB) = _seen[y];
        double maybe = 0, sure = -1;
        for (var i = 0; i < _clearances.Count && sure < 0; i++)
        {
            var one = And(a1[i], b2[i]);
            var other = And(a2[i], b1[i]);
            if (one == false && other == false) continue;
            var c = (PcbRuleConstraint.Clearance)_clearances[i].Constraint;
            double asked = isForHole ? 0 : c.Gap.ToRaw();
            foreach (var k in c.ByKind)
                if (Is(k.First, kindA) && Is(k.Second, kindB) || Is(k.First, kindB) && Is(k.Second, kindA)) asked = k.Gap.ToRaw();
            if (one == true || other == true) sure = asked;
            else maybe = Math.Max(maybe, asked);
        }
        return _gaps[key] = Math.Max(maybe, sure >= 0 ? sure : isForHole ? 0 : _default);

        static bool? And(bool? p, bool? q) => p == false || q == false ? false : p is null || q is null ? null : true;
        static bool Is(PcbScopeTest asked, PcbScopeTest kind) => asked == kind || asked == PcbScopeTest.Pad && kind is PcbScopeTest.SmdPad or PcbScopeTest.ThroughHolePad && asked == PcbScopeTest.Pad;
    }

    /// <summary>How wide a net's tracks are on a layer; null when no rule says, or when its rule leaves the layer out.</summary>
    /// <param name="net">The net.</param>
    /// <param name="layer">The layer's id.</param>
    /// <returns>The widths. A least or most the rule does not give is the preferred width.</returns>
    public PcbValueRange? TrackWidth(string net, int layer)
    {
        if (First<PcbRuleConstraint.TrackWidth>(new Subject(PcbScopeTest.Track, net, layer)) is not { } rule) return null;
        if (rule.ByLayer.TryGetValue(layer, out var range)) return Whole(range);
        // An impedance is reached only on the layers it was worked out for.
        return rule.Impedance is not null && rule.ByLayer.Count > 0 ? null : Whole(rule.Width);
    }

    /// <summary>Whether a width rule covers a net on a layer, whatever it says.</summary>
    internal bool HasWidthRule(string net, int layer) => First<PcbRuleConstraint.TrackWidth>(new Subject(PcbScopeTest.Track, net, layer)) is not null;

    /// <summary>The gap inside a differential pair, with the width of its tracks, on a layer; null when no rule says.</summary>
    /// <param name="net">One of the pair's nets.</param>
    /// <param name="layer">The layer's id.</param>
    /// <returns>The gap, the tracks' width when the rule gives one, and how far the two may run apart.</returns>
    public (PcbValueRange Gap, PcbValueRange? Width, Coord? MaxUncoupledLength)? PairGap(string net, int layer)
    {
        // The rule's scope may take in every net; it is about pairs all the same.
        if (!_pairOfNet.ContainsKey(net) || First<PcbRuleConstraint.PairGap>(new Subject(PcbScopeTest.Track, net, layer)) is not { } rule) return null;
        PcbValueRange? width = rule.WidthByLayer.TryGetValue(layer, out var w) ? Whole(w) : null;
        if (rule.ByLayer.TryGetValue(layer, out var gap)) return (Whole(gap), width, rule.MaxUncoupledLength);
        return rule.Impedance is not null && rule.ByLayer.Count > 0 ? null : (Whole(rule.Gap), width, rule.MaxUncoupledLength);
    }

    /// <summary>What the net is for, as far as the board tells.</summary>
    /// <param name="net">The net.</param>
    /// <returns>Its role; <see cref="NetRole.Signal"/> for one the board does not have.</returns>
    public NetRole RoleOf(string net) => _roles.Value.GetValueOrDefault(net);

    /// <summary>
    /// Whether a net carries something fast: one of a differential pair, one with an impedance to keep, one a rule asks a return path for,
    /// one that is matched to others within some 50 ps, or one that leads to such a net through a part in its path, such as a series resistor. That is the same signal, whatever rule its
    /// own piece has.
    /// </summary>
    /// <param name="net">The net.</param>
    /// <returns>Whether it is to be kept short, on one layer and over its reference.</returns>
    public bool IsFast(string net) => _fast.Value.Contains(net);

    private HashSet<string> Fast(IPcbDocument board)
    {
        // A return path asked for of every net tells none apart.
        var fast = _nets.Where(n => RoleOf(n) is NetRole.Pair or NetRole.Controlled || RoleOf(n) == NetRole.Signal && RuleFor<PcbRuleConstraint.ReturnPath>(new Subject(PcbScopeTest.Track, n, 0)) is { Scope: not PcbRuleScope.All })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        fast.UnionWith(Matched(board).Where(n => RoleOf(n) == NetRole.Signal));
        if (fast.Count == 0) return fast;
        var pads = board.Pads.Where(p => p.NetName is not null).GroupBy(p => p.NetName!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var series = board.Components.Where(c => c.Pads.Count == 2).Select(c => (A: c.Pads[0].NetName, B: c.Pads[1].NetName)).Where(p => p.A is not null && p.B is not null && !string.Equals(p.A, p.B, StringComparison.OrdinalIgnoreCase)).ToList();
        for (var more = true; more;)
        {
            more = false;
            foreach (var (a, b) in series)
                foreach (var (from, to) in new[] { (a!, b!), (b!, a!) })
                    if (fast.Contains(from) && RoleOf(to) == NetRole.Signal && pads.GetValueOrDefault(to) <= MostOnSignal) more |= fast.Add(to);
        }
        return fast;
    }

    // The nets that rules match closely to others: nobody does that to a slow signal.
    private IEnumerable<string> Matched(IPcbDocument board)
    {
        var layer = board.Layers.FirstOrDefault(l => l.IsCopper)?.Id ?? 0;
        var netOf = new Lazy<Dictionary<string, string>>(() => board.Components.SelectMany(c => c.Pads.Where(p => p.NetName is not null).Select(p => (Name: $"{c.Name}-{p.Designator}", Net: p.NetName!)))
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Net, StringComparer.OrdinalIgnoreCase));
        foreach (var rule in InForce.Where(r => r.Constraint is PcbRuleConstraint.MatchedLength { BetweenNets: true } m && SinglesOut(r.Scope)
            && (m.DelayTolerance is { } ps ? ps <= CloseMatch : m.Tolerance.ToMm() * 7 <= CloseMatch)))
        {
            var nets = IsAboutPaths(rule)
                ? board.SignalPaths.Where(p => Covers(rule.Scope, Subject.OfPath(p.Name)) == true).SelectMany(p => p.Pads).Select(p => netOf.Value.GetValueOrDefault(p)).OfType<string>()
                : _nets.Where(n => Covers(rule.Scope, new Subject(PcbScopeTest.Track, n, layer)) == true);
            foreach (var net in nets) yield return net;
        }
    }

    // Whether a scope is for some nets, and not for all there are or all of some layer or kind.
    internal static bool SinglesOut(PcbRuleScope scope) => scope switch
    {
        PcbRuleScope.Test { Name: { } name } when EveryName().IsMatch(name) => false,
        PcbRuleScope.Test { Name: not null, Kind: PcbScopeTest.Net or PcbScopeTest.NetClass or PcbScopeTest.DifferentialPair or PcbScopeTest.DifferentialPairClass or PcbScopeTest.SignalPath or PcbScopeTest.SignalPathClass } => true,
        PcbRuleScope.And a => SinglesOut(a.Left) || SinglesOut(a.Right),
        PcbRuleScope.Or o => SinglesOut(o.Left) || SinglesOut(o.Right),
        _ => false,
    };

    // The classes a program keeps of all there is.
    [GeneratedRegex("^All (?:Nets|Differential Pairs|xSignals|Signals)$|^<All ", RegexOptions.IgnoreCase)]
    private static partial Regex EveryName();

    private const double CloseMatch = 51;  // picoseconds
    private const int MostOnSignal = 6;     // a net with more pads than this is no piece of one signal's path

    // Supplies by their rules, their planes, their zones and names; the others by their tracks' rules.
    private Dictionary<string, NetRole> Roles(IPcbDocument board)
    {
        var roles = new Dictionary<string, NetRole>(StringComparer.OrdinalIgnoreCase);
        var pads = board.Pads.Where(p => p.NetName is not null).GroupBy(p => p.NetName!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var layer = board.Layers.FirstOrDefault(l => l.IsCopper)?.Id ?? 0;
        var poured = board.Zones.Select(z => z.NetName).Concat(board.Layers.Select(l => l.PlaneNet)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var net in _nets)
        {
            var track = new Subject(PcbScopeTest.Track, net, layer);
            roles[net] = _pairOfNet.ContainsKey(net) ? NetRole.Pair
                : IsNamedGround(net) && (poured.Contains(net) || pads.GetValueOrDefault(net) > 2) ? NetRole.Ground
                // A voltage of 0 also stands for one that was never given, so it takes the name to tell a ground.
                : First<PcbRuleConstraint.Supply>(new Subject(PcbScopeTest.Net, net, layer)) is { } supply ? supply.Voltage == 0 && IsNamedGround(net) ? NetRole.Ground : NetRole.Power
                : First<PcbRuleConstraint.TrackWidth>(track) is { Impedance: not null } or { Profile: not null } ? NetRole.Controlled
                : pads.GetValueOrDefault(net) > 2 && (poured.Contains(net) || IsNamedSupply(net)) ? NetRole.Power
                : NetRole.Signal;
        }
        return roles;
    }

    // A name that starts as supplies' do (3V3, +5V_USB, VDD_CORE, VBATT), and does not go on to tell what watches or steers one.
    internal static bool IsNamedSupply(string net) => SupplyName().IsMatch(net) && !WatchesSupply().IsMatch(net);

    [GeneratedRegex(@"^[+-]?(\d{1,3}V\d{0,2}|\d{1,3}\.\d{1,2}V)(?![0-9])|^[ADP]?V(CC|DD|EE|PP|BATT?|IN|BUS|SYS|OUT|IO|MOT|MOTOR|POS|NEG)(?![A-Z]{2})", RegexOptions.IgnoreCase)]
    private static partial Regex SupplyName();

    [GeneratedRegex(@"SENSE|SNS|_?FB|_EN|EN_|ENABLE|PG|GOOD|DET|MON|FAULT|ALERT|ERR|DIV|REF", RegexOptions.IgnoreCase)]
    private static partial Regex WatchesSupply();

    internal static bool IsNamedGround(string net) => net.Contains("GND", StringComparison.OrdinalIgnoreCase) || net.Contains("VSS", StringComparison.OrdinalIgnoreCase)
        || net.Equals("0V", StringComparison.OrdinalIgnoreCase) || net.Contains("GROUND", StringComparison.OrdinalIgnoreCase) || net.Contains("EARTH", StringComparison.OrdinalIgnoreCase);

    /// <summary>Everything the rules say of routing a net on a layer.</summary>
    /// <param name="net">The net.</param>
    /// <param name="layer">The layer's id.</param>
    /// <returns>The answers in one place.</returns>
    public NetRules For(string net, int layer)
    {
        var track = new Subject(PcbScopeTest.Track, net, layer);
        var pair = _pairOfNet.TryGetValue(net, out var name) ? _pairs.First(p => p.Name == name) : null;
        var pairRule = pair is null ? null : First<PcbRuleConstraint.PairGap>(track);
        var gap = PairGap(net, layer);
        var via = ViaSize(net);
        // Against a track of a net no rule singles out.
        var other = new CopperShape { Source = this, Kind = PcbScopeTest.Track, Layer = layer, Net = "" };
        return new NetRules(net, layer)
        {
            Role = RoleOf(net),
            MayRoute = MayRoute(net, layer),
            Width = gap?.Width ?? (HasPairRule(net, layer) && gap is null ? null : TrackWidth(net, layer)),
            Clearance = Coord.FromRaw((int)Math.Round(CopperGap(new CopperShape { Source = net, Kind = PcbScopeTest.Track, Layer = layer, Net = net }, other))),
            ViaDiameter = via?.Diameter, ViaHole = via?.Hole,
            Impedance = pairRule?.Impedance ?? First<PcbRuleConstraint.TrackWidth>(track)?.Impedance,
            DelayPerMillimetre = Profile(net, layer) is { } profile && _profiles.TryGetValue(profile, out var p2) && p2.ByLayer.TryGetValue(layer, out var made) ? made.Delay : null,
            Pair = pair?.Name,
            Partner = pair is null ? null : string.Equals(pair.PositiveNetName, net, StringComparison.OrdinalIgnoreCase) ? pair.NegativeNetName : pair.PositiveNetName,
            PairGap = gap?.Gap, MaxUncoupledLength = pairRule?.MaxUncoupledLength,
            MatchedWith = MatchedWith(net, layer),
            IsChain = IsChain(net),
        };
    }

    // The nets whose lengths a net's is to match, by themselves or as part of a signal path.
    private List<string> MatchedWith(string net, int layer)
    {
        static bool Alike(PcbDesignRule r) => ((PcbRuleConstraint.MatchedLength)r.Constraint).BetweenNets;
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in RulesFor<PcbRuleConstraint.MatchedLength>(new Subject(PcbScopeTest.Track, net, layer)).Where(Alike))
            result.UnionWith(_nets.Where(n => Covers(rule.Scope, new Subject(PcbScopeTest.Track, n, layer)) == true));
        var own = Ways.ByNet[net].ToList();
        foreach (var rule in own.SelectMany(w => RulesFor<PcbRuleConstraint.MatchedLength>(Subject.OfPath(w.Name))).Where(Alike).Distinct())
            result.UnionWith(Ways.All.Where(w => !own.Contains(w) && Covers(rule.Scope, Subject.OfPath(w.Name)) == true).SelectMany(w => w.Nets));
        result.Remove(net);
        return _nets.Where(result.Contains).ToList();
    }

    // Whether a net's pads are to be joined one after another, with no branches.
    internal bool IsChain(string net) => First<PcbRuleConstraint.Topology>(new Subject(PcbScopeTest.Track, net, 0)) is { Order: PcbTopology.DaisyChain };

    // The rule that sets the distance between two shapes, for a report; null when none surely does.
    internal string? ClearanceRule(CopperShape a, CopperShape b)
    {
        var (a1, a2, _) = _seen[SignatureOf(a)];
        var (b1, b2, _) = _seen[SignatureOf(b)];
        for (var i = 0; i < _clearances.Count; i++)
            if (a1[i] == true && b2[i] == true || a2[i] == true && b1[i] == true) return _clearances[i].Name;
        return null;
    }

    // Whether a pair rule covers a net on a layer, whatever it says.
    internal bool HasPairRule(string net, int layer) => _pairOfNet.ContainsKey(net) && First<PcbRuleConstraint.PairGap>(new Subject(PcbScopeTest.Track, net, layer)) is not null;

    /// <summary>The size of a net's vias; null when no rule says.</summary>
    /// <param name="net">The net.</param>
    /// <returns>The copper's diameter and the hole's.</returns>
    public (PcbValueRange Diameter, PcbValueRange Hole)? ViaSize(string net) =>
        First<PcbRuleConstraint.ViaSize>(new Subject(PcbScopeTest.Via, net, 0)) is { } rule ? (Whole(rule.Diameter), Whole(rule.Hole)) : null;

    /// <summary>The least copper round a net's via holes; null when no rule says.</summary>
    internal Coord? AnnularRing(string net) => First<PcbRuleConstraint.AnnularRing>(new Subject(PcbScopeTest.Via, net, 0))?.Width;

    // The size to give a net's vias: what its rule prefers, with as much copper round the hole as another asks for.
    internal (Coord Diameter, Coord Hole) ViaToUse(string net, Coord? usualDiameter = null, Coord? usualHole = null)
    {
        var rule = ViaSize(net);
        var (diameter, hole) = (rule?.Diameter.Preferred ?? usualDiameter ?? Coord.FromMm(0.6), rule?.Hole.Preferred ?? usualHole ?? Coord.FromMm(0.3));
        if (AnnularRing(net) is not { } ring || hole + ring * 2 <= diameter) return (diameter, hole);
        // The smallest hole, and more copper if that is not enough.
        hole = rule?.Hole.Min ?? hole;
        return (Coord.Max(diameter, hole + ring * 2), hole);
    }

    // The rules that are in force.
    internal IReadOnlyList<PcbDesignRule> InForce => _rules;

    // The sizes the hole of a via or pad may have, with the rule that says so.
    internal (PcbRuleConstraint.HoleSize Size, string Rule)? HoleSize(PcbScopeTest kind, string? net) =>
        RuleFor<PcbRuleConstraint.HoleSize>(new Subject(kind, net, 0)) is { Constraint: PcbRuleConstraint.HoleSize size } rule ? (size, rule.Name) : null;

    /// <summary>Whether a net may be routed on a layer.</summary>
    /// <param name="net">The net.</param>
    /// <param name="layer">The layer's id.</param>
    /// <returns>True when its routing layers rule has the layer, or it has no such rule.</returns>
    public bool MayRoute(string net, int layer) => First<PcbRuleConstraint.RoutingLayers>(new Subject(PcbScopeTest.Track, net, layer)) is not { } rule || rule.Layers.Contains(layer);

    /// <summary>The distance a net's tracks or vias keep from the board's edge; null when no rule says.</summary>
    internal double? EdgeClearance(string? net, int layer, PcbScopeTest kind) => First<PcbRuleConstraint.EdgeClearance>(new Subject(kind, net, layer))?.Gap.ToRaw();

    /// <summary>The distance between holes; null when no rule says.</summary>
    internal double? HoleToHole(string? net) => First<PcbRuleConstraint.HoleToHole>(new Subject(PcbScopeTest.Via, net, 0))?.Gap.ToRaw();

    // A range with what it leaves at nothing filled in.
    private static PcbValueRange Whole(PcbValueRange r)
    {
        var preferred = r.Preferred > Coord.Zero ? r.Preferred : r.Min > Coord.Zero ? r.Min : r.Max;
        if (r.Max > Coord.Zero && preferred > r.Max) preferred = r.Max;
        if (preferred < r.Min) preferred = r.Min;
        return new PcbValueRange(r.Min > Coord.Zero ? r.Min : preferred, preferred, r.Max > Coord.Zero ? r.Max : preferred);
    }
}
