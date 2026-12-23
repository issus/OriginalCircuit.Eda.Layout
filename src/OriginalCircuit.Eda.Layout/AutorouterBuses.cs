using OriginalCircuit.Eda.Enums;

namespace OriginalCircuit.Eda.Layout;

// Nets that are to run side by side, along a path when one is given.
public sealed partial class Autorouter
{
    private sealed class BusPlan
    {
        public required HashSet<string> Nets { get; init; }
        public required Pt[] Path { get; init; }
        public required double Reach { get; init; }                 // how far from the path it may be
        public required List<(Pt A, Pt B)> Pins { get; init; }      // what its tracks may not cut the bends of the path across
        public required int Place { get; init; }
        public List<NetPlan> Plans { get; } = [];

        public double Off(Pt a, Pt b) => Astray(a, b) * Distance(a, b);

        // How much of a straight piece lies off the path, from none to all.
        public double Astray(Pt a, Pt b)
        {
            if (Path.Length == 0) return 0;
            var parts = (int)Math.Clamp(Distance(a, b) / LayoutBoard.Millimetre, 5, 60);
            var off = 0;
            for (var i = 0; i < parts; i++)
            {
                var p = Pt.Lerp(a, b, (i + 0.5) / parts);
                var near = double.PositiveInfinity;
                for (var k = 0; k < Math.Max(1, Path.Length - 1); k++) near = Math.Min(near, Distance(CopperShape.Closest(p, Path[k], Path[Math.Min(k + 1, Path.Length - 1)]), p));
                if (near > Reach) off++;
            }
            return (double)off / parts;
        }
    }

    // How many times as dear a way is off the path, and what is added to it away from the rest of the bus.
    private const double OffPath = 3, OffBus = 1;

    private void PlanBuses()
    {
        foreach (var (bus, place) in _options.Buses.Select((b, i) => (b, i)))
        {
            var plans = bus.Nets.Distinct(StringComparer.OrdinalIgnoreCase).Select(n => _nets.GetValueOrDefault(n)).OfType<NetPlan>().Where(n => n.Bus is null && n.Layers.Length > 0).ToList();
            if (plans.Count == 0) continue;
            double wide = 0;
            foreach (var (net, next) in plans.Zip(plans.Skip(1).Append(plans[0])))
            {
                CopperShape Look(NetPlan n) => new() { Source = n, Kind = PcbScopeTest.Track, Layer = net.Layers[0], Net = n.Net };
                wide += net.Widths[0] + (ReferenceEquals(net, next) ? 0 : _rules.Clearance(Look(net), Look(next)));
            }
            var reach = (bus.Corridor?.ToRaw() ?? wide * 4 / 3) / 2;
            var path = bus.Path.Select(Pt.Of).Where((p, i) => i == 0 || p != Pt.Of(bus.Path[i - 1])).ToArray();
            var plan = new BusPlan { Nets = plans.Select(n => n.Net).ToHashSet(StringComparer.OrdinalIgnoreCase), Path = path, Reach = reach, Place = place, Pins = Pins(path, reach) };
            plan.Plans.AddRange(plans);
            foreach (var n in plans) n.Bus = plan;
        }
    }

    // On the inside of each bend, from the edge of the strip inwards.
    private static List<(Pt A, Pt B)> Pins(Pt[] path, double reach)
    {
        var pins = new List<(Pt, Pt)>();
        for (var i = 1; i + 1 < path.Length; i++)
        {
            double back = Distance(path[i], path[i - 1]), on = Distance(path[i], path[i + 1]);
            Pt u = (path[i - 1] - path[i]) * (1 / back), v = (path[i + 1] - path[i]) * (1 / on), middle = u + v;
            var size = Math.Sqrt(middle.X * middle.X + middle.Y * middle.Y);
            // Nearly straight on, or straight back: nothing to hold on to.
            if (size < 0.1 || size > 1.99) continue;
            middle *= 1 / size;
            var sine = Math.Sqrt(Math.Max(0, 1 - size * size / 4));
            var from = reach / sine;
            pins.Add((path[i] + middle * from, path[i] + middle * (from + Math.Min(back, on) / 2)));
        }
        return pins;
    }
}
