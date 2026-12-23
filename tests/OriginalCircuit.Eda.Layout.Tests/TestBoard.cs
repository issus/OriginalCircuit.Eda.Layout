using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout.Tests;

// A board in memory, of no format: pads, tracks and vias on as many layers as wanted.
internal sealed class TestBoard : IPcbDocument
{
    public static Coord Mm(double v) => Coord.FromMm(v);
    public static CoordPoint P(double x, double y) => new(Mm(x), Mm(y));

    public sealed class Pad : IPcbPad
    {
        public string? Designator { get; set; }
        public CoordPoint Location { get; set; }
        public double Rotation => 0;
        public PadShape Shape { get; init; } = PadShape.Rect;
        public CoordPoint Size { get; init; }
        public Coord HoleSize { get; init; }
        public PadHoleType HoleType => PadHoleType.Round;
        public bool IsPlated { get; init; } = true;
        public int Layer { get; init; }
        public Coord SolderMaskExpansion => Coord.Zero;
        public int CornerRadiusPercentage => 0;
        public string? NetName { get; set; }
        public CoordRect Bounds => CoordRect.FromCenterAndSize(Location, Size.X, Size.Y);
    }

    public sealed class Track : IPcbTrack
    {
        public CoordPoint Start { get; set; }
        public CoordPoint End { get; set; }
        public Coord Width { get; set; }
        public int Layer { get; init; }
        public string? NetName { get; set; }
        public CoordRect Bounds => new(Start, End);
    }

    public sealed class Via : IPcbVia
    {
        public CoordPoint Location { get; set; }
        public Coord Diameter { get; set; }
        public Coord HoleSize { get; set; }
        public int StartLayer { get; init; }
        public int EndLayer { get; init; }
        public string? NetName { get; set; }
        public CoordRect Bounds => CoordRect.FromCenterAndSize(Location, Diameter, Diameter);
    }

    private sealed record Net(string Name) : IPcbNet;
    public sealed record Pair(string Name, string PositiveNetName, string NegativeNetName) : IPcbDifferentialPair;
    public sealed record Keepout(IReadOnlyList<CoordPoint> Outline, IReadOnlyList<int> Layers, bool BlocksTracks = true, bool BlocksVias = true, bool BlocksPours = true) : IPcbKeepout;

    public const int All = 0;   // the layer of a pad with a hole

    public List<Pad> PadList { get; } = [];
    public List<Track> TrackList { get; } = [];
    public List<Via> ViaList { get; } = [];
    public List<PcbDesignRule> Rules { get; } = [];
    public List<PcbClass> ClassList { get; } = [];
    public List<Pair> PairList { get; } = [];
    public List<Keepout> KeepoutList { get; } = [];
    public List<PcbCopperShape> Poured { get; } = [];

    public TestBoard(double width, double height, int layers = 2)
    {
        Layers = Enumerable.Range(1, layers).Select(i => new PcbLayerInfo(i, $"L{i}", PcbLayerKind.Signal, i == 1 ? PcbSide.Top : i == layers ? PcbSide.Bottom : PcbSide.None)).ToList();
        Outline = new PcbOutline([PcbOutlineEdge.Line(P(0, 0)), PcbOutlineEdge.Line(P(width, 0)), PcbOutlineEdge.Line(P(width, height)), PcbOutlineEdge.Line(P(0, height))], []);
        Rules.Add(new PcbDesignRule("Clearance", new PcbRuleConstraint.Clearance(Mm(0.15)), new PcbRuleScope.All()) { Priority = 9 });
        Rules.Add(new PcbDesignRule("Width", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.15), Mm(0.2), Mm(1))), new PcbRuleScope.All()) { Priority = 9 });
        Rules.Add(new PcbDesignRule("Vias", new PcbRuleConstraint.ViaSize(new PcbValueRange(Mm(0.5), Mm(0.5), Mm(1)), new PcbValueRange(Mm(0.25), Mm(0.25), Mm(0.5))), new PcbRuleScope.All()) { Priority = 9 });
        Rules.Add(new PcbDesignRule("Edge", new PcbRuleConstraint.EdgeClearance(Mm(0.3)), new PcbRuleScope.All()) { Priority = 9 });
    }

    public Pad AddPad(string net, double x, double y, double width = 1, double height = 1, int layer = 1, double hole = 0, bool plated = true)
    {
        var pad = new Pad { Designator = (PadList.Count + 1).ToString(), Location = P(x, y), Size = P(width, height), Layer = layer, HoleSize = Mm(hole), IsPlated = plated, NetName = net.Length == 0 ? null : net };
        PadList.Add(pad);
        return pad;
    }

    public IReadOnlyList<PcbLayerInfo> Layers { get; set; }
    public PcbOutline? Outline { get; set; }
    public List<PcbStackLayerInfo> StackupList { get; } = [];
    public List<PcbImpedanceProfile> Profiles { get; } = [];
    public IReadOnlyList<PcbStackLayerInfo> Stackup => StackupList;
    public IReadOnlyList<PcbImpedanceProfile> ImpedanceProfiles => Profiles;
    public IReadOnlyList<IPcbNet> Nets => PadList.Select(p => p.NetName).OfType<string>().Distinct().Select(n => new Net(n)).ToList();
    public IReadOnlyList<PcbClass> Classes => ClassList;
    public IReadOnlyList<IPcbDifferentialPair> DifferentialPairs => PairList;
    public IReadOnlyList<IPcbZone> Zones => [];
    public IReadOnlyList<IPcbKeepout> Keepouts => KeepoutList;
    public IReadOnlyList<PcbDesignRule> DesignRules => Rules;
    public IReadOnlyList<IPcbComponent> Components => [];
    public IReadOnlyList<IPcbPad> Pads => PadList;
    public IReadOnlyList<IPcbVia> Vias => ViaList;
    public IReadOnlyList<IPcbTrack> Tracks => TrackList;
    public IReadOnlyList<IPcbArc> Arcs => [];
    public IReadOnlyList<IPcbText> Texts => [];
    public IReadOnlyList<IPcbRegion> Regions => [];
    public CoordRect Bounds => CoordRect.Empty;

    public IReadOnlyList<PcbCopperShape> GetCopper()
    {
        var copper = new List<PcbCopperShape>(Poured);
        foreach (var t in TrackList) copper.Add(new PcbCopperShape(t, PcbScopeTest.Track, t.Layer, t.NetName) { Lines = [(t.Start, t.End)], Radius = t.Width / 2 });
        foreach (var v in ViaList)
            foreach (var l in Layers) copper.Add(new PcbCopperShape(v, PcbScopeTest.Via, l.Id, v.NetName) { Lines = [(v.Location, v.Location)], Radius = v.Diameter / 2 });
        foreach (var p in PadList.Where(p => p.Size.X > Coord.Zero))
            foreach (var l in Layers.Where(l => p.Layer == All || p.Layer == l.Id))
            {
                Coord x = p.Size.X / 2, y = p.Size.Y / 2;
                CoordPoint At(Coord dx, Coord dy) => new(p.Location.X + dx, p.Location.Y + dy);
                copper.Add(new PcbCopperShape(p, p.HoleSize > Coord.Zero ? PcbScopeTest.ThroughHolePad : PcbScopeTest.SmdPad, l.Id, p.NetName)
                {
                    Areas = [new PcbCopperArea([At(-x, -y), At(x, -y), At(x, y), At(-x, y)], [])],
                });
            }
        return copper;
    }

    public IReadOnlyList<PcbHole> GetHoles() =>
        ViaList.Select(v => new PcbHole(v, v.Location, v.Location, v.HoleSize, true, Layers.Select(l => l.Id).ToList(), v.NetName))
            .Concat(PadList.Where(p => p.HoleSize > Coord.Zero).Select(p => new PcbHole(p, p.Location, p.Location, p.HoleSize, p.IsPlated, Layers.Select(l => l.Id).ToList(), p.NetName))).ToList();

    public IPcbTrack CreateTrack(CoordPoint start, CoordPoint end, Coord width, int layer, string? netName = null)
    {
        var t = new Track { Start = start, End = end, Width = width, Layer = layer, NetName = netName };
        TrackList.Add(t);
        return t;
    }

    public IPcbVia CreateVia(CoordPoint location, Coord diameter, Coord holeSize, int startLayer, int endLayer, string? netName = null)
    {
        var v = new Via { Location = location, Diameter = diameter, HoleSize = holeSize, StartLayer = startLayer, EndLayer = endLayer, NetName = netName };
        ViaList.Add(v);
        return v;
    }

    public IPcbArc CreateArc(CoordPoint center, Coord radius, double startAngle, double endAngle, Coord width, int layer, string? netName = null) => throw new NotSupportedException();
    public void AddComponent(IPcbComponent component) => throw new NotSupportedException();
    public bool RemoveComponent(IPcbComponent component) => throw new NotSupportedException();
    public void AddPad(IPcbPad pad) => throw new NotSupportedException();
    public bool RemovePad(IPcbPad pad) => throw new NotSupportedException();
    public void AddVia(IPcbVia via) => throw new NotSupportedException();
    public bool RemoveVia(IPcbVia via) => ViaList.Remove((Via)via);
    public void AddTrack(IPcbTrack track) => throw new NotSupportedException();
    public bool RemoveTrack(IPcbTrack track) => TrackList.Remove((Track)track);
    public void AddArc(IPcbArc arc) => throw new NotSupportedException();
    public bool RemoveArc(IPcbArc arc) => throw new NotSupportedException();
    public void AddText(IPcbText text) => throw new NotSupportedException();
    public bool RemoveText(IPcbText text) => throw new NotSupportedException();
    public void AddRegion(IPcbRegion region) => throw new NotSupportedException();
    public bool RemoveRegion(IPcbRegion region) => throw new NotSupportedException();
    public ValueTask SaveAsync(string path, SaveOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
    public ValueTask SaveAsync(Stream stream, SaveOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
