namespace OriginalCircuit.Eda.Layout;

// What carries a large current goes first. Nothing in a board's rules tells which nets do, but wide copper drawn for one does, where
// the options do not: its large pieces are joined by tracks to match, on one layer, before anything else takes the room. Its small pads
// get tracks like any other's.
public sealed partial class Autorouter
{
    private bool _trunksStay;   // whether everything else goes round them

    private bool Stays(CopperShape s) => _trunksStay && s.Source is Wiring { IsTrunk: true } || s.Net is { } net && _settled.Contains(net);

    // How wide a net's trunks are to be on a layer, for a current where that is known; 0 for one that needs none.
    private double TrunkWidth(NetPlan net, int layer, double? amperes) => net.Pair is null && net.Bus is null && _options.ForNet?.Invoke(net.Net)?.Width is null && (amperes is > 0 and var known ? CurrentCheck.WidthFor(_board, known, layer, new CurrentOptions()) : _board.WideCopper(net.Net)) is >= LayoutBoard.Wide and var copper
        ? Math.Min(copper, _rules.TrackWidth(net.Net, layer)?.Max.ToRaw() ?? double.PositiveInfinity) : 0;

    private void LayTrunks(NetPlan net)
    {
        var (layers, widths, least, wished, needed) = (net.Layers, net.Widths, net.MinWidths, net.Wished, net.Needed);
        double[] Most(double? amperes) => layers.Select(l => TrunkWidth(net, l, amperes)).ToArray();
        var whole = _options.Amperes?.Invoke(net.Net);
        if (net.Currents is null && !Most(whole).Any(w => w > 0)) return;
        (_keepAll, net.Needed) = (true, null);
        for (var pieces = net.Islands.Count; pieces > 1 && Next() is { } trunk; pieces--)
        {
            trunk.IsTrunk = true;
            Add(trunk);
            FindIslands(net);
        }
        _keepAll = false;
        (net.Layers, net.Widths, net.MinWidths, net.Wished, net.Needed) = (layers, widths, least, wished, needed);

        Wiring? Next()
        {
            var large = net.Islands.Select(i => i.Where(LayoutBoard.IsLarge).ToList()).Where(i => i.Count > 0).ToList();
            // Half as wide as the copper will do where the whole has no room, and a quarter where that has none; it is widened again where it can be.
            foreach (var part in new[] { 1, 0.5, 0.25 })
                foreach (var source in large.OrderBy(i => net.Currents?.Brings(i) == true).ThenBy(i => i.Count))
                {
                    if (large.Count < 2) return null;
                    Wiring? best = null;
                    var amperes = net.Currents is { } currents ? currents.Between(source, net.Islands.Where(o => !ReferenceEquals(o, source)).SelectMany(o => o)) : whole;
                    var (most, isKnown) = (Most(amperes), amperes is > 0);
                    if (part == 1 && !isKnown) continue;
                    for (var slot = 0; slot < layers.Length; slot++)
                    {
                        if (most[slot] * part <= (isKnown ? least : widths)[slot] || net.Exits.Contains(layers[slot])) continue;
                        (net.Layers, net.Widths, net.MinWidths, net.Wished) = ([layers[slot]], [most[slot] * part], [most[slot] * part], [most[slot]]);
                        if (Find(net, source, large.Where(o => !ReferenceEquals(o, source)).ToList(), 0, quiet: true) is { } way && way.Route.Vias.Count == 0 && (best is null || LengthOf(way.Route) < LengthOf(best))) best = way.Route;
                    }
                    if (best is null) continue;
                    best.Amperes = amperes;
                    return best;
                }
            return null;
        }
    }
}
