using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout;

// Nets whose topology rule wants their pads one after another, as a memory's address lines that fly by each chip: the order is settled
// first, and every leg goes from one pad to the next, never to the middle of a track.
public sealed partial class Autorouter
{
    // The pads of such a net with what hangs from each, in order; null where two pads leave nothing to choose, or poured copper joins them.
    private List<List<CopperShape>>? ChainOf(string net)
    {
        if (!_rules.IsChain(net) || _rules.RoleOf(net) is NetRole.Power or NetRole.Ground || _board.Planes.ContainsValue(net)) return null;
        var posts = BoardConnectivity.Islands(_board, net, []).Where(i => i.Any(s => s.Source is IPcbPad)).ToList();
        if (posts.Count < 3 || posts.Any(p => p.Any(s => s.Kind == PcbScopeTest.Zone))) return null;
        var order = NetChain.Order(_document, _rules, net, posts.Select(p => (IPcbPad)p.First(s => s.Source is IPcbPad).Source).ToList());
        return order.Select(i => posts[i]).ToList();
    }

    private bool GoesOnGrid(NetPlan net) => net.Chain is not null || HasTolls(net);

    private void JoinChain(NetPlan net, List<List<CopperShape>> chain, float congestion)
    {
        List<CopperShape> IslandOf(List<CopperShape> post) => net.Islands.First(i => i.Any(s => ReferenceEquals(s.Source, post[0].Source)));
        for (var i = 1; i < chain.Count; i++)
        {
            var (from, to) = (chain[i - 1], chain[i]);
            var source = IslandOf(from);
            if (ReferenceEquals(source, IslandOf(to)) || Find(net, from, [to], congestion, quiet: false) is not { } found) continue;
            Add(found.Route);
            var touched = found.Touched.Append(source).Append(IslandOf(to)).Distinct<List<CopperShape>>(ReferenceEqualityComparer.Instance).ToList();
            foreach (var island in touched) net.Islands.Remove(island);
            net.Islands.Add([.. touched.SelectMany(t => t), .. found.Route.Shapes]);
        }
    }
}

// The order in which a net's pads come when they are joined one after another.
internal static class NetChain
{
    // The pads' places in the list, in order: from where a signal path starts, or a resistor in series drives it, by the shortest way
    // through all, to the resistor that ends it.
    public static IReadOnlyList<int> Order(IPcbDocument board, BoardRules rules, string net, IReadOnlyList<IPcbPad> pads)
    {
        var at = pads.Select(p => Pt.Of(p.Location)).ToArray();
        int first = -1, last = -1;
        if (rules.Ways.ByNet[net].Where(w => w.IsWhole).Select(w => IndexOf(w.Pads[0])).Where(i => i >= 0).ToList() is { Count: > 0 } starts) first = starts.GroupBy(i => i).MaxBy(g => g.Count())!.Key;
        for (var i = 0; i < pads.Count; i++)
        {
            if (i == first || board.Components.FirstOrDefault(c => c.Pads.Count == 2 && c.Pads.Any(p => ReferenceEquals(p, pads[i]))) is not { } part) continue;
            var beyond = part.Pads.First(p => !ReferenceEquals(p, pads[i])).NetName;
            if (beyond is not null && rules.RoleOf(beyond) is NetRole.Power or NetRole.Ground) last = last < 0 ? i : last;
            else if (beyond is not null && first < 0) first = i;
        }

        List<int>? best = null;
        foreach (var start in first >= 0 ? [first] : Enumerable.Range(0, pads.Count).Where(i => i != last))
        {
            // Always on to the nearest, and then any stretch turned round that is shorter so.
            var order = new List<int> { start };
            var left = Enumerable.Range(0, pads.Count).Where(i => i != start && i != last).ToList();
            while (left.Count > 0)
            {
                var next = left.MinBy(i => NetGraph.Length(at[order[^1]], at[i]));
                order.Add(next);
                left.Remove(next);
            }
            if (last >= 0) order.Add(last);
            int from = first >= 0 ? 1 : 0, to = last >= 0 ? order.Count - 1 : order.Count;
            for (var better = true; better;)
            {
                better = false;
                for (var i = from; i < to; i++)
                    for (var j = i + 1; j < to; j++)
                    {
                        var was = Whole(order);
                        order.Reverse(i, j - i + 1);
                        if (Whole(order) < was - 1) better = true;
                        else order.Reverse(i, j - i + 1);
                    }
            }
            if (best is null || Whole(order) < Whole(best) - 1) best = order;
        }
        return best!;

        double Whole(List<int> order) => order.Zip(order.Skip(1)).Sum(p => NetGraph.Length(at[p.First], at[p.Second]));
        int IndexOf(IPcbPad pad)
        {
            for (var i = 0; i < pads.Count; i++) if (ReferenceEquals(pads[i], pad)) return i;
            return -1;
        }
    }

    // How far each pad is from the way that the others are on, in raw units: none, where all are one after another. Null where copper does
    // not join them all, or poured copper does.
    public static IReadOnlyList<(IPcbPad Pad, double Stub)>? Stubs(LayoutBoard board, string net)
    {
        var graph = new NetGraph(board, net);
        if (graph.Pours.Count > 0) return null;
        var pads = graph.Places.Where(p => p.Key is IPcbPad).Select(p => (Pad: (IPcbPad)p.Key, Node: p.Value)).ToList();
        if (pads.Count < 3) return [];
        // The way between the two that are farthest from each other is the trunk; what leads off it is a branch.
        var ways = pads.Select(p => graph.From(p.Node)).ToList();
        if (ways.Any(w => pads.Any(p => !w.ContainsKey(p.Node)))) return null;
        var (a, b) = (from i in Enumerable.Range(0, pads.Count) from j in Enumerable.Range(0, i) select (i, j)).MaxBy(e => ways[e.i][pads[e.j].Node].Length);
        var trunk = new HashSet<NetGraph.Node>();
        for (NetGraph.Node? node = pads[b].Node; node is not null; node = ways[a][node].From) trunk.Add(node);
        var result = new List<(IPcbPad, double)>();
        for (var i = 0; i < pads.Count; i++) result.Add((pads[i].Pad, trunk.Min(n => ways[i].TryGetValue(n, out var to) ? to.Length : double.MaxValue)));
        return result;
    }
}
