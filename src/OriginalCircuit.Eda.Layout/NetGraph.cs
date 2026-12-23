using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// One net's copper as ways to go: pads and vias are places, tracks run between the places where something meets them, and
// a pour joins all that touches it.
internal sealed class NetGraph
{
    public sealed class Node(Pt at, object? source)
    {
        public Pt At { get; } = at;
        public object? Source { get; } = source;          // a pad or a via; null for a place on a track
        public List<Way> Ways { get; } = [];
        public List<CopperShape> Pours { get; } = [];     // the poured copper it touches
    }

    // Width is the track's; zero inside a pad or a via, and infinite across a pour.
    public readonly record struct Way(Node To, double Length, double Width, int Layer, object? Source);

    public readonly record struct Reached(double Length, double Narrowest, Node? From, Way By);

    private readonly Dictionary<CopperShape, List<Node>> _poured = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, Node> _places = new(ReferenceEqualityComparer.Instance);

    public IReadOnlyDictionary<object, Node> Places => _places;
    public IReadOnlyCollection<CopperShape> Pours => _poured.Keys;
    public IReadOnlyList<Node> Touching(CopperShape pour) => _poured[pour];

    // Every place, numbered in an order that is the same each time.
    public IReadOnlyList<Node> Nodes { get; }
    private readonly Dictionary<Node, int> _numbers = new();
    public int NumberOf(Node node) => _numbers[node];

    public NetGraph(LayoutBoard board, string net, Func<CopperShape, bool>? leaveOut = null)
    {
        var shapes = board.ByNet[net].Where(s => !s.IsBareHole && leaveOut?.Invoke(s) != true).ToList();
        var index = new ShapeIndex(LayoutBoard.Millimetre);
        foreach (var s in shapes) index.Add(s);
        foreach (var s in shapes)
            if (s.Source is IPcbPad p) _places.TryAdd(p, new Node(Pt.Of(p.Location), p));
            else if (s.Source is IPcbVia v) _places.TryAdd(v, new Node(Pt.Of(v.Location), v));

        // Where along each track something meets it.
        var tracks = shapes.Where(s => s.Lines.Length > 0 && !_places.ContainsKey(s.Source) && s.Zone is null).ToList();
        var stops = tracks.ToDictionary(t => t, _ => new List<(double Along, Node Node)>(), (IEqualityComparer<CopperShape>)ReferenceEqualityComparer.Instance);
        Node StopAt(CopperShape track, int line, Pt at)
        {
            double along = 0;
            for (var i = 0; i < line; i++) along += Length(track.Lines[i].A, track.Lines[i].B);
            along += Length(track.Lines[line].A, at);
            foreach (var s in stops[track]) if (Math.Abs(s.Along - along) < 1) return s.Node;
            var node = new Node(at, null);
            stops[track].Add((along, node));
            return node;
        }
        var number = new Dictionary<CopperShape, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < shapes.Count; i++) number[shapes[i]] = i;
        foreach (var t in tracks)
        {
            StopAt(t, 0, t.Lines[0].A);
            StopAt(t, t.Lines.Length - 1, t.Lines[^1].B);
            foreach (var o in index.Near(t, 1).ToList())
            {
                if (ReferenceEquals(o.Source, t.Source)) continue;
                var isTrack = stops.ContainsKey(o);
                if (isTrack && number[o] < number[t]) continue;
                if (CopperShape.Gap(t, o, t.Slack + o.Slack + 1).Gap > t.Slack + o.Slack + 1) continue;
                if (_places.TryGetValue(o.Source, out var place))
                {
                    var (line, at) = Nearest(t, place.At);
                    Join(StopAt(t, line, at), place, 0, t.Layer);
                }
                else if (isTrack)
                {
                    var best = (D: double.MaxValue, L1: 0, L2: 0, A: default(Pt), B: default(Pt));
                    for (var i = 0; i < t.Lines.Length; i++)
                        for (var j = 0; j < o.Lines.Length; j++)
                        {
                            var (d, a, b) = CopperShape.SegmentDistance(t.Lines[i].A, t.Lines[i].B, o.Lines[j].A, o.Lines[j].B);
                            if (d < best.D) best = (d, i, j, a, b);
                        }
                    // Tracks that meet in a pad or via are joined by it, so that the way goes through it.
                    if (index.Near(t.Layer, best.A.X, best.A.Y, best.A.X, best.A.Y).ToList().Any(p => _places.ContainsKey(p.Source) && Holds(p, best.A) && Holds(p, best.B))) continue;
                    Join(StopAt(t, best.L1, best.A), StopAt(o, best.L2, best.B), Math.Min(t.Radius, o.Radius) * 2, t.Layer);
                }
                else
                {
                    // Copper poured or drawn as an area: the track's ends in it, or else the place where they meet.
                    var ends = new[] { (0, t.Lines[0].A), (t.Lines.Length - 1, t.Lines[^1].B) }
                        .Where(e => CopperShape.Gap(new CopperShape { Source = t, Kind = t.Kind, Layer = t.Layer, Lines = [(e.Item2, e.Item2)], Radius = t.Radius }.Measure(), o, 2).Gap <= t.Slack + o.Slack + 1).ToList();
                    foreach (var (line, at) in ends) Pour(StopAt(t, line, at), o);
                    if (ends.Count == 0)
                    {
                        var (line, at) = Nearest(t, CopperShape.Gap(t, o, 2).At);
                        Pour(StopAt(t, line, at), o);
                    }
                }
            }
        }
        foreach (var (t, list) in stops)
        {
            list.Sort((a, b) => a.Along.CompareTo(b.Along));
            for (var i = 1; i < list.Count; i++)
            {
                var length = list[i].Along - list[i - 1].Along;
                list[i - 1].Node.Ways.Add(new Way(list[i].Node, length, t.Radius * 2, t.Layer, t.Source));
                list[i].Node.Ways.Add(new Way(list[i - 1].Node, length, t.Radius * 2, t.Layer, t.Source));
            }
        }

        // Pads and vias on each other and in poured copper.
        foreach (var s in shapes)
        {
            if (!_places.TryGetValue(s.Source, out var here)) continue;
            foreach (var o in index.Near(s, 1).ToList())
            {
                if (ReferenceEquals(o.Source, s.Source) || stops.ContainsKey(o) || CopperShape.Gap(s, o, s.Slack + o.Slack + 1).Gap > s.Slack + o.Slack + 1) continue;
                if (!_places.TryGetValue(o.Source, out var there)) Pour(here, o);
                else if (number[o] > number[s] && here.Ways.All(w => !ReferenceEquals(w.To, there))) Join(here, there, 0, s.Layer);
            }
        }

        // Planes have no shapes of their own.
        foreach (var (layer, name) in board.Planes)
        {
            if (!string.Equals(name, net, StringComparison.OrdinalIgnoreCase)) continue;
            var plane = new CopperShape { Source = this, Kind = PcbScopeTest.Zone, Layer = layer, Net = net };
            foreach (var h in board.Holes)
                if (h.IsPlated && h.Layers.Contains(layer) && _places.TryGetValue(h.Source, out var node)) Pour(node, plane);
        }
        Nodes = _places.Values.Concat(stops.Values.SelectMany(l => l.Select(s => s.Node))).ToList();
        foreach (var node in Nodes) _numbers[node] = _numbers.Count;
    }

    private static bool Holds(CopperShape place, Pt p) =>
        CopperShape.Gap(new CopperShape { Source = place, Kind = place.Kind, Layer = place.Layer, Lines = [(p, p)] }.Measure(), place, 1).Gap <= 0;

    private void Pour(Node node, CopperShape area)
    {
        if (node.Pours.Contains(area)) return;
        node.Pours.Add(area);
        if (!_poured.TryGetValue(area, out var list)) _poured[area] = list = [];
        list.Add(node);
    }

    private static void Join(Node a, Node b, double width, int layer)
    {
        var length = Length(a.At, b.At);
        a.Ways.Add(new Way(b, length, width, layer, null));
        b.Ways.Add(new Way(a, length, width, layer, null));
    }

    public static double Length(Pt a, Pt b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static (int Line, Pt At) Nearest(CopperShape track, Pt p)
    {
        var best = (Line: 0, At: track.Lines[0].A, D: double.MaxValue);
        for (var i = 0; i < track.Lines.Length; i++)
        {
            var q = CopperShape.Closest(p, track.Lines[i].A, track.Lines[i].B);
            var d = Length(p, q);
            if (d < best.D) best = (i, q, d);
        }
        return (best.Line, best.At);
    }

    // The shortest way to every place from one; or, for a current, the way whose narrowest track is widest, and of those the shortest.
    public Dictionary<Node, Reached> From(Node start, bool widest = false)
    {
        var done = new Dictionary<Node, Reached>();
        var best = new Dictionary<Node, Reached> { [start] = new(0, double.PositiveInfinity, null, default) };
        var queue = new PriorityQueue<Node, (double, double)>();
        queue.Enqueue(start, default);
        while (queue.TryDequeue(out var node, out _))
        {
            if (done.ContainsKey(node)) continue;
            var here = done[node] = best[node];
            void Try(Way way)
            {
                if (done.ContainsKey(way.To)) return;
                var reached = new Reached(here.Length + way.Length, way.Width > 0 ? Math.Min(here.Narrowest, way.Width) : here.Narrowest, node, way);
                if (best.TryGetValue(way.To, out var known) && (widest
                        ? known.Narrowest > reached.Narrowest || known.Narrowest == reached.Narrowest && known.Length <= reached.Length
                        : known.Length <= reached.Length)) return;
                best[way.To] = reached;
                queue.Enqueue(way.To, widest ? (-reached.Narrowest, reached.Length) : (reached.Length, 0));
            }
            foreach (var way in node.Ways) Try(way);
            foreach (var pour in node.Pours)
                foreach (var other in _poured[pour])
                    if (!ReferenceEquals(other, node)) Try(new Way(other, Length(node.At, other.At), double.PositiveInfinity, pour.Layer, pour.Source));
        }
        return done;
    }
}
