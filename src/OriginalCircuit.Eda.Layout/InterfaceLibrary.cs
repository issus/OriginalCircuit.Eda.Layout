using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>An impedance, with where it is from.</summary>
/// <param name="Ohms">The impedance; null for none asked.</param>
/// <param name="From">Who asks it.</param>
public sealed record ImpedanceLimit(double? Ohms, string? From);

/// <summary>What the pairs of an interface are to be like.</summary>
/// <param name="Ohms">Their differential impedance; null for none asked.</param>
/// <param name="From">Who asks that.</param>
/// <param name="Within">How closely the two halves of a pair match, such as 5 mil or 2 ps; null for nothing asked.</param>
/// <param name="WithinFrom">Who asks that.</param>
public sealed record PairLimit(double? Ohms, string? From, string? Within, string? WithinFrom);

/// <summary>Signals of an interface that are to be as long as each other.</summary>
/// <param name="Name">The group's name.</param>
/// <param name="Of">The names of its signals.</param>
/// <param name="Within">How closely they match, such as 25 mil or 10 ps.</param>
/// <param name="From">Who asks it.</param>
public sealed record MatchLimit(string Name, IReadOnlyList<string> Of, string? Within, string? From)
{
    /// <summary>Whether each lane is a group for itself.</summary>
    public bool ByLane { get; init; }

    /// <summary>Whether each channel is a group for itself.</summary>
    public bool ByChannel { get; init; }

    /// <summary>Whether the signals go from one device to the next where there are several.</summary>
    public bool Chain { get; init; }
}

/// <summary>What an interface asks of a board. What is null is not asked.</summary>
public sealed record InterfaceLimits
{
    /// <summary>The impedance of its single tracks.</summary>
    public ImpedanceLimit? Single { get; init; }

    /// <summary>What its pairs are to be like.</summary>
    public PairLimit? Pair { get; init; }

    /// <summary>What is to be as long as each other.</summary>
    public IReadOnlyList<MatchLimit> Groups { get; init; } = [];

    /// <summary>How long its signals may be, such as 5 in, with who says so.</summary>
    public (string Length, string? From)? Longest { get; init; }

    /// <summary>What there is to know that no rule can say.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>A kind of interface: how it is told from the names of pins, and what it asks of a board.</summary>
public sealed class InterfaceKind
{
    internal InterfaceKind(string name, string title) => (Name, Title) = (name, title);

    /// <summary>Its short name, which the names of its rules begin with.</summary>
    public string Name { get; }

    /// <summary>What it is, in words.</summary>
    public string Title { get; }

    /// <summary>What it asks where no chip on it has a guide of its own.</summary>
    public InterfaceLimits Limits { get; internal init; } = new();

    /// <summary>The names of the signals that are pairs.</summary>
    public IReadOnlyList<string> Pairs { get; internal init; } = [];

    internal Regex? Parts { get; init; }
    internal IReadOnlyList<(string Signal, Regex Pattern)> Signals { get; init; } = [];
    internal IReadOnlyList<(string Signal, Regex Pattern)> Nets { get; init; } = [];
    internal IReadOnlySet<string> Marks { get; init; } = new HashSet<string>();
    internal IReadOnlyList<(string Signal, int Count)> Needs { get; init; } = [];
    internal IReadOnlyList<string> Without { get; init; } = [];
    internal bool IsEach { get; init; }
    internal bool IsPooled { get; init; }
    internal IReadOnlyList<(Regex Parts, InterfaceLibrary.LimitsData Limits)> Hosts { get; init; } = [];
    internal InterfaceLibrary.KindData Data { get; init; } = new();

    /// <summary>What it asks between chips, by what their own guides say where they are known here.</summary>
    /// <param name="partNumbers">The numbers of the parts at its ends.</param>
    /// <returns>The limits.</returns>
    public InterfaceLimits LimitsFor(IEnumerable<string> partNumbers)
    {
        ArgumentNullException.ThrowIfNull(partNumbers);
        var numbers = partNumbers.ToList();
        var own = Hosts.Where(h => numbers.Any(h.Parts.IsMatch)).Select(h => h.Limits).ToList();
        return own.Count == 0 ? Limits : InterfaceLibrary.Build(own.Aggregate(Data.Limits ?? new InterfaceLibrary.LimitsData(), (all, more) => all.With(more)));
    }

    /// <inheritdoc/>
    public override string ToString() => $"{Name}: {Title}";
}

/// <summary>The interfaces that are known, with what each asks of a board and who says so.</summary>
/// <remarks>
/// It is read from a text in JSON, so more can be added, or others given in place of these, without a change to the program:
/// see <see cref="Read"/>. The file these are from tells how it is written.
/// </remarks>
public sealed partial class InterfaceLibrary
{
    private static readonly Lazy<InterfaceLibrary> Known = new(() =>
    {
        using var text = new StreamReader(typeof(InterfaceLibrary).Assembly.GetManifestResourceStream("Interfaces.json")!);
        return Read(text.ReadToEnd());
    });

    private InterfaceLibrary(IReadOnlyList<InterfaceKind> kinds) => Kinds = kinds;

    /// <summary>The interfaces known here.</summary>
    public static InterfaceLibrary Default => Known.Value;

    /// <summary>The interfaces, in the order they are tried in. One that is told in several ways is there once for each.</summary>
    public IReadOnlyList<InterfaceKind> Kinds { get; }

    /// <summary>Reads interfaces.</summary>
    /// <param name="json">The text: a list of interfaces, or an object with the list as its "interfaces".</param>
    /// <param name="besides">
    /// Interfaces to keep besides; null for none. One the text gives signals for replaces those of its name. Where the text has only
    /// limits for a name, they go before all that is known of it, the guides of chips among them.
    /// </param>
    /// <returns>The interfaces.</returns>
    /// <exception cref="FormatException">The text is not as it should be.</exception>
    public static InterfaceLibrary Read(string json, InterfaceLibrary? besides = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        LibraryData data;
        try
        {
            using var text = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            data = text.RootElement.ValueKind == JsonValueKind.Array ? new LibraryData(text.RootElement.Deserialize<IReadOnlyList<KindData>>(Json))
                : text.RootElement.Deserialize<LibraryData>(Json) ?? throw new FormatException("There is nothing in it.");
        }
        catch (JsonException e) { throw new FormatException($"The interfaces are not as they should be: {e.Message}", e); }
        var made = new Dictionary<string, KindData>(StringComparer.OrdinalIgnoreCase);
        var kinds = new List<InterfaceKind>();
        var kept = besides?.Kinds.ToList() ?? [];
        foreach (var given in data.Interfaces ?? throw new FormatException("It has no list of interfaces."))
        {
            if (string.IsNullOrWhiteSpace(given.Name)) throw new FormatException("An interface has no name.");
            bool IsIt(InterfaceKind k) => string.Equals(k.Name, given.Name, StringComparison.OrdinalIgnoreCase);
            try
            {
                if (given is { Signals: null, Like: null } && !made.ContainsKey(given.Name) && kept.Any(IsIt))
                {
                    if (!given.IsOnlyLimits) throw new FormatException($"{given.Name} has no signals, so it can only give other limits for the one that is known. To tell it in another way, give it signals or let it be like another.");
                    kept = kept.Select(k => IsIt(k) ? Build(k.Data.Asking(given)) : k).ToList();
                    continue;
                }
                var k = given;
                if (given.Like is { } name)
                    k = given.After(made.GetValueOrDefault(name) ?? kept.FirstOrDefault(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase))?.Data
                        ?? throw new FormatException($"{given.Name} is to be like {name}, which is not known, or comes after it."));
                made.TryAdd(given.Name, k);
                kinds.Add(Build(k));
            }
            catch (ArgumentException e) { throw new FormatException($"{given.Name}: {e.Message}", e); }
        }
        kinds.AddRange(kept.Where(k => !made.ContainsKey(k.Name)));
        return new InterfaceLibrary(kinds);
    }

    // Who asks a thing nobody is named for.
    internal const string Unnamed = "the list of interfaces";

    private static InterfaceKind Build(KindData k)
    {
        var signals = (k.Signals ?? throw new FormatException($"{k.Name} has no signals.")).Select(s => (s.Key, Pattern(s.Value))).ToList();
        string Known(string signal) => signals.Any(s => s.Key == signal) ? signal : throw new FormatException($"{k.Name} has no signal {signal}.");
        var limits = Build(k.Limits ?? new LimitsData());
        foreach (var signal in (k.Pairs ?? []).Concat(k.Marks ?? []).Concat(k.Without ?? [])) Known(signal);
        return new InterfaceKind(k.Name!, k.Title ?? k.Name!)
        {
            Limits = limits, Data = k, Pairs = k.Pairs ?? [],
            Parts = k.Parts is null ? null : new Regex(k.Parts, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
            Signals = signals, Nets = (k.Nets ?? []).Select(s => (Known(s.Key), Pattern(s.Value))).ToList(),
            Marks = (k.Marks ?? []).ToHashSet(), Without = k.Without ?? [],
            Needs = (k.Needs ?? []).Select(n => n.Split('*')).Select(n => (Known(n[0]), n.Length > 1 ? int.Parse(n[1], CultureInfo.InvariantCulture) : 1)).ToList(),
            IsEach = k.Each ?? false, IsPooled = k.Pooled ?? false,
            Hosts = (k.Hosts ?? []).Select(h => (new Regex(h.Parts ?? throw new FormatException($"{k.Name} has a host without parts."), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), h.Limits ?? new LimitsData())).ToList(),
        };
    }

    internal static InterfaceLimits Build(LimitsData l)
    {
        foreach (var text in (l.Groups ?? []).Select(g => g.Within).Append(l.Pair?.Within).Append(l.Longest?.Length).OfType<string>()) Amount(text);
        return new InterfaceLimits
        {
            Single = l.Single is { } s ? new ImpedanceLimit(s.Ohms, s.From ?? Unnamed) : null,
            Pair = l.Pair is { } p ? new PairLimit(p.Ohms, p.From ?? Unnamed, p.Within, p.WithinFrom ?? p.From ?? Unnamed) : null,
            Groups = (l.Groups ?? []).Select(g => new MatchLimit(g.Name ?? "", g.Of ?? [], g.Within, g.From ?? Unnamed) { ByLane = g.ByLane ?? false, ByChannel = g.ByChannel ?? false, Chain = g.Chain ?? false }).ToList(),
            Longest = l.Longest is { Length: { } length } far ? (length, far.From ?? Unnamed) : null,
            Notes = l.Notes ?? [],
        };
    }

    // Lengths and times are different things: which one is asked decides what a rule can say.
    internal static (double? Picoseconds, Coord? Length) Amount(string text)
    {
        if (AmountText().Match(text) is not { Success: true } m) throw new FormatException($"{text} is neither a length nor a time, such as 5 mil or 10 ps.");
        var number = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return m.Groups[2].Value switch
        {
            "ps" => (number, null),
            "ns" => (number * 1000, null),
            "mil" => (null, Coord.FromMils(number)),
            "in" => (null, Coord.FromMils(number * 1000)),
            _ => (null, Coord.FromMm(number)),
        };
    }

    private static Regex Pattern(string text) => new("^(?:" + text.Replace("{p}", @"(?:_?(?<p>[+\-PNTCBM#])?#?)", StringComparison.Ordinal)
        .Replace("{n}", "(?:#|_?[NB]#?)?", StringComparison.Ordinal).Replace("{i}", @"(?:_?\[?(?<i>\d+)\]?)", StringComparison.Ordinal) + ")$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    [GeneratedRegex(@"^\s*(\d+(?:\.\d+)?)\s*(ps|ns|mil|in|mm)\s*$")]
    private static partial Regex AmountText();

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private sealed record LibraryData(IReadOnlyList<KindData>? Interfaces);

    internal sealed record KindData
    {
        public string? Name { get; init; }
        public string? Title { get; init; }
        public string? Like { get; init; }
        public string? Parts { get; init; }
        public Dictionary<string, string>? Signals { get; init; }
        public Dictionary<string, string>? Nets { get; init; }
        public IReadOnlyList<string>? Pairs { get; init; }
        public IReadOnlyList<string>? Marks { get; init; }
        public IReadOnlyList<string>? Needs { get; init; }
        public IReadOnlyList<string>? Without { get; init; }
        public bool? Each { get; init; }
        public bool? Pooled { get; init; }
        public LimitsData? Limits { get; init; }
        public IReadOnlyList<HostData>? Hosts { get; init; }

        public bool IsOnlyLimits => this is { Title: null, Parts: null, Nets: null, Pairs: null, Marks: null, Needs: null, Without: null, Each: null, Pooled: null };

        // The same, asking other things, whatever chips are on it.
        public KindData Asking(KindData o) => o.Limits is not { } l ? this with { Hosts = [.. Hosts ?? [], .. o.Hosts ?? []] } : this with
        {
            Limits = Limits is null ? l : Limits.With(l), Hosts = [.. (Hosts ?? []).Select(h => h with { Limits = h.Limits is null ? l : h.Limits.With(l) }), .. o.Hosts ?? []],
        };

        // What it does not say itself is as with the other. Signals told in another way have none of the other's marks.
        public KindData After(KindData o) => this with
        {
            Title = Title ?? o.Title, Signals = Signals ?? o.Signals, Pairs = Pairs ?? o.Pairs, Needs = Needs ?? o.Needs,
            Nets = Nets ?? (Signals is null ? o.Nets : null), Marks = Marks ?? (Signals is null ? o.Marks : null), Without = Without ?? (Signals is null ? o.Without : null),
            Each = Each ?? o.Each, Pooled = Pooled ?? o.Pooled, Limits = o.Limits is null ? Limits : Limits is null ? o.Limits : o.Limits.With(Limits), Hosts = Hosts ?? o.Hosts,
        };
    }

    internal sealed record HostData(string? Parts, LimitsData? Limits);

    internal sealed record SingleData(double? Ohms, string? From);

    internal sealed record PairData(double? Ohms, string? From, string? Within, string? WithinFrom);

    internal sealed record GroupData(string? Name, IReadOnlyList<string>? Of, string? Within, string? From, bool? ByLane, bool? ByChannel, bool? Chain);

    internal sealed record LongestData(string? Length, string? From);

    internal sealed record LimitsData
    {
        public SingleData? Single { get; init; }
        public PairData? Pair { get; init; }
        public IReadOnlyList<GroupData>? Groups { get; init; }
        public LongestData? Longest { get; init; }
        public IReadOnlyList<string>? Notes { get; init; }

        // Who asks a figure goes with the figure: one that is given anew without a name has none.
        public LimitsData With(LimitsData more) => new()
        {
            Single = more.Single is { } s ? new SingleData(s.Ohms ?? Single?.Ohms, s.From ?? (s.Ohms is null ? Single?.From : Unnamed)) : Single,
            Pair = more.Pair is { } p ? new PairData(p.Ohms ?? Pair?.Ohms, p.Ohms is null && p.Within is not null ? Pair?.From : p.From ?? (p.Ohms is null ? Pair?.From : Unnamed),
                p.Within ?? Pair?.Within, p.WithinFrom ?? (p.Within is null ? Pair?.WithinFrom ?? Pair?.From : p.From ?? Unnamed)) : Pair,
            Groups = (Groups ?? []).Select(g => more.Groups?.FirstOrDefault(m => m.Name == g.Name) is { } m
                    ? new GroupData(g.Name, m.Of ?? g.Of, m.Within ?? g.Within, m.From ?? (m.Within is null ? g.From : Unnamed), m.ByLane ?? g.ByLane, m.ByChannel ?? g.ByChannel, m.Chain ?? g.Chain) : g)
                .Concat((more.Groups ?? []).Where(m => Groups?.Any(g => g.Name == m.Name) != true)).ToList(),
            Longest = more.Longest ?? Longest,
            Notes = more.Notes ?? Notes,
        };
    }
}
