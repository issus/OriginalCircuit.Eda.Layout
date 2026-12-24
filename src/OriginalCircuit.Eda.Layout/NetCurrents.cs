using OriginalCircuit.Eda.Models.Nets;
using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What flows on a net of a board: where it comes in, and what each part takes of it.</summary>
/// <param name="Net">The net.</param>
/// <param name="From">The designators of the parts it comes in by, any of which may have to bring all of it; empty when that is not told.</param>
/// <param name="To">What parts take, in amperes, by designator.</param>
public sealed record NetCurrents(string Net, IReadOnlyList<string> From, IReadOnlyDictionary<string, double> To)
{
    /// <summary>What comes in besides, in amperes, of which it is not told where it goes.</summary>
    public double Rest { get; init; }

    /// <summary>All that comes in, in amperes.</summary>
    public double Amperes => To.Values.Sum() + Rest;

    /// <summary>What goes in or out of the net at a part.</summary>
    /// <param name="designator">The part.</param>
    /// <returns>The current in amperes; null when it is not told.</returns>
    public double? At(string? designator) => designator is null ? null : To.TryGetValue(designator, out var amperes) ? amperes : From.Contains(designator, StringComparer.OrdinalIgnoreCase) ? Amperes : null;
}

// What each pad of a net brings or takes: what its part does, divided among its pads there by their size.
internal sealed class PadCurrents
{
    private readonly Dictionary<object, double> _in = new(ReferenceEqualityComparer.Instance), _out = new(ReferenceEqualityComparer.Instance);
    private readonly double _all;

    private PadCurrents(double all) => _all = all;

    // The parts a net's current comes in by, with their pads. Where that is not told, the one with the most copper on it that draws nothing.
    public static (List<(string Name, List<IPcbPad> Pads)> From, List<(string Name, List<IPcbPad> Pads, double Amperes)> To) Parts(IPcbDocument board, NetCurrents currents)
    {
        var parts = board.Components.Select(c => (Name: c.Designator ?? c.Name, Pads: c.Pads.Where(p => string.Equals(p.NetName, currents.Net, StringComparison.OrdinalIgnoreCase)).ToList())).Where(c => c.Pads.Count > 0).ToList();
        var from = parts.Where(p => currents.From.Contains(p.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        var to = parts.Where(p => currents.To.GetValueOrDefault(p.Name) > 0 && !from.Contains(p)).Select(p => (p.Name, p.Pads, Amperes: currents.To[p.Name])).ToList();
        if (from.Count == 0) from = parts.Where(p => !to.Any(l => l.Name == p.Name)).OrderByDescending(p => p.Pads.Sum(Size)).Take(1).ToList();
        return (from, to);
    }

    public static PadCurrents? Of(IPcbDocument board, NetCurrents? currents)
    {
        if (currents is not { Amperes: > 0 }) return null;
        var (from, to) = Parts(board, currents);
        if (from.Count == 0) return null;
        var result = new PadCurrents(currents.Amperes);
        // Any of several may have to bring it all.
        foreach (var (_, pads) in from) Divide(result._in, pads, currents.Amperes);
        foreach (var (_, pads, amperes) in to) Divide(result._out, pads, amperes);
        return result;

        static void Divide(Dictionary<object, double> among, List<IPcbPad> pads, double amperes)
        {
            var size = pads.Sum(Size);
            foreach (var p in pads) among[p] = size > 0 ? amperes * Size(p) / size : amperes / pads.Count;
        }
    }

    private static double Size(IPcbPad p) => p.Bounds.Width.ToMm() * p.Bounds.Height.ToMm();

    public double All => _all;

    public double At(object pad) => Math.Max(_in.GetValueOrDefault(pad), _out.GetValueOrDefault(pad));

    public double Drawn(IEnumerable<CopperShape> piece) => piece.Select(s => s.Source).Distinct(ReferenceEqualityComparer.Instance).Sum(p => _out.GetValueOrDefault(p!));

    public bool Brings(IEnumerable<CopperShape> piece) => piece.Any(s => _in.ContainsKey(s.Source));

    // What goes from one piece of a net to another: what is behind the one the current does not come in by.
    public double Between(IEnumerable<CopperShape> one, IEnumerable<CopperShape> other)
    {
        var (a, b) = (Sum(one), Sum(other));
        if (a.In > 0 && b.In > 0) return Math.Min(Math.Min(a.In, b.In), _all);
        if (a.In == 0 && b.In == 0) return Math.Min(a.Out, b.Out);
        var (bringing, taking) = a.In > 0 ? (a, b) : (b, a);
        // From where it comes in and nothing else is, all of it goes, also what is not told where to.
        return bringing.IsBare ? Math.Min(bringing.In, _all) : taking.Out;

        (double In, double Out, bool IsBare) Sum(IEnumerable<CopperShape> piece)
        {
            var pads = piece.Select(s => s.Source).Where(s => s is IPcbPad).ToHashSet(ReferenceEqualityComparer.Instance);
            return (pads.Sum(p => _in.GetValueOrDefault(p!)), pads.Sum(p => _out.GetValueOrDefault(p!)), pads.All(p => _in.ContainsKey(p!)));
        }
    }

    // What goes through each via that nothing goes round, on the copper as it is.
    public Dictionary<object, double> ThroughVias(NetGraph graph)
    {
        var pours = graph.Pours.Select((p, i) => (p, i)).ToDictionary(p => p.p, p => graph.Nodes.Count + p.i, (IEqualityComparer<CopperShape>)ReferenceEqualityComparer.Instance);
        var touching = pours.OrderBy(p => p.Value).Select(p => graph.Touching(p.Key)).ToList();
        int count = graph.Nodes.Count + pours.Count;
        var sources = graph.Nodes.Where(n => n.Source is { } s && _in.ContainsKey(s)).ToList();
        var result = new Dictionary<object, double>(ReferenceEqualityComparer.Instance);
        int[] found = new int[count + 1], low = new int[count + 1], at = new int[count + 1], from = new int[count + 1];
        double[] behind = new double[count + 1], cut = new double[count + 1];
        Array.Fill(found, -1);
        var ways = Enumerable.Range(0, count + 1).Select(i => (i == count ? sources.Select(graph.NumberOf)
            : i >= graph.Nodes.Count ? touching[i - graph.Nodes.Count].Select(graph.NumberOf)
            : graph.Nodes[i].Ways.Select(w => graph.NumberOf(w.To)).Concat(graph.Nodes[i].Pours.Select(p => pours[p])).Concat(graph.Nodes[i].Source is { } s && _in.ContainsKey(s) ? [count] : [])).ToArray()).ToArray();
        var number = 0;
        var path = new Stack<int>([count]);
        (found[count], low[count], from[count]) = (number, number++, -1);
        while (path.TryPeek(out var n))
        {
            if (at[n] < ways[n].Length)
            {
                var next = ways[n][at[n]++];
                if (found[next] < 0)
                {
                    (found[next], low[next], from[next]) = (number, number++, n);
                    if (next < graph.Nodes.Count && graph.Nodes[next].Source is IPcbPad pad) behind[next] = _out.GetValueOrDefault(pad);
                    path.Push(next);
                }
                else if (next != from[n]) low[n] = Math.Min(low[n], found[next]);
                continue;
            }
            path.Pop();
            if (from[n] is not (>= 0 and var up)) continue;
            low[up] = Math.Min(low[up], low[n]);
            behind[up] += behind[n];
            if (low[n] >= found[up]) cut[up] += behind[n];
        }
        for (var i = 0; i < graph.Nodes.Count; i++)
            if (graph.Nodes[i].Source is IPcbVia via && cut[i] > 0) result[via] = cut[i];
        return result;
    }
}

// What a board calls the nets of its schematics. Its own names may differ; the pads on them tell.
internal static class BoardNames
{
    public static Dictionary<INet, string> Of(IPcbDocument board, INetlist list)
    {
        var pads = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in board.Components)
            foreach (var pad in part.Pads.Where(p => p.NetName is not null)) pads.TryAdd($"{part.Designator}-{pad.Designator}", pad.NetName!);
        var names = board.Nets.Select(n => n.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<INet, string>();
        foreach (var net in list.Nets)
            if ((net.Pins.Select(p => pads.GetValueOrDefault($"{p.Designator}-{p.PinDesignator}")).OfType<string>().GroupBy(n => n, StringComparer.OrdinalIgnoreCase).MaxBy(g => g.Count())?.Key
                ?? (names.Contains(net.Name) ? net.Name : null)) is { } name) result[net] = name;
        return result;
    }
}
