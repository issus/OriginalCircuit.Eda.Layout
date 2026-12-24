using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// A point in raw board units (doubles, so arcs and offsets keep their fractions).
internal readonly record struct Pt(double X, double Y)
{
    public static Pt Of(CoordPoint p) => new(p.X.ToRaw(), p.Y.ToRaw());
    public CoordPoint ToCoordPoint() => new(Coord.FromRaw(checked((int)Math.Round(X))), Coord.FromRaw(checked((int)Math.Round(Y))));
    public static Pt operator +(Pt a, Pt b) => new(a.X + b.X, a.Y + b.Y);
    public static Pt operator -(Pt a, Pt b) => new(a.X - b.X, a.Y - b.Y);
    public static Pt operator *(Pt a, double k) => new(a.X * k, a.Y * k);
    public static Pt Lerp(Pt a, Pt b, double t) => new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
    public Pt Rotate(double degrees)
    {
        if (degrees == 0) return this;
        var r = degrees * Math.PI / 180;
        double c = Math.Cos(r), s = Math.Sin(r);
        return new Pt(X * c - Y * s, X * s + Y * c);
    }
}

// A filled area: an outer ring with holes (rings without a repeated closing vertex).
internal sealed class CopperArea
{
    public CopperArea(Pt[] outer, Pt[][]? holes = null)
    {
        Outer = outer;
        Holes = holes ?? [];
        var edges = new List<(Pt, Pt)>();
        foreach (var ring in Holes.Prepend(Outer))
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
                edges.Add((ring[j], ring[i]));
        Edges = edges.ToArray();
        (_minX, _minY, MaxX, _maxY) = (Outer.Min(q => q.X), Outer.Min(q => q.Y), Outer.Max(q => q.X), Outer.Max(q => q.Y));
        if (Edges.Length > 16) _index = new EdgeGrid(Edges);
    }

    private double MaxX { get; }
    private readonly double _minX, _minY, _maxY;

    // Whether a shape comes within reach of the box round this area.
    public bool IsNear(CopperShape s, double reach) => s.MinX <= MaxX + reach && s.MaxX >= _minX - reach && s.MinY <= _maxY + reach && s.MaxY >= _minY - reach;

    public Pt[] Outer { get; }
    public Pt[][] Holes { get; }
    public (Pt A, Pt B)[] Edges { get; }
    private readonly EdgeGrid? _index;

    public bool Contains(Pt p)
    {
        if (_index is null) return InRing(Outer, p) && !Holes.Any(h => InRing(h, p));
        // Count the edges (outer and holes alike) a ray to the right crosses, looking only at those near it.
        var inside = false;
        foreach (var (a, b) in _index.Query(p.X, p.Y, MaxX, p.Y))
            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        return inside;
    }

    // The stretches of rows, a pitch apart from y0 up, that are inside.
    public IEnumerable<(int Row, double From, double To)> Rows(double y0, double pitch, int count)
    {
        var rows = new List<double>?[count];
        foreach (var (a, b) in Edges)
        {
            if (a.Y == b.Y) continue;
            var from = Math.Max(0, (int)Math.Ceiling((Math.Min(a.Y, b.Y) - y0) / pitch));
            var to = Math.Min(count - 1, (int)Math.Ceiling((Math.Max(a.Y, b.Y) - y0) / pitch) - 1);
            for (var y = from; y <= to; y++) (rows[y] ??= []).Add(a.X + (b.X - a.X) * (y0 + y * pitch - a.Y) / (b.Y - a.Y));
        }
        for (var y = 0; y < count; y++)
        {
            if (rows[y] is not { } xs) continue;
            xs.Sort();
            for (var i = 0; i + 1 < xs.Count; i += 2) yield return (y, xs[i], xs[i + 1]);
        }
    }

    // How near a shape's copper comes to this area's edges, looking no further than reach (beyond, MaxValue).
    public (double Gap, Pt At) GapToEdges(CopperShape shape, double reach)
    {
        var limit = reach + shape.Radius;
        var best = (Gap: double.MaxValue, At: default(Pt));
        foreach (var (p, q) in shape.Lines.Concat(shape.Areas.SelectMany(a => a.Edges)))
            foreach (var (a, b) in EdgesNear(Math.Min(p.X, q.X) - limit, Math.Min(p.Y, q.Y) - limit, Math.Max(p.X, q.X) + limit, Math.Max(p.Y, q.Y) + limit))
            {
                var (d, pa, pb) = CopperShape.SegmentDistance(p, q, a, b);
                if (d - shape.Radius < best.Gap) best = (d - shape.Radius, new Pt((pa.X + pb.X) / 2, (pa.Y + pb.Y) / 2));
            }
        return best;
    }

    // The edges that may come within reach of a box (all of them, for a small area).
    public IEnumerable<(Pt A, Pt B)> EdgesNear(double minX, double minY, double maxX, double maxY) =>
        _index is null ? Edges : _index.Query(minX, minY, maxX, maxY);

    public static bool InRing(Pt[] ring, Pt p)
    {
        var inside = false;
        for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            if ((ring[i].Y > p.Y) != (ring[j].Y > p.Y)
                && p.X < (ring[j].X - ring[i].X) * (p.Y - ring[i].Y) / (ring[j].Y - ring[i].Y) + ring[i].X)
                inside = !inside;
        return inside;
    }

    // A uniform grid of buckets over a large area's edges, so a nearby shape looks at the few edges near it.
    private sealed class EdgeGrid
    {
        private readonly (Pt A, Pt B)[] _edges;
        private readonly List<int>[] _cells;
        private readonly int _n;
        private readonly double _x0, _y0, _cw, _ch;
        private readonly int[] _stamp;
        private int _query;

        public EdgeGrid((Pt A, Pt B)[] edges)
        {
            _edges = edges;
            _stamp = new int[edges.Length];
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var (a, b) in edges)
            {
                minX = Math.Min(minX, Math.Min(a.X, b.X)); maxX = Math.Max(maxX, Math.Max(a.X, b.X));
                minY = Math.Min(minY, Math.Min(a.Y, b.Y)); maxY = Math.Max(maxY, Math.Max(a.Y, b.Y));
            }
            _n = Math.Clamp((int)Math.Sqrt(edges.Length / 2.0), 2, 256);
            _x0 = minX; _y0 = minY;
            _cw = Math.Max(1, (maxX - minX) / _n); _ch = Math.Max(1, (maxY - minY) / _n);
            _cells = new List<int>[_n * _n];
            for (var e = 0; e < edges.Length; e++)
            {
                var (a, b) = edges[e];
                var (c0, r0, c1, r1) = Span(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
                for (var r = r0; r <= r1; r++)
                    for (var c = c0; c <= c1; c++)
                        (_cells[r * _n + c] ??= new List<int>()).Add(e);
            }
        }

        private (int, int, int, int) Span(double minX, double minY, double maxX, double maxY) =>
            (Math.Clamp((int)((minX - _x0) / _cw), 0, _n - 1), Math.Clamp((int)((minY - _y0) / _ch), 0, _n - 1),
             Math.Clamp((int)((maxX - _x0) / _cw), 0, _n - 1), Math.Clamp((int)((maxY - _y0) / _ch), 0, _n - 1));

        public IEnumerable<(Pt A, Pt B)> Query(double minX, double minY, double maxX, double maxY)
        {
            var stamp = ++_query;
            var (c0, r0, c1, r1) = Span(minX, minY, maxX, maxY);
            for (var r = r0; r <= r1; r++)
                for (var c = c0; c <= c1; c++)
                    if (_cells[r * _n + c] is { } cell)
                        foreach (var e in cell)
                            if (_stamp[e] != stamp)
                            {
                                _stamp[e] = stamp;
                                yield return _edges[e];
                            }
        }
    }
}

// One primitive's copper on one layer: lines (a point is a zero-length line) and filled areas, grown by a radius.
// A track is its centre line grown by half its width; a rounded-rectangle pad its inner rectangle grown by the corner
// radius. Distances between shapes are exact for that form.
internal sealed class CopperShape
{
    public required object Source { get; init; }        // the board's object, or the route it is part of
    public required PcbScopeTest Kind { get; init; }
    public required int Layer { get; init; }
    public string? Net { get; init; }
    public IPcbComponent? Component { get; init; }
    public IPcbZone? Zone { get; init; }
    public bool IsBareHole { get; init; }                // a hole with no copper round it here: nothing may cross it, its own net included
    public bool IsDrill { get; init; }                   // the hole of something that does have copper here, by itself
    public int Rules = -1;                               // what the clearance rules see of it (see BoardRules)
    public int HoleRules = -1;                           // and of the hole through it
    public int Stamp;                                    // the last index query that met it
    public (Pt A, Pt B)[] Lines { get; init; } = [];
    public CopperArea[] Areas { get; init; } = [];
    public double Radius { get; init; }
    public double Slack { get; init; }                   // how far the stored shape may stray inside the true one (flattened arcs)
    public double MinX { get; private set; }
    public double MinY { get; private set; }
    public double MaxX { get; private set; }
    public double MaxY { get; private set; }

    // The hole drilled through this copper: a line, for a slot, and how far it reaches from that.
    public (Pt A, Pt B, double Radius)? Hole { get; init; }

    // The least copper round that hole; null for what has none.
    public double? Ring { get => _ring ??= Hole is { } h ? Math.Max(0, Math.Min(Within(h.A), Within(h.B)) - h.Radius) : null; init => _ring = value; }
    private double? _ring;

    // That hole as a shape of its own.
    public CopperShape? Drill => Hole is not { } h ? null : _drill ??= new CopperShape
    {
        Source = Source, Kind = Kind, Layer = Layer, Net = Net, Component = Component, IsBareHole = true, IsDrill = true, Lines = [(h.A, h.B)], Radius = h.Radius,
    }.Measure();
    private CopperShape? _drill;

    // How far a place is inside this copper's edge; less than nothing outside it.
    private double Within(Pt p) => Lines.Select(l => Radius - SegmentDistance(p, p, l.A, l.B).D)
        .Concat(Areas.Select(a => (a.Contains(p) ? 1 : -1) * a.Edges.Min(e => SegmentDistance(p, p, e.A, e.B).D) + Radius)).DefaultIfEmpty(0).Max();

    public CopperShape Measure()
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        void Add(Pt p) { minX = Math.Min(minX, p.X); minY = Math.Min(minY, p.Y); maxX = Math.Max(maxX, p.X); maxY = Math.Max(maxY, p.Y); }
        foreach (var (a, b) in Lines) { Add(a); Add(b); }
        foreach (var area in Areas) foreach (var p in area.Outer) Add(p);
        (MinX, MinY, MaxX, MaxY) = (minX - Radius, minY - Radius, maxX + Radius, maxY + Radius);
        return this;
    }

    // Points of this shape's core that tell whether it lies inside another's area: line ends and area vertices.
    private IEnumerable<Pt> Probes()
    {
        foreach (var (a, b) in Lines) { yield return a; yield return b; }
        foreach (var area in Areas) yield return area.Outer[0];
    }

    // The gap between two shapes' copper (negative or zero where they touch) and the nearest points, looking no
    // further than a gap of `reach`: farther apart, the gap returned is only known to be more than reach.
    public static (double Gap, Pt At) Gap(CopperShape a, CopperShape b, double reach)
    {
        var limit = reach + a.Radius + b.Radius;   // the core distance beyond which nothing matters
        foreach (var p in a.Probes())
            foreach (var area in b.Areas)
                if (area.Contains(p)) return (-b.Radius - a.Radius, p);
        foreach (var p in b.Probes())
            foreach (var area in a.Areas)
                if (area.Contains(p)) return (-b.Radius - a.Radius, p);

        var best = double.MaxValue;
        Pt at = default;
        foreach (var (p1, q1) in a.CoreEdges(b, limit))
        {
            foreach (var (p2, q2) in b.CoreEdgesNear(p1, q1, limit))
            {
                var (d, pa, pb) = SegmentDistance(p1, q1, p2, q2);
                if (d < best)
                {
                    best = d;
                    at = new Pt((pa.X + pb.X) / 2, (pa.Y + pb.Y) / 2);
                    if (d == 0) return (-a.Radius - b.Radius, at);
                }
            }
        }
        return (best - a.Radius - b.Radius, at);
    }

    // This shape's lines and the edges of its areas that come near the other shape's box.
    private IEnumerable<(Pt A, Pt B)> CoreEdges(CopperShape other, double limit)
    {
        foreach (var line in Lines) yield return line;
        foreach (var area in Areas)
            foreach (var e in area.EdgesNear(other.MinX + other.Radius - limit, other.MinY + other.Radius - limit,
                         other.MaxX - other.Radius + limit, other.MaxY - other.Radius + limit))
                yield return e;
    }

    private IEnumerable<(Pt A, Pt B)> CoreEdgesNear(Pt p, Pt q, double limit)
    {
        foreach (var line in Lines) yield return line;
        foreach (var area in Areas)
            foreach (var e in area.EdgesNear(Math.Min(p.X, q.X) - limit, Math.Min(p.Y, q.Y) - limit, Math.Max(p.X, q.X) + limit, Math.Max(p.Y, q.Y) + limit))
                yield return e;
    }

    // The distance between two segments and the nearest point on each (zero where they cross).
    public static (double D, Pt A, Pt B) SegmentDistance(Pt p1, Pt q1, Pt p2, Pt q2)
    {
        var d1 = q1 - p1;
        var d2 = q2 - p2;
        if (Cross(d1, p2 - p1) * Cross(d1, q2 - p1) < 0 && Cross(d2, p1 - p2) * Cross(d2, q1 - p2) < 0)
        {
            var t = Cross(p2 - p1, d2) / Cross(d1, d2);
            var x = p1 + d1 * t;
            return (0, x, x);
        }
        var best = (D: double.MaxValue, A: p1, B: p2);
        void Try(Pt point, Pt a, Pt b, bool pointOnFirst)
        {
            var closest = Closest(point, a, b);
            var d = Math.Sqrt((point.X - closest.X) * (point.X - closest.X) + (point.Y - closest.Y) * (point.Y - closest.Y));
            if (d < best.D) best = pointOnFirst ? (d, point, closest) : (d, closest, point);
        }
        Try(p1, p2, q2, true);
        Try(q1, p2, q2, true);
        Try(p2, p1, q1, false);
        Try(q2, p1, q1, false);
        return best;
    }

    private static double Cross(Pt a, Pt b) => a.X * b.Y - a.Y * b.X;

    public static Pt Closest(Pt p, Pt a, Pt b)
    {
        var d = b - a;
        var l = d.X * d.X + d.Y * d.Y;
        if (l == 0) return a;
        var t = Math.Clamp(((p.X - a.X) * d.X + (p.Y - a.Y) * d.Y) / l, 0, 1);
        return a + d * t;
    }
}
