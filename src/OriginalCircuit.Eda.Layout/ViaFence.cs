using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>How to fence a line in with vias.</summary>
public sealed record FenceOptions
{
    /// <summary>From via to via along the line; null to take it from <see cref="Frequency"/>.</summary>
    public Coord? Pitch { get; init; }

    /// <summary>The highest frequency to hold in, in gigahertz: the vias are a twentieth of its wavelength in the board apart, or nearer.</summary>
    public double Frequency { get; init; } = 10;

    /// <summary>From the line's edge to the vias' copper; null for the line's width, or the clearance where that is more.</summary>
    public Coord? Gap { get; init; }

    /// <summary>The vias' sizes; null for those of the ground's rule.</summary>
    public StitchOptions? Vias { get; init; }

    /// <summary>
    /// Whether the vias may stand in the poured areas of supplies as closely as beside them. Otherwise at least half of such an area is left
    /// between the holes they make in it, as a row of them would cut it through.
    /// </summary>
    public bool CutSupplies { get; init; }
}

/// <summary>A stretch beside a line with no via for longer than the pitch.</summary>
/// <param name="NetName">The line's net.</param>
/// <param name="From">Where it starts.</param>
/// <param name="To">Where it ends.</param>
/// <param name="Length">How long it is.</param>
/// <param name="Reason">Why no via could be there: what was in the way at the first place tried.</param>
public sealed record FenceGap(string NetName, CoordPoint From, CoordPoint To, Coord Length, string Reason);

/// <summary>The vias of a fence. Nothing is on the board until they are applied.</summary>
/// <param name="Vias">The vias.</param>
/// <param name="Pitch">How far apart they were to be.</param>
/// <param name="Gaps">Where they are farther apart, the longest first.</param>
public sealed record FenceResult(IReadOnlyList<RoutedVia> Vias, Coord Pitch, IReadOnlyList<FenceGap> Gaps)
{
    /// <summary>Puts the vias on the board. Zones are to be poured again after it.</summary>
    /// <param name="board">The board.</param>
    /// <returns>The vias added.</returns>
    public IReadOnlyList<IPcbVia> Apply(IPcbDocument board) => new StitchResult(Vias, []).Apply(board);
}

public sealed partial class ViaStitcher
{
    /// <summary>
    /// Sets a row of ground vias along both sides of nets' tracks and arcs, so that what they carry stays between them. They
    /// join ground copper on the layers round the line, so there is to be some on both sides of it, or a zone to be poured. The two
    /// nets of a differential pair are fenced as one line, on the outside, when both are asked for. Where a line is folded to make it
    /// longer, the fence goes past the folds and not into them.
    /// </summary>
    /// <param name="nets">The nets to fence in.</param>
    /// <param name="ground">The vias' net; null for the ground with the most pads.</param>
    /// <param name="options">Pitch and distance; null for the defaults.</param>
    /// <returns>The vias, and where there are gaps in the fence.</returns>
    /// <exception cref="ArgumentException">There is no ground net and none was named, or the pitch is nothing.</exception>
    public FenceResult Fence(IReadOnlyCollection<string> nets, string? ground = null, FenceOptions? options = null)
    {
        options ??= new FenceOptions();
        ground ??= _board.ByNet.Where(g => _board.Rules.RoleOf(g.Key) == NetRole.Ground).OrderByDescending(g => g.Count(s => s.Source is IPcbPad)).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase).FirstOrDefault()?.Key
            ?? throw new ArgumentException("The board has no ground net: name one.", nameof(ground));
        var (diameter, hole) = SizeOf(ground, options.Vias);
        if (options.Frequency <= 0 || options.Pitch is { } asked && asked <= Coord.Zero) throw new ArgumentException("The pitch and the frequency have to be more than nothing.", nameof(options));
        // A twentieth of the wavelength in the densest dielectric there is.
        var constant = _board.Board.Stackup.Where(l => l.Kind == PcbStackMaterialKind.Dielectric).Select(l => l.DielectricConstant ?? 4.2).DefaultIfEmpty(4.2).Max();
        var pitch = options.Pitch?.ToRaw() ?? 299.792458 / options.Frequency / Math.Sqrt(constant) / 20 * LayoutBoard.Millimetre;
        // Not so near that the holes run together.
        pitch = Math.Max(pitch, diameter.ToRaw() + (_board.Rules.HoleToHole(ground) ?? 0));

        var ring = (diameter - hole).ToRaw() / 2.0;
        var vias = new List<RoutedVia>();
        var gaps = new List<FenceGap>();
        var fenced = nets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in _board.Board.DifferentialPairs.Where(p => fenced.Contains(p.PositiveNetName) && fenced.Contains(p.NegativeNetName)))
            (mates[pair.PositiveNetName], mates[pair.NegativeNetName]) = (pair.NegativeNetName, pair.PositiveNetName);
        // The areas of supplies, poured or to be poured, and how much of each a via takes.
        var supplies = options.CutSupplies ? [] : _board.Shapes.Where(s => s is { Kind: PcbScopeTest.Zone, Net: not null }).SelectMany(s => s.Areas.Select(a => (s.Layer, Net: s.Net!, Area: a))).Concat(_zones)
            .Where(z => _board.Rules.RoleOf(z.Net) == NetRole.Power && !Same(z.Net, ground)).Select(z => (z.Layer, z.Net, z.Area, Hole: diameter.ToRaw() / 2.0 + _board.Rules.Clearance(
                new CopperShape { Source = this, Kind = PcbScopeTest.Via, Layer = z.Layer, Net = ground, Ring = ring }, new CopperShape { Source = z.Area, Kind = PcbScopeTest.Zone, Layer = z.Layer, Net = z.Net }))).ToList();
        foreach (var net in fenced.Order(StringComparer.OrdinalIgnoreCase))
        {
            List<(Pt A, Pt B, double Radius, int Layer, CopperShape Shape)> PiecesOf(string name) =>
                _board.ByNet[name].Where(s => s.Source is IPcbTrack or IPcbArc).SelectMany(s => s.Lines.Select(l => (l.A, l.B, s.Radius, s.Layer, Shape: s))).Where(l => NetGraph.Length(l.A, l.B) > 1).ToList();
            var pieces = PiecesOf(net);
            var other = mates.TryGetValue(net, out var mate) ? PiecesOf(mate) : [];
            foreach (var layer in pieces.GroupBy(p => p.Layer).OrderBy(g => g.Key))
                foreach (var line in Lines(layer.Select(p => (p.A, p.B)).ToList()))
                {
                    var half = layer.Max(p => p.Radius);
                    var via = new CopperShape { Source = this, Kind = PcbScopeTest.Via, Layer = layer.Key, Net = ground, Lines = [(default, default)], Radius = diameter.ToRaw() / 2.0, Ring = ring };
                    var gap = Math.Max(options.Gap?.ToRaw() ?? 2 * half, _board.Rules.Clearance(layer.First().Shape, via));
                    var off = half + gap + diameter.ToRaw() / 2.0;
                    var beside = other.Where(p => p.Layer == layer.Key).Select(p => (p.A, p.B)).ToList();
                    var own = layer.Select(p => (p.A, p.B)).ToList();
                    foreach (var side in new[] { 1, -1 })
                        if (PastFolds(Beside(line, off * side), own, beside, off) is var row)
                            foreach (var (from, to) in Outside(row, beside, off)) Row(net, own, row, off, from, to);
                }
        }
        return new FenceResult(vias, Coord.FromRaw((int)Math.Round(pitch)), gaps.OrderByDescending(g => g.Length.ToRaw()).ToList());

        // The stretches of a row that are not on the inside of a pair, where the other of the two is nearer than the row is to be.
        List<(double From, double To)> Outside(List<Pt> row, List<(Pt A, Pt B)> beside, double off)
        {
            var length = LengthOf(row);
            if (beside.Count == 0) return [(0, length)];
            var found = new List<(double, double)>();
            var step = Math.Max(pitch / 8, 1);
            double? from = null;
            for (double at = 0; ; at = Math.Min(length, at + step))
            {
                var p = Along(row, at);
                var isOut = !beside.Any(l => NetGraph.Length(CopperShape.Closest(p, l.A, l.B), p) < off - 0.01 * LayoutBoard.Millimetre);
                if (isOut) from ??= at;
                if (from is { } start && (!isOut || at >= length))
                {
                    found.Add((start, isOut ? at : at - step));
                    from = null;
                }
                if (at >= length) return found;
            }
        }

        // A row that goes straight past the folds of its line. A fold is where a disc some pitches wide does not get in from outside, and where the
        // way along the row is much longer than straight across; the inside of a bend is only the first.
        List<Pt> PastFolds(List<Pt> row, List<(Pt A, Pt B)> own, List<(Pt A, Pt B)> beside, double off)
        {
            var (length, step, radius) = (LengthOf(row), Math.Max(pitch / 8, 1), Math.Min(2 * pitch, 3 * off));
            bool IsOpen(double at)
            {
                var p = Along(row, at);
                var near = own.Select(l => CopperShape.Closest(p, l.A, l.B)).MinBy(c => NetGraph.Length(c, p));
                var centre = p + (p - near) * (radius / Math.Max(1, NetGraph.Length(near, p)));
                return own.Concat(beside).All(l => NetGraph.Length(CopperShape.Closest(centre, l.A, l.B), centre) > off + 0.95 * radius);
            }
            var past = new List<Pt>();
            var (from, open, free) = (0.0, (double?)null, 0.0);
            for (double at = 0; at <= length; at += step)
            {
                if (!IsOpen(at))
                {
                    var p = Along(row, at);
                    if (own.All(l => NetGraph.Length(CopperShape.Closest(p, l.A, l.B), p) > off - 0.01 * LayoutBoard.Millimetre)) free += step;
                    continue;
                }
                // In a corner the row runs on past where it meets itself. Without that, it is 1.4 times as long as straight across a square one,
                // which is as many radiuses; a fold is deeper, or narrower, or so narrow that there is hardly a row in it.
                if (open is { } last && at - last > 1.5 * step && NetGraph.Length(Along(row, last), Along(row, at)) is var across && across < 2.1 * radius && at - last > 1.6 * across && (free > 1.6 * across || free < 1.2 * across || across < 1.2 * radius))
                {
                    // From where the row is farthest out on one side of the fold to where it is on the other.
                    Pt a = Along(row, last), b = Along(row, at), out1 = new Pt(a.Y - b.Y, b.X - a.X) * (1 / Math.Max(1, across)), inside = Along(row, (last + at) / 2) - a;
                    if (inside.X * out1.X + inside.Y * out1.Y > 0) out1 *= -1;
                    double Out(double s) => Along(row, s) is var p ? p.X * out1.X + p.Y * out1.Y : 0;
                    double begin = last, end = at;
                    while (begin - step / 4 > Math.Max(from, last - 2 * off) && Out(begin - step / 4) > Out(begin) + 1) begin -= step / 4;
                    while (end + step / 4 < Math.Min(length, at + 2 * off) && Out(end + step / 4) > Out(end) + 1) end += step / 4;
                    past.AddRange(Part(row, from, begin));
                    from = end;
                }
                (open, free) = (at, 0);
            }
            past.AddRange(Part(row, from, length));
            return past;
        }

        void Row(string net, List<(Pt A, Pt B)> line, List<Pt> row, double off, double start, double length)
        {
            var step = pitch / 8;
            var last = start;
            string? why = null;
            Pt? before = null;
            // As far on as the pitch allows; where that place will not do, back towards the last one; failing that, the first beyond.
            for (var at = start; at <= length;)
            {
                double? found = null;
                foreach (var d in before is null ? [0.0] : Enumerable.Range(0, 8).Select(k => pitch - k * step))
                {
                    var s = before is null ? at : last + d;
                    if (s > length || before is not null && s <= last || !Try(s)) continue;
                    found = s;
                    break;
                }
                if (found is null)
                    for (var s = before is null ? at + step : last + pitch + step; s <= length && found is null; s += step) if (Try(s)) found = s;
                var next = found ?? length;
                // Straight across: in a corner the row runs on past where it meets itself.
                if (Math.Min(next - last, NetGraph.Length(Along(row, last), Along(row, next))) is var open && open > pitch * 1.01 && why is not null)
                    gaps.Add(new FenceGap(net, Along(row, last).ToCoordPoint(), Along(row, next).ToCoordPoint(), Coord.FromRaw((int)Math.Round(open)), why));
                if (found is null) break;
                var place = Along(row, next);
                vias.Add(Place(place, diameter, hole, ground!));
                (last, before, why, at) = (next, place, null, next);
            }

            bool Try(double s)
            {
                var p = Along(row, s);
                // On the inside of a bend, or where the net comes back, it can be nearer to the line than it should.
                if (line.Any(l => NetGraph.Length(CopperShape.Closest(p, l.A, l.B), p) < off - 0.01 * LayoutBoard.Millimetre)) { why ??= "The line itself is too near there."; return false; }
                // One of a row on the other side, or of another line's, does for both.
                if (Refusal(p.ToCoordPoint(), diameter, hole, ground!, false, null) is { } reason) { why ??= reason; return false; }
                foreach (var (layer, supply, area, reach) in supplies)
                {
                    if (!area.Contains(p)) continue;
                    // As much is to be left on either side of the hole as it takes.
                    var spot = new CopperShape { Source = this, Kind = PcbScopeTest.Via, Layer = layer, Lines = [(p, p)], Radius = reach }.Measure();
                    if (area.GapToEdges(spot, 2 * reach).Gap >= 2 * reach && !vias.Any(v => Pt.Of(v.Location) is var o && area.Contains(o) && NetGraph.Length(o, p) < 4 * reach)) continue;
                    why ??= $"It would cut up {supply}'s area on {_board.LayerName(layer)}.";
                    return false;
                }
                return true;
            }
        }
    }

    // Pieces of track put together to lines, from one end or meeting of three to the next.
    private static List<List<Pt>> Lines(List<(Pt A, Pt B)> pieces)
    {
        static (long, long) Key(Pt p) => ((long)Math.Round(p.X / 20), (long)Math.Round(p.Y / 20));
        var at = pieces.SelectMany((s, i) => new[] { (Key: Key(s.A), i), (Key: Key(s.B), i) }).ToLookup(e => e.Key, e => e.i);
        var left = Enumerable.Range(0, pieces.Count).ToHashSet();
        var lines = new List<List<Pt>>();
        // From the ends first; what is left after that are rings.
        foreach (var i in Enumerable.Range(0, pieces.Count).OrderBy(i => at[Key(pieces[i].A)].Count() == 2 && at[Key(pieces[i].B)].Count() == 2).ToList())
        {
            if (!left.Remove(i)) continue;
            var (a, b) = at[Key(pieces[i].A)].Count() == 2 && at[Key(pieces[i].B)].Count() != 2 ? (pieces[i].B, pieces[i].A) : (pieces[i].A, pieces[i].B);
            var line = new List<Pt> { a, b };
            while (at[Key(line[^1])].ToList() is { Count: 2 } two && two.FirstOrDefault(left.Contains, -1) is var next and >= 0)
            {
                left.Remove(next);
                line.Add(Key(pieces[next].A) == Key(line[^1]) ? pieces[next].B : pieces[next].A);
            }
            lines.Add(line);
        }
        return lines;
    }

    // A line moved sideways: to the left where the distance is over nought.
    private static List<Pt> Beside(List<Pt> line, double off)
    {
        var moved = new List<Pt>();
        Pt Way(int i) => (line[i + 1] - line[i]) * (1 / NetGraph.Length(line[i], line[i + 1]));
        for (var i = 0; i < line.Count; i++)
        {
            Pt u = Way(Math.Max(0, i - 1)), v = Way(Math.Min(line.Count - 2, i));
            var cosine = u.X * v.X + u.Y * v.Y;
            // Round the outside of a sharp corner by two points, so that it does not run far out.
            if (cosine < 0.3)
            {
                moved.Add(line[i] + new Pt(-u.Y, u.X) * off);
                if ((u.X * v.Y - u.Y * v.X) * off < 0) moved.Add(line[i] + new Pt(-u.Y - v.Y, u.X + v.X) * (off / Math.Max(0.5, Math.Sqrt(2 + 2 * cosine))));
                moved.Add(line[i] + new Pt(-v.Y, v.X) * off);
            }
            else moved.Add(line[i] + new Pt(-u.Y - v.Y, u.X + v.X) * (off / (1 + cosine)));
        }
        return moved;
    }

    private static double LengthOf(List<Pt> line) => line.Zip(line.Skip(1)).Sum(s => NetGraph.Length(s.First, s.Second));

    // A line from one distance along it to another.
    private static List<Pt> Part(List<Pt> line, double from, double to)
    {
        var part = new List<Pt> { Along(line, from) };
        var at = 0.0;
        for (var i = 0; i + 1 < line.Count; i++)
        {
            at += NetGraph.Length(line[i], line[i + 1]);
            if (at > from && at < to) part.Add(line[i + 1]);
        }
        part.Add(Along(line, to));
        return part;
    }

    private static Pt Along(List<Pt> line, double at)
    {
        for (var i = 0; i + 1 < line.Count; i++)
        {
            var length = NetGraph.Length(line[i], line[i + 1]);
            if (at <= length) return Pt.Lerp(line[i], line[i + 1], length < 1 ? 0 : at / length);
            at -= length;
        }
        return line[^1];
    }
}
