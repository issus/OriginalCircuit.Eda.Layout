using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>How to plan a board.</summary>
public sealed record PlanOptions
{
    /// <summary>How it is to be routed: which nets and layers, what a via costs, which nets are a bus.</summary>
    public RoutingOptions Routing { get; init; } = new();

    /// <summary>What the schematic tells of the board, for the signals that go together; null to go by the parts nets join.</summary>
    public DesignIntent? Intent { get; init; }

    /// <summary>The size of the squares the board is planned in; null to choose it from the tracks' width and the board's size.</summary>
    public Coord? Cell { get; init; }

    /// <summary>Whether to plan all of it, as though its tracks and vias were not there, and not only what is still open.</summary>
    public bool Afresh { get; init; }

    /// <summary>How many times to plan again what wants more room than there is.</summary>
    public int Rounds { get; init; } = 40;
}

/// <summary>A straight piece of a planned way.</summary>
/// <param name="Layer">The layer's id.</param>
/// <param name="Start">One end, to within a square of the plan.</param>
/// <param name="End">The other.</param>
public readonly record struct PlannedLeg(int Layer, CoordPoint Start, CoordPoint End);

/// <summary>Where a net is planned to run.</summary>
/// <param name="Net">The net.</param>
/// <param name="Legs">Its pieces, in no order.</param>
/// <param name="Vias">How many vias it takes.</param>
/// <param name="Length">Its length.</param>
public sealed record PlannedWay(string Net, IReadOnlyList<PlannedLeg> Legs, int Vias, Coord Length);

/// <summary>A place more tracks want to go through than fit.</summary>
/// <param name="At">Its middle.</param>
/// <param name="Layer">The layer's id.</param>
/// <param name="Wanted">How many tracks want through where it is tightest.</param>
/// <param name="Room">How many fit there.</param>
/// <param name="Nets">The nets that want through.</param>
/// <param name="Near">The components at it, the nearest first.</param>
public sealed record TightSpot(CoordPoint At, int Layer, double Wanted, double Room, IReadOnlyList<string> Nets, IReadOnlyList<string> Near)
{
    /// <inheritdoc/>
    public override string ToString() => $"{Wanted:0.#} tracks want through where {Room:0.#} fit, at {At.X.ToMm():0.0},{At.Y.ToMm():0.0} on layer {Layer}{(Near.Count > 0 ? $" by {string.Join(", ", Near.Take(4))}" : "")}";
}

/// <summary>
/// Where all of a board's nets would run, worked out for all of them together in squares of about a millimetre: which layer, which
/// way round, and where more want through than fit. It takes a moment where routing takes minutes, so it tells whether parts are
/// placed well before anything is routed, and it leads the router.
/// </summary>
/// <remarks>
/// Nets with a plane or a poured zone are left out: they are joined through that. The plan is no routing: it does not see what a
/// single gap between two pads lets through in what order.
/// </remarks>
public sealed class BoardPlan
{
    private const double Millimetre = LayoutBoard.Millimetre;

    // A net, where it has to get to, and the way it has.
    private sealed class Net
    {
        public required string Name { get; init; }
        public required int[] Layers { get; init; }                 // slots of _layers
        public required double Tracks { get; init; }                // how many usual tracks it takes the room of
        public required List<int[]> Pieces { get; init; }           // the nodes each of its pieces covers
        public required HashSet<int> Own { get; init; }             // the nodes its own copper is in or right beside: what is tight there is mostly itself
        public required double Span { get; init; }
        public required double Turn { get; init; }
        public required double[] LayerCost { get; init; }           // how dear each layer is to it
        public required bool IsFast { get; init; }                  // whether its return current matters
        public required HashSet<int> Pads { get; init; }            // squares with a surface pad of its own to put a via in, where that is allowed
        public Group? Group { get; set; }
        public List<(int From, int To)> Steps { get; } = [];
        public bool IsComplete { get; set; }
    }

    private sealed class Group
    {
        public List<Net> Nets { get; } = [];
        public Dictionary<int, int> Company { get; } = [];          // how many of its nets pass at or next to a node
    }

    private readonly LayoutBoard _board;
    private readonly BoardRules _rules;
    private readonly RoutingOptions _options;
    private readonly int[] _layers;
    private readonly IReadOnlyDictionary<int, LayerUse> _uses;
    private readonly double _cell;
    private readonly Pt _origin;
    private readonly int _width, _height, _area;
    private readonly double _pitch, _gap;                           // of usual tracks: from middle to middle, and between them
    private readonly float[] _capE, _capN, _useE, _useN, _oldE, _oldN;   // for each node, the side towards higher X and the one towards higher Y
    private readonly float[][] _pass;                               // how many go through a node each of four ways: along X, Y and the diagonals
    private readonly float[] _viaRoom, _viaUse, _viaOld;            // by square
    private readonly int[]?[] _under;                               // by layer and square, which net's copper returns the current there: 0 none, 1 ground; null where no layer beside has any
    private readonly bool[] _off;                                   // squares that are off the board
    private readonly List<Net> _nets = [];
    private readonly double _viaCost, _viaTracks;
    private double _press;

    // The eight ways on, those opposite each other four apart.
    private static readonly (int X, int Y)[] Ways8 = [(1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0), (-1, -1), (0, -1), (1, -1)];

    private BoardPlan(IPcbDocument document, PlanOptions options, LayoutBoard? board)
    {
        _options = options.Routing;
        _rules = board?.Rules ?? new BoardRules(document, _options.DefaultClearance);
        _board = board ?? new LayoutBoard(document, _rules, _options.MayMove);
        _uses = LayerUses.Read(document, _options.LayerUses);
        _layers = _options.Layers is { } asked ? _board.Signal.Where(asked.Contains).ToArray() : _board.Signal.Where(l => _uses[l] is not LayerUse.Ground).ToArray();
        if (_layers.Length == 0) _layers = _board.Signal;
        if (_layers.Length == 0) throw new ArgumentException("The board has no signal layer to route on.", nameof(document));

        var names = _board.ByNet.Where(g => _options.Nets?.Contains(g.Key, StringComparer.OrdinalIgnoreCase) != false && g.Any(s => s.Source is IPcbPad)).Select(g => g.Key).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var rules = names.ToDictionary(n => n, n => _rules.For(n, _layers[0]), StringComparer.OrdinalIgnoreCase);
        double WidthOf(string net) => (_layers.Select(l => _rules.For(net, l).Width?.Min).FirstOrDefault(w => w is not null) ?? _options.DefaultWidth).ToRaw();
        var widths = names.Select(WidthOf).Order().ToList();
        var gaps = rules.Values.Select(r => (double)r.Clearance.ToRaw()).Order().ToList();
        _gap = gaps.Count > 0 ? gaps[gaps.Count / 2] : _options.DefaultClearance.ToRaw();
        _pitch = Math.Max((widths.Count > 0 ? widths[widths.Count / 4] : _options.DefaultWidth.ToRaw()) + _gap, 0.05 * Millimetre);

        double minX, minY, maxX, maxY;
        if (_board.Edge is { } edge) (minX, minY, maxX, maxY) = (edge.Outer.Min(p => p.X), edge.Outer.Min(p => p.Y), edge.Outer.Max(p => p.X), edge.Outer.Max(p => p.Y));
        else if (_board.Shapes.Count == 0) (minX, minY, maxX, maxY) = (0, 0, Millimetre, Millimetre);
        else (minX, minY, maxX, maxY) = (_board.Shapes.Min(s => s.MinX) - 5 * Millimetre, _board.Shapes.Min(s => s.MinY) - 5 * Millimetre, _board.Shapes.Max(s => s.MaxX) + 5 * Millimetre, _board.Shapes.Max(s => s.MaxY) + 5 * Millimetre);
        // Some tracks to a square, and not more squares than can be gone through quickly.
        _cell = options.Cell?.ToRaw() ?? Math.Max(Math.Max(0.8 * Millimetre, 4 * _pitch), Math.Sqrt((maxX - minX) * (maxY - minY) * _layers.Length / 150_000));
        _origin = new Pt(minX, minY);
        _width = Math.Max(1, (int)Math.Ceiling((maxX - minX) / _cell));
        _height = Math.Max(1, (int)Math.Ceiling((maxY - minY) / _cell));
        _area = _width * _height;

        var size = _area * _layers.Length;
        (_capE, _capN, _useE, _useN, _oldE, _oldN) = (new float[size], new float[size], new float[size], new float[size], new float[size], new float[size]);
        _pass = [new float[size], new float[size], new float[size], new float[size]];
        (_viaRoom, _viaUse, _viaOld, _off) = (new float[_area], new float[_area], new float[_area], new bool[_area]);
        var via = names.FirstOrDefault(n => _rules.ViaSize(n) is not null) is { } ruled ? _rules.ViaToUse(ruled).Diameter : _options.DefaultViaDiameter;
        _viaCost = _options.ViaCost.ToRaw();
        _viaTracks = 0.5 * (via.ToRaw() + _gap) / _pitch;
        Measure();
        _under = _layers.Select(Under).ToArray();
        MeasureVias(via.ToRaw());
        foreach (var name in names) if (Take(name) is { } net) _nets.Add(net);
        MakeGroups(options.Intent);
        Solve(options.Rounds);
    }

    /// <summary>Plans a board. Nothing on it changes.</summary>
    /// <param name="board">The board.</param>
    /// <param name="options">How; null for the usual.</param>
    /// <returns>The plan.</returns>
    public static BoardPlan Make(IPcbDocument board, PlanOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(board);
        options ??= new PlanOptions();
        return options.Afresh ? Make(board, new BoardPlacement(board, PlacementPlan.IsRouting(board)).AsPlaced(), options) : new BoardPlan(board, options, null);
    }

    internal static BoardPlan Make(IPcbDocument document, LayoutBoard board, PlanOptions options) => new(document, options, board);

    /// <summary>The size of the squares it is made in.</summary>
    public Coord Cell => Coord.FromRaw((int)_cell);

    /// <summary>Where each net runs that has something to join.</summary>
    public IReadOnlyList<PlannedWay> Ways => _planned ??= _nets.Select(Describe).ToList();
    private List<PlannedWay>? _planned;

    /// <summary>Where more want through than fit, the worst first. Empty when all have room.</summary>
    public IReadOnlyList<TightSpot> TightSpots => _tight ??= FindTight();
    private List<TightSpot>? _tight;

    /// <summary>The nets no way was found for at all.</summary>
    public IReadOnlyList<string> Cut => _nets.Where(n => !n.IsComplete).Select(n => n.Name).ToList();

    /// <summary>The length of all ways together.</summary>
    public Coord Length => Coord.FromRaw((int)Math.Min(int.MaxValue, _nets.Sum(LengthOf)));

    /// <summary>How many vias they take.</summary>
    public int Vias => _nets.Sum(n => n.Steps.Count(s => s.From / _area != s.To / _area));

    /// <summary>How many tracks too many there are, over all places.</summary>
    public double Excess
    {
        get
        {
            double sum = 0;
            for (var i = 0; i < _useE.Length; i++) sum += (_useE[i] > 0.01 ? Math.Max(0, _useE[i] - Room(i, true) - 0.01) : 0) + (_useN[i] > 0.01 ? Math.Max(0, _useN[i] - Room(i, false) - 0.01) : 0);
            return sum;
        }
    }

    // ----- What there is room for -----

    private const float Wall = -1;                                  // the room where a keepout, a cut-out or the board's edge bars the way
    private const int Samples = 4;                                  // lines across a square that are looked at

    // Counts how many usual tracks get from each square to the next, from the copper along lines between them.
    private void Measure()
    {
        for (var c = 0; c < _area; c++)
        {
            var middle = Middle(c);
            _off[c] = _board.Edge is { } edge && !edge.Contains(middle) && !Corners(middle).Any(edge.Contains) || _board.Cutouts.Any(k => k.Contains(middle) && Corners(middle).All(k.Contains));
        }
        IEnumerable<Pt> Corners(Pt m) => new[] { (-0.45, -0.45), (0.45, -0.45), (0.45, 0.45), (-0.45, 0.45) }.Select(d => new Pt(m.X + d.Item1 * _cell, m.Y + d.Item2 * _cell));

        for (var slot = 0; slot < _layers.Length; slot++)
        {
            var layer = _layers[slot];
            var shapes = _board.Shapes.Where(s => s.Layer == layer && s.Kind != PcbScopeTest.Zone).ToList();
            var shut = _board.Keepouts.Where(k => k.Keepout.BlocksTracks && k.Keepout.Layers.Contains(layer)).Select(k => k.Area).Concat(_board.Cutouts).ToList();
            foreach (var across in new[] { true, false })
            {
                // Lines of one X when across, to count what goes along X; else of one Y.
                int columns = across ? _width : _height, rows = across ? _height : _width;
                double from = across ? _origin.X : _origin.Y, start = across ? _origin.Y : _origin.X, end = start + rows * _cell;
                var taken = new List<(double From, double To)>[columns * Samples];
                for (var i = 0; i < taken.Length; i++) taken[i] = [];
                double At(int line) => from + _cell * (line + 0.5) / Samples;
                (int First, int Last) Lines(double min, double max) => (Math.Max(0, (int)Math.Ceiling((min - from) / _cell * Samples - 0.5)), Math.Min(taken.Length - 1, (int)Math.Floor((max - from) / _cell * Samples - 0.5)));
                Pt Turned(Pt p) => across ? p : new Pt(p.Y, p.X);

                foreach (var s in shapes)
                {
                    var (first, last) = across ? Lines(s.MinX, s.MaxX) : Lines(s.MinY, s.MaxY);
                    for (var i = first; i <= last; i++)
                    {
                        var x = At(i);
                        foreach (var (a, b) in s.Lines) if (Chord(Turned(a), Turned(b), s.Radius, x) is { } c) taken[i].Add(c);
                        foreach (var area in s.Areas) taken[i].AddRange(Cuts(area, x, across).Select(c => (c.From - s.Radius, c.To + s.Radius)));
                    }
                }
                var barred = new List<(double From, double To)>[taken.Length];
                for (var i = 0; i < taken.Length; i++) taken[i].AddRange(barred[i] = shut.SelectMany(area => Cuts(area, At(i), across)).ToList());

                var room = new float[taken.Length][];
                var open = new double[taken.Length][];                 // the length not barred, copper or not
                for (var i = 0; i < taken.Length; i++)
                {
                    var row = room[i] = new float[rows];
                    var length = open[i] = new double[rows];
                    var inside = _board.Edge is { } edge ? Cuts(edge, At(i), across).ToList() : [(start, end)];
                    var sorted = taken[i].OrderBy(t => t.From).ToList();
                    foreach (var (a, b) in inside)
                    {
                        for (var r = 0; r < rows; r++) length[r] += Within(a, b, r);
                        foreach (var (f, t) in barred[i])
                            for (var r = 0; r < rows; r++) length[r] -= Within(Math.Max(a, f), Math.Min(b, t), r);
                        var at = a;
                        foreach (var (f, t) in sorted)
                        {
                            if (t <= at) continue;
                            if (f >= b) break;
                            if (f > at) Free(row, at, f);
                            at = t;
                        }
                        if (at < b) Free(row, at, b);
                    }
                }
                for (var column = 0; column < columns - 1; column++)
                    for (var r = 0; r < rows; r++)
                    {
                        var least = float.MaxValue;
                        for (var k = 0; k < Samples; k++)
                        {
                            var line = column * Samples + Samples / 2 + k;
                            least = Math.Min(least, open[line][r] < _pitch ? Wall : room[line][r]);
                        }
                        if (across) _capE[slot * _area + r * _width + column] = least;
                        else _capN[slot * _area + column * _width + r] = least;
                    }

                double Within(double a, double b, int r) => Math.Max(0, Math.Min(b, start + (r + 1) * _cell) - Math.Max(a, start + r * _cell));

                // So many tracks fit from one piece of copper to the next; they are shared out over the squares that gap lies in.
                void Free(float[] row, double a, double b)
                {
                    var fit = Math.Floor((b - a - _gap) / _pitch + 0.02);
                    if (fit < 1) return;
                    for (int r = Math.Max(0, (int)Math.Floor((a - start) / _cell)), to = Math.Min(rows - 1, (int)Math.Floor((b - start) / _cell)); r <= to; r++)
                        row[r] += (float)(fit * Within(a, b, r) / (b - a));
                }
            }
        }
    }

    // Where a line of one X crosses a track, or a track-like pad, between two points.
    private static (double From, double To)? Chord(Pt a, Pt b, double r, double x)
    {
        double low = double.MaxValue, high = double.MinValue;
        void Add(double y) => (low, high) = (Math.Min(low, y), Math.Max(high, y));
        foreach (var p in new[] { a, b })
            if (r * r - (x - p.X) * (x - p.X) is >= 0 and var h) { Add(p.Y - Math.Sqrt(h)); Add(p.Y + Math.Sqrt(h)); }
        double dx = b.X - a.X, dy = b.Y - a.Y, length = Math.Sqrt(dx * dx + dy * dy);
        if (length > 0)
            foreach (var side in new[] { -r, r })
            {
                double ox = -dy / length * side, oy = dx / length * side, x1 = a.X + ox, x2 = b.X + ox;
                if (Math.Abs(x2 - x1) > 1e-9 && (x - x1) / (x2 - x1) is >= 0 and <= 1 and var t) Add(a.Y + oy + dy * t);
            }
        return high >= low ? (low, high) : null;
    }

    // Where a line of one X, or one Y, goes through an area.
    private static IEnumerable<(double From, double To)> Cuts(CopperArea area, double x, bool across)
    {
        var at = new List<double>();
        foreach (var (a, b) in area.Edges)
        {
            var (p, q) = across ? (a, b) : (new Pt(a.Y, a.X), new Pt(b.Y, b.X));
            if (p.X > x != q.X > x) at.Add(p.Y + (q.Y - p.Y) * (x - p.X) / (q.X - p.X));
        }
        at.Sort();
        for (var i = 0; i + 1 < at.Count; i += 2) yield return (at[i], at[i + 1]);
    }

    // How many vias fit in each square: places clear of the pads of all layers, taken one after another as near as they may be.
    private void MeasureVias(double diameter)
    {
        // All layers on one, for a via goes through them all.
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var index = new ShapeIndex(Millimetre);
        foreach (var s in _board.Shapes)
            if (s.Kind != PcbScopeTest.Zone && (seen.Add(s.Source) || s.Source is not IPcbPad)) index.Add(new CopperShape { Source = s.Source, Kind = s.Kind, Layer = 0, Lines = s.Lines, Areas = s.Areas, Radius = s.Radius }.Measure());
        double reach = diameter / 2 + _gap, apart = diameter + _gap;
        var side = Math.Clamp((int)Math.Ceiling(_cell / (0.12 * Millimetre)), 3, 12);
        var most = (float)Math.Max(1, Math.Floor(_cell / apart) * Math.Floor(_cell / apart));
        var taken = new List<Pt>();
        for (var c = 0; c < _area; c++)
        {
            if (_off[c]) continue;
            var m = Middle(c);
            var near = index.Near(0, m.X - _cell / 2 - reach, m.Y - _cell / 2 - reach, m.X + _cell / 2 + reach, m.Y + _cell / 2 + reach).ToList();
            if (near.Count == 0) { _viaRoom[c] = most; continue; }
            taken.Clear();
            for (var i = 0; i < side * side; i++)
            {
                var at = new Pt(m.X + ((i % side + 0.5) / side - 0.5) * _cell, m.Y + ((i / side + 0.5) / side - 0.5) * _cell);
                if (taken.Any(t => NetGraph.Length(t, at) < apart)) continue;
                var probe = new CopperShape { Source = this, Kind = PcbScopeTest.Via, Layer = 0, Lines = [(at, at)], Radius = 0 }.Measure();
                if (near.All(s => CopperShape.Gap(probe, s, reach).Gap >= reach)) taken.Add(at);
            }
            _viaRoom[c] = Math.Min(most, taken.Count);
        }
    }

    // What a layer's signals return through at each square: ground on a layer next to it, or else the supply poured there.
    private int[]? Under(int layer)
    {
        var at = _board.Copper.FindIndex(l => l.Id == layer);
        var map = new int[_area];
        var any = false;
        var names = new List<string>();
        foreach (var beside in new[] { at - 1, at + 1 }.Where(i => i >= 0 && i < _board.Copper.Count).Select(i => _board.Copper[i]))
        {
            if (_uses[beside.Id] == LayerUse.Ground || beside.PlaneNet is { } plane && BoardRules.IsNamedGround(plane))
            {
                Array.Fill(map, 1);
                return map;
            }
            if (beside.PlaneNet is { } supply) Fill(Enumerable.Range(0, _area), Number(supply));
            foreach (var zone in _board.Board.Zones.Where(z => z.Layers.Contains(beside.Id) && z.NetName is not null).OrderByDescending(z => LayerUses.Size(LayoutBoard.Flatten(z.Outline))))
            {
                var role = BoardRules.IsNamedGround(zone.NetName!) ? NetRole.Ground : _rules.RoleOf(zone.NetName!);
                if (role is not (NetRole.Ground or NetRole.Power) || zone.Outline.Count < 3) continue;
                var area = new CopperArea(LayoutBoard.Flatten(zone.Outline));
                Fill(Enumerable.Range(0, _area).Where(c => area.Contains(Middle(c))), role == NetRole.Ground ? 1 : Number(zone.NetName!));
            }
        }
        return any ? map : null;

        int Number(string net)
        {
            if (!names.Contains(net, StringComparer.OrdinalIgnoreCase)) names.Add(net);
            return 2 + names.FindIndex(n => string.Equals(n, net, StringComparison.OrdinalIgnoreCase));
        }
        void Fill(IEnumerable<int> cells, int by)
        {
            any = true;
            foreach (var c in cells) if (map[c] != 1) map[c] = by;
        }
    }

    private Pt Middle(int cell) => new(_origin.X + (cell % _width + 0.5) * _cell, _origin.Y + (cell / _width + 0.5) * _cell);

    // ----- The nets -----

    private Net? Take(string name)
    {
        var shapes = _board.ByNet[name].ToList();
        if (_board.Planes.ContainsValue(name) || shapes.Any(s => s.Kind == PcbScopeTest.Zone) || _board.Board.Zones.Any(z => string.Equals(z.NetName, name, StringComparison.OrdinalIgnoreCase)))
        {
            // Each pad on the outside goes to its plane or pour by a via of its own, or most do.
            foreach (var pad in shapes.Where(s => s.Kind == PcbScopeTest.SmdPad)) if (CellAt(new Pt((pad.MinX + pad.MaxX) / 2, (pad.MinY + pad.MaxY) / 2)) is { } c) _viaUse[c] += 0.7f;
            return null;
        }
        var pieces = BoardConnectivity.Islands(_board, name, []).Where(i => i.Any(s => s.Source is IPcbPad)).ToList();
        if (pieces.Count < 2) return null;
        var own = _options.ForNet?.Invoke(name)?.Layers ?? _options.Buses.FirstOrDefault(b => b.Nets.Contains(name, StringComparer.OrdinalIgnoreCase))?.Layers;
        var slots = Enumerable.Range(0, _layers.Length).Where(i => (own is null || own.Contains(_layers[i])) && _rules.MayRoute(name, _layers[i]) && _options.MayUse?.Invoke(name, _layers[i]) != false && (_rules.For(name, _layers[i]).Width is not null || !_rules.HasWidthRule(name, _layers[i]))).ToArray();
        if (slots.Length == 0) return null;
        var role = _rules.RoleOf(name);
        var fast = _rules.IsFast(name);
        // Signals keep off supply layers, and slow ones off those for fast ones; a net that has nothing else goes there all the same.
        if (role is not (NetRole.Power or NetRole.Ground) && own is null && slots.Where(i => _uses[_layers[i]] != LayerUse.Power).ToArray() is { Length: > 0 } apart) slots = apart;
        var quick = _uses.Values.Contains(LayerUse.HighSpeed);
        var width = slots.Min(i => (_rules.For(name, _layers[i]).Width?.Min ?? _options.DefaultWidth).ToRaw());
        var nodes = pieces.Select(p => p.SelectMany(NodesOf).Distinct().ToArray()).Where(p => p.Length > 0).ToList();
        if (nodes.Count < 2) return null;
        var all = pieces.SelectMany(p => p).ToList();
        return new Net
        {
            Name = name, Layers = slots, Tracks = Math.Max(1, (width + _rules.For(name, _layers[slots[0]]).Clearance.ToRaw()) / _pitch), Pieces = nodes, Own = pieces.SelectMany(p => p).SelectMany(Beside).ToHashSet(),
            IsFast = fast, LayerCost = _layers.Select(l => !quick || role is NetRole.Power or NetRole.Ground ? 1 : fast == (_uses[l] == LayerUse.HighSpeed) ? 1 : fast ? 1.3 : 1.6).ToArray(),
            Pads = _options.ViaInPad == ViaInPad.Freely ? all.Where(s => s.Kind == PcbScopeTest.SmdPad).Select(s => CellAt(new Pt((s.MinX + s.MaxX) / 2, (s.MinY + s.MaxY) / 2))).OfType<int>().ToHashSet() : [],
            Span = all.Max(s => s.MaxX) - all.Min(s => s.MinX) + all.Max(s => s.MaxY) - all.Min(s => s.MinY), Turn = _options.ForNet?.Invoke(name)?.Order ?? 0,
        };

        IEnumerable<int> Beside(CopperShape s)
        {
            var slot = Array.IndexOf(_layers, s.Layer);
            if (slot < 0) yield break;
            for (var y = Math.Max(0, (int)Math.Floor((s.MinY - _origin.Y) / _cell - 0.25)); y <= Math.Min(_height - 1, (int)Math.Floor((s.MaxY - _origin.Y) / _cell + 0.25)); y++)
                for (var x = Math.Max(0, (int)Math.Floor((s.MinX - _origin.X) / _cell - 0.25)); x <= Math.Min(_width - 1, (int)Math.Floor((s.MaxX - _origin.X) / _cell + 0.25)); x++) yield return slot * _area + y * _width + x;
        }

        // The squares whose middle is about on a shape, and at least the one its own middle is in.
        IEnumerable<int> NodesOf(CopperShape s)
        {
            var slot = Array.IndexOf(_layers, s.Layer);
            // A pad on a layer that is not for routing is led down from beside it.
            if (slot < 0 && s.Source is IPcbPad) slot = slots[0];
            if (slot < 0) yield break;
            if (CellAt(new Pt((s.MinX + s.MaxX) / 2, (s.MinY + s.MaxY) / 2)) is { } middle) yield return slot * _area + middle;
            for (var y = (int)Math.Ceiling((s.MinY - _origin.Y) / _cell - 0.5); y <= (s.MaxY - _origin.Y) / _cell - 0.5; y++)
                for (var x = (int)Math.Ceiling((s.MinX - _origin.X) / _cell - 0.5); x <= (s.MaxX - _origin.X) / _cell - 0.5; x++)
                {
                    if (x < 0 || y < 0 || x >= _width || y >= _height) continue;
                    var at = Middle(y * _width + x);
                    if (CopperShape.Gap(new CopperShape { Source = this, Kind = PcbScopeTest.Via, Layer = s.Layer, Lines = [(at, at)] }.Measure(), s, 0).Gap <= 0) yield return slot * _area + y * _width + x;
                }
        }
    }

    private int? CellAt(Pt p)
    {
        int x = (int)Math.Floor((p.X - _origin.X) / _cell), y = (int)Math.Floor((p.Y - _origin.Y) / _cell);
        return x < 0 || y < 0 || x >= _width || y >= _height ? null : y * _width + x;
    }

    // Nets that go the same way are planned one after another and kept beside each other: a pair, a bus asked for, what the
    // schematic tells, and otherwise nets that join the same parts.
    private void MakeGroups(DesignIntent? intent)
    {
        var byName = _nets.ToDictionary(n => n.Name, StringComparer.OrdinalIgnoreCase);
        void Join(IEnumerable<string> names, int least)
        {
            var free = names.Distinct(StringComparer.OrdinalIgnoreCase).Select(n => byName.GetValueOrDefault(n)).OfType<Net>().Where(n => n.Group is null).ToList();
            if (free.Count < least) return;
            var group = new Group();
            foreach (var n in free) { n.Group = group; group.Nets.Add(n); }
        }
        foreach (var bus in _options.Buses) Join(bus.Nets, 2);
        if (intent is not null)
            foreach (var bundle in intent.Bundles.Where(b => b.ByParts)) Join(bundle.Paths.SelectMany(p => p.Nets).Select(n => n.Name), 3);
        else
            foreach (var g in _nets.Select(n => (Net: n, Parts: _board.ByNet[n.Name].Select(s => s.Component).OfType<IPcbComponent>().Where(c => c.Pads.Count > 3).Select(c => c.Designator).Distinct().Order().ToList()))
                .Where(n => n.Parts.Count == 2).GroupBy(n => string.Join('|', n.Parts))) Join(g.Select(n => n.Net.Name), 3);
        foreach (var pair in _board.Board.DifferentialPairs) Join([pair.PositiveNetName, pair.NegativeNetName], 2);
    }

    // ----- Planning -----

    private void Solve(int rounds)
    {
        var size = _area * _layers.Length;
        (_cost, _from, _seen, _goal) = (new float[size], new int[size], new int[size], new int[size]);
        // The shortest first, but those of a group together.
        var order = _nets.OrderBy(n => n.Group?.Nets.Min(o => o.Turn) ?? n.Turn).ThenBy(n => n.Group?.Nets.Average(o => o.Span) ?? n.Span).ThenBy(n => n.Group?.Nets[0].Name ?? n.Name, StringComparer.OrdinalIgnoreCase).ThenBy(n => n.Span).ToList();
        _press = 0.4;
        double least = double.MaxValue;
        List<(Net Net, List<(int, int)> Steps, bool Whole)>? best = null;
        for (var round = 0; round < Math.Max(1, rounds); round++)
        {
            // At first all choose again, knowing now where the others go; later only those in a tight place.
            foreach (var net in round < 3 ? order : order.Where(InTheWay).ToList())
            {
                Put(net, -1);
                net.Steps.Clear();
                Find(net);
                Put(net, 1);
            }
            var excess = 0.0;
            for (var i = 0; i < size; i++)
            {
                if (_useE[i] > 0.01f && _useE[i] - Room(i, true) is > 0.01 and var e) { excess += e; _oldE[i] += (float)Math.Min(e, 3) * 0.5f; Blame(i, i + 1, e); }
                if (_useN[i] > 0.01f && _useN[i] - Room(i, false) is > 0.01 and var n) { excess += n; _oldN[i] += (float)Math.Min(n, 3) * 0.5f; Blame(i, i + _width, n); }
            }
            for (var c = 0; c < _area; c++) if (_viaUse[c] - _viaRoom[c] is > 0.5f and var v) { excess += v * 0.5; _viaOld[c] += Math.Min(v, 3) * 0.5f; }
            // Vias that leave tracks no room are as much to blame as the tracks.
            void Blame(int a, int b, double much)
            {
                foreach (var c in new[] { a % _area, b % _area }) if (_viaUse[c] > 0) _viaOld[c] += (float)Math.Min(much, 3) * 0.25f;
            }
            if (excess < least - 0.01)
            {
                least = excess;
                best = _nets.Select(n => (n, n.Steps.ToList(), n.IsComplete)).ToList();
            }
            if (excess < 0.01) break;
            _press = Math.Min(_press * 1.5, 20);
        }
        if (best is not null)
            foreach (var (net, steps, whole) in best)
            {
                Put(net, -1);
                net.Steps.Clear();
                net.Steps.AddRange(steps);
                net.IsComplete = whole;
                Put(net, 1);
            }
    }

    private bool InTheWay(Net net) => net.Steps.Any(s =>
    {
        if (s.From / _area != s.To / _area) return !net.Pads.Contains(s.From % _area) && _viaUse[s.From % _area] - _viaRoom[s.From % _area] > 0.5f || Squeezed(s.From % _area, 0) > 0.01;
        if (!net.Own.Contains(s.From) && !net.Own.Contains(s.To))
            foreach (var (edge, along, _) in Sides(s.From, s.To)) if ((along ? _useE : _useN)[edge] - Room(edge, along) > 0.01) return true;
        return false;
    });

    // The sides a step goes over, with how much of it: a diagonal one half round either corner.
    private IEnumerable<(int Edge, bool AlongX, float Share)> Sides(int from, int to)
    {
        int a = from % _area, b = to % _area, ax = a % _width, ay = a / _width, bx = b % _width, by = b / _width, z = from - a;
        int x = Math.Min(ax, bx), y = Math.Min(ay, by);
        if (ay == by) yield return (z + ay * _width + x, true, 1);
        else if (ax == bx) yield return (z + y * _width + ax, false, 1);
        else
        {
            yield return (z + ay * _width + x, true, 0.5f);
            yield return (z + by * _width + x, true, 0.5f);
            yield return (z + y * _width + ax, false, 0.5f);
            yield return (z + y * _width + bx, false, 0.5f);
        }
    }

    // How many tracks fit over a side, less what the vias at it take.
    private double Room(int edge, bool alongX)
    {
        var cap = (alongX ? _capE : _capN)[edge];
        int c = edge % _area, next = alongX ? c + 1 : c + _width;
        var vias = _viaUse[c] + (next < _area ? _viaUse[next] : 0);
        return Math.Max(0, cap - _viaTracks * vias);
    }

    // How many tracks are left without room about a square, on all layers, when so many more vias are put in it.
    private double Squeezed(int c, int more)
    {
        double sum = 0;
        for (var slot = 0; slot < _layers.Length; slot++)
        {
            var node = slot * _area + c;
            Add(node, true);
            Add(node, false);
            if (c % _width > 0) Add(node - 1, true);
            if (c >= _width) Add(node - _width, false);
        }
        return sum;

        void Add(int edge, bool alongX)
        {
            var use = (alongX ? _useE : _useN)[edge];
            // What does not fit without the via is not for the via to mind.
            if (use > 0.01 && (alongX ? _capE : _capN)[edge] >= 0.5f) sum += Math.Max(0, Math.Min(use, use - Room(edge, alongX) + _viaTracks * more));
        }
    }

    private static int WayOf(int dx, int dy) => dy == 0 ? 0 : dx == 0 ? 2 : dx == dy ? 1 : 3;

    // Takes the room a net's way needs, or gives it back.
    private void Put(Net net, int sign)
    {
        var much = (float)(sign * net.Tracks);
        foreach (var (from, to) in net.Steps)
        {
            if (from / _area != to / _area)
            {
                var c = from % _area;
                _viaUse[c] += sign;
                continue;
            }
            if (!net.Own.Contains(from) && !net.Own.Contains(to))
                foreach (var (edge, along, share) in Sides(from, to))
                    if (along) _useE[edge] += much * share;
                    else _useN[edge] += much * share;
            var way = WayOf(to % _area % _width - from % _area % _width, to % _area / _width - from % _area / _width);
            _pass[way][from] += sign * 0.5f;
            _pass[way][to] += sign * 0.5f;
        }
        if (net.Group is not { } group) return;
        foreach (var node in net.Steps.SelectMany(s => new[] { s.From, s.To }).SelectMany(Round).ToHashSet()) group.Company[node] = group.Company.GetValueOrDefault(node) + sign;
    }

    private IEnumerable<int> Round(int node)
    {
        int c = node % _area, x = c % _width, y = c / _width;
        for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
                if (x + dx >= 0 && y + dy >= 0 && x + dx < _width && y + dy < _height) yield return node + dy * _width + dx;
    }

    private float[] _cost = [];
    private int[] _from = [], _seen = [], _goal = [];
    private int _stamp;

    // Joins a net's pieces: from one to the nearest other, then from what is joined on.
    private void Find(Net net)
    {
        var rest = net.Pieces.ToList();
        var joined = new HashSet<int>(rest[0]);
        rest.RemoveAt(0);
        while (rest.Count > 0)
        {
            if (Seek(net, joined, rest) is not { } found) break;
            net.Steps.AddRange(found.Steps);
            foreach (var (from, to) in found.Steps) { joined.Add(from); joined.Add(to); }
            // A through pad is on many layers: whichever was reached, all of it is joined.
            foreach (var piece in rest.Where(p => p.Any(joined.Contains)).ToList())
            {
                joined.UnionWith(piece);
                rest.Remove(piece);
            }
        }
        net.IsComplete = rest.Count == 0;
    }

    private (List<(int From, int To)> Steps, int End)? Seek(Net net, HashSet<int> starts, List<int[]> goals)
    {
        _stamp++;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        foreach (var g in goals)
            foreach (var node in g)
            {
                _goal[node] = _stamp;
                int c = node % _area, x = c % _width, y = c / _width;
                (minX, minY, maxX, maxY) = (Math.Min(minX, x), Math.Min(minY, y), Math.Max(maxX, x), Math.Max(maxY, y));
            }
        var single = goals.Count <= 6 ? goals.Select(g => (X0: g.Min(n => n % _area % _width), Y0: g.Min(n => n % _area / _width), X1: g.Max(n => n % _area % _width), Y1: g.Max(n => n % _area / _width))).ToArray() : [(minX, minY, maxX, maxY)];
        float Left(int x, int y)
        {
            var least = float.MaxValue;
            foreach (var (x0, y0, x1, y1) in single)
            {
                int dx = Math.Max(0, Math.Max(x0 - x, x - x1)), dy = Math.Max(0, Math.Max(y0 - y, y - y1));
                least = Math.Min(least, (float)(_cell * (Math.Max(dx, dy) + 0.41421 * Math.Min(dx, dy))));
            }
            return least;
        }

        var open = new PriorityQueue<int, float>();
        foreach (var node in starts)
        {
            _cost[node] = 0;
            _from[node] = -1;
            _seen[node] = _stamp;
            open.Enqueue(node, Left(node % _area % _width, node % _area / _width));
        }
        var company = net.Group?.Company is { Count: > 0 } c1 && c1.Values.Any(v => v > 0) ? c1 : null;
        while (open.TryDequeue(out var node, out var guess))
        {
            int slot = node / _area, c = node % _area, x = c % _width, y = c / _width;
            var cost = _cost[node];
            if (guess > cost + Left(x, y) + 1) continue;             // was reached at less since
            if (_goal[node] == _stamp)
            {
                var steps = new List<(int, int)>();
                for (var at = node; _from[at] >= 0; at = _from[at]) steps.Add((_from[at], at));
                return (steps, node);
            }
            if (Array.IndexOf(net.Layers, slot) >= 0)
                for (var way = 0; way < 8; way++)
                {
                    var (dx, dy) = Ways8[way];
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= _width || ny >= _height || _off[ny * _width + nx]) continue;
                    var to = slot * _area + ny * _width + nx;
                    var mine = net.Own.Contains(node) || net.Own.Contains(to);
                    double more, worn;
                    if (dy == 0) (more, worn) = Over(true, dx > 0 ? node : to);
                    else if (dx == 0) (more, worn) = Over(false, dy > 0 ? node : to);
                    else
                    {
                        int px = Math.Min(x, nx), py = Math.Min(y, ny), z = slot * _area;
                        var (a, wa) = Over(true, z + y * _width + px);
                        var (b, wb) = Over(false, z + py * _width + nx);
                        var (d, wd) = Over(false, z + py * _width + x);
                        var (e, we) = Over(true, z + ny * _width + px);
                        // Round the better corner.
                        (more, worn) = a + b <= d + e ? (a + b, wa + wb) : (d + e, wd + we);
                    }
                    var length = _cell * (dx != 0 && dy != 0 ? 1.41421 : 1);
                    var price = length * (1 + worn) + more + Crossing(way % 4, node, to);
                    price *= net.LayerCost[slot];
                    if (_under[slot] is { } under)
                    {
                        // Over nothing the current finds no way back beside the track; over the gap between two supplies it goes round.
                        int here = under[c], there = under[ny * _width + nx];
                        if (there == 0) price += length * (net.IsFast ? _options.ReferenceGapCost - 1 : 0.15);
                        else if (net.IsFast && here != there && here != 0) price += 3 * Millimetre;
                    }
                    if (company is not null && company.GetValueOrDefault(to) <= 0) price *= 1.3;
                    if (!double.IsPositiveInfinity(price)) Reach(to, node, (float)(cost + price));

                    // What it costs that a side has more over it than fits, and how often that has been so.
                    (double, double) Over(bool alongX, int edge)
                    {
                        var old = (alongX ? _oldE : _oldN)[edge];
                        if ((alongX ? _capE : _capN)[edge] < 0) return (double.PositiveInfinity, old);
                        if (mine) return (0, old);
                        var over = (alongX ? _useE : _useN)[edge] + net.Tracks - Room(edge, alongX);
                        // Nothing fits at all: there is copper all along.
                        if ((alongX ? _capE : _capN)[edge] < 0.5f) return (10 * Millimetre + _press * over * _cell, old);
                        return (over > 0.01 ? _press * over * _cell : 0, old);
                    }
                }
            var squeeze = -1.0;
            foreach (var other in net.Layers)
            {
                if (other == slot) continue;
                var over = net.Pads.Contains(c) ? 0 : _viaUse[c] + 1 - _viaRoom[c];
                if (!(squeeze >= 0)) squeeze = Squeezed(c, 1);
                var change = _viaCost * (1 + _viaOld[c]) + _press * squeeze * _cell + (over > 0.5 ? (_viaRoom[c] < 0.1f ? 3 * Millimetre : 0) + _press * over * _cell : 0);
                // The current it returns by has to change layers too: through a ground via beside it, or, between two nets, not at all.
                if (net.IsFast) change += _viaCost * (_under[slot]?[c] == 1 && _under[other]?[c] == 1 ? 0.5 : 2);
                Reach(other * _area + c, node, (float)(cost + change));
            }
        }
        return null;

        void Reach(int node, int from, float cost)
        {
            if (_seen[node] == _stamp && _cost[node] <= cost) return;
            _seen[node] = _stamp;
            _cost[node] = cost;
            _from[node] = from;
            open.Enqueue(node, cost + Left(node % _area % _width, node % _area / _width));
        }
    }

    // What it costs to go through where others go across: about every other one has to be crossed, which takes vias. This is what
    // gives each layer a direction of its own wherever it is busy.
    private double Crossing(int way, int from, int to)
    {
        var straight = _pass[(way + 2) % 4];
        float[] one = _pass[(way + 1) % 4], other = _pass[(way + 3) % 4];
        return _viaCost * 0.25 * (straight[from] + straight[to] + 0.4 * (one[from] + one[to] + other[from] + other[to]));
    }

    // ----- What came of it -----

    private double LengthOf(Net net) => net.Steps.Where(s => s.From / _area == s.To / _area)
        .Sum(s => _cell * (s.From % _width != s.To % _width && s.From % _area / _width != s.To % _area / _width ? 1.41421 : 1));

    private PlannedWay Describe(Net net) => new(net.Name,
        net.Steps.Where(s => s.From / _area == s.To / _area).Select(s => new PlannedLeg(_layers[s.From / _area], Middle(s.From % _area).ToCoordPoint(), Middle(s.To % _area).ToCoordPoint())).ToList(),
        net.Steps.Count(s => s.From / _area != s.To / _area), Coord.FromRaw((int)LengthOf(net)));

    private List<TightSpot> FindTight()
    {
        // Sides with half a track too many or more, those next to each other together.
        var over = new Dictionary<int, (double Use, double Room)>();
        for (var i = 0; i < _useE.Length; i++)
        {
            if (_useE[i] > 0.01) Note(_useE[i], Room(i, true));
            if (_useN[i] > 0.01) Note(_useN[i], Room(i, false));
            void Note(double use, double room)
            {
                if (use - room > 0.5 && (!over.TryGetValue(i, out var had) || had.Use - had.Room < use - room)) over[i] = (use, room);
            }
        }
        var spots = new List<TightSpot>();
        var seen = new HashSet<int>();
        foreach (var first in over.Keys.Order().ToList())
        {
            if (!seen.Add(first)) continue;
            var cluster = new List<int> { first };
            for (var i = 0; i < cluster.Count; i++) cluster.AddRange(Round(cluster[i]).Where(n => over.ContainsKey(n) && seen.Add(n)));
            var worst = cluster.MaxBy(n => over[n].Use - over[n].Room);
            var here = cluster.ToHashSet();
            var points = cluster.Select(n => Middle(n % _area)).ToList();
            var at = new Pt(points.Average(p => p.X), points.Average(p => p.Y));
            var reach = points.Max(p => NetGraph.Length(p, at)) + 2 * _cell;
            var layer = _layers[first / _area];
            var near = _board.Index.Near(layer, at.X - reach, at.Y - reach, at.X + reach, at.Y + reach).Where(s => s.Component?.Designator is not null)
                .GroupBy(s => s.Component!.Designator!).OrderBy(g => g.Min(s => NetGraph.Length(at, new Pt((s.MinX + s.MaxX) / 2, (s.MinY + s.MaxY) / 2)))).Select(g => g.Key).ToList();
            spots.Add(new TightSpot(at.ToCoordPoint(), layer, over[worst].Use, over[worst].Room,
                _nets.Where(n => n.Steps.Any(s => here.Contains(s.From) || here.Contains(s.To))).Select(n => n.Name).ToList(), near));
        }
        return spots.OrderByDescending(s => s.Wanted - s.Room).ToList();
    }
}
