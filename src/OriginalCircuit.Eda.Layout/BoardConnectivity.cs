using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>A piece of a net whose copper is all joined.</summary>
/// <param name="Net">The net.</param>
/// <param name="Objects">The board's objects in it: pads, tracks, vias, pieces of poured copper.</param>
public sealed record NetIsland(string Net, IReadOnlyList<object> Objects);

/// <summary>Finds which of a net's copper is joined, by the shapes themselves.</summary>
public static class BoardConnectivity
{
    /// <summary>Finds the pieces each net is in. A net in one piece is fully joined.</summary>
    /// <param name="board">The board.</param>
    /// <returns>The pieces that have a pad in them, by net, for the nets that have pads.</returns>
    public static IReadOnlyDictionary<string, IReadOnlyList<NetIsland>> Find(IPcbDocument board)
    {
        var layout = new LayoutBoard(board, new BoardRules(board));
        return layout.ByNet.Where(n => n.Any(s => s.Source is IPcbPad)).ToDictionary(n => n.Key, n => (IReadOnlyList<NetIsland>)Islands(layout, n.Key, [])
            .Where(i => i.Any(s => s.Source is IPcbPad))
            .Select(i => new NetIsland(n.Key, i.Select(s => s.Source).Distinct(ReferenceEqualityComparer.Instance).ToList())).ToList(), StringComparer.OrdinalIgnoreCase);
    }

    // A net's copper, with what is added to it and without what does not count, in joined pieces.
    internal static List<List<CopperShape>> Islands(LayoutBoard board, string net, IReadOnlyCollection<CopperShape> added, bool withPours = true, Func<CopperShape, bool>? without = null)
    {
        var shapes = board.ByNet[net].Where(s => !s.IsBareHole && (withPours || s.Kind != PcbScopeTest.Zone) && without?.Invoke(s) != true).Concat(added).ToList();
        var parent = Enumerable.Range(0, shapes.Count + 1).ToArray();   // the last is the net's plane layers
        int Root(int i)
        {
            while (parent[i] != i) i = parent[i] = parent[parent[i]];
            return i;
        }
        void Join(int a, int b) => parent[Root(a)] = Root(b);

        // One object's copper on several layers is joined by its plated hole.
        var plated = board.Holes.Where(h => h.IsPlated).Select(h => h.Source).ToHashSet(ReferenceEqualityComparer.Instance);
        var onPlane = board.Planes.Values.Any(n => string.Equals(n, net, StringComparison.OrdinalIgnoreCase));
        var bySource = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < shapes.Count; i++)
        {
            var s = shapes[i];
            if (!plated.Contains(s.Source) && s.Source is not RoutedVia) continue;
            if (bySource.TryGetValue(s.Source, out var first)) Join(i, first);
            else bySource[s.Source] = i;
            if (onPlane) Join(i, shapes.Count);
        }

        var index = new ShapeIndex(LayoutBoard.Millimetre);
        var number = new Dictionary<CopperShape, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < shapes.Count; i++)
        {
            foreach (var other in index.Near(shapes[i], shapes[i].Slack + 1).ToList())
            {
                var j = number[other];
                if (Root(i) == Root(j)) continue;
                var slack = 1 + shapes[i].Slack + other.Slack;
                if (CopperShape.Gap(shapes[i], other, slack).Gap <= slack) Join(i, j);
            }
            number[shapes[i]] = i;
            index.Add(shapes[i]);
        }
        return Enumerable.Range(0, shapes.Count).GroupBy(Root).Select(g => g.Select(i => shapes[i]).ToList()).ToList();
    }
}
