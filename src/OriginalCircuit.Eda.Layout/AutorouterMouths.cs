using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// How a pair leaves its pads. A mouth is where the two begin to run side by side, in which direction, and how each gets there: from
// its pad with one bend at most, or down through a via of its own beside the pad. A way is then looked for from mouth to mouth, so
// what the ends cost counts from the start, and both are as short and as alike as there is room for.
public sealed partial class Autorouter
{
    private const double ApartCost = 1;                              // what a millimetre costs on top where the two are not side by side
    private const double UnlikeCost = 0.5;                           // and a millimetre that one is longer there than the other
    private const double DirectReach = 8 * LayoutBoard.Millimetre;   // how far apart pads may be to be joined by two single tracks
    private const int MouthsEachWay = 12;
    private const float PairBendCost = 0.2f;                         // what an eighth of a turn costs, in millimetres

    private sealed record Leg(List<(int Layer, List<Pt> Points, double Width)> Runs, List<RoutedVia> Vias);

    private sealed record Mouth(Leg P, Leg N, double Cost);

    // Joins two ports: by a way side by side between two of their mouths, or straight from pad to pad where that is no worse.
    private bool Lay(PairPlan pair, Port a, Port b, float congestion, bool onlyDirect)
    {
        var direct = Direct(pair, a, b, congestion);
        var beside = onlyDirect ? null : Beside(pair, a, b, congestion, direct?.Cost ?? double.PositiveInfinity);
        if (beside is null && direct is null) return false;
        var (p, n, _) = beside is { } s && !(direct?.Cost <= s.Cost) ? s : direct!.Value;
        Add(p);
        Add(n);
        FindIslands(pair.P);
        return true;
    }

    private (Wiring P, Wiring N, double Cost)? Direct(PairPlan pair, Port a, Port b, float congestion)
    {
        if (Distance(a.Middle, b.Middle) > DirectReach) return null;
        (Wiring, Wiring, double)? best = null;
        foreach (var layer in a.Layers.Intersect(b.Layers))
        {
            if (Array.IndexOf(pair.Whole.Layers, layer) is not (>= 0 and var slot)) continue;
            List<Wiring> Ways(NetPlan net, Pt from, Pt to) => Lines(from, to, null).Append(Stepped(from, to)).Where(l => IsFree(net, layer, l, pair.Sides[slot].Width))
                .Select(l => Finish(new Wiring { Net = net, Runs = [(layer, l, pair.Sides[slot].Width)], Ends = [from, to] })).ToList();
            var others = Ways(pair.N, Middle(a.N), Middle(b.N));
            foreach (var p in Ways(pair.P, Middle(a.P), Middle(b.P)))
                foreach (var n in others)
                {
                    var cost = EndCost(LengthOf(p), LengthOf(n)) + Crossing(p, congestion) + Crossing(n, congestion) + 0.05 * (p.Runs[0].Points.Count + n.Runs[0].Points.Count);
                    if (cost < (best?.Item3 ?? double.PositiveInfinity) && !TooNear(p, n)) best = (p, n, cost);
                }
        }
        return best;
    }

    // What the ends cost, in millimetres of pair: twice their length, and more when they differ.
    private double EndCost(double p, double n) => ((p + n) / 2 * (1 + ApartCost * _gather) + UnlikeCost * Math.Abs(p - n)) / LayoutBoard.Millimetre;

    private double Crossing(Wiring route, float congestion) => congestion <= 0 ? 0 : route.Shapes.Where(s => Hits(s, _routed)).Sum(s => congestion * Math.Max(0.2, s.Lines.Sum(l => Distance(l.A, l.B)) / LayoutBoard.Millimetre));

    private Wiring Finish(Wiring route)
    {
        Shape(route);
        return route;
    }

    private (Wiring P, Wiring N, double Cost)? Beside(PairPlan pair, Port a, Port b, float congestion, double most)
    {
        var whole = pair.Whole;
        var apart = Distance(a.Middle, b.Middle);
        var narrow = whole.MinWidths.Zip(whole.Widths).Any(w => w.First < w.Second - 1);
        foreach (var margin in new[] { Math.Max(4 * LayoutBoard.Millimetre, apart * 0.4), Math.Max(12 * LayoutBoard.Millimetre, apart) })
            foreach (var least in narrow ? new[] { false, true } : [false])
            {
                var (widths, sides) = least ? (whole.MinWidths, pair.LeastSides) : (whole.Widths, pair.Sides);
                Draw(whole, widths, (pair.ViasApart + whole.ViaDiameter.ToRaw()) / 2, (pair.ViasApart + whole.ViaHole.ToRaw()) / 2,
                    Math.Min(a.Middle.X, b.Middle.X) - margin, Math.Min(a.Middle.Y, b.Middle.Y) - margin, Math.Max(a.Middle.X, b.Middle.X) + margin, Math.Max(a.Middle.Y, b.Middle.Y) + margin, pair);
                var (from, to) = (Mouths(pair, a, sides, congestion), Mouths(pair, b, sides, congestion));
                // Both go straight on from a mouth for a bit, or the one on the inside of a bend there would have none of it left. The way is
                // looked for between the ends of those bits, and may bend there.
                var steps = EndSteps(sides);
                Dictionary<int, List<Doorstep>> StepsOf(Dictionary<(int Node, int Direction, int Side), Mouth> mouths, int side) => mouths.Where(m => m.Key.Side == side)
                    .Select(m => _search.Onward(m.Key.Node, m.Key.Direction, steps) is { } bit ? new Doorstep(m.Key, bit, m.Value.Cost + steps * _pitch / LayoutBoard.Millimetre * ((m.Key.Direction & 1) == 0 ? 1 : Math.Sqrt(2))) : null)
                    .OfType<Doorstep>().GroupBy(g => g.Bit[^1]).ToDictionary(g => g.Key, g => g.ToList());
                foreach (var side in new[] { 1, -1 }) foreach (var node in StepsOf(to, side).Keys) _search.SetGoal(_search.Split(node).Slot, _search.Split(node).Cell);
                // What looked free may not be once the whole is drawn: then another way will do.
                for (var tries = 0; tries < 4 && from.Count > 0 && to.Count > 0; tries++)
                {
                    (double Cost, List<int> Path, (int, int, int) From, (int, int, int) To, int Side)? best = null;
                    foreach (var side in new[] { 1, -1 })
                    {
                        // The one on the left of a way out is on the right of the way in.
                        var (outs, ins) = (StepsOf(from, side), StepsOf(to, -side));
                        if (outs.Count == 0 || ins.Count == 0) continue;
                        var starts = outs.ToDictionary(g => g.Key, g => g.Value.Min(m => m.Cost));
                        var end = _search.Run(starts.Select(s => (s.Key, (float)s.Value)), (float)ViaCost(pair.P.Net), InPadCost, congestion, Across(pair.P), Along(pair.P), Askew(pair.P), _ct, new Steering
                        {
                            TurnSteps = (int)Math.Ceiling(1.5 * widths.Max() / _pitch), ViaSteps = ViaSteps(pair), BendCost = PairBendCost,
                            Leaves = (node, d) => (float)(Through(outs[node], d).Cost - starts[node]),
                            Arrives = (node, d) => ins.TryGetValue(node, out var here) ? (float)Through(here, (d + 4) % 8).Cost : float.PositiveInfinity,
                        });
                        if (end < 0) continue;
                        var path = _search.PathTo(end);
                        if (path.Count < 2) continue;
                        var (first, last) = (Through(outs[path[0]], _search.DirectionOf(path[0], path[1])).Step!, Through(ins[path[^1]], _search.DirectionOf(path[^1], path[^2])));
                        var cost = _search.CostOf(end) + last.Cost;
                        if (best is null || cost < best.Value.Cost) best = (cost, [.. first.Bit, .. path.Skip(1), .. Enumerable.Reverse(last.Step!.Bit).Skip(1)], first.Mouth, last.Step.Mouth, side);
                    }
                    if (best is not { } found) break;
                    if (found.Cost >= most) return null;
                    if (Split(pair, found.Path, sides, found.Side) is { } trunk
                        && Whole(trunk.P, from[found.From].P, to[found.To].P) is var p && Whole(trunk.N, from[found.From].N, to[found.To].N) is var n
                        && !Obstructed(p) && !Obstructed(n) && !TooNear(p, n)) return (p, n, found.Cost);
                    from.Remove(found.From);
                    to.Remove(found.To);
                }
            }
        return null;
    }

    // A mouth with the bit straight on from it.
    private sealed record Doorstep((int Node, int Direction, int Side) Mouth, List<int> Bit, double Cost);

    // The best of some gates in one place to go on from in a direction.
    private static (Doorstep? Step, double Cost) Through(List<Doorstep> gates, int direction)
    {
        (Doorstep? Step, double Cost) best = (null, double.PositiveInfinity);
        foreach (var gate in gates)
        {
            var turn = Math.Abs(gate.Mouth.Direction - direction);
            if (Math.Min(turn, 8 - turn) is var t && t <= 1 && gate.Cost + t * PairBendCost is var cost && cost < best.Cost) best = (gate, cost);
        }
        return best;
    }

    // A net's part of the way with its two legs.
    private Wiring Whole(Wiring trunk, Leg start, Leg end)
    {
        var runs = start.Runs.Select(r => (r.Layer, Points: r.Points.ToList(), r.Width)).ToList();
        foreach (var (layer, points, width) in trunk.Runs.Concat(Enumerable.Reverse(end.Runs).Select(r => (r.Layer, Points: Enumerable.Reverse(r.Points).ToList(), r.Width))))
            if (runs.Count > 0 && runs[^1].Layer == layer && Distance(runs[^1].Points[^1], points[0]) < 2) runs[^1].Points.AddRange(points);
            else runs.Add((layer, points.ToList(), width));
        for (var i = 0; i < runs.Count; i++) runs[i] = (runs[i].Layer, Tidy(runs[i].Points), runs[i].Width);
        runs.RemoveAll(r => r.Points.Count < 2);
        return Finish(new Wiring { Net = trunk.Net, Runs = runs, Vias = [.. start.Vias, .. trunk.Vias, .. end.Vias], Ends = [runs[0].Points[0], runs[^1].Points[^1]], Coupled = LengthOf(trunk) });
    }

    // The mouths of a port in the window drawn, by where they are, the direction out of them, and the side the positive net is on.
    private Dictionary<(int Node, int Direction, int Side), Mouth> Mouths(PairPlan pair, Port port, (double Width, double Gap)[] sides, float congestion)
    {
        var mouths = new Dictionary<(int, int, int), Mouth>();
        Leg none = new([], []);
        foreach (var layer in port.Layers)
            if (Array.IndexOf(pair.Whole.Layers, layer) is >= 0 and var slot)
                Open(slot, Middle(port.P), Middle(port.N), none, none, 0, GatherReach);
        if (port.Layers.Length < pair.Whole.Layers.Length)
            foreach (var (p, n, cost) in DropsOf(pair, port, sides, congestion))
                for (var slot = 0; slot < pair.Whole.Layers.Length; slot++)
                    if (!port.Layers.Contains(pair.Whole.Layers[slot])) Open(slot, Pt.Of(p.Vias[0].Location), Pt.Of(n.Vias[0].Location), p, n, cost, GatherReach / 2);
        return mouths;

        void Open(int slot, Pt a, Pt b, Leg before, Leg before2, double cost, double reach)
        {
            var layer = pair.Whole.Layers[slot];
            var (width, off) = (sides[slot].Width, (sides[slot].Width + sides[slot].Gap) / 2);
            Pt across = a - b, middle = (a + b) * 0.5;
            var size = Distance(across, default);
            if (size < 1) return;
            var stride = Math.Max(1, (int)Math.Round(0.1 * LayoutBoard.Millimetre / _pitch));
            if (_search.CellsNear(middle).DefaultIfEmpty(-1).First() is not (>= 0 and var centre)) return;
            var places = new List<(double Cost, int Cell, int Direction, int Side, Pt P, Pt N)>();
            foreach (var (cell, _) in _search.CellsWithin(middle, Math.Max(reach, size * 1.5)))
            {
                if ((cell % _search.Width - centre % _search.Width) % stride != 0 || (cell / _search.Width - centre / _search.Width) % stride != 0) continue;
                var at = _search.Centre(cell);
                for (var d = 0; d < 8; d++)
                {
                    var (dx, dy) = Steering.Step(d);
                    var way = Unit(new Pt(dx, dy));
                    var turn = way.X * across.Y - way.Y * across.X;
                    var from = at - middle;
                    if (Math.Abs(turn) < 0.35 * size || way.X * from.X + way.Y * from.Y < 0 || !_search.IsOpen(_search.NodeOf(slot, cell), d)) continue;
                    var side = turn > 0 ? 1 : -1;
                    var aside = new Pt(-way.Y, way.X) * (side * off);
                    places.Add((cost + EndCost(Octile(a, at + aside), Octile(b, at - aside)), cell, d, side, at + aside, at - aside));
                }
            }
            var many = new int[8];
            foreach (var place in places.OrderBy(p => p.Cost))
            {
                if (many[place.Direction] >= MouthsEachWay) { if (many.All(m => m is 0 or >= MouthsEachWay)) break; continue; }
                var key = (_search.NodeOf(slot, place.Cell), place.Direction, place.Side);
                if (mouths.TryGetValue(key, out var known) && known.Cost <= place.Cost) continue;
                var (dx, dy) = Steering.Step(place.Direction);
                var on = Unit(new Pt(dx, dy));
                // Together with the first bit of the way itself, which is what they are most likely to be too near.
                var bit = on * Math.Max(off, width);
                var ps = Lines(a, place.P, on).Where(l => IsFree(pair.P, layer, [.. l, place.P + bit], width)).Select(l => Draft(pair.P, before, layer, l, place.P + bit, width)).ToList();
                if (ps.Count == 0) continue;
                var ns = Lines(b, place.N, on).Where(l => IsFree(pair.N, layer, [.. l, place.N + bit], width)).Select(l => Draft(pair.N, before2, layer, l, place.N + bit, width)).ToList();
                foreach (var (p, n) in ps.SelectMany(p => ns.Select(n => (p, n))))
                {
                    if (TooNear(p.Try, n.Try)) continue;
                    mouths[key] = new Mouth(p.Leg, n.Leg, place.Cost + Crossing(p.Try, congestion) + Crossing(n.Try, congestion));
                    many[place.Direction]++;
                    break;
                }
            }
        }

        (Leg Leg, Wiring Try) Draft(NetPlan net, Leg before, int layer, List<Pt> line, Pt on, double width)
        {
            var leg = new Leg([.. before.Runs, (layer, line, width)], before.Vias);
            return (leg, Finish(new Wiring { Net = net, Runs = [.. before.Runs, (layer, Tidy([.. line, on]), width)], Vias = before.Vias }));
        }
    }

    // Where the two pads of a port can each have a via, the best of each way they can lie to each other.
    private List<(Leg P, Leg N, double Cost)> DropsOf(PairPlan pair, Port port, (double Width, double Gap)[] sides, float congestion)
    {
        if (Array.IndexOf(pair.Whole.Layers, port.Layers.Length > 0 ? port.Layers[0] : -1) is not (>= 0 and var slot)) return [];
        var (layer, width) = (pair.Whole.Layers[slot], sides[slot].Width);
        List<(Wiring Way, double Length)> Drops(NetPlan net, CopperShape pad)
        {
            var found = new List<(Wiring, double)>();
            var radius = net.ViaDiameter.ToRaw() / 2.0;
            var from = Middle(pad);
            void Try(Pt at, bool touches)
            {
                if (!IsFree(net, layer, [from, at], width) || !IsViaFree(net, at)) return;
                var via = new RoutedVia(net.Net, at.ToCoordPoint(), net.ViaDiameter, net.ViaHole, _board.Copper[0].Id, _board.Copper[^1].Id, touches);
                var way = new Wiring { Net = net, Runs = Distance(from, at) < 1 ? [] : [(layer, [from, at], width)], Vias = [via] };
                found.Add((Finish(way), Distance(from, at)));
            }
            if (_options.ViaInPad == ViaInPad.Freely) Try(from, true);
            for (var d = 0; d < 8; d++)
            {
                var (dx, dy) = Steering.Step(d);
                var way = Unit(new Pt(dx, dy));
                var clear = 0.0;
                CopperShape Disc(double far) => new CopperShape { Source = net, Kind = PcbScopeTest.Via, Layer = layer, Net = net.Net, Lines = [(from + way * far, from + way * far)], Radius = radius }.Measure();
                while (clear < 4 * LayoutBoard.Millimetre && CopperShape.Gap(Disc(clear), pad, LayoutBoard.Millimetre).Gap < 0.05 * LayoutBoard.Millimetre) clear += 0.05 * LayoutBoard.Millimetre;
                foreach (var more in new[] { 0, 0.2, 0.45, 0.8 }) Try(from + way * (clear + more * LayoutBoard.Millimetre), false);
            }
            return found;
        }
        var (ps, ns) = (Drops(pair.P, port.P), Drops(pair.N, port.N));
        var tries = ps.SelectMany(p => ns.Select(n => (Cost: EndCost(p.Length, n.Length), Way: WayOf(Pt.Of(p.Way.Vias[0].Location) - Pt.Of(n.Way.Vias[0].Location)), Make: (Func<(Wiring P, Wiring N)?>)(() => (p.Way, n.Way))))).ToList();
        // Or both side by side, each led there with a bend: pads that face each other across a part are best met halfway.
        Pt a = Middle(port.P), b = Middle(port.N), middle = (a + b) * 0.5;
        const double step = 0.25 * LayoutBoard.Millimetre;
        var far = (int)Math.Ceiling(Math.Max(1.5 * LayoutBoard.Millimetre, Distance(a, b) / 2) / step);
        for (var x = -far; x <= far; x++)
            for (var y = -far; y <= far; y++)
                for (var d = 0; d < 8; d++)
                {
                    var (dx, dy) = Steering.Step(d);
                    var aside = Unit(new Pt(dx, dy)) * (pair.ViasApart / 2);
                    var at = middle + new Pt(x * step, y * step);
                    tries.Add((EndCost(Octile(a, at + aside), Octile(b, at - aside)), d, () => Led(pair.P, port.P, a, at + aside) is { } p && Led(pair.N, port.N, b, at - aside) is { } n ? (p, n) : null));
                }
        var best = new Dictionary<int, (Leg, Leg, double)>();
        foreach (var (cost, way, make) in tries.OrderBy(t => t.Cost))
        {
            if (best.ContainsKey(way)) { if (best.Count == 8) break; continue; }
            if (make() is not var (p, n) || Distance(Pt.Of(p.Vias[0].Location), Pt.Of(n.Vias[0].Location)) < pair.ViasApart - 2 || TooNear(p, n)) continue;
            best[way] = (new Leg(p.Runs, p.Vias), new Leg(n.Runs, n.Vias), cost + ViaCost(pair.P.Net) + Crossing(p, congestion) + Crossing(n, congestion));
        }
        return best.Values.ToList();

        static int WayOf(Pt across) => (int)Math.Round(Math.Atan2(across.Y, across.X) / (Math.PI / 4)) & 7;

        // A via clear of its pad, and the way to it.
        Wiring? Led(NetPlan net, CopperShape pad, Pt from, Pt at)
        {
            var disc = new CopperShape { Source = net, Kind = PcbScopeTest.Via, Layer = layer, Net = net.Net, Lines = [(at, at)], Radius = net.ViaDiameter.ToRaw() / 2.0, Ring = net.Ring }.Measure();
            if (CopperShape.Gap(disc, pad, LayoutBoard.Millimetre).Gap < 0.05 * LayoutBoard.Millimetre || !IsViaFree(net, at)) return null;
            if (Lines(from, at, null).FirstOrDefault(l => IsFree(net, layer, l, width)) is not { } line) return null;
            var via = new RoutedVia(net.Net, at.ToCoordPoint(), net.ViaDiameter, net.ViaHole, _board.Copper[0].Id, _board.Copper[^1].Id, false);
            return Finish(new Wiring { Net = net, Runs = [(layer, line, width)], Vias = [via] });
        }
    }

    private bool IsFree(NetPlan net, int layer, List<Pt> line, double width) => line.Zip(line.Skip(1)).All(s => Distance(s.First, s.Second) < 1 || Free(net, layer, s.First, s.Second, width));

    private bool IsViaFree(NetPlan net, Pt at)
    {
        foreach (var layer in _board.Signal)
        {
            var disc = new CopperShape { Source = net, Kind = PcbScopeTest.Via, Layer = layer, Net = net.Net, Lines = [(at, at)], Radius = net.ViaDiameter.ToRaw() / 2.0, Ring = net.Ring }.Measure();
            if (Hits(disc, _board.Index) || _keepAll && Hits(disc, _routed) || OffBoard(disc)) return false;
        }
        double hole = net.ViaHole.ToRaw() / 2.0, gap = HoleGap(net.Net) - 1;
        return _board.Holes.All(h => CopperShape.SegmentDistance(at, at, Pt.Of(h.Start), Pt.Of(h.End)).D >= hole + h.Diameter.ToRaw() / 2.0 + gap);
    }

    private static double Octile(Pt a, Pt b)
    {
        double dx = Math.Abs(a.X - b.X), dy = Math.Abs(a.Y - b.Y);
        return Math.Max(dx, dy) + 0.41421356 * Math.Min(dx, dy);
    }

    // The lines from one point to another with one bend at most, that come in turning no more than a right angle from a direction.
    private IEnumerable<List<Pt>> Lines(Pt from, Pt to, Pt? on)
    {
        double dx = to.X - from.X, dy = to.Y - from.Y, both = Math.Min(Math.Abs(dx), Math.Abs(dy));
        var slant = new Pt(Math.Sign(dx) * both, Math.Sign(dy) * both);
        if (_options.AnyAngle || both < 1 || Math.Abs(Math.Abs(dx) - Math.Abs(dy)) < 1) { if (Fits(from)) yield return Tidy([from, to]); if (!_options.AnyAngle) yield break; }
        if (Fits(from + slant)) yield return Tidy([from, from + slant, to]);
        if (Fits(to - slant)) yield return Tidy([from, to - slant, to]);
        bool Fits(Pt before) => on is not { } way || Distance(before, to) < 1 || (to.X - before.X) * way.X + (to.Y - before.Y) * way.Y >= -1;
    }

    // The same with the slant in the middle.
    private static List<Pt> Stepped(Pt from, Pt to)
    {
        double dx = to.X - from.X, dy = to.Y - from.Y, both = Math.Min(Math.Abs(dx), Math.Abs(dy));
        var straight = (to - from - new Pt(Math.Sign(dx) * both, Math.Sign(dy) * both)) * 0.5;
        return Tidy([from, from + straight, to - straight, to]);
    }
}
