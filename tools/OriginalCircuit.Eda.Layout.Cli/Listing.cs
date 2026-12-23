using System.Globalization;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout.Cli;

// One thing on a board, as show tells of it. Lengths are millimetres, places from the board's origin.
internal sealed record Thing(string Kind, string? Name, string? Net, string? Layer, double[] At)
{
    public double[]? To { get; init; }
    public double? Width { get; init; }
    public double[]? Size { get; init; }
    public double? Hole { get; init; }
    public double? Rotation { get; init; }
    public string? Side { get; init; }

    public string ToText()
    {
        static string N(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);
        var text = $"{Kind,-6} {(Name is null ? "" : Name + " ")}{(Kind == "part" ? "" : (Net ?? "(no net)") + " ")}{(Layer is null ? "" : Layer + " ")}({N(At[0])}, {N(At[1])})";
        if (To is not null) text += $" to ({N(To[0])}, {N(To[1])})";
        if (Width is { } w) text += $" width {N(w)}";
        if (Size is not null) text += $" size {string.Join(" x ", Size.Select(N))}";
        if (Hole is { } h) text += $" hole {N(h)}";
        if (Rotation is { } r) text += $" {N(r)}°";
        return Side is null ? text : $"{text} {Side}";
    }
}

internal sealed class Listing(IPcbDocument board)
{
    private readonly CoordPoint _origin = board.Origin;
    private readonly Dictionary<int, string> _layers = board.Layers.Where(l => l.IsCopper).ToDictionary(l => l.Id, l => l.Name);

    private double[] At(CoordPoint p) => [Json.Mm(p.X - _origin.X), Json.Mm(p.Y - _origin.Y)];
    private string Layer(int id) => _layers.GetValueOrDefault(id) ?? $"layer {id}";
    private static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private Thing Of(IPcbPad p, string? part) => new("pad", part is null ? p.Designator : $"{part}.{p.Designator}", p.NetName, p.HoleSize > Coord.Zero ? null : Layer(p.Layer), At(p.Location))
        { Size = [Json.Mm(p.Size.X), Json.Mm(p.Size.Y)], Hole = p.HoleSize > Coord.Zero ? Json.Mm(p.HoleSize) : null, Rotation = Math.Round(p.Rotation, 3) };

    private IEnumerable<Thing> Copper(Func<string?, bool> net)
    {
        var parts = board.Components.SelectMany(c => c.Pads.Select(p => (Pad: (object)p, c.Designator))).DistinctBy(p => p.Pad, ReferenceEqualityComparer.Instance).ToDictionary(p => p.Pad, p => p.Designator, ReferenceEqualityComparer.Instance);
        foreach (var p in board.Pads.Where(p => net(p.NetName))) yield return Of(p, parts.GetValueOrDefault(p));
        foreach (var v in board.Vias.Where(v => net(v.NetName))) yield return new Thing("via", null, v.NetName, null, At(v.Location)) { Size = [Json.Mm(v.Diameter)], Hole = Json.Mm(v.HoleSize) };
        foreach (var t in board.Tracks.Where(t => _layers.ContainsKey(t.Layer) && net(t.NetName))) yield return new Thing("track", null, t.NetName, Layer(t.Layer), At(t.Start)) { To = At(t.End), Width = Json.Mm(t.Width) };
        foreach (var c in board.Arcs.Where(c => _layers.ContainsKey(c.Layer) && net(c.NetName)))
        {
            CoordPoint On(double degrees) => new CoordPoint(c.Center.X + c.Radius, c.Center.Y).RotateAround(c.Center, degrees);
            yield return new Thing("arc", null, c.NetName, Layer(c.Layer), At(On(c.StartAngle))) { To = At(On(c.EndAngle)), Width = Json.Mm(c.Width) };
        }
    }

    public List<Thing> Net(string name)
    {
        if (!board.Nets.Any(n => Same(n.Name, name))) throw new UsageException($"the board has no net {name}");
        var zones = board.Zones.Where(z => Same(z.NetName, name)).SelectMany(Zone);
        return Copper(n => Same(n, name)).Concat(zones).ToList();
    }

    public List<Thing> Part(string name)
    {
        var part = board.Components.FirstOrDefault(c => Same(c.Designator, name)) ?? throw new UsageException($"the board has no part {name}");
        return [Of(part), .. part.Pads.Select(p => Of(p, part.Designator))];
    }

    private Thing Of(IPcbComponent c)
    {
        var pose = new BoardPlacement(board).PoseOf(c);
        return new Thing("part", c.Designator, null, null, At(pose.Location)) { Rotation = Math.Round(pose.Rotation, 3), Side = pose.Side == PcbSide.Bottom ? "bottom" : "top" };
    }

    private IEnumerable<Thing> Zone(IPcbZone z)
    {
        if (z.Outline.Count == 0) yield break;
        double Mm(IEnumerable<Coord> of, bool most) => Json.Mm(most ? of.Max() : of.Min());
        var (xs, ys) = (z.Outline.Select(e => e.Start.X - _origin.X).ToList(), z.Outline.Select(e => e.Start.Y - _origin.Y).ToList());
        yield return new Thing("zone", z.Name, z.NetName, string.Join(", ", z.Layers.Select(Layer)), [Mm(xs, false), Mm(ys, false)]) { To = [Mm(xs, true), Mm(ys, true)] };
    }

    public List<Thing> Area(double[] n)
    {
        var (x0, x1, y0, y1) = (Math.Min(n[0], n[2]), Math.Max(n[0], n[2]), Math.Min(n[1], n[3]), Math.Max(n[1], n[3]));
        bool Meets(Thing t)
        {
            var (a, b, grow) = (t.At, t.To ?? t.At, (t.Width ?? 0) / 2);
            if (t.To is null && t.Size is not null) grow = t.Size.Max() / 2;
            if (t.Kind == "zone") return a[0] <= x1 && b[0] >= x0 && a[1] <= y1 && b[1] >= y0;
            // A line is cut by the area's four sides in turn.
            double from = 0, to = 1;
            foreach (var (start, step, low, high) in new[] { (a[0], b[0] - a[0], x0 - grow, x1 + grow), (a[1], b[1] - a[1], y0 - grow, y1 + grow) })
            {
                if (step == 0) { if (start < low || start > high) return false; continue; }
                var (p, q) = ((low - start) / step, (high - start) / step);
                (from, to) = (Math.Max(from, Math.Min(p, q)), Math.Min(to, Math.Max(p, q)));
            }
            return from <= to;
        }
        var parts = board.Components.Where(c => At(c.Location) is var p && p[0] >= x0 && p[0] <= x1 && p[1] >= y0 && p[1] <= y1).Select(Of);
        return parts.Concat(Copper(_ => true).Concat(board.Zones.SelectMany(Zone)).Where(Meets)).ToList();
    }

    public List<Thing> Near(double[] at) => Area([at[0] - 0.25, at[1] - 0.25, at[0] + 0.25, at[1] + 0.25]);
}
