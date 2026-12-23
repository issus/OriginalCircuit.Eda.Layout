using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What to reckon a current with.</summary>
public sealed record CurrentOptions
{
    /// <summary>How much warmer the copper may get, in kelvins.</summary>
    public double TemperatureRise { get; init; } = 10;

    /// <summary>The copper's thickness where the stackup does not give it.</summary>
    public Coord CopperThickness { get; init; } = Coord.FromMm(0.035);

    /// <summary>The thickness of the copper in a plated hole.</summary>
    public Coord ViaPlating { get; init; } = Coord.FromMm(0.02);

    /// <summary>How finely to look at poured copper; coarser where there is very much of it.</summary>
    public Coord Resolution { get; init; } = Coord.FromMm(0.1);
}

/// <summary>A place that limits a current.</summary>
/// <param name="Object">The track, arc or via; the poured copper for a neck in it.</param>
/// <param name="Layer">The layer's id; null for a via.</param>
/// <param name="At">Where it is.</param>
/// <param name="Width">How wide the copper is there; a via's hole.</param>
/// <param name="Capacity">What it can carry, in amperes.</param>
/// <param name="Description">The same in words.</param>
public sealed record CurrentLimit(object? Object, int? Layer, CoordPoint At, Coord Width, double Capacity, string Description);

/// <summary>How a current gets from one part to another.</summary>
/// <param name="Net">The net.</param>
/// <param name="From">Where it comes from.</param>
/// <param name="To">Where it goes.</param>
/// <param name="Current">What was asked, in amperes.</param>
/// <param name="Capacity">What all the copper between the two can carry together; no more than twice what was asked is looked for.</param>
/// <param name="Limits">The narrowest place: all the tracks, vias and necks of pours that side by side carry the capacity. Empty where twice what was asked goes through.</param>
public sealed record CurrentPath(string Net, string From, string To, double Current, double Capacity, IReadOnlyList<CurrentLimit> Limits)
{
    /// <summary>Whether the copper can carry the current.</summary>
    public bool IsEnough => Capacity >= Current * 0.999;

    /// <summary>The narrowest track on the best single way; null when it goes through pads, vias and pours alone, or there is none.</summary>
    public Coord? NarrowestTrack { get; init; }

    /// <summary>How many vias are on that way, one after the other.</summary>
    public int Vias { get; init; }
}

/// <summary>
/// Checks whether a net's copper can carry a current. Tracks, vias and pours side by side count together, and a pour is only
/// as good as its narrowest neck. Capacities are by IPC-2221.
/// </summary>
public static class CurrentCheck
{
    /// <summary>Checks the ways from one part to the others on a net.</summary>
    /// <param name="board">The board.</param>
    /// <param name="net">The net.</param>
    /// <param name="current">The current, in amperes.</param>
    /// <param name="from">The pads it comes from; null for those of the part with the most pad area on the net, decoupling capacitors aside.</param>
    /// <param name="to">
    /// The pads it goes to, all together; null to check each other part by itself, less those with two pads of which one is on
    /// ground, such as decoupling capacitors.
    /// </param>
    /// <param name="options">What to reckon with; null for the defaults.</param>
    /// <returns>One answer for each place it goes to, the worst first.</returns>
    public static IReadOnlyList<CurrentPath> Run(IPcbDocument board, string net, double current, IReadOnlyCollection<IPcbPad>? from = null, IReadOnlyCollection<IPcbPad>? to = null, CurrentOptions? options = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(current);
        var layout = new LayoutBoard(board, new BoardRules(board));
        bool OnNet(IPcbPad p) => string.Equals(p.NetName, net, StringComparison.OrdinalIgnoreCase);
        var parts = board.Components.Select(c => (Name: c.Designator ?? c.Name, Part: c, Pads: c.Pads.Where(OnNet).ToList())).Where(c => c.Pads.Count > 0).ToList();
        // A part between the net and ground, such as a decoupling capacitor, is neither where a current comes from nor where it goes.
        bool IsToGround((string Name, IPcbComponent Part, List<IPcbPad> Pads) c) =>
            c.Part.Pads.Count == 2 && c.Part.Pads.Any(p => p.NetName is { } other && !OnNet(p) && layout.Rules.RoleOf(other) == NetRole.Ground);
        var name = "the pads given";
        if (from is null)
        {
            var best = parts.OrderBy(IsToGround).ThenByDescending(c => c.Pads.Sum(p => p.Bounds.Width.ToMm() * p.Bounds.Height.ToMm())).FirstOrDefault();
            if (best.Pads is null) throw new ArgumentException($"No part has a pad on {net}.", nameof(net));
            (from, name) = (best.Pads, best.Name);
        }
        else if (parts.Where(c => c.Pads.Any(from.Contains)).ToList() is [var only]) name = only.Name;
        var ends = to is not null ? [(Name: parts.Where(c => c.Pads.Any(to.Contains)).ToList() is [var target] ? target.Name : "the pads given", Pads: to.ToList())]
            : parts.Where(c => !c.Pads.Any(from.Contains) && !IsToGround(c))
                .Select(c => (c.Name, c.Pads)).ToList();
        var flow = new CopperFlow(layout, net, current, options ?? new CurrentOptions());
        return ends.Select(e => flow.Between(from, e.Pads, name, e.Name)).OrderBy(p => p.Capacity).ThenBy(p => p.To, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private const double SquareMils = 1 / (0.0254 * 0.0254);

    private static double Thickness(LayoutBoard board, int layer, CurrentOptions options) =>
        board.Board.Stackup.FirstOrDefault(s => s.Layer == layer && s.Thickness > Coord.Zero)?.Thickness.ToMm() ?? options.CopperThickness.ToMm();

    private static double Factor(bool outside, CurrentOptions options) => (outside ? 0.048 : 0.024) * Math.Pow(options.TemperatureRise, 0.44);

    private static bool IsOutside(LayoutBoard board, int layer) => layer == board.Copper[0].Id || layer == board.Copper[^1].Id;

    // How wide copper has to be for a current, in raw units.
    internal static double WidthFor(LayoutBoard board, double amperes, int layer, CurrentOptions options) =>
        Math.Pow(amperes / Factor(IsOutside(board, layer), options), 1 / 0.725) / SquareMils / Thickness(board, layer, options) * LayoutBoard.Millimetre;

    // What a track of a width in raw units carries, in amperes.
    internal static double TrackCarries(LayoutBoard board, double width, int layer, CurrentOptions options) =>
        Factor(IsOutside(board, layer), options) * Math.Pow(width / LayoutBoard.Millimetre * Thickness(board, layer, options) * SquareMils, 0.725);

    // What a via carries, in amperes.
    internal static double ViaCarries(Coord hole, CurrentOptions options)
    {
        var plating = options.ViaPlating.ToMm();
        return Factor(true, options) * Math.Pow(Math.PI * (hole.ToMm() - plating) * plating * SquareMils, 0.725);
    }

    // A net's copper as pipes. Pads and vias are places, each layer of a via its own, and pours a fine mesh.
    private sealed class CopperFlow
    {
        private readonly LayoutBoard _board;
        private readonly string _net;
        private readonly double _current;
        private readonly CurrentOptions _options;
        private readonly NetGraph _graph;
        private readonly Dictionary<(NetGraph.Node, int), int> _nodes = new();
        private readonly Dictionary<NetGraph.Node, List<int>> _layersOf = new();
        private readonly List<Mesh> _meshes = [];
        private readonly List<int> _first = [];                  // of each node, its first pipe
        private readonly List<int> _to = [], _next = [];         // pipes lie in pairs, one each way
        private readonly List<double> _size = [];
        private readonly Dictionary<int, CurrentLimit> _named = new();

        private sealed record Mesh(CopperShape Shape, CopperArea Area, int Layer, double X0, double Y0, double Pitch, int Width, int Height, int[] Node);

        public CopperFlow(LayoutBoard board, string net, double current, CurrentOptions options)
        {
            (_board, _net, _current, _options) = (board, net, current, options);
            _graph = new NetGraph(board, net);
            foreach (var node in _graph.Nodes) AddWays(node);
            foreach (var (node, layers) in _layersOf.ToList()) AddBarrel(node, layers);
            foreach (var pour in _graph.Pours) AddPour(pour);
            JoinMeshes();
        }

        private int NewNode()
        {
            _first.Add(-1);
            return _first.Count - 1;
        }

        private int NodeOf(NetGraph.Node node, int layer)
        {
            if (_nodes.TryGetValue((node, layer), out var known)) return known;
            if (!_layersOf.TryGetValue(node, out var layers)) _layersOf[node] = layers = [];
            layers.Add(layer);
            return _nodes[(node, layer)] = NewNode();
        }

        // Copper lets current through either way.
        private int Pipe(int a, int b, double size)
        {
            foreach (var (from, to) in new[] { (a, b), (b, a) })
            {
                _to.Add(to);
                _size.Add(size);
                _next.Add(_first[from]);
                _first[from] = _to.Count - 1;
            }
            return _to.Count - 2;
        }

        private double Thickness(int layer) => CurrentCheck.Thickness(_board, layer, _options);

        private double Factor(bool outside) => CurrentCheck.Factor(outside, _options);

        private bool IsOutside(int layer) => CurrentCheck.IsOutside(_board, layer);

        // What a track carries, and how wide one has to be.
        private double Carries(double width, int layer) => TrackCarries(_board, width, layer, _options);

        private double WidthFor(double amperes, int layer) => CurrentCheck.WidthFor(_board, amperes, layer, _options);

        private double ViaCarries(Coord hole) => CurrentCheck.ViaCarries(hole, _options);

        private void AddWays(NetGraph.Node node)
        {
            foreach (var way in node.Ways)
            {
                // Each way is in the list of both its ends.
                if (_graph.NumberOf(way.To) < _graph.NumberOf(node)) continue;
                int a = NodeOf(node, way.Layer), b = NodeOf(way.To, way.Layer);
                var limited = way.Width > 0 && !double.IsInfinity(way.Width) && way.Source is not null;
                var size = limited ? Carries(way.Width, way.Layer) : double.PositiveInfinity;
                var pipe = Pipe(a, b, size);
                if (!limited) continue;
                var width = Coord.FromRaw((int)Math.Round(way.Width));
                var at = ((node.At + way.To.At) * 0.5).ToCoordPoint();
                _named[pipe] = _named[pipe + 1] = new CurrentLimit(way.Source, way.Layer, at, width, size, $"a track {width.ToMm():0.###} mm wide on {_board.LayerName(way.Layer)}, for {Coord.FromRaw((int)Math.Round(way.Length)).ToMm():0.##} mm");
            }
            foreach (var pour in node.Pours) NodeOf(node, pour.Layer);
        }

        private void AddBarrel(NetGraph.Node node, List<int> layers)
        {
            var order = layers.OrderBy(l => _board.Copper.FindIndex(c => c.Id == l)).ToList();
            // The pin in a pad's hole carries far more than its plating.
            var size = node.Source is IPcbVia via ? ViaCarries(via.HoleSize) : double.PositiveInfinity;
            for (var i = 1; i < order.Count; i++)
            {
                var pipe = Pipe(_nodes[(node, order[i - 1])], _nodes[(node, order[i])], size);
                if (node.Source is IPcbVia v)
                    _named[pipe] = _named[pipe + 1] = new CurrentLimit(v, null, v.Location, v.HoleSize, size, $"a via with a hole of {v.HoleSize.ToMm():0.###} mm");
            }
        }

        private void AddPour(CopperShape pour)
        {
            var touching = _graph.Touching(pour);
            if (pour.Areas.Length == 0)
            {
                // A plane: all of the layer.
                var all = NewNode();
                foreach (var node in touching) Pipe(NodeOf(node, pour.Layer), all, double.PositiveInfinity);
                return;
            }
            var made = pour.Areas.Select(a => MeshOf(pour, a)).ToList();
            _meshes.AddRange(made);
            foreach (var node in touching)
            {
                var here = NodeOf(node, pour.Layer);
                CopperShape Disc(double radius) => new CopperShape { Source = this, Kind = PcbScopeTest.Track, Layer = pour.Layer, Lines = [(node.At, node.At)], Radius = radius }.Measure();
                // A current spreads out from a via in no distance at all: the ring of copper round it is not what limits it.
                var copper = node.Source switch
                {
                    null => Disc(node.Ways.Where(w => !double.IsInfinity(w.Width)).Select(w => w.Width / 2).Append(_options.Resolution.ToRaw()).Max()),
                    IPcbVia via => Disc(Math.Max(via.Diameter.ToRaw() / 2.0, WidthFor(ViaCarries(via.HoleSize), pour.Layer) / (2 * Math.PI)) + 2 * _options.Resolution.ToRaw()),
                    _ => _board.ByNet[_net].FirstOrDefault(s => s.Layer == pour.Layer && ReferenceEquals(s.Source, node.Source)),
                };
                if (copper is null) continue;
                foreach (var mesh in made)
                {
                    var any = false;
                    foreach (var cell in Cells(mesh, copper))
                    {
                        Pipe(here, cell, double.PositiveInfinity);
                        any = true;
                    }
                    if (!any && made.Count == 1 && Nearest(mesh, node.At) is >= 0 and var near) Pipe(here, near, double.PositiveInfinity);
                }
            }
        }

        private Mesh MeshOf(CopperShape pour, CopperArea area)
        {
            var (x0, y0, x1, y1) = (area.Outer.Min(p => p.X), area.Outer.Min(p => p.Y), area.Outer.Max(p => p.X), area.Outer.Max(p => p.Y));
            var pitch = Math.Max(_options.Resolution.ToRaw(), Math.Sqrt((x1 - x0) * (y1 - y0) / 600_000));
            int width = (int)((x1 - x0) / pitch) + 1, height = (int)((y1 - y0) / pitch) + 1;
            (x0, y0) = (x0 + (x1 - x0 - (width - 1) * pitch) / 2, y0 + (y1 - y0 - (height - 1) * pitch) / 2);
            var node = new int[width * height];
            Array.Fill(node, -1);
            foreach (var (y, from, to) in area.Rows(y0, pitch, height))
                for (var x = Math.Max(0, (int)Math.Ceiling((from - x0) / pitch)); x <= Math.Min(width - 1, (int)Math.Floor((to - x0) / pitch)); x++) node[y * width + x] = NewNode();

            // Straight and slanting pipes sized so that a cut in any direction counts for its length.
            var density = _current / WidthFor(_current, pour.Layer) * pitch;
            double straight = density * (Math.Sqrt(2) - 1), slant = density * (1 - Math.Sqrt(0.5));
            int At(int x, int y) => x < 0 || y < 0 || x >= width || y >= height ? -1 : node[y * width + x];
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    if (At(x, y) is not (>= 0 and var here)) continue;
                    // Along an edge, a straight pipe has the share of the slanting ones that are not there.
                    if (At(x + 1, y) is >= 0 and var right)
                        Pipe(here, right, straight + slant * ((At(x, y + 1) < 0 && At(x + 1, y + 1) < 0 ? 1 : 0) + (At(x, y - 1) < 0 && At(x + 1, y - 1) < 0 ? 1 : 0)));
                    if (At(x, y + 1) is >= 0 and var up)
                        Pipe(here, up, straight + slant * ((At(x + 1, y) < 0 && At(x + 1, y + 1) < 0 ? 1 : 0) + (At(x - 1, y) < 0 && At(x - 1, y + 1) < 0 ? 1 : 0)));
                    if (At(x + 1, y + 1) is >= 0 and var ahead) Pipe(here, ahead, slant);
                    if (At(x - 1, y + 1) is >= 0 and var back) Pipe(here, back, slant);
                }
            return new Mesh(pour, area, pour.Layer, x0, y0, pitch, width, height, node);
        }

        // The cells under a piece of copper.
        private static IEnumerable<int> Cells(Mesh mesh, CopperShape copper)
        {
            int x0 = Math.Max(0, (int)((copper.MinX - mesh.X0) / mesh.Pitch)), x1 = Math.Min(mesh.Width - 1, (int)((copper.MaxX - mesh.X0) / mesh.Pitch) + 1);
            int y0 = Math.Max(0, (int)((copper.MinY - mesh.Y0) / mesh.Pitch)), y1 = Math.Min(mesh.Height - 1, (int)((copper.MaxY - mesh.Y0) / mesh.Pitch) + 1);
            for (var y = y0; y <= y1; y++)
                for (var x = x0; x <= x1; x++)
                {
                    if (mesh.Node[y * mesh.Width + x] is not (>= 0 and var node)) continue;
                    var p = new Pt(mesh.X0 + x * mesh.Pitch, mesh.Y0 + y * mesh.Pitch);
                    if (copper.Areas.Any(a => a.Contains(p)) || copper.Lines.Any(l => NetGraph.Length(p, CopperShape.Closest(p, l.A, l.B)) <= copper.Radius + mesh.Pitch / 2)
                        || copper.Radius > 0 && copper.Areas.Any(a => a.Edges.Any(e => NetGraph.Length(p, CopperShape.Closest(p, e.A, e.B)) <= copper.Radius))) yield return node;
                }
        }

        private static int Nearest(Mesh mesh, Pt at)
        {
            var best = (Node: -1, D: double.MaxValue);
            int cx = (int)((at.X - mesh.X0) / mesh.Pitch), cy = (int)((at.Y - mesh.Y0) / mesh.Pitch);
            for (var y = Math.Max(0, cy - 8); y <= Math.Min(mesh.Height - 1, cy + 8); y++)
                for (var x = Math.Max(0, cx - 8); x <= Math.Min(mesh.Width - 1, cx + 8); x++)
                    if (mesh.Node[y * mesh.Width + x] is >= 0 and var n && NetGraph.Length(at, new Pt(mesh.X0 + x * mesh.Pitch, mesh.Y0 + y * mesh.Pitch)) is var d && d < best.D) best = (n, d);
            return best.Node;
        }

        // Areas drawn over each other are one piece of copper.
        private void JoinMeshes()
        {
            for (var i = 0; i < _meshes.Count; i++)
                for (var j = i + 1; j < _meshes.Count; j++)
                {
                    var (a, b) = _meshes[i].Width * _meshes[i].Height <= _meshes[j].Width * _meshes[j].Height ? (_meshes[i], _meshes[j]) : (_meshes[j], _meshes[i]);
                    if (a.Layer != b.Layer || a.X0 > b.X0 + b.Width * b.Pitch || b.X0 > a.X0 + a.Width * a.Pitch || a.Y0 > b.Y0 + b.Height * b.Pitch || b.Y0 > a.Y0 + a.Height * a.Pitch) continue;
                    for (var c = 0; c < a.Node.Length; c++)
                    {
                        if (a.Node[c] < 0) continue;
                        var p = new Pt(a.X0 + c % a.Width * a.Pitch, a.Y0 + c / a.Width * a.Pitch);
                        int x = (int)Math.Round((p.X - b.X0) / b.Pitch), y = (int)Math.Round((p.Y - b.Y0) / b.Pitch);
                        if (x >= 0 && y >= 0 && x < b.Width && y < b.Height && b.Node[y * b.Width + x] is >= 0 and var other) Pipe(a.Node[c], other, double.PositiveInfinity);
                    }
                }
        }

        public CurrentPath Between(IReadOnlyCollection<IPcbPad> from, IReadOnlyCollection<IPcbPad> to, string fromName, string toName)
        {
            var starts = from.Where(_graph.Places.ContainsKey).Select(p => _graph.Places[p]).ToList();
            var ends = to.Where(_graph.Places.ContainsKey).Select(p => _graph.Places[p]).ToList();
            int source = NewNode(), sink = NewNode(), kept = _to.Count;
            var touched = new List<int>();
            void Tie(IEnumerable<NetGraph.Node> nodes, int end)
            {
                foreach (var n in nodes.Where(_layersOf.ContainsKey).SelectMany(n => _layersOf[n].Select(l => _nodes[(n, l)])).Distinct())
                {
                    touched.Add(n);
                    Pipe(end, n, double.PositiveInfinity);
                }
            }
            Tie(starts, source);
            Tie(ends, sink);
            var most = 2 * _current;
            var left = _size.ToArray();
            var (capacity, level) = Flow(source, sink, most, left);
            var limits = capacity < most * 0.999 && capacity > 0 ? Cut(level) : [];

            // Take the ties off again.
            for (var e = _to.Count - 1; e >= kept; e--) _first[_to[e ^ 1]] = _next[e];
            _to.RemoveRange(kept, _to.Count - kept);
            _next.RemoveRange(kept, _next.Count - kept);
            _size.RemoveRange(kept, _size.Count - kept);
            _first.RemoveRange(source, 2);

            Coord? narrowest = null;
            var vias = 0;
            var best = starts.SelectMany(s => _graph.From(s, widest: true) is var reached ? ends.Where(reached.ContainsKey).Select(e => (End: e, Reached: reached)) : [])
                .OrderByDescending(w => w.Reached[w.End].Narrowest).ThenBy(w => w.Reached[w.End].Length).FirstOrDefault();
            if (best.Reached is not null)
            {
                if (!double.IsInfinity(best.Reached[best.End].Narrowest)) narrowest = Coord.FromRaw((int)Math.Round(best.Reached[best.End].Narrowest));
                int? on = null;
                for (var node = best.End; best.Reached[node] is { From: { } before, By: var way }; node = before)
                {
                    if (node.Source is IPcbVia && on is { } next && next != way.Layer) vias++;
                    on = way.Layer;
                }
            }
            return new CurrentPath(_net, fromName, toName, _current, Math.Min(capacity, most), limits) { NarrowestTrack = narrowest, Vias = vias };
        }

        // The pipes from what the source still reaches to what it does not: together they are the narrowest place.
        private List<CurrentLimit> Cut(int[] level)
        {
            var limits = new List<CurrentLimit>();
            var meshOf = new Func<int, (Mesh, Pt)?>(node =>
            {
                foreach (var m in _meshes)
                    if (m.Node.AsSpan().IndexOf(node) is >= 0 and var c) return (m, new Pt(m.X0 + c % m.Width * m.Pitch, m.Y0 + c / m.Width * m.Pitch));
                return null;
            });
            var pieces = new List<(Mesh Mesh, double Size, Pt At)>();
            for (var e = 0; e < _to.Count; e++)
            {
                if (level[_to[e ^ 1]] < 0 || level[_to[e]] >= 0 || double.IsInfinity(_size[e])) continue;
                if (_named.TryGetValue(e, out var limit)) limits.Add(limit);
                else if (meshOf(_to[e]) is var (mesh, at)) pieces.Add((mesh, _size[e], at));
            }
            // Pieces of a cut next to each other are one neck.
            while (pieces.Count > 0)
            {
                var neck = new List<(Mesh Mesh, double Size, Pt At)> { pieces[^1] };
                pieces.RemoveAt(pieces.Count - 1);
                for (var i = 0; i < neck.Count; i++)
                    for (var j = pieces.Count - 1; j >= 0; j--)
                        if (ReferenceEquals(pieces[j].Mesh, neck[i].Mesh) && NetGraph.Length(pieces[j].At, neck[i].At) < 2.5 * neck[i].Mesh.Pitch)
                        {
                            neck.Add(pieces[j]);
                            pieces.RemoveAt(j);
                        }
                var layer = neck[0].Mesh.Layer;
                var size = neck.Sum(n => n.Size);
                var width = Coord.FromRaw((int)Math.Round(size / _current * WidthFor(_current, layer)));
                var middle = new Pt(neck.Average(n => n.At.X), neck.Average(n => n.At.Y));
                limits.Add(new CurrentLimit(neck[0].Mesh.Shape.Source, layer, neck.MinBy(n => NetGraph.Length(n.At, middle)).At.ToCoordPoint(), width, size, $"a neck {width.ToMm():0.##} mm wide in the poured copper on {_board.LayerName(layer)}"));
            }
            return limits.OrderByDescending(l => l.Capacity).ToList();
        }

        // The most that flows, by Dinic's algorithm, and how far each node is from the source in what is left.
        private (double Flow, int[] Level) Flow(int source, int sink, double most, double[] left)
        {
            const double least = 1e-9;
            var level = new int[_first.Count];
            var at = new int[_first.Count];
            var queue = new Queue<int>();
            var path = new List<int>();
            double flow = 0;
            while (true)
            {
                Array.Fill(level, -1);
                level[source] = 0;
                queue.Enqueue(source);
                while (queue.TryDequeue(out var n))
                    for (var e = _first[n]; e >= 0; e = _next[e])
                        if (left[e] > least && level[_to[e]] < 0)
                        {
                            level[_to[e]] = level[n] + 1;
                            queue.Enqueue(_to[e]);
                        }
                if (level[sink] < 0 || flow >= most) return (flow, level);
                for (var i = 0; i < at.Length; i++) at[i] = _first[i];
                path.Clear();
                var node = source;
                while (flow < most)
                {
                    if (node == sink)
                    {
                        var push = most - flow;
                        foreach (var e in path) push = Math.Min(push, left[e]);
                        var back = path.Count;
                        for (var i = path.Count - 1; i >= 0; i--)
                        {
                            left[path[i]] -= push;
                            left[path[i] ^ 1] += push;
                            if (left[path[i]] <= least) back = i;
                        }
                        flow += push;
                        if (back == path.Count) break;
                        node = _to[path[back] ^ 1];
                        path.RemoveRange(back, path.Count - back);
                        continue;
                    }
                    var on = at[node];
                    while (on >= 0 && !(left[on] > least && level[_to[on]] == level[node] + 1)) on = _next[on];
                    at[node] = on;
                    if (on >= 0)
                    {
                        path.Add(on);
                        node = _to[on];
                    }
                    else
                    {
                        if (path.Count == 0) break;
                        level[node] = -2;       // leads nowhere
                        node = _to[path[^1] ^ 1];
                        path.RemoveAt(path.Count - 1);
                    }
                }
            }
        }
    }
}
