using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

public sealed partial class Autorouter
{
    private static readonly Coord HoleStep = Coord.FromMm(0.05);

    // The smallest via that carries all of a current, where one with no more than twice the hole its rule prefers does; null when none has to
    // be larger or none does. For more than that several are better, and those belong in areas.
    internal static (Coord Diameter, Coord Hole)? ViaFor(BoardRules rules, string net, double amperes, (Coord Diameter, Coord Hole) usual)
    {
        var ring = usual.Diameter - usual.Hole;
        var (rule, sizes, options) = (rules.ViaSize(net), rules.HoleSize(PcbScopeTest.Via, net)?.Size, new CurrentOptions());
        for (var hole = usual.Hole; hole <= usual.Hole * 2 && !(hole > rule?.Hole.Max) && !(hole + ring > rule?.Diameter.Max) && !(hole > sizes?.Max); hole += HoleStep)
            if (CurrentCheck.ViaCarries(hole, options) >= amperes) return hole > usual.Hole ? (hole + ring, hole) : null;
        return null;
    }

    // Gives vias too thin for a current that is known the size for it, where they stand and there is room: those that lead pads down, and
    // those that found a way only when they were smaller. Whether any changed.
    private static bool WidenVias(IPcbDocument board, HashSet<object> laid, RoutingOptions options)
    {
        if (options is { Amperes: null, Supplies: null }) return false;
        var rules = new BoardRules(board, options.DefaultClearance);
        var carried = ThroughVias(new LayoutBoard(board, rules), options);
        var small = laid.OfType<IPcbVia>().Select(v => (Via: v, Size: carried(v) is > 0 and var amperes ? ViaFor(rules, v.NetName!, amperes, (v.Diameter, v.HoleSize)) : null))
            .Where(v => v.Size is not null).OrderBy(v => v.Via.Location.X).ThenBy(v => v.Via.Location.Y).ToList();
        if (small.Count == 0) return false;
        var probe = new ClearanceProbe(board);
        var changed = false;
        foreach (var (via, size) in small)
        {
            var (net, (diameter, hole)) = (via.NetName!, size!.Value);
            if (probe.Via(via.Location, diameter, hole, net).Any(h => !ReferenceEquals(h.Object, via)) || Reaches(diameter) && !Reaches(via.Diameter)) continue;
            var wider = new RoutedVia(net, via.Location, diameter, hole, via.StartLayer, via.EndLayer);
            laid.Remove(via);
            board.RemoveVia(via);
            laid.Add(board.CreateVia(wider.Location, wider.Diameter, wider.HoleSize, wider.StartLayer, wider.EndLayer, net));
            probe.Add(wider);
            changed = true;

            // Whether it would touch a surface pad of its net, from which it would draw the solder.
            bool Reaches(Coord across) => probe.Board.Copper.Any(l =>
            {
                var disc = new CopperShape { Source = via, Kind = PcbScopeTest.Via, Layer = l.Id, Net = net, Lines = [(Pt.Of(via.Location), Pt.Of(via.Location))], Radius = across.ToRaw() / 2.0 }.Measure();
                return probe.Board.Index.Near(disc, 0).Any(s => s.Kind == PcbScopeTest.SmdPad && Same(s.Net, net) && CopperShape.Gap(disc, s, 1).Gap <= 0);
            });
        }
        return changed;
    }

    // Where a track carries more of a current that is known than the via at its end, sets others beside that, within the track's width. The
    // zones are to be poured, as what is on the other side is often one. Whether any were added.
    private static bool AddVias(IPcbDocument board, HashSet<object> laid, RoutingOptions options)
    {
        if (options is { Amperes: null, Supplies: null }) return false;
        var (layout, current) = (new LayoutBoard(board, new BoardRules(board, options.DefaultClearance)), new CurrentOptions());
        var carried = ThroughVias(layout, options);
        var known = laid.OfType<IPcbVia>().Where(v => carried(v) is > 0).OrderBy(v => v.Location.X).ThenBy(v => v.Location.Y).ToList();
        if (known.Count == 0) return false;
        var tracks = laid.OfType<IPcbTrack>().SelectMany(t => new[] { (At: t.Start, Track: t), (At: t.End, Track: t) }).ToLookup(t => t.At, t => t.Track);
        ViaStitcher? stitcher = null;
        var added = new List<IPcbVia>();
        foreach (var via in known)
        {
            // On each layer the widest there, and of those the one that carries least.
            var wide = tracks[via.Location].Where(t => Same(t.NetName, via.NetName)).GroupBy(t => t.Layer).Select(g => g.MaxBy(t => t.Width)!)
                .MinBy(t => CurrentCheck.TrackCarries(layout, t.Width.ToRaw(), t.Layer, current));
            if (wide is null || wide.Width <= via.Diameter) continue;
            var most = Math.Min(carried(via)!.Value, CurrentCheck.TrackCarries(layout, wide.Width.ToRaw(), wide.Layer, current));
            var radius = wide.Width.ToRaw() / 2.0;
            var there = board.Vias.Count(v => Same(v.NetName, via.NetName) && Distance(Pt.Of(v.Location), Pt.Of(via.Location)) <= radius);
            // A tenth more is no reason for another.
            if ((int)Math.Ceiling(most / CurrentCheck.ViaCarries(via.HoleSize, current) - 0.1) - there is not (> 0 and var missing)) continue;
            var round = Enumerable.Range(0, 24).Select(i => (Pt.Of(via.Location) + new Pt(radius, 0).Rotate(i * 15)).ToCoordPoint()).ToList();
            var pitch = Math.Max(1.2 * via.Diameter.ToRaw(), via.HoleSize.ToRaw() + (layout.Rules.HoleToHole(via.NetName) ?? 0.2 * LayoutBoard.Millimetre) + 2);
            var result = (stitcher ??= new ViaStitcher(board)).Stitch(round, via.NetName!, new StitchOptions
            {
                Diameter = via.Diameter, HoleSize = via.HoleSize, Pitch = Coord.FromRaw((int)Math.Ceiling(pitch)), Count = missing,
            });
            added.AddRange(result.Apply(board));
        }
        laid.UnionWith(added);
        return added.Count > 0;
    }
}
