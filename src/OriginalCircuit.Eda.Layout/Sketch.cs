using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout;

// Something on a layer that tracks keep away from: copper, a hole, the board's edge or a keepout.
internal sealed class Obstacle
{
    public CopperShape? Shape { get; init; }      // null for the edge and keepouts
    public bool IsEdge { get; init; }
    public IReadOnlySet<string>? For { get; init; }     // the only nets it is there for; null for all
    public object? Route { get; init; }                 // the route it belongs to, when it can be taken up
}

// One layer as a map of where tracks can pass. The corners of everything in the way are joined to triangles; a track is no more
// than the row of triangle edges it crosses, and each edge knows in which order tracks cross it. So the map says which way round
// things every track goes and what lies beside it, but not where exactly: that is worked out last, when all is known to fit.
// Points come and go (vias), and the tracks keep their way round the others when they do.
internal sealed class Sketch
{
    internal sealed class Vertex
    {
        public required long X { get; init; }
        public required long Y { get; init; }
        public List<Obstacle> Owners { get; } = [];
        public int Edge = -1;                     // a half-edge that starts here
        public bool Gone;
        public Dictionary<object, double> Reach { get; } = new(ReferenceEqualityComparer.Instance);   // how far each kind of track keeps from it
        public Pt At => new(X, Y);
    }

    // A place on a track's way: where it crosses an edge, or a point it starts or ends at.
    internal sealed class Node
    {
        public required Band Band { get; init; }
        public Node? Prev, Next;
        public int Edge = -1;
        public Vertex? Vertex;
    }

    // A track on this layer from one point to another, as an elastic band.
    internal sealed class Band
    {
        public required CopperShape Look { get; init; }     // what the rules see of it
        public required double Width { get; init; }
        public required object Owner { get; init; }
        public Node First = null!, Last = null!;
        public int Along = -1;                              // the edge it lies on, when it crosses none
        public string? Net => Look.Net;
    }

    // What is found on the rim of a triangle: its corners and the crossings between them, and the regions tracks cut it into.
    internal sealed class Face
    {
        public required int[] Sides { get; init; }          // its three half-edges
        public List<(Vertex? Corner, Node? Node)> Ports { get; } = [];
        public int[] First { get; } = new int[4];           // where each side's ports start: its corner
        public int[] RegionAfter { get; set; } = [];        // the region of the gap after each port
        public List<int>[] CornerRegions { get; } = [[], [], []];
        public List<(Band Band, int Parent, Node A, Node B)> Pieces { get; } = [];   // piece i bounds region i + 1 from its parent
    }

    private readonly List<Vertex> _origin = [];             // by half-edge
    private readonly List<int> _next = [];                  // the next half-edge round the triangle on its left
    private readonly List<List<Node>?> _crossings = [];     // by edge, from the start of its even half-edge
    private readonly List<List<Obstacle>?> _walls = [];     // by edge
    private readonly List<Band?> _along = [];
    private readonly Stack<int> _free = new();
    private readonly Dictionary<(long, long), Vertex> _vertices = new();
    private readonly Dictionary<(long, long), Vertex> _hints = new();
    private const long HintCell = 400_000;
    private readonly List<(double[] FromStart, double[] FromEnd)?> _stacks = [];   // by edge: kept here by who works them out, until they change
    private readonly List<Face?> _faces = [];               // by half-edge: the triangle it is on, as last looked at
    private int _last;

    // What was known of the triangles beside an edge no longer holds.
    private void Stale(int e)
    {
        _stacks[e] = null;
        for (var h = 2 * e; h < 2 * e + 2; h++)
            if (_faces[h] is { } face) foreach (var s in face.Sides) _faces[s] = null;
    }

    public Sketch(long x0, long y0, long x1, long y1)
    {
        var margin = Math.Max(x1 - x0, y1 - y0) + 1000;
        Vertex[] box = [Point(x0 - margin, y0 - margin), Point(x1 + margin, y0 - margin), Point(x1 + margin, y1 + margin), Point(x0 - margin, y1 + margin)];
        int ab = NewEdge(box[0], box[1]), bc = NewEdge(box[1], box[2]), cd = NewEdge(box[2], box[3]), da = NewEdge(box[3], box[0]), ac = NewEdge(box[0], box[2]);
        Triangle(ab, bc, ac ^ 1);
        Triangle(ac, cd, da);
        foreach (var e in new[] { ab, bc, cd, da }) { _next[e ^ 1] = -1; (_walls[e >> 1] ??= []).Add(new Obstacle { IsEdge = true }); }
        _last = ab;
    }

    public (double[] FromStart, double[] FromEnd)? this[int edge] { get => _stacks[edge]; set => _stacks[edge] = value; }

    // What owns a point has changed.
    public void Touch(Vertex v)
    {
        v.Reach.Clear();
        foreach (var h in Around(v)) Stale(h >> 1);
    }

    public IEnumerable<Vertex> Vertices => _vertices.Values;
    public bool Has(Vertex v) => _vertices.TryGetValue((v.X, v.Y), out var there) && ReferenceEquals(there, v);
    public int EdgeCount => _walls.Count;
    public Vertex Origin(int h) => _origin[h];
    public Vertex Target(int h) => _origin[h ^ 1];
    public int Next(int h) => _next[h];
    public Vertex Apex(int h) => _origin[_next[_next[h]]];
    public bool IsFace(int h) => _next[h] >= 0;
    public IReadOnlyList<Obstacle>? Walls(int edge) => _walls[edge];
    public Band? BandAlong(int edge) => _along[edge];
    public bool Exists(int edge) => _origin[2 * edge] is not null;
    public int CountOn(int edge) => _crossings[edge]?.Count ?? 0;

    // The crossings of a half-edge's edge in the order they are met going along it.
    public Node Crossing(int h, int i) => (h & 1) == 0 ? _crossings[h >> 1]![i] : _crossings[h >> 1]![^(i + 1)];

    // ----- Exact tests. Coordinates stay under 2^29, so the first fits a long and the second an Int128. -----

    // Over nought when c lies left of the way from a to b.
    public static long Side(Vertex a, Vertex b, Vertex c) => Side(a, b, c.X, c.Y);
    public static long Side(Vertex a, Vertex b, long x, long y) => (b.X - a.X) * (y - a.Y) - (b.Y - a.Y) * (x - a.X);

    private static bool InCircle(Vertex a, Vertex b, Vertex c, Vertex d)
    {
        double ax = a.X - d.X, ay = a.Y - d.Y, bx = b.X - d.X, by = b.Y - d.Y, cx = c.X - d.X, cy = c.Y - d.Y;
        double al = ax * ax + ay * ay, bl = bx * bx + by * by, cl = cx * cx + cy * cy;
        double det = al * (bx * cy - cx * by) - bl * (ax * cy - cx * ay) + cl * (ax * by - bx * ay);
        var size = al * (Math.Abs(bx * cy) + Math.Abs(cx * by)) + bl * (Math.Abs(ax * cy) + Math.Abs(cx * ay)) + cl * (Math.Abs(ax * by) + Math.Abs(bx * ay));
        if (Math.Abs(det) > size * 1e-14) return det > 0;
        Int128 px = a.X - d.X, py = a.Y - d.Y, qx = b.X - d.X, qy = b.Y - d.Y, rx = c.X - d.X, ry = c.Y - d.Y;
        return (px * px + py * py) * (qx * ry - rx * qy) - (qx * qx + qy * qy) * (px * ry - rx * py) + (rx * rx + ry * ry) * (px * qy - qx * py) > 0;
    }

    // ----- Building -----

    private Vertex Point(long x, long y)
    {
        var v = new Vertex { X = x, Y = y };
        _vertices[(x, y)] = v;
        return v;
    }

    private int NewEdge(Vertex a, Vertex b)
    {
        int e;
        if (_free.TryPop(out var old)) (e, _origin[2 * old], _origin[2 * old + 1], _walls[old], _along[old]) = (old, a, b, null, null);
        else
        {
            e = _walls.Count;
            _origin.Add(a); _origin.Add(b);
            _next.Add(-1); _next.Add(-1);
            _faces.Add(null); _faces.Add(null);
            _crossings.Add(null); _walls.Add(null); _along.Add(null); _stacks.Add(null);
        }
        _crossings[e]?.Clear();
        a.Edge = 2 * e;
        b.Edge = 2 * e + 1;
        return 2 * e;
    }

    private void DropEdge(int e)
    {
        Stale(e);
        (_origin[2 * e], _origin[2 * e + 1], _walls[e], _along[e]) = (null!, null!, null, null);
        (_next[2 * e], _next[2 * e + 1]) = (-1, -1);
        _crossings[e]?.Clear();
        _free.Push(e);
    }

    private void Triangle(int a, int b, int c)
    {
        foreach (var h in new[] { a, b, c }) Stale(h >> 1);
        (_next[a], _next[b], _next[c]) = (b, c, a);
        (_origin[a].Edge, _origin[b].Edge, _origin[c].Edge) = (a, b, c);
        _last = a;
    }

    // The half-edges leaving a point, all round it.
    public IEnumerable<int> Around(Vertex v)
    {
        var h = v.Edge;
        do
        {
            yield return h;
            if (_next[h] < 0) break;            // only at the corners of the box: see what lies the other way
            h = _next[_next[h]] ^ 1;
            if (h == v.Edge) yield break;
        } while (true);
        for (h = v.Edge; _next[h ^ 1] >= 0;) yield return h = _next[h ^ 1];
    }

    public int EdgeBetween(Vertex a, Vertex b)
    {
        foreach (var h in Around(a)) if (ReferenceEquals(Target(h), b)) return h;
        return -1;
    }

    // A half-edge of the triangle a point is in, or on the rim of.
    public int Locate(long x, long y)
    {
        var h = _hints.TryGetValue((x / HintCell, y / HintCell), out var near) && !near.Gone ? near.Edge : _last;
        if (!IsLive(h)) h = Enumerable.Range(0, _next.Count).First(IsLive);
        var turn = 1u;
        for (var steps = 0; steps < 2 * _next.Count + 100; steps++)
        {
            // Start at a side that changes without a pattern, or a walk among walls could go round for ever.
            turn = turn * 1664525 + 1013904223;
            for (var i = (turn >> 16) % 3; i > 0; i--) h = _next[h];
            var moved = false;
            for (var i = 0; i < 3 && !moved; i++, h = moved ? h : _next[h])
                if (Side(_origin[h], _origin[h ^ 1], x, y) < 0 && _next[h ^ 1] >= 0) (h, moved) = (h ^ 1, true);
            if (!moved) return _last = h;
        }
        // Unlucky: look at them all.
        for (h = 0; h < _next.Count; h++)
            if (IsLive(h) && Side(_origin[h], _origin[h ^ 1], x, y) >= 0 && Side(_origin[_next[h]], _origin[_next[h] ^ 1], x, y) >= 0 && Side(_origin[_next[_next[h]]], _origin[_next[_next[h]] ^ 1], x, y) >= 0) return _last = h;
        throw new InvalidOperationException("A place could not be found on the map of a layer.");
    }

    private bool IsLive(int h) => h >= 0 && _origin[h] is not null && _next[h] >= 0;

    // The point at a place, new if there is none.
    public Vertex Insert(long x, long y)
    {
        if (_vertices.TryGetValue((x, y), out var known)) return known;
        var ab = Locate(x, y);
        var v = Point(x, y);
        _hints[(x / HintCell, y / HintCell)] = v;
        var face = Look(ab);
        (ab, var bc, var ca) = (face.Sides[0], face.Sides[1], face.Sides[2]);

        // For each piece of a band in the triangle: is the point on the side of the ports after its first end, up to its second?
        var crossed = new List<(int First, int Second, Node A, Node B, bool Inside)>();
        foreach (var (_, _, na, nb) in face.Pieces)
        {
            int i = PortOf(face, na), j = PortOf(face, nb);
            var (one, two, a, b) = i < j ? (i, j, na, nb) : (j, i, nb, na);
            crossed.Add((one, two, a, b, Inside(face, one, two, x, y)));
        }

        Vertex[] corners = [_origin[ab], _origin[bc], _origin[ca]];
        int pa = NewEdge(v, corners[0]), pb = NewEdge(v, corners[1]), pc = NewEdge(v, corners[2]);
        Triangle(ab, pb ^ 1, pa);
        Triangle(bc, pc ^ 1, pb);
        Triangle(ca, pa ^ 1, pc);
        int[] spokes = [pa, pb, pc];
        for (var c = 0; c < 3; c++)
        {
            // Those that part the corner from the point, from the point outwards: the nearer to the corner, the fewer ports it goes round.
            var at = face.First[c];
            foreach (var (one, two, a, b, _) in crossed.Where(p => p.First != at && p.Second != at && (at > p.First && at < p.Second) != p.Inside)
                         .OrderByDescending(p => p.Inside ? p.Second - p.First is var span ? face.Ports.Count - span : 0 : p.Second - p.First).ToList())
                Append(spokes[c], a, b);
        }
        // A band that crosses two of the new edges has its nodes to be put in the right order along it.
        foreach (var (one, two, a, b, _) in crossed) OrderBetween(a, b, ab, bc, ca);

        // On an edge: that edge gives way to one through the point.
        foreach (var side in new[] { ab, bc, ca })
            if (Side(_origin[side], _origin[side ^ 1], x, y) == 0 && _next[side ^ 1] >= 0)
            {
                var (walls, along) = (_walls[side >> 1], _along[side >> 1]);
                (_walls[side >> 1], _along[side >> 1]) = (null, null);
                Vertex a = _origin[side], b = _origin[side ^ 1];
                Flip(side >> 1);
                if (along is not null)
                {
                    // It passes the point on one side.
                    var node = new Node { Band = along, Edge = side >> 1 };
                    along.Along = -1;
                    Between(along.First, along.Last, node);
                    var list = _crossings[side >> 1] ??= [];
                    list.Insert(ReferenceEquals(_origin[side & ~1], v) ? 0 : list.Count, node);
                    Stale(side >> 1);
                }
                if (walls is null) continue;
                foreach (var h in new[] { EdgeBetween(a, v), EdgeBetween(v, b) }) (_walls[h >> 1] ??= []).AddRange(walls);
                foreach (var w in walls) if (!v.Owners.Contains(w)) v.Owners.Add(w);
            }
        Settle(Around(v).Select(h => _next[h]).ToList());
        return v;
    }

    // Puts a crossing of a piece on a new edge, after those there.
    private void Append(int h, Node a, Node b)
    {
        Stale(h >> 1);
        var node = new Node { Band = a.Band, Edge = h >> 1 };
        var list = _crossings[h >> 1] ??= [];
        if ((h & 1) == 0) list.Add(node); else list.Insert(0, node);
        _pending.Add((a, b, node));
    }
    private readonly List<(Node A, Node B, Node New)> _pending = [];

    // Threads a piece's new crossings into its band, in the order it meets them round the point.
    private void OrderBetween(Node a, Node b, params int[] sides)
    {
        var mine = _pending.Where(p => ReferenceEquals(p.A, a) && ReferenceEquals(p.B, b)).Select(p => p.New).ToList();
        _pending.RemoveAll(p => ReferenceEquals(p.A, a) && ReferenceEquals(p.B, b));
        if (mine.Count == 0) return;
        if (mine.Count == 2)
        {
            // From a, the first is the edge that bounds the small triangle a is on the rim of. (From a corner only one is crossed.)
            var side = sides.First(s => s >> 1 == a.Edge);
            if (_next[side] >> 1 != mine[0].Edge && _next[_next[side]] >> 1 != mine[0].Edge) mine.Reverse();
        }
        foreach (var n in mine) { Between(a, b, n); a = n; }
    }

    private static void Between(Node a, Node b, Node n)
    {
        if (ReferenceEquals(a.Next, b)) (a.Next, n.Prev, n.Next, b.Prev) = (n, a, b, n);
        else (b.Next, n.Prev, n.Next, a.Prev) = (n, b, a, n);
    }

    private static void Unlink(Node n)
    {
        if (n.Prev is { } p) p.Next = n.Next;
        if (n.Next is { } q) q.Prev = n.Prev;
    }

    // Makes the triangles as round as they can be, from these edges on.
    private void Settle(List<int> edges)
    {
        var stack = new Stack<int>(edges);
        var guard = 0;
        while (stack.TryPop(out var h) && guard++ < 200_000)
        {
            if (!IsLive(h) || !CanFlip(h >> 1)) continue;
            Vertex a = _origin[h], b = _origin[h ^ 1], c = Apex(h), d = Apex(h ^ 1);
            if (!InCircle(a, b, c, d) || Side(d, c, a) <= 0 || Side(d, c, b) >= 0) continue;
            Flip(h >> 1);
            foreach (var s in new[] { _next[h], _next[_next[h]], _next[h ^ 1], _next[_next[h ^ 1]] }) stack.Push(s);
        }
    }

    private bool CanFlip(int e) => _walls[e] is null && _along[e] is null && _next[2 * e] >= 0 && _next[2 * e + 1] >= 0;

    // Swaps an edge for the other diagonal of the two triangles beside it. The bands go where they went.
    private void Flip(int e)
    {
        int ab = 2 * e, ba = ab ^ 1, bc = _next[ab], ca = _next[bc], ad = _next[ba], db = _next[ad];
        Vertex a = _origin[ab], b = _origin[ba], c = _origin[ca], d = _origin[db];
        var pieces = new List<(Node A, Node B)>();
        foreach (var n in _crossings[e] ?? [])
        {
            pieces.Add((n.Prev!, n.Next!));
            Unlink(n);
        }
        foreach (var (h, first) in new[] { (bc, true), (ca, false), (ad, true), (db, false) })
            for (var i = 0; i < CountOn(h >> 1); i++)
                if (Crossing(h, i) is var n && Partner(n, h) is { } to && to.Edge != e && (to.Edge < 0 || first)) pieces.Add((n, to));
        _crossings[e]?.Clear();

        (_origin[ab], _origin[ba]) = (d, c);
        Triangle(ab, ca, ad);        // d to c, c to a, a to d
        Triangle(ba, db, bc);        // c to d, d to b, b to c
        var ring = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        var place = 0;
        // From d by way of b to c, then by way of a back.
        ring[d] = place++;
        for (var i = 0; i < CountOn(db >> 1); i++) ring[Crossing(db, i)] = place++;
        ring[b] = place++;
        for (var i = 0; i < CountOn(bc >> 1); i++) ring[Crossing(bc, i)] = place++;
        var turn = ring[c] = place++;
        for (var i = 0; i < CountOn(ca >> 1); i++) ring[Crossing(ca, i)] = place++;
        ring[a] = place++;
        for (var i = 0; i < CountOn(ad >> 1); i++) ring[Crossing(ad, i)] = place++;
        int At(Node n) => ring[n.Edge >= 0 ? n : n.Vertex!];
        var across = new List<(int Place, int Far, Node A, Node B)>();
        foreach (var (p, q) in pieces)
        {
            int i = At(p), j = At(q);
            if (i > j) (i, j) = (j, i);
            if (i == 0 && j == turn) { LayAlong(p.Band, d, c); continue; }
            if (i > 0 && i < turn && j > turn) across.Add((i, j, p, q));
        }
        foreach (var (_, _, p, q) in across.OrderBy(x => x.Place).ThenByDescending(x => x.Far))
        {
            var node = new Node { Band = p.Band, Edge = e };
            Between(p, q, node);
            (_crossings[e] ??= []).Add(node);
        }
        foreach (var h in new[] { ab, bc, ca, ad, db }) Stale(h >> 1);
    }

    private void LayAlong(Band band, Vertex a, Vertex b)
    {
        var h = EdgeBetween(a, b);
        if (h < 0) throw new InvalidOperationException("A band has lost its edge.");
        Stale(h >> 1);
        band.Along = h >> 1;
        _along[h >> 1] = band;
    }

    // Where a band goes from a crossing through the triangle of a half-edge of its edge; null when it does not go there.
    public Node? Partner(Node n, int h)
    {
        int p = _next[h] >> 1, q = _next[_next[h]] >> 1;
        var apex = Apex(h);
        bool In(Node? m) => m is not null && (m.Edge >= 0 ? m.Edge == p || m.Edge == q : ReferenceEquals(m.Vertex, apex));
        return In(n.Next) ? n.Next : In(n.Prev) ? n.Prev : null;
    }

    // Makes a wall from one point to another. What walls it crosses get a point there.
    public void AddWall(Vertex a, Vertex b, IReadOnlyList<Obstacle> of, int depth = 0)
    {
        if (ReferenceEquals(a, b)) return;
        if (depth > 200) throw new InvalidOperationException("The outlines on a layer are too entangled.");
        if (EdgeBetween(a, b) is var there and >= 0)
        {
            (_walls[there >> 1] ??= []).AddRange(of);
            return;
        }
        // The triangle at a the way to b leads through.
        var start = -1;
        foreach (var h in Around(a))
        {
            if (_next[h] < 0) continue;
            var x = Target(h);
            var side = Side(a, b, x);
            if (side == 0 && (x.X - a.X) * (b.X - a.X) + (x.Y - a.Y) * (b.Y - a.Y) > 0) { Through(x); return; }
            if (side < 0 && Side(a, b, Apex(h)) > 0) start = _next[h];
        }
        if (start < 0) throw new InvalidOperationException("The map of a layer is broken.");
        var crossing = new Queue<(Vertex, Vertex)>();
        for (var h = start; ;)
        {
            if (_walls[h >> 1] is { } walls)
            {
                Vertex p = _origin[h], q = _origin[h ^ 1];
                double s = Side(a, b, p), t = Side(a, b, q), k = s / (s - t);
                _walls[h >> 1] = null;
                var v = Insert((long)Math.Round(p.X + (q.X - p.X) * k), (long)Math.Round(p.Y + (q.Y - p.Y) * k));
                foreach (var w in walls.Concat(of)) if (!v.Owners.Contains(w)) v.Owners.Add(w);
                AddWall(p, v, walls, depth + 1);
                AddWall(v, q, walls, depth + 1);
                AddWall(a, v, of, depth + 1);
                AddWall(v, b, of, depth + 1);
                return;
            }
            crossing.Enqueue((_origin[h], _origin[h ^ 1]));
            var over = h ^ 1;
            var apex = Apex(over);
            if (ReferenceEquals(apex, b)) break;
            var side = Side(a, b, apex);
            if (side == 0) { Through(apex); return; }
            h = side > 0 ? _next[over] : _next[_next[over]];
        }
        var made = new List<(Vertex, Vertex)>();
        for (var guard = 0; crossing.TryDequeue(out var pair); guard++)
        {
            if (guard > 1_000_000) throw new InvalidOperationException("A wall could not be laid.");
            var h = EdgeBetween(pair.Item1, pair.Item2);
            Vertex p = _origin[h], q = _origin[h ^ 1], c = Apex(h), d = Apex(h ^ 1);
            if (Side(d, c, p) == 0 || Side(d, c, q) == 0 || Side(d, c, p) > 0 == Side(d, c, q) > 0) { crossing.Enqueue(pair); continue; }
            Flip(h >> 1);
            if (!ReferenceEquals(c, a) && !ReferenceEquals(c, b) && !ReferenceEquals(d, a) && !ReferenceEquals(d, b) && Side(a, b, c) > 0 != Side(a, b, d) > 0) crossing.Enqueue((c, d));
            else made.Add((c, d));
        }
        (_walls[EdgeBetween(a, b) >> 1] ??= []).AddRange(of);
        Settle(made.Select(m => EdgeBetween(m.Item1, m.Item2)).Where(h => h >= 0).ToList());

        void Through(Vertex x)
        {
            foreach (var w in of) if (!x.Owners.Contains(w)) x.Owners.Add(w);
            AddWall(a, x, of, depth + 1);
            AddWall(x, b, of, depth + 1);
        }
    }

    // ----- Bands -----

    // Lays a band through gaps: each an edge and the crossing it comes after, going along the edge's even half-edge.
    public Band Lay(Band band, Vertex? from, Vertex? to, IReadOnlyList<(int Edge, Node? After)> gaps)
    {
        band.First = new Node { Band = band, Vertex = from };
        var last = band.First;
        foreach (var (edge, after) in gaps)
        {
            var node = new Node { Band = band, Edge = edge, Prev = last };
            last.Next = node;
            var list = _crossings[edge] ??= [];
            list.Insert(after is null ? 0 : list.IndexOf(after) + 1, node);
            Stale(edge);
            last = node;
        }
        band.Last = new Node { Band = band, Vertex = to, Prev = last };
        last.Next = band.Last;
        if (gaps.Count == 0 && from is not null && to is not null) LayAlong(band, from, to);
        return band;
    }

    // Lays a band that is on the board already, given where along each edge it crosses; the others there have told theirs before.
    public void Lay(Band band, Vertex from, Vertex to, IReadOnlyList<(int Edge, double At)> crossings, Dictionary<Node, double> places)
    {
        band.First = new Node { Band = band, Vertex = from };
        var last = band.First;
        foreach (var (edge, at) in crossings)
        {
            var node = new Node { Band = band, Edge = edge, Prev = last };
            last.Next = node;
            var list = _crossings[edge] ??= [];
            var i = list.FindIndex(n => places[n] > at);
            list.Insert(i < 0 ? list.Count : i, node);
            places[node] = at;
            Stale(edge);
            last = node;
        }
        band.Last = new Node { Band = band, Vertex = to, Prev = last };
        last.Next = band.Last;
        if (crossings.Count == 0) LayAlong(band, from, to);
    }

    // Takes the slack out of a band: where it goes over an edge and straight back.
    public void Tighten(Band band)
    {
        for (var again = true; again;)
        {
            again = false;
            for (var n = band.First.Next; n is { Edge: >= 0 }; n = n.Next)
            {
                var before = _crossings[n.Edge]!.Count;
                var edge = n.Edge;
                Tighten(n);
                if (_crossings[edge]!.Count == before) continue;
                again = true;
                break;
            }
        }
    }

    // The edges a line of points crosses from one point of the map to another, and where along each; null when it does not lie
    // on the map as it should.
    public List<(int Edge, double At)>? Trace(IReadOnlyList<Vertex> line)
    {
        var way = new List<(int, double)>();
        // Points on the line count as left of it, everywhere alike.
        bool Left(Vertex a, Vertex b, Vertex p) => Side(a, b, p) >= 0;
        var h = Around(line[0]).Where(IsFace).FirstOrDefault(s => !Left(line[0], line[1], Target(s)) && Left(line[0], line[1], Apex(s)), -1);
        if (h < 0) return null;
        for (var i = 0; i + 1 < line.Count; i++)
        {
            Vertex a = line[i], b = line[i + 1];
            for (var steps = 0; ; steps++)
            {
                if (steps > 100_000) return null;
                int[] sides = [h, _next[h], _next[_next[h]]];
                if (sides.Any(s => ReferenceEquals(_origin[s], b))) { if (i + 2 == line.Count) return way; }
                if (sides.All(s => Side(_origin[s], _origin[s ^ 1], b) >= 0)) break;
                var over = sides.FirstOrDefault(s => Side(_origin[s], _origin[s ^ 1], b) < 0 && !Left(a, b, _origin[s]) && Left(a, b, _origin[s ^ 1]), -1);
                if (over < 0 || !IsFace(over ^ 1)) return null;
                double p = Side(a, b, _origin[over & ~1]), q = Side(a, b, _origin[over | 1]);
                way.Add((over >> 1, p / (p - q)));
                h = over ^ 1;
            }
        }
        return null;
    }

    public void Remove(Band band)
    {
        for (var n = band.First; n is not null; n = n.Next) if (n.Edge >= 0) { _crossings[n.Edge]!.Remove(n); Stale(n.Edge); }
        if (band.Along >= 0 && ReferenceEquals(_along[band.Along], band)) _along[band.Along] = null;
        band.Along = -1;
    }

    // Takes a point out that no band ends at any more; the bands that went round it go straight.
    public void Remove(Vertex v)
    {
        while (Around(v).ToList() is { Count: > 3 } spokes)
        {
            // Degree four with the point on both diagonals has no strictly convex choice.
            var best = spokes.Where(h => CanFlip(h >> 1)).Select(h =>
            {
                Vertex x = Target(h), z = Apex(h), y = Apex(h ^ 1);
                return (Edge: h, Side(y, z, v), Far: Side(z, y, x));
            }).Where(s => s.Far > 0 && s.Item2 >= 0).OrderByDescending(s => s.Item2 > 0).FirstOrDefault((Edge: -1, 0L, 0L));
            if (best.Edge < 0) return;      // cannot be: leave it where it is, it is only a point
            Flip(best.Edge >> 1);
        }
        var around = Around(v).ToList();
        foreach (var h in around)
            foreach (var n in _crossings[h >> 1] ?? []) Unlink(n);
        var rim = around.Select(h => _next[h]).ToList();
        foreach (var h in around) DropEdge(h >> 1);
        Triangle(rim[0], rim[1], rim[2]);
        if (!ReferenceEquals(_origin[rim[1]], _origin[rim[0] ^ 1])) Triangle(rim[0], rim[2], rim[1]);
        v.Gone = true;
        _vertices.Remove((v.X, v.Y));
        foreach (var key in _hints.Where(k => ReferenceEquals(k.Value, v)).Select(k => k.Key).ToList()) _hints.Remove(key);
        foreach (var n in rim.SelectMany(h => _crossings[h >> 1] ?? []).ToList()) Tighten(n);
        Settle(rim);
    }

    // Takes out a turn back through the edge just crossed, and a crossing of an edge the band's own end is on.
    private void Tighten(Node n)
    {
        while (n.Edge >= 0 && _crossings[n.Edge]!.Contains(n))
        {
            var twice = n.Next is { Edge: >= 0 } q && q.Edge == n.Edge ? q : n.Prev is { Edge: >= 0 } p && p.Edge == n.Edge ? p : null;
            var end = new[] { n.Next, n.Prev }.Any(m => m is { Edge: < 0, Vertex: { } v } && (ReferenceEquals(v, _origin[2 * n.Edge]) || ReferenceEquals(v, _origin[2 * n.Edge + 1])));
            if (twice is null && !end) return;
            var (before, after) = (n.Prev!, n.Next!);
            foreach (var m in twice is null ? [n] : new[] { n, twice })
            {
                (before, after) = (m.Prev!, m.Next!);
                Unlink(m);
                _crossings[m.Edge]!.Remove(m);
                Stale(m.Edge);
            }
            if (before.Edge < 0 && after.Edge < 0) { LayAlong(before.Band, before.Vertex!, after.Vertex!); return; }
            n = before.Edge >= 0 ? before : after;
        }
    }

    // ----- Looking -----

    private static int PortOf(Face face, Node n)
    {
        for (var i = 0; i < face.Ports.Count; i++)
            if (n.Edge >= 0 ? ReferenceEquals(face.Ports[i].Node, n) : n.Vertex is not null && ReferenceEquals(face.Ports[i].Corner, n.Vertex)) return i;
        return -1;
    }

    // Whether a point is on the side of the ports after the first, up to the second. They go anticlockwise, so that is right of the chord.
    private bool Inside(Face face, int one, int two, long x, long y)
    {
        Pt p = Place(face, one), q = Place(face, two);
        return (q.X - p.X) * (y - p.Y) - (q.Y - p.Y) * (x - p.X) < 0;
    }

    // The region of a triangle a point is in.
    public int RegionAt(Face face, long x, long y)
    {
        var (best, span) = (0, int.MaxValue);
        for (var i = 0; i < face.Pieces.Count; i++)
        {
            int a = PortOf(face, face.Pieces[i].A), b = PortOf(face, face.Pieces[i].B);
            if (a > b) (a, b) = (b, a);
            if (b - a < span && Inside(face, a, b, x, y)) (best, span) = (i + 1, b - a);
        }
        return best;
    }

    // About where a port is: a crossing somewhere on its edge, in order.
    private Pt Place(Face face, int port)
    {
        var (corner, _) = face.Ports[port];
        if (corner is not null) return corner.At;
        var side = port > face.First[2] ? 2 : port > face.First[1] ? 1 : 0;
        return PlaceOn(face.Sides[side], port - face.First[side] - 1);
    }

    public Pt PlaceOn(int h, int crossing) => Positions is { } known ? known(h, crossing) : Pt.Lerp(_origin[h].At, _origin[h ^ 1].At, (crossing + 1.0) / (CountOn(h >> 1) + 1));

    // Where crossings are drawn, when someone knows better than to space them evenly.
    public Func<int, int, Pt>? Positions { get; set; }

    // The triangle left of a half-edge. Its sides may start at another.
    public Face Look(int h)
    {
        if (_faces[h] is { } known) return known;
        var face = Work(h);
        foreach (var s in face.Sides) _faces[s] = face;
        return face;
    }

    private Face Work(int h)
    {
        var face = new Face { Sides = [h, _next[h], _next[_next[h]]] };
        for (var s = 0; s < 3; s++)
        {
            face.First[s] = face.Ports.Count;
            face.Ports.Add((_origin[face.Sides[s]], null));
            for (var i = 0; i < CountOn(face.Sides[s] >> 1); i++) face.Ports.Add((null, Crossing(face.Sides[s], i)));
        }
        face.First[3] = face.Ports.Count;
        if (face.Ports.Count == 3)
        {
            face.RegionAfter = [0, 0, 0];
            foreach (var c in face.CornerRegions) c.Add(0);
            return face;
        }

        var partner = new int[face.Ports.Count];
        for (var s = 0; s < 3; s++)
            for (var i = face.First[s] + 1; i < face.First[s + 1]; i++)
                partner[i] = Partner(face.Ports[i].Node!, face.Sides[s]) is { } to ? PortOf(face, to) : -1;
        face.RegionAfter = new int[face.Ports.Count];
        var open = new Stack<int>();
        var region = 0;
        void Open(int i, int j)
        {
            face.Pieces.Add((face.Ports[Math.Max(i, j)].Node?.Band ?? face.Ports[Math.Min(i, j)].Node!.Band, region, End(i, j), End(j, i)));
            open.Push(region);
            region = face.Pieces.Count;
        }
        Node End(int i, int other)
        {
            if (face.Ports[i].Node is { } n) return n;
            var o = face.Ports[other].Node!;
            return o.Next is { Edge: < 0 } next && ReferenceEquals(next.Vertex, face.Ports[i].Corner) ? next : o.Prev!;
        }
        for (var i = 0; i < face.Ports.Count; i++)
        {
            var corner = i == face.First[0] ? 0 : i == face.First[1] ? 1 : i == face.First[2] ? 2 : -1;
            if (corner >= 0)
            {
                face.CornerRegions[corner].Add(region);
                for (var j = 0; j < i; j++) if (face.Ports[j].Node is not null && partner[j] == i) { region = open.Pop(); face.CornerRegions[corner].Add(region); }
                for (var j = face.Ports.Count - 1; j > i; j--) if (face.Ports[j].Node is not null && partner[j] == i) { Open(i, j); face.CornerRegions[corner].Add(region); }
            }
            else if (partner[i] > i) Open(i, partner[i]);
            else if (partner[i] >= 0) region = open.Pop();
            face.RegionAfter[i] = region;
        }
        return face;
    }

    // Whether everything is as it should be; for the tests.
    public string? Check()
    {
        for (var h = 0; h < _next.Count; h++)
        {
            if (_origin[h] is null) continue;
            if (_next[h] < 0) continue;
            if (_next[_next[_next[h]]] != h) return $"half-edge {h} is on no triangle";
            if (!ReferenceEquals(_origin[_next[h]], _origin[h ^ 1])) return $"half-edge {h} leads elsewhere than the next starts";
            if (Side(_origin[h], _origin[h ^ 1], Apex(h)) <= 0) return $"the triangle at half-edge {h} is flat or turned over";
            var face = Look(h);
            if (face.RegionAfter[^1] != 0) return $"bands cross in the triangle at half-edge {h}";
            for (var i = 0; i < CountOn(h >> 1); i++)
                if (Partner(Crossing(h, i), h) is null) return $"a band stops at half-edge {h}";
        }
        foreach (var v in _vertices.Values) if (v.Gone || !ReferenceEquals(_origin[v.Edge], v)) return "a point has lost its edge";
        return null;
    }
}
