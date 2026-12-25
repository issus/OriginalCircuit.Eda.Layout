using System.Globalization;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// A board as the checks and the router look at it: its copper in an index, its holes, edge and keepouts.
internal sealed class LayoutBoard
{
    public const double Millimetre = 1e7 / 25.4;
    private const double CurveTolerance = 100;   // how far a chord may stray from its arc

    // Leaves out the tracks and vias asked for, as if they were not there.
    public LayoutBoard(IPcbDocument board, BoardRules rules, Func<object, bool>? leaveOut = null)
    {
        Board = board;
        Rules = rules;
        Copper = board.Layers.Where(l => l.IsCopper).ToList();
        Signal = Copper.Where(l => l.Kind == PcbLayerKind.Signal).Select(l => l.Id).ToArray();
        Planes = Copper.Where(l => l is { Kind: PcbLayerKind.Plane, PlaneNet: not null }).ToDictionary(l => l.Id, l => l.PlaneNet!);

        Holes = leaveOut is null ? board.GetHoles() : board.GetHoles().Where(h => !leaveOut(h.Source)).ToList();
        var drilled = new Dictionary<object, PcbHole>(ReferenceEqualityComparer.Instance);
        if (rules.HolesMatter) foreach (var h in Holes) drilled[h.Source] = h;
        foreach (var c in board.GetCopper().Where(c => leaveOut?.Invoke(c.Source) != true))
            Shapes.Add(new CopperShape
            {
                Hole = drilled.TryGetValue(c.Source, out var through) ? (Pt.Of(through.Start), Pt.Of(through.End), through.Diameter.ToRaw() / 2.0) : null,
                Source = c.Source, Kind = c.Kind, Layer = c.Layer, Net = c.NetName, Component = c.Component, Zone = c.Zone,
                Lines = c.Lines.Select(l => (Pt.Of(l.Start), Pt.Of(l.End))).ToArray(),
                Areas = c.Areas.Where(a => a.Outline.Count >= 3).Select(a => new CopperArea(a.Outline.Select(Pt.Of).ToArray(),
                    a.Holes.Where(h => h.Count >= 3).Select(h => h.Select(Pt.Of).ToArray()).ToArray())).ToArray(),
                Radius = c.Radius.ToRaw(), Slack = c.Tolerance.ToRaw(),
            }.Measure());

        var covered = Shapes.Select(s => (s.Source, s.Layer)).ToHashSet();
        var parts = new Dictionary<object, IPcbComponent>(ReferenceEqualityComparer.Instance);
        foreach (var c in board.Components) foreach (var p in c.Pads) parts[p] = c;
        foreach (var h in Holes)
            foreach (var layer in h.Layers.Where(Signal.Contains))
                if (!covered.Contains((h.Source, layer)))
                    Shapes.Add(new CopperShape
                    {
                        Source = h.Source, Kind = PcbScopeTest.ThroughHolePad, Layer = layer, Net = h.NetName, IsBareHole = true,
                        Component = parts.GetValueOrDefault(h.Source),
                        Lines = [(Pt.Of(h.Start), Pt.Of(h.End))], Radius = h.Diameter.ToRaw() / 2.0,
                    }.Measure());
        foreach (var s in Shapes) Index.Add(s);

        if (board.Outline is { } outline)
        {
            Edge = new CopperArea(Flatten(outline.Edges));
            Cutouts = outline.Cutouts.Where(c => c.Count >= 2).Select(c => new CopperArea(Flatten(c))).ToArray();
        }
        Keepouts = board.Keepouts.Where(k => k.Outline.Count >= 3)
            .Select(k => (k, new CopperArea(k.Outline.Select(Pt.Of).ToArray()))).ToList();
        ByNet = Shapes.Where(s => s.Net is not null).ToLookup(s => s.Net!, StringComparer.OrdinalIgnoreCase);
    }

    // The same board with other copper; its holes are left as they were.
    public LayoutBoard(LayoutBoard like, IEnumerable<CopperShape> shapes)
    {
        (Board, Rules, Copper, Signal, Planes, Holes, Edge, Cutouts, Keepouts) = (like.Board, like.Rules, like.Copper, like.Signal, like.Planes, like.Holes, like.Edge, like.Cutouts, like.Keepouts);
        Shapes.AddRange(shapes);
        foreach (var s in Shapes) Index.Add(s);
        ByNet = Shapes.Where(s => s.Net is not null).ToLookup(s => s.Net!, StringComparer.OrdinalIgnoreCase);
    }

    public IPcbDocument Board { get; }
    public BoardRules Rules { get; }
    public List<PcbLayerInfo> Copper { get; }
    public int[] Signal { get; }
    public Dictionary<int, string> Planes { get; }
    public List<CopperShape> Shapes { get; } = [];
    public ILookup<string, CopperShape> ByNet { get; }
    public ShapeIndex Index { get; } = new(Millimetre);
    public IReadOnlyList<PcbHole> Holes { get; }
    public CopperArea? Edge { get; }
    public CopperArea[] Cutouts { get; } = [];
    public List<(IPcbKeepout Keepout, CopperArea Area)> Keepouts { get; }
    private GridVias? _grids;
    public GridVias Grids => _grids ??= new GridVias(Board, Rules);

    // An outline's corners, its arcs as short lines.
    public static Pt[] Flatten(IReadOnlyList<PcbOutlineEdge> edges)
    {
        var points = new List<Pt>();
        for (var i = 0; i < edges.Count; i++)
        {
            var a = Pt.Of(edges[i].Start);
            points.Add(a);
            if (edges[i].Center is not { } centre) continue;
            var c = Pt.Of(centre);
            var b = Pt.Of(edges[(i + 1) % edges.Count].Start);
            var r = Math.Sqrt(Math.Pow(a.X - c.X, 2) + Math.Pow(a.Y - c.Y, 2));
            var sweep = (Math.Atan2(b.Y - c.Y, b.X - c.X) - Math.Atan2(a.Y - c.Y, a.X - c.X)) * 180 / Math.PI;
            if (edges[i].Clockwise) { while (sweep >= -1e-9) sweep -= 360; }
            else { while (sweep <= 1e-9) sweep += 360; }
            var step = r <= CurveTolerance ? 90 : 2 * Math.Acos(1 - CurveTolerance / r) * 180 / Math.PI;
            var n = Math.Clamp((int)Math.Ceiling(Math.Abs(sweep) / step), 1, 720);
            for (var k = 1; k < n; k++) points.Add(c + (a - c).Rotate(sweep * k / n));
        }
        return points.ToArray();
    }

    // Whether a track is on the board, far enough from its edge and out of its keepouts.
    public bool HasRoomFor(CopperShape track)
    {
        var toEdge = Rules.EdgeClearance(track.Net, track.Layer, track.Kind) ?? 0;
        if (Edge is { } edge && track.Lines.Any(l => !edge.Contains(l.A) || !edge.Contains(l.B))) return false;
        foreach (var area in Cutouts.Append(Edge).OfType<CopperArea>())
            if (area.GapToEdges(track, toEdge).Gap + 2 < toEdge) return false;
        return !Cutouts.Any(c => c.Contains(track.Lines[0].A)) && !Keepouts.Any(k => k.Keepout.BlocksTracks && k.Keepout.Layers.Contains(track.Layer)
            && (track.Lines.Any(l => k.Area.Contains(l.A) || k.Area.Contains(l.B)) || k.Area.GapToEdges(track, 0).Gap < -2));
    }

    // How wide the widest copper is that was drawn for a net as an area, poured zones aside; 0 where there is none. It tells of a current
    // that a track's rule does not.
    public double WideCopper(string net) => ByNet[net].Where(s => s is { Component: null, Kind: PcbScopeTest.Fill or PcbScopeTest.Region, Source: not IPcbPad }).SelectMany(s => s.Areas)
        .Select(a => 2 * ZoneCheck.Size(a) * Millimetre * Millimetre / a.Edges.Sum(e => Math.Sqrt((e.B.X - e.A.X) * (e.B.X - e.A.X) + (e.B.Y - e.A.Y) * (e.B.Y - e.A.Y)))).DefaultIfEmpty(0).Max();

    // From where on copper counts as wide.
    public const double Wide = 1.5 * Millimetre;

    // What on a net with wide copper is to be joined as widely: areas, and pads as large as a screw's or a power transistor's. Smaller
    // ones, as of a gate or a divider, may well have a thin track.
    public static bool IsLarge(CopperShape s) => s.Kind is PcbScopeTest.Fill or PcbScopeTest.Region || s.Source is IPcbPad && Math.Min(s.MaxX - s.MinX, s.MaxY - s.MinY) >= 2.5 * Millimetre;

    public string LayerName(int id) => Copper.FirstOrDefault(l => l.Id == id)?.Name ?? $"layer {id}";

    public static string InMm(double raw) => (raw / Millimetre).ToString("0.###", CultureInfo.InvariantCulture);

    // A gap that is too small, in millimetres: with more digits when it would look like the one to keep.
    public static string GapInWords(double gap, double required) => InMm(gap) is var g && g != InMm(required) ? g : (gap / Millimetre).ToString("0.######", CultureInfo.InvariantCulture);

    // An object in words: "U3 pin 12", "a via of GND".
    public static string Describe(CopperShape s)
    {
        if (s.IsDrill) return "the hole of " + Describe(new CopperShape { Source = s.Source, Kind = s.Kind, Layer = s.Layer, Net = s.Net, Component = s.Component });
        var net = s.Net is null ? "no net" : s.Net;
        return s.Source switch
        {
            IPcbPad p => Describe(p, s.Component, s.Net, s.IsBareHole),
            _ => $"{s.Kind.ToString().ToLowerInvariant()} ({net})",
        };
    }

    // A pad by its part and number; those without one, such as the holes for screws, by their part.
    public static string Describe(IPcbPad pad, IPcbComponent? part, string? net, bool isHole = false) => string.IsNullOrEmpty(pad.Designator)
        ? $"{(part?.Designator is { Length: > 0 } of ? of + ", " : "")}{(isHole ? "hole" : "pad")} without a number{(net is null ? "" : $" ({net})")}"
        : $"pad {(part?.Designator is { } d ? d + "." : "")}{pad.Designator} ({net ?? "no net"})";
}
