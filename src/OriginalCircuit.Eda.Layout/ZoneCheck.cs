using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>A piece of a zone's poured copper that is apart from the rest.</summary>
/// <param name="At">A place in it.</param>
/// <param name="Area">How large it is, in square millimetres.</param>
/// <param name="Pads">How many pads and vias of the net are in it.</param>
/// <param name="CutOffBy">The nets whose tracks run between it and the rest, the most in the way first.</param>
public sealed record ZonePiece(CoordPoint At, double Area, int Pads, IReadOnlyList<string> CutOffBy);

/// <summary>A zone whose copper came out in more than one piece.</summary>
/// <param name="Zone">The zone.</param>
/// <param name="Layer">The layer's id.</param>
/// <param name="Pieces">The pieces, the largest first.</param>
/// <param name="Description">The same in words.</param>
public sealed record SplitZone(IPcbZone Zone, int Layer, IReadOnlyList<ZonePiece> Pieces, string Description);

/// <summary>Finds zones that tracks of other nets cut in pieces.</summary>
public static class ZoneCheck
{
    /// <summary>Looks at the poured copper of each zone.</summary>
    /// <param name="board">The board, its zones poured.</param>
    /// <param name="smallest">Pieces with less area than this are left out, in square millimetres.</param>
    /// <returns>The zones in more than one piece.</returns>
    public static IReadOnlyList<SplitZone> FindSplits(IPcbDocument board, double smallest = 0.5)
    {
        var layout = new LayoutBoard(board, new BoardRules(board));
        var found = new List<SplitZone>();
        foreach (var poured in layout.Shapes.Where(s => s.Zone is not null && s.Areas.Length > 0).GroupBy(s => (Zone: s.Zone!, s.Layer)))
        {
            var pieces = poured.SelectMany(s => s.Areas.Select(a => (Shape: Piece(s, a), Size: Size(a)))).Where(p => p.Size >= smallest).OrderByDescending(p => p.Size).ToList();
            if (pieces.Count < 2) continue;
            var net = poured.Key.Zone.NetName;
            var list = new List<ZonePiece>();
            for (var i = 0; i < pieces.Count; i++)
            {
                var me = pieces[i].Shape;
                var pads = layout.Index.Near(me, 1).ToList().Where(o => o.Source is IPcbPad or IPcbVia && !o.IsBareHole && Same(o.Net, net) && CopperShape.Gap(me, o, 1).Gap <= o.Slack).Select(o => o.Source).Distinct(ReferenceEqualityComparer.Instance).Count();
                // A track of another net that is near this piece and another one runs between them.
                var reach = layout.Rules.LargestClearance + 0.1 * LayoutBoard.Millimetre;
                var walls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var o in layout.Index.Near(me, reach).ToList())
                {
                    if (o.Zone is not null || o.Component is not null || o.Source is not (IPcbTrack or IPcbArc) || o.Net is null || Same(o.Net, net)) continue;
                    var near = layout.Rules.Clearance(o, me) + 0.1 * LayoutBoard.Millimetre;
                    if (CopperShape.Gap(me, o, near).Gap > near) continue;
                    if (pieces.Where((_, j) => j != i).Any(p => o.MinX <= p.Shape.MaxX + near && p.Shape.MinX <= o.MaxX + near && o.MinY <= p.Shape.MaxY + near && p.Shape.MinY <= o.MaxY + near && CopperShape.Gap(p.Shape, o, near).Gap <= near))
                        walls[o.Net] = walls.GetValueOrDefault(o.Net) + 1;
                }
                list.Add(new ZonePiece(Inside(me.Areas[0]).ToCoordPoint(), pieces[i].Size, pads, walls.OrderByDescending(w => w.Value).ThenBy(w => w.Key, StringComparer.OrdinalIgnoreCase).Select(w => w.Key).ToList()));
            }
            var by = list.Skip(1).SelectMany(p => p.CutOffBy).GroupBy(n => n, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(4).ToList();
            found.Add(new SplitZone(poured.Key.Zone, poured.Key.Layer, list,
                $"{poured.Key.Zone.Name ?? "The zone"} ({net ?? "no net"}) on {layout.LayerName(poured.Key.Layer)} is in {list.Count} pieces, of {string.Join(", ", list.Take(4).Select(p => $"{p.Area:0.#}"))}{(list.Count > 4 ? ", …" : "")} mm²" + (by.Count > 0 ? $", cut by {string.Join(", ", by)}" : "")));
        }
        return found;

        static CopperShape Piece(CopperShape s, CopperArea a) => new CopperShape { Source = s.Source, Kind = s.Kind, Layer = s.Layer, Net = s.Net, Zone = s.Zone, Areas = [a], Radius = s.Radius, Slack = s.Slack }.Measure();
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // In square millimetres, holes taken off.
    internal static double Size(CopperArea a)
    {
        static double Ring(Pt[] r) => Math.Abs(r.Select((p, i) => p.X * r[(i + 1) % r.Length].Y - r[(i + 1) % r.Length].X * p.Y).Sum()) / 2;
        return (Ring(a.Outer) - a.Holes.Sum(Ring)) / (LayoutBoard.Millimetre * LayoutBoard.Millimetre);
    }

    // A place on an area's copper: the middle of the widest stretch across it, half way up or near it.
    private static Pt Inside(CopperArea a)
    {
        double y0 = a.Outer.Min(p => p.Y), y1 = a.Outer.Max(p => p.Y);
        var best = (Width: -1.0, At: a.Outer[0]);
        foreach (var part in new[] { 0.5, 0.35, 0.65, 0.2, 0.8 })
        {
            var y = y0 + (y1 - y0) * part + 0.5;
            var xs = a.Edges.Where(e => e.A.Y > y != e.B.Y > y).Select(e => e.A.X + (e.B.X - e.A.X) * (y - e.A.Y) / (e.B.Y - e.A.Y)).Order().ToList();
            for (var i = 0; i + 1 < xs.Count; i += 2) if (xs[i + 1] - xs[i] > best.Width) best = (xs[i + 1] - xs[i], new Pt((xs[i] + xs[i + 1]) / 2, y));
        }
        return best.At;
    }
}
