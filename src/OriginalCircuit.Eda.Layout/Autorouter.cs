using System.Diagnostics;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>
/// Routes a board of any format by its own design rules. What is on the board stays as it is. New tracks may at first
/// cross each other; each pass makes that dearer and routes again what is in conflict, until nothing is. The same board
/// and options always give the same result, unless a time limit cuts it short.
/// </summary>
public sealed partial class Autorouter
{
    private readonly RoutingOptions _options;
    private readonly LayoutBoard _board;
    private readonly BoardRules _rules;
    private readonly ShapeIndex _routed = new(LayoutBoard.Millimetre);
    private readonly Dictionary<string, NetPlan> _nets = new(StringComparer.OrdinalIgnoreCase);
    private readonly double _pitch;
    private readonly Pt _origin;
    private readonly int _gridWidth, _gridHeight;
    private readonly GridSearch _search;
    private readonly Dictionary<int, float[]> _history = new();
    private readonly int[] _layers;
    private readonly IReadOnlyDictionary<int, LayerUse> _uses;
    private readonly IPcbDocument _document;
    private readonly List<PairPlan> _pairs = [];
    private HashSet<string> _settled = [];   // nets whose new tracks stay where they are while others look for their ways
    private bool _keepAll;   // whether new tracks of other nets may no longer be crossed
    private CancellationToken _ct;

    private sealed class Wiring
    {
        public required NetPlan Net { get; init; }
        public List<(int Layer, List<Pt> Points, double Width)> Runs { get; init; } = [];
        public List<RoutedVia> Vias { get; init; } = [];
        public List<CopperShape> Shapes { get; set; } = [];
        public List<object>? Originals { get; init; }   // when it was on the board already: the tracks and vias it is
        public Pt[]? Ends { get; init; }   // of a pair's side-by-side part: the only places to join it at
        public double Coupled { get; set; }   // how much of it runs beside the other of its pair
        public double? Amperes { get; set; }  // what is behind it, where that is known
        public bool IsTrunk { get; set; }     // whether it joins large pieces of a net that carries much, and is as wide as there is room for
    }

    // A net to route, with what its rules say.
    private sealed class NetPlan
    {
        public required string Net { get; init; }
        public required int[] Layers { get; set; }                  // the layers it may be routed on
        public int[] Exits { get; init; } = [];                     // those of them that are there only to get from its pads to the others
        public double[] Widths { get; set; } = [];                  // the width on each
        public double[] MinWidths { get; set; } = [];
        public double[]? Wished { get; set; }                       // what to make it where there is room in the end, if more
        public Coord ViaDiameter { get; set; }
        public Coord ViaHole { get; set; }
        public double[]? Needed { get; set; }                       // how wide it has to be for its current, where that is known: a place too narrow is a fault and no blemish
        public (Coord Diameter, Coord Hole)? LeastVia { get; set; }    // where one large enough for its current finds no way
        public List<Wiring> Routes { get; } = [];
        public List<List<CopperShape>> Islands { get; set; } = [];
        public Dictionary<object, RoutingFailure> Failures { get; } = new(ReferenceEqualityComparer.Instance);   // by a pad of the piece that could not be joined
        public double Order { get; set; }
        public int Turn { get; init; }                              // what was asked for: lower goes first
        public PairPlan? Pair { get; set; }
        public BusPlan? Bus { get; set; }
        public bool IsFast { get; init; }
        public bool Carries => Needed is not null;
        public IReadOnlyDictionary<int, UsualTrack> Usual { get; init; } = new Dictionary<int, UsualTrack>();   // by layer, whatever it carries
        public (Coord Diameter, Coord Hole) UsualVia { get; init; }
        public double Ring => (ViaDiameter - ViaHole).ToRaw() / 2.0;      // the copper round its vias' holes
        public (Coord Diameter, Coord Hole)? GridVia { get; init; }    // a smaller one for between the balls of a grid
        public bool IsSupply { get; init; }
        public bool IsGiven { get; init; }                         // whether its width was asked for
        public bool IsHeavy { get; set; }                          // whether any of it has to be wide for its current
        public PadCurrents? Currents { get; init; }                // what each of its pads takes, where that is known: its connections are then not all alike
        public List<List<CopperShape>>? Chain { get; set; }         // its pads in the order they are to be joined in, one after another
    }

    /// <summary>Prepares to route a board.</summary>
    /// <param name="board">The board.</param>
    /// <param name="options">How to route it.</param>
    public Autorouter(IPcbDocument board, RoutingOptions? options = null)
    {
        _options = options ?? new RoutingOptions();
        _rules = new BoardRules(board, _options.DefaultClearance);
        var padNets = board.Pads.Select(p => p.NetName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var copper = board.Layers.Where(l => l.IsCopper).Select(l => l.Id).ToList();
        bool Asked(string? net) => net is not null && padNets.Contains(net) && (_options.Nets is null || _options.Nets.Contains(net, StringComparer.OrdinalIgnoreCase));
        bool Movable(object o) => o switch
        {
            IPcbTrack t => Asked(t.NetName) && _options.MayMove!(o),
            IPcbVia v => Asked(v.NetName) && v.StartLayer == copper[0] && v.EndLayer == copper[^1] && _options.MayMove!(o),
            _ => false,
        };
        _document = board;
        _board = new LayoutBoard(board, _rules, _options.MayMove is null ? null : Movable);
        if (_board.Signal.Length == 0) throw new ArgumentException("The board has no signal layer to route on.", nameof(board));
        _uses = LayerUses.Read(board, _options.LayerUses);
        _layers = _options.Layers is { } asked ? _board.Signal.Where(asked.Contains).ToArray() : UsableLayers();

        foreach (var net in _board.ByNet.Select(g => g.Key).Where(n => _options.Nets is null || _options.Nets.Contains(n, StringComparer.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase))
            _nets[net] = Plan(net);

        PlanBuses();
        var used = _nets.Values.SelectMany(n => n.Widths).DefaultIfEmpty(_options.DefaultWidth.ToRaw()).Min();
        _pitch = _options.Grid?.ToRaw() ?? Math.Clamp(used * 0.9, 0.05 * LayoutBoard.Millimetre, 0.1 * LayoutBoard.Millimetre);
        double minX, minY, maxX, maxY;
        if (_board.Edge is { } edge)
            (minX, minY, maxX, maxY) = (edge.Outer.Min(p => p.X), edge.Outer.Min(p => p.Y), edge.Outer.Max(p => p.X), edge.Outer.Max(p => p.Y));
        else
        {
            var margin = 5 * LayoutBoard.Millimetre;
            var all = _board.Shapes.DefaultIfEmpty(new CopperShape { Source = board, Kind = PcbScopeTest.Region, Layer = 0, Lines = [(default, default)] }.Measure()).ToList();
            (minX, minY, maxX, maxY) = (all.Min(s => s.MinX) - margin, all.Min(s => s.MinY) - margin, all.Max(s => s.MaxX) + margin, all.Max(s => s.MaxY) + margin);
        }
        if (_options.MayMove is not null) Lift(Movable);
        // The grid keeps to whole steps from the format's origin, so that tracks fall on round numbers.
        _origin = new Pt(Math.Floor(minX / _pitch) * _pitch, Math.Floor(minY / _pitch) * _pitch);
        _gridWidth = (int)Math.Ceiling((maxX - _origin.X) / _pitch) + 1;
        _gridHeight = (int)Math.Ceiling((maxY - _origin.Y) / _pitch) + 1;
        _search = new GridSearch(_pitch, _origin, _gridWidth, _gridHeight);
        foreach (var layer in _nets.Values.SelectMany(n => n.Layers).Union(_layers)) _history[layer] = new float[((_gridWidth + 1) / 2) * ((_gridHeight + 1) / 2 + 1)];
        foreach (var o in _options.Fought)
        {
            void Bump(int layer, Pt at, float weight)
            {
                this.Bump(layer, at, weight);
                Wear(layer, at, weight);
            }
            if (o is IPcbVia v) foreach (var layer in _history.Keys) Bump(layer, Pt.Of(v.Location), 1);
            if (o is not IPcbTrack t) continue;
            var (a, b) = (Pt.Of(t.Start), Pt.Of(t.End));
            var steps = (int)Math.Ceiling(Distance(a, b) / (2 * _pitch));
            for (var i = 0; i <= steps; i++) Bump(t.Layer, steps == 0 ? a : new Pt(a.X + (b.X - a.X) * i / steps, a.Y + (b.Y - a.Y) * i / steps), 1);
        }
    }

    // Those that are not a ground.
    private int[] UsableLayers() => _board.Signal.Where(l => _uses[l] != LayerUse.Ground).DefaultIfEmpty(_board.Signal[0]).ToArray();

    private NetPlan Plan(string net)
    {
        var layers = new List<(int Layer, double Width, double Min)>();
        var asked = _options.ForNet?.Invoke(net);
        // A supply whose current has nothing but tracks to go by.
        var whole = _options.Amperes?.Invoke(net);
        var currents = whole is null ? PadCurrents.Of(_document, _options.Supplies?.Invoke(net)) : null;
        var isSupply = _rules.RoleOf(net) is NetRole.Power or NetRole.Ground || whole is > 0 || currents is not null;
        var tracksOnly = isSupply && !_board.Planes.ContainsValue(net) && !_document.Zones.Any(z => string.Equals(z.NetName, net, StringComparison.OrdinalIgnoreCase));
        foreach (var layer in ((asked?.Layers ?? _options.Buses.FirstOrDefault(b => b.Nets.Contains(net, StringComparer.OrdinalIgnoreCase))?.Layers) is { } own ? _board.Signal.Where(own.Contains) : _layers).Where(l => _rules.MayRoute(net, l) && _options.MayUse?.Invoke(net, l) != false)) Take(layer);
        // Layers for supplies are for supplies, unless they are all there is.
        if (asked?.Layers is null && _options.Layers is null && !isSupply && layers.Any(l => _uses[l.Layer] != LayerUse.Power)) layers.RemoveAll(l => _uses[l.Layer] == LayerUse.Power);
        // Pads that are on none of them are led down to them: a short piece on their own layer, and a via.
        var among = layers.Select(l => l.Layer).ToHashSet();
        var exits = among.Count == 0 ? [] : BoardConnectivity.Islands(_board, net, []).Where(i => i.Any(s => s.Source is IPcbPad) && !i.Any(s => among.Contains(s.Layer)))
            .SelectMany(i => i.Where(s => s.Source is IPcbPad)).Select(s => s.Layer).Distinct().Where(l => _board.Signal.Contains(l) && _rules.MayRoute(net, l)).Order().ToArray();
        foreach (var layer in exits) Take(layer);

        void Take(int layer)
        {
            if (_rules.PairGap(net, layer)?.Width is { } side) layers.Add((layer, side.Preferred.ToRaw(), side.Min.ToRaw()));
            else if (_rules.TrackWidth(net, layer) is { } w)
            {
                double width = w.Preferred.ToRaw(), least = w.Min.ToRaw(), most = w.Max.ToRaw();
                if (asked?.Width is { } told) width = Math.Clamp(told.ToRaw(), least, most);
                else if (tracksOnly && Math.Min(most, _options.SupplyWidth.ToRaw()) is var wide && wide > width) (width, least) = (wide, width);
                layers.Add((layer, width, least));
            }
            else if (!_rules.HasWidthRule(net, layer))
            {
                var width = _options.DefaultWidth.ToRaw();
                var wide = asked?.Width?.ToRaw() ?? (tracksOnly ? Math.Max(width, _options.SupplyWidth.ToRaw()) : width);
                layers.Add((layer, wide, Math.Min(wide, width)));
            }
        }
        var plan = new NetPlan
        {
            Net = net, Layers = layers.Select(l => l.Layer).ToArray(), Exits = exits, Turn = asked?.Order ?? 0, IsFast = _rules.IsFast(net), IsSupply = isSupply, IsGiven = asked?.Width is not null, Currents = currents,
            Usual = layers.ToDictionary(l => l.Layer, l => new UsualTrack(l.Width, l.Min, _rules.TrackWidth(net, l.Layer)?.Max.ToRaw() ?? double.PositiveInfinity)),
            // A supply is mostly outside the grids: it has small ones only where nothing else gets through.
            UsualVia = (isSupply ? null : _board.Grids.For(net)) ?? _rules.ViaToUse(net, _options.DefaultViaDiameter, _options.DefaultViaHole), GridVia = isSupply ? _board.Grids.For(net) : null,
        };
        Carry(plan, currents?.All ?? whole);
        plan.IsHeavy = plan.Carries;
        if (currents is not null) Carry(plan, null);
        return plan;
    }

    /// <summary>Routes the board. Nothing is added to it: see <see cref="RoutingResult.Apply"/>.</summary>
    /// <param name="progress">Told of each net as it is worked on.</param>
    /// <param name="cancellationToken">Stops the work, with nothing to show for it.</param>
    /// <returns>The tracks and vias, all within their rules, and what could not be joined.</returns>
    public RoutingResult Route(IProgress<RoutingProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        _ct = cancellationToken;
        var clock = Stopwatch.StartNew();
        var skipped = new List<RoutingFailure>();
        var work = new List<NetPlan>();
        var before = 0;
        foreach (var net in _nets.Values)
        {
            net.Chain = net.Pair is null ? ChainOf(net.Net) : null;
            net.Islands = BoardConnectivity.Islands(_board, net.Net, net.Routes.SelectMany(r => r.Shapes).ToList());
            before += Math.Max(0, Open(net).Count - 1);
            if (Open(net).Count < 2)
            {
                // Joined, but it may have to make way.
                if (net.Routes.Count == 0) continue;
                net.Order = Extent(net);
                work.Add(net);
                continue;
            }
            var pad = Open(net)[0].First(s => s.Source is IPcbPad);
            if (net.Layers.Length == 0) skipped.Add(new RoutingFailure(net.Net, LayoutBoard.Describe(pad), Middle(pad).ToCoordPoint(), "Its rules leave it no layer to be routed on.", []));
            else
            {
                net.Order = Extent(net);
                work.Add(net);
            }
        }

        PlanPairs(work);
        _planned = _options.Planned ?? (_options.PlanFirst ? PlanLayers(_document, _board, _options) : _planned);
        var lifted = work.SelectMany(n => n.Routes).ToList();
        int pass = 0, conflicts = 0;
        // Pairs first, since they need the most room, and what else is fast; then short nets, which have the fewest ways to go.
        List<NetPlan> Sorted(IEnumerable<NetPlan> nets) => nets.Select(n => n.Pair?.P ?? n).Distinct()
            .OrderBy(n => n.Pair is { } two ? Math.Min(two.P.Turn, two.N.Turn) : n.Turn).ThenBy(n => n.Pair is null).ThenBy(n => !n.IsFast).ThenBy(n => n.Order).ThenBy(n => n.Net, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var net in work.OrderBy(n => n.Order)) LayTrunks(net);
        var laid = work.SelectMany(n => n.Routes).ToList();
        _trunksStay = true;
        if (!_options.Bands)
        {
            Negotiate(0.7);
            _trunksStay = false;
            Negotiate(1);
        }
        else
        {
            var fresh = _history.ToDictionary(h => h.Key, h => (float[])h.Value.Clone());
            // What is not for bands first, and settled among itself: the bands go round it.
            var led = work.Where(IsLed).ToList();
            OnPlannedLayers(led, () =>
            {
                Negotiate(0.2, work.Where(n => n.Pair is not null));
                RouteLed(led, Until(0.25), progress, nets => Negotiate(0.25, nets));
            });
            RouteLed(led, Until(0.3), progress, nets => Negotiate(0.3, nets));
            // What is slow goes round those, unless that leaves something open, and round what carries a current that is known.
            _settled = led.Concat(work.Where(n => n.Pair is not null && n.IsFast)).Select(n => n.Net).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Negotiate(0.33, work.Where(n => n is { IsHeavy: true, IsFast: false, Pair: null, Bus: null }));
            _settled.UnionWith(work.Where(n => n.IsHeavy).Select(n => n.Net));
            Negotiate(0.35, work.Where(GoesOnGrid));
            RouteBands(work, Until(0.4), progress, relay: false);
            // What is left may fit without moving anything. If not, what is there is only given up for something better.
            Fill();
            var best = Keep();
            // For a few, what is near them can move.
            foreach (var part in new[] { 0.5, 0.6 })
            {
                if (best.Open > 0 && best.Open <= Math.Max(4, work.Count / 10))
                {
                    Negotiate(part);
                    best = Better(best);
                }
                (_settled, _trunksStay) = ([], false);
            }
            // For many, bands that push each other out one at a time get nowhere: all of it is done again on the grid, where everything
            // can be in everything's way at first and prices settle who gives way.
            if (best.Open > 0)
            {
                foreach (var net in work)
                {
                    foreach (var r in net.Routes.Except(laid).ToList()) Remove(r);
                    foreach (var r in laid.Where(r => ReferenceEquals(r.Net, net)).Except(net.Routes).ToList()) Add(r);
                    FindIslands(net);
                }
                foreach (var (layer, was) in fresh) _history[layer] = was;
                Heed(0.15f);
                Negotiate(0.9);
                Fill();
                var other = Keep();
                if (other.Open > best.Open || other.Open == best.Open && other.Length >= best.Length) Return(best);
                else
                {
                    // And then made into bands, which are pulled tight, and push for what is still open.
                    RouteBands(work, Until(1), progress, relay: true);
                    Fill();
                    Better(other);
                }
            }
        }

        GoRound();
        foreach (var net in work) Straighten(net);
        foreach (var net in work) Widen(net);
        foreach (var net in _nets.Values) net.Islands = BoardConnectivity.Islands(_board, net.Net, net.Routes.SelectMany(r => r.Shapes).ToList());
        var made = work.SelectMany(n => n.Routes).Where(r => r.Originals is null).ToList();
        var lost = lifted.Where(r => !r.Net.Routes.Contains(r)).SelectMany(r => r.Originals!).ToList();
        // What is there already need not be laid again.
        var gone = new HashSet<object>(lost, ReferenceEqualityComparer.Instance);
        var there = _document.Tracks.Where(t => !gone.Contains(t)).Select(t => (t.NetName, t.Layer, t.Start, t.End, t.Width)).ToHashSet();
        var tracks = made.SelectMany(r => r.Runs.SelectMany(run => run.Points.Zip(run.Points.Skip(1))
            .Select(s => new RoutedTrack(r.Net.Net, run.Layer, s.First.ToCoordPoint(), s.Second.ToCoordPoint(), Coord.FromRaw((int)Math.Round(run.Width))))))
            .Where(t => !there.Contains((t.NetName, t.Layer, t.Start, t.End, t.Width)) && !there.Contains((t.NetName, t.Layer, t.End, t.Start, t.Width))).ToList();
        return new RoutingResult(tracks, made.SelectMany(r => r.Vias).ToList(), skipped.Concat(work.SelectMany(n => n.Failures.Values)).ToList(), made.Count, Math.Max(1, pass))
        {
            Pairs = _pairs.Where(p => p.P.Routes.Concat(p.N.Routes).Any(r => r.Originals is null)).Select(Report).ToList(),
            Removed = lost, OpenBefore = before, OpenAfter = _nets.Values.Sum(n => Math.Max(0, Open(n).Count - 1)),
        };

        static NetPlan[] Both(NetPlan net) => net.Pair is { } pair ? [pair.P, pair.N] : [net];
        int Left() => work.Sum(n => Math.Max(0, Open(n).Count - 1));
        List<NetPlan> Todo() => Sorted(work.Where(n => Open(n).Count > 1));
        // Whether a part of the time there is has gone.
        Func<bool> Until(double part) => () => _options.TimeLimit is { } limit && clock.Elapsed > limit * part;

        (Dictionary<NetPlan, List<Wiring>> Routes, int Open, double Length) Keep() => (work.ToDictionary(n => n, n => n.Routes.ToList()), Left(), work.SelectMany(n => n.Routes).Sum(r => Cost(r).Whole));

        // A band pulled tight goes straight, also through copper it was led round when no pad lies between the two ways, and past places
        // with no room for the width it should have. Such a route looks for its way once more by itself, and takes it if it is worth it.
        void GoRound()
        {
            var late = Until(1.2);
            _keepAll = true;
            foreach (var (route, _) in work.Where(n => n.Pair is null && n.Bus is null).SelectMany(n => n.Routes).Where(r => r is { Originals: null, IsTrunk: false }).Select(r => (Route: r, Tolls: Cost(r).Tolls + 2 * Narrow(r)))
                         .Where(r => r.Tolls > WorthAnother * LayoutBoard.Millimetre).OrderByDescending(r => r.Tolls).ToList())
            {
                if (late()) break;
                cancellationToken.ThrowIfCancellationRequested();
                var net = route.Net;
                var (was, open) = (net.Routes.ToList(), Open(net).Count);
                var failures = net.Failures.ToList();
                Remove(route);
                FindIslands(net);
                Join(net, 0);
                var fresh = net.Routes.Except(was).ToList();
                if (Open(net).Count <= open && fresh.Sum(r => Cost(r).Whole + Narrow(r)) < (Cost(route).Whole + Narrow(route)) * 0.98) continue;
                foreach (var r in fresh) Remove(r);
                Add(route);
                net.Failures.Clear();
                foreach (var (pad, failure) in failures) net.Failures[pad] = failure;
                FindIslands(net);
            }
            _keepAll = false;
        }

        void Return((Dictionary<NetPlan, List<Wiring>> Routes, int Open, double Length) to)
        {
            foreach (var (net, routes) in to.Routes)
            {
                foreach (var r in net.Routes.Except(routes).ToList()) Remove(r);
                foreach (var r in routes.Except(net.Routes).ToList()) Add(r);
            }
            foreach (var net in to.Routes.Keys) FindIslands(net);
            Fill();
        }

        // Keeps what there is now if it is better than what there was, and that otherwise.
        (Dictionary<NetPlan, List<Wiring>> Routes, int Open, double Length) Better((Dictionary<NetPlan, List<Wiring>> Routes, int Open, double Length) than)
        {
            var now = Keep();
            if (now.Open < than.Open || now.Open == than.Open && now.Length < than.Length) return now;
            Return(than);
            return than;
        }

        // Joins what can be with everything else where it is.
        void Fill()
        {
            foreach (var net in work) net.Failures.Clear();
            _keepAll = true;
            foreach (var net in Todo()) JoinAll(net, 0);
            _keepAll = false;
        }

        // Joins what is open with others in the way, and lets those that clash choose again, dearer each time, until none does.
        void Negotiate(double part, IEnumerable<NetPlan>? only = null)
        {
            var isLate = Until(part);
            var todo = only is null ? Todo() : Sorted(only.Where(n => Open(n).Count > 1));
            foreach (var net in todo) foreach (var n in Both(net)) n.Failures.Clear();
            var congestion = 2f;
            for (var turn = 1; todo.Count > 0; turn++)
            {
                pass++;
                foreach (var net in todo)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    JoinAll(net, congestion);
                    progress?.Report(new RoutingProgress(pass, net.Net, _nets.Values.Sum(n => n.Routes.Count), conflicts, _nets.Values.Sum(n => n.Failures.Count)));
                }
                // Two that keep wanting one place need more to part them than ones that have just met.
                var clashing = Clashes(bump: true, 1 + turn * 0.3f);
                conflicts = clashing.Count;
                if (conflicts == 0) break;
                if (turn >= _options.MaxPasses || isLate())
                {
                    // Settle: take out the route most in the way until none is, then look for free ways for those taken out.
                    var removed = new HashSet<NetPlan>();
                    while (clashing.Count > 0)
                    {
                        var worst = clashing.OrderByDescending(c => c.Value).ThenBy(c => c.Key.Net.Net, StringComparer.OrdinalIgnoreCase).First().Key;
                        TakeOut(worst);
                        removed.Add(worst.Net.Pair?.P ?? worst.Net);
                        clashing = Clashes(bump: false);
                    }
                    _keepAll = true;
                    foreach (var net in Sorted(removed))
                    {
                        FindIslands(net);
                        JoinAll(net, 0);
                    }
                    _keepAll = false;
                    break;
                }
                foreach (var route in clashing.Keys) TakeOut(route);
                todo = Sorted(clashing.Keys.Select(r => r.Net));
                if (turn % 2 == 1) todo.Reverse();   // nor should the same one always choose first
                foreach (var net in todo) FindIslands(net);
                congestion = Math.Min(congestion * 1.5f, 500);
            }
        }
    }

    // Takes the tracks and vias that may move as routes of ours: what lies joined between pads is one.
    private void Lift(Func<object, bool> movable)
    {
        var parts = _document.Tracks.Where(t => movable(t)).Select(t => (Net: t.NetName!, Object: (object)t))
            .Concat(_document.Vias.Where(v => movable(v)).Select(v => (Net: v.NetName!, Object: (object)v))).ToLookup(o => o.Net, o => o.Object, StringComparer.OrdinalIgnoreCase);
        foreach (var net in _nets.Values)
        {
            var pads = _board.ByNet[net.Net].Where(s => s.Source is IPcbPad).ToList();
            var pieces = parts[net.Net].Select(o =>
            {
                var piece = new Wiring { Net = net };
                if (o is IPcbTrack t) piece.Runs.Add((t.Layer, [Pt.Of(t.Start), Pt.Of(t.End)], t.Width.ToRaw()));
                else if (o is IPcbVia v) piece.Vias.Add(new RoutedVia(net.Net, v.Location, v.Diameter, v.HoleSize, v.StartLayer, v.EndLayer));
                Shape(piece);
                return (Object: o, Piece: piece, Pads: pads.Where(p => piece.Shapes.Any(s => Touch(s, p))).Select(p => p.Source).ToHashSet(ReferenceEqualityComparer.Instance));
            }).ToList();
            var group = Enumerable.Range(0, pieces.Count).ToArray();
            int Root(int i) => group[i] == i ? i : group[i] = Root(group[i]);
            for (var i = 0; i < pieces.Count; i++)
                for (var j = 0; j < i; j++)
                    if (Root(i) != Root(j) && !pieces[i].Pads.Overlaps(pieces[j].Pads) && pieces[i].Piece.Shapes.Any(s => pieces[j].Piece.Shapes.Any(o => Touch(s, o)))) group[Root(i)] = Root(j);
            foreach (var g in Enumerable.Range(0, pieces.Count).GroupBy(Root))
            {
                var whole = new Wiring
                {
                    Net = net, Runs = g.SelectMany(i => pieces[i].Piece.Runs).ToList(), Vias = g.SelectMany(i => pieces[i].Piece.Vias).ToList(), Originals = g.Select(i => pieces[i].Object).ToList(),
                };
                Shape(whole);
                Add(whole);
            }
        }
    }

    /// <summary>
    /// Routes a board and pours its zones, in turn, until all is joined or nothing more can be: new tracks cut up what is
    /// poured, and a pour may leave pads out that it used to reach. Each round after the first may move what the ones before it
    /// laid. The result is on the board.
    /// </summary>
    /// <param name="board">The board.</param>
    /// <param name="pour">Pours the board's zones, in place of their earlier copper.</param>
    /// <param name="options">How to route it.</param>
    /// <param name="rounds">How many rounds at most.</param>
    /// <param name="progress">Told of each net as it is worked on.</param>
    /// <param name="cancellationToken">Stops the work, leaving the board as the last whole round did.</param>
    /// <returns>What each round did.</returns>
    public static IReadOnlyList<RoutingResult> RouteAndPour(IPcbDocument board, Action pour, RoutingOptions? options = null, int rounds = 10,
        IProgress<RoutingProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        options ??= new RoutingOptions();
        var laid = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var results = new List<RoutingResult>();
        // What was there before and may make way: single objects, and whole nets.
        var loose = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var looseNets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pairNets = board.DifferentialPairs.SelectMany(p => new[] { p.PositiveNetName, p.NegativeNetName }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var poured = board.Zones.Select(z => z.NetName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The nets joined so far. One that is open again was joined by copper its pour then took away: next time that is not
        // what it is joined by, or two pours could cut each other up for ever.
        var joined = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // What each round took out again: two nets that push each other out of one place would do so in every round.
        var fought = new List<object>();
        int unjoined = int.MaxValue, vain = 0;
        // Down to the planes first. What stands in the way of a signal there may move like any other track.
        if (options.DropSupplies)
            laid.UnionWith(FanOut.Supplies(board, new FanOutOptions { ViaInPad = options.ViaInPad, SupplyWidth = options.SupplyWidth, Amperes = options.Amperes, Supplies = options.Supplies, Areas = options.Areas, Pads = p => options.Nets?.Contains(p.NetName!, StringComparer.OrdinalIgnoreCase) != false
                && !options.Areas.Any(a => a.Closes(p.NetName!, null) && new CopperArea(a.Outline.Select(Pt.Of).ToArray()).Contains(Pt.Of(p.Location))) }).Apply(board));
        Centre();
        pour();
        // One plan for all rounds, or what one laid by it the next would move.
        if (options is { PlanFirst: true, Planned: null }) options = options with { Planned = PlanLayers(board, new LayoutBoard(board, new BoardRules(board, options.DefaultClearance)), options) };
        for (var round = 0; round < rounds; round++)
        {
            var result = new Autorouter(board, options with
            {
                MayMove = o => MayMove(o) || loose.Contains(o) || NetOf(o) is { } net && looseNets.Contains(net),
                Nets = options.Nets is null ? null : [.. options.Nets, .. looseNets, .. loose.Select(NetOf).OfType<string>()],
                Firm = joined,
                Fought = fought,
            }).Route(progress, cancellationToken);
            var more = options.MakeWay && Loosen(result.Failures);
            if (result.Removed.Any(o => !MayMove(o)) && result.Failures.Count >= unjoined)
            {
                // It moved what was there for nothing: leave the board as it is, and see what else could make way.
                if (more) continue;
                break;
            }
            if (results.Count > 0 && result.Removed.Count > 0 && result.OpenAfter >= result.OpenBefore)
            {
                // It only moved things about. The board stays as it is; another way may be found when what was fought over is dearer.
                fought.AddRange(result.Removed);
                if (++vain < 3 || more) continue;
                break;
            }
            vain = 0;
            results.Add(result);
            unjoined = result.Failures.Count;
            if (result.Connections == 0 && result.Removed.Count == 0)
            {
                if (more) continue;
                break;
            }
            laid.ExceptWith(result.Removed);
            fought.AddRange(result.Removed);
            laid.UnionWith(result.Apply(board));
            Centre();
            joined.UnionWith(result.Tracks.Select(t => t.NetName).Concat(result.Vias.Select(v => v.NetName)));
            pour();
        }
        // What made way may have left ends that lead nowhere.
        var tidied = RoutingRepair.TakeDeadEnds(board, laid.Contains).Taken.Count > 0;
        if (WidenVias(board, laid, options) || tidied) pour();
        if (AddVias(board, laid, options)) pour();
        return results;

        void Centre() => laid.UnionWith(RoutingRepair.EndAtCentres(board, laid.Contains));
        bool MayMove(object o) => laid.Contains(o) || options.MayMove?.Invoke(o) == true;
        static string? NetOf(object o) => o switch { IPcbTrack t => t.NetName, IPcbVia v => v.NetName, _ => null };

        // Lets go of what walls in the failed connections; false when all of it already was. A net with a pour can be large, and
        // its copper mostly has nothing to do with this: of that, only what is in the way.
        bool Loosen(IEnumerable<RoutingFailure> failures)
        {
            var more = false;
            foreach (var o in failures.SelectMany(f => f.Walls))
                if (NetOf(o) is { } net && !pairNets.Contains(net) && !MayMove(o))
                    more |= poured.Contains(net) ? loose.Add(o) : looseNets.Add(net);
            return more;
        }
    }

    // What a route costs in all, as a length, and how much of that is for where it runs.
    private (double Whole, double Tolls) Cost(Wiring route)
    {
        double length = 0, tolls = 0;
        foreach (var run in route.Runs)
        {
            var dear = Tolls(route.Net.Net, run.Layer);
            foreach (var (a, b) in run.Points.Zip(run.Points.Skip(1)))
            {
                length += Distance(a, b);
                if (dear is not null) tolls += Toll(dear, a, b);
            }
        }
        return (length + tolls + route.Vias.Count * ViaCost(route.Net.Net) * LayoutBoard.Millimetre, tolls);
    }

    // How much dearer a millimetre is where a net's tracks have no room to be as wide as they should: by as much as it carries worse.
    // Where that would be too little for a current that is known, by much more.
    private static float NarrowCost(NetPlan net, int slot, double width)
    {
        var full = FullWidth(net, slot);
        if (net.Carries) return full > width + 1 ? (float)Math.Clamp(4 * (full / width - 1), 3, 9) : 0;
        return full > 1.4 * width ? (float)Math.Min(full / width - 1, 2) : 0;
    }

    private static double FullWidth(NetPlan net, int slot) => net.Needed?[slot] ?? Math.Max(net.Wished?[slot] ?? 0, net.Widths[slot]);

    // What a straight piece costs on top of its length for where it has no room to be as wide as it should.
    private double Narrow(NetPlan net, int layer, double width, Pt a, Pt b)
    {
        if (net.Pair is not null || Array.IndexOf(net.Layers, layer) is not (var slot and >= 0) || NarrowCost(net, slot, width) is not (var cost and > 0)) return 0;
        return cost * Tight(a, b);

        double Tight(Pt from, Pt to)
        {
            if (Free(net, layer, from, to, FullWidth(net, slot), true)) return 0;
            var length = Distance(from, to);
            if (length < 4 * _pitch) return length;
            var middle = (from + to) * 0.5;
            return Tight(from, middle) + Tight(middle, to);
        }
    }

    private double Narrow(Wiring route)
    {
        using var _ = Carrying(route.Net, route.Amperes);
        return route.Runs.Sum(run => run.Points.Zip(run.Points.Skip(1)).Sum(s => Narrow(route.Net, run.Layer, run.Width, s.First, s.Second)));
    }

    private const double WorthAnother = 1.5;        // how dear, in millimetres, the places a route runs through must be for it to look for others

    private void JoinAll(NetPlan net, float congestion)
    {
        if (net.Pair is { } pair) JoinPair(pair, congestion);
        else Join(net, congestion);
    }

    private void FindIslands(NetPlan net)
    {
        foreach (var n in net.Pair is { } pair ? [pair.P, pair.N] : new[] { net })
            n.Islands = BoardConnectivity.Islands(_board, n.Net, n.Routes.SelectMany(r => r.Shapes).ToList());
    }

    // Takes a route out; with one of a pair's goes all of the pair.
    private void TakeOut(Wiring route)
    {
        if (route.Net.Pair is { } pair)
            foreach (var r in pair.P.Routes.Concat(pair.N.Routes).ToList()) Remove(r);
        else if (route.Net.Routes.Contains(route)) Remove(route);
    }

    // The pieces of a net that want joining: those with a pad, and the poured copper they can be joined to.
    private static List<List<CopperShape>> Open(NetPlan net) => net.Islands.Where(i => i.Any(s => s.Source is IPcbPad)).ToList();

    private static double Extent(NetPlan net)
    {
        var shapes = net.Islands.SelectMany(i => i).Where(s => s.Kind != PcbScopeTest.Zone).ToList();
        return shapes.Max(s => s.MaxX) - shapes.Min(s => s.MinX) + shapes.Max(s => s.MaxY) - shapes.Min(s => s.MinY);
    }

    private static Pt Middle(CopperShape s) => new((s.MinX + s.MaxX) / 2, (s.MinY + s.MaxY) / 2);

    private static double Apart(CopperShape a, CopperShape b)
    {
        double dx = Math.Max(0, Math.Max(a.MinX - b.MaxX, b.MinX - a.MaxX)), dy = Math.Max(0, Math.Max(a.MinY - b.MaxY, b.MinY - a.MaxY));
        return Math.Sqrt(dx * dx + dy * dy);
    }

    // Joins what can be joined of a net's pieces.
    private void Join(NetPlan net, float congestion)
    {
        if (net.Chain is { } chain)
        {
            JoinChain(net, chain, congestion);
            return;
        }
        while (true)
        {
            var open = Open(net);
            if (open.Count < 2) return;
            // From what draws to what brings: what is behind a piece is then known.
            var source = open.Where(i => !i.Any(s => net.Failures.ContainsKey(s.Source))).OrderBy(i => i.Any(s => s.Kind == PcbScopeTest.Zone)).ThenBy(i => net.Currents?.Brings(i) == true).ThenByDescending(i => HeavyDraw(net, i)).ThenBy(i => i.Count).FirstOrDefault();
            if (source is null || open.Count(i => !ReferenceEquals(i, source)) == 0) return;
            var others = net.Islands.Where(i => !ReferenceEquals(i, source) && (i.Any(s => s.Source is IPcbPad) || i.Any(s => s.Kind == PcbScopeTest.Zone))).ToList();
            // What draws much goes to where that comes from, and not by way of what lies nearer and draws little.
            if (HeavyDraw(net, source) > 0 && others.Where(o => net.Currents!.Brings(o) || o.Any(s => s.Kind == PcbScopeTest.Zone)).ToList() is { Count: > 0 } bringing && bringing.Count < others.Count
                && Connect(net, source, bringing, congestion, quiet: true)) continue;
            if (Connect(net, source, others, congestion)) continue;
            // Two pieces that cannot be joined are one failure, not two.
            if (open.Count == 2 && net.Failures.Count > 0 && open.Any(i => i.Any(s => net.Failures.ContainsKey(s.Source)))) return;
        }
    }

    private bool Connect(NetPlan net, List<CopperShape> source, List<List<CopperShape>> others, float congestion, bool quiet = false)
    {
        var amperes = net.Currents?.Between(source, others.SelectMany(o => o));
        using var _ = Carrying(net, amperes);
        if ((Firmly() ?? Find(net, source, others, congestion, quiet)) is not { } found) return false;
        found.Route.Amperes = amperes;
        Add(found.Route);
        // The way there may touch other pieces of the net as well.
        foreach (var touched in found.Touched) net.Islands.Remove(touched);
        net.Islands.Remove(source);
        net.Islands.Add([.. source, .. found.Route.Shapes, .. found.Touched.SelectMany(t => t)]);
        return true;

        // A way that ends on neither side at poured copper.
        (Wiring Route, List<List<CopperShape>> Touched)? Firmly()
        {
            if (_options.Firm?.Contains(net.Net) != true || _board.Planes.ContainsValue(net.Net)) return null;
            static List<CopperShape> Solid(List<CopperShape> island) => island.Where(s => s.Kind != PcbScopeTest.Zone).ToList();
            var (from, to) = (Solid(source), others.Select(Solid).Where(o => o.Count > 0).ToList());
            if (from.Count == 0 || to.Count == 0 || Find(net, from, to, congestion, quiet: true) is not { } way) return null;
            var touched = way.Touched.Where(t => !ReferenceEquals(t, source)).ToList();
            return touched.Count == 0 ? null : (way.Route, touched);
        }
    }

    private (Wiring Route, List<List<CopperShape>> Touched)? Find(NetPlan net, List<CopperShape> source, List<List<CopperShape>> others, float congestion, bool quiet)
    {
        if (net.LeastVia is not { } least) return FindWay(net, source, others, congestion, quiet);
        if (FindWay(net, source, others, congestion, true) is { } way) return way;
        // With vias too thin for its current rather than not at all.
        var (diameter, hole) = (net.ViaDiameter, net.ViaHole);
        (net.ViaDiameter, net.ViaHole) = least;
        try { return FindWay(net, source, others, congestion, quiet); }
        finally { (net.ViaDiameter, net.ViaHole) = (diameter, hole); }
    }

    private (Wiring Route, List<List<CopperShape>> Touched)? FindWay(NetPlan net, List<CopperShape> source, List<List<CopperShape>> others, float congestion, bool quiet)
    {
        // Look round the nearest pair of shapes first, then farther, then everywhere.
        var near = (Distance: double.MaxValue, From: source[0], To: source[0]);
        foreach (var s in source)
            foreach (var t in others.SelectMany(o => o))
                if (Apart(s, t) is var d && d < near.Distance) near = (d, s, t);
        var margins = new[] { Math.Max(2 * LayoutBoard.Millimetre, near.Distance * 0.5), Math.Max(10 * LayoutBoard.Millimetre, near.Distance * 1.5), double.PositiveInfinity };
        var narrow = net.MinWidths.Zip(net.Widths).Any(w => w.First < w.Second - 1);
        bool Within(List<CopperShape> shapes)
        {
            var (x0, y0, x1, y1) = _search.Bounds;
            // Poured copper can be left by a via too, which is not among the starts.
            return !_board.Planes.ContainsValue(net.Net) && shapes.All(s => s.Kind != PcbScopeTest.Zone && s.MinX > x0 && s.MinY > y0 && s.MaxX < x1 && s.MaxY < y1);
        }
        foreach (var margin in quiet ? margins[..2] : margins)
        {
            var walled = true;
            foreach (var widths in narrow ? new[] { net.Widths, net.MinWidths } : [net.Widths])
            {
                if (!Prepare(net, source, others, near.From, near.To, margin, widths, out var starts, out var landings)) { walled = false; continue; }
                var end = Search(starts);
                walled &= end < 0 && !_search.LeftWindow && Within(source);
                if (end < 0) continue;
                var route = Build(net, _search.PathTo(end), widths, landings);
                if (Obstructed(route)) continue;
                // A way of no length: the pieces already lie over each other.
                var copper = route.Shapes.Count > 0 ? route.Shapes : source;
                var touched = net.Islands.Where(o => !ReferenceEquals(o, source) && o.Any(t => copper.Any(r => Touch(r, t)))).ToList();
                if (_board.Planes.ContainsValue(net.Net) && route.Vias.Count > 0)
                    touched.AddRange(others.Where(o => !touched.Contains(o) && o.Any(s => _board.Holes.Any(h => h.IsPlated && ReferenceEquals(h.Source, s.Source)))));
                if (touched.Count > 0) return (route, touched);
            }
            // Where neither end can be left, or reached, a wider look finds nothing more.
            if (walled) break;
            if (others.Count == 1 && !others[0].Any(s => s.Kind == PcbScopeTest.Zone) && !double.IsPositiveInfinity(margin) && Prepare(net, others[0], [source], near.To, near.From, margin, net.MinWidths, out var back, out _)
                && Search(back) < 0 && !_search.LeftWindow && Within(others[0])) break;
        }
        int Search(List<(int, float)> from) => _search.Run(from, (float)ViaCost(net.Net), InPadCost, congestion, Across(net), Along(net), Askew(net), _ct);
        if (quiet) return null;
        if (Prepare(net, source, others, near.From, near.To, margins[1], net.MinWidths, out var again, out _)) Search(again);
        // Which end is walled in? The one from which less can be reached.
        var pad = source.FirstOrDefault(s => s.Source is IPcbPad) ?? source[0];
        var (at, blockers, explored) = (pad, Blockers(net), _search.Explored);
        if (others.FirstOrDefault(o => o.Contains(near.To)) is { } target2 && target2.FirstOrDefault(s => s.Source is IPcbPad) is { } far
            && Prepare(net, target2, [source], near.To, near.From, margins[1], net.MinWidths, out var back2, out _)
            && Search(back2) < 0 && _search.Explored < explored)
            (at, blockers) = (far, Blockers(net));
        // What is on none of the net's layers cannot be left at all.
        var shut = new[] { source }.Concat(others).Where(o => !o.Any(s => s.Kind == PcbScopeTest.Zone || net.Layers.Contains(s.Layer))).Select(o => o.FirstOrDefault(s => s.Source is IPcbPad) ?? o[0]).FirstOrDefault();
        if (shut is not null) (at, blockers) = (shut, ([], []));
        net.Failures[pad.Source] = new RoutingFailure(net.Net, LayoutBoard.Describe(at), Middle(at).ToCoordPoint(),
            shut is not null ? $"It is on {_board.LayerName(shut.Layer)}, where the net may have no track, and no via leads from it to {string.Join(" or ", net.Layers.Select(_board.LayerName))}."
            : _keepAll ? "Every way is taken by other tracks." : "There is no way through.", blockers.Names) { Walls = blockers.Walls };
        return null;
    }

    private static bool Touch(CopperShape a, CopperShape b)
    {
        var slack = 1 + a.Slack + b.Slack;
        return a.Layer == b.Layer && a.MinX <= b.MaxX + slack && b.MinX <= a.MaxX + slack && a.MinY <= b.MaxY + slack && b.MinY <= a.MaxY + slack
            && CopperShape.Gap(a, b, slack).Gap <= slack;
    }

    // In millimetres of track.
    private double ViaCost(string net) => _options.ViaCost.ToMm() * (_rules.IsFast(net) ? _options.FastViaCost : 1);

    private float InPadCost => _options.ViaInPad == ViaInPad.LastResort ? 4 * (float)_options.ViaCost.ToMm() : 0;

    // Alternate layers prefer to run across and along the board, so that tracks on neighbouring layers cross. The outer ones run as they like.
    private float[] Across(NetPlan net) => _search.Layers.Select(l => OnPlan(net, l) * (Array.IndexOf(_layers, l) is var i && i > 0 && i < _layers.Length - 1 && i % 2 == 0 ? 1.3f : 1f)).ToArray();
    private float[] Along(NetPlan net) => _search.Layers.Select(l => OnPlan(net, l) * (Array.IndexOf(_layers, l) is var i && i > 0 && i < _layers.Length - 1 && i % 2 == 1 ? 1.3f : 1f)).ToArray();

    // Askew is as dear on every layer, but for one a net is only to leave: there it would be a cheap way on.
    private float[] Askew(NetPlan net) => _search.Layers.Select(l => 1.05f * (net.Exits.Contains(l) ? OnExit : 1)).ToArray();

    // Draws up the window for a connection, with where it starts and where it can end.
    private bool Prepare(NetPlan net, List<CopperShape> source, List<List<CopperShape>> others, CopperShape from, CopperShape to, double margin, double[] widths,
        out List<(int, float)> starts, out Dictionary<int, Pt> landings)
    {
        var end = to.Kind == PcbScopeTest.Zone ? from : to;
        Draw(net, widths, net.ViaDiameter.ToRaw() / 2.0, net.ViaHole.ToRaw() / 2.0, Math.Min(from.MinX, end.MinX) - margin, Math.Min(from.MinY, end.MinY) - margin,
            Math.Max(from.MaxX, end.MaxX) + margin, Math.Max(from.MaxY, end.MaxY) + margin);
        landings = new Dictionary<int, Pt>();
        starts = [];
        foreach (var s in source)
            if (Array.IndexOf(net.Layers, s.Layer) is var slot and >= 0)
                foreach (var (cell, landing) in Doors(net, s, widths[slot]))
                {
                    var node = _search.NodeOf(slot, cell);
                    starts.Add((node, landing is { } p ? (float)(Distance(p, _search.Centre(cell)) / LayoutBoard.Millimetre) : 0));
                    if (landing is { } q) landings[node] = q;
                }
        foreach (var s in others.SelectMany(o => o))
        {
            if (s.Kind == PcbScopeTest.Zone) _search.MarkVia(GridSearch.Goal, [], s.Areas, 0);
            if (Array.IndexOf(net.Layers, s.Layer) is var slot and >= 0)
                foreach (var (cell, landing) in Doors(net, s, widths[slot]))
                {
                    _search.SetGoal(slot, cell);
                    if (landing is { } q) landings[_search.NodeOf(slot, cell)] = q;
                }
        }
        if (_board.Planes.Values.Contains(net.Net, StringComparer.OrdinalIgnoreCase) && _board.Edge is { } plane) _search.MarkVia(GridSearch.Goal, [], [plane], 0);
        return starts.Count > 0;
    }

    // Draws up a window: what is in the way there of a net, or of a pair as one wide track with vias to hold both of its.
    private void Draw(NetPlan net, double[] widths, double viaRadius, double holeRadius, double left, double bottom, double right, double top, PairPlan? pair = null)
    {
        int Cell(double v, double o) => (int)Math.Clamp((v - o) / _pitch, -1e6, 1e6);
        _search.Begin(Cell(left, _origin.X), Cell(bottom, _origin.Y), Cell(right, _origin.X), Cell(top, _origin.Y), net.Layers, net.Layers.Select(l => _history[l]).ToArray(), net.Layers.Select(l => Tolls(net.Net, l)).ToArray(),
            pair is null && Enumerable.Range(0, widths.Length).Select(i => NarrowCost(net, i, widths[i])).ToArray() is var dear && dear.Any(d => d > 0) ? dear : null);
        var full = Enumerable.Range(0, widths.Length).Select(i => pair is null && NarrowCost(net, i, widths[i]) > 0 ? FullWidth(net, i) : 0).ToArray();
        var reach = _rules.LargestClearance + Math.Max(viaRadius, Math.Max(full.Max(), widths.Max()) / 2) + 2 * _pitch;
        var (x0, y0, x1, y1) = _search.Bounds;

        if (_board.Edge is { } edge)
        {
            _search.BlockOutside(edge);
            foreach (var area in _board.Cutouts.Prepend(edge))
            {
                for (var slot = 0; slot < net.Layers.Length; slot++)
                {
                    var d = widths[slot] / 2 + (_rules.EdgeClearance(net.Net, net.Layers[slot], PcbScopeTest.Track) ?? 0) - 1;
                    if (!ReferenceEquals(area, edge)) _search.BlockArea(false, slot, area, d);
                    else foreach (var (a, b) in _search.EdgesInWindow(area, d + 2 * _pitch)) _search.BlockLine(false, slot, a, b, d);
                }
                var v = viaRadius + (_rules.EdgeClearance(net.Net, net.Layers[0], PcbScopeTest.Via) ?? 0) - 1;
                _search.MarkVia(GridSearch.Hard, _search.EdgesInWindow(area, v), ReferenceEquals(area, edge) ? [] : [area], v);
            }
        }
        foreach (var (keepout, area) in _board.Keepouts)
        {
            for (var slot = 0; slot < net.Layers.Length; slot++)
                if (keepout.BlocksTracks && keepout.Layers.Contains(net.Layers[slot])) _search.BlockArea(false, slot, area, widths[slot] / 2 - 1);
            if (keepout.BlocksVias) _search.MarkVia(GridSearch.Hard, [], [area], viaRadius - 1);
        }
        for (var slot = 0; slot < net.Layers.Length; slot++) foreach (var area in ClosedTo(net.Net, net.Layers[slot])) _search.BlockArea(false, slot, area, widths[slot] / 2 - 1);
        foreach (var area in ClosedTo(net.Net, null)) _search.MarkVia(GridSearch.Hard, [], [area], viaRadius - 1);

        foreach (var layer in _board.Signal)
        {
            var slot = Array.IndexOf(net.Layers, layer);
            var track = new CopperShape { Source = net, Kind = PcbScopeTest.Track, Layer = layer, Net = net.Net };
            var via = new CopperShape { Source = net, Kind = PcbScopeTest.Via, Layer = layer, Net = net.Net, Ring = net.Ring };
            var track2 = pair is null ? track : new CopperShape { Source = net, Kind = PcbScopeTest.Track, Layer = layer, Net = pair.N.Net };
            var via2 = pair is null ? via : new CopperShape { Source = net, Kind = PcbScopeTest.Via, Layer = layer, Net = pair.N.Net, Ring = net.Ring };
            double Clear(CopperShape one, CopperShape other, CopperShape s) => pair is null || Same(s.Net, other.Net) && !s.IsBareHole ? _rules.Clearance(one, s)
                : Same(s.Net, one.Net) && !s.IsBareHole ? _rules.Clearance(other, s) : Math.Max(_rules.Clearance(one, s), _rules.Clearance(other, s));
            foreach (var index in new[] { _board.Index, _routed })
            {
                var routed = ReferenceEquals(index, _routed) && !_keepAll;
                foreach (var s in index.Near(layer, x0 - reach, y0 - reach, x1 + reach, y1 + reach))
                {
                    var soft = routed && !Stays(s);
                    var own = pair is null && Same(s.Net, net.Net);
                    if (s.Kind == PcbScopeTest.Zone && !_options.KeepClearOfZones) continue;
                    if (own && !s.IsBareHole)
                    {
                        if (s.Kind == PcbScopeTest.SmdPad && Math.Min(s.MaxX - s.MinX, s.MaxY - s.MinY) < 4 * net.ViaDiameter.ToRaw())
                            _search.MarkVia(_options.ViaInPad == ViaInPad.Never ? GridSearch.Hard : GridSearch.InPad, s.Lines, s.Areas, viaRadius + s.Radius);
                        continue;
                    }
                    if (slot >= 0)
                    {
                        var d = widths[slot] / 2 + Clear(track, track2, s) + s.Radius + s.Slack - 1;
                        foreach (var (a, b) in s.Lines) _search.BlockLine(soft, slot, a, b, d);
                        foreach (var area in s.Areas) _search.BlockArea(soft, slot, area, d);
                        if (full[slot] > 0)
                        {
                            foreach (var (a, b) in s.Lines) _search.NarrowLine(slot, a, b, d + (full[slot] - widths[slot]) / 2);
                            foreach (var area in s.Areas) _search.NarrowArea(slot, area, d + (full[slot] - widths[slot]) / 2);
                        }
                    }
                    _search.MarkVia(soft ? GridSearch.Soft : GridSearch.Hard, s.Lines, s.Areas, viaRadius + Clear(via, via2, s) + s.Radius + s.Slack - 1);
                }
            }
        }
        var betweenHoles = HoleGap(net.Net);
        foreach (var h in _board.Holes)
            if (Math.Min(h.Start.X.ToRaw(), h.End.X.ToRaw()) < x1 + reach * 2 && Math.Max(h.Start.X.ToRaw(), h.End.X.ToRaw()) > x0 - reach * 2)
                _search.MarkVia(GridSearch.Hard, [(Pt.Of(h.Start), Pt.Of(h.End))], [], holeRadius + h.Diameter.ToRaw() / 2.0 + betweenHoles - 1);
        foreach (var s in _routed.Near(_board.Signal[0], x0 - reach, y0 - reach, x1 + reach, y1 + reach))
            if (s.Source is RoutedVia v)
                _search.MarkVia(_keepAll || Stays(s) || Same(s.Net, net.Net) || pair is not null && Same(s.Net, pair.N.Net) ? GridSearch.Hard : GridSearch.Soft, s.Lines, [], holeRadius + v.HoleSize.ToRaw() / 2.0 + betweenHoles - 1);
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private double HoleGap(string net) => _rules.HoleToHole(net) ?? 0.2 * LayoutBoard.Millimetre;

    private static double Distance(Pt a, Pt b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    // The cells a track can leave or reach a shape by, each with the point of the shape it runs on to.
    private List<(int Cell, Pt? Landing)> Doors(NetPlan net, CopperShape s, double width)
    {
        if (s.Source is Wiring { Ends: { } ends })
            return ends.Where(e => Distance(e, s.Lines[0].A) < 1 || Distance(e, s.Lines[0].B) < 1)
                .SelectMany(e => _search.CellsNear(e).Where(c => Free(net, s.Layer, _search.Centre(c), e, width)).Select(c => (c, (Pt?)e))).ToList();
        var cells = _search.CellsOn(s);
        if (s.Kind == PcbScopeTest.Zone || s.Kind is PcbScopeTest.Region or PcbScopeTest.Fill && cells.Count > 0) return cells.Select(c => (c, (Pt?)null)).ToList();
        Pt Landing(Pt from)
        {
            if (s.Kind is not (PcbScopeTest.Track or PcbScopeTest.Arc)) return Middle(s);
            return s.Lines.Select(l => CopperShape.Closest(from, l.A, l.B)).MinBy(p => Distance(p, from));
        }
        bool Clear(int cell) => Free(net, s.Layer, _search.Centre(cell), Landing(_search.Centre(cell)), width);
        // Near its middle a pad is surely clear; only small ones need each way in looked at.
        var doors = cells.Where(c => cells.Count > 400 || Clear(c)).ToList();
        if (doors.Count == 0)
        {
            var at = s.Lines.Length > 0 ? s.Lines[0].A : Middle(s);
            doors = _search.CellsNear(at).Where(Clear).ToList();
        }
        return doors.Select(c => (c, (Pt?)Landing(_search.Centre(c)))).ToList();
    }

    // Whether a track may run straight between two points: past what is on the board, and past new tracks too when asked.
    private bool Free(NetPlan net, int layer, Pt a, Pt b, double width, bool amongRoutes = false)
    {
        var shape = new CopperShape { Source = net, Kind = PcbScopeTest.Track, Layer = layer, Net = net.Net, Lines = [(a, b)], Radius = width / 2 }.Measure();
        if (net.Bus is { } bus && bus.Pins.Any(p => CopperShape.SegmentDistance(a, b, p.A, p.B).D < width / 2 - 2)) return false;
        return !Hits(shape, _board.Index) && (!(amongRoutes || _keepAll) || !Hits(shape, _routed)) && !OffBoard(shape);
    }

    private bool Hits(CopperShape shape, ShapeIndex index)
    {
        foreach (var s in index.Near(shape, _rules.LargestClearance))
        {
            if (s.Kind == PcbScopeTest.Zone && !_options.KeepClearOfZones || !ClearanceCheck.Differ(shape, s)) continue;
            var required = _rules.Clearance(shape, s) + s.Slack;
            // Less than what a check allows, as what is asked about may have yet to be put on whole units.
            if (CopperShape.Gap(shape, s, required).Gap < required - 1) return true;
        }
        return false;
    }

    private bool OffBoard(CopperShape shape)
    {
        if (_board.Edge is { } edge)
        {
            var gap = _rules.EdgeClearance(shape.Net, shape.Layer, shape.Kind) ?? 0;
            if (!edge.Contains(shape.Lines[0].A)) return true;
            foreach (var area in _board.Cutouts.Prepend(edge))
                if (area.IsNear(shape, gap) && area.GapToEdges(shape, gap).Gap < gap - 1) return true;
            if (_board.Cutouts.Any(c => c.Contains(shape.Lines[0].A))) return true;
        }
        foreach (var (keepout, area) in _board.Keepouts)
            if ((shape.Kind == PcbScopeTest.Via ? keepout.BlocksVias : keepout.BlocksTracks) && area.IsNear(shape, 0) && keepout.Layers.Contains(shape.Layer)
                && (area.Contains(shape.Lines[0].A) || area.GapToEdges(shape, 0).Gap < -2)) return true;
        return shape.Net is { } net && ClosedTo(net, shape.Layer).Any(a => a.IsNear(shape, 0) && (a.Contains(shape.Lines[0].A) || a.GapToEdges(shape, 0).Gap < -2));
    }

    private readonly Dictionary<(string Net, int? Layer), List<CopperArea>> _closed = new();

    // The areas closed to a net on a layer; for null, on any.
    private List<CopperArea> ClosedTo(string net, int? layer)
    {
        if (_options.Areas.Count == 0) return [];
        if (_closed.TryGetValue((net, layer), out var known)) return known;
        return _closed[(net, layer)] = _options.Areas.Where(a => a.Closes(net, layer)).Select(a => new CopperArea(a.Outline.Select(Pt.Of).ToArray())).ToList();
    }

    private Wiring Build(NetPlan net, List<int> path, double[] widths, Dictionary<int, Pt> landings)
    {
        var route = new Wiring { Net = net };
        var points = new List<Pt>();
        var slot = _search.Split(path[0]).Slot;
        void EndRun()
        {
            if (Tidy(points) is { Count: > 1 } run) route.Runs.Add((net.Layers[slot], run, widths[slot]));
            points = [];
        }
        if (landings.TryGetValue(path[0], out var start)) points.Add(start);
        for (var i = 0; i < path.Count; i++)
        {
            var end = _search.IsViaEnd(path[i]);
            var (s, cell) = _search.Split(path[i]);
            var at = _search.Centre(end ? path[i] % _search.Cells : cell);
            if (end || s != slot)
            {
                EndRun();
                route.Vias.Add(new RoutedVia(net.Net, at.ToCoordPoint(), net.ViaDiameter, net.ViaHole, _board.Copper[0].Id, _board.Copper[^1].Id,
                    _search.TouchesPad(end ? path[i] % _search.Cells : cell)));
                if (end) break;
                slot = s;
            }
            points.Add(at);
        }
        if (points.Count > 0)
        {
            if (landings.TryGetValue(path[^1], out var stop)) points.Add(stop);
            EndRun();
        }
        Shape(route);
        return route;
    }

    // Drops points that repeat or lie on the way between their neighbours.
    private static List<Pt> Tidy(List<Pt> points)
    {
        var tidy = new List<Pt>();
        foreach (var p in points)
        {
            if (tidy.Count > 0 && Distance(tidy[^1], p) < 1) continue;
            if (tidy.Count > 1)
            {
                Pt u = tidy[^1] - tidy[^2], v = p - tidy[^1];
                if (Math.Abs(u.X * v.Y - u.Y * v.X) <= 1e-6 * Distance(u, default) * Distance(v, default) && u.X * v.X + u.Y * v.Y > 0) tidy.RemoveAt(tidy.Count - 1);
            }
            tidy.Add(p);
        }
        return tidy;
    }

    // Works out a route's copper.
    private void Shape(Wiring route)
    {
        route.Shapes = [];
        // On whole units, as it will be on the board: rounded only then, it could come nearer to something than it was found to be.
        for (var i = 0; i < route.Runs.Count; i++) route.Runs[i] = route.Runs[i] with { Points = Whole(route.Runs[i].Points) };
        foreach (var (layer, points, width) in route.Runs)
            foreach (var (a, b) in points.Zip(points.Skip(1)))
                route.Shapes.Add(new CopperShape { Source = route, Kind = PcbScopeTest.Track, Layer = layer, Net = route.Net.Net, Lines = [(a, b)], Radius = width / 2 }.Measure());
        foreach (var via in route.Vias)
            foreach (var layer in _board.Signal)
                route.Shapes.Add(new CopperShape { Source = via, Kind = PcbScopeTest.Via, Layer = layer, Net = route.Net.Net, Lines = [(Pt.Of(via.Location), Pt.Of(via.Location))], Radius = via.Diameter.ToRaw() / 2.0, Ring = (via.Diameter - via.HoleSize).ToRaw() / 2.0 }.Measure());
    }

    private static List<Pt> Whole(List<Pt> points)
    {
        var whole = new List<Pt>(points.Count);
        foreach (var p in points) if (Pt.Of(p.ToCoordPoint()) is var at && (whole.Count == 0 || at != whole[^1])) whole.Add(at);
        return whole;
    }

    private bool Obstructed(Wiring route) => route.Shapes.Any(s => Hits(s, _board.Index) || OffBoard(s) || _keepAll && Hits(s, _routed));

    private void Add(Wiring route)
    {
        route.Net.Routes.Add(route);
        foreach (var s in route.Shapes) _routed.Add(s);
    }

    private void Remove(Wiring route)
    {
        route.Net.Routes.Remove(route);
        foreach (var s in route.Shapes) _routed.Remove(s);
    }

    // Gives a route other runs. It is another route from then on: the one before may be among those kept to go back to.
    private Wiring Redraw(Wiring route, List<(int Layer, List<Pt> Points, double Width)> runs)
    {
        var other = new Wiring { Net = route.Net, Runs = runs, Vias = route.Vias, Originals = route.Originals, Ends = route.Ends, Coupled = route.Coupled, IsTrunk = route.IsTrunk };
        Shape(other);
        Exchange(route, other);
        return other;
    }

    private void Exchange(Wiring route, Wiring other)
    {
        foreach (var s in route.Shapes) _routed.Remove(s);
        route.Net.Routes[route.Net.Routes.IndexOf(route)] = other;
        foreach (var s in other.Shapes) _routed.Add(s);
    }

    // The routes in each other's way, with how many places each is; and makes those places dearer from now on.
    private Dictionary<Wiring, int> Clashes(bool bump, float weight = 1)
    {
        var clashes = new Dictionary<Wiring, int>();
        var owner = new Dictionary<CopperShape, Wiring>(ReferenceEqualityComparer.Instance);
        var all = _nets.Values.SelectMany(n => n.Routes).ToList();
        foreach (var r in all) foreach (var s in r.Shapes) owner[s] = r;
        foreach (var r in all.Where(r => !(_trunksStay && r.IsTrunk)))
            foreach (var s in r.Shapes)
                foreach (var other in _routed.Near(s, _rules.LargestClearance))
                {
                    if (string.Equals(s.Net, other.Net, StringComparison.OrdinalIgnoreCase)) continue;
                    var required = _rules.Clearance(s, other);
                    var (gap, at) = CopperShape.Gap(s, other, required);
                    if (s.Source is RoutedVia v && other.Source is RoutedVia w)
                        (gap, required) = Math.Min(gap - required, gap + s.Radius + other.Radius - (v.HoleSize.ToRaw() + w.HoleSize.ToRaw()) / 2.0 - HoleGap(s.Net!)) is var least ? (least, 0) : default;
                    if (gap >= required - 2) continue;
                    clashes[r] = clashes.GetValueOrDefault(r) + 1;
                    if (bump) Bump(s.Layer, at, weight);
                }
        return clashes;
    }

    private void Bump(int layer, Pt at, float weight)
    {
        if (!_history.TryGetValue(layer, out var history)) return;
        int x = (int)((at.X - _origin.X) / _pitch) >> 1, y = (int)((at.Y - _origin.Y) / _pitch) >> 1, width = (_gridWidth + 1) / 2;
        for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
                if (x + dx >= 0 && x + dx < width && y + dy >= 0 && (y + dy) * width + x + dx < history.Length)
                    history[(y + dy) * width + x + dx] += weight * (dx == 0 && dy == 0 ? 0.5f : 0.25f);
    }

    // What the last search ran up against.
    private (List<string> Names, List<object> Walls) Blockers(NetPlan net)
    {
        var objects = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var walls = new Dictionary<string, int>();
        var (x0, y0, x1, y1) = _search.Bounds;
        for (var slot = 0; slot < net.Layers.Length; slot++)
        {
            var track = new CopperShape { Source = net, Kind = PcbScopeTest.Track, Layer = net.Layers[slot], Net = net.Net };
            foreach (var s in _keepAll ? _board.Index.Near(net.Layers[slot], x0, y0, x1, y1).Concat(_routed.Near(net.Layers[slot], x0, y0, x1, y1)) : _board.Index.Near(net.Layers[slot], x0, y0, x1, y1))
            {
                if (s.Kind == PcbScopeTest.Zone || !s.IsBareHole && string.Equals(s.Net, net.Net, StringComparison.OrdinalIgnoreCase)) continue;
                var n = _search.ReachedNear(slot, s, _rules.Clearance(track, s) + net.Widths[slot] / 2 + 1.5 * _pitch);
                if (n <= 0) continue;
                var name = LayoutBoard.Describe(s) + " on " + _board.LayerName(s.Layer);
                walls[name] = walls.GetValueOrDefault(name) + n;
                if (s.Source is IPcbTrack or IPcbVia) objects.Add(s.Source);
            }
        }
        return (walls.OrderByDescending(w => w.Value).ThenBy(w => w.Key, StringComparer.Ordinal).Take(6).Select(w => w.Key).ToList(), objects.ToList());
    }

    // Takes corners out of a net's tracks where there is room, as long as all that was joined stays joined.
    private void Straighten(NetPlan net)
    {
        foreach (var route in net.Routes.Where(r => r.Ends is null && r.Originals is null).ToList())
        {
            using var _ = Carrying(net, route.Amperes);
            var before = route.Runs.Select(r => r.Points).ToList();
            var after = route.Runs.Select(r => Shorten(net, r.Layer, r.Points, r.Width)).ToList();
            if (before.Zip(after).All(p => p.First.Count == p.Second.Count)) continue;
            var pieces = BoardConnectivity.Islands(_board, net.Net, net.Routes.SelectMany(r => r.Shapes).ToList()).Count;
            var straight = Redraw(route, route.Runs.Zip(after, (run, points) => run with { Points = points }).ToList());
            if (BoardConnectivity.Islands(_board, net.Net, net.Routes.SelectMany(r => r.Shapes).ToList()).Count > pieces) Exchange(straight, route);
        }
    }

    // Gives tracks laid at their least width the one they should have, wherever there is room, or the half of it, and so on: they stay
    // narrow only between pads and the like.
    private void Widen(NetPlan net)
    {
        if (net.Pair is not null) return;
        foreach (var route in net.Routes.Where(r => r.Originals is null && r.Ends is null).ToList())
        {
            // What was laid since may be behind it too.
            if (net.Currents is not null) route.Amperes = Behind(route) ?? route.Amperes;
            using var _ = Carrying(net, route.Amperes);
            var runs = new List<(int Layer, List<Pt> Points, double Width)>();
            foreach (var run in route.Runs)
            {
                var slot = Array.IndexOf(net.Layers, run.Layer);
                var wide = slot < 0 ? 0 : route.IsTrunk ? TrunkWidth(net, run.Layer, route.Amperes) : net.Wished?[slot] ?? net.Widths[slot];
                if (run.Width >= wide - 1) { runs.Add(run); continue; }
                var pieces = run.Points.Zip(run.Points.Skip(1)).Select(s => (A: s.First, B: s.Second, run.Width)).ToList();
                for (var width = wide; width >= wide - 1 || width > 1.4 * run.Width; width /= 2)
                {
                    var parted = new List<(Pt A, Pt B, double Width)>();
                    foreach (var p in pieces)
                        if (p.Width > run.Width) parted.Add(p);
                        else Part(parted, p.A, p.B, width);
                    // A wide bit too short to matter only makes the track ragged. For a current that is known, less is too short.
                    for (var i = 0; i < parted.Count;)
                    {
                        var j = i;
                        double length = 0;
                        for (; j < parted.Count && parted[j].Width >= width == parted[i].Width >= width; j++) length += Distance(parted[j].A, parted[j].B);
                        if (parted[i].Width >= width && length < (j - i < parted.Count ? net.Carries ? 1 : 3 : net.Carries ? 0 : 2) * width) for (var k = i; k < j; k++) if (parted[k].Width == width) parted[k] = parted[k] with { Width = run.Width };
                        i = j;
                    }
                    pieces = parted;
                }
                for (var i = 0; i < pieces.Count;)
                {
                    var points = new List<Pt> { pieces[i].A };
                    var j = i;
                    for (; j < pieces.Count && pieces[j].Width == pieces[i].Width; j++) points.Add(pieces[j].B);
                    runs.Add((run.Layer, Tidy(points), pieces[i].Width));
                    i = j;
                }

                void Part(List<(Pt, Pt, double)> into, Pt a, Pt b, double width)
                {
                    var length = Distance(a, b);
                    if (Free(net, run.Layer, a, b, width, true)) into.Add((a, b, width));
                    else if (length < 2 * width) into.Add((a, b, run.Width));
                    else
                    {
                        // On whole units, or the halves would not meet.
                        var middle = new Pt(Math.Round((a.X + b.X) / 2), Math.Round((a.Y + b.Y) / 2));
                        Part(into, a, middle, width);
                        Part(into, middle, b, width);
                    }
                }
            }
            if (runs.Count == route.Runs.Count && runs.Zip(route.Runs).All(r => r.First.Width == r.Second.Width)) continue;
            Redraw(route, runs);
        }
    }

    private List<Pt> Shorten(NetPlan net, int layer, List<Pt> points, double width)
    {
        var result = new List<Pt> { points[0] };
        for (var i = 0; i < points.Count - 1;)
        {
            var next = i + 1;
            Pt? corner = null;
            for (var j = points.Count - 1; j > i + 1; j--)
            {
                // From here to there by one straight and one diagonal piece, either first.
                Pt a = points[i], b = points[j], d = b - a;
                var diagonal = Math.Min(Math.Abs(d.X), Math.Abs(d.Y));
                var slant = new Pt(Math.Sign(d.X) * diagonal, Math.Sign(d.Y) * diagonal);
                var length = 0.0;
                for (var k = i; k < j; k++) length += Distance(points[k], points[k + 1]);
                foreach (var c in new[] { a + slant, b - slant })
                {
                    var direct = Distance(a, c) + Distance(c, b);
                    var corners = Distance(a, c) < 1 || Distance(c, b) < 1 ? 0 : 1;
                    if (direct > length + 1 || direct > length - 1 && corners >= j - i - 1) continue;
                    if (result.Count > 1 && Sharp(result[^2], a, Distance(a, c) < 1 ? b : c) || j + 1 < points.Count && Sharp(Distance(c, b) < 1 ? a : c, b, points[j + 1])) continue;
                    if (!Free(net, layer, a, c, width, true) || !Free(net, layer, c, b, width, true)) continue;
                    // Nor off the path of its bus.
                    if (net.Bus is { Path.Length: > 0 } bus && bus.Off(a, c) + bus.Off(c, b) > Enumerable.Range(i, j - i).Sum(k => bus.Off(points[k], points[k + 1])) + _pitch) continue;
                    if (Tolls(net.Net, layer) is { } tolls && Toll(tolls, a, c) + Toll(tolls, c, b) > Enumerable.Range(i, j - i).Sum(k => Toll(tolls, points[k], points[k + 1])) + 0.5 * _pitch) continue;
                    // Nor out of the room for a width it should have.
                    if (Narrow(net, layer, width, a, c) + Narrow(net, layer, width, c, b) is > 0 and var tight && tight > Enumerable.Range(i, j - i).Sum(k => Narrow(net, layer, width, points[k], points[k + 1])) + 0.5 * _pitch) continue;
                    (next, corner) = (j, c);
                    break;
                }
                if (corner is not null) break;
            }
            if (corner is { } bend) result.Add(bend);
            result.Add(points[next]);
            i = next;
        }
        return Tidy(result);
        static bool Sharp(Pt a, Pt b, Pt c) => (b.X - a.X) * (c.X - b.X) + (b.Y - a.Y) * (c.Y - b.Y) < -1;
    }
}
