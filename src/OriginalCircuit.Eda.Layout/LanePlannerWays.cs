using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// One try at a bus, with a given way out of each end.
internal sealed partial class LanePlanner
{
    // The lanes of one layer: where each lies beside the middle of all, how it leaves the ends, and which are a pair with the next.
    private sealed class Group
    {
        public required int Layer { get; init; }
        public required List<Line> Lines { get; init; }
        public required double[] Lanes { get; init; }
        public required double[] FromA { get; init; }
        public required double[] FromB { get; init; }
        public required bool[] Mates { get; init; }
        public required double Half { get; init; }        // of the widest track
        public required double Pitch { get; init; }
    }

    // Vias in a row leave the lines behind them no way through. Where that keeps lines from getting out, every other via goes one row farther.
    // What costs more than the best so far need not be looked at to the end.
    private Plan? Try(List<Line> lines, Frame a, Frame b, int most, double soFar)
    {
        var plan = Try(lines, a, b, most, false, soFar, out var hasRoom);
        return !hasRoom && Try(lines, a, b, most, true, Math.Min(soFar, plan?.Cost ?? soFar), out _) is { } staggered && (plan is null || staggered.Cost < plan.Cost) ? staggered : plan;
    }

    private Plan? Try(List<Line> lines, Frame a, Frame b, int most, bool isStaggered, double soFar, out bool hasRoom)
    {
        hasRoom = true;
        double frontA = Front(lines, a, l => l.A), frontB = Front(lines, b, l => l.B);
        double sideA = MostAside(lines.Select(l => a.Of(l.A.At).Y)), sideB = MostAside(lines.Select(l => b.Of(l.B.At).Y));
        var vias = new Dictionary<(Line, int), int>();
        foreach (var l in lines)
            foreach (var layer in _layers.Where(y => MayUse(l.Net, y)))
                if (ExitOf(l.Net, l.A, layer, a, frontA, sideA, null, false) is { } ea && ExitOf(l.Net, l.B, layer, b, frontB, sideB, null, false) is { } eb)
                    vias[(l, layer)] = (ea.Via is null ? 0 : 1) + (eb.Via is null ? 0 : 1);
        var refused = new List<(string Net, string Reason)>();
        var on = Share(lines, a, b, vias, most, refused);
        _mostOnOne = Math.Max(_mostOnOne, on.GroupBy(o => o.Value).Select(g => g.Count()).DefaultIfEmpty(0).Max());

        // At each end those that need no via come first, as they have the least choice, and then those in front, which the others pass.
        var laid = new Laid(this);
        Dictionary<Line, Exit> Exits(Frame frame, double front, double side, Func<Line, End> end)
        {
            var found = new Dictionary<Line, Exit>();
            double Row(Line l) => Math.Round(frame.Of(end(l).At).X / (0.2 * Mm));
            double Column(Line l) => Math.Round(frame.Of(end(l).At).Y / Same) * Same;
            var columns = lines.Select(Column).Distinct().Order().ToList();
            bool IsFarther(Line l) => isStaggered && columns.BinarySearch(Column(l)) % 2 == 1;
            // All go straight on till they are past the last vias.
            foreach (var (line, layer) in on.ToList()) if (ExitOf(line.Net, end(line), layer, frame, front, side, null, IsFarther(line)) is { } alone) front = Math.Max(front, alone.Run[^1].X);
            foreach (var (line, layer) in on.OrderBy(o => end(o.Key).IsOn(o.Value) ? 0 : 1).ThenByDescending(o => Row(o.Key)).ThenBy(o => Array.IndexOf(_layers, o.Value)).ThenBy(o => Column(o.Key)).ToList())
            {
                if (ExitOf(line.Net, end(line), layer, frame, front, side, laid, IsFarther(line)) is not { } exit)
                {
                    refused.Add((line.Net, "There is no room to lead its pads out among the others."));
                    on.Remove(line);
                    continue;
                }
                found[line] = exit;
                foreach (var t in Tracks(line.Net, end(line).Shape.Layer, exit.Stub.Select(frame.World)).Concat(Tracks(line.Net, layer, exit.Run.Select(frame.World)))) laid.Add(t);
                if (exit.Via is { } at) laid.Add(ViaAt(line.Net, frame.World(at)));
            }
            return found;
        }
        var count = on.Count;
        Dictionary<Line, Exit> atA = Exits(a, frontA, sideA, l => l.A), atB = Exits(b, frontB, sideB, l => l.B);
        hasRoom = on.Count == count;
        var exits = on.Keys.ToDictionary(l => l, l => (A: atA[l], B: atB[l]));
        Plan? Nothing()
        {
            foreach (var (net, reason) in refused) _reasons.TryAdd(net, reason);
            return null;
        }
        if (on.Count < 2) return Nothing();
        double outA = Out(exits.Values.Select(e => e.A), frontA), outB = Out(exits.Values.Select(e => e.B), frontB);

        var groups = new List<Group>();
        foreach (var layer in on.GroupBy(o => o.Value).OrderBy(g => Array.IndexOf(_layers, g.Key)))
        {
            var order = layer.Select(o => o.Key).OrderBy(l => exits[l].A.Across).ToList();
            // Leading round what is in the way may have changed the order.
            while (Enumerable.Range(0, order.Count - 1).Any(i => exits[order[i]].B.Across >= exits[order[i + 1]].B.Across))
            {
                var worst = order.MaxBy(l => order.Count(o => (exits[o].A.Across < exits[l].A.Across) != (exits[o].B.Across < exits[l].B.Across)))!;
                order.Remove(worst);
                refused.Add((worst.Net, "Its pads can only be led out in another order at the two ends."));
            }
            groups.Add(GroupOf(layer.Key, order, exits, on.GroupBy(o => o.Value).Max(g => g.Count())));
        }
        // The map tells roughly where there is room. If a lane is too near something after all, the way is looked for again with more to spare.
        Plan? best = null;
        for (var spare = 0.5; spare <= 1.5; spare += 0.5)
        {
            if (FindWay(a, b, outA, outB, groups, spare, 1.1 * soFar / on.Count + 20) is not { } way) break;
            var plan = Along(way.Points, way.OffA, way.OffB, a, b, outA, outB, groups, exits, refused, _asked);
            plan = plan with { Cost = plan.Cost + way.OffPath * on.Count };
            var isBetter = best is null || plan.Cost < best.Cost;
            if (isBetter) best = plan;
            if (plan.Refused.Count == refused.Count || !isBetter) break;
        }
        if (best is null) _isNarrow = true;
        return best is { Tracks.Count: > 0 } ? best : Nothing();
    }

    // The lanes of all groups along one way, each looked at once more as a whole.
    private Plan Along(List<Pt> way, double offA, double offB, Frame a, Frame b, double outA, double outB, List<Group> groups, Dictionary<Line, (Exit A, Exit B)> exits, List<(string, string)> refused, int asked)
    {
        var plan = new Plan([], [], [], [.. refused], 0);
        var done = new Laid(this);
        foreach (var g in groups)
        {
            var (startFan, finishFan) = (Fan(g.FromA, g.Lanes.Select(v => v + offA).ToArray(), g.Mates, out _), Fan(g.FromB, g.Lanes.Select(v => v + offB).ToArray(), g.Mates, out _));
            var kept = new List<string>();
            for (var i = 0; i < g.Lines.Count; i++)
            {
                var line = g.Lines[i];
                var (ea, eb) = exits[line];
                if (Beside(way, g.Lanes[i]) is not { } lane)
                {
                    plan.Refused.Add((line.Net, "The way is too short between two bends."));
                    continue;
                }
                var points = ea.Run.Select(a.World).Concat(startFan[i].Select(p => a.World(new Pt(p.X + outA, p.Y)))).Concat(lane)
                    .Concat(finishFan[i].Select(p => b.World(new Pt(p.X + outB, p.Y))).Reverse()).Concat(eb.Run.Select(b.World).Reverse());
                var tracks = Tracks(line.Net, line.A.Shape.Layer, ea.Stub.Select(a.World)).Concat(Tracks(line.Net, g.Layer, points)).Concat(Tracks(line.Net, line.B.Shape.Layer, eb.Stub.Select(b.World))).ToList();
                var holes = new[] { ea.Via is { } va ? a.World(va) : (Pt?)null, eb.Via is { } vb ? b.World(vb) : null }.OfType<Pt>().Select(p => ViaAt(line.Net, p)).ToList();
                if (tracks.Select(t => Hit(t, done)).Concat(holes.Select(v => Hit(v, done))).FirstOrDefault(h => h is not null) is { } hit)
                {
                    plan.Refused.Add((line.Net, $"Its lane on {_board.LayerName(g.Layer)} is in the way of {hit}."));
                    continue;
                }
                foreach (var t in tracks) done.Add(t);
                foreach (var v in holes) done.Add(v);
                plan.Tracks.AddRange(tracks);
                plan.Vias.AddRange(holes);
                kept.Add(line.Net);
            }
            // One or two beside nothing are no bus, and only in the way of what the router makes of the rest.
            if (kept.Count < Math.Min(Fewest, (asked + 1) / 2) && !(kept.Count == 2 && MateOf(kept[0]) is { } two && Eq(two, kept[1])))
            {
                plan.Tracks.RemoveAll(t => kept.Any(n => Eq(n, t.NetName)));
                plan.Vias.RemoveAll(v => kept.Any(n => Eq(n, v.NetName)));
                plan.Refused.AddRange(kept.Select(n => (n, "It would be alone, or one of two, on its layer.")));
                continue;
            }
            if (kept.Count > 0) plan.Groups.Add(new LaneGroup(g.Layer, kept, Coord.FromRaw((int)Math.Round(g.Pitch))));
        }
        return plan with { Cost = plan.Tracks.Sum(t => Distance(Pt.Of(t.Start), Pt.Of(t.End))) / Mm + ViaCost * plan.Vias.Count + LayerCost * plan.Groups.Count + RefusedCost * plan.Refused.Count };
    }

    // How far ahead the parts at an end reach, with the room a track has to keep.
    private double Front(List<Line> lines, Frame frame, Func<Line, End> end)
    {
        var ends = lines.Select(end).ToList();
        var parts = ends.Select(e => e.Part).OfType<IPcbComponent>().ToHashSet<object>(ReferenceEqualityComparer.Instance);
        var (low, high) = (ends.Min(e => frame.Of(e.At).Y) - Mm, ends.Max(e => frame.Of(e.At).Y) + Mm);
        // Pads of the same parts that are on other nets lie in the way of the lanes as well.
        var front = _board.Shapes.Where(s => s.Component is { } c && parts.Contains(c) && s.Source is IPcbPad).Select(s => (Shape: s, At: frame.Of(new Pt((s.MinX + s.MaxX) / 2, (s.MinY + s.MaxY) / 2))))
            .Where(s => s.At.Y > low && s.At.Y < high).Select(s => s.At.X + Extent(s.Shape, new Pt((s.Shape.MinX + s.Shape.MaxX) / 2, (s.Shape.MinY + s.Shape.MaxY) / 2), frame)).Concat(ends.Select(e => frame.Of(e.At).X)).Max();
        return front + lines.Max(l => _layers.Max(y => WidthOf(l.Net, y) / 2 + Clearance(l.Net, lines[0].Net == l.Net ? lines[^1].Net : lines[0].Net, y)));
    }

    private static double Extent(CopperShape s, Pt centre, Frame frame) =>
        s.Areas.SelectMany(x => x.Outer).Concat(s.Lines.SelectMany(l => new[] { l.A, l.B })).Select(p => Dot(p - centre, frame.Ahead)).DefaultIfEmpty(0).Max() + s.Radius;

    // Beyond this all is straight ahead, and nothing of the ends is in the way.
    private double Out(IEnumerable<Exit> exits, double front) => exits.Select(e => e.Run[^1].X).Append(front).Max();

    private RoutedVia ViaAt(string net, Pt at, bool inPad = false)
    {
        var (diameter, hole) = ViaSizeOf(net);
        return new RoutedVia(net, at.ToCoordPoint(), diameter, hole, _board.Copper[0].Id, _board.Copper[^1].Id, inPad);
    }

    private IEnumerable<RoutedTrack> Tracks(string net, int layer, IEnumerable<Pt> points)
    {
        var width = Coord.FromRaw((int)Math.Round(WidthOf(net, layer)));
        var kept = new List<Pt>();
        foreach (var p in points)
        {
            if (kept.Count > 0 && Distance(kept[^1], p) < 3) continue;
            // What goes on the same way is one track.
            if (kept.Count > 1 && kept[^1] - kept[^2] is var u && p - kept[^1] is var v && Math.Abs(u.X * v.Y - u.Y * v.X) <= 3 * (Distance(default, u) + Distance(default, v)) && Dot(u, v) > 0) kept[^1] = p;
            else kept.Add(p);
        }
        return kept.Zip(kept.Skip(1)).Select(s => new RoutedTrack(net, layer, s.First.ToCoordPoint(), s.Second.ToCoordPoint(), width));
    }

    private bool IsClear(string net, int layer, Frame frame, List<Pt> points, Laid? laid) => Tracks(net, layer, points.Select(frame.World)).All(t => Hit(t, laid) is null);

    // Aside of straight ahead, the nearest first.
    private static readonly double[] Asides = Enumerable.Range(0, 27).Select(k => (k % 2 == 0 ? 1 : -1) * ((k + 1) / 2) * 0.1 * Mm).ToArray();

    // Where a via may be: before (over nought) or behind the pad's middle, and aside. The nearest first, before the pad rather than behind it.
    // Given how far ahead another row of them is, those from there on come before all others.
    private static IEnumerable<(double Ahead, double Aside)> ViaPlaces(double least, double most, double row)
    {
        var asides = Asides.TakeWhile(x => Math.Abs(x) <= most).Append(most - 0.05 * Mm).Append(0.05 * Mm - most).ToList();
        return Enumerable.Range(1, 40).Select(k => k * 0.1 * Mm).Append(most - 0.05 * Mm).Where(t => t <= least + 2.4 * Mm).SelectMany(t => new[] { t, -t }).SelectMany(t => asides.Select(x => (Ahead: t, Aside: x)))
            .OrderBy(p => p.Ahead < row - 1 ? 1 : 0).ThenBy(p => Math.Round((Math.Abs(p.Ahead) + 1.5 * Math.Abs(p.Aside) + (p.Ahead < 0 ? 0.3 * Mm : 0)) / 100)).ThenBy(p => -p.Aside);
    }

    // Half way to the next column of pads: a pad led farther aside than that would only get out round the end of its row.
    private static double MostAside(IEnumerable<double> across)
    {
        var places = across.Select(u => Math.Round(u / Same) * Same).Distinct().Order().ToList();
        return places.Zip(places.Skip(1)).Select(p => p.Second - p.First).DefaultIfEmpty(2.6 * Mm).Min() / 2 + 0.05 * Mm;
    }

    // The straightest way out of a pad on a lane's layer that is clear of what is there.
    private Exit? ExitOf(string net, End end, int layer, Frame frame, double front, double most, Laid? laid, bool isFarther)
    {
        var at = frame.Of(end.At);
        var ahead = Extent(end.Shape, end.At, frame);
        if (end.IsOn(layer))
        {
            foreach (var aside in Asides.TakeWhile(x => Math.Abs(x) <= most))
                foreach (var start in aside == 0 ? [0.0] : new[] { 0, ahead })
                {
                    var bent = at.X + start + Math.Abs(aside);
                    var run = new List<Pt> { at, new(at.X + start, at.Y), new(bent, at.Y + aside), new(Math.Max(front, bent), at.Y + aside) };
                    if (IsClear(net, layer, frame, run, laid)) return new Exit([], null, run);
                }
            return null;
        }
        if (!_board.Signal.Contains(end.Shape.Layer)) return null;
        var radius = ViaSizeOf(net).Diameter.ToRaw() / 2.0;
        var room = radius + WidthOf(net, layer) / 2 + _rules.LargestClearance;
        var (woven, free) = (0, new Dictionary<(int, int), bool>());
        foreach (var site in SitesOf(net, end, frame, ahead, radius, most, isFarther ? ahead + 2 * radius + 2 * room : 0))
        {
            var via = at + site.Via;
            var stub = site.Stub.Select(p => at + p).ToList();
            if (laid is not null && (laid.Hit(ViaAt(net, frame.World(via))) is not null || Tracks(net, end.Shape.Layer, stub.Select(frame.World)).Any(t => laid.Hit(ShapeOf(t)) is not null))) continue;
            // On the lane's layer it goes straight ahead from there, or back in line with its pad first, where other vias stand between the rows.
            foreach (var back in site.Via.Y == 0 ? [0.0] : new[] { 0, -site.Via.Y })
            {
                var from = via.X + Math.Abs(back);
                var run = new List<Pt> { via, new(from, via.Y + back), new(Math.Max(front, via.X + room > front ? Math.Max(from, via.X + room) : from), via.Y + back) };
                if (IsClear(net, layer, frame, run, laid)) return new Exit(stub, via, run);
            }
            // Among the vias of those in front there may still be a way with a bend or two.
            if (laid is not null && woven++ < 4 && Weave(net, layer, frame, via, at.Y, Math.Max(front, via.X + room > front ? via.X + room : front), 1.7 * most, laid, free) is { } woveOut) return new Exit(stub, via, woveOut);
        }
        return null;
    }

    private (Coord Diameter, Coord Hole) ViaSizeOf(string net) => _board.Grids.For(net) ?? _rules.ViaToUse(net);

    // A place for a via, with the way to it, from the pad on.
    private sealed record Site(Pt Via, List<Pt> Stub);

    // Where there is room for one beside what is on the board. That is the same for every layer and every try, so it is found once.
    private IEnumerable<Site> SitesOf(string net, End end, Frame frame, double ahead, double radius, double most, double row)
    {
        var key = (end.Pad, frame.Way, frame.IsStart, (long)Math.Round(most), (long)Math.Round(row));
        if (!_sites.TryGetValue(key, out var known)) _sites[key] = known = ([], Find().GetEnumerator());
        for (var i = 0; ; i++)
        {
            if (i == known.Found.Count)
            {
                if (!known.More.MoveNext()) yield break;
                known.Found.Add(known.More.Current);
            }
            yield return known.Found[i];
        }

        IEnumerable<Site> Find()
        {
            foreach (var (before, aside) in (_options.ViaInPad == ViaInPad.Freely && row == 0 ? [(0.0, 0.0)] : Array.Empty<(double, double)>()).Concat(ViaPlaces(ahead + radius, most, row)))
            {
                var site = new Site(new Pt(before, aside), [default, new(Math.Sign(before) * Math.Max(0, Math.Abs(before) - Math.Abs(aside)), 0), new(before, aside)]);
                var at = frame.Of(end.At);
                var hole = ViaAt(net, frame.World(at + site.Via));
                // So far off that it draws no solder from the pad.
                if ((before, aside) != (0, 0) && CopperShape.Gap(ShapesOf(hole).First(), end.Shape, 0.1 * Mm).Gap < 0.1 * Mm - 2 || Hit(hole, null) is not null) continue;
                if (IsClear(net, end.Shape.Layer, frame, site.Stub.Select(p => at + p).ToList(), null)) yield return site;
            }
        }
    }

    // The shortest way ahead, straight on or askew, between what is there; it comes out as near to where it should as it can.
    private List<Pt>? Weave(string net, int layer, Frame frame, Pt from, double across, double front, double most, Laid laid, Dictionary<(int, int), bool> free)
    {
        const double Step = 0.05 * Mm;
        const double Bend = 0.4;             // in millimetres
        var width = Coord.FromRaw((int)Math.Round(WidthOf(net, layer) + 0.01 * Mm));
        var steps = (int)Math.Ceiling((front - from.X) / Step);
        if (steps is < 1 or > 400) return null;
        int side = (int)(most / Step), first = (int)Math.Round((from.Y - across) / Step), begin = (int)Math.Round(from.X / Step);
        Pt Place(int x, int y) => new(from.X + x * Step, from.Y + (y - first) * Step);
        bool IsFree(int x, int y)
        {
            if (free.TryGetValue((begin + x, y), out var known)) return known;
            var p = frame.World(Place(x, y)).ToCoordPoint();
            return free[(begin + x, y)] = Hit(new RoutedTrack(net, layer, p, p, width), laid) is null;
        }
        // Column by column; for each place and heading (askew right, straight, askew left) the least cost and the heading before.
        var costs = new Dictionary<(int Y, int Way), double> { [(first, 0)] = 0 };
        var before = new List<Dictionary<(int Y, int Way), int>>();
        for (var x = 1; x <= steps; x++)
        {
            var (next, back) = (new Dictionary<(int Y, int Way), double>(), new Dictionary<(int Y, int Way), int>());
            foreach (var ((y, way), cost) in costs)
                for (var turned = -1; turned <= 1; turned++)
                {
                    if (Math.Abs(turned - way) > 1 && x > 1 || Math.Abs(y + turned) > side || !IsFree(x, y + turned)) continue;
                    var c = cost + (turned == 0 ? 1 : Math.Sqrt(2)) * Step / Mm + (turned == way || x == 1 ? 0 : Bend);
                    if (next.TryGetValue((y + turned, turned), out var had) && had <= c) continue;
                    (next[(y + turned, turned)], back[(y + turned, turned)]) = (c, way);
                }
            if (next.Count == 0) return null;
            costs = next;
            before.Add(back);
        }
        // The end has to be straight ahead, as the lanes go on from there.
        var ends = costs.Where(c => c.Key.Way == 0).ToList();
        if (ends.Count == 0) return null;
        var at = ends.MinBy(c => c.Value + Math.Abs(c.Key.Y) * Step / Mm).Key;
        var points = new List<Pt> { Place(steps, at.Y) };
        for (var x = steps; x > 0; x--)
        {
            var way = before[x - 1][at];
            at = (at.Y - at.Way, way);
            points.Add(Place(x - 1, at.Y));
        }
        points.Reverse();
        return IsClear(net, layer, frame, points, laid) ? points : null;
    }

    // Gives each line a layer on which those before it lie on the same side of it at both ends.
    private Dictionary<Line, int> Share(List<Line> lines, Frame a, Frame b, Dictionary<(Line, int), int> vias, int most, List<(string, string)> refused)
    {
        // Pads of one column are at the same place, whatever rounding made of it.
        double AtA(Line l) => Math.Round(a.Of(l.A.At).Y / Same) * Same;
        double AtB(Line l) => Math.Round(b.Of(l.B.At).Y / Same) * Same;
        var units = new List<List<Line>>();
        var seen = new HashSet<Line>();
        foreach (var l in lines.OrderBy(AtA).ThenBy(AtB))
        {
            if (!seen.Add(l)) continue;
            var mate = MateOf(l.Net) is { } m ? lines.FirstOrDefault(o => Eq(o.Net, m)) : null;
            if (mate is null || !seen.Add(mate)) units.Add([l]);
            else if (AtB(mate) > AtB(l)) units.Add([l, mate]);
            else refused.AddRange([(l.Net, "The two of its pair lie the other way round at the other end."), (mate.Net, "The two of its pair lie the other way round at the other end.")]);
        }
        var on = new Dictionary<Line, int>();
        var last = new Dictionary<int, (double A, double B, int Count)>();
        foreach (var unit in units.OrderBy(u => u.Average(AtA)).ThenBy(u => u.Average(AtB)))
        {
            (double Cost, int Layer)? best = null;
            foreach (var layer in _layers)
            {
                if (!unit.All(l => vias.ContainsKey((l, layer)))) continue;
                var cost = ViaCost * unit.Sum(l => vias[(l, layer)]) / unit.Count;
                if (last.TryGetValue(layer, out var before))
                {
                    if (before.Count + unit.Count > most || unit.Min(AtA) < before.A + Same / 2 || unit.Min(AtB) < before.B + Same / 2) continue;
                    // Where it leaves the least of the order unused.
                    cost += (unit.Min(AtB) - before.B) / Mm / 1000;
                }
                else cost += LayerCost;
                if (best is null || cost < best.Value.Cost) best = (cost, layer);
            }
            if (best is not { Layer: var chosen })
            {
                refused.AddRange(unit.Select(l => (l.Net, unit.All(u => _layers.Any(y => vias.ContainsKey((u, y)))) ? "Its pads lie in another order at the two ends, and there is no further layer for it." : "Its pads have no way out towards the other end.")));
                continue;
            }
            foreach (var l in unit) on[l] = chosen;
            last[chosen] = (unit.Max(AtA), unit.Max(AtB), last.GetValueOrDefault(chosen).Count + unit.Count);
        }
        return on;
    }

    private Group GroupOf(int layer, List<Line> order, Dictionary<Line, (Exit A, Exit B)> exits, int widest)
    {
        var width = order.Max(l => WidthOf(l.Net, layer));
        var apart = order.Zip(order.Skip(1)).Select(p => Clearance(p.First.Net, p.Second.Net, layer)).DefaultIfEmpty(0).Max();
        var pitch = _options.Corridor is { } wide ? Math.Max(width + apart, wide.ToRaw() / (double)Math.Max(1, widest)) : width + Math.Max(width, apart);
        var mates = order.Zip(order.Skip(1)).Select(p => MateOf(p.First.Net) is { } m && Eq(m, p.Second.Net)).Append(false).ToArray();
        var lanes = new double[order.Count];
        for (var i = 1; i < lanes.Length; i++)
            lanes[i] = lanes[i - 1] + (mates[i - 1] && _rules.PairGap(order[i].Net, layer) is { } pair ? pair.Gap.Preferred.ToRaw() + WidthOf(order[i].Net, layer) : pitch);
        var middle = lanes[^1] / 2;
        return new Group
        {
            Layer = layer, Lines = order, Lanes = lanes.Select(v => v - middle).ToArray(), FromA = order.Select(l => exits[l].A.Across).ToArray(), FromB = order.Select(l => exits[l].B.Across).ToArray(),
            Mates = mates, Half = width / 2, Pitch = pitch,
        };
    }

    // From where lines come out side by side to their lanes, each by one askew piece: those that go farthest to a side turn first. The two of
    // a pair come together before that.
    private static List<Pt>[] Fan(double[] from, double[] to, bool[] mates, out double length)
    {
        var paths = from.Select(u => new List<Pt> { new(0, u) }).ToArray();
        length = 0;
        if (mates.Contains(true))
        {
            var near = (double[])from.Clone();
            for (var i = 0; i + 1 < from.Length; i++)
                if (mates[i]) (near[i], near[i + 1]) = ((from[i] + from[i + 1] - (to[i + 1] - to[i])) / 2, (from[i] + from[i + 1] + (to[i + 1] - to[i])) / 2);
            length = Shift(from, near, 0);
            from = near;
        }
        length = Shift(from, to, length);
        return paths;

        double Shift(double[] u, double[] v, double start)
        {
            var at = new double[u.Length];
            double By(int i) => v[i] - u[i];
            // So that two that go askew side by side are as far apart as their lanes.
            double After(int first, int next, int i) => at[first] + Math.Sqrt(2) * (to[i + 1] - to[i]) - (u[i + 1] - u[i]);
            for (var i = u.Length - 2; i >= 0; i--) if (By(i) > 1 && By(i + 1) > 1) at[i] = Math.Max(0, After(i + 1, i, i));
            for (var i = 1; i < u.Length; i++) if (By(i) < -1 && By(i - 1) < -1) at[i] = Math.Max(0, After(i - 1, i, i - 1));
            for (var i = 0; i < u.Length; i++)
            {
                paths[i].Add(new Pt(start + at[i], u[i]));
                paths[i].Add(new Pt(start + at[i] + Math.Abs(By(i)), v[i]));
            }
            return start + Enumerable.Range(0, u.Length).Max(i => at[i] + Math.Abs(By(i)));
        }
    }

    // A way moved sideways, to the left where the distance is over nought; null where a piece is too short for it.
    private static List<Pt>? Beside(List<Pt> way, double off)
    {
        var moved = new List<Pt>();
        Pt Heading(int i) => (way[i + 1] - way[i]) * (1 / Distance(way[i], way[i + 1]));
        for (var i = 0; i < way.Count; i++)
        {
            Pt u = Heading(Math.Max(0, i - 1)), v = Heading(Math.Min(way.Count - 2, i));
            moved.Add(way[i] + new Pt(-u.Y - v.Y, u.X + v.X) * (off / (1 + Dot(u, v))));
        }
        for (var i = 0; i + 1 < moved.Count; i++) if (Dot(moved[i + 1] - moved[i], Heading(i)) < 0) return null;
        return moved;
    }
}
