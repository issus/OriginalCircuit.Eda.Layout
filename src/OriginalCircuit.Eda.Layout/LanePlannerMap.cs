using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// The way of all lanes together: along the eight directions, with as few bends as it takes.
internal sealed partial class LanePlanner
{
    private const double OffPath = 5;                     // how many times as dear it is away from a path that was given
    private const double BlockedCost = 20;                // in millimetres, for each lane that has something in its way at an end
    private const double Sideways = 4 * Mm;               // how far beside the middle of an end the lanes may come in

    private readonly Dictionary<int, float[]> _maps = []; // for each layer how far each place is from what a track has to keep clear of
    private double _grid;
    private Pt _corner;
    private int _columns, _rows;

    // The way with where it comes in beside the middle of the two ends, and what a lane costs more, in millimetres, for being off a given path.
    private (List<Pt> Points, double OffA, double OffB, double OffPath)? FindWay(Frame a, Frame b, double outA, double outB, List<Group> groups, double spare, double limit)
    {
        Measure();
        var maps = groups.Select(g => MapOf(g.Layer, g.Lines[0].Net)).ToList();
        var widest = groups.Max(g => g.Lanes[^1] - g.Lanes[0]);
        var fans = new Dictionary<(bool, long), double>();
        // How far the lanes take to come together, when their middle is so far across.
        double FanLength(bool isStart, double off)
        {
            var key = (isStart, (long)Math.Round(off / 100));
            if (fans.TryGetValue(key, out var known)) return known;
            return fans[key] = groups.Max(g =>
            {
                Fan(isStart ? g.FromA : g.FromB, g.Lanes.Select(v => v + off).ToArray(), g.Mates, out var length);
                return length;
            });
        }
        double Middle(bool isStart)
        {
            var off = groups.SelectMany(g => (isStart ? g.FromA : g.FromB).Zip(g.Lanes, (u, v) => u - v)).ToList();
            return (off.Min() + off.Max()) / 2;
        }
        var (middleA, middleB) = (Middle(true), Middle(false));

        // A path that was given leads on from its places to the two ends.
        var path = _options.Path.Select(Pt.Of).ToList();
        if (path.Count > 0)
        {
            if (Distance(a.Centre, path[^1]) + Distance(b.Centre, path[0]) < Distance(a.Centre, path[0]) + Distance(b.Centre, path[^1])) path.Reverse();
            path = [a.Centre, .. path, b.Centre];
        }
        // The dearer, the farther the middle is from it, up to where the lanes would be beside it altogether.
        var reach = Math.Max(_options.Corridor?.ToRaw() ?? 0, widest) / 2 + 0.5 * Mm;
        double Dear(Pt p)
        {
            if (path.Count == 0) return 1;
            var off = double.PositiveInfinity;
            for (var i = 1; i < path.Count; i++)
            {
                // Between it and the pads they may go as they like.
                var free = i == 1 || i == path.Count - 1 ? 0.35 * Distance(path[i - 1], path[i]) : 0.3 * Mm;
                off = Math.Min(off, Distance(CopperShape.Closest(p, path[i - 1], path[i]), p) - free);
            }
            return 1 + (OffPath - 1) * Math.Clamp(off / reach, 0, 1);
        }

        var known = new byte[_columns * _rows * 8];      // 1 where the lanes have room, 2 where not
        Pt Place(int cell) => _corner + new Pt(cell % _columns * _grid, cell / _columns * _grid);
        bool HasRoom(int group, Pt at)
        {
            double x = (at.X - _corner.X) / _grid, y = (at.Y - _corner.Y) / _grid;
            if (!(x >= 0 && y >= 0 && x < _columns - 1 && y < _rows - 1)) return false;
            // Between the four places around it.
            var (cell, map) = ((int)y * _columns + (int)x, maps[group]);
            var (u, v) = (x - (int)x, y - (int)y);
            return (map[cell] * (1 - u) + map[cell + 1] * u) * (1 - v) + (map[cell + _columns] * (1 - u) + map[cell + _columns + 1] * u) * v >= groups[group].Half + spare * _grid;
        }
        bool IsFree(int cell, int way)
        {
            ref var k = ref known[cell * 8 + way];
            if (k != 0) return k == 1;
            var (at, across) = (Place(cell), Unit(way + 2));
            k = 2;
            for (var i = 0; i < groups.Count; i++)
                foreach (var v in groups[i].Lanes)
                    if (!HasRoom(i, at + across * v)) return false;
            k = 1;
            return true;
        }
        // The lanes on the outside of a bend run on past it before they turn.
        bool CanBend(int cell, int way, int turned)
        {
            var at = Place(cell);
            Pt before = Unit(way + 2), after = Unit(turned + 2), corner = (before + after) * (1 / (1 + Dot(before, after)));
            var outside = ((turned - way) & 7) == 1 ? -1 : 1;
            for (var i = 0; i < groups.Count; i++)
                foreach (var v in groups[i].Lanes)
                    if (v * outside > 0 && !(HasRoom(i, at + corner * v) && HasRoom(i, at + (corner + before) * (v / 2)) && HasRoom(i, at + (corner + after) * (v / 2)))) return false;
            return true;
        }
        // How many lanes would run into something where they come together.
        var blocked = new Dictionary<(bool, long), int>();
        int Blocked(bool isStart, double off)
        {
            var key = (isStart, (long)Math.Round(off / 100));
            if (blocked.TryGetValue(key, out var count)) return count;
            var (frame, from) = isStart ? (a, outA) : (b, outB);
            for (var i = 0; i < groups.Count; i++)
                foreach (var path in Fan(isStart ? groups[i].FromA : groups[i].FromB, groups[i].Lanes.Select(v => v + off).ToArray(), groups[i].Mates, out _))
                    // The first piece is among the pads, where the map is too coarse; it has been looked at.
                    if (path.Zip(path.Skip(1)).Any(s => Distance(s.First, s.Second) is var length && Enumerable.Range(0, (int)(length / _grid) + 1).Select(k => Pt.Lerp(s.First, s.Second, length < 1 ? 0 : k * _grid / length))
                        .Any(p => p.X > 0.3 * Mm && !HasRoom(i, frame.World(new Pt(p.X + from, p.Y)))))) count++;
            return blocked[key] = count;
        }
        int? CellAt(Pt p)
        {
            int x = (int)Math.Round((p.X - _corner.X) / _grid), y = (int)Math.Round((p.Y - _corner.Y) / _grid);
            return x < 0 || y < 0 || x >= _columns || y >= _rows ? null : y * _columns + x;
        }
        static (int X, int Y) Step(int way) => (Math.Sign(Math.Round(Unit(way).X, 3)), Math.Sign(Math.Round(Unit(way).Y, 3)));
        double StepLength(int way) => (way & 1) == 0 ? _grid : _grid * Math.Sqrt(2);
        int? Next(int cell, int way, int steps)
        {
            var (dx, dy) = Step(way);
            int x = cell % _columns, y = cell / _columns;
            for (var i = 1; i <= steps; i++)
            {
                if (x + dx * i < 0 || y + dy * i < 0 || x + dx * i >= _columns || y + dy * i >= _rows || !IsFree((y + dy * i) * _columns + x + dx * i, way)) return null;
            }
            return (y + dy * steps) * _columns + x + dx * steps;
        }

        var home = (b.Way + 4) & 7;
        var costs = new float[known.Length];
        Array.Fill(costs, float.PositiveInfinity);
        var from = new int[known.Length];
        var begun = new Dictionary<int, (Pt At, double Off)>();
        var closed = new bool[known.Length];
        var queue = new PriorityQueue<int, double>();
        // The least it can still cost: the eight directions' shortest way there, and the bends to come in as the pads want it.
        double Ahead(int cell, int way)
        {
            var p = b.Of(Place(cell));
            double x = Math.Abs(p.X - outB) / Mm, y = Math.Abs(p.Y - middleB) / Mm, shortest = Math.Max(x, y) + (Math.Sqrt(2) - 1) * Math.Min(x, y);
            var turns = Math.Abs(((way - home) & 7) is > 4 and var t ? t - 8 : (way - home) & 7);
            return turns > 0 ? shortest + BendCost * turns : Math.Min(x + y, shortest + 2 * BendCost);
        }
        for (var k = -16; k <= 16; k++)
        {
            var off = middleA + k * Sideways / 16;
            if (CellAt(a.World(new Pt(outA + FanLength(true, off) + _grid, off))) is not { } first) continue;
            // The way lies on the grid, so that it is where the map was looked at.
            off = a.Of(Place(first)).Y;
            var fan = FanLength(true, off);
            if (a.Of(Place(first)).X < outA + fan) continue;
            // Straight on for so long that the inner lanes can bend.
            var steps = (int)Math.Ceiling(0.21 * widest / StepLength(a.Way)) + 1;
            if (!IsFree(first, a.Way) || Next(first, a.Way, steps) is not { } cell) continue;
            var (node, cost) = (cell * 8 + a.Way, (fan + Math.Abs(off - middleA)) / Mm + steps * StepLength(a.Way) / Mm + BlockedCost * Blocked(true, off));
            if (costs[node] <= cost) continue;
            (costs[node], begun[node]) = ((float)cost, (Place(cell), off));
            queue.Enqueue(node, cost + Ahead(cell, a.Way));
        }

        var (arrived, least) = (-1, double.PositiveInfinity);
        while (queue.TryDequeue(out var node, out var priority) && priority < least && priority < limit)
        {
            if (closed[node]) continue;
            closed[node] = true;
            int cell = node / 8, way = node % 8;
            double cost = costs[node];
            if (way == home)
            {
                var p = b.Of(Place(cell));
                if (Math.Abs(p.Y - middleB) <= Sideways && outB + FanLength(false, p.Y) is var needed && p.X >= needed - _grid && p.X <= needed + 1.5 * StepLength(way) && cost + (needed - outB + Math.Abs(p.Y - middleB)) / Mm + BlockedCost * Blocked(false, p.Y) is var total && total < least)
                    (arrived, least) = (node, total);
            }
            void Reach(int next, int nextWay, double add)
            {
                var (n, c) = (next * 8 + nextWay, cost + add * Dear(Place(next)));
                if (closed[n] || costs[n] <= (float)c) return;
                (costs[n], from[n]) = ((float)c, node);
                begun.Remove(n);
                queue.Enqueue(n, c + Ahead(next, nextWay));
            }
            if (Next(cell, way, 1) is { } on) Reach(on, way, StepLength(way) / Mm);
            // After a bend straight on for long enough that the inner lanes can bend again.
            foreach (var turned in new[] { (way + 1) & 7, (way + 7) & 7 })
                if ((int)Math.Ceiling(0.42 * widest / StepLength(turned)) + 1 is var steps && CanBend(cell, way, turned) && Next(cell, turned, steps) is { } beyond) Reach(beyond, turned, steps * StepLength(turned) / Mm + BendCost);
        }
        if (arrived < 0) return null;

        // Back along it, from where it really starts: the grid only told where there is room.
        var nodes = new List<int> { arrived };
        while (!begun.ContainsKey(nodes[^1])) nodes.Add(from[nodes[^1]]);
        nodes.Reverse();
        var (start, offA) = begun[nodes[0]];
        var pieces = new List<(int Way, double Length)> { (a.Way, a.Of(start).X - outA - FanLength(true, offA)) };
        start = a.World(new Pt(outA + FanLength(true, offA), offA));
        foreach (var (p, q) in nodes.Zip(nodes.Skip(1)))
        {
            var length = Distance(Place(p / 8), Place(q / 8));
            if (pieces[^1].Way == q % 8) pieces[^1] = (q % 8, pieces[^1].Length + length);
            else pieces.Add((q % 8, length));
        }
        var end = b.Of(pieces.Aggregate(start, (p, s) => p + Unit(s.Way) * s.Length));
        pieces[^1] = (pieces[^1].Way, pieces[^1].Length + end.X - outB - FanLength(false, end.Y));
        if (pieces[^1].Length <= 0) return null;
        var points = new List<Pt> { start };
        foreach (var (way, length) in pieces.Where(s => s.Length > 1)) points.Add(points[^1] + Unit(way) * length);
        if (points.Count < 2) return null;
        var strayed = points.Zip(points.Skip(1)).Sum(s => Distance(s.First, s.Second) is var length && (int)Math.Ceiling(length / Mm) is var n ? Enumerable.Range(0, n).Sum(k => Dear(Pt.Lerp(s.First, s.Second, (k + 0.5) / n)) - 1) * length / n / Mm : 0);
        return (points, offA, end.Y, strayed);
    }

    private void Measure()
    {
        if (_columns > 0) return;
        double minX, minY, maxX, maxY;
        if (_board.Edge is { } edge) (minX, minY, maxX, maxY) = (edge.Outer.Min(p => p.X), edge.Outer.Min(p => p.Y), edge.Outer.Max(p => p.X), edge.Outer.Max(p => p.Y));
        else (minX, minY, maxX, maxY) = (_board.Shapes.Min(s => s.MinX) - 5 * Mm, _board.Shapes.Min(s => s.MinY) - 5 * Mm, _board.Shapes.Max(s => s.MaxX) + 5 * Mm, _board.Shapes.Max(s => s.MaxY) + 5 * Mm);
        _grid = Math.Max(0.2 * Mm, Math.Sqrt((maxX - minX) * (maxY - minY) / 500_000));
        _corner = new Pt(minX, minY);
        (_columns, _rows) = ((int)Math.Ceiling((maxX - minX) / _grid) + 1, (int)Math.Ceiling((maxY - minY) / _grid) + 1);
    }

    private float[] MapOf(int layer, string net)
    {
        if (_maps.TryGetValue(layer, out var known)) return known;
        var taken = new bool[_columns * _rows];
        void Spot(Pt p, double radius)
        {
            var r = Math.Max(radius, _grid * 0.75);
            int x0 = Math.Max(0, (int)Math.Ceiling((p.X - r - _corner.X) / _grid)), x1 = Math.Min(_columns - 1, (int)Math.Floor((p.X + r - _corner.X) / _grid));
            int y0 = Math.Max(0, (int)Math.Ceiling((p.Y - r - _corner.Y) / _grid)), y1 = Math.Min(_rows - 1, (int)Math.Floor((p.Y + r - _corner.Y) / _grid));
            for (var y = y0; y <= y1; y++)
                for (var x = x0; x <= x1; x++)
                    if (Distance(_corner + new Pt(x * _grid, y * _grid), p) <= r) taken[y * _columns + x] = true;
        }
        void Stroke(Pt a, Pt b, double radius)
        {
            var steps = (int)Math.Ceiling(Distance(a, b) / (_grid / 2));
            for (var i = 0; i <= steps; i++) Spot(steps == 0 ? a : Pt.Lerp(a, b, (double)i / steps), radius);
        }
        void Fill(CopperArea area, double around, bool value = true)
        {
            foreach (var (y, x0, x1) in area.Rows(_corner.Y, _grid, _rows))
                for (var x = Math.Max(0, (int)Math.Ceiling((x0 - _corner.X) / _grid)); x <= Math.Min(_columns - 1, (int)Math.Floor((x1 - _corner.X) / _grid)); x++) taken[y * _columns + x] = value;
            if (value) foreach (var (a, b) in area.Edges) Stroke(a, b, around);
        }

        if (_board.Edge is { } edge)
        {
            var apart = _rules.EdgeClearance(net, layer, PcbScopeTest.Track) ?? 0;
            Array.Fill(taken, true);
            Fill(edge, 0, false);
            foreach (var (a, b) in edge.Edges) Stroke(a, b, apart);
            foreach (var hole in _board.Cutouts) Fill(hole, apart);
        }
        foreach (var (_, area) in _board.Keepouts.Where(k => k.Keepout.BlocksTracks && k.Keepout.Layers.Contains(layer))) Fill(area, 0);
        foreach (var area in _options.Areas.Where(x => x.Closes(net, layer))) Fill(AreaOf(area), 0);
        var track = Look(net, layer);
        foreach (var s in _board.Shapes.Concat(_laid).Where(s => s.Layer == layer && s.Zone is null))
        {
            var apart = s.Radius + _rules.Clearance(track, s);
            foreach (var (a, b) in s.Lines) Stroke(a, b, apart);
            foreach (var area in s.Areas) Fill(area, apart);
        }
        return _maps[layer] = Distances(taken);
    }

    // For each place how far the nearest one taken is: first along the rows, then down the columns.
    private float[] Distances(bool[] taken)
    {
        const float Far = 1e12f;
        var squares = new float[taken.Length];
        var size = Math.Max(_columns, _rows);
        var (line, result, at, border) = (new float[size], new float[size], new int[size], new float[size + 1]);
        for (var i = 0; i < taken.Length; i++) squares[i] = taken[i] ? 0 : Far;
        void Pass(int first, int stride, int count)
        {
            for (var i = 0; i < count; i++) line[i] = squares[first + i * stride];
            var k = 0;
            (at[0], border[0], border[1]) = (0, float.NegativeInfinity, float.PositiveInfinity);
            for (var q = 1; q < count; q++)
            {
                float s;
                while (true)
                {
                    var p = at[k];
                    s = (line[q] + (float)q * q - (line[p] + (float)p * p)) / (2f * (q - p));
                    if (s > border[k] || k == 0) break;
                    k--;
                }
                if (s <= border[k]) (at[k], border[k + 1]) = (q, float.PositiveInfinity);
                else
                {
                    k++;
                    (at[k], border[k], border[k + 1]) = (q, s, float.PositiveInfinity);
                }
            }
            k = 0;
            for (var q = 0; q < count; q++)
            {
                while (border[k + 1] < q) k++;
                result[q] = (float)(q - at[k]) * (q - at[k]) + line[at[k]];
            }
            for (var i = 0; i < count; i++) squares[first + i * stride] = result[i];
        }
        for (var x = 0; x < _columns; x++) Pass(x, _columns, _rows);
        for (var y = 0; y < _rows; y++) Pass(y * _columns, 1, _columns);
        for (var i = 0; i < squares.Length; i++) squares[i] = (float)(Math.Sqrt(squares[i]) * _grid);
        return squares;
    }
}
