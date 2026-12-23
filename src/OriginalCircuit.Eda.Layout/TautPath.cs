namespace OriginalCircuit.Eda.Layout;

// The shortest way from one point to another that passes given points on given sides, no nearer than given distances: a thread
// pulled tight among pegs.
internal static class TautPath
{
    // A peg: which side of the way it is on (1 left, -1 right), and how far from it to keep. What is across from it, where the way
    // passes between two, tells on which side it was passed when that is not plain from the peg alone. The gate says when it is
    // passed; one that is passed for a while is there at each gate in that time.
    // One that is a corner of something else beside the way (loose) does not lie at the gate itself. Spare is what room there is
    // at the gate beyond what is needed.
    public readonly record struct Peg(Pt At, double Distance, int Side, Pt? Across, int Gate, bool Loose = false, double Spare = double.PositiveInfinity);

    private const double Bend = 50 * Math.PI / 180;     // the most for one corner, unless there is no room for how far those stick out

    private readonly record struct Contact(int From, int To, Pt At, double Distance, int Side, int Peg);

    // The pegs in the order they are passed. The way back is its corners; round a peg it keeps outside the circle.
    public static List<Pt> Find(Pt from, Pt to, IReadOnlyList<Peg> pegs, double finer = 1) => Find(from, to, pegs, out _, finer);

    // Also tells which pegs it bends round.
    public static List<Pt> Find(Pt from, Pt to, IReadOnlyList<Peg> pegs, out List<int> bends, double finer = 1)
    {
        var gates = pegs.Count == 0 ? 0 : pegs[^1].Gate + 1;
        var byGate = new List<int>[gates];
        for (var k = 0; k < pegs.Count; k++) (byGate[pegs[k].Gate] ??= []).Add(k);
        int Far(int k, int step)
        {
            var g = pegs[k].Gate;
            while (g + step >= 0 && g + step < gates && byGate[g + step]?.Any(o => pegs[o].At == pegs[k].At && pegs[o].Side == pegs[k].Side) == true) g += step;
            return g;
        }
        var contacts = Funnel(from, to, pegs, Far, gates);
        Prune();
        var best = (Lack: double.MaxValue, Contacts: contacts);
        for (var step = 0; step < 60; step++)
        {
            var worst = (Amount: 2.0, After: -1, Peg: -1);
            var rounds = contacts.Select((c, i) => i > 0 && i < contacts.Count - 1 ? Round(i) : default).ToList();
            for (var i = 0; i + 1 < contacts.Count; i++)
            {
                var (a, b) = (contacts[i], contacts[i + 1]);
                var (p, q, u) = Tangent(a, b);
                for (var g = Math.Max(0, Math.Min(a.From, b.From)); g <= Math.Min(gates - 1, Math.Max(a.To, b.To)); g++)
                    foreach (var k in byGate[g] ?? [])
                    {
                        if (Same(a, pegs[k]) || Same(b, pegs[k])) continue;
                        // What it passes while it goes round one of the two it does not pass on the straight piece.
                        if (!pegs[k].Loose && pegs[k].Side != a.Side && rounds[i].Passed?.TryGetValue(g, out var gone) == true && gone < rounds[i].Turn - 0.01) continue;
                        if (!pegs[k].Loose && pegs[k].Side != b.Side && rounds[i + 1].Passed?.TryGetValue(g, out var yet) == true && yet > 0.01) continue;
                        // While it is passing one it bends round, what lies across from that need only be far enough away.
                        if (Lack(p, q, u, pegs[k], !pegs[k].Loose && g > a.To && g < b.From) is var lack && lack > worst.Amount) worst = (lack, i, k);
                    }
            }
            if (worst.Amount < best.Lack) best = (worst.Amount, contacts.ToList());
            if (worst.Peg < 0) break;
            var peg = pegs[worst.Peg];
            var contact = new Contact(Far(worst.Peg, -1), Far(worst.Peg, 1), peg.At, peg.Distance, peg.Side, worst.Peg);
            // Round one it bends round already, only wider?
            var there = contacts.FindIndex(c => c.Peg >= 0 && c.Side == peg.Side && c.At == peg.At);
            if (there < 0) there = new[] { worst.After, worst.After + 1 }.FirstOrDefault(i => Covers(peg, contacts[i]), -1);
            // One that is there but in the way before or after its turn is moved.
            if (there >= 0 && there != worst.After && there != worst.After + 1 && contacts[there].Distance >= contact.Distance)
            {
                contacts.RemoveAt(there);
                if (there < worst.After) worst.After--;
                there = -1;
            }
            if (there >= 0) contacts[there] = contact;
            else
            {
                // Where it belongs among what is passed before and after it.
                var place = worst.After + 1;
                while (place > 1 && Before(contact, contacts[place - 1])) place--;
                while (place < contacts.Count - 1 && Before(contacts[place], contact)) place++;
                contacts.Insert(place, contact);
            }
            Prune();
        }
        contacts = best.Contacts;

        // Those it no longer bends round let go.
        void Prune()
        {
            for (var i = 1; i < contacts.Count - 1;)
            {
                if (Round(i).Turn >= -1e-9) { i++; continue; }
                contacts.RemoveAt(i);
                // What is left on both sides of it may be the same one, bent round before and after.
                if (contacts[i - 1].Peg >= 0 && contacts[i].Peg >= 0 && contacts[i - 1].Side == contacts[i].Side && contacts[i - 1].At == contacts[i].At)
                {
                    var (one, two) = (contacts[i - 1], contacts[i]);
                    contacts[i - 1] = (one.Distance >= two.Distance ? one : two) with { From = Math.Min(one.From, two.From), To = Math.Max(one.To, two.To) };
                    contacts.RemoveAt(i);
                }
                i = Math.Max(1, i - 1);
            }
        }

        bool Before(Contact a, Contact b) => a.To < b.From || a.To == b.From && a.From == b.To && a.Side == b.Side && a.Peg >= 0 && b.Peg >= 0 && pegs[a.Peg].Loose && pegs[b.Peg].Loose && a.Peg < b.Peg;

        // How far a contact is gone round in all, and by when each gate it is at is passed: angles from where it is first touched.
        (double Turn, Dictionary<int, double> Passed, List<double> Tight) Round(int i)
        {
            var c = contacts[i];
            Pt u = Tangent(contacts[i - 1], c).Way, v = Tangent(c, contacts[i + 1]).Way;
            var turn = Math.Atan2(Cross(u, v), u.X * v.X + u.Y * v.Y) * c.Side;
            var passed = new Dictionary<int, double>();
            var tight = new List<double>();
            // Where it is touched first is a quarter turn behind the way it comes.
            Pt last = new(c.Side * u.Y, -c.Side * u.X);
            double at = 0, leaves = 0;        // the last but for those it comes to after what it bends round next
            for (var g = c.From; g <= c.To; g++)
            {
                if (byGate[g]?.FirstOrDefault(o => pegs[o].At == c.At && pegs[o].Side == c.Side && pegs[o].Across is not null, -1) is not (>= 0 and var k)) continue;
                var way = Unit(c.At, pegs[k].Across!.Value);
                at += Math.Atan2(Cross(last, way), last.X * way.X + last.Y * way.Y) * c.Side;
                last = way;
                passed[g] = at;
                if (pegs[k].Spare < c.Distance * (1 / Math.Cos(Bend / 2) - 1)) tight.Add(at);
                if (g <= Math.Max(c.From, contacts[i + 1].To)) leaves = at;
            }
            // More than half way round looks like a turn the other way. It leaves somewhere between a quarter turn before the last
            // gate there and half a turn after it.
            if (turn < 0 && passed.Count > 0 && !pegs[c.Peg].Loose && !Clear() && Math.Abs(turn + 2 * Math.PI - leaves - Math.PI / 4) < Math.Abs(turn - leaves - Math.PI / 4)) turn += 2 * Math.PI;
            // Nor is one gone far round that the way would be clear of without.
            if (turn > Math.PI / 2 && Clear()) turn = -1;
            return (turn, passed, tight);

            // Whether the way would be clear of it without going round it at all.
            bool Clear()
            {
                var (p, q, straight) = Tangent(contacts[i - 1], contacts[i + 1]);
                if (straight == default || Cross(straight, new Pt(c.At.X - p.X, c.At.Y - p.Y)) * c.Side < c.Distance - 2) return false;
                // And through the gates there that are not passed while going round the ones before and after.
                foreach (var g in passed.Keys)
                {
                    if (g <= contacts[i - 1].To || g >= contacts[i + 1].From) continue;
                    var z = pegs[byGate[g].First(o => pegs[o].At == c.At && pegs[o].Side == c.Side && pegs[o].Across is not null)].Across!.Value;
                    Pt way = new(z.X - c.At.X, z.Y - c.At.Y), one = new(p.X - c.At.X, p.Y - c.At.Y), two = new(q.X - c.At.X, q.Y - c.At.Y);
                    if (Cross(way, one) * Cross(way, two) > 0 || Cross(straight, new Pt(z.X - p.X, z.Y - p.Y)) * c.Side > 0) return false;
                }
                return true;
            }
        }

        bends = contacts.Skip(1).SkipLast(1).Select(c => c.Peg).ToList();
        var (way, lacks) = (Corners(Bend * finer), 0.0);
        if (contacts.Count > 2)
        {
            lacks = Short(way);
            for (var bend = Bend * finer / 2; lacks > 2 && bend > 0.02; bend /= 2)
                if (Corners(bend) is var other && Short(other) is var less && less < lacks) (way, lacks) = (other, less);
        }
        return way;

        // By how much the corners come nearer to anything than they should.
        double Short(List<Pt> points)
        {
            double most = 0;
            foreach (var peg in pegs)
                if (peg.Distance > 0)
                    for (var i = 0; i + 1 < points.Count; i++) most = Math.Max(most, peg.Distance - CopperShape.SegmentDistance(points[i], points[i + 1], peg.At, peg.At).D);
            return most;
        }

        List<Pt> Corners(double bend)
        {
            var way = new List<Pt> { from };
            for (var i = 1; i < contacts.Count - 1; i++)
            {
                var u = Tangent(contacts[i - 1], contacts[i]).Way;
                var (turn, _, tight) = Round(i);
                var (at, r, side) = (contacts[i].At, contacts[i].Distance, contacts[i].Side);
                // The corners stick out beyond the circle: not where there is no room for it. There it touches.
                var touches = tight.Where(t => t > 0.02 && t < turn - 0.02).Append(turn).Order().ToList();
                double last = 0;
                foreach (var next in touches)
                {
                    if (next - last < 0.02 && next < turn) continue;
                    var corners = Math.Max(1, (int)Math.Ceiling(Math.Abs(next - last) / bend));
                    var each = (next - last) / corners;
                    for (var k = 0; k < corners; k++)
                    {
                        // The corner between two of the tangents, r from the peg.
                        var w = u.Rotate((last + (k + 0.5) * each) * side * 180 / Math.PI);
                        way.Add(new Pt(at.X + side * w.Y * r / Math.Cos(each / 2), at.Y - side * w.X * r / Math.Cos(each / 2)));
                    }
                    last = next;
                }
            }
            way.Add(to);
            return way;
        }
    }

    // The bends of a thread through the gates. From the last bend, what it may head for lies between the way past the nearest peg on
    // the left and that on the right; when the two cross, it bends round the one that is nearer, and goes on from there.
    private static List<Contact> Funnel(Pt from, Pt to, IReadOnlyList<Peg> pegs, Func<int, int, int> far, int gates)
    {
        var contacts = new List<Contact> { new(-1, -1, from, 0, 1, -1) };
        var end = new Contact(gates, gates, to, 0, 1, -1);
        Contact Of(int k) => new(far(k, -1), far(k, 1), pegs[k].At, pegs[k].Distance, pegs[k].Side, k);
        var (left, right) = ((Peg: -1, Way: default(Pt), Far: 0.0), (Peg: -1, Way: default(Pt), Far: 0.0));
        for (var (k, turns) = (0, 0); k <= pegs.Count && turns < 4 * pegs.Count + 10; k++, turns++)
        {
            var apex = contacts[^1];
            int bend;
            if (k == pegs.Count)
            {
                var way = Tangent(apex, end).Way;
                bend = left.Peg >= 0 && Cross(left.Way, way) > 1e-9 ? left.Peg : right.Peg >= 0 && Cross(right.Way, way) < -1e-9 ? right.Peg : -1;
            }
            else
            {
                var peg = pegs[k];
                if (peg.Across is null) continue;
                if (Same(apex, peg)) continue;
                if (peg.At == apex.At || Covers(peg, apex))
                {
                    // Round the wider one instead; what was passed on the way there may be in the way now, but that is seen to later.
                    if (peg.Side == apex.Side && apex.Peg >= 0) contacts[^1] = Of(k);
                    continue;
                }
                var (p, q, way) = Tangent(apex, new Contact(peg.Gate, peg.Gate, peg.At, peg.Distance, peg.Side, k));
                var length = Between(p, q);
                if (way == default) continue;
                // A corner of a neighbour that lies behind is passed already.
                if (peg.Loose && ((peg.At.Y - peg.Across.Value.Y) * way.X - (peg.At.X - peg.Across.Value.X) * way.Y) * peg.Side < 0) continue;
                bend = -1;
                if (peg.Side > 0)
                {
                    if (left.Peg >= 0 && Cross(left.Way, way) > 0) continue;           // farther out than one before it
                    if (right.Peg >= 0 && Cross(right.Way, way) < 0) bend = length < right.Far ? k : right.Peg;
                    else left = (k, way, length);
                }
                else
                {
                    if (right.Peg >= 0 && Cross(right.Way, way) < 0) continue;
                    if (left.Peg >= 0 && Cross(left.Way, way) > 0) bend = length < left.Far ? k : left.Peg;
                    else right = (k, way, length);
                }
            }
            if (bend < 0) continue;
            contacts.Add(Of(bend));
            left = right = (-1, default, 0);
            k = bend;      // look again at all after it
        }
        contacts.Add(end);
        return contacts;
    }

    private static double Cross(Pt a, Pt b) => a.X * b.Y - a.Y * b.X;

    // What keeps clear of one does so of the other as well: the circle round it holds the other's. No line would touch both.
    private static bool Same(Contact c, Peg p) => c.Peg >= 0 && c.Side == p.Side && c.Distance >= p.Distance + Between(c.At, p.At) - 1;
    private static bool Covers(Peg p, Contact c) => c.Peg >= 0 && c.Side == p.Side && p.Distance >= c.Distance + Between(c.At, p.At) - 1;
    private static double Between(Pt a, Pt b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static Pt Unit(Pt a, Pt b)
    {
        double x = b.X - a.X, y = b.Y - a.Y, l = Math.Sqrt(x * x + y * y);
        return l < 1e-9 ? default : new Pt(x / l, y / l);
    }

    // The straight piece from one peg to the next, touching both circles on the sides they are passed. It has a way to go even where
    // there is just enough room between the two and it has no length.
    private static (Pt From, Pt To, Pt Way) Tangent(Contact a, Contact b)
    {
        double x = b.At.X - a.At.X, y = b.At.Y - a.At.Y, l = Math.Sqrt(x * x + y * y);
        if (l < 1e-9) return (a.At, b.At, default);
        var s = Math.Clamp((b.Side * b.Distance - a.Side * a.Distance) / l, -1, 1);
        var c = Math.Sqrt(1 - s * s);
        // Turned right by the angle whose sine is s, so that the pegs come to lie at their distances.
        double ux = (x * c + y * s) / l, uy = (y * c - x * s) / l;
        return (new Pt(a.At.X + a.Side * a.Distance * uy, a.At.Y - a.Side * a.Distance * ux), new Pt(b.At.X + b.Side * b.Distance * uy, b.At.Y - b.Side * b.Distance * ux), new Pt(ux, uy));
    }

    // By how much a straight piece is too near a peg or on its wrong side.
    private static double Lack(Pt p, Pt q, Pt u, Peg peg, bool between)
    {
        if (u == default) return 0;
        var length = (q.X - p.X) * u.X + (q.Y - p.Y) * u.Y;
        double vx = peg.At.X - p.X, vy = peg.At.Y - p.Y, along = vx * u.X + vy * u.Y, off = (u.X * vy - u.Y * vx) * peg.Side;
        // One that is there for its nearness alone does not say which way to go.
        if (peg.Across is null && Math.Abs(off) >= peg.Distance) return 0;
        if (along >= 0 && along <= length) return peg.Distance - off;
        var over = along < 0 ? along : along - length;
        var distance = Math.Sqrt(off * off + over * over);
        if (between && off < 0 && peg.Across is { } z)
        {
            // Past the end of the piece, but passed on the wrong side all the same if the piece does not go between the two.
            double wx = z.X - p.X, wy = z.Y - p.Y, other = (u.X * wy - u.Y * wx) * peg.Side;
            // Unless it is through between them before the piece begins, or only after its end: while going round something.
            Pt on = new((peg.At.Y - z.Y) * peg.Side, (z.X - peg.At.X) * peg.Side);
            var through = (p.X - peg.At.X) * on.X + (p.Y - peg.At.Y) * on.Y > 0 || (q.X - peg.At.X) * on.X + (q.Y - peg.At.Y) * on.Y < 0;
            if (other < 0 && !through) return peg.Distance - off;
        }
        return distance < peg.Distance ? peg.Distance - distance : 0;
    }
}
