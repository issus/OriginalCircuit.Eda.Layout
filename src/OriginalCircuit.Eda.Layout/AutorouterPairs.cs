using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// Differential pairs. Where a pair has two pads near each other, that is a port. Between two ports the pair goes as one wide
// track, which is then split into two at the pair's gap; legs join its ends to the pads. What pads are left, and pairs with no
// room to run side by side, are joined net by net.
public sealed partial class Autorouter
{
    private const double GatherReach = 3 * LayoutBoard.Millimetre;   // how far from its pads the side-by-side part may start
    private const float GatherCost = 3;                              // what a millimetre of that costs, against one of track

    private bool _partnerStays;
    private float _gather = 1;   // how many times as dear that is just now

    private sealed class PairPlan
    {
        public required string Name { get; init; }
        public required NetPlan P { get; init; }
        public required NetPlan N { get; init; }
        public required NetPlan Whole { get; init; }        // the two as one track: its widths are both tracks' and the gap
        public required (double Width, double Gap)[] Sides { get; init; }
        public required (double Width, double Gap)[] LeastSides { get; init; }
        public required double ViasApart { get; init; }
        public Coord? MaxUncoupled { get; init; }
        public List<Port> Ports { get; } = [];
    }

    private sealed record Port(CopperShape P, CopperShape N, int[] Layers)
    {
        public Pt Middle => (Autorouter.Middle(P) + Autorouter.Middle(N)) * 0.5;
        public Pt Across => Autorouter.Middle(P) - Autorouter.Middle(N);
    }

    private void PlanPairs(List<NetPlan> work)
    {
        foreach (var pair in _document.DifferentialPairs.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (work.FirstOrDefault(n => Same(n.Net, pair.PositiveNetName)) is not { Pair: null } p || work.FirstOrDefault(n => Same(n.Net, pair.NegativeNetName)) is not { Pair: null } n2
                || ReferenceEquals(p, n2)) continue;
            var layers = new List<int>();
            var sides = new List<(double, double)>();
            var least = new List<(double, double)>();
            Coord? uncoupled = null;
            foreach (var layer in p.Layers.Intersect(n2.Layers))
            {
                var i = Array.IndexOf(p.Layers, layer);
                var one = new CopperShape { Source = p, Kind = PcbScopeTest.Track, Layer = layer, Net = p.Net };
                var other = new CopperShape { Source = n2, Kind = PcbScopeTest.Track, Layer = layer, Net = n2.Net };
                var clearance = _rules.Clearance(one, other);
                if (_rules.PairGap(p.Net, layer) is { } rule)
                {
                    uncoupled ??= rule.MaxUncoupledLength;
                    sides.Add((p.Widths[i], Math.Max(rule.Gap.Preferred.ToRaw(), clearance)));
                    least.Add((p.MinWidths[i], Math.Max(rule.Gap.Min.ToRaw(), clearance)));
                }
                else if (_rules.HasPairRule(p.Net, layer)) continue;
                else
                {
                    sides.Add((p.Widths[i], clearance));
                    least.Add((p.MinWidths[i], clearance));
                }
                layers.Add(layer);
            }
            if (layers.Count == 0) continue;
            var via = new CopperShape { Source = p, Kind = PcbScopeTest.Via, Layer = layers[0], Net = p.Net };
            var via2 = new CopperShape { Source = n2, Kind = PcbScopeTest.Via, Layer = layers[0], Net = n2.Net };
            var plan = new PairPlan
            {
                Name = pair.Name, P = p, N = n2, Sides = sides.ToArray(), LeastSides = least.ToArray(), MaxUncoupled = uncoupled,
                ViasApart = Math.Max(p.ViaDiameter.ToRaw() + _rules.Clearance(via, via2), p.ViaHole.ToRaw() + HoleGap(p.Net)) + 4,
                Whole = new NetPlan
                {
                    Net = p.Net, Layers = layers.ToArray(), Widths = sides.Select(s => 2 * s.Item1 + s.Item2).ToArray(), MinWidths = least.Select(s => 2 * s.Item1 + s.Item2).ToArray(),
                    ViaDiameter = p.ViaDiameter, ViaHole = p.ViaHole,
                },
            };
            FindPorts(plan);
            if (plan.Ports.Count < 2) continue;
            (p.Pair, n2.Pair) = (plan, plan);
            _pairs.Add(plan);
        }
    }

    // Matches the pads of the two nets, nearest first, those of one part before others.
    private static void FindPorts(PairPlan pair)
    {
        static List<List<CopperShape>> Pads(NetPlan net) => net.Islands.SelectMany(i => i).Where(s => s.Source is IPcbPad)
            .GroupBy(s => s.Source, ReferenceEqualityComparer.Instance).Select(g => g.ToList()).ToList();
        var used = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var (p, n, _, _) in Pads(pair.P).SelectMany(p => Pads(pair.N).Select(n => (P: p, N: n, Apart: p[0].Component is null || !ReferenceEquals(p[0].Component, n[0].Component), Distance: Distance(Middle(p[0]), Middle(n[0])))))
                     .Where(c => c.Distance < (c.Apart ? 3 : 5) * LayoutBoard.Millimetre).OrderBy(c => c.Apart).ThenBy(c => c.Distance))
        {
            if (used.Contains(p[0].Source) || used.Contains(n[0].Source)) continue;
            used.Add(p[0].Source);
            used.Add(n[0].Source);
            pair.Ports.Add(new Port(p[0], n[0], p.Select(s => s.Layer).Intersect(n.Select(s => s.Layer)).ToArray()));
        }
    }

    private void JoinPair(PairPlan pair, float congestion)
    {
        var before = pair.P.Routes.Concat(pair.N.Routes).ToHashSet();
        List<Wiring> Added() => pair.P.Routes.Concat(pair.N.Routes).Where(r => !before.Contains(r)).ToList();
        SideBySide(pair, congestion);
        var first = Added();
        // Two that part for longer than they may are tried again with their ends nearer the pads.
        if (pair.MaxUncoupled is not { } most || Report(pair).UncoupledLength is var apart && apart <= most || !first.Any(r => r.Ends is not null)) return;
        var (open, failures, failures2) = (Pieces(), pair.P.Failures.ToList(), pair.N.Failures.ToList());
        TakeBack(first);
        _gather = 4;
        SideBySide(pair, congestion);
        _gather = 1;
        if (Report(pair).UncoupledLength < apart && Pieces() <= open) return;
        TakeBack(Added());
        foreach (var r in first) Add(r);
        FindIslands(pair.P);
        Restore(pair.P, failures);
        Restore(pair.N, failures2);

        int Pieces() => Open(pair.P).Count + Open(pair.N).Count;
        void TakeBack(List<Wiring> routes)
        {
            foreach (var r in routes) Remove(r);
            FindIslands(pair.P);
            Restore(pair.P, []);
            Restore(pair.N, []);
        }
        static void Restore(NetPlan net, List<KeyValuePair<object, RoutingFailure>> failures)
        {
            net.Failures.Clear();
            foreach (var (pad, failure) in failures) net.Failures[pad] = failure;
        }
    }

    private void SideBySide(PairPlan pair, float congestion)
    {
        static List<CopperShape>? IslandOf(NetPlan net, CopperShape pad) => net.Islands.FirstOrDefault(i => i.Any(s => ReferenceEquals(s.Source, pad.Source)));
        var ways = pair.Ports.SelectMany((a, i) => pair.Ports.Skip(i + 1).Select(b => (A: a, B: b, Distance: Distance(a.Middle, b.Middle))))
            .Where(w => w.Distance > Math.Max(2 * LayoutBoard.Millimetre, Distance(w.A.Across, default) + Distance(w.B.Across, default))).OrderBy(w => w.Distance).ToList();
        foreach (var (a, b, _) in ways)
        {
            if (ReferenceEquals(IslandOf(pair.P, a.P), IslandOf(pair.P, b.P)) || ReferenceEquals(IslandOf(pair.N, a.N), IslandOf(pair.N, b.N))) continue;
            // Where the pads cannot be led to the ends found, ends further off, or nearer, may do.
            var asked = _gather;
            foreach (var times in new[] { 1f, 0.2f, 4f })
            {
                _gather = asked * times;
                if (FindTrunk(pair, a, b, congestion) is not { } trunk) break;
                if (Attach(pair, trunk, a, b, true) || Attach(pair, trunk, a, b, false)) break;
            }
            _gather = asked;
        }
        Join(pair.P, congestion);
        Join(pair.N, congestion);

        bool Attach(PairPlan pair, (Wiring P, Wiring N) trunk, Port a, Port b, bool positiveFirst)
        {
            var before = pair.P.Routes.Concat(pair.N.Routes).ToHashSet();
            Add(trunk.P);
            Add(trunk.N);
            pair.P.Islands.Add([.. trunk.P.Shapes]);
            pair.N.Islands.Add([.. trunk.N.Shapes]);
            _partnerStays = true;
            (NetPlan Net, Wiring Trunk, CopperShape Pad, int End)[] legs = [(pair.P, trunk.P, a.P, 0), (pair.N, trunk.N, a.N, 0), (pair.P, trunk.P, b.P, 1), (pair.N, trunk.N, b.N, 1)];
            var joined = legs.OrderBy(l => ReferenceEquals(l.Net, pair.P) != positiveFirst).All(l =>
            {
                var end = l.Trunk.Ends![l.End];
                var at = l.Trunk.Shapes.Where(s => s.Kind == PcbScopeTest.Track && (Distance(s.Lines[0].A, end) < 1 || Distance(s.Lines[0].B, end) < 1)).ToList();
                return IslandOf(l.Net, l.Pad) is { } island && (island.Any(at.Contains) || Connect(l.Net, island, [at], congestion, quiet: true));
            });
            _partnerStays = false;
            if (joined) return true;
            foreach (var r in pair.P.Routes.Concat(pair.N.Routes).Where(r => !before.Contains(r)).ToList()) Remove(r);
            FindIslands(pair.P);
            return false;
        }
    }

    // Finds a way for the two side by side between two ports, with either net on the left; the cheaper is the one that need not
    // cross over at its ends.
    private (Wiring P, Wiring N)? FindTrunk(PairPlan pair, Port a, Port b, float congestion)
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
                Dictionary<int, float> Gather(Port port)
                {
                    var cells = new Dictionary<int, float>();
                    foreach (var (cell, distance) in _search.CellsWithin(port.Middle, Math.Max(GatherReach, Distance(port.Across, default) * 1.5)))
                        for (var slot = 0; slot < whole.Layers.Length; slot++)
                            cells[_search.NodeOf(slot, cell)] = GatherCost * _gather * (float)(distance / LayoutBoard.Millimetre) + (port.Layers.Contains(whole.Layers[slot]) ? 0 : 2 * (float)_options.ViaCost.ToMm());
                    return cells;
                }
                var (starts, goals) = (Gather(a), Gather(b));
                foreach (var node in goals.Keys) _search.SetGoal(_search.Split(node).Slot, _search.Split(node).Cell);
                (float Cost, List<int> Path, int Sign)? best = null;
                foreach (var sign in new[] { 1, -1 })
                {
                    // Leaving the pads behind, or making for them, with the positive net on its own side.
                    bool Fits(Port port, int node, int direction, int way)
                    {
                        var (dx, dy) = Steering.Step(direction);
                        var length = Math.Sqrt(dx * dx + dy * dy);
                        var from = _search.Centre(_search.Split(node).Cell) - port.Middle;
                        return way * (dx * from.X + dy * from.Y) >= -_pitch && sign * (dx * port.Across.Y - dy * port.Across.X) >= 0.35 * length * Distance(port.Across, default);
                    }
                    var end = _search.Run(starts.Select(s => (s.Key, s.Value)), 2 * (float)_options.ViaCost.ToMm(), InPadCost, congestion, Across(), Along(), _ct,
                        new Steering { GoalCost = goals, TurnSteps = (int)Math.Ceiling(1.5 * widths.Max() / _pitch), Leaves = (node, d) => Fits(a, node, d, 1), Arrives = (node, d) => Fits(b, node, d, -1) });
                    if (end >= 0 && _search.CostOf(end) + goals[end] is var cost && (best is null || cost < best.Value.Cost)) best = (cost, _search.PathTo(end), sign);
                }
                if (best is not { } found) continue;
                if (Split(pair, found.Path, sides, found.Sign) is { } trunk) return trunk;
            }
        return null;
    }

    // The two tracks, and vias, of a way found for both.
    private (Wiring P, Wiring N)? Split(PairPlan pair, List<int> path, (double Width, double Gap)[] sides, int sign)
    {
        var runs = new List<(int Slot, List<Pt> Points)>();
        foreach (var node in path)
        {
            var (slot, cell) = _search.Split(node);
            if (runs.Count == 0 || runs[^1].Slot != slot) runs.Add((slot, []));
            runs[^1].Points.Add(_search.Centre(cell));
        }
        for (var i = 0; i < runs.Count; i++) runs[i] = (runs[i].Slot, Tidy(runs[i].Points));
        if (runs.Any(r => r.Points.Count < 2)) return null;

        Wiring? Side(NetPlan net, int side)
        {
            var lines = new List<List<Pt>>();
            var vias = new List<RoutedVia>();
            foreach (var (slot, points) in runs)
            {
                if (Beside(points, side * (sides[slot].Width + sides[slot].Gap) / 2) is not { } line) return null;
                lines.Add(line);
            }
            for (var i = 0; i + 1 < runs.Count; i++)
            {
                Pt into = Unit(runs[i].Points[^1] - runs[i].Points[^2]), away = Unit(runs[i + 1].Points[1] - runs[i + 1].Points[0]), along = Unit(into + away);
                var at = runs[i].Points[^1] + new Pt(-along.Y, along.X) * (side * pair.ViasApart / 2);
                double Back(int slot) => Distance(into, away) < 1e-6 ? Math.Abs(pair.ViasApart - sides[slot].Width - sides[slot].Gap) / 2 : pair.ViasApart / 2;
                lines[i] = [.. Cut(lines[i], Back(runs[i].Slot)), at];
                var next = Cut(Enumerable.Reverse(lines[i + 1]).ToList(), Back(runs[i + 1].Slot));
                next.Reverse();
                lines[i + 1] = [at, .. next];
                vias.Add(new RoutedVia(net.Net, at.ToCoordPoint(), net.ViaDiameter, net.ViaHole, _board.Copper[0].Id, _board.Copper[^1].Id));
            }
            var route = new Wiring { Net = net, Vias = vias, Ends = [lines[0][0], lines[^1][^1]] };
            for (var i = 0; i < runs.Count; i++) route.Runs.Add((pair.Whole.Layers[runs[i].Slot], Tidy(lines[i]), sides[runs[i].Slot].Width));
            Shape(route);
            return route;
        }
        if (Side(pair.P, sign) is not { } p || Side(pair.N, -sign) is not { } n || Obstructed(p) || Obstructed(n)) return null;
        foreach (var s in p.Shapes)
            foreach (var t in n.Shapes)
                if (s.Layer == t.Layer && _rules.Clearance(s, t) is var gap && CopperShape.Gap(s, t, gap).Gap < gap - 2) return null;
        return (p, n);
    }

    private static Pt Unit(Pt v) => Distance(v, default) is var l && l > 0 ? v * (1 / l) : v;

    // Takes a length off the end of a line.
    private static List<Pt> Cut(List<Pt> points, double length)
    {
        var left = points.ToList();
        while (left.Count > 1)
        {
            var last = Distance(left[^1], left[^2]);
            if (last > length + 1)
            {
                left[^1] = left[^1] + Unit(left[^2] - left[^1]) * length;
                return left;
            }
            length -= last;
            left.RemoveAt(left.Count - 1);
        }
        return left;
    }

    // The line at a distance to the left of another, its corners where the shifted pieces meet.
    private static List<Pt>? Beside(List<Pt> points, double distance)
    {
        var pieces = points.Zip(points.Skip(1)).Select(s => (Way: Unit(s.Second - s.First), s.First, s.Second))
            .Select(s => (s.Way, From: s.First + new Pt(-s.Way.Y, s.Way.X) * distance, To: s.Second + new Pt(-s.Way.Y, s.Way.X) * distance)).ToList();
        while (true)
        {
            var line = new List<Pt> { pieces[0].From };
            for (var i = 1; i < pieces.Count; i++)
            {
                var (u, v) = (pieces[i - 1].Way, pieces[i].Way);
                var turn = u.X * v.Y - u.Y * v.X;
                if (Math.Abs(turn) < 1e-9) return null;
                var d = pieces[i].From - pieces[i - 1].From;
                line.Add(pieces[i - 1].From + u * ((d.X * v.Y - d.Y * v.X) / turn));
            }
            line.Add(pieces[^1].To);
            // A piece the turns at its ends leave nothing of goes, and its neighbours meet instead.
            var gone = Enumerable.Range(0, pieces.Count).FirstOrDefault(i => (line[i + 1].X - line[i].X) * pieces[i].Way.X + (line[i + 1].Y - line[i].Y) * pieces[i].Way.Y < -1, -1);
            if (gone < 0) return line;
            pieces.RemoveAt(gone);
            if (pieces.Count == 0) return null;
        }
    }

    private static RoutedPair Report(PairPlan pair)
    {
        static Coord Length(IEnumerable<Wiring> routes) => Coord.FromRaw((int)routes.Sum(r => r.Runs.Sum(run => run.Points.Zip(run.Points.Skip(1)).Sum(s => Distance(s.First, s.Second)))));
        return new RoutedPair(pair.Name, Length(pair.P.Routes), Length(pair.N.Routes), Length(pair.P.Routes.Where(r => r.Ends is not null)), pair.MaxUncoupled);
    }
}
