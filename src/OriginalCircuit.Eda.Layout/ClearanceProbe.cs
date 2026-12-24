using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What a piece of copper would come nearest to.</summary>
/// <param name="Object">The object; null for the board's edge.</param>
/// <param name="Layer">The layer's id.</param>
/// <param name="At">Where they would come nearest.</param>
/// <param name="Gap">How near; zero where they would touch.</param>
/// <param name="Required">The distance to keep.</param>
/// <param name="Rule">The rule that asks for it; null for the default.</param>
/// <param name="Description">The object in words.</param>
public sealed record ProbeHit(object? Object, int Layer, CoordPoint At, Coord Gap, Coord Required, string? Rule, string Description);

/// <summary>
/// Answers what a track or via would be too near, before it is on the board. It reads the board once; make another when the
/// board has changed.
/// </summary>
public sealed class ClearanceProbe
{
    private readonly LayoutBoard _board;

    /// <summary>Reads a board.</summary>
    /// <param name="board">The board.</param>
    /// <param name="leaveOut">Objects to take as not there, such as those the new copper is to replace; null for none.</param>
    public ClearanceProbe(IPcbDocument board, Func<object, bool>? leaveOut = null) => _board = new LayoutBoard(board, new BoardRules(board), leaveOut);

    /// <summary>The board's rules.</summary>
    public BoardRules Rules => _board.Rules;

    /// <summary>Finds what a track would come too near.</summary>
    /// <param name="start">One end.</param>
    /// <param name="end">The other.</param>
    /// <param name="width">Its width.</param>
    /// <param name="layer">Its layer's id.</param>
    /// <param name="net">Its net; null for none.</param>
    /// <returns>What is too near, the worst first: the object the most is missing to. Empty when there is room.</returns>
    public IReadOnlyList<ProbeHit> Track(CoordPoint start, CoordPoint end, Coord width, int layer, string? net) =>
        Hits([Shape(PcbScopeTest.Track, layer, net, Pt.Of(start), Pt.Of(end), width.ToRaw() / 2.0)], null);

    /// <summary>Finds what a via through the whole board would come too near, its hole among it.</summary>
    /// <param name="location">Its centre.</param>
    /// <param name="diameter">Its copper's diameter.</param>
    /// <param name="hole">Its hole's.</param>
    /// <param name="net">Its net; null for none.</param>
    /// <returns>What is too near, the worst first. Empty when there is room.</returns>
    public IReadOnlyList<ProbeHit> Via(CoordPoint location, Coord diameter, Coord hole, string? net) =>
        Hits(_board.Copper.Select(l => Shape(PcbScopeTest.Via, l.Id, net, Pt.Of(location), Pt.Of(location), diameter.ToRaw() / 2.0, hole.ToRaw() / 2.0)).ToList(), (location, hole));

    internal LayoutBoard Board => _board;

    private readonly List<PcbHole> _added = [];

    // Takes a via as on the board from now on.
    internal void Add(RoutedVia via)
    {
        foreach (var l in _board.Copper)
            _board.Index.Add(new CopperShape { Source = via, Kind = PcbScopeTest.Via, Layer = l.Id, Net = via.NetName, Lines = [(Pt.Of(via.Location), Pt.Of(via.Location))], Radius = via.Diameter.ToRaw() / 2.0, Hole = (Pt.Of(via.Location), Pt.Of(via.Location), via.HoleSize.ToRaw() / 2.0) }.Measure());
        _added.Add(new PcbHole(via, via.Location, via.Location, via.HoleSize, true, _board.Copper.Select(l => l.Id).ToList(), via.NetName));
    }

    // Takes a track as on the board from now on.
    internal void Add(RoutedTrack t) => _board.Index.Add(new CopperShape { Source = t, Kind = PcbScopeTest.Track, Layer = t.Layer, Net = t.NetName, Lines = [(Pt.Of(t.Start), Pt.Of(t.End))], Radius = t.Width.ToRaw() / 2.0 }.Measure());

    private static readonly object Proposed = new();

    private static CopperShape Shape(PcbScopeTest kind, int layer, string? net, Pt a, Pt b, double radius, double? hole = null) =>
        new CopperShape { Source = Proposed, Kind = kind, Layer = layer, Net = net, Lines = [(a, b)], Radius = radius, Hole = hole is { } h ? (a, b, h) : null }.Measure();

    private static Coord Raw(double v) => Coord.FromRaw((int)Math.Round(v));

    private List<ProbeHit> Hits(IReadOnlyList<CopperShape> shapes, (CoordPoint At, Coord Diameter)? hole)
    {
        var hits = new List<ProbeHit>();
        foreach (var s in shapes)
        {
            foreach (var other in _board.Index.Near(s, _board.Rules.LargestClearance).ToList())
            {
                // Poured copper makes way when it is poured again.
                if (other.Zone is not null || !ClearanceCheck.Differ(s, other)) continue;
                var required = _board.Rules.CopperGap(s, other);
                var (gap, at) = CopperShape.Gap(s, other, required);
                if (gap + other.Slack + 2 >= required)
                {
                    foreach (var (drilled, by) in _board.Rules.HolesMatter ? new[] { (s, other), (other, s) } : [])
                        if (ClearanceCheck.NearHole(_board.Rules, drilled, by) is { } near)
                            hits.Add(new ProbeHit(other.Source, s.Layer, near.At.ToCoordPoint(), Raw(Math.Max(0, near.Gap)), Raw(near.Required), _board.Rules.ClearanceRule(s, other), LayoutBoard.Describe(ReferenceEquals(drilled, other) ? other.Drill! : other)));
                }
                else
                    hits.Add(new ProbeHit(other.Source, s.Layer, at.ToCoordPoint(), Raw(Math.Max(0, gap)), Raw(required), _board.Rules.ClearanceRule(s, other), LayoutBoard.Describe(other)));
            }
            var toEdge = _board.Rules.EdgeClearance(s.Net, s.Layer, s.Kind) ?? 0;
            foreach (var edge in _board.Cutouts.Append(_board.Edge).OfType<CopperArea>())
            {
                var (gap, at) = edge.GapToEdges(s, toEdge);
                if (gap + 2 < toEdge) hits.Add(new ProbeHit(null, s.Layer, at.ToCoordPoint(), Raw(Math.Max(0, gap)), Raw(toEdge), null, "the board's edge"));
            }
            if (_board.Edge is { } outline && !outline.Contains(s.Lines[0].A))
                hits.Add(new ProbeHit(null, s.Layer, s.Lines[0].A.ToCoordPoint(), Coord.Zero, Raw(toEdge), null, "the outside of the board"));
            foreach (var (keepout, area) in _board.Keepouts)
                if (keepout.Layers.Contains(s.Layer) && (s.Kind == PcbScopeTest.Via ? keepout.BlocksVias : keepout.BlocksTracks)
                    && (area.Contains(s.Lines[0].A) || area.Contains(s.Lines[0].B) || area.GapToEdges(s, 0).Gap < -2))
                    hits.Add(new ProbeHit(keepout, s.Layer, s.Lines[0].A.ToCoordPoint(), Coord.Zero, Coord.Zero, null, "a keepout"));
        }
        if (hole is var (centre, diameter))
        {
            var net = shapes[0].Net;
            var asked = _board.Rules.HoleToHole(net) ?? 0;
            foreach (var h in _board.Holes.Concat(_added))
            {
                var (d, a, b) = CopperShape.SegmentDistance(Pt.Of(centre), Pt.Of(centre), Pt.Of(h.Start), Pt.Of(h.End));
                var gap = d - (diameter.ToRaw() + h.Diameter.ToRaw()) / 2.0;
                if (gap + 2 < asked) hits.Add(new ProbeHit(h.Source, h.Layers.FirstOrDefault(), ((a + b) * 0.5).ToCoordPoint(), Raw(Math.Max(0, gap)), Raw(asked), null, $"a hole ({h.NetName ?? "no net"})"));
            }
        }
        return hits.OrderByDescending(h => h.Required.ToRaw() - h.Gap.ToRaw()).ToList();
    }
}
