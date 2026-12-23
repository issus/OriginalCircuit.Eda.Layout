using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout;

/// <summary>Signals that go between the same parts, such as those of a memory's bus.</summary>
/// <param name="Between">The designators of the parts, those in a signal's way, such as series resistors, left out.</param>
/// <param name="Nets">The nets. Both nets of a signal with a resistor in its way are among them.</param>
/// <param name="IsFast">Whether any of them is fast, as <see cref="BoardRules.IsFast"/> has it.</param>
public sealed record NetGroup(IReadOnlyList<string> Between, IReadOnlyList<string> Nets, bool IsFast)
{
    /// <summary>Finds the groups of a board by what its pads join.</summary>
    /// <param name="board">The board.</param>
    /// <param name="rules">Its rules, read already; null to read them.</param>
    /// <param name="least">How many signals make a group.</param>
    /// <returns>The groups, the largest first. No net is in two.</returns>
    public static IReadOnlyList<NetGroup> Find(IPcbDocument board, BoardRules? rules = null, int least = 3)
    {
        ArgumentNullException.ThrowIfNull(board);
        rules ??= new BoardRules(board);
        bool IsSignal(string? net) => net is not null && rules.RoleOf(net) is not (NetRole.Ground or NetRole.Power);
        var parts = board.Components.Select(c => (Part: c, Nets: c.Pads.Select(p => p.NetName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList())).ToList();

        // A part with two nets, both signals, is in the way of one signal.
        var next = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Root(string net) => next.TryGetValue(net, out var to) ? next[net] = Root(to) : net;
        bool IsInTheWay(IPcbComponent part, List<string> nets) => part.Pads.Count == 2 && nets.Count == 2 && nets.All(IsSignal);
        foreach (var (part, nets) in parts)
            if (IsInTheWay(part, nets) && Root(nets[0]) is var a && Root(nets[1]) is var b && !string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) next[a] = b;

        // What a signal goes to: parts with more pads. One that hangs on it, such as a pull-up, is no end.
        var ends = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var members = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var net in board.Pads.Select(p => p.NetName).Where(IsSignal).Select(n => n!).Distinct(StringComparer.OrdinalIgnoreCase))
            (members.TryGetValue(Root(net), out var of) ? of : members[Root(net)] = []).Add(net);
        foreach (var (part, nets) in parts.Where(p => p.Part.Designator is not null && p.Part.Pads.Count > 2))
            foreach (var net in nets.Where(IsSignal))
                (ends.TryGetValue(Root(net), out var at) ? at : ends[Root(net)] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(part.Designator!);

        return ends.Where(e => e.Value.Count is >= 2 and <= 6).GroupBy(e => string.Join('|', e.Value.Order(StringComparer.OrdinalIgnoreCase)))
            .Where(g => g.Count() >= least)
            .Select(g => new NetGroup(g.First().Value.Order(StringComparer.OrdinalIgnoreCase).ToList(), g.SelectMany(e => members[e.Key]).Order(StringComparer.OrdinalIgnoreCase).ToList(), g.Any(e => members[e.Key].Any(rules.IsFast))))
            .OrderByDescending(g => g.Nets.Count).ThenBy(g => g.Between[0], StringComparer.OrdinalIgnoreCase).ToList();
    }
}
