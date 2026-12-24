namespace OriginalCircuit.Eda.Layout;

// A cheapest-path search over a window of the routing grid. A track runs from a cell's centre to one of its eight
// neighbours'; whether each such step comes too near something is worked out exactly, so a cell a track can pass one way
// and not another is no obstacle. "Hard" is what may never be crossed, "soft" what other new tracks take up for now.
internal sealed class Steering
{
    public required Func<int, int, float> Leaves { get; init; }    // what it costs on top to leave a start in a direction; infinity where it may not
    public required Func<int, int, float> Arrives { get; init; }   // the same for reaching a goal in one
    public required int TurnSteps { get; init; }   // within how many steps a way may turn by no more than a right angle
    public required int ViaSteps { get; init; }    // how many steps it goes straight on before and after a via
    public required float BendCost { get; init; }  // what each eighth of a turn costs: a pair is not pulled taut afterwards
    public static (int X, int Y) Step(int direction) => GridSearch.StepOf(direction);
}

internal sealed class GridSearch(double pitch, Pt origin, int gridWidth, int gridHeight)
{
    public const byte Hard = 1, Soft = 2, Goal = 4, InPad = 8;
    private static readonly int[] Dx = [1, 1, 0, -1, -1, -1, 0, 1], Dy = [0, 1, 1, 1, 0, -1, -1, -1];

    internal static (int X, int Y) StepOf(int direction) => (Dx[direction], Dy[direction]);

    private byte[] _hard = [], _soft = [], _tight = [], _goal = [], _via = [], _done = [], _from = [];
    private float[] _g = [];
    private readonly PriorityQueue<int, float> _open = new();
    private float[][] _history = [];
    private float[] _narrow = [];       // how much dearer a step is where only a narrower track than wanted has room, for each layer; empty when all is wide enough
    private float[]?[] _tolls = [];     // how much dearer than usual a place is, for each layer; null where nowhere is
    private int _cells;

    public int X0 { get; private set; }
    public int Y0 { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int[] Layers { get; private set; } = [];
    public int Explored { get; private set; }
    private bool _ran;                             // whether there has been a search in this window
    public bool LeftWindow { get; private set; }   // whether the last search wanted to go on past the window's edge

    public void Begin(int x0, int y0, int x1, int y1, int[] layers, float[][] history, float[]?[] tolls, float[]? narrow = null)
    {
        _narrow = narrow ?? [];
        (_ran, Explored, LeftWindow) = (false, 0, false);
        (X0, Y0) = (Math.Clamp(x0, 0, gridWidth - 1), Math.Clamp(y0, 0, gridHeight - 1));
        (Width, Height) = (Math.Clamp(x1, 0, gridWidth - 1) - X0 + 1, Math.Clamp(y1, 0, gridHeight - 1) - Y0 + 1);
        Layers = layers;
        _history = history;
        _tolls = tolls;
        _cells = Width * Height;
        var nodes = _cells * layers.Length;
        Clear(ref _hard, nodes);
        Clear(ref _soft, nodes);
        Clear(ref _goal, nodes);
        if (_narrow.Length > 0) Clear(ref _tight, nodes);
        Clear(ref _via, _cells);
        static void Clear(ref byte[] a, int n)
        {
            if (a.Length < n) a = new byte[n + n / 4];
            else Array.Clear(a, 0, n);
        }
    }

    public int Cells => _cells;
    public int NodeOf(int slot, int cell) => slot * _cells + cell;
    public (int Slot, int Cell) Split(int node) => (node / _cells, node % _cells);
    public bool IsViaEnd(int node) => node >= _cells * Layers.Length;
    public Pt Centre(int cell) => new(origin.X + (X0 + cell % Width) * pitch, origin.Y + (Y0 + cell / Width) * pitch);
    public (double MinX, double MinY, double MaxX, double MaxY) Bounds =>
        (origin.X + X0 * pitch, origin.Y + Y0 * pitch, origin.X + (X0 + Width - 1) * pitch, origin.Y + (Y0 + Height - 1) * pitch);

    private void BlockCell(byte[] map, int slot, int x, int y)
    {
        var i = slot * _cells + y * Width + x;
        map[i] = 15;
        if (x > 0) map[i - 1] |= 1;
        if (y > 0)
        {
            map[i - Width] |= 4;
            if (x > 0) map[i - Width - 1] |= 2;
            if (x < Width - 1) map[i - Width + 1] |= 8;
        }
    }

    // Closes the steps that come nearer a line than a distance.
    public void BlockLine(bool soft, int slot, Pt a, Pt b, double distance) => BlockLine(soft ? _soft : _hard, slot, a, b, distance);

    // Marks the steps that come nearer a line than a distance as places for a narrower track only.
    public void NarrowLine(int slot, Pt a, Pt b, double distance) => BlockLine(_tight, slot, a, b, distance);

    public void NarrowArea(int slot, CopperArea area, double distance) => BlockArea(_tight, slot, area, distance);

    private void BlockLine(byte[] map, int slot, Pt a, Pt b, double distance)
    {
        var reach = distance + pitch * 1.4143;
        foreach (var (x, y, d) in Around(a, b, reach))
        {
            if (d < distance)
            {
                BlockCell(map, slot, x, y);
                continue;
            }
            var i = slot * _cells + y * Width + x;
            var p = new Pt(origin.X + (X0 + x) * pitch, origin.Y + (Y0 + y) * pitch);
            for (var k = 0; k < 4; k++)
                if ((map[i] & (1 << k)) == 0 && CopperShape.SegmentDistance(p, new Pt(p.X + Dx[k] * pitch, p.Y + Dy[k] * pitch), a, b).D < distance)
                    map[i] |= (byte)(1 << k);
        }
    }

    public void BlockArea(bool soft, int slot, CopperArea area, double distance) => BlockArea(soft ? _soft : _hard, slot, area, distance);

    private void BlockArea(byte[] map, int slot, CopperArea area, double distance)
    {
        foreach (var cell in Inside(area)) BlockCell(map, slot, cell % Width, cell / Width);
        foreach (var (a, b) in EdgesInWindow(area, distance + pitch * 1.5)) BlockLine(map, slot, a, b, distance);
    }

    public void BlockOutside(CopperArea area)
    {
        var inside = new bool[_cells];
        foreach (var cell in Inside(area)) inside[cell] = true;
        for (var cell = 0; cell < _cells; cell++)
        {
            if (inside[cell]) continue;
            _via[cell] |= Hard;
            for (var slot = 0; slot < Layers.Length; slot++) BlockCell(_hard, slot, cell % Width, cell / Width);
        }
    }

    public IEnumerable<(Pt A, Pt B)> EdgesInWindow(CopperArea area, double reach)
    {
        var (x0, y0, x1, y1) = Bounds;
        return area.EdgesNear(x0 - reach, y0 - reach, x1 + reach, y1 + reach);
    }

    // Marks the cells where a via would come nearer a shape's lines and areas than a distance.
    public void MarkVia(byte mark, IEnumerable<(Pt A, Pt B)> lines, IEnumerable<CopperArea> areas, double distance)
    {
        foreach (var (a, b) in lines)
            foreach (var (x, y, d) in Around(a, b, distance))
                if (d < distance) _via[y * Width + x] |= mark;
        foreach (var area in areas)
        {
            foreach (var cell in Inside(area)) _via[cell] |= mark;
            foreach (var (a, b) in EdgesInWindow(area, distance))
                foreach (var (x, y, d) in Around(a, b, distance))
                    if (d < distance) _via[y * Width + x] |= mark;
        }
    }

    // The cells whose centres are on a shape's copper.
    public List<int> CellsOn(CopperShape s)
    {
        var cells = new HashSet<int>();
        foreach (var (a, b) in s.Lines)
            foreach (var (x, y, d) in Around(a, b, s.Radius + 1))
                if (d <= s.Radius + 1) cells.Add(y * Width + x);
        foreach (var area in s.Areas)
        {
            cells.UnionWith(Inside(area));
            if (s.Radius > 0)
                foreach (var (a, b) in EdgesInWindow(area, s.Radius))
                    foreach (var (x, y, d) in Around(a, b, s.Radius))
                        if (d <= s.Radius) cells.Add(y * Width + x);
        }
        return cells.Order().ToList();
    }

    // The cells within a distance of a point.
    public IEnumerable<(int Cell, double Distance)> CellsWithin(Pt p, double distance) => Around(p, p, distance).Select(c => (c.Y * Width + c.X, c.D));

    // The cells round a point.
    public IEnumerable<int> CellsNear(Pt p)
    {
        int x = (int)Math.Floor((p.X - origin.X) / pitch) - X0, y = (int)Math.Floor((p.Y - origin.Y) / pitch) - Y0;
        for (var dy = 0; dy <= 1; dy++)
            for (var dx = 0; dx <= 1; dx++)
                if (x + dx >= 0 && x + dx < Width && y + dy >= 0 && y + dy < Height) yield return (y + dy) * Width + x + dx;
    }

    public void SetGoal(int slot, int cell) => _goal[NodeOf(slot, cell)] = 1;

    private IEnumerable<(int X, int Y, double D)> Around(Pt a, Pt b, double reach)
    {
        var y0 = Math.Max(0, (int)Math.Ceiling((Math.Min(a.Y, b.Y) - reach - origin.Y) / pitch) - Y0);
        var y1 = Math.Min(Height - 1, (int)Math.Floor((Math.Max(a.Y, b.Y) + reach - origin.Y) / pitch) - Y0);
        double dx = b.X - a.X, dy = b.Y - a.Y, l = dx * dx + dy * dy;
        for (var y = y0; y <= y1; y++)
        {
            var py = origin.Y + (Y0 + y) * pitch;
            double t0 = 0, t1 = 1;   // the part of the line this row can be near
            if (Math.Abs(dy) > 1)
            {
                t0 = (py - reach - a.Y) / dy;
                t1 = (py + reach - a.Y) / dy;
                if (t0 > t1) (t0, t1) = (t1, t0);
                (t0, t1) = (Math.Max(t0, 0), Math.Min(t1, 1));
                if (t0 > t1) continue;
            }
            double xa = a.X + dx * t0, xb = a.X + dx * t1;
            var x0 = Math.Max(0, (int)Math.Ceiling((Math.Min(xa, xb) - reach - origin.X) / pitch) - X0);
            var x1 = Math.Min(Width - 1, (int)Math.Floor((Math.Max(xa, xb) + reach - origin.X) / pitch) - X0);
            for (var x = x0; x <= x1; x++)
            {
                var px = origin.X + (X0 + x) * pitch;
                var t = l == 0 ? 0 : Math.Clamp(((px - a.X) * dx + (py - a.Y) * dy) / l, 0, 1);
                double ex = px - a.X - dx * t, ey = py - a.Y - dy * t;
                var d = Math.Sqrt(ex * ex + ey * ey);
                if (d <= reach) yield return (x, y, d);
            }
        }
    }

    private IEnumerable<int> Inside(CopperArea area)
    {
        foreach (var (y, from, to) in area.Rows(origin.Y + Y0 * pitch, pitch, Height))
        {
            var x0 = Math.Max(0, (int)Math.Ceiling((from - origin.X) / pitch) - X0);
            var x1 = Math.Min(Width - 1, (int)Math.Floor((to - origin.X) / pitch) - X0);
            for (var x = x0; x <= x1; x++) yield return y * Width + x;
        }
    }

    // Finds the cheapest way from the starts to a goal, or -1. A node past the last layer's is a via that ends the way, on a
    // plane or zone. Lengths and costs are in millimetres; congestion is what a millimetre over a soft obstacle costs extra.
    public int Run(IEnumerable<(int Node, float Cost)> starts, float viaCost, float inPadCost, float congestion, float[] across, float[] along, float[] askew, CancellationToken ct, Steering? steer = null)
    {
        var layers = Layers.Length;
        var nodes = _cells * layers;
        var total = nodes + _cells + 1;   // the last is where steered ways end
        var (finish, arrived) = (total - 1, -1);
        _ran = true;
        if (_g.Length < total)
        {
            _g = new float[total + total / 4];
            _done = new byte[_g.Length];
            _from = new byte[_g.Length];
        }
        Array.Fill(_g, float.MaxValue, 0, total);
        Array.Clear(_done, 0, total);
        _open.Clear();
        Explored = 0;
        LeftWindow = false;

        // How far any goal is at least: the way to the box round them all.
        int gx0 = int.MaxValue, gy0 = int.MaxValue, gx1 = -1, gy1 = -1;
        void Reach(int cell)
        {
            int x = cell % Width, y = cell / Width;
            (gx0, gy0, gx1, gy1) = (Math.Min(gx0, x), Math.Min(gy0, y), Math.Max(gx1, x), Math.Max(gy1, y));
        }
        for (var i = 0; i < nodes; i++) if (_goal[i] != 0) Reach(i % _cells);
        for (var i = 0; i < _cells; i++) if ((_via[i] & (Goal | Hard)) == Goal) Reach(i);
        if (gx1 < 0)
        {
            LeftWindow = true;   // there may be one farther off
            return -1;
        }
        var step = (float)(pitch / LayoutBoard.Millimetre);
        float Ahead(int x, int y)
        {
            int dx = x < gx0 ? gx0 - x : x > gx1 ? x - gx1 : 0, dy = y < gy0 ? gy0 - y : y > gy1 ? y - gy1 : 0;
            return step * (Math.Max(dx, dy) + 0.41421f * Math.Min(dx, dy));
        }

        foreach (var (node, cost) in starts)
        {
            if (cost >= _g[node]) continue;
            _g[node] = cost;
            _from[node] = 255;
            var c = node % _cells;
            _open.Enqueue(node, cost + Ahead(c % Width, c / Width));
        }
        var historyWidth = (gridWidth + 1) / 2;
        while (_open.TryDequeue(out var node, out _))
        {
            if (_done[node] != 0) continue;
            _done[node] = 1;
            if (node == finish) return arrived;
            if (node >= nodes || _goal[node] != 0 && steer is null) return node;
            if ((++Explored & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            var slot = node / _cells;
            var cell = node - slot * _cells;
            int x = cell % Width, y = cell / Width;
            var g = _g[node];
            var from = _from[node];
            if (steer is not null && _goal[node] != 0 && from < 8 && !IsNearVia(node, steer.ViaSteps, from) && !BendsBefore(node, steer.TurnSteps) && g + steer.Arrives(node, from) is var sum && sum < _g[finish])
            {
                (_g[finish], arrived) = (sum, node);
                _open.Enqueue(finish, sum);
            }
            // Two tracks side by side cannot turn back at a via either.
            var before = steer is not null && from is >= 16 and < 255 ? _from[(from - 16) * _cells + cell] : from;
            var history = _history[slot];
            var toll = _tolls[slot];
            var narrow = _narrow.Length > 0 ? _narrow[slot] : 0;
            for (var d = 0; d < 8; d++)
            {
                int nx = x + Dx[d], ny = y + Dy[d];
                if (nx < 0 || ny < 0 || nx >= Width || ny >= Height)
                {
                    LeftWindow |= X0 + nx >= 0 && Y0 + ny >= 0 && X0 + nx < gridWidth && Y0 + ny < gridHeight;
                    continue;
                }
                var next = node + Dx[d] + Dy[d] * Width;
                if (_done[next] != 0) continue;
                var (at, bit) = d < 4 ? (node, 1 << d) : (next, 1 << (d - 4));
                if ((_hard[at] & bit) != 0) continue;
                var bend = 0f;
                if (steer is not null)
                {
                    if (from != 255 ? TurnsBack(node, d, steer.TurnSteps) || d != from && IsNearVia(node, steer.ViaSteps, before) : float.IsPositiveInfinity(bend = steer.Leaves(node, d))) continue;
                }
                if (before < 8)
                {
                    var turn = Math.Abs(before - d);
                    if (turn > 4) turn = 8 - turn;
                    if (turn > (from >= 16 && steer is not null ? 1 : 2)) continue;   // no sharp corners
                    bend = turn * (steer?.BendCost ?? 0.4f * step);
                }
                var length = (d & 1) == 0 ? step : step * 1.41421f;
                var place = ((Y0 + ny) >> 1) * historyWidth + ((X0 + nx) >> 1);
                var past = history[place] + (toll is null ? 0 : toll[place]);
                var cost = g + length * ((d & 1) != 0 ? askew[slot] : (d & 3) == 0 ? across[slot] : along[slot]) * (1 + past) + bend;
                if ((_soft[at] & bit) != 0) cost += congestion * length;
                if (narrow > 0 && (_tight[at] & bit) != 0) cost += narrow * length;
                if (cost >= _g[next]) continue;
                _g[next] = cost;
                _from[next] = (byte)d;
                _open.Enqueue(next, cost + Ahead(nx, ny));
            }

            var via = _via[cell];
            if ((via & Hard) != 0 || from is >= 16 and < 255 || steer is not null && (from == 255 || !IsStraight(node, steer.ViaSteps))) continue;
            var viaPast = history[((Y0 + y) >> 1) * historyWidth + ((X0 + x) >> 1)];
            var through = g + viaCost * (1 + viaPast) + ((via & Soft) != 0 ? congestion : 0) + ((via & InPad) != 0 ? inPadCost : 0);
            if ((via & Goal) != 0 && through < _g[nodes + cell])
            {
                _g[nodes + cell] = through;
                _from[nodes + cell] = (byte)(16 + slot);
                _open.Enqueue(nodes + cell, through);
            }
            for (var other = 0; other < layers; other++)
            {
                var next = other * _cells + cell;
                if (other == slot || _done[next] != 0 || through >= _g[next]) continue;
                _g[next] = through;
                _from[next] = (byte)(16 + slot);
                _open.Enqueue(next, through + Ahead(x, y));
            }
        }
        return -1;
    }

    // Whether a step would head back within so many steps of the way to a node. The way may have bent where it began already.
    private bool TurnsBack(int node, int direction, int steps)
    {
        var first = direction;
        for (var i = 0; i < steps && _from[node] is var from; i++)
        {
            if (from == 255) return TurnOf(first, direction) > 1;
            if (from >= 16)
            {
                node = (from - 16) * _cells + node % _cells;
                continue;
            }
            if (TurnOf(from, direction) > 2) return true;
            first = from;
            node -= Dx[from] + Dy[from] * Width;
        }
        return false;
    }

    // Whether the way to a node turns by a right angle within the last so many steps: it may bend once more there.
    private bool BendsBefore(int node, int steps)
    {
        var last = _from[node];
        for (var i = 0; i < steps && _from[node] is < 8 and var from; i++)
        {
            if (TurnOf(from, last) > 1) return true;
            node -= Dx[from] + Dy[from] * Width;
        }
        return false;
    }

    private static int TurnOf(int from, int to) => Math.Abs(from - to) is var turn && turn > 4 ? 8 - turn : turn;

    // Whether the way to a node came out of a via within so many steps, not counting one it is at.
    private bool IsNearVia(int node, int steps, int from)
    {
        if (from >= 8 || _from[node] >= 16) return false;
        for (var i = 0; i < steps; i++)
        {
            var step = _from[node];
            if (step >= 16) return step != 255;
            node -= Dx[step] + Dy[step] * Width;
        }
        return false;
    }

    // Whether the last so many steps to a node were all the same way.
    private bool IsStraight(int node, int steps)
    {
        var way = _from[node];
        for (var i = 0; i < steps; i++)
        {
            if (_from[node] != way || way >= 8) return false;
            node -= Dx[way] + Dy[way] * Width;
        }
        return true;
    }

    // The nodes of a way found, from its start.
    public List<int> PathTo(int node)
    {
        var path = new List<int> { node };
        while (_from[node] != 255)
        {
            node = _from[node] >= 16 ? (_from[node] - 16) * _cells + node % _cells : node - Dx[_from[node]] - Dy[_from[node]] * Width;
            path.Add(node);
        }
        path.Reverse();
        return path;
    }

    // Whether nothing fixed is in the way of a step.
    public bool IsOpen(int node, int direction)
    {
        int cell = node % _cells, x = cell % Width + Dx[direction], y = cell / Width + Dy[direction];
        if (x < 0 || y < 0 || x >= Width || y >= Height) return false;
        var (at, bit) = direction < 4 ? (node, 1 << direction) : (node + Dx[direction] + Dy[direction] * Width, 1 << (direction - 4));
        return (_hard[at] & bit) == 0;
    }

    // The nodes from one so many steps straight on, or null where something fixed is in the way.
    public List<int>? Onward(int node, int direction, int steps)
    {
        var nodes = new List<int> { node };
        for (var i = 0; i < steps; i++)
        {
            if (!IsOpen(node, direction)) return null;
            nodes.Add(node += Dx[direction] + Dy[direction] * Width);
        }
        return nodes;
    }

    // The direction of the step from one node to the next.
    public int DirectionOf(int node, int next)
    {
        int a = node % _cells, b = next % _cells, dx = b % Width - a % Width, dy = b / Width - a / Width;
        return Enumerable.Range(0, 8).First(d => Dx[d] == dx && Dy[d] == dy);
    }

    public float CostOf(int node) => _g[node];

    public bool TouchesPad(int cell) => (_via[cell] & InPad) != 0;

    // How many reached cells are within a distance of a shape's box.
    public int ReachedNear(int slot, CopperShape s, double distance)
    {
        var x0 = Math.Max(0, (int)Math.Ceiling((s.MinX - distance - origin.X) / pitch) - X0);
        var y0 = Math.Max(0, (int)Math.Ceiling((s.MinY - distance - origin.Y) / pitch) - Y0);
        var x1 = Math.Min(Width - 1, (int)Math.Floor((s.MaxX + distance - origin.X) / pitch) - X0);
        var y1 = Math.Min(Height - 1, (int)Math.Floor((s.MaxY + distance - origin.Y) / pitch) - Y0);
        var n = 0;
        if (!_ran) return 0;
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++)
                if (_done[slot * _cells + y * Width + x] != 0) n++;
        return n;
    }
}
