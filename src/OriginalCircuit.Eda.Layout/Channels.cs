using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout;

/// <summary>The parts of one use of a circuit that is on the board more than once.</summary>
/// <param name="Name">Its name: what its parts' designators have in common (DRV2 of R79_DRV2 and R78_DRV2), or an id of the schematic's.</param>
/// <param name="Parts">Its parts, by the place each has in the circuit. The part of another channel with the same key does the same there.</param>
public sealed record BoardChannel(string Name, IReadOnlyDictionary<string, IPcbComponent> Parts)
{
    /// <summary>The sheets it is on, from the top one's id down; empty for one made from a list of parts.</summary>
    public IReadOnlyList<string> Path { get; init; } = [];

    /// <summary>Makes a channel of parts named one by one, for a circuit drawn once for each use.</summary>
    /// <param name="name">A name for it.</param>
    /// <param name="parts">Its parts, in the same order for every channel.</param>
    /// <returns>The channel.</returns>
    public static BoardChannel Of(string name, IEnumerable<IPcbComponent> parts) =>
        new(name, parts.Select((p, i) => (p, i)).ToDictionary(p => (p.i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), p => p.p));

    /// <inheritdoc/>
    public override string ToString() => $"{Name} ({Parts.Count} parts)";
}

/// <summary>The uses of one circuit.</summary>
/// <param name="Channels">The channels, by name.</param>
public sealed record ChannelSet(IReadOnlyList<BoardChannel> Channels)
{
    /// <inheritdoc/>
    public override string ToString() => string.Join(", ", Channels);
}

/// <summary>Finds the circuits a board has more than once, from the way its schematic is built.</summary>
public static class BoardChannels
{
    /// <summary>
    /// Finds every sheet of the schematic that is used more than once, with what is on the sheets below it: a sheet drawn once
    /// and placed several times, or repeated. A channel within a channel is in a set of its own as well.
    /// </summary>
    /// <param name="board">The board. Its parts have to know their <see cref="IPcbComponent.SchematicPath"/>.</param>
    /// <returns>The sets of channels, those with the most parts to a channel first.</returns>
    public static IReadOnlyList<ChannelSet> Find(IPcbDocument board)
    {
        // Every sheet by the ids that lead to it, with the parts on and below it by the rest of their ids.
        var sheets = new Dictionary<string, (IReadOnlyList<string> Path, Dictionary<string, IPcbComponent> Parts)>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in board.Components)
        {
            var path = part.SchematicPath;
            for (var n = 1; n < path.Count; n++)
            {
                var key = string.Join('/', path.Take(n));
                if (!sheets.TryGetValue(key, out var sheet)) sheets[key] = sheet = (path.Take(n).ToList(), new Dictionary<string, IPcbComponent>(StringComparer.OrdinalIgnoreCase));
                sheet.Parts.TryAdd(string.Join('/', path.Skip(n)), part);
            }
        }

        // Sheets with a part in common are the same drawing.
        var sets = new List<List<string>>();
        foreach (var group in sheets.SelectMany(s => s.Value.Parts.Keys.Select(k => (Part: k, Sheet: s.Key))).GroupBy(p => p.Part, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            var alike = group.Select(g => g.Sheet).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var met = sets.Where(s => s.Any(alike.Contains)).ToList();
            sets.RemoveAll(met.Contains);
            sets.Add(met.SelectMany(s => s).Concat(alike).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        }

        var result = new List<ChannelSet>();
        foreach (var set in sets)
        {
            var names = set.Select(s => NameOf(sheets[s].Parts.Values.ToList())).ToList();
            var channels = set.Select((s, i) => new BoardChannel(
                names[i] is { } name && names.Count(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) == 1 ? name : names[i] is { } same ? $"{same} {sheets[s].Path[^1]}" : sheets[s].Path[^1],
                sheets[s].Parts) { Path = sheets[s].Path }).ToList();
            if (channels.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() < channels.Count)
                channels = channels.Select(c => c with { Name = string.Join('/', c.Path) }).ToList();
            result.Add(new ChannelSet(channels.OrderBy(c => c.Name, Comparer<string>.Create(Natural)).ToList()));
        }
        return result.OrderByDescending(s => s.Channels.Max(c => c.Parts.Count)).ThenBy(s => s.Channels[0].Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Finds a channel by its name, or by the designator of a part that is in it.</summary>
    /// <param name="sets">The board's channels.</param>
    /// <param name="name">The name or designator. A part in more than one channel stands for the smallest.</param>
    /// <returns>The channel and the set it is of; null when there is none.</returns>
    public static (ChannelSet Set, BoardChannel Channel)? Named(IReadOnlyList<ChannelSet> sets, string name)
    {
        foreach (var set in sets)
            if (set.Channels.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) is { } channel) return (set, channel);
        return sets.SelectMany(s => s.Channels.Select(c => ((ChannelSet Set, BoardChannel Channel)?)(s, c))).Where(c => c!.Value.Channel.Parts.Values.Any(p => string.Equals(p.Designator, name, StringComparison.OrdinalIgnoreCase)))
            .MinBy(c => c!.Value.Channel.Parts.Count);
    }

    // What the designators of a channel's parts end in: R79_DRV2 in DRV2, R79A in A.
    private static string? NameOf(IReadOnlyList<IPcbComponent> parts)
    {
        var all = parts.Select(p => p.Designator ?? "").ToList();
        if (all.All(d => d.IndexOf('_') is > 0 and var at && at < d.Length - 1))
        {
            var tails = all.Select(d => d[(d.IndexOf('_') + 1)..]).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            return tails.Count <= 4 ? string.Join("+", tails) : null;
        }
        if (all.Count < 2) return null;
        var end = all[0].Length > 0 && char.IsLetter(all[0][^1]) ? all[0][^1..] : null;
        return end is not null && all.All(d => d.Length > 1 && d.EndsWith(end, StringComparison.Ordinal) && char.IsDigit(d[^2])) ? end : null;
    }

    // By letters, and by numbers where there are some: DRV2 before DRV10.
    internal static int Natural(string a, string b)
    {
        for (int i = 0, j = 0; ;)
        {
            if (i == a.Length || j == b.Length) return (a.Length - i).CompareTo(b.Length - j);
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                int m = i, n = j;
                while (m < a.Length && char.IsDigit(a[m])) m++;
                while (n < b.Length && char.IsDigit(b[n])) n++;
                string x = a[i..m].TrimStart('0'), y = b[j..n].TrimStart('0');
                var by = x.Length != y.Length ? x.Length.CompareTo(y.Length) : string.CompareOrdinal(x, y);
                if (by != 0) return by;
                (i, j) = (m, n);
                continue;
            }
            var c = char.ToUpperInvariant(a[i++]).CompareTo(char.ToUpperInvariant(b[j++]));
            if (c != 0) return c;
        }
    }
}
