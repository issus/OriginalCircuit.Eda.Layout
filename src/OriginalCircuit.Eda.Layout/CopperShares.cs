namespace OriginalCircuit.Eda.Layout;

// Divides layers between nets that are each to have one area of copper. First a tree is laid through the places of each net, as
// wide as it has to be; where trees want the same ground they bid for it round by round, until each has a way of its own. Then
// all grow from their trees until they meet. What cannot be reached without crossing another is told, not forced.
internal sealed class CopperShares
{
    // A net on one layer, and the places its copper is to join. What it got is told below.
    internal sealed class Claim
    {
        public required string Net { get; init; }
        public required int Number { get; init; }                   // the same for all claims of a net
        public required int[] Slots { get; init; }                  // the layers it may be on, of which it gets one
        public required double Radius { get; init; }                // half the width it needs, in squares
        public double Reach { get; init; } = double.PositiveInfinity;   // how far it may grow from its tree, in squares
        public List<Place> Places { get; init; } = [];

        public int Slot = -1;
        public HashSet<int> Tree = [];
        public List<Place> Missed = [];
    }

    internal sealed record Place(Pt At, int[][] Squares);           // by layer: the squares of which one is enough

    private const float Closed = float.PositiveInfinity;
    private readonly double _cell;
    private readonly Pt _origin;
    private readonly int _width, _height, _area;
    private readonly float[][] _ground;                             // what a square costs by itself
    private readonly int[][] _only;                                 // the one net that may be there; 0 for any
    private readonly int[][] _trees, _wide;                         // how many trees go through a square, and how many need it for their width
    private readonly float[][] _past;                               // what was fought over before
    private readonly float[] _cost;
    private readonly int[] _from, _seen;
    private readonly PriorityQueue<int, float> _open = new();
    private int _look;

    public CopperShares(Pt low, Pt high, double cell, int layers)
    {
        (_cell, _origin) = (cell, low);
        _width = Math.Max(1, (int)Math.Ceiling((high.X - low.X) / cell));
        _height = Math.Max(1, (int)Math.Ceiling((high.Y - low.Y) / cell));
        _area = _width * _height;
        T[][] Maps<T>() => Enumerable.Range(0, layers).Select(_ => new T[_area]).ToArray();
        (_ground, _only, _trees, _wide, _past, Owner) = (Maps<float>(), Maps<int>(), Maps<int>(), Maps<int>(), Maps<float>(), Maps<int>());
        foreach (var map in _ground) Array.Fill(map, 1);
        foreach (var map in Owner) Array.Fill(map, -1);
        (_cost, _from, _seen) = (new float[_area], new int[_area], new int[_area]);
    }

    // By layer and square: the claim that has it, or -1.
    public int[][] Owner { get; }

    public double Cell => _cell;

    // ----- What is there -----

    public Pt Middle(int square) => new(_origin.X + (square % _width + 0.5) * _cell, _origin.Y + (square / _width + 0.5) * _cell);

    // The squares whose middle is in a box.
    public IEnumerable<int> In(double minX, double minY, double maxX, double maxY)
    {
        int x0 = Math.Max(0, (int)Math.Ceiling((minX - _origin.X) / _cell - 0.5)), x1 = Math.Min(_width - 1, (int)Math.Floor((maxX - _origin.X) / _cell - 0.5));
        int y0 = Math.Max(0, (int)Math.Ceiling((minY - _origin.Y) / _cell - 0.5)), y1 = Math.Min(_height - 1, (int)Math.Floor((maxY - _origin.Y) / _cell - 0.5));
        for (var y = y0; y <= y1; y++)
            for (var x = x0; x <= x1; x++) yield return y * _width + x;
    }

    // The squares whose middle is within reach of a shape's copper.
    public IEnumerable<int> Near(CopperShape s, double reach)
    {
        foreach (var square in In(s.MinX - reach, s.MinY - reach, s.MaxX + reach, s.MaxY + reach))
        {
            var at = Middle(square);
            if (CopperShape.Gap(new CopperShape { Source = this, Kind = Enums.PcbScopeTest.Via, Layer = s.Layer, Lines = [(at, at)] }.Measure(), s, reach + 1).Gap <= reach) yield return square;
        }
    }

    // The square a place is in, or the nearest one.
    public int At(Pt p) => Math.Clamp((int)Math.Floor((p.Y - _origin.Y) / _cell), 0, _height - 1) * _width + Math.Clamp((int)Math.Floor((p.X - _origin.X) / _cell), 0, _width - 1);

    public void Shut(int slot, int square) => _ground[slot][square] = Closed;

    // Makes a square dearer to lead a tree through, though not to grow into.
    public void Toll(int slot, int square, float cost) => _ground[slot][square] = Math.Max(_ground[slot][square], cost);

    // Keeps a square for one net. One that two nets want this way is for neither.
    public void Reserve(int slot, int square, int number)
    {
        ref var only = ref _only[slot][square];
        if (only == 0 || only == number) only = number;
        else only = -1;
    }

    // Gives a square to a net whatever else is near it, as it has copper there.
    public void Give(int slot, int square, int number) => _only[slot][square] = number;

    private bool Allows(int slot, int square, Claim claim) => !float.IsPositiveInfinity(_ground[slot][square]) && (_only[slot][square] is 0 || _only[slot][square] == claim.Number);

    // ----- The trees -----

    public void Share(IReadOnlyList<Claim> claims, int rounds, CancellationToken cancellation = default)
    {
        var least = claims.Count == 0 ? 0 : claims.Min(c => c.Radius);
        for (var round = 0; round < rounds; round++)
        {
            cancellation.ThrowIfCancellationRequested();
            var pressure = 2f * (round + 1);
            var again = round == 0 ? claims.ToList() : claims.Where(IsFoughtOver).ToList();
            if (again.Count == 0) break;
            foreach (var claim in again)
            {
                Mark(claim, least, -1);
                Lead(claim, pressure, false);
                Mark(claim, least, 1);
            }
            foreach (var claim in claims.Where(IsFoughtOver))
                foreach (var square in claim.Tree)
                    if (_trees[claim.Slot][square] > 1) _past[claim.Slot][square] += 1.5f;
        }
        // Those that are clear of all others have what they want. The rest take what is left, the ones with the most to join first.
        var clash = claims.Where(IsFoughtOver).ToHashSet();
        foreach (var claim in clash) Mark(claim, least, -1);
        foreach (var claim in clash.OrderByDescending(c => c.Places.Count).ThenByDescending(c => c.Radius))
        {
            Lead(claim, 1, true);
            Mark(claim, least, 1);
        }
        Grow(claims);
        Join(claims);
    }

    // Two claims of one net do not mind each other.
    private bool IsFoughtOver(Claim claim) => claim.Slot >= 0 && claim.Tree.Any(s => _trees[claim.Slot][s] > 1);

    private void Mark(Claim claim, double least, int by)
    {
        if (claim.Slot < 0) return;
        foreach (var square in claim.Tree) _trees[claim.Slot][square] += by;
        var reach = (int)Math.Ceiling(claim.Radius + least);
        var near = new HashSet<int>();
        foreach (var square in claim.Tree)
            for (var dy = -reach; dy <= reach; dy++)
                for (var dx = -reach; dx <= reach; dx++)
                {
                    int x = square % _width + dx, y = square / _width + dy;
                    if (dx * dx + dy * dy <= reach * reach && x >= 0 && y >= 0 && x < _width && y < _height) near.Add(y * _width + x);
                }
        foreach (var square in near) _wide[claim.Slot][square] += by;
    }

    // Leads a claim's tree through its places, on the layer where that is cheapest.
    private void Lead(Claim claim, float pressure, bool final)
    {
        (int Slot, HashSet<int> Tree, List<Place> Missed, double Cost) best = (-1, [], claim.Places, double.PositiveInfinity);
        foreach (var slot in claim.Slots)
        {
            var (tree, missed, cost) = Lead(claim, slot, pressure, final);
            cost += missed.Count * 1e6;
            if (cost < best.Cost) best = (slot, tree, missed, cost);
        }
        (claim.Slot, claim.Tree, claim.Missed) = (best.Slot, best.Tree, best.Missed);
        if (claim.Slot < 0) claim.Slot = claim.Slots[0];
    }

    private (HashSet<int> Tree, List<Place> Missed, double Cost) Lead(Claim claim, int slot, float pressure, bool final)
    {
        var goals = new Dictionary<int, List<Place>>();
        foreach (var place in claim.Places)
            foreach (var square in place.Squares[slot])
                if (Allows(slot, square, claim) && !(final && _trees[slot][square] > 0)) (goals.TryGetValue(square, out var there) ? there : goals[square] = []).Add(place);
        var left = goals.Values.SelectMany(p => p).ToHashSet();
        var missed = claim.Places.Where(p => !left.Contains(p)).ToList();
        if (left.Count == 0) return ([], missed, 0);

        // From the place that has the others nearest round it.
        var tree = new HashSet<int>();
        var total = 0.0;
        var first = left.MinBy(p => left.Sum(q => Math.Abs(p.At.X - q.At.X) + Math.Abs(p.At.Y - q.At.Y)))!;
        var start = first.Squares[slot].Where(s => goals.TryGetValue(s, out var g) && g.Contains(first)).MinBy(s => Price(claim, slot, s, pressure, final) + Away(first.At, s) * 0.2);
        Take(start);
        // Each way found starts new ones from all along it. What was looked at before stays good.
        _look++;
        _open.Clear();
        foreach (var square in tree) Reach(square, square, 0);
        while (left.Count > 0)
        {
            var end = -1;
            while (_open.TryDequeue(out var square, out var cost))
            {
                if (cost > _cost[square]) continue;
                if (goals.TryGetValue(square, out var there) && there.Any(left.Contains)) { end = square; total += cost; break; }
                int x = square % _width, y = square / _width;
                if (x > 0) Step(square - 1);
                if (x + 1 < _width) Step(square + 1);
                if (y > 0) Step(square - _width);
                if (y + 1 < _height) Step(square + _width);

                void Step(int to)
                {
                    var price = Price(claim, slot, to, pressure, final);
                    if (!float.IsPositiveInfinity(price)) Reach(to, square, cost + price);
                }
            }
            if (end < 0) break;
            for (var square = end; ;)
            {
                var before = _from[square];
                Take(square);
                if (before == square) break;
                Reach(square, square, 0);
                square = before;
            }
        }
        missed.AddRange(left);
        return (tree, missed, total);

        void Take(int square)
        {
            tree.Add(square);
            if (goals.TryGetValue(square, out var there)) left.ExceptWith(there);
        }
        void Reach(int square, int from, float cost)
        {
            if (_seen[square] == _look && _cost[square] <= cost && !(from == square && _from[square] != square)) return;
            (_seen[square], _cost[square], _from[square]) = (_look, cost, from);
            _open.Enqueue(square, cost);
        }
    }

    private double Away(Pt from, int square)
    {
        var at = Middle(square);
        return (Math.Abs(at.X - from.X) + Math.Abs(at.Y - from.Y)) / _cell;
    }

    private float Price(Claim claim, int slot, int square, float pressure, bool final)
    {
        if (!Allows(slot, square, claim)) return Closed;
        var (trees, wide) = (_trees[slot][square], _wide[slot][square]);
        if (trees > 0) return final ? Closed : _ground[slot][square] * (1 + _past[slot][square]) + trees * 4 * pressure;
        return _ground[slot][square] * (1 + _past[slot][square]) + (wide > 0 ? 2 + pressure / 4 : 0);
    }

    // ----- The areas -----

    // All grow at once, the wider faster, so that each has its width before any has more than that.
    private void Grow(IReadOnlyList<Claim> claims)
    {
        var heap = new PriorityQueue<(int Slot, int Square, int Claim, int From), double>();
        for (var i = 0; i < claims.Count; i++)
            foreach (var square in claims[i].Tree) heap.Enqueue((claims[i].Slot, square, i, square), 0);
        while (heap.TryDequeue(out var at, out _))
        {
            var (slot, square, claim, from) = at;
            if (Owner[slot][square] >= 0) continue;
            Owner[slot][square] = claim;
            int x = square % _width, y = square / _width;
            if (x > 0) Step(square - 1);
            if (x + 1 < _width) Step(square + 1);
            if (y > 0) Step(square - _width);
            if (y + 1 < _height) Step(square + _width);

            void Step(int to)
            {
                if (Owner[slot][to] >= 0 || !Allows(slot, to, claims[claim])) return;
                var away = double.Hypot(to % _width - from % _width, to / _width - from / _width);
                if (away <= Math.Max(claims[claim].Reach, claims[claim].Radius)) heap.Enqueue((slot, to, claim, from), away / claims[claim].Radius);
            }
        }
    }

    // Areas of one net that have met are one.
    private void Join(IReadOnlyList<Claim> claims)
    {
        if (claims.Select(c => c.Number).Distinct().Count() == claims.Count) return;
        var root = Enumerable.Range(0, claims.Count).ToArray();
        int Root(int i) => root[i] == i ? i : root[i] = Root(root[i]);
        foreach (var owner in Owner)
            for (var square = 0; square < _area; square++)
                foreach (var beside in new[] { square % _width + 1 < _width ? square + 1 : square, square + _width < _area ? square + _width : square })
                    if (owner[square] >= 0 && owner[beside] >= 0 && owner[square] != owner[beside] && claims[owner[square]].Number == claims[owner[beside]].Number) root[Root(owner[square])] = Root(owner[beside]);
        foreach (var owner in Owner)
            for (var square = 0; square < _area; square++)
                if (owner[square] >= 0) owner[square] = Root(owner[square]);
    }

    // ----- Their edges -----

    // The edge round each claim's area, its holes left out. Where two areas meet they get the same edge, its steps made straight.
    public Dictionary<int, Pt[]> Outlines(int slot)
    {
        var owner = Owner[slot];
        int Of(int x, int y) => x < 0 || y < 0 || x >= _width || y >= _height ? -1 : owner[y * _width + x];
        var across = _width + 1;

        // Every side between squares of different owners, once each way, with its owner on the left.
        var next = new Dictionary<(int From, int Claim), List<int>>();
        var ways = new Dictionary<int, HashSet<int>>();
        void Side(int a, int b, int left, int right)
        {
            if (left == right) return;
            foreach (var (from, to, claim) in new[] { (a, b, left), (b, a, right) })
            {
                (ways.TryGetValue(from, out var w) ? w : ways[from] = []).Add(to);
                if (claim >= 0) (next.TryGetValue((from, claim), out var n) ? n : next[(from, claim)] = []).Add(to);
            }
        }
        for (var y = 0; y <= _height; y++)
            for (var x = 0; x <= _width; x++)
            {
                if (x < _width) Side(y * across + x, y * across + x + 1, Of(x, y), Of(x, y - 1));
                if (y < _height) Side(y * across + x, (y + 1) * across + x, Of(x - 1, y), Of(x, y));
            }

        var result = new Dictionary<int, Pt[]>();
        var straight = new Dictionary<(int, int, int, double), List<int>>();       // chains by their ends, the first step and how much they give
        foreach (var claim in next.Keys.Select(k => k.Claim).Distinct().ToList())
        {
            var used = new HashSet<(int, int)>();
            List<int>? best = null;
            var size = 0.0;
            foreach (var (from, _) in next.Keys.Where(k => k.Claim == claim).ToList())
                foreach (var to in next[(from, claim)])
                {
                    if (used.Contains((from, to))) continue;
                    var loop = new List<int>();
                    for (int a = from, b = to; used.Add((a, b));)
                    {
                        loop.Add(a);
                        // Where two of its squares touch by a corner, keep to the one the edge is of: as far left as there is a way.
                        var ahead = next[(b, claim)];
                        var on = ahead.Count == 1 ? ahead[0] : ahead.MaxBy(c => Turn(a, b, c));
                        (a, b) = (b, on);
                    }
                    var area = Size(loop);
                    if (area > size) (best, size) = (loop, area);
                }
            if (best is null) continue;
            var smooth = new[] { 2, 0.75 }.Select(slack => Smooth(best, slack)).FirstOrDefault(s => s.Count >= 3 && !Crosses(s));
            result[claim] = (smooth ?? best.Where((v, i) => Turn(best[(i + best.Count - 1) % best.Count], v, best[(i + 1) % best.Count]) != 0).ToList()).Select(At).ToArray();
        }
        return result;

        Pt At(int corner) => new(_origin.X + corner % across * _cell, _origin.Y + corner / across * _cell);
        int Turn(int a, int b, int c) => (b % across - a % across) * (c / across - b / across) - (b / across - a / across) * (c % across - b % across);
        double Size(List<int> loop)
        {
            double sum = 0;
            for (var i = 0; i < loop.Count; i++)
            {
                var (a, b) = (loop[i], loop[(i + 1) % loop.Count]);
                sum += (double)(a % across) * (b / across) - (double)(b % across) * (a / across);
            }
            return sum / 2;
        }

        // Straightens a loop piece by piece, from one corner where three areas meet to the next, so that neighbours agree.
        List<int> Smooth(List<int> loop, double slack)
        {
            var ends = Enumerable.Range(0, loop.Count).Where(i => ways[loop[i]].Count > 2).ToList();
            if (ends.Count == 0)
            {
                // A loop round by itself: the same two corners of it, whichever side looks.
                var a = Enumerable.Range(0, loop.Count).MinBy(i => loop[i]);
                var b = Enumerable.Range(0, loop.Count).MaxBy(i => loop[i]);
                ends = a < b ? [a, b] : [b, a];
            }
            var smooth = new List<int>();
            for (var k = 0; k < ends.Count; k++)
            {
                var chain = new List<int>();
                for (var i = ends[k]; ; i = (i + 1) % loop.Count)
                {
                    chain.Add(loop[i]);
                    if (chain.Count > 1 && i == ends[(k + 1) % ends.Count]) break;
                }
                var (first, last) = ((chain[0], chain[^1], chain[1], slack), (chain[^1], chain[0], chain[^2], slack));
                if (!straight.TryGetValue(first, out var done))
                {
                    done = Straighten(chain, slack);
                    straight[first] = done;
                    straight[last] = Enumerable.Reverse(done).ToList();
                }
                smooth.AddRange(done.Take(done.Count - 1));
            }
            return smooth;
        }

        // Leaves out the corners that are within three quarters of a square of a line past them.
        List<int> Straighten(List<int> chain, double slack)
        {
            var keep = new bool[chain.Count];
            keep[0] = keep[^1] = true;
            var work = new Stack<(int, int)>([(0, chain.Count - 1)]);
            while (work.TryPop(out var piece))
            {
                var (from, to) = piece;
                var (a, b) = (At(chain[from]), At(chain[to]));
                var (worst, far) = (-1, slack * _cell);
                for (var i = from + 1; i < to; i++)
                {
                    var p = At(chain[i]);
                    var away = NetGraph.Length(CopperShape.Closest(p, a, b), p);
                    if (away > far) (worst, far) = (i, away);
                }
                if (worst < 0) continue;
                keep[worst] = true;
                work.Push((from, worst));
                work.Push((worst, to));
            }
            return chain.Where((_, i) => keep[i]).ToList();
        }

        bool Crosses(List<int> loop)
        {
            var points = loop.Select(At).ToArray();
            if (loop.Distinct().Count() < loop.Count) return true;
            for (var i = 0; i < points.Length; i++)
                for (var j = i + 2; j < points.Length; j++)
                {
                    if (i == 0 && j == points.Length - 1) continue;
                    var (a, b, c, d) = (points[i], points[i + 1], points[j], points[(j + 1) % points.Length]);
                    if (Math.Max(a.X, b.X) < Math.Min(c.X, d.X) || Math.Max(c.X, d.X) < Math.Min(a.X, b.X) || Math.Max(a.Y, b.Y) < Math.Min(c.Y, d.Y) || Math.Max(c.Y, d.Y) < Math.Min(a.Y, b.Y)) continue;
                    if (CopperShape.SegmentDistance(a, b, c, d).Item1 < 1) return true;
                }
            return false;
        }
    }
}
