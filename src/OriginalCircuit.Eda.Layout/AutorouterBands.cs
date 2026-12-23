using System.Diagnostics;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// Routing by way first and place later. Tracks are laid as elastic bands on maps of the layers (see Sketch): which way round
// everything, in which order side by side. Bands in the way of a new one, or too many for a gap, are taken up and laid again, each
// time dearer to disturb. Once all fit, each is pulled tight at its exact distance from what is beside it.
public sealed partial class Autorouter
{
    private sealed class BandRoute
    {
        public required BandNet Net { get; init; }
        public required List<object> Joins { get; init; }    // pieces of the net, by their lists, or other routes, by their vias
        public Wiring? Rigid { get; set; }                   // what it is on the board, as long as nothing presses on it
        public Wiring? Was { get; set; }                     // the same once something does
        public HashSet<(int Layer, Sketch.Vertex Vertex)> Knots { get; } = [];   // where tracks of it meet, or end at nothing
        public Dictionary<Sketch.Band, List<Pt>> Shape { get; } = new(ReferenceEqualityComparer.Instance);
        public List<Sketch.Band> Legs { get; } = [];
        public List<(long X, long Y, List<(int Map, Sketch.Vertex Vertex, Obstacle Via)> Points)> Vias { get; } = [];
        public List<CopperShape> ViaShapes { get; } = [];
    }

    private sealed class BandNet
    {
        public required NetPlan Plan { get; init; }
        public required CopperShape[] Looks { get; init; }   // its track on each of its layers, as the rules see it
        public required double[] Widths { get; set; }
        public required CopperShape[] ViaLooks { get; init; }
        public List<List<(int Slot, Sketch.Vertex Vertex)>> Pieces { get; } = [];
        public List<List<CopperShape>> Islands { get; } = [];                         // their copper
        public List<BandRoute> Routes { get; } = [];
        public Dictionary<(long, long), double> Sites { get; } = new();    // what a via costs there; infinity where none can be
        public HashSet<(long X, long Y)> Kept { get; } = [];  // where its vias were before it was taken up to be laid better
        public HashSet<(long X, long Y)> InPads { get; } = [];                         // those of them that touch a pad of its
        public List<(long X, long Y)> Drops { get; } = [];                            // the middles of its surface pads, where vias may be in them
        public bool OnlyKept;                                 // it may have none elsewhere
        public int Lost;                                     // how often it had to make way
        public int Unjoined { get; set; }                                             // how often a track could not be led through a joint on it
        public int Tries;
        public bool GivenUp;
    }

    private const double HistoryCell = 0.25 * LayoutBoard.Millimetre;
    private const double MostPressure = 20;          // what squeezing in may cost at most: with more, all would rather take up others, and never settle
    private readonly Dictionary<int, Sketch> _maps = new();                          // by layer
    private readonly Dictionary<(int Layer, int X, int Y), double> _worn = new();    // places that were fought over
    private readonly ShapeIndex _bandVias = new(LayoutBoard.Millimetre);
    private readonly Dictionary<CopperShape, BandRoute> _viaOwner = new(ReferenceEqualityComparer.Instance);
    private ShapeIndex? _holes;
    private Dictionary<NetPlan, BandNet> _bandNets = [];
    private double _pressure;

    // Lays what it can of these nets as bands. What it cannot is left open, for the grid.
    // When relaying, it takes up what has been routed so far and goes on from there.
    private void RouteBands(List<NetPlan> work, Func<bool> isLate, IProgress<RoutingProgress>? progress, bool relay)
    {
        var poured = _document.Zones.Select(z => z.NetName).OfType<string>().Concat(_board.Planes.Values).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plans = work.Where(n => n.Pair is null && !poured.Contains(n.Net) && !HasTolls(n) && !n.Islands.Any(i => i.Any(s => s.Kind == PcbScopeTest.Zone))).ToList();
        if (!relay && !plans.Any(n => Open(n).Count > 1)) return;
        if (Spread(plans.OrderBy(n => n.Turn).ThenBy(n => n.Bus?.Place ?? int.MaxValue).ThenBy(n => n.Bus?.Plans.IndexOf(n) ?? 0).ThenBy(n => !n.IsFast).ThenBy(n => n.Order).ThenBy(n => n.Net, StringComparer.OrdinalIgnoreCase).ToList(), relay) is not { } nets) return;

        var queue = new Queue<BandNet>(nets.Where(n => Groups(n).Count > 1));
        var waiting = new HashSet<BandNet>(queue);
        _pressure = 1;
        var budget = 60 * nets.Count + 300;
        List<(BandRoute Route, Wiring Wiring)> shaped;
        var improved = 0;
        for (var round = 1; ; round++)
        {
            while (queue.TryDequeue(out var net))
            {
                _ct.ThrowIfCancellationRequested();
                waiting.Remove(net);
                if (budget > 0 && nets.Sum(n => n.Lost) > 8 * nets.Count + 50) budget = 0;
                if (net.GivenUp) continue;
                foreach (var lost in JoinPieces(net, budget-- > 0)) Again(lost);
                if (net.GivenUp && Narrow(net)) Again(net);     // there may be room for a narrower one
                progress?.Report(new RoutingProgress(round, net.Plan.Net, nets.Sum(n => n.Routes.Count), 0, nets.Count(n => n.GivenUp)));
            }
            // Where it comes out, a net makes way a few times. Where all keep pushing each other out it never does, and what is left open is
            // for the grid.
            var late = budget <= 0 || round >= 60 || nets.Sum(n => n.Lost) > 8 * nets.Count + 50 || isLate();
            var crowded = Crowded();
            var had = nets.Where(n => n.GivenUp).ToHashSet();
            if (crowded.Count > 0)
            {
                foreach (var route in crowded) { Give(route); if (!late) Again(route.Net); }
                _pressure = Math.Min(_pressure * 1.3, MostPressure);
                if (!late) continue;
            }
            if (improved++ < 2)
            {
                Improve(nets);
                // One that found no place again has to fight for it.
                foreach (var net in nets.Where(n => n.GivenUp && n.Lost <= 40 && Groups(n).Count > 1 && !had.Contains(n))) { net.GivenUp = false; if (waiting.Add(net)) queue.Enqueue(net); }
                if (queue.Count > 0 && !late) continue;
            }
            shaped = PullTight(nets.SelectMany(n => n.Routes));
            var bad = TooNear(shaped);
            if (bad.Count == 0) break;
            if (late)
            {
                // What is still in the way goes, the worst first.
                while (bad.Count > 0)
                {
                    var worst = bad.OrderByDescending(b => b.Value).ThenBy(b => b.Key.Net.Plan.Net, StringComparer.OrdinalIgnoreCase).First().Key;
                    Give(worst);
                    shaped = PullTight(nets.SelectMany(n => n.Routes));
                    bad = TooNear(shaped);
                }
                break;
            }
            foreach (var route in bad.Keys.OrderBy(r => r.Net.Lost).ThenBy(r => r.Net.Plan.Net, StringComparer.OrdinalIgnoreCase)) { Give(route); Again(route.Net); }
            _pressure = Math.Min(_pressure * 1.3, MostPressure);
        }
        foreach (var (_, wiring) in shaped) Add(wiring);
        if (!_options.AnyAngle) for (var i = 0; i < 3; i++) foreach (var plan in plans) Square(plan);
        // Only now: what is joined on to later has to be where it stays.
        foreach (var plan in plans) FindIslands(plan);


        void Again(BandNet net)
        {
            // One that can keep no place is for the grid.
            if (net.GivenUp = ++net.Lost > 40) return;
            if (waiting.Add(net)) queue.Enqueue(net);
        }
    }

    private bool IsBetween(NetPlan net, CopperArea area)
    {
        if (!_extents.TryGetValue(net, out var box))
        {
            var pads = _board.ByNet[net.Net].Where(s => s.Source is IPcbPad).ToList();
            var by = LayoutBoard.Millimetre;
            _extents[net] = box = pads.Count == 0 ? default : (pads.Min(s => s.MinX) - by, pads.Min(s => s.MinY) - by, pads.Max(s => s.MaxX) + by, pads.Max(s => s.MaxY) + by);
        }
        return area.Outer.Min(p => p.X) <= box.Right && area.Outer.Max(p => p.X) >= box.Left && area.Outer.Min(p => p.Y) <= box.Top && area.Outer.Max(p => p.Y) >= box.Bottom;
    }

    private readonly Dictionary<NetPlan, (double Left, double Bottom, double Right, double Top)> _extents = new(ReferenceEqualityComparer.Instance);

    // Where some places are dearer than others a band, pulled tight, would not keep to the cheap ones.
    // One in a bus keeps to that, though it may leave its reference.
    // What it pays for cutting pours is not meant: that only chooses the way.
    // Nor are areas nowhere near the straight way between its pads.
    private bool HasTolls(NetPlan net) => net.Layers.Any(l => OwnTolls(net.Net, l) is var own && (own.Areas.Any(i => IsBetween(net, _areas![i].Outline)) || own.OverGaps && !IsLed(net) && Tolls(net.Net, l) is not null)) && (net.Bus is null || _options.Areas.Any(a => a.AppliesTo?.Invoke(net.Net) ?? true));

    // Lays every route again with the others where they are: the first ones went round things that have since moved.
    private void Improve(List<BandNet> nets)
    {
        var pressure = _pressure;
        _pressure = 1e6;       // no more in a gap than fits
        foreach (var net in nets)
            foreach (var route in net.Routes.Where(r => r.Rigid is null).ToList())
            {
                if (!net.Routes.Contains(route)) continue;
                _ct.ThrowIfCancellationRequested();
                Better(net, route);
            }
        foreach (var net in nets)
            foreach (var route in net.Routes.Where(r => r.Rigid is null).ToList())
                foreach (var (layer, knot) in route.Knots.ToList())
                    if (net.Routes.Contains(route) && !MoveKnot(route, layer, knot)) Better(net, route);
        _pressure = pressure;
    }

    // Takes a route up and lays it again where it is shortest as things are now, without getting into the way of any other; at worst
    // where it was.
    private void Better(BandNet net, BandRoute route)
    {
        net.Kept.UnionWith(net.Routes.SelectMany(r => r.Vias).Select(v => (v.X, v.Y)));
        Give(route);
        JoinPieces(net, mayDisturb: false);
        // A new via may have come between others where there is room for them alone.
        for (var tries = 0; tries < 2 && (net.GivenUp || net.Routes.Any(Cramped)); tries++)
        {
            net.OnlyKept = true;
            foreach (var r in tries == 0 ? net.Routes.Where(Cramped).ToList() : net.Routes.Where(r => r.Rigid is null).ToList()) if (net.Routes.Contains(r)) Give(r);
            JoinPieces(net, mayDisturb: false);
        }
        net.OnlyKept = false;
        net.Kept.Clear();
    }

    // Whether there is too little room anywhere along a route or round its vias.
    private bool Cramped(BandRoute route)
    {
        if (route.Rigid is not null) return false;
        foreach (var band in route.Legs)
        {
            var map = _maps[band.Look.Layer];
            for (var n = band.First.Next!; n.Next is not null; n = n.Next)
                if (Overfull(map, n.Edge) || Beside(map, 2 * n.Edge) || Beside(map, 2 * n.Edge + 1)) return true;
        }
        foreach (var (layer, v, _) in route.Vias.SelectMany(v => v.Points))
        {
            var map = _maps[layer];
            foreach (var h in map.Around(v).ToList())
                if (Overfull(map, h >> 1) || map.IsFace(h) && map.Next(h) is var facing && Barred(map, facing >> 1) && RoomPast(map, facing) < -2) return true;
        }
        return false;

        // The walls of the triangle it goes into, seen from their corners.
        bool Beside(Sketch map, int h)
        {
            if (!map.IsFace(h)) return false;
            foreach (var w in new[] { map.Next(h), map.Next(map.Next(h)) })
                if (Barred(map, w >> 1) && RoomPast(map, w) < -2) return true;
            return false;
        }
    }

    // Whether more tracks cross an edge than there is room for.
    private bool Overfull(Sketch map, int e) => map.CountOn(e) is > 0 and var n && Tight(map, e, Enumerable.Range(0, n).Select(i => map.Crossing(2 * e, i).Band).ToList());

    private bool Tight(Sketch map, int e, List<Sketch.Band> over)
    {
        if (over.Count == 0) return false;
        double at = 0;
        for (var i = 0; i < over.Count; i++)
            at = Math.Max(Keep(map.Origin(2 * e), over[i].Look, over[i].Width), i == 0 ? 0 : at + Apart(over[i - 1].Look, over[i - 1].Width, over[i].Look, over[i].Width));
        return at + Keep(map.Target(2 * e), over[^1].Look, over[^1].Width) > Distance(map.Origin(2 * e).At, map.Target(2 * e).At) + 2;
    }

    // Puts the place where three tracks meet to where they are shortest together; false when they could not be laid again at all.
    private bool MoveKnot(BandRoute route, int layer, Sketch.Vertex knot)
    {
        var (net, map) = (route.Net, _maps[layer]);
        List<Sketch.Band> Met(Sketch.Vertex at) => net.Routes.SelectMany(r => r.Legs).Where(l => l.Look.Layer == layer && (ReferenceEquals(l.First.Vertex, at) || ReferenceEquals(l.Last.Vertex, at))).ToList();
        var legs = Met(knot);
        if (legs.Count != 3 || !knot.Owners.All(o => ReferenceEquals(o.Shape?.Source, route)) || legs.Any(l => ((BandRoute)l.Owner).Rigid is not null)) return true;
        var courses = legs.Select(Course).ToList();
        var next = legs.Zip(courses, (l, c) => ReferenceEquals(l.First.Vertex, knot) ? c[1] : c[^2]).ToArray();
        var before = courses.Sum(Long);
        // The best place is where straight or diagonal lines through two of the three cross.
        Pt[] ways = [new(1, 0), new(0, 1), new(1, 1), new(1, -1)];
        var best = (At: knot.At, Sum: next.Sum(p => Steps(p, knot.At)));
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < i; j++)
                foreach (var u in ways)
                    foreach (var v in ways)
                    {
                        var cross = u.X * v.Y - u.Y * v.X;
                        if (cross == 0) continue;
                        var d = next[j] - next[i];
                        var at = next[i] + u * ((d.X * v.Y - d.Y * v.X) / cross);
                        at = new Pt(Math.Round(at.X), Math.Round(at.Y));
                        var sum = next.Sum(p => Steps(p, at));
                        if (sum < best.Sum - 1 && Free(net.Plan, layer, at, at, legs.Max(l => l.Width)) && legs.All(l => HasRoom(map, at, l.Look, l.Width))) best = (at, sum);
                    }
        var width = legs.Max(l => l.Width);
        if (best.Sum > next.Sum(p => Steps(p, knot.At)) - width) return true;
        // Not on another point of the map, nor at the ends themselves.
        if (next.Any(p => Distance(p, best.At) < 2 * width)) return true;
        var ends = legs.Select(l => (Route: (BandRoute)l.Owner, l.Look, l.Width, End: ReferenceEquals(l.First.Vertex, knot) ? l.Last.Vertex! : l.First.Vertex!)).ToList();
        if (!Put(knot, best.At, out var moved)) return moved is not null && Put(moved, knot.At, out _);
        return Met(moved!).Select(Course).Sum(Long) < before || Put(moved!, knot.At, out _);

        bool Put(Sketch.Vertex from, Pt to, out Sketch.Vertex? at)
        {
            foreach (var leg in Met(from)) { map.Remove(leg); ((BandRoute)leg.Owner).Legs.Remove(leg); }
            from.Owners.Clear();
            map.Remove(from);
            if (!from.Gone) map.Touch(from);
            route.Knots.Remove((layer, from));
            at = Knot(route, layer, to, width);
            if (at is null) return false;
            foreach (var e in ends) if (!Lead(e.Route, e.Look, e.Width, e.End, at)) return false;
            return true;
        }
        static double Long(List<Pt> path) => path.Zip(path.Skip(1)).Sum(s => Steps(s.First, s.Second));
        static double Steps(Pt a, Pt b)
        {
            double dx = Math.Abs(a.X - b.X), dy = Math.Abs(a.Y - b.Y);
            return Math.Max(dx, dy) + (Math.Sqrt(2) - 1) * Math.Min(dx, dy);
        }
    }

    // Whether tracks may meet at a place, as far as the points of the map about it go: among them are the vias of other routes.
    private bool HasRoom(Sketch map, Pt at, CopperShape look, double width)
    {
        foreach (var h in map.Look(map.Locate((long)at.X, (long)at.Y)).Sides)
            if (Distance(map.Origin(h).At, at) < Keep(map.Origin(h), look, width) - 4 || map.IsFace(h ^ 1) && Distance(map.Apex(h ^ 1).At, at) < Keep(map.Apex(h ^ 1), look, width) - 4) return false;
        return true;
    }

    // A point for tracks of a route to meet at; null where something else is.
    private Sketch.Vertex? Knot(BandRoute route, int layer, Pt at, double width)
    {
        var map = _maps[layer];
        var knot = map.Insert((long)at.X, (long)at.Y);
        if (knot.Owners.Any(o => o.For is null && (o.Shape is not { } s || !Same(s.Net, route.Net.Plan.Net)))) return null;
        knot.Owners.Add(new Obstacle { Shape = new CopperShape { Source = route, Kind = PcbScopeTest.Track, Layer = layer, Net = route.Net.Plan.Net, Lines = [(knot.At, knot.At)], Radius = width / 2 }.Measure() });
        map.Touch(knot);
        route.Knots.Add((layer, knot));
        return knot;
    }

    // ----- The maps -----

    private const double WallPiece = 1 * LayoutBoard.Millimetre;

    private Sketch Draw(int layer)
    {
        double x0 = _origin.X, y0 = _origin.Y, x1 = x0 + _gridWidth * _pitch, y1 = y0 + _gridHeight * _pitch;
        var map = new Sketch((long)x0, (long)y0, (long)x1 + 1, (long)y1 + 1);
        Sketch.Vertex At(Pt p, Obstacle of)
        {
            var v = map.Insert((long)Math.Round(Math.Clamp(p.X, x0, x1)), (long)Math.Round(Math.Clamp(p.Y, y0, y1)));
            if (!v.Owners.Contains(of)) v.Owners.Add(of);
            return v;
        }
        void Ring(IReadOnlyList<Pt> points, Obstacle of)
        {
            var corners = points.Select(p => At(p, of)).ToList();
            for (var i = 0; i < corners.Count; i++) Wall(corners[i], corners[(i + 1) % corners.Count], of);
        }
        // Long ones in pieces: how near something comes to the middle of one is seen from the triangle between the two.
        void Wall(Sketch.Vertex a, Sketch.Vertex b, Obstacle of)
        {
            var n = Math.Max(1, (int)Math.Ceiling(Distance(a.At, b.At) / WallPiece));
            var last = a;
            for (var i = 1; i <= n; i++)
            {
                var next = i == n ? b : At(Pt.Lerp(a.At, b.At, (double)i / n), of);
                map.AddWall(last, next, [of]);
                last = next;
            }
        }
        foreach (var area in _board.Cutouts.Append(_board.Edge).OfType<CopperArea>()) Ring(area.Outer, new Obstacle { IsEdge = true });
        foreach (var (keepout, area) in _board.Keepouts) if (keepout.BlocksTracks && keepout.Layers.Contains(layer)) Ring(area.Outer, new Obstacle());
        foreach (var s in _board.Index.Near(layer, x0, y0, x1, y1).Concat(_routed.Near(layer, x0, y0, x1, y1).ToList()).ToList())
        {
            if (s.Kind == PcbScopeTest.Zone && !_options.KeepClearOfZones) continue;
            var of = new Obstacle { Shape = s };
            foreach (var (a, b) in s.Lines) Wall(At(a, of), At(b, of), of);
            foreach (var area in s.Areas) foreach (var ring in area.Holes.Prepend(area.Outer)) Ring(ring, of);
        }
        foreach (var bus in _nets.Values.Select(n => n.Bus).OfType<BusPlan>().Distinct().OrderBy(b => b.Place))
            foreach (var (a, b) in bus.Pins)
            {
                var of = new Obstacle { For = bus.Nets };
                map.AddWall(At(a, of), At(b, of), [of]);
            }
        return map;
    }

    // Draws the maps, and lays on them as bands the tracks on the board that may move, and when relaying all routed so far. Null when too
    // many of those cannot be made out as bands.
    private List<BandNet>? Spread(List<NetPlan> plans, bool relay)
    {
        var stuck = new HashSet<Wiring>();      // those that cannot be made out as bands stay what they are
        while (true)
        {
            var laid = new List<(NetPlan Plan, Wiring Wiring, List<Strand> Strands)>();
            var index = new ShapeIndex(LayoutBoard.Millimetre);
            foreach (var plan in plans)
                foreach (var wiring in plan.Routes.Where(r => (relay || r.Originals is not null) && !r.IsTrunk && !stuck.Contains(r)).ToList())
                {
                    if (Strands(wiring) is { } strands && !wiring.Shapes.Any(s => s.Kind == PcbScopeTest.Track && index.Near(s, 0).Any(o => CopperShape.SegmentDistance(s.Lines[0].A, s.Lines[0].B, o.Lines[0].A, o.Lines[0].B).D < 1)))
                    {
                        foreach (var s in wiring.Shapes) index.Add(s);
                        laid.Add((plan, wiring, strands));
                    }
                    else stuck.Add(wiring);
                }
            foreach (var (_, wiring, _) in laid) Remove(wiring);
            _maps.Clear();
            _bandVias.Clear();
            _viaOwner.Clear();
            foreach (var layer in _board.Signal) _maps[layer] = Draw(layer);
            var nets = _bandNets = plans.ToDictionary(p => p, Prepare);
            var before = stuck.Count;
            var places = new Dictionary<Sketch.Node, double>(ReferenceEqualityComparer.Instance);
            // All points first: one put in later could cut the triangles anew under a track, and where that crosses would be lost.
            foreach (var (_, wiring, strands) in laid)
            {
                foreach (var via in wiring.Vias) foreach (var map in _maps.Values) map.Insert(via.Location.X.ToRaw(), via.Location.Y.ToRaw());
                foreach (var s in strands) foreach (var p in new[] { s.Points[0], s.Points[^1] }) _maps[s.Layer].Insert((long)p.X, (long)p.Y);
            }
            foreach (var (plan, wiring, strands) in laid)
            {
                if (Tie(nets[plan], wiring, strands, places)) continue;
                stuck.Add(wiring);
                break;
            }
            if (stuck.Count == before)
            {
                foreach (var band in nets.Values.SelectMany(n => n.Routes).SelectMany(r => r.Legs)) _maps[band.Look.Layer].Tighten(band);
                return nets.Values.ToList();
            }
            foreach (var (_, wiring, _) in laid) Add(wiring);
            if (relay && stuck.Count > 5 + laid.Count / 20) return null;
        }
    }

    // A track from one end, via or meeting to the next, by its corners.
    private sealed record Strand(int Layer, List<Pt> Points, double Width);

    private static List<Strand>? Strands(Wiring wiring)
    {
        var strands = new List<Strand>();
        var vias = wiring.Vias.Select(v => Pt.Of(v.Location)).ToHashSet();
        foreach (var layer in wiring.Runs.GroupBy(r => r.Layer))
        {
            var pieces = layer.SelectMany(r => r.Points.Zip(r.Points.Skip(1)).Select(s => (A: s.First, B: s.Second, r.Width))).Where(s => s.A != s.B).ToList();
            var at = pieces.SelectMany(s => new[] { (P: s.A, S: s), (P: s.B, S: s) }).ToLookup(s => s.P, s => s.S);
            // Two that meet elsewhere than at their ends would have to be cut first.
            for (var i = 0; i < pieces.Count; i++)
                for (var j = 0; j < i; j++)
                {
                    var (s, o) = (pieces[i], pieces[j]);
                    var shared = s.A == o.A || s.A == o.B ? s.A : s.B == o.A || s.B == o.B ? s.B : (Pt?)null;
                    if (shared is null && CopperShape.SegmentDistance(s.A, s.B, o.A, o.B).D < 1) return null;
                    if (shared is { } p && (s.A == p ? s.B : s.A) is var x && (o.A == p ? o.B : o.A) is var y && Math.Min(CopperShape.SegmentDistance(x, x, o.A, o.B).D, CopperShape.SegmentDistance(y, y, s.A, s.B).D) < 1) return null;
                }
            bool Ends(Pt p) => vias.Contains(p) || at[p].Count() != 2 || Math.Abs(at[p].First().Width - at[p].Last().Width) > 1;
            var left = pieces.ToHashSet();
            foreach (var start in at.Select(g => g.Key).Where(Ends))
                foreach (var first in at[start])
                {
                    if (!left.Remove(first)) continue;
                    var points = new List<Pt> { start, first.A == start ? first.B : first.A };
                    while (!Ends(points[^1]))
                    {
                        var next = at[points[^1]].First(s => left.Contains(s));
                        left.Remove(next);
                        points.Add(next.A == points[^1] ? next.B : next.A);
                    }
                    strands.Add(new Strand(layer.Key, points, first.Width));
                }
            if (left.Count > 0) return null;       // rings
        }
        return strands;
    }

    // Lays a route that is on the board on the maps; false when it does not fit them.
    private bool Tie(BandNet net, Wiring wiring, List<Strand> strands, Dictionary<Sketch.Node, double> places)
    {
        var plan = net.Plan;
        var route = new BandRoute { Net = net, Joins = [], Rigid = wiring.Originals is null ? null : wiring };
        foreach (var via in wiring.Vias) PutVia(route, via.Location.X.ToRaw(), via.Location.Y.ToRaw(), via);
        net.Routes.Add(route);
        foreach (var strand in strands)
        {
            var slot = Array.IndexOf(plan.Layers, strand.Layer);     // it may be where new tracks of the net may not go
            var map = _maps[strand.Layer];
            var ends = new Sketch.Vertex[2];
            for (var k = 0; k < 2; k++)
            {
                var p = k == 0 ? strand.Points[0] : strand.Points[^1];
                var v = ends[k] = map.Insert((long)p.X, (long)p.Y);
                if (v.Owners.Any(o => o.For is null && (o.Shape is not { } s || !Same(s.Net, plan.Net)))) return false;
                if (net.Pieces.FirstOrDefault(q => q.Any(e => e.Slot == slot && ReferenceEquals(e.Vertex, v))) is { } piece) route.Joins.Add(piece);
                else if (!route.Vias.Any(q => (q.X, q.Y) == (v.X, v.Y)))
                {
                    // Where it ends on a pad but not in its middle, that is where it joins it.
                    var dot = new CopperShape { Source = wiring, Kind = PcbScopeTest.Track, Layer = strand.Layer, Net = plan.Net, Lines = [(p, p)], Radius = strand.Width / 2 }.Measure();
                    var of = new Obstacle { Shape = dot };
                    v.Owners.Add(of);
                    map.Touch(v);
                    route.Knots.Add((strand.Layer, v));
                    foreach (var q in net.Pieces.Zip(net.Islands).Where(q => q.Second.Any(s => Touch(s, dot))).Select(q => q.First)) route.Joins.Add(q);
                }
            }
            if (ReferenceEquals(ends[0], ends[1])) return false;
            var line = strand.Points.Skip(1).SkipLast(1).Select(p => new Sketch.Vertex { X = (long)p.X, Y = (long)p.Y }).Prepend(ends[0]).Append(ends[1]).ToList();
            if (map.Trace(line) is not { } crossings || crossings.Any(c => !Passable(map, c.Edge, plan.Net) || map.BandAlong(c.Edge) is not null)) return false;
            if (crossings.Count == 0 && map.EdgeBetween(ends[0], ends[1]) is var e && (e < 0 || map.BandAlong(e >> 1) is not null || map.CountOn(e >> 1) > 0)) return false;
            // Of another width than new ones, it needs a look of its own: what is remembered goes by that.
            var look = slot >= 0 && Math.Abs(strand.Width - net.Widths[slot]) < 1 ? net.Looks[slot] : new CopperShape { Source = plan, Kind = PcbScopeTest.Track, Layer = strand.Layer, Net = plan.Net };
            var band = new Sketch.Band { Look = look, Width = strand.Width, Owner = route };
            map.Lay(band, ends[0], ends[1], crossings, places);
            route.Legs.Add(band);
            route.Shape[band] = strand.Points;
        }
        foreach (var via in wiring.Shapes.Where(s => s.Kind == PcbScopeTest.Via))
            foreach (var q in net.Pieces.Zip(net.Islands).Where(q => q.Second.Any(s => Touch(s, via))).Select(q => q.First)) route.Joins.Add(q);
        return true;
    }

    private BandNet Prepare(NetPlan plan)
    {
        var net = new BandNet { Plan = plan, Looks = plan.Layers.Select(l => new CopperShape { Source = plan, Kind = PcbScopeTest.Track, Layer = l, Net = plan.Net }).ToArray(), Widths = plan.Widths,
            ViaLooks = plan.Layers.Select(l => new CopperShape { Source = plan, Kind = PcbScopeTest.Via, Layer = l, Net = plan.Net }).ToArray() };
        // What of the net is on the board for good, joined by what of its tracks cannot be moved.
        foreach (var island in BoardConnectivity.Islands(_board, plan.Net, plan.Routes.SelectMany(r => r.Shapes).ToList()).Where(i => i.Any(s => s.Source is IPcbPad)))
        {
            var piece = new List<(int, Sketch.Vertex)>();
            net.Islands.Add(island);
            foreach (var s in island)
                if (Array.IndexOf(plan.Layers, s.Layer) is var slot and >= 0)
                {
                    var at = s.Source is IPcbPad ? Middle(s) : s.Lines.Length > 0 ? s.Lines[0].A : Middle(s);
                    var of = new Obstacle { Shape = s };
                    var map = _maps[s.Layer];
                    var v = map.Insert((long)Math.Round(at.X), (long)Math.Round(at.Y));
                    if (!v.Owners.Any(o => ReferenceEquals(o.Shape, s))) v.Owners.Add(of);
                    piece.Add((slot, v));
                    if (_options.ViaInPad == ViaInPad.Freely && s.Kind == PcbScopeTest.SmdPad) net.Drops.Add((v.X, v.Y));
                }
            net.Pieces.Add(piece);
        }
        if (!Fits(net.Widths)) Narrow(net);
        return net;

        // Whether the track can start at the pads at all.
        bool Fits(double[] widths) => net.Pieces.SelectMany(p => p).All(p => Free(plan, plan.Layers[p.Slot], p.Vertex.At, p.Vertex.At, widths[p.Slot]));
    }

    // Goes on with the least width; false if it had that already.
    private static bool Narrow(BandNet net)
    {
        if (!net.Plan.MinWidths.Zip(net.Widths).Any(w => w.First < w.Second - 1)) return false;
        net.Widths = net.Plan.MinWidths;
        // What is remembered of the wider track goes with its look.
        for (var i = 0; i < net.Looks.Length; i++) net.Looks[i] = new CopperShape { Source = net.Plan, Kind = PcbScopeTest.Track, Layer = net.Looks[i].Layer, Net = net.Plan.Net };
        return true;
    }

    // How far the middle of a net's track keeps from a point of the map.
    private double Keep(Sketch.Vertex v, CopperShape look, double width)
    {
        if (v.Reach.TryGetValue(look, out var known)) return known;
        return v.Reach[look] = Keep(v.Owners, look, width);
    }

    // The same without what other routes put there, and the routes that did.
    private double KeepBare(Sketch.Vertex v, CopperShape look, double width) => v.Owners.Any(o => o.Route is not null) ? Keep(v.Owners.Where(o => o.Route is null), look, width) : Keep(v, look, width);
    private static IEnumerable<BandRoute> Movers(BandNet net, params Sketch.Vertex[] at) => at.SelectMany(v => v.Owners).Select(o => o.Route).OfType<BandRoute>().Where(r => !ReferenceEquals(r.Net, net)).Distinct();

    private double Keep(IEnumerable<Obstacle> from, CopperShape look, double width)
    {
        double most = 0;
        foreach (var o in from)
            most = Math.Max(most, o.For is { } nets ? nets.Contains(look.Net!) ? width / 2 : 0 : o.Shape is not { } s ? width / 2 + (o.IsEdge ? _rules.EdgeClearance(look.Net, look.Layer, look.Kind) ?? 0 : 0)
                : Same(s.Net, look.Net) && !s.IsBareHole ? 0 : s.Radius + s.Slack + _rules.Clearance(look, s) + width / 2);
        return most;
    }

    // How much room is left between a wall and the corner facing it in the triangle on the left of a half-edge, with the bands that
    // go between them, and with one more when a gap is given on the side from that corner to the wall's start.
    private double RoomPast(Sketch map, int wall, int gap = -1, CopperShape? look = null, double width = 0)
    {
        var (walls, lies) = (Solid(map, wall >> 1), map.BandAlong(wall >> 1));
        if (walls is null && lies is null) return double.PositiveInfinity;
        Pt a = map.Origin(wall).At, b = map.Target(wall).At, c = map.Apex(wall).At, d = b - a;
        var length = Distance(a, b);
        var foot = ((c.X - a.X) * d.X + (c.Y - a.Y) * d.Y) / length;
        if (foot <= 0 || foot >= length) return double.PositiveInfinity;      // the sides see to that
        int across = map.Next(wall), side = map.Next(across);
        double at = 0;
        (CopperShape Look, double Width)? last = null;
        void Pass(CopperShape one, double wide)
        {
            var own = Keep(map.Apex(wall), one, wide);
            at = last is { } l ? Math.Max(own, at + Apart(l.Look, l.Width, one, wide)) : own;
            last = (one, wide);
        }
        var n = map.CountOn(side >> 1);
        for (var i = 0; i <= n; i++)
        {
            if (i == gap) Pass(look!, width);
            if (i < n && map.Crossing(side, i) is var node && map.Partner(node, side)?.Edge == across >> 1) Pass(node.Band.Look, node.Band.Width);
        }
        var far = Math.Abs((c.X - a.X) * d.Y - (c.Y - a.Y) * d.X) / length;
        // A track gives way as far as there is room on its other side.
        if (walls is null) far += Aside(map, wall ^ 1, lies!.Look, lies.Width) is { } other ? Math.Max(0, other.Has - other.Needs) : double.PositiveInfinity;
        if (last is not { } end) return lies is null ? double.PositiveInfinity : far - Keep(map.Apex(wall), lies.Look, lies.Width);
        return far - at - Math.Max(walls is null ? 0 : Keep(walls, end.Look, end.Width), lies is null ? 0 : Apart(end.Look, end.Width, lies.Look, lies.Width));
    }

    // Whether something runs along an edge that what passes by has to keep from: a wall, or a track from one end to the other.
    private static bool Barred(Sketch map, int edge) => Solid(map, edge) is not null || map.BandAlong(edge) is not null;

    // How far a track along an edge has to be from the corner on one side of it, over what runs between, and how far the edge is.
    private (double Needs, double Has)? Aside(Sketch map, int h, CopperShape look, double width)
    {
        if (!map.IsFace(h)) return null;
        Pt a = map.Origin(h).At, b = map.Target(h).At, c = map.Apex(h).At, d = b - a;
        var foot = ((c.X - a.X) * d.X + (c.Y - a.Y) * d.Y) / (d.X * d.X + d.Y * d.Y);
        if (foot is <= 0 or >= 1) return null;
        return (Over(map, h, look, width), Distance(CopperShape.Closest(c, a, b), c));
    }

    // How far a track beyond an edge of a triangle has to be from the corner facing it, over what cuts that corner off.
    private double Over(Sketch map, int h, CopperShape look, double width)
    {
        var needs = Keep(map.Apex(h), look, width);
        int across = map.Next(h), side = map.Next(across);
        double at = 0;
        Sketch.Band? last = null;
        for (var i = 0; i < map.CountOn(side >> 1); i++)
        {
            var node = map.Crossing(side, i);
            if (map.Partner(node, side)?.Edge != across >> 1) continue;
            at = Math.Max(Keep(map.Apex(h), node.Band.Look, node.Band.Width), last is null ? 0 : at + Apart(last.Look, last.Width, node.Band.Look, node.Band.Width));
            last = node.Band;
        }
        return last is null ? needs : Math.Max(needs, at + Apart(last.Look, last.Width, look, width));
    }

    private double Alone(Sketch map, int wall, CopperShape look, double width)
    {
        Pt a = map.Origin(wall).At, b = map.Target(wall).At, c = map.Apex(wall).At;
        return Distance(CopperShape.Closest(c, a, b), c) - Keep(map.Apex(wall), look, width) - Keep(map.Walls(wall >> 1)!, look, width);
    }

    private double Apart(CopperShape a, double widthA, CopperShape b, double widthB) => Same(a.Net, b.Net) ? 0 : _rules.Clearance(a, b) + (widthA + widthB) / 2;

    // How far along an edge each band over it has to be from either end, for what lies between to have room.
    private (double[] FromStart, double[] FromEnd) Stacks(Sketch map, int edge)
    {
        if (map[edge] is { } known) return known;
        var n = map.CountOn(edge);
        double[] one = new double[n], two = new double[n];
        for (var way = 0; way < 2; way++)
        {
            var (h, into) = (2 * edge + way, way == 0 ? one : two);
            for (var i = 0; i < n; i++)
            {
                var band = map.Crossing(h, i).Band;
                into[i] = Keep(map.Origin(h), band.Look, band.Width);
                if (i > 0 && map.Crossing(h, i - 1).Band is var before) into[i] = Math.Max(into[i], into[i - 1] + Apart(before.Look, before.Width, band.Look, band.Width));
            }
        }
        map[edge] = (one, two);
        return (one, two);
    }

    // Where along a half-edge a new band may cross at a gap: from, and how much is left of the length up to the last place.
    private (double From, double Room) Between(Sketch map, int h, int gap, CopperShape look, double width)
    {
        var stacks = Stacks(map, h >> 1);
        var (one, two) = (h & 1) == 0 ? (stacks.FromStart, stacks.FromEnd) : (stacks.FromEnd, stacks.FromStart);
        var n = one.Length;
        double from = Keep(map.Origin(h), look, width), to = Keep(map.Target(h), look, width);
        if (gap > 0 && map.Crossing(h, gap - 1).Band is var a) from = Math.Max(from, one[gap - 1] + Apart(a.Look, a.Width, look, width));
        if (gap < n && map.Crossing(h, gap).Band is var b) to = Math.Max(to, two[n - 1 - gap] + Apart(b.Look, b.Width, look, width));
        return (from, Distance(map.Origin(h).At, map.Target(h).At) - from - to);
    }

    // The room there would be if the vias of routes at the edge's ends were gone.
    private double RoomWithout(Sketch map, int h, int gap, CopperShape look, double width)
    {
        var n = map.CountOn(h >> 1);
        double Stack(int half, int count)
        {
            double at = 0;
            (CopperShape Look, double Width)? last = null;
            for (var i = 0; i <= count; i++)
            {
                var (one, wide) = i == count ? (look, width) : map.Crossing(half, i).Band is var b ? (b.Look, b.Width) : default;
                var own = KeepBare(map.Origin(half), one, wide);
                at = last is { } l ? Math.Max(own, at + Apart(l.Look, l.Width, one, wide)) : own;
                last = (one, wide);
            }
            return at;
        }
        return Distance(map.Origin(h).At, map.Target(h).At) - Stack(h, gap) - Stack(h ^ 1, n - gap);
    }

    private static bool Passable(Sketch map, int edge, string net) => map.Walls(edge) is not { } walls || walls.All(w => w.For is { } nets ? !nets.Contains(net) : w.Shape is { IsBareHole: false } s && Same(s.Net, net));

    // The walls of an edge that are there for everyone.
    private static IReadOnlyList<Obstacle>? Solid(Sketch map, int edge) => map.Walls(edge) is { } walls && walls.Any(w => w.For is null) ? walls : null;

    private double Worn(int layer, Pt at) => _worn.GetValueOrDefault((layer, (int)Math.Floor(at.X / HistoryCell), (int)Math.Floor(at.Y / HistoryCell)));

    private void Wear(int layer, Pt at, double much)
    {
        int x = (int)Math.Floor(at.X / HistoryCell), y = (int)Math.Floor(at.Y / HistoryCell);
        for (var dy = -1; dy <= 1; dy++) for (var dx = -1; dx <= 1; dx++) _worn[(layer, x + dx, y + dy)] = _worn.GetValueOrDefault((layer, x + dx, y + dy)) + (dx == 0 && dy == 0 ? much : much / 2);
    }

    // ----- Looking for a way -----

    private readonly record struct Hop(int Before, int Slot, int Half, int Gap, Pt At, double Cost, Sketch.Vertex? Point, bool IsVia, Sketch.Band? Onto = null, List<BandRoute>? Takes = null);

    // The way from any of some points to any of others: the hops, last first. Bands of others may be crossed when a price is put on
    // it; those crossed are to be taken up.
    private (List<Hop> Hops, Sketch.Vertex Start, HashSet<BandRoute> InTheWay)? Seek(BandNet net, IEnumerable<(int Slot, Sketch.Vertex Vertex)> from, HashSet<(int Slot, Sketch.Vertex Vertex)> goals, bool clean, bool vias,
        Dictionary<Sketch.Band, List<Pt>>? onto = null)
    {
        const double mm = LayoutBoard.Millimetre;
        var plan = net.Plan;
        var change = ViaCost(plan.Net);
        var hops = new List<Hop>();
        var open = new PriorityQueue<int, double>();
        var done = new HashSet<(Sketch.Face, int)>();
        var doneVias = new HashSet<(long, long)>();
        double gx0 = goals.Min(g => g.Vertex.At.X), gx1 = goals.Max(g => g.Vertex.At.X), gy0 = goals.Min(g => g.Vertex.At.Y), gy1 = goals.Max(g => g.Vertex.At.Y);
        var few = goals.Count <= 4 ? goals.Select(g => g.Vertex.At).Distinct().Select(p => (A: p, B: p)).ToArray() : null;
        if (onto is { Count: > 0 })
        {
            foreach (var p in onto.Values.SelectMany(p => p)) (gx0, gx1, gy0, gy1) = (Math.Min(gx0, p.X), Math.Max(gx1, p.X), Math.Min(gy0, p.Y), Math.Max(gy1, p.Y));
            few = few is not null && onto.Values.Sum(p => p.Count) <= 24 ? [.. few, .. onto.Values.SelectMany(p => p.Zip(p.Skip(1)))] : null;
        }
        var tolls = plan.Layers.Select(l => Tolls(plan.Net, l)).ToArray();
        float[] across = plan.Layers.Select(l => Leaning(l, 0) * OnPlan(plan, l)).ToArray(), along = plan.Layers.Select(l => Leaning(l, 1) * OnPlan(plan, l)).ToArray();
        double ToGo(Pt p)
        {
            if (few is not null) return few.Min(g => Distance(CopperShape.Closest(p, g.A, g.B), p)) / mm;
            double dx = Math.Max(0, Math.Max(gx0 - p.X, p.X - gx1)), dy = Math.Max(0, Math.Max(gy0 - p.Y, p.Y - gy1));
            return Math.Sqrt(dx * dx + dy * dy) / mm;
        }
        Pt Aim(Pt p) => few is null ? new Pt(Math.Clamp(p.X, gx0, gx1), Math.Clamp(p.Y, gy0, gy1)) : few.Select(g => CopperShape.Closest(p, g.A, g.B)).MinBy(g => Distance(g, p));
        double Way(int slot, Pt a, Pt b)
        {
            double dx = Math.Abs(a.X - b.X) * across[slot], dy = Math.Abs(a.Y - b.Y) * along[slot];
            return Math.Sqrt(dx * dx + dy * dy) / mm * (plan.Bus is { } bus ? 1 + (OffPath - 1) * bus.Astray(a, b) : 1) + (tolls[slot] is { } toll ? Toll(toll, a, b, 4) / mm : 0);
        }
        // Whether others of its bus have their places already, to run beside.
        var follows = plan.Bus is not null && plan.Bus.Plans.Any(p => !ReferenceEquals(p, plan) && _bandNets.TryGetValue(p, out var other) && other.Routes.Count > 0);
        bool IsBeside(Sketch map, int h, int gap)
        {
            for (var i = Math.Max(0, gap - 1); i <= gap && i < map.CountOn(h >> 1); i++)
                if (map.Crossing(h, i).Band.Owner is BandRoute o && !ReferenceEquals(o.Net, net) && ReferenceEquals(o.Net.Plan.Bus, plan.Bus)) return true;
            return false;
        }
        void Push(Hop hop)
        {
            if (hop.Cost > 1e5) return;
            hops.Add(hop);
            open.Enqueue(hops.Count - 1, hop.Cost + (hop.Half is -2 or -4 ? 0 : ToGo(hop.At)));
        }

        foreach (var (slot, v) in from)
        {
            hops.Add(new Hop(-1, slot, -1, 0, v.At, 0, v, false));
            var map = _maps[plan.Layers[slot]];
            foreach (var h in map.Around(v).Where(map.IsFace).ToList())
            {
                var face = map.Look(h);
                foreach (var region in face.CornerRegions[Array.IndexOf(face.Sides, h)].Distinct()) Spread(hops.Count == 0 ? 0 : Last(v, slot), slot, face, region, -1, v);
            }
        }
        int Last(Sketch.Vertex v, int slot) { for (var i = hops.Count - 1; ; i--) if (hops[i].Half == -1 && ReferenceEquals(hops[i].Point, v) && hops[i].Slot == slot) return i; }

        for (var steps = 0; open.TryDequeue(out var at, out _) && steps < 400_000; steps++)
        {
            var hop = hops[at];
            if ((steps & 1023) == 0) _ct.ThrowIfCancellationRequested();
            if (hop.Half is -2 or -4) return Trace(at);
            var map = _maps[plan.Layers[hop.Slot]];
            if (hop.IsVia)
            {
                var (x, y) = ((long)hop.At.X, (long)hop.At.Y);
                if (doneVias.Contains((x, y))) continue;
                if (hop.Gap == 0)
                {
                    var more = Site(net, x, y) - ViaCost(plan.Net);
                    if (!double.IsPositiveInfinity(more)) foreach (var other in ViasNear(net, x, y)) more += clean ? double.PositiveInfinity : Disturb(net, other);
                    if (!double.IsPositiveInfinity(more)) more += Squeezed(net, x, y, clean);
                    if (more > 0)
                    {
                        // Dearer than it seemed: it has to wait for its turn again.
                        Push(hop with { Gap = 1, Cost = hop.Cost + more });
                        continue;
                    }
                }
                doneVias.Add((x, y));
                for (var slot = 0; slot < plan.Layers.Length; slot++)
                {
                    if (slot == hop.Slot) continue;
                    var other = _maps[plan.Layers[slot]];
                    var face = other.Look(other.Locate((long)hop.At.X, (long)hop.At.Y));
                    Spread(at, slot, face, other.RegionAt(face, (long)hop.At.X, (long)hop.At.Y), -1, null);
                }
                continue;
            }
            var into = map.Look(hop.Half);
            var side = Array.IndexOf(into.Sides, hop.Half);
            var region = into.RegionAfter[into.First[side] + hop.Gap];
            if (done.Add((into, region))) Spread(at, hop.Slot, into, region, side, null);
        }
        return null;

        // On from a place in a region of a triangle: to the sides, the corners, and through a via.
        void Spread(int at, int slot, Sketch.Face face, int region, int entered, Sketch.Vertex? corner)
        {
            var hop = hops[at];
            var layer = plan.Layers[slot];
            var (map, look, width) = (_maps[layer], net.Looks[slot], net.Widths[slot]);
            var price = new double[face.Pieces.Count + 1];
            if (clean) { Array.Fill(price, double.PositiveInfinity); price[region] = 0; }
            else
            {
                // The regions make a tree: up from here, then down into the rest.
                Array.Fill(price, -1);
                price[region] = 0;
                for (var r = region; r > 0; r = face.Pieces[r - 1].Parent) price[face.Pieces[r - 1].Parent] = price[r] + Disturb(net, face.Pieces[r - 1].Band);
                for (var r = 1; r < price.Length; r++) if (price[r] < 0) price[r] = price[face.Pieces[r - 1].Parent] + Disturb(net, face.Pieces[r - 1].Band);
            }
            for (var c = 0; c < 3; c++)
            {
                var v = map.Origin(face.Sides[c]);
                if (ReferenceEquals(v, corner) || entered >= 0 && c != (entered + 2) % 3 || !goals.Contains((slot, v))) continue;
                if (corner is not null && map.EdgeBetween(corner, v) >> 1 is var direct && (map.BandAlong(direct) is not null || !Passable(map, direct, plan.Net))) continue;
                var least = face.CornerRegions[c].Min(r => price[r]);
                if (corner is not null && map.EdgeBetween(corner, v) is var h and >= 0)
                {
                    // It may give way to one side as far as there is room on the other.
                    var (one, two) = (Aside(map, h, look, width), Aside(map, h ^ 1, look, width));
                    var room = (one is { } o ? o.Has - o.Needs : double.PositiveInfinity) + (two is { } t ? t.Has - t.Needs : double.PositiveInfinity);
                    if (room < -2) least += _pressure * (1 - room / width);
                }
                if (!double.IsPositiveInfinity(least)) Push(new Hop(at, slot, -2, 0, v.At, hop.Cost + least + Way(slot, hop.At, v.At), v, false));
            }
            // On to a track of the net that borders on where it can get to.
            if (onto is { Count: > 0 })
                for (var r = 1; r <= face.Pieces.Count; r++)
                {
                    if (!onto.TryGetValue(face.Pieces[r - 1].Band, out var path)) continue;
                    var least = Math.Min(price[r], price[face.Pieces[r - 1].Parent]);
                    if (double.IsPositiveInfinity(least) || Within(map, face, path, hop.At) is not { } place) continue;
                    if (Math.Min(Distance(place, path[0]), Distance(place, path[^1])) < 2 * width || !Free(plan, layer, place, place, width) || !HasRoom(map, place, look, width)) continue;
                    Push(new Hop(at, slot, -4, face.Sides[0], place, hop.Cost + least + 0.1 + Way(slot, hop.At, place), null, false, face.Pieces[r - 1].Band));
                }
            for (var s = 0; s < 3; s++)
            {
                var h = face.Sides[s];
                if (s == entered || corner is not null && (ReferenceEquals(map.Origin(h), corner) || ReferenceEquals(map.Target(h), corner)) || !map.IsFace(h ^ 1) || !Passable(map, h >> 1, plan.Net)) continue;
                double through = 0;
                if (map.BandAlong(h >> 1) is { } lies) through = clean ? double.PositiveInfinity : Disturb(net, lies);
                if (double.IsPositiveInfinity(through)) continue;
                var n = map.CountOn(h >> 1);
                var length = Distance(map.Origin(h).At, map.Target(h).At);
                // Where it would not fit though it were alone, nothing helps.
                var mustMove = false;        // whether the vias of others at its ends have to go
                if (Keep(map.Origin(h), look, width) + Keep(map.Target(h), look, width) > length + 2)
                {
                    if (clean || KeepBare(map.Origin(h), look, width) + KeepBare(map.Target(h), look, width) > length + 2) continue;
                    mustMove = true;
                }
                var facing = entered >= 0 ? face.Sides[3 - entered - s] : -1;
                var walled = facing >= 0 && !Passable(map, facing >> 1, plan.Net);
                if (facing >= 0 && !walled && map.BandAlong(facing >> 1) is null) facing = -1;
                List<BandRoute>? past = null;
                if (walled && Alone(map, facing, look, width) is var alone and < -2)
                {
                    if (clean || alone + Keep(map.Apex(facing), look, width) - KeepBare(map.Apex(facing), look, width) < -2) continue;
                    past = Movers(net, map.Apex(facing)).ToList();
                    through += past.Sum(r => Disturb(net, r));
                    facing = -1;
                }
                for (var g = 0; g <= n; g++)
                {
                    var cost = price[face.RegionAfter[face.First[s] + g]] + through;
                    if (double.IsPositiveInfinity(cost)) continue;
                    var (start, room) = Between(map, h, g, look, width);
                    // Where the straight way to the goal goes through, or as near as there is room.
                    Pt a = map.Origin(h).At, b = map.Target(h).At, aim = Aim(hop.At), d = b - a, w = aim - hop.At;
                    var cross = w.X * d.Y - w.Y * d.X;
                    var t = Math.Abs(cross) < 1 ? 0.5 : ((a.X - hop.At.X) * w.Y - (a.Y - hop.At.Y) * w.X) / cross;
                    if (Math.Abs(cross) >= 1 && ((a.X - hop.At.X) * d.Y - (a.Y - hop.At.Y) * d.X) / cross < 0) t = Distance(hop.At, a) < Distance(hop.At, b) ? 0 : 1;
                    t = room >= 0 ? Math.Clamp(t * length, start, start + room) : Math.Clamp(start + room / 2, 0, length);
                    var place = Pt.Lerp(a, b, t / length);
                    if (facing >= 0) room = Math.Min(room, RoomPast(map, facing, map.Next(map.Next(facing)) == h ? g : hop.Gap, look, width));
                    var takes = past;
                    if (room < -2 || mustMove)
                    {
                        var squeezed = _pressure * (1 - room / width);
                        // Or the vias beside it make way.
                        if (!clean && Movers(net, map.Origin(h), map.Target(h)).ToList() is { Count: > 0 } movers)
                        {
                            var bare = RoomWithout(map, h, g, look, width);
                            if (bare > room + 2 && movers.Sum(r => Disturb(net, r)) + (bare < -2 ? _pressure * (1 - bare / width) : 0) is var moved && (mustMove || moved < squeezed))
                                (squeezed, takes) = (moved, past is null ? movers : [.. past, .. movers]);
                            else if (mustMove) continue;
                        }
                        cost += squeezed;
                    }
                    cost += Worn(layer, place) * 0.5;
                    var way = Way(slot, hop.At, place);
                    if (follows && !IsBeside(map, h, g)) way *= 1 + OffBus;
                    Push(new Hop(at, slot, h ^ 1, n - g, place, hop.Cost + cost + way, null, false, null, takes));
                }
            }
            if (!vias || hop.IsVia || plan.Layers.Length < 2 || corner is not null) return;
            foreach (var (x, y) in Sites(net, map, face))
            {
                if (!Holds(map, face, slot, x, y)) continue;
                if (doneVias.Contains((x, y)) || net.Sites.TryGetValue((x, y), out var known) && double.IsPositiveInfinity(known)) continue;
                // Whether there is room for one is looked into when its turn comes: for most it never does.
                var there = price[map.RegionAt(face, x, y)];
                var place = new Pt(x, y);
                Push(new Hop(at, slot, -3, 0, place, hop.Cost + there + change + Way(slot, hop.At, place) + Worn(layer, place) * 0.5, null, true));
            }
        }

        // The place nearest to a point on the part of a path that is in a triangle.
        static Pt? Within(Sketch map, Sketch.Face face, List<Pt> path, Pt to)
        {
            Pt? best = null;
            for (var i = 0; i + 1 < path.Count; i++)
            {
                Pt a = path[i], b = path[i + 1];
                double t0 = 0, t1 = 1;
                foreach (var h in face.Sides)
                {
                    Pt p = map.Origin(h).At, d = map.Target(h).At - p;
                    double u = d.X * (a.Y - p.Y) - d.Y * (a.X - p.X), v = d.X * (b.Y - p.Y) - d.Y * (b.X - p.X);
                    if (u < 0 && v < 0) t1 = -1;
                    else if (u < 0) t0 = Math.Max(t0, u / (u - v));
                    else if (v < 0) t1 = Math.Min(t1, u / (u - v));
                }
                if (t0 > t1) continue;
                var near = CopperShape.Closest(to, Pt.Lerp(a, b, t0), Pt.Lerp(a, b, t1));
                if (best is not { } c || Distance(near, to) < Distance(c, to)) best = near;
            }
            return best;
        }

        // Whether the corners and walls of the triangle leave room for a via: most places fail that already.
        bool Holds(Sketch map, Sketch.Face face, int slot, long x, long y)
        {
            var (look, size, at) = (net.ViaLooks[slot], plan.ViaDiameter.ToRaw(), new Pt(x, y));
            foreach (var h in face.Sides)
            {
                if (Distance(map.Origin(h).At, at) < (clean ? Keep(map.Origin(h), look, size) : KeepBare(map.Origin(h), look, size)) - 4) return false;      // vias of others can make way
                if (Solid(map, h >> 1) is { } walls && Distance(CopperShape.Closest(at, map.Origin(h).At, map.Target(h).At), at) < Keep(walls, look, size) - 4) return false;
            }
            return true;
        }

        (List<Hop>, Sketch.Vertex, HashSet<BandRoute>) Trace(int at)
        {
            var way = new List<Hop>();
            for (var i = at; i >= 0; i = hops[i].Before) way.Add(hops[i]);
            var taken = new HashSet<BandRoute>();
            if (!clean)
                for (var i = 0; i + 1 < way.Count; i++)
                {
                    var (to, by) = (way[i], way[i + 1]);
                    if (to.Takes is { } movers) taken.UnionWith(movers);
                    var map = _maps[plan.Layers[to.Slot]];
                    // The triangle between the two, and the region of each.
                    var face = map.Look(to.Half == -4 ? to.Gap : to.Half >= 0 ? to.Half ^ 1 : by.Half >= 0 && by.Slot == to.Slot ? by.Half : by.IsVia ? map.Locate((long)by.At.X, (long)by.At.Y)
                        : map.Around(by.Point!).Where(map.IsFace).First(h => ReferenceEquals(map.Target(h), to.Point) || ReferenceEquals(map.Apex(h), to.Point)));
                    var ends = new List<int>[2];
                    for (var k = 0; k < 2; k++)
                    {
                        var hop = k == 0 ? to : by;
                        if (hop.Onto is { } onto) ends[k] = face.Pieces.SelectMany((p, i) => ReferenceEquals(p.Band, onto) ? new[] { i + 1, p.Parent } : []).ToList();
                        else if (hop.IsVia) ends[k] = [map.RegionAt(face, (long)hop.At.X, (long)hop.At.Y)];
                        else if (hop.Half < 0) ends[k] = face.CornerRegions[Enumerable.Range(0, 3).First(c => ReferenceEquals(map.Origin(face.Sides[c]), hop.Point))];
                        else if (k == 0) ends[k] = [face.RegionAfter[face.First[Array.IndexOf(face.Sides, hop.Half ^ 1)] + map.CountOn(hop.Half >> 1) - hop.Gap]];
                        else ends[k] = [face.RegionAfter[face.First[Array.IndexOf(face.Sides, hop.Half)] + hop.Gap]];
                    }
                    HashSet<BandRoute>? least = null;
                    foreach (var a in ends[0])
                        foreach (var b in ends[1])
                        {
                            var over = Parted(face, a, b).Select(p => (BandRoute)p.Owner).ToHashSet();
                            if (least is null || over.Count < least.Count) least = over;
                        }
                    taken.UnionWith(least!);
                    if (to.Half >= 0 && map.BandAlong(to.Half >> 1) is { } lies) taken.Add((BandRoute)lies.Owner);
                    if (to.IsVia) foreach (var other in ViasNear(net, (long)to.At.X, (long)to.At.Y)) taken.Add(other);
                }
            return (way, way[^1].Point!, taken);
        }
    }

    private float Leaning(int layer, int way) => Array.IndexOf(_layers, layer) is var i && i > 0 && i < _layers.Length - 1 && i % 2 == way ? 1.3f : 1f;

    // What it costs to take a band up, more each time its net has had to make way.
    private double Disturb(BandNet net, Sketch.Band band) => Disturb(net, (BandRoute)band.Owner);
    private double Disturb(BandNet net, BandRoute route) => ReferenceEquals(route.Net, net) ? double.PositiveInfinity : (route.Rigid is null ? 2 : 5) + 1.5 * route.Net.Lost + (route.Net.Plan.Turn < net.Plan.Turn ? 20 : 0);

    // Places for a via in a triangle: its middle, those of its sides, and some on a grid between.
    private static IEnumerable<(long X, long Y)> Sites(BandNet net, Sketch map, Sketch.Face face)
    {
        Sketch.Vertex a = map.Origin(face.Sides[0]), b = map.Origin(face.Sides[1]), c = map.Origin(face.Sides[2]);
        foreach (var (x, y) in net.Kept)
            if (Sketch.Side(a, b, x, y) >= 0 && Sketch.Side(b, c, x, y) >= 0 && Sketch.Side(c, a, x, y) >= 0) yield return (x, y);
        if (net.OnlyKept) yield break;
        // Straight down from its own pads, where that is as good as elsewhere.
        foreach (var (x, y) in net.Drops)
            if (Sketch.Side(a, b, x, y) >= 0 && Sketch.Side(b, c, x, y) >= 0 && Sketch.Side(c, a, x, y) >= 0) yield return (x, y);
        double size = net.Plan.ViaDiameter.ToRaw();
        if (Math.Max(Distance(a.At, b.At), Math.Max(Distance(b.At, c.At), Distance(c.At, a.At))) < size) yield break;
        yield return ((a.X + b.X + c.X) / 3, (a.Y + b.Y + c.Y) / 3);
        yield return ((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        yield return ((b.X + c.X) / 2, (b.Y + c.Y) / 2);
        yield return ((c.X + a.X) / 2, (c.Y + a.Y) / 2);
        var step = (long)Math.Max(size / 2, Math.Sqrt(Sketch.Side(a, b, c) / 2.0) / 4);
        long x0 = Math.Min(a.X, Math.Min(b.X, c.X)), x1 = Math.Max(a.X, Math.Max(b.X, c.X)), y0 = Math.Min(a.Y, Math.Min(b.Y, c.Y)), y1 = Math.Max(a.Y, Math.Max(b.Y, c.Y));
        for (var y = (y0 / step + 1) * step; y < y1; y += step)
            for (var x = (x0 / step + 1) * step; x < x1; x += step)
                if (Sketch.Side(a, b, x, y) > 0 && Sketch.Side(b, c, x, y) > 0 && Sketch.Side(c, a, x, y) > 0) yield return (x, y);
    }

    private double Site(BandNet net, long x, long y)
    {
        if (net.Sites.TryGetValue((x, y), out var known)) return known;
        var (plan, at) = (net.Plan, new Pt(x, y));
        var cost = ViaCost(plan.Net);
        foreach (var layer in _board.Signal)
        {
            var via = new CopperShape { Source = plan, Kind = PcbScopeTest.Via, Layer = layer, Net = plan.Net, Lines = [(at, at)], Radius = plan.ViaDiameter.ToRaw() / 2.0 }.Measure();
            if (Hits(via, _board.Index) || Hits(via, _routed) || OffBoard(via)) return net.Sites[(x, y)] = double.PositiveInfinity;
            if (_board.Index.Near(via, 0).Any(s => s.Kind == PcbScopeTest.SmdPad && Same(s.Net, plan.Net) && Math.Min(s.MaxX - s.MinX, s.MaxY - s.MinY) < 4 * plan.ViaDiameter.ToRaw() && Touch(s, via)))
            {
                if (_options.ViaInPad == ViaInPad.Never) return net.Sites[(x, y)] = double.PositiveInfinity;
                cost += InPadCost;
                net.InPads.Add((x, y));
            }
        }
        double hole = plan.ViaHole.ToRaw() / 2.0, gap = HoleGap(plan.Net);
        if (_holes is null)
        {
            _holes = new ShapeIndex(LayoutBoard.Millimetre);
            foreach (var h in _board.Holes) _holes.Add(new CopperShape { Source = h, Kind = PcbScopeTest.ThroughHolePad, Layer = 0, Lines = [(Pt.Of(h.Start), Pt.Of(h.End))], Radius = h.Diameter.ToRaw() / 2.0 }.Measure());
        }
        if (_holes.Near(0, x - hole - gap, y - hole - gap, x + hole + gap, y + hole + gap).Any(h => Distance(CopperShape.Closest(at, h.Lines[0].A, h.Lines[0].B), at) < hole + h.Radius + gap)
            || _routed.Near(_board.Signal[0], x - 2 * LayoutBoard.Millimetre, y - 2 * LayoutBoard.Millimetre, x + 2 * LayoutBoard.Millimetre, y + 2 * LayoutBoard.Millimetre)
                .Any(s => s.Source is RoutedVia v && Distance(s.Lines[0].A, at) < hole + v.HoleSize.ToRaw() / 2.0 + gap)) cost = double.PositiveInfinity;
        return net.Sites[(x, y)] = cost;
    }

    // What it costs that a via would press on tracks that run by, on any layer: they have to fit between it and the corners round it.
    private double Squeezed(BandNet net, long x, long y, bool clean)
    {
        var (size, at, cost) = (net.Plan.ViaDiameter.ToRaw(), new Pt(x, y), 0.0);
        foreach (var layer in _board.Signal)
        {
            var map = _maps[layer];
            var face = map.Look(map.Locate(x, y));
            if (face.Pieces.Count == 0) continue;
            var look = net.ViaLooks[Math.Max(0, Array.IndexOf(net.Plan.Layers, layer))];
            var region = map.RegionAt(face, x, y);
            for (var c = 0; c < 3; c++)
            {
                var v = map.Origin(face.Sides[c]);
                var over = face.CornerRegions[c].Select(r => Parted(face, r, region)).MinBy(o => o.Count)!;
                if (over.Count == 0) continue;
                double stack = 0;
                for (var i = 0; i < over.Count; i++)
                    stack = Math.Max(Keep(v, over[i].Look, over[i].Width), i == 0 ? 0 : stack + Apart(over[i - 1].Look, over[i - 1].Width, over[i].Look, over[i].Width));
                var lack = stack + Apart(over[^1].Look, over[^1].Width, look, size) - Distance(v.At, at);
                if (lack <= 2) continue;
                if (clean) return double.PositiveInfinity;
                cost += _pressure * (1 + lack / over[^1].Width);
            }
        }
        return cost;
    }

    // The bands between two regions of a triangle, in order.
    private static List<Sketch.Band> Parted(Sketch.Face face, int a, int b)
    {
        var up = new List<int>();
        for (var r = a; ; r = face.Pieces[r - 1].Parent) { up.Add(r); if (r == 0) break; }
        var down = new List<int>();
        var meet = b;
        for (; !up.Contains(meet); meet = face.Pieces[meet - 1].Parent) down.Add(meet);
        down.Reverse();
        return up.TakeWhile(r => r != meet).Concat(down).Select(r => face.Pieces[r - 1].Band).ToList();
    }

    // The routes whose vias are too near a new one.
    private List<BandRoute> ViasNear(BandNet net, long x, long y)
    {
        var (plan, at) = (net.Plan, new Pt(x, y));
        var via = new CopperShape { Source = plan, Kind = PcbScopeTest.Via, Layer = _board.Signal[0], Net = plan.Net, Lines = [(at, at)], Radius = plan.ViaDiameter.ToRaw() / 2.0 }.Measure();
        var near = new List<BandRoute>();
        foreach (var s in _bandVias.Near(via, _rules.LargestClearance + LayoutBoard.Millimetre))
        {
            var holes = plan.ViaHole.ToRaw() / 2.0 + ((RoutedVia)s.Source).HoleSize.ToRaw() / 2.0 + HoleGap(plan.Net);
            var apart = Same(s.Net, plan.Net) ? holes : Math.Max(holes, via.Radius + s.Radius + _rules.Clearance(via, s));
            if (Distance(s.Lines[0].A, at) < apart) near.Add(_viaOwner[s]);
        }
        return near;
    }

    // ----- Laying and taking up -----

    // What is joined of a net: the points to go on from, and the routes.
    private sealed record Group(List<(object Owner, int Slot, Sketch.Vertex Vertex)> Points, List<BandRoute> Routes);

    private static List<Group> Groups(BandNet net)
    {
        var parent = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
        object Root(object o) => ReferenceEquals(parent[o], o) ? o : parent[o] = Root(parent[o]);
        foreach (var p in net.Pieces) parent[p] = p;
        foreach (var r in net.Routes) parent[r] = r;
        foreach (var r in net.Routes)
        {
            foreach (var o in r.Joins) parent[Root(r)] = Root(o);
        }
        return net.Pieces.SelectMany(p => p.Select(q => (Owner: (object)p, q.Slot, q.Vertex)))
            .Concat(net.Routes.SelectMany(r => r.Vias.SelectMany(v => v.Points).Select(q => (Owner: (object)r, Slot: Array.IndexOf(net.Plan.Layers, q.Map), q.Vertex)).Where(q => q.Slot >= 0)))
            .Concat(net.Routes.SelectMany(r => r.Knots.Select(q => (Owner: (object)r, Slot: Array.IndexOf(net.Plan.Layers, q.Layer), q.Vertex)).Where(q => q.Slot >= 0)))
            .GroupBy(q => Root(q.Owner), ReferenceEqualityComparer.Instance).Select(g => new Group(g.ToList(), net.Routes.Where(r => ReferenceEquals(Root(r), g.Key)).ToList())).ToList();
    }

    // Joins a net's pieces, and tells which nets lost something by it.
    private List<BandNet> JoinPieces(BandNet net, bool mayDisturb)
    {
        var lost = new List<BandNet>();
        var paths = new Dictionary<Sketch.Band, List<Pt>>(ReferenceEqualityComparer.Instance);
        for (var tries = 0; tries < 4 * net.Pieces.Count + 4; tries++)
        {
            var groups = Groups(net);
            if (groups.Count < 2) return lost;
            if (net.Pieces.Any(p => p.Count == 0)) break;
            var least = groups.MinBy(g => g.Points.Count)!;
            var source = least.Points;
            var goals = groups.Where(g => !ReferenceEquals(g, least)).SelectMany(g => g.Points).ToList();
            // It may join a track of the net anywhere along it, but for one that is on the board and stays as it is.
            var onto = new Dictionary<Sketch.Band, List<Pt>>(ReferenceEqualityComparer.Instance);
            if (net.Unjoined < 4)
                foreach (var band in groups.Where(g => !ReferenceEquals(g, least)).SelectMany(g => g.Routes).Where(r => r.Rigid is null).SelectMany(r => r.Legs))
                {
                    if (!paths.TryGetValue(band, out var path)) paths[band] = path = Course(band);
                    onto[band] = path;
                }
            var targets = goals.Select(g => (g.Slot, g.Vertex)).ToHashSet();
            if (Seek(net, source.Select(s => (s.Slot, s.Vertex)).Distinct(), targets, clean: !mayDisturb, vias: true, onto) is not { } found) break;
            object OwnerOf(List<(object Owner, int Slot, Sketch.Vertex Vertex)> of, Hop hop) => of.First(o => o.Slot == hop.Slot && ReferenceEquals(o.Vertex, hop.Point)).Owner;
            // What is in the way goes; what was joined to it by its vias too. Then the ends may be gone as well.
            var (first, last) = (found.Hops[^1], found.Hops[0]);
            var route = new BandRoute { Net = net, Joins = [OwnerOf(source, first), last.Onto?.Owner ?? OwnerOf(goals, last)] };
            foreach (var r in found.InTheWay)
                if (r.Net.Routes.Contains(r)) { Give(r); lost.Add(r.Net); }
            if (!Lay(route, found.Hops))
            {
                Give(route);
                if (last.Onto is not null) net.Unjoined++;
                else foreach (var hop in found.Hops.Where(h => h.IsVia)) net.Sites[((long)hop.At.X, (long)hop.At.Y)] = double.PositiveInfinity;
                if (++net.Tries > 40) break;
            }
        }
        net.GivenUp = Groups(net).Count > 1;
        return lost;
    }

    // Where a band runs as things are, by itself.
    private List<Pt> Course(Sketch.Band band)
    {
        var map = _maps[band.Look.Layer];
        return TautPath.Find(band.First.Vertex!.At, band.Last.Vertex!.At, Pegs(map, band, Gates(map, band), new(ReferenceEqualityComparer.Instance)));
    }

    // Puts a point into a band for another to join it at, and leads it through there; null when that fails, and its route is gone.
    private Sketch.Vertex? Split(Sketch.Band band, Pt at)
    {
        var (route, map) = ((BandRoute)band.Owner, _maps[band.Look.Layer]);
        var (a, b) = (band.First.Vertex!, band.Last.Vertex!);
        map.Remove(band);
        route.Legs.Remove(band);
        if (Knot(route, band.Look.Layer, at, band.Width) is { } knot && Lead(route, band.Look, band.Width, a, knot) && Lead(route, band.Look, band.Width, knot, b)) return knot;
        Give(route);
        return null;
    }

    // Lays a leg of a route where there is nothing in the way.
    private bool Lead(BandRoute route, CopperShape look, double width, Sketch.Vertex a, Sketch.Vertex b)
    {
        var slot = Array.IndexOf(route.Net.Plan.Layers, look.Layer);
        if (Seek(route.Net, [(slot, a)], [(slot, b)], clean: true, vias: false) is not { } leg) return false;
        var map = _maps[look.Layer];
        var gaps = new List<(int, Sketch.Node?)>();
        for (var i = leg.Hops.Count - 2; i > 0; i--)
        {
            var (h, gap) = (leg.Hops[i].Half, leg.Hops[i].Gap);
            var after = (h & 1) == 0 ? gap : map.CountOn(h >> 1) - gap;
            gaps.Add((h >> 1, after == 0 ? null : map.Crossing(h & ~1, after - 1)));
        }
        var band = new Sketch.Band { Look = look, Width = width, Owner = route };
        route.Legs.Add(band);
        // Going over one edge twice, the second crossing's place is told from the first's.
        map.Lay(band, a, b, gaps);
        return true;
    }

    private bool Lay(BandRoute route, List<Hop> way)
    {
        var (net, plan) = (route.Net, route.Net.Plan);
        net.Routes.Add(route);
        var end = way[0].Point;
        if (way[0].Onto is { } onto && (end = Split(onto, way[0].At)) is null) return false;
        var stops = new List<(int Slot, Sketch.Vertex From, Sketch.Vertex To)>();
        var from = way[^1].Point!;
        for (var i = way.Count - 2; i >= 0; i--)
        {
            var hop = way[i];
            if (hop.IsVia)
            {
                var via = PutVia(route, (long)hop.At.X, (long)hop.At.Y);
                stops.Add((hop.Slot, from, via[plan.Layers[hop.Slot]]));
                // On from it on the layer of what comes next.
                from = via[plan.Layers[way[i - 1].Slot]];
            }
            else if (hop.Half is -2 or -4) stops.Add((hop.Slot, from, end!));
        }
        foreach (var (slot, a, b) in stops)
        {
            if (ReferenceEquals(a, b)) continue;
            // The vias have changed the maps: look again, from one end of the leg to the other.
            if (!Lead(route, net.Looks[slot], net.Widths[slot], a, b)) return false;
        }
        return true;
    }

    private Dictionary<int, Sketch.Vertex> PutVia(BandRoute route, long x, long y, RoutedVia? there = null)
    {
        var plan = route.Net.Plan;
        var via = there ?? new RoutedVia(plan.Net, new Pt(x, y).ToCoordPoint(), plan.ViaDiameter, plan.ViaHole, _board.Copper[0].Id, _board.Copper[^1].Id, Site(route.Net, x, y) > 0 && route.Net.InPads.Contains((x, y)));
        var points = new List<(int, Sketch.Vertex, Obstacle)>();
        foreach (var layer in _board.Signal)
        {
            var shape = new CopperShape { Source = via, Kind = PcbScopeTest.Via, Layer = layer, Net = plan.Net, Lines = [(new Pt(x, y), new Pt(x, y))], Radius = via.Diameter.ToRaw() / 2.0 }.Measure();
            var of = new Obstacle { Shape = shape, Route = route };
            var v = _maps[layer].Insert(x, y);
            v.Owners.Add(of);
            _maps[layer].Touch(v);
            points.Add((layer, v, of));
            if (layer != _board.Signal[0]) continue;
            _bandVias.Add(shape);
            _viaOwner[shape] = route;
            route.ViaShapes.Add(shape);
        }
        route.Vias.Add((x, y, points));
        return points.ToDictionary(p => p.Item1, p => p.Item2);
    }

    // Takes a route up, and those that hang on its vias.
    private void Give(BandRoute route)
    {
        if (!route.Net.Routes.Remove(route)) return;
        foreach (var other in route.Net.Routes.Where(r => r.Joins.Contains(route)).ToList()) Give(other);
        foreach (var band in route.Legs) _maps[band.Look.Layer].Remove(band);
        foreach (var (_, _, points) in route.Vias)
            foreach (var (layer, v, of) in points)
            {
                v.Owners.Remove(of);
                if (v.Owners.Count == 0) _maps[layer].Remove(v);
                if (!v.Gone) _maps[layer].Touch(v);
            }
        foreach (var (layer, v) in route.Knots)
        {
            var map = _maps[layer];
            v.Owners.RemoveAll(o => o.Shape is { } s && (ReferenceEquals(s.Source, route) || ReferenceEquals(s.Source, route.Rigid ?? route.Was)));
            if (v.Owners.Count == 0) map.Remove(v);
            if (!v.Gone) map.Touch(v);
        }
        foreach (var s in route.ViaShapes) { _bandVias.Remove(s); _viaOwner.Remove(s); }
    }

    // The routes to take up so that no gap has more in it than fits. Makes those gaps dearer.
    private List<BandRoute> Crowded()
    {
        var give = new HashSet<BandRoute>();
        foreach (var (layer, map) in _maps.OrderBy(m => m.Key))
            for (var e = 0; e < map.EdgeCount; e++)
            {
                if (!map.Exists(e) || map.CountOn(e) is 0) continue;
                var n = map.CountOn(e);
                var bands = Enumerable.Range(0, n).Select(i => map.Crossing(2 * e, i).Band).ToList();
                if (!Tight(map, e, bands)) continue;
                Wear(layer, Pt.Lerp(map.Origin(2 * e).At, map.Target(2 * e).At, 0.5), 1);
                // Those that have had to make way least, until the rest fit.
                foreach (var band in bands.OrderBy(b => b.Owner is BandRoute r ? r.Net.Lost : 0).ThenByDescending(b => b.Net, StringComparer.OrdinalIgnoreCase).ToList())
                {
                    give.Add((BandRoute)band.Owner);
                    bands.Remove(band);
                    if (!Tight(map, e, bands)) break;
                }
            }
        // And between corners and the walls facing them.
        foreach (var (layer, map) in _maps.OrderBy(m => m.Key))
            for (var h = 0; h < 2 * map.EdgeCount; h++)
            {
                if (!map.Exists(h >> 1) || !map.IsFace(h) || !Barred(map, h >> 1) || RoomPast(map, h) >= -2) continue;
                int across = map.Next(h), side = map.Next(across);
                Wear(layer, CopperShape.Closest(map.Apex(h).At, map.Origin(h).At, map.Target(h).At), 1);
                give.Add((BandRoute)Enumerable.Range(0, map.CountOn(side >> 1)).Select(i => map.Crossing(side, i)).Where(n => map.Partner(n, side)?.Edge == across >> 1)
                    .Select(n => n.Band).Concat(map.BandAlong(h >> 1) is { } lies ? [lies] : []).OrderBy(b => ((BandRoute)b.Owner).Net.Lost).ThenByDescending(b => b.Net, StringComparer.OrdinalIgnoreCase).First().Owner);
            }
        return give.ToList();
    }

    // ----- Pulling tight -----

    // Every band at its exact place, from those nearest what they bend round outwards: each keeps clear of the corners the one
    // inside it really has.
    private List<(BandRoute Route, Wiring Wiring)> PullTight(IEnumerable<BandRoute> routes)
    {
        var all = routes.ToList();
        while (true)
        {
            var wirings = Pull(all);
            // What was on the board gives way where the new tracks press on it, or have no room beside it; and so on from there.
            var pressed = all.Any(r => r.Rigid is not null) ? Pressed(wirings) : [];
            if (pressed.Count == 0) return wirings;
            foreach (var route in pressed) (route.Was, route.Rigid) = (route.Rigid, null);
        }
    }

    private HashSet<BandRoute> Pressed(List<(BandRoute Route, Wiring Wiring)> all)
    {
        var pressed = new HashSet<BandRoute>();
        var index = new ShapeIndex(LayoutBoard.Millimetre);
        var owner = new Dictionary<CopperShape, BandRoute>(ReferenceEqualityComparer.Instance);
        foreach (var (route, wiring) in all) foreach (var s in wiring.Shapes) { index.Add(s); owner[s] = route; }
        foreach (var (route, wiring) in all.Where(a => a.Route.Rigid is null))
        {
            var cramped = false;
            foreach (var s in wiring.Shapes)
            {
                cramped |= Hits(s, _board.Index) || Hits(s, _routed) || OffBoard(s);
                foreach (var other in index.Near(s, _rules.LargestClearance).ToList())
                {
                    if (Same(other.Net, s.Net) || CopperShape.Gap(s, other, _rules.Clearance(s, other)).Gap >= _rules.Clearance(s, other) - 2) continue;
                    if (owner[other].Rigid is not null) pressed.Add(owner[other]);
                    else cramped = true;
                }
            }
            if (!cramped) continue;
            foreach (var band in route.Legs)
            {
                var map = _maps[band.Look.Layer];
                foreach (var gate in Gates(map, band))
                    for (var i = 0; i < map.CountOn(gate.Half >> 1); i++)
                        if (map.Crossing(gate.Half, i).Band.Owner is BandRoute { Rigid: not null } beside) pressed.Add(beside);
            }
        }
        return pressed;
    }

    private List<(BandRoute Route, Wiring Wiring)> Pull(List<BandRoute> all)
    {
        var made = new Dictionary<Sketch.Band, List<Pt>>(ReferenceEqualityComparer.Instance);
        foreach (var route in all.Where(r => r.Rigid is not null)) foreach (var (band, points) in route.Shape) made[band] = points;
        foreach (var layer in all.SelectMany(r => r.Legs.Select(l => l.Look.Layer)).Distinct().Order().ToList())
        {
            var map = _maps[layer];
            var gatesOf = new Dictionary<Sketch.Band, List<Gate>>(ReferenceEqualityComparer.Instance);
            var inside = new Dictionary<Sketch.Band, HashSet<Sketch.Band>>(ReferenceEqualityComparer.Instance);   // those between each and what it bends round
            foreach (var band in all.Where(r => r.Rigid is null).SelectMany(r => r.Legs.Where(l => l.Look.Layer == layer)))
            {
                var gates = Gates(map, band);
                var pegs = Pegs(map, band, gates, made);
                TautPath.Find(band.First.Vertex!.At, band.Last.Vertex!.At, pegs, out var bends);
                gatesOf[band] = gates;
                var between = inside[band] = new HashSet<Sketch.Band>(ReferenceEqualityComparer.Instance);
                if (gates.Count > 0) foreach (var k in bends)
                {
                    var (h, i, _) = gates[pegs[k].Gate];
                    if (pegs[k].At == map.Origin(h).At) while (--i >= 0) between.Add(map.Crossing(h, i).Band);
                    else if (pegs[k].At == map.Target(h).At) while (++i < map.CountOn(h >> 1)) between.Add(map.Crossing(h, i).Band);
                }
                foreach (var k in bends)
                    for (var g = Math.Max(0, pegs[k].Gate - 1); g <= pegs[k].Gate && g < gates.Count; g++)
                        foreach (var (other, side, _) in Lying(map, band, gates, g)) if (side == pegs[k].Side) between.Add(other);
                between.Remove(band);
            }
            // Where two are each inside the other, at different places, the one with fewer inside it goes first.
            var left = gatesOf.Keys.OrderBy(b => inside[b].Count == 0 ? 1 : 0).ThenBy(b => inside[b].Count).ThenBy(b => gatesOf[b].Count).ThenBy(b => b.Net, StringComparer.OrdinalIgnoreCase).ToList();
            var order = new List<Sketch.Band>();
            while (left.Count > 0)
            {
                var band = left.MinBy(b => inside[b].Count(o => !made.ContainsKey(o)))!;
                left.Remove(band);
                order.Add(band);
                made[band] = Tidy(TautPath.Find(band.First.Vertex!.At, band.Last.Vertex!.At, Pegs(map, band, gatesOf[band], made)));
            }
            // One that has got its place before another that came nearer than it could know moves over, if it can.
            for (var again = 0; again < 3; again++)
            {
                var near = TooClose(gatesOf.Keys);
                if (near.Count == 0) break;
                // And those that go round one that did.
                var moved = near.ToHashSet<Sketch.Band>(ReferenceEqualityComparer.Instance);
                foreach (var band in order)
                {
                    if (!moved.Contains(band) && !inside[band].Overlaps(moved)) continue;
                    moved.Add(band);
                    made[band] = Tidy(TautPath.Find(band.First.Vertex!.At, band.Last.Vertex!.At, Pegs(map, band, gatesOf[band], made, o => inside.TryGetValue(o, out var within) && within.Contains(band) && !inside[band].Contains(o)), Math.Pow(0.5, again + 1)));
                }
            }
        }
        List<Sketch.Band> TooClose(IEnumerable<Sketch.Band> bands)
        {
            var near = new List<Sketch.Band>();
            var index = new ShapeIndex(LayoutBoard.Millimetre);
            var owner = new Dictionary<CopperShape, Sketch.Band>(ReferenceEqualityComparer.Instance);
            foreach (var band in bands)
            {
                var clear = true;
                var pieces = made[band].Zip(made[band].Skip(1), (a, b) => new CopperShape { Source = band.Look.Source, Kind = band.Look.Kind, Layer = band.Look.Layer, Net = band.Net, Lines = [(a, b)], Radius = band.Width / 2 }.Measure()).ToList();
                foreach (var s in pieces)
                    foreach (var other in index.Near(s, _rules.LargestClearance))
                    {
                        if (Same(other.Net, s.Net) || CopperShape.Gap(s, other, _rules.Clearance(s, other)).Gap >= _rules.Clearance(s, other) - 2) continue;
                        clear = false;
                        if (!near.Contains(owner[other])) near.Add(owner[other]);
                    }
                if (!clear) near.Add(band);
                foreach (var s in pieces) { index.Add(s); owner[s] = band; }
            }
            return near;
        }

        return all.Select(route =>
        {
            if (route.Rigid is { } there) return (route, there);
            var wiring = new Wiring { Net = route.Net.Plan };
            foreach (var band in route.Legs) if (made[band].Count > 1) wiring.Runs.Add((band.Look.Layer, made[band], band.Width));
            foreach (var s in route.ViaShapes) wiring.Vias.Add((RoutedVia)s.Source);
            Shape(wiring);
            return (route, wiring);
        }).ToList();
    }

    // A place where a band crosses an edge: the half-edge as met from the triangle it leaves, and how manieth of those crossing it is.
    private readonly record struct Gate(int Half, int Index, List<(int Half, int Side)> Beyond);

    private List<Gate> Gates(Sketch map, Sketch.Band band)
    {
        var gates = new List<Gate>();
        for (var n = band.First.Next!; n.Next is not null; n = n.Next)
        {
            var h = 2 * n.Edge;
            if (!ReferenceEquals(map.Partner(n, h), n.Prev)) h ^= 1;
            var i = 0;
            while (!ReferenceEquals(map.Crossing(h, i), n)) i++;
            // What lies just beyond the sides of the triangles before and after it that are not crossed.
            var beyond = new List<(int, int)>();
            if (n.Prev!.Edge < 0) { Look(map.Next(h), 1); Look(map.Next(map.Next(h)), -1); }
            int p = map.Next(h ^ 1), q = map.Next(p);
            if (p >> 1 != n.Next.Edge) Look(p, -1);
            if (q >> 1 != n.Next.Edge) Look(q, 1);
            void Look(int side, int way)
            {
                // Unless there are tracks between that go past it.
                if (!map.IsFace(side ^ 1)) return;
                var count = map.CountOn(side >> 1);
                if (count == 0 || Enumerable.Range(0, count).Any(k => map.Partner(map.Crossing(side, k), side ^ 1)?.Vertex is not null)) beyond.Add((side ^ 1, way));
            }
            gates.Add(new Gate(h, i, beyond));
        }
        return gates;
    }

    // Where along its course a band crosses each of its edges: the number of the piece and how far along that.
    private static List<(Sketch.Node Node, double At)> Along(Sketch map, Sketch.Band band, List<Pt> points)
    {
        var along = new List<(Sketch.Node, double)>();
        double at = 0;
        for (var n = band.First.Next!; n.Next is not null; n = n.Next)
        {
            Pt a = map.Origin(2 * n.Edge).At, b = map.Target(2 * n.Edge).At;
            var best = (Off: double.MaxValue, At: at);
            for (var i = (int)at; i + 1 < points.Count; i++)
            {
                var (off, on, _) = CopperShape.SegmentDistance(points[i], points[i + 1], a, b);
                var length = Distance(points[i], points[i + 1]);
                var here = i + (length > 0 ? Distance(points[i], on) / length : 0);
                if (off >= best.Off - 1 || here < at - 1e-6) continue;
                best = (off, here);
                if (off < 1) break;
            }
            at = Math.Max(at, best.At);
            along.Add((n, at));
        }
        return along;
    }

    // The bands that lie along those sides of the triangle after a gate, and of the one before the first, that a band does not cross:
    // on which side of it they are, and whether the gate after that is at the same triangle.
    private static IEnumerable<(Sketch.Band Other, int Side, bool Later)> Lying(Sketch map, Sketch.Band band, List<Gate> gates, int g)
    {
        var h = gates[g].Half;
        if (g == 0 && map.IsFace(h))
        {
            if (map.BandAlong(map.Next(h) >> 1) is { } a && !ReferenceEquals(a, band)) yield return (a, 1, false);
            if (map.BandAlong(map.Next(map.Next(h)) >> 1) is { } b && !ReferenceEquals(b, band)) yield return (b, -1, false);
        }
        if (!map.IsFace(h ^ 1)) yield break;
        var right = map.Next(h ^ 1);
        if (map.BandAlong(right >> 1) is { } c && !ReferenceEquals(c, band)) yield return (c, -1, g + 1 < gates.Count);
        if (map.BandAlong(map.Next(right) >> 1) is { } d && !ReferenceEquals(d, band)) yield return (d, 1, g + 1 < gates.Count);
    }

    // What a band has to keep from, in the order it passes: the points of the map with room for what runs between, and the corners
    // of the nearest bands beside it that have their place already.
    // Those that yield to it do not count: they come to where it leaves them room.
    private List<TautPath.Peg> Pegs(Sketch map, Sketch.Band band, List<Gate> gates, Dictionary<Sketch.Band, List<Pt>> made, Func<Sketch.Band, bool>? yields = null)
    {
        var pegs = new List<TautPath.Peg>();
        // The corners of the bands beside it, each with the gate it is nearest to.
        var corners = new List<(int Gate, int Order, Pt At, double Distance, int Side)>();
        double Off(int gate, Pt p) => Distance(CopperShape.Closest(p, map.Origin(gates[gate].Half).At, map.Target(gates[gate].Half).At), p);
        var placed = new bool[2, gates.Count];       // whether one beside it on that side has its place there
        for (var way = 0; way < 2; way++)
        {
            var beside = new Dictionary<Sketch.Band, Dictionary<Sketch.Node, (int Gate, double Distance)>>(ReferenceEqualityComparer.Instance);
            for (var g = 0; g < gates.Count; g++)
            {
                // The far end of the half-edge is on the left.
                var (n, step, last, distance) = (map.CountOn(gates[g].Half >> 1), way == 0 ? 1 : -1, band, 0.0);
                for (var i = gates[g].Index + step; i >= 0 && i < n; i += step)
                {
                    var next = map.Crossing(gates[g].Half, i).Band;
                    distance += Apart(last.Look, last.Width, next.Look, next.Width);
                    last = next;
                    if (!made.ContainsKey(next) || yields?.Invoke(next) == true) continue;
                    placed[way, g] = true;
                    if (Same(next.Net, band.Net)) continue;       // what is beyond its own counts for it too
                    if (!beside.TryGetValue(next, out var at)) beside[next] = at = new(ReferenceEqualityComparer.Instance);
                    at[map.Crossing(gates[g].Half, i)] = (g, distance);
                    break;
                }
            }
            // Only where the two run side by side: a corner between two crossings counts if this one is next to it at either.
            foreach (var (other, at) in beside)
            {
                var points = made[other];
                var along = Along(map, other, points);
                for (var (c, k) = (1, 0); c < points.Count - 1; c++)
                {
                    while (k < along.Count && along[k].At <= c) k++;
                    var before = k > 0 && at.TryGetValue(along[k - 1].Node, out var b) ? b : (Gate: -1, Distance: 0.0);
                    var after = k < along.Count && at.TryGetValue(along[k].Node, out var a) ? a : (Gate: -1, Distance: 0.0);
                    if (before.Gate < 0 && after.Gate < 0) continue;
                    var (gate, distance) = after.Gate < 0 || before.Gate >= 0 && Off(before.Gate, points[c]) <= Off(after.Gate, points[c]) ? before : after;
                    var node = gate == before.Gate ? along[k - 1].Node : along[k].Node;
                    var same = ReferenceEquals(map.Partner(node, gates[gate].Half), node.Prev);
                    corners.Add((gate, same ? c : -c, points[c], distance, way == 0 ? 1 : -1));
                }
            }
        }
        // One that lies along a side of a triangle this one goes through is beside it too, unless another is between.
        for (var g = 0; g < gates.Count; g++)
            foreach (var (other, side, later) in Lying(map, band, gates, g))
            {
                var way = side > 0 ? 0 : 1;
                if (placed[way, g] || later && placed[way, g + 1] || !made.TryGetValue(other, out var points) || yields?.Invoke(other) == true || Same(other.Net, band.Net)) continue;
                Pt left = map.Target(gates[g].Half).At, right = map.Origin(gates[g].Half).At;
                var along = (points[^1].X - points[0].X) * (right.Y - left.Y) + (points[^1].Y - points[0].Y) * (left.X - right.X) > 0;
                var distance = Apart(band.Look, band.Width, other.Look, other.Width);
                for (var c = 1; c < points.Count - 1; c++)
                    corners.Add((later && Off(g + 1, points[c]) < Off(g, points[c]) ? g + 1 : g, along ? c : -c, points[c], distance, side));
            }
        if (gates.Count == 0 && map.EdgeBetween(band.First.Vertex!, band.Last.Vertex!) is var straight and >= 0)
        {
            // Straight along an edge: between the corners on either side of it.
            var middle = Pt.Lerp(map.Origin(straight).At, map.Target(straight).At, 0.5);
            for (var way = 1; way >= -1; way -= 2)
                if (Aside(map, way > 0 ? straight : straight ^ 1, band.Look, band.Width) is { Needs: > 0 } aside)
                {
                    var c = map.Apex(way > 0 ? straight : straight ^ 1).At;
                    pegs.Add(new TautPath.Peg(c, aside.Needs, way, new Pt(2 * middle.X - c.X, 2 * middle.Y - c.Y), 0));
                }
            return pegs;
        }
        var byGate = corners.ToLookup(c => c.Gate);
        bool Ends(Sketch.Vertex v) => ReferenceEquals(v, band.First.Vertex) || ReferenceEquals(v, band.Last.Vertex);
        for (var g = 0; g < gates.Count; g++)
        {
            var (h, i, beyond) = gates[g];
            Pt left = map.Target(h).At, right = map.Origin(h).At;
            var stacks = Stacks(map, h >> 1);
            var n = stacks.FromStart.Length;
            var (fromRight, fromLeft) = (h & 1) == 0 ? (stacks.FromStart[i], stacks.FromEnd[n - 1 - i]) : (stacks.FromEnd[i], stacks.FromStart[n - 1 - i]);
            var spare = Distance(left, right) - fromLeft - fromRight;
            // What a band in its place goes round is that band's business.
            if (placed[0, g]) fromLeft = Keep(map.Target(h), band.Look, band.Width);
            if (placed[1, g]) fromRight = Keep(map.Origin(h), band.Look, band.Width);
            // Its own copper too, though it may touch that: others may be on the other side of it.
            if (!Ends(map.Target(h))) pegs.Add(new TautPath.Peg(left, fromLeft, 1, right, g, Spare: spare));
            if (!Ends(map.Origin(h))) pegs.Add(new TautPath.Peg(right, fromRight, -1, left, g, Spare: spare));
            // In the order they come along the way through the gate.
            var on = new Pt(right.Y - left.Y, left.X - right.X);
            var (ours, theirs) = (new Queue<(int, int, Pt At, double Distance, int Side)>(byGate[g].Where(c => c.Side > 0).OrderBy(c => c.Order)), new Queue<(int, int, Pt At, double Distance, int Side)>(byGate[g].Where(c => c.Side < 0).OrderBy(c => c.Order)));
            while (ours.Count + theirs.Count > 0)
            {
                var c = theirs.Count == 0 || ours.Count > 0 && ours.Peek().At is var p && theirs.Peek().At is var q && p.X * on.X + p.Y * on.Y <= q.X * on.X + q.Y * on.Y ? ours.Dequeue() : theirs.Dequeue();
                pegs.Add(new TautPath.Peg(c.At, c.Distance, c.Side, c.Side > 0 ? right : left, g, true));
            }
            foreach (var (own, way) in new[] { (map.Target(h), 1), (map.Origin(h), -1) })
            {
                // It may touch its own copper there, but not go near what is just beyond.
                if (Keep(own, band.Look, band.Width) > 0) continue;
                foreach (var spoke in map.Around(own))
                    if (map.Target(spoke) is var near && Keep(near, band.Look, band.Width) is var keep && keep > Distance(own.At, near.At) && !ReferenceEquals(near, map.Target(h)) && !ReferenceEquals(near, map.Origin(h)))
                        pegs.Add(new TautPath.Peg(near.At, keep, way, null, g));
            }
            foreach (var b in beyond)
            {
                // Past what runs between that and the side.
                var (vertex, keep) = (map.Apex(b.Half), Over(map, b.Half, band.Look, band.Width));
                if (keep <= 0) continue;
                // On the side it is passed on, if it is, just before or after.
                var side = b.Side;
                for (var d = 1; d < gates.Count; d++)
                {
                    if (g - d >= 0 && SideAt(g - d) is var s and not 0 || g + d < gates.Count && (s = SideAt(g + d)) != 0) { side = s; break; }
                }
                pegs.Add(new TautPath.Peg(vertex.At, keep, side, null, g));
                int SideAt(int at) => ReferenceEquals(map.Target(gates[at].Half), vertex) ? 1 : ReferenceEquals(map.Origin(gates[at].Half), vertex) ? -1 : 0;
            }
        }
        return pegs;
    }

    // The routes too near something once pulled tight, with how often. Makes those places dearer.
    private Dictionary<BandRoute, int> TooNear(List<(BandRoute Route, Wiring Wiring)> all)
    {
        var bad = new Dictionary<BandRoute, int>();
        var pairs = new Dictionary<(BandRoute A, BandRoute B), (int Count, int Layer, Pt At)>();
        var index = new ShapeIndex(LayoutBoard.Millimetre);
        var owner = new Dictionary<CopperShape, BandRoute>(ReferenceEqualityComparer.Instance);
        void Count(BandRoute route, int layer, Pt at)
        {
            bad[route] = bad.GetValueOrDefault(route) + 1;
            Wear(layer, at, 0.5 + route.Net.Lost);
        }
        foreach (var (route, wiring) in all)
            foreach (var s in wiring.Shapes)
            {
                if (Hits(s, _board.Index) || Hits(s, _routed) || OffBoard(s))
                    Count(route, s.Layer, Middle(s));
                foreach (var other in index.Near(s, _rules.LargestClearance))
                {
                    if (Same(other.Net, s.Net)) continue;
                    var required = _rules.Clearance(s, other);
                    var (gap, at) = CopperShape.Gap(s, other, required);
                    if (gap >= required - 2) continue;
                    pairs[(route, owner[other])] = (pairs.GetValueOrDefault((route, owner[other])).Count + 1, s.Layer, at);
                }
                index.Add(s);
                owner[s] = route;
            }
        // Of two that are too near each other it is enough that one goes: the one that is so with the most.
        foreach (var pair in pairs.Keys.Where(p => bad.ContainsKey(p.A) || bad.ContainsKey(p.B)).ToList()) pairs.Remove(pair);
        while (pairs.Count > 0)
        {
            var worst = pairs.Keys.SelectMany(p => new[] { p.A, p.B }).GroupBy(r => r).OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Net.Lost).ThenBy(g => g.Key.Net.Plan.Net, StringComparer.OrdinalIgnoreCase).First().Key;
            foreach (var (pair, (_, layer, at)) in pairs.Where(p => ReferenceEquals(p.Key.A, worst) || ReferenceEquals(p.Key.B, worst)).ToList())
            {
                Count(worst, layer, at);
                pairs.Remove(pair);
            }
        }
        return bad;
    }

    // Turns a net's tracks to straight and diagonal ones wherever there is room, at no more than a little length.
    private void Square(NetPlan net)
    {
        foreach (var route in net.Routes.Where(r => r.Originals is null).ToList())
        {
            foreach (var s in route.Shapes) _routed.Remove(s);
            for (var i = 0; i < route.Runs.Count; i++) route.Runs[i] = route.Runs[i] with { Points = Square(net, route.Runs[i].Layer, route.Runs[i].Points, route.Runs[i].Width) };
            Shape(route);
            foreach (var s in route.Shapes) _routed.Add(s);
        }
    }

    private List<Pt> Square(NetPlan net, int layer, List<Pt> points, double width)
    {
        var result = new List<Pt> { points[0] };
        for (var i = 0; i < points.Count - 1;)
        {
            var next = i + 1;
            List<Pt> way = [];
            for (var j = points.Count - 1; j > i && way.Count == 0; j--)
            {
                double length = 0;
                for (var k = i; k < j; k++) length += Distance(points[k], points[k + 1]);
                if (Steps(points[i], points[j], result.Count > 1 ? result[^2] : null, j + 1 < points.Count ? points[j + 1] : null, length * 1.09 + 1, j == i + 1 ? 3 : 0) is not { } steps) continue;
                // One in a bus stays on its path but for the corners.
                if (net.Bus is { Path.Length: > 0 } bus && Off(steps.Prepend(points[i]).Append(points[j])) > Off(points.Skip(i).Take(j - i + 1)) + 0.2 * length) continue;
                (next, way) = (j, steps);
                double Off(IEnumerable<Pt> line) => line.Zip(line.Skip(1)).Sum(s => bus.Off(s.First, s.Second));
            }
            result.AddRange(way);
            result.Add(points[next]);
            i = next;
        }
        return Tidy(result);

        // The corners between two points, by one straight and one diagonal piece, or by several such steps.
        List<Pt>? Steps(Pt a, Pt b, Pt? before, Pt? after, double most, int depth)
        {
            var d = b - a;
            var diagonal = Math.Min(Math.Abs(d.X), Math.Abs(d.Y));
            var slant = new Pt(Math.Sign(d.X) * diagonal, Math.Sign(d.Y) * diagonal);
            foreach (var c in new[] { a + slant, b - slant })
            {
                if (Distance(a, c) + Distance(c, b) > most) continue;
                Pt first = Distance(a, c) < 1 ? b : c, last = Distance(c, b) < 1 ? a : c;
                if (before is { } p && Sharp(p, a, first) || after is { } q && Sharp(last, b, q)) continue;
                if (Free(net, layer, a, c, width, true) && Free(net, layer, c, b, width, true)) return Distance(a, c) < 1 || Distance(c, b) < 1 ? [] : [c];
            }
            if (depth == 0 || Distance(a, b) < 8 * width) return null;
            var middle = (a + b) * 0.5;
            if (Steps(a, middle, before, null, most, depth - 1) is not { } one) return null;
            if (Steps(middle, b, one.Count > 0 ? one[^1] : a, after, most, depth - 1) is not { } two) return null;
            return [.. one, middle, .. two];
        }
        static bool Sharp(Pt a, Pt b, Pt c) => (b.X - a.X) * (c.X - b.X) + (b.Y - a.Y) * (c.Y - b.Y) < -1;
    }
}
