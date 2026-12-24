using System.Text.RegularExpressions;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Nets;

namespace OriginalCircuit.Eda.Layout;

/// <summary>One signal of an interface, at one of its devices.</summary>
/// <param name="Signal">What it is, by the library's name for it.</param>
/// <param name="Key">What tells it from the others that are the same: its number, lane and channel. The halves of a pair have the same.</param>
/// <param name="IsNegative">Which half of a pair it is; null for a single signal.</param>
/// <param name="Pins">The pins it goes by: the first at the host, then those it enters and leaves each part in its way by, and the last at the device.</param>
/// <param name="Nets">The nets it goes over, in the same order.</param>
public sealed record InterfaceSignal(string Signal, string Key, bool? IsNegative, IReadOnlyList<INetPin> Pins, IReadOnlyList<INet> Nets)
{
    /// <summary>The lane it is in, for a memory; empty for none.</summary>
    public string Lane { get; init; } = "";

    /// <summary>The channel it is in; empty for none.</summary>
    public string Channel { get; init; } = "";

    /// <summary>
    /// Whether it goes from the positive half of a pair at one end to the negative half at the other, by the names of the pins at both.
    /// </summary>
    public bool IsCrossed { get; init; }
}

/// <summary>An interface found in a design.</summary>
/// <param name="Name">Its name: the kind's, with a designator where there are several of the kind.</param>
/// <param name="Kind">What it is.</param>
/// <param name="Hosts">The parts at one end: the controllers.</param>
/// <param name="Devices">The parts at the other end, whose pins tell what it is.</param>
/// <param name="Signals">Its signals, device by device. One that goes to several devices is there for each.</param>
/// <param name="Limits">What it asks of the board, between these parts.</param>
public sealed record DesignInterface(string Name, InterfaceKind Kind, IReadOnlyList<INetlistPart> Hosts, IReadOnlyList<INetlistPart> Devices, IReadOnlyList<InterfaceSignal> Signals, InterfaceLimits Limits)
{
    /// <inheritdoc/>
    public override string ToString() =>
        $"{Name}, {Kind.Title}: {Few(Hosts)} to {Few(Devices)}, {Signals.SelectMany(s => s.Nets).Distinct().Count()} nets";

    private static string Few(IReadOnlyList<INetlistPart> parts) => string.Join(", ", parts.Take(4).Select(p => p.Designator)) + (parts.Count > 4 ? $" and {parts.Count - 4} more" : "");
}

// Tells the interfaces of a design by the names of its parts' pins.
internal sealed partial class InterfaceFinder
{
    private const double MostInSeries = 330;        // ohms: more than that is not in a fast signal's way

    private sealed record Route(List<INetPin> Pins, List<INet> Nets);

    private sealed record Hit(INetPin Pin, string Signal, string Key, string Lane, string Channel, bool? IsNegative, List<Route> Routes);

    private sealed record Candidate(InterfaceKind Kind, int Order, INetlistPart Part, List<Hit> Hits);

    private readonly DesignIntent _intent;
    private readonly InterfaceLibrary _library;
    private readonly IReadOnlyDictionary<string, string> _told;
    private readonly Dictionary<INetPin, List<Route>> _routes = new(ReferenceEqualityComparer.Instance);

    private InterfaceFinder(DesignIntent intent, InterfaceLibrary library, IReadOnlyDictionary<string, string> told) => (_intent, _library, _told) = (intent, library, told);

    public static List<DesignInterface> Find(DesignIntent intent, InterfaceLibrary library, IReadOnlyDictionary<string, string> told) => new InterfaceFinder(intent, library, told).Find();

    private List<DesignInterface> Find()
    {
        foreach (var (part, name) in _told)
        {
            if (!_intent.Netlist.Parts.Any(p => Same(p.Designator, part))) throw new ArgumentException($"The design has no part {part}.");
            if (!Same(name, "none") && !_library.Kinds.Any(k => Same(k.Name, name))) throw new ArgumentException($"There is no interface {name}. There are {string.Join(", ", _library.Kinds.Select(k => k.Name).Distinct())}.");
        }
        var candidates = new List<Candidate>();
        foreach (var part in _intent.Netlist.Parts.Where(p => _intent.KindOf(p) is PartKind.Chip or PartKind.Connector && p.Pins.Any(_intent.IsEnd) && !IsGuard(p)))
        {
            var told = _told.FirstOrDefault(t => Same(t.Key, part.Designator)).Value;
            var text = TextOf(part);
            foreach (var (kind, order) in _library.Kinds.Select((k, i) => (k, i)))
                if (told is null ? kind.Parts?.IsMatch(text) != false : Same(kind.Name, told)) candidates.AddRange(At(part, kind, order));
        }

        // The same interface is told at both its ends, and at each memory on a bus: what shares nets is one.
        var groups = new List<List<Candidate>>();
        foreach (var c in candidates.OrderByDescending(c => c.Hits.Count).ThenBy(c => c.Order).ThenByDescending(c => _intent.KindOf(c.Part) == PartKind.Connector))
        {
            var with = groups.Where(g => Same(g[0].Kind.Name, c.Kind.Name) && (c.Kind.IsPooled || g.Any(o => NetsOf(o).Overlaps(NetsOf(c))))).ToList();
            if (with.Count == 0) groups.Add([c]);
            else
            {
                with[0].Add(c);
                foreach (var other in with.Skip(1))
                {
                    with[0].AddRange(other);
                    groups.Remove(other);
                }
            }
        }

        // A net is of one interface: that which explains the most.
        var claimed = new Dictionary<INet, string>();
        var found = new List<(InterfaceKind Kind, List<INetlistPart> Hosts, List<INetlistPart> Devices, List<InterfaceSignal> Signals)>();
        foreach (var group in groups.OrderByDescending(g => g.SelectMany(NetsOf).Distinct().Count()).ThenBy(g => g[0].Order))
        {
            bool IsFree(Hit h, InterfaceKind kind) => !h.Routes.SelectMany(r => r.Nets).Any(n => claimed.TryGetValue(n, out var by) && !Same(by, kind.Name));
            var left = group.Select(c => c with { Hits = c.Hits.Where(h => IsFree(h, c.Kind)).ToList() }).Where(c => IsEnough(c.Kind, c.Hits)).ToList();
            if (left.Count == 0) continue;
            var (hosts, devices, signals) = Join(left);
            foreach (var net in signals.SelectMany(s => s.Nets)) claimed.TryAdd(net, left[0].Kind.Name);
            found.Add((left[0].Kind, hosts, devices, signals));
        }
        return found.OrderBy(f => f.Kind.Name, StringComparer.OrdinalIgnoreCase).GroupBy(f => f.Kind.Name, StringComparer.OrdinalIgnoreCase).SelectMany(g => g.Select(f => new DesignInterface(
            g.Count() == 1 ? g.Key : $"{g.Key}_{NameOf(f.Hosts, f.Devices)}{(f.Kind.IsEach && g.Count(o => NameOf(o.Hosts, o.Devices) == NameOf(f.Hosts, f.Devices)) > 1 ? $"_{f.Signals[0].Key}" : "")}", f.Kind, f.Hosts, f.Devices, f.Signals, f.Kind.LimitsFor(f.Hosts.Concat(f.Devices).SelectMany(NumbersOf))))
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)).ToList();

        string NameOf(List<INetlistPart> hosts, List<INetlistPart> devices) => (devices.Concat(hosts).FirstOrDefault(p => _intent.KindOf(p) == PartKind.Connector) ?? devices[0]).Designator.Replace(' ', '_');
    }

    private static HashSet<INet> NetsOf(Candidate c) => c.Hits.SelectMany(h => h.Routes).SelectMany(r => r.Nets).ToHashSet();

    // Which end is which: a device's host is the part all its signals end at, and is no device itself.
    private (List<INetlistPart> Hosts, List<INetlistPart> Devices, List<InterfaceSignal> Signals) Join(List<Candidate> group)
    {
        var hosts = new List<INetlistPart>();
        var devices = new List<INetlistPart>();
        var signals = new List<InterfaceSignal>();
        var half = new Dictionary<INetPin, bool>(ReferenceEqualityComparer.Instance);
        foreach (var hit in group.SelectMany(c => c.Hits))
            if (hit.IsNegative is { } n) half.TryAdd(hit.Pin, n);
        foreach (var c in group)
        {
            if (hosts.Contains(c.Part) && !c.Kind.IsPooled) continue;
            var ends = c.Hits.SelectMany(h => h.Routes.Select(r => _intent.PartOf(r.Pins[^1])).Distinct()).GroupBy(p => p).ToList();
            // Several memories on a bus are at the ends of each other's addresses, never of all signals.
            var most = ends.Max(e => e.Count());
            var host = ends.Where(e => e.Count() == most && !devices.Contains(e.Key)).Select(e => e.Key).MaxBy(p => p.Pins.Count) ?? ends.MaxBy(e => e.Count())!.Key;
            if (!devices.Contains(c.Part)) devices.Add(c.Part);
            foreach (var hit in c.Hits)
            {
                var (pins, nets) = hit.Routes.OrderBy(r => _intent.PartOf(r.Pins[^1]) == host ? 0 : 1).ThenBy(r => r.Pins.Count).First();
                var end = _intent.PartOf(pins[^1]);
                if (!hosts.Contains(end) && !devices.Contains(end)) hosts.Add(end);
                var signal = new InterfaceSignal(hit.Signal, hit.Key, hit.IsNegative, Enumerable.Reverse(pins).ToList(), Enumerable.Reverse(nets).ToList())
                {
                    IsCrossed = hit.IsNegative is { } own && half.TryGetValue(pins[^1], out var there) && there != own,
                    Lane = hit.Lane.Length > 0 ? $"{c.Part.Designator}/{hit.Channel}{hit.Lane}" : "", Channel = hit.Channel.Length > 0 ? $"{c.Part.Designator}/{hit.Channel}" : "",
                };
                // Read from the other end it is no other signal.
                if (!signals.Any(s => s.Pins[0] == signal.Pins[^1] && s.Pins[^1] == signal.Pins[0] || s.Pins[^1] == signal.Pins[^1])) signals.Add(signal);
            }
        }
        return (hosts, devices.Where(d => signals.Any(s => _intent.PartOf(s.Pins[^1]) == d)).ToList(), signals);
    }

    // What a part has of an interface: once, or for each pair by itself.
    private List<Candidate> At(INetlistPart part, InterfaceKind kind, int order)
    {
        var hits = new List<Hit>();
        var seen = new HashSet<string>();
        foreach (var pin in part.Pins.DistinctBy(p => p.PinDesignator, StringComparer.OrdinalIgnoreCase))
        {
            var names = Names(pin);
            var match = First(names, kind.Signals.Where(s => !kind.Marks.Contains(s.Signal)));
            foreach (var (signal, pattern) in kind.Signals)
                if ((kind.Marks.Contains(signal) || kind.Without.Contains(signal)) && names.Any(pattern.IsMatch)) seen.Add(signal);
            if (_intent.NetOf(pin) is not { } net || _intent.RoleOf(net) != NetRole.Signal) continue;
            if (match is null && kind.Nets.Count > 0 && IsSilent(pin)) match = First([Normal(net.Name)], kind.Nets);
            if (match is not { } found || RoutesFrom(pin) is not { Count: > 0 } routes) continue;
            string All(string group) => string.Concat(found.Match.Groups[group].Captures.Where(c => c.Length > 0).Select(c => c.Value.ToUpperInvariant()));
            var (number, channel, lane) = (All("i"), All("c"), All("l"));
            // Lanes are named for the low and the high byte, or numbered, or eight bits each.
            if (lane is "L" or "U") lane = lane == "L" ? "0" : "1";
            else if (lane.Length == 0 && kind.Signals.First(s => s.Signal == found.Signal).Pattern.GetGroupNames().Contains("l")) lane = int.TryParse(number, out var bit) ? $"{bit / 8}" : "0";
            bool? isNegative = kind.Pairs.Contains(found.Signal) ? All("p") is [.., '-' or 'N' or 'C' or 'B' or 'M' or '#'] : null;
            hits.Add(new Hit(pin, found.Signal, $"{All("k")}{number}{channel}{All("l")}", lane, channel, isNegative, routes));
        }
        if (kind.Without.Any(seen.Contains) || kind.Needs.Any(n => kind.Marks.Contains(n.Signal) && !seen.Contains(n.Signal))) return [];

        // Half a pair is none, and the same pair at other pins of a connector is one.
        var pairs = hits.Where(h => h.IsNegative is not null).GroupBy(h => (h.Signal, h.Key)).Where(g => g.Any(h => h.IsNegative == true) && g.Any(h => h.IsNegative == false))
            .Select(g => (Positive: g.First(h => h.IsNegative == false), Negative: g.First(h => h.IsNegative == true)))
            .Where(p => _intent.NetOf(p.Positive.Pin) != _intent.NetOf(p.Negative.Pin)).DistinctBy(p => (_intent.NetOf(p.Positive.Pin), _intent.NetOf(p.Negative.Pin))).ToList();
        if (kind.IsEach) return pairs.Select(p => new Candidate(kind, order, part, [p.Positive, p.Negative])).Where(c => IsEnough(kind, c.Hits)).ToList();
        var all = hits.Where(h => h.IsNegative is null).DistinctBy(h => _intent.NetOf(h.Pin)).Concat(pairs.SelectMany(p => new[] { p.Positive, p.Negative })).ToList();
        return IsEnough(kind, all) ? [new Candidate(kind, order, part, all)] : [];

        static (string Signal, Match Match)? First(IReadOnlyList<string> names, IEnumerable<(string Signal, Regex Pattern)> signals)
        {
            foreach (var name in names)
                foreach (var (signal, pattern) in signals)
                    if (pattern.Match(name) is { Success: true } m) return (signal, m);
            return null;
        }
    }

    private static bool IsEnough(InterfaceKind kind, List<Hit> hits) =>
        hits.Count > 0 && kind.Needs.All(n => kind.Marks.Contains(n.Signal) || hits.Where(h => h.Signal == n.Signal).Select(h => (h.Key, h.IsNegative is null ? h.Pin.PinDesignator : "")).Distinct().Count() >= n.Count);

    // The ways a signal can go from a pin to other parts, the shortest first.
    private List<Route> RoutesFrom(INetPin start)
    {
        if (_routes.TryGetValue(start, out var known)) return known;
        var routes = new List<Route>();
        var from = _intent.PartOf(start);
        var seen = new HashSet<INet> { _intent.NetOf(start)! };
        var open = new Queue<Route>([new Route([start], [_intent.NetOf(start)!])]);
        while (open.TryDequeue(out var at))
        {
            foreach (var pin in at.Nets[^1].Pins.Where(p => _intent.IsEnd(p) && _intent.PartOf(p) is var part && part != from && !IsGuard(part)))
                routes.Add(new Route([.. at.Pins, pin], at.Nets));
            if (at.Nets.Count > 4) continue;
            foreach (var (into, outOf, net) in _intent.Onward(at.Nets[^1]))
                if (!(PartKinds.Ohms(_intent.PartOf(into)) > MostInSeries) && seen.Add(net)) open.Enqueue(new Route([.. at.Pins, into, outOf], [.. at.Nets, net]));
        }
        return _routes[start] = routes;
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // What only guards a signal is not where it goes.
    private static bool IsGuard(INetlistPart part) => part.Pins.Count <= 24 && Guard().IsMatch($"{part.Comment} {part.Description}");

    internal static IEnumerable<string> NumbersOf(INetlistPart part) =>
        new[] { part.Comment }.Concat(part.ParameterNames.Where(n => NumberName().IsMatch(n)).Select(part.Parameter)).OfType<string>().Where(t => t.Length > 0).Select(t => t.Trim());

    private static string TextOf(INetlistPart part) => string.Join(" | ", new[] { part.Comment, part.Description }.Concat(part.ParameterNames.Select(part.Parameter)).Where(t => t is { Length: > 0 and < 120 }));

    // A pin whose name is only a number, a place on the package or one of many uses does not tell what is on it.
    private static bool IsSilent(INetPin pin) => string.IsNullOrEmpty(pin.PinName) || Same(pin.PinName, pin.PinDesignator) || pin.PinName.All(char.IsAsciiDigit) || pin.PinName.Split('/').Any(n => GeneralPurpose().IsMatch(n.Trim()));

    // The names a pin has: each of its uses, in capitals, with a mark behind one that is low when active.
    internal static IReadOnlyList<string> Names(INetPin pin)
    {
        if (string.IsNullOrEmpty(pin.PinName)) return [];
        var names = pin.PinName.Split('/', ',').Select(Normal).Where(n => n.Length > 0).ToList();
        return names.Any(n => GeneralPurpose().IsMatch(n)) ? [] : names;
    }

    private const char EnDash = (char)0x2013;

    private static string Normal(string name)
    {
        var bar = Barred().Match(name.Trim());
        var isLow = bar.Success || name.Contains('\\', StringComparison.Ordinal);
        var text = (bar.Success ? bar.Groups[1].Value : name.Trim()).Replace("\\", "", StringComparison.Ordinal).Replace(EnDash, '-').ToUpperInvariant();
        // A hyphen between words is as good as a space; one at the end tells the half of a pair.
        text = Between().Replace(text, "_");
        return isLow && !text.EndsWith('#') ? text + "#" : text;
    }

    [GeneratedRegex(@"\bESD|\bTVS\b|PROTECTION|SUPPRESSOR", RegexOptions.IgnoreCase)]
    private static partial Regex Guard();

    [GeneratedRegex(@"part ?(?:number|no\.?)|\bMPN\b|^manufacturer part", RegexOptions.IgnoreCase)]
    private static partial Regex NumberName();

    [GeneratedRegex(@"^(?:P[A-K]_?\d{1,2}|P\d{1,2}[._]\d{1,2}|GPIO.*|IO_?[LB]?\d+_.*|IO_L.*|MIO_?\d+.*|PS_MIO.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex GeneralPurpose();

    [GeneratedRegex(@"^~\{?([^{}~]+)\}?~?$")]
    private static partial Regex Barred();

    [GeneratedRegex(@"[\s.]+(?=\w)|(?<=\w)-(?=\w)")]
    private static partial Regex Between();
}
