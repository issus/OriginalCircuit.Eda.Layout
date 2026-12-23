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
    /// join ground copper on the layers round the line, so there is to be some on both sides of it, or a zone to be poured.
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

        var vias = new List<RoutedVia>();
        var gaps = new List<FenceGap>();
        foreach (var net in nets.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            var pieces = _board.ByNet[net].Where(s => s.Source is IPcbTrack or IPcbArc).SelectMany(s => s.Lines.Select(l => (l.A, l.B, s.Radius, s.Layer, Shape: s))).Where(l => NetGraph.Length(l.A, l.B) > 1).ToList();
            foreach (var layer in pieces.GroupBy(p => p.Layer).OrderBy(g => g.Key))
                foreach (var line in Lines(layer.Select(p => (p.A, p.B)).ToList()))
                {
                    var half = layer.Max(p => p.Radius);
                    var via = new CopperShape { Source = this, Kind = PcbScopeTest.Via, Layer = layer.Key, Net = ground, Lines = [(default, default)], Radius = diameter.ToRaw() / 2.0 };
                    var gap = Math.Max(options.Gap?.ToRaw() ?? 2 * half, _board.Rules.Clearance(layer.First().Shape, via));
                    var off = half + gap + diameter.ToRaw() / 2.0;
                    foreach (var side in new[] { 1, -1 }) Row(net, layer.Select(p => (p.A, p.B)).ToList(), Beside(line, off * side), off);
                }
        }
        return new FenceResult(vias, Coord.FromRaw((int)Math.Round(pitch)), gaps.OrderByDescending(g => g.Length.ToRaw()).ToList());

        void Row(string net, List<(Pt A, Pt B)> line, List<Pt> row, double off)
        {
            var length = row.Zip(row.Skip(1)).Sum(s => NetGraph.Length(s.First, s.Second));
            var step = pitch / 8;
            double last = 0;
            string? why = null;
            Pt? before = null;
            // As far on as the pitch allows; where that place will not do, back towards the last one; failing that, the first beyond.
            for (double at = 0; at <= length;)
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
                if (next - last > pitch * 1.01 && why is not null)
                    gaps.Add(new FenceGap(net, Along(row, last).ToCoordPoint(), Along(row, next).ToCoordPoint(), Coord.FromRaw((int)Math.Round(next - last)), why));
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
