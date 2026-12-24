using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// Where it is told what each part draws, a connection is made for what is behind it: the trunk of a supply for all of it, and the way to
// a small chip for that chip. A net whose current is told as a whole has it everywhere.
public sealed partial class Autorouter
{
    // What a net's rules make of its tracks on a layer.
    private readonly record struct UsualTrack(double Width, double Least, double Most);

    // Puts a net's tracks and vias at what a current needs, no more than four times the usual width of supplies; null for no current that is known.
    private void Carry(NetPlan net, double? amperes)
    {
        var usual = net.Layers.Select(l => net.Usual[l]).ToArray();
        var needs = amperes is > 0 and var known && !net.IsGiven && usual.Length > 0
            ? net.Layers.Select((l, i) => Math.Min(Math.Min(CurrentCheck.WidthFor(_board, known, l, new CurrentOptions()), 4.0 * _options.SupplyWidth.ToRaw()), usual[i].Most)).ToArray() : null;
        // A share too small to matter leaves a connection what it would be anyway.
        if (net.Currents is not null && needs is not null && needs.Zip(usual).All(w => w.First <= w.Second.Width + 1)) needs = null;
        net.Widths = usual.Select((u, i) => Math.Max(u.Width, needs?[i] ?? 0)).ToArray();
        net.MinWidths = usual.Select(u => u.Least).ToArray();
        net.Wished = net.Widths.Select((w, i) => net.IsGiven || !net.IsSupply ? w : Math.Max(w, Math.Min(Math.Max(_options.SupplyWidth.ToRaw(), needs?[i] ?? 0), usual[i].Most))).ToArray();
        net.Needed = needs;
        var via = amperes is > 0 and var through ? ViaFor(_rules, net.Net, through, net.UsualVia) ?? net.UsualVia : net.UsualVia;
        (net.ViaDiameter, net.ViaHole, net.LeastVia) = (via.Diameter, via.Hole, via.Hole > net.UsualVia.Hole ? net.UsualVia : net.GridVia);
    }

    // What a piece draws, where that asks for more than a usual track; 0 otherwise, and for one the current comes in by.
    private double HeavyDraw(NetPlan net, List<CopperShape> piece)
    {
        if (net is not { IsHeavy: true, Currents: { } currents } || currents.Brings(piece) || currents.Drawn(piece) is not (> 0 and var amperes)) return 0;
        using var _ = Carrying(net, amperes);
        return net.Carries ? amperes : 0;
    }

    // A net as it is for one connection, until it is put back.
    private Held? Carrying(NetPlan net, double? amperes)
    {
        if (net.Currents is null) return null;
        var held = new Held(net);
        Carry(net, amperes);
        return held;
    }

    private sealed class Held(NetPlan net) : IDisposable
    {
        private readonly (double[] Widths, double[] MinWidths, double[]? Wished, double[]? Needed) _tracks = (net.Widths, net.MinWidths, net.Wished, net.Needed);
        private readonly (Coord Diameter, Coord Hole, (Coord, Coord)? Least) _via = (net.ViaDiameter, net.ViaHole, net.LeastVia);

        public void Dispose()
        {
            (net.Widths, net.MinWidths, net.Wished, net.Needed) = _tracks;
            (net.ViaDiameter, net.ViaHole, net.LeastVia) = _via;
        }
    }

    // What a route carries, by what hangs on it now; null when there are other ways round it, or nothing behind it brings the current.
    private double? Behind(Wiring route)
    {
        var net = route.Net;
        var pieces = BoardConnectivity.Islands(_board, net.Net, net.Routes.Where(r => !ReferenceEquals(r, route)).SelectMany(r => r.Shapes).ToList())
            .Where(i => i.Any(s => route.Shapes.Any(r => Touch(r, s)))).ToList();
        if (pieces.Count < 2) return null;
        if (pieces.Count == 2) return net.Currents!.Between(pieces[0], pieces[1]);
        if (!pieces.Any(net.Currents!.Brings)) return null;
        return pieces.Where(p => !net.Currents.Brings(p)).Sum(net.Currents.Drawn);
    }

    // What goes through vias of nets whose currents are known; null for one of which that is not told.
    private static Func<Models.Pcb.IPcbVia, double?> ThroughVias(LayoutBoard board, RoutingOptions options)
    {
        var known = new Dictionary<string, Dictionary<object, double>?>(StringComparer.OrdinalIgnoreCase);
        return via =>
        {
            if (via.NetName is not { } net) return null;
            if (options.Amperes?.Invoke(net) is { } whole) return whole;
            if (!known.TryGetValue(net, out var through))
                known[net] = through = PadCurrents.Of(board.Board, options.Supplies?.Invoke(net)) is { } currents ? currents.ThroughVias(new NetGraph(board, net)) : null;
            return through?.TryGetValue(via, out var amperes) == true ? amperes : null;
        };
    }
}
