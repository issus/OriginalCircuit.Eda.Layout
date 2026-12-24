using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout;

// Which layers fast signals take. Each by itself would take whichever is free when its turn comes; a plan of all of them together
// knows where there is room for the whole of a bus.
public sealed partial class Autorouter
{
    private const float OffPlan = 2;    // how many times as dear other layers are than those planned
    private const float OnExit = 8;     // and those a net is only to leave its pads on

    private IReadOnlyDictionary<string, IReadOnlySet<int>> _planned = new Dictionary<string, IReadOnlySet<int>>();

    // The layers for each fast net: those most of its group is planned on, and its own.
    private static Dictionary<string, IReadOnlySet<int>> PlanLayers(IPcbDocument board, LayoutBoard layout, RoutingOptions options)
    {
        var found = new Dictionary<string, IReadOnlySet<int>>(StringComparer.OrdinalIgnoreCase);
        if (!layout.ByNet.Any(n => n.Key is { } name && layout.Rules.IsFast(name))) return found;
        var ways = BoardPlan.Make(board, layout, new PlanOptions { Routing = options }).Ways.ToDictionary(w => w.Net, StringComparer.OrdinalIgnoreCase);
        // Not where it only leads from a pad to a via, or out from among a part's pads.
        int[] Of(string net) => !ways.TryGetValue(net, out var way) ? []
            : way.Legs.GroupBy(l => l.Layer).Where(l => l.Sum(leg => NetGraph.Length(Pt.Of(leg.Start), Pt.Of(leg.End))) > 0.3 * way.Length.ToRaw()).Select(l => l.Key).ToArray();
        // Slow ones among them, such as a reset, may go where they like.
        var groups = NetGroup.Find(board, layout.Rules).Where(g => g.IsFast).Select(g => (IReadOnlyList<string>)g.Nets.Where(layout.Rules.IsFast).ToList()).ToList();
        var grouped = groups.SelectMany(g => g).ToHashSet(StringComparer.OrdinalIgnoreCase);
        groups.AddRange(board.DifferentialPairs.Where(p => !grouped.Contains(p.PositiveNetName) && !grouped.Contains(p.NegativeNetName)).Select(p => (IReadOnlyList<string>)[p.PositiveNetName, p.NegativeNetName]));
        foreach (var nets in groups)
        {
            var own = nets.Select(n => (Net: n, On: Of(n))).Where(n => n.On.Length > 0).ToList();
            var most = own.SelectMany(n => n.On).GroupBy(l => l).Where(l => l.Count() * 3 >= own.Count).Select(l => l.Key).ToList();
            foreach (var (net, on) in own) found[net] = on.Union(most).ToHashSet();
        }
        return found;
    }

    // Single nets that are to keep to some of their layers. They are laid before what is slow, as bands: those go side by side.
    private bool IsLed(NetPlan net) => net is { Bus: null, Pair: null } && _planned.TryGetValue(net.Net, out var on) && net.Layers.Any(on.Contains);

    // One bus after another, those with the shortest ways first: all at once they only push each other about.
    private void RouteLed(List<NetPlan> led, Func<bool> isLate, IProgress<RoutingProgress>? progress, Action<List<NetPlan>> onGrid)
    {
        var fast = _nets.Values.Where(n => n.IsFast).Select(n => n.Net).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byName = led.ToDictionary(n => n.Net, StringComparer.OrdinalIgnoreCase);
        var groups = NetGroup.Find(_document, _rules).Where(g => g.IsFast).Select(g => g.Nets.Select(n => byName.GetValueOrDefault(n)).OfType<NetPlan>().ToList()).Where(g => g.Count > 0).ToList();
        groups.AddRange(led.Except(groups.SelectMany(g => g)).Select(n => new List<NetPlan> { n }).ToList());
        foreach (var group in groups.OrderBy(g => g.Min(n => n.Turn)).ThenBy(g => g.Average(n => n.Order)).ThenBy(g => g[0].Net, StringComparer.OrdinalIgnoreCase))
        {
            RouteBands(group, isLate, progress, relay: false);
            var rest = group.Where(GoesOnGrid).ToList();
            if (rest.Count == 0) continue;
            _settled = fast.Except(rest.Select(n => n.Net), StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
            onGrid(rest);
            _settled = [];
        }
    }

    // Does something while these nets have only the layers planned for them.
    private void OnPlannedLayers(List<NetPlan> nets, Action work)
    {
        var had = nets.Select(n => (Net: n, n.Layers, n.Widths, n.MinWidths, n.Wished, n.Needed)).ToList();
        foreach (var net in nets)
        {
            var on = _planned[net.Net];
            var keep = Enumerable.Range(0, net.Layers.Length).Where(i => on.Contains(net.Layers[i]) || net.Exits.Contains(net.Layers[i])).ToArray();
            double[] Of(double[] all) => keep.Select(i => all[i]).ToArray();
            (net.Layers, net.Widths, net.MinWidths, net.Wished) = (keep.Select(i => net.Layers[i]).ToArray(), Of(net.Widths), Of(net.MinWidths), net.Wished is { } w ? Of(w) : null);
            net.Needed = net.Needed is { } needed ? Of(needed) : null;
        }
        work();
        foreach (var (net, layers, widths, least, wished, needed) in had) (net.Layers, net.Widths, net.MinWidths, net.Wished, net.Needed) = (layers, widths, least, wished, needed);
    }

    private float OnPlan(NetPlan net, int layer) => net.Exits.Contains(layer) ? OnExit : net.Bus is null && _planned.TryGetValue(net.Net, out var on) && !on.Contains(layer) ? OffPlan : 1;
}
