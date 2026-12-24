using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// Finds the lanes of a bus. First the ends: which way the pads are left, and on which layer their order is the same at both. Then one way
// for all of them, as wide as the lanes are together. The lanes are that way moved sideways, and fan out to the pads at its ends.
internal sealed partial class LanePlanner
{
    private const double Mm = LayoutBoard.Millimetre;
    private const double ViaCost = 3, BendCost = 3, LayerCost = 4;       // in millimetres of track
    private const double RefusedCost = 300;
    private const int Fewest = 3;                                        // lanes on a layer that make a bus, unless it has few more
    private const double Near = 4 * Mm;                                  // pads of several small parts this near each other are one end
    private const double Same = 0.05 * Mm;

    private readonly ClearanceProbe _probe;
    private readonly LayoutBoard _board;
    private readonly BoardRules _rules;
    private readonly LaneOptions _options;
    private readonly int[] _layers;
    private readonly List<CopperShape> _laid = [];                       // the lanes of buses before this one
    private readonly List<RoutedTrack> _tracks = [];
    private readonly List<RoutedVia> _vias = [];
    private readonly List<LaneGroup> _groups = [];
    private readonly Dictionary<(IPcbPad, int, bool, long, long), (List<Site> Found, IEnumerator<Site> More)> _sites = [];
    private readonly Dictionary<string, string> _refused = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _reasons = new(StringComparer.OrdinalIgnoreCase);      // from tries that came to nothing
    private int _asked;                                                  // how many lines the bus had at first
    private int _mostOnOne;                                              // of the lines of one try, on one layer
    private bool _isNarrow;                                              // whether lanes that could be led out found no way so wide

    public LanePlanner(IPcbDocument board, LaneOptions options)
    {
        _probe = new ClearanceProbe(board);
        (_board, _rules, _options) = (_probe.Board, _probe.Rules, options);
        var uses = LayerUses.Read(board, options.LayerUses);
        // In the order they were given.
        _layers = options.Layers is { } given ? given.Where(_board.Signal.Contains).Distinct().ToArray() : _board.Signal.Where(l => uses[l] != LayerUse.Ground).ToArray();
        if (options.Layers is null && _layers.Any(l => uses[l] != LayerUse.Power)) _layers = _layers.Where(l => uses[l] != LayerUse.Power).ToArray();
    }

    // One of a line's two pads.
    private sealed record End(IPcbPad Pad, CopperShape Shape, IPcbComponent? Part)
    {
        public Pt At { get; } = Pt.Of(Pad.Location);
        public bool IsThrough { get; } = Pad.HoleSize > Coord.Zero;
        public bool IsOn(int layer) => IsThrough || Shape.Layer == layer;
    }

    private sealed record Line(string Net, End A, End B);

    // Places seen from an end of the bus: how far ahead of it, and how far across. Across is to the left of the way from A to B at both.
    private sealed record Frame(Pt Centre, int Way, bool IsStart)
    {
        public Pt Ahead { get; } = Unit(Way);
        public Pt Across { get; } = Unit(Way + (IsStart ? 2 : 6));
        public Pt World(Pt p) => Centre + Ahead * p.X + Across * p.Y;
        public Pt Of(Pt world) => new(Dot(world - Centre, Ahead), Dot(world - Centre, Across));
    }

    // How a pad is left: on its own layer to a via, if there is one, then on the lane's layer as far as it is in the way of others.
    // Beyond that it goes straight ahead. In the end's frame.
    private sealed record Exit(List<Pt> Stub, Pt? Via, List<Pt> Run)
    {
        public double Across => Run[^1].Y;
    }

    private static readonly double Half = Math.Sqrt(0.5);
    private static Pt Unit(int way) => (way & 7) switch
    {
        0 => new(1, 0), 1 => new(Half, Half), 2 => new(0, 1), 3 => new(-Half, Half), 4 => new(-1, 0), 5 => new(-Half, -Half), 6 => new(0, -1), _ => new(Half, -Half),
    };
    private static double Dot(Pt a, Pt b) => a.X * b.X + a.Y * b.Y;
    private static double Distance(Pt a, Pt b) => NetGraph.Length(a, b);

    public LaneResult Run(IReadOnlyList<string> nets)
    {
        var left = new List<string>();
        foreach (var net in nets.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var islands = _board.ByNet.Contains(net) ? BoardConnectivity.Islands(_board, net, []).Where(i => i.Any(s => s.Source is IPcbPad)).ToList() : [];
            if (islands.Count < 2) continue;      // there is nothing to join
            if (_board.ByNet[net].Any(s => s.Source is IPcbTrack or IPcbArc or IPcbVia)) _refused[net] = "It is routed in part already.";
            else left.Add(net);
        }
        while (left.Count > 0 && Bundle(left) is { } bundle)
        {
            _asked = bundle.Count;
            Lay(bundle);
            left.RemoveAll(n => bundle.Any(l => Eq(l.Net, n)));
        }
        foreach (var net in left) _refused.TryAdd(net, "No other of these nets leads from and to the same places.");
        return new LaneResult(_tracks, _vias, _groups, _refused.Select(r => new LaneRefusal(r.Key, r.Value)).ToList());
    }

    private static bool Eq(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // The most lines that lead from one part to one other place: a part, or small ones near each other.
    private List<Line>? Bundle(List<string> nets)
    {
        var pads = nets.ToDictionary(n => n, n => _board.ByNet[n].Where(s => s.Source is IPcbPad).DistinctBy(s => s.Source, ReferenceEqualityComparer.Instance).Select(s => new End((IPcbPad)s.Source, s, s.Component)).ToList(), StringComparer.OrdinalIgnoreCase);
        List<Line>? best = null;
        foreach (var part in pads.Values.SelectMany(p => p.Select(e => e.Part)).OfType<IPcbComponent>().GroupBy(p => p, ReferenceEqualityComparer.Instance).Where(g => g.Count() > 1).OrderByDescending(g => g.Count()).Select(g => g.Key!).Take(4))
        {
            var touching = pads.Where(p => p.Value.Any(e => ReferenceEquals(e.Part, part)) && p.Value.Any(e => !ReferenceEquals(e.Part, part))).ToList();
            var others = touching.SelectMany(p => p.Value).Where(e => !ReferenceEquals(e.Part, part)).ToList();
            var places = others.Select((_, i) => i).ToArray();
            int Root(int i) => places[i] == i ? i : places[i] = Root(places[i]);
            for (var i = 0; i < others.Count; i++)
                for (var j = 0; j < i; j++)
                    if (others[i].Part is { } p && ReferenceEquals(p, others[j].Part) || Distance(others[i].At, others[j].At) < Near) places[Root(i)] = Root(j);
            var placeOf = others.Select((e, i) => (e.Pad, Place: Root(i))).ToDictionary(e => (object)e.Pad, e => e.Place, ReferenceEqualityComparer.Instance);
            foreach (var place in placeOf.Values.Distinct())
            {
                var lines = new List<Line>();
                foreach (var (net, ends) in touching)
                {
                    // Of several pads those nearest each other.
                    var pair = ends.Where(e => ReferenceEquals(e.Part, part)).SelectMany(a => ends.Where(e => placeOf.TryGetValue(e.Pad, out var at) && at == place).Select(b => (A: a, B: b))).OrderBy(p => Distance(p.A.At, p.B.At)).ToList();
                    if (pair.Count > 0) lines.Add(new Line(net, pair[0].A, pair[0].B));
                }
                if (lines.Count >= 2 && lines.Count > (best?.Count ?? 0)) best = lines;
            }
        }
        return best;
    }

    // Lays the lines between two places. Those that find no lane beside the others are tried again as a bus of their own, which may leave the
    // ends by another side; if there is no way so wide at all, each half is.
    private void Lay(List<Line> lines)
    {
        _isNarrow = false;
        _reasons.Clear();
        var plan = Best(lines);
        var reasons = plan?.Refused.DistinctBy(r => r.Net).ToDictionary(r => r.Net, r => r.Reason) ?? new Dictionary<string, string>(_reasons);
        if (plan is not null && (lines.Count - plan.Refused.Count) * 4 < lines.Count) plan = null;
        if (lines.Count >= 4 && plan is null && _isNarrow)
        {
            // Halves as they lie side by side, whichever way that is at the first end.
            var along = lines.Max(l => l.A.At.X) - lines.Min(l => l.A.At.X) > lines.Max(l => l.A.At.Y) - lines.Min(l => l.A.At.Y);
            var sorted = lines.OrderBy(l => along ? l.A.At.X : l.A.At.Y).ToList();
            var half = sorted.Count / 2;
            foreach (var (net, reason) in reasons) _refused.TryAdd(net, reason);
            if (half > 0 && MateOf(sorted[half - 1].Net) is { } mate && Eq(sorted[half].Net, mate)) half++;
            Lay(sorted[..half]);
            Lay(sorted[half..]);
            return;
        }
        if (plan is null)
        {
            foreach (var l in lines) _refused.TryAdd(l.Net, reasons.GetValueOrDefault(l.Net, "There is no way as wide as the lanes, out of its pads and on to the other end."));
            return;
        }
        foreach (var t in plan.Tracks)
        {
            _probe.Add(t);
            _laid.Add(ShapeOf(t));
        }
        foreach (var v in plan.Vias)
        {
            _probe.Add(v);
            _laid.AddRange(ShapesOf(v));
        }
        _tracks.AddRange(plan.Tracks);
        _vias.AddRange(plan.Vias);
        _groups.AddRange(plan.Groups);
        // What kept a line out of the first bus says more than what did when it was tried with what was left.
        foreach (var l in lines) if (!plan.Refused.Any(r => Eq(r.Net, l.Net))) _refused.Remove(l.Net);
        foreach (var (net, reason) in plan.Refused) _refused.TryAdd(net, reason);
        _maps.Clear();
        _sites.Clear();
        var rest = lines.Where(l => plan.Refused.Any(r => Eq(r.Net, l.Net))).ToList();
        if (rest.Count < 2) return;
        Lay(rest);
    }

    private sealed record Plan(List<RoutedTrack> Tracks, List<RoutedVia> Vias, List<LaneGroup> Groups, List<(string Net, string Reason)> Refused, double Cost);

    private Plan? Best(List<Line> lines)
    {
        Plan? best = null;
        _mostOnOne = 0;
        // On as few layers as their order allows; more only where the lanes find no way so wide.
        for (var share = 1; share <= Math.Max(1, _layers.Length); share++)
        {
            var most = share == 1 ? int.MaxValue : (lines.Count + share - 1) / share;
            if (most >= _mostOnOne && share > 1) continue;      // it would change nothing
            foreach (var (a, b, least) in Ways(lines).Take(6))
                if ((best is null || best.Refused.Count > 0 || least * lines.Count < best.Cost) && Try(lines, a, b, most, best?.Cost ?? double.PositiveInfinity) is { } plan && (best is null || plan.Cost < best.Cost)) best = plan;
            if (best is not null && best.Refused.Count * 5 <= lines.Count) break;
            if (most <= 2) break;
        }
        return best;
    }

    // The ways the two ends can be left, the most promising first.
    private List<(Frame A, Frame B, double Least)> Ways(List<Line> lines)
    {
        List<Frame> Of(List<End> ends, bool isStart)
        {
            var centre = new Pt((ends.Min(e => e.At.X) + ends.Max(e => e.At.X)) / 2, (ends.Min(e => e.At.Y) + ends.Max(e => e.At.Y)) / 2);
            // Along the pads' sides, however the part is turned.
            var turned = ends.Count(e => Math.Abs((e.Pad.Rotation % 90 + 90) % 90 - 45) < 22.5) * 2 > ends.Count;
            var frames = Enumerable.Range(0, 4).Select(k => new Frame(centre, 2 * k + (turned ? 1 : 0), isStart)).ToList();
            int Places(Frame f) => ends.Select(e => (long)Math.Round(f.Of(e.At).Y / Same)).Distinct().Count();
            var most = frames.Max(Places);
            return frames.Where(f => Places(f) * 2 > most && Places(f) * Math.Max(1, _layers.Length) >= Math.Min(ends.Count, most)).ToList();
        }
        var (starts, finishes) = (Of(lines.Select(l => l.A).ToList(), true), Of(lines.Select(l => l.B).ToList(), false));
        double Size(List<End> ends, Frame f) => ends.Max(e => f.Of(e.At).X) + 3 * Mm;
        return starts.SelectMany(a => finishes.Select(b => (A: a, B: b, Least: Distance(a.World(new Pt(Size(lines.Select(l => l.A).ToList(), a), 0)), b.World(new Pt(Size(lines.Select(l => l.B).ToList(), b), 0))) / Mm))).OrderBy(w =>
        {
            Pt from = w.A.World(new Pt(Size(lines.Select(l => l.A).ToList(), w.A), 0)), to = w.B.World(new Pt(Size(lines.Select(l => l.B).ToList(), w.B), 0)), d = to - from;
            var heading = Math.Atan2(d.Y, d.X) * 4 / Math.PI;
            static double Turn(double x) => Math.Abs(((x % 8) + 12) % 8 - 4);
            return w.Least + BendCost * (Turn(heading - w.A.Way) + Turn(w.B.Way + 4 - heading));
        }).ToList();
    }

    private string? MateOf(string net) => _board.Board.DifferentialPairs.FirstOrDefault(p => Eq(p.PositiveNetName, net) || Eq(p.NegativeNetName, net)) is { } pair ? Eq(pair.PositiveNetName, net) ? pair.NegativeNetName : pair.PositiveNetName : null;

    private double WidthOf(string net, int layer) => (_rules.PairGap(net, layer)?.Width ?? _rules.TrackWidth(net, layer))?.Preferred.ToRaw() ?? 0.2 * Mm;
    private double Clearance(string a, string b, int layer) => _rules.Clearance(Look(a, layer), Look(b, layer));
    private static CopperShape Look(string net, int layer) => new() { Source = net, Kind = PcbScopeTest.Track, Layer = layer, Net = net };
    private bool MayUse(string net, int layer) => _rules.MayRoute(net, layer) && _options.MayUse?.Invoke(net, layer) != false;

    private static CopperShape ShapeOf(RoutedTrack t) =>
        new CopperShape { Source = t, Kind = PcbScopeTest.Track, Layer = t.Layer, Net = t.NetName, Lines = [(Pt.Of(t.Start), Pt.Of(t.End))], Radius = t.Width.ToRaw() / 2.0 }.Measure();
    private IEnumerable<CopperShape> ShapesOf(RoutedVia v) => _board.Copper.Select(l =>
        new CopperShape { Source = v, Kind = PcbScopeTest.Via, Layer = l.Id, Net = v.NetName, Lines = [(Pt.Of(v.Location), Pt.Of(v.Location))], Radius = v.Diameter.ToRaw() / 2.0, Ring = (v.Diameter - v.HoleSize).ToRaw() / 2.0 }.Measure());

    // The copper of one plan as it grows.
    private sealed class Laid(LanePlanner planner)
    {
        private readonly ShapeIndex _index = new(Mm);
        private readonly List<RoutedVia> _vias = [];

        public void Add(RoutedTrack t) => _index.Add(ShapeOf(t));
        public void Add(RoutedVia v)
        {
            foreach (var s in planner.ShapesOf(v)) _index.Add(s);
            _vias.Add(v);
        }

        public string? Hit(CopperShape s)
        {
            foreach (var other in _index.Near(s, planner._rules.LargestClearance).ToList())
                if (ClearanceCheck.Differ(s, other) && planner._rules.Clearance(s, other) is var required && CopperShape.Gap(s, other, required).Gap + 2 < required) return other.Net;
            return null;
        }

        public string? Hit(RoutedVia v)
        {
            foreach (var s in planner.ShapesOf(v)) if (Hit(s) is { } net) return net;
            var apart = planner._rules.HoleToHole(v.NetName) ?? 0;
            return _vias.FirstOrDefault(o => Distance(Pt.Of(o.Location), Pt.Of(v.Location)) - (o.HoleSize.ToRaw() + v.HoleSize.ToRaw()) / 2.0 + 2 < apart)?.NetName;
        }
    }

    // What a track or via would be too near, on the board or among what the plan has; null for nothing.
    private string? Hit(RoutedTrack t, Laid? laid)
    {
        if (_options.Areas.Any(a => a.Closes(t.NetName, t.Layer) && AreaOf(a) is var area && (area.Contains(Pt.Of(t.Start)) || area.Contains(Pt.Of(t.End)) || area.GapToEdges(ShapeOf(t), 0).Gap < -2))) return "an area it is kept out of";
        if (_probe.Track(t.Start, t.End, t.Width, t.Layer, t.NetName) is { Count: > 0 } hits) return hits[0].Description;
        return laid?.Hit(ShapeOf(t));
    }

    private string? Hit(RoutedVia v, Laid? laid)
    {
        if (_options.Areas.Any(a => a.Closes(v.NetName, null) && AreaOf(a) is var area && (area.Contains(Pt.Of(v.Location)) || area.GapToEdges(ShapesOf(v).First(), 0).Gap < -2))) return "an area it is kept out of";
        if (_probe.Via(v.Location, v.Diameter, v.HoleSize, v.NetName) is { Count: > 0 } hits) return hits[0].Description;
        return laid?.Hit(v);
    }

    private readonly Dictionary<RoutingArea, CopperArea> _areas = [];
    private CopperArea AreaOf(RoutingArea a) => _areas.TryGetValue(a, out var area) ? area : _areas[a] = new CopperArea(a.Outline.Select(Pt.Of).ToArray());
}
