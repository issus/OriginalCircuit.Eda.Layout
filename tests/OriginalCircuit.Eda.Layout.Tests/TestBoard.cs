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
        public int Layer { get; set; }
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
        public bool IsTentedTop { get; set; }
        public bool IsTentedBottom { get; set; }
        public CoordRect Bounds => CoordRect.FromCenterAndSize(Location, Diameter, Diameter);
    }

    // A component: pads, a courtyard and solids given round its reference point as it stands unturned on the top.
    public sealed class Part : IPcbComponent
    {
        private List<List<CoordPoint>> _courtyard = [];
        private List<PcbSolid> _solids = [];
        private readonly List<Pad> _pads = [];
        private int _bottom;

        public Part(string designator, CoordPoint location, int bottomLayer) => (Designator, Location, Name, _bottom) = (designator, location, designator, bottomLayer);

        public Part WithCourtyard(double x1, double y1, double x2, double y2)
        {
            _courtyard.Add([At(x1, y1), At(x2, y1), At(x2, y2), At(x1, y2)]);
            return this;
        }

        public Part WithSolid(double x1, double y1, double x2, double y2, double bottom, double top)
        {
            _solids.Add(new PcbSolid([At(x1, y1), At(x2, y1), At(x2, y2), At(x1, y2)], Mm(bottom), Mm(top), PcbSide.Top));
            return this;
        }

        internal CoordPoint At(double x, double y) => new(Location.X + Mm(x), Location.Y + Mm(y));
        internal void Add(Pad pad) => _pads.Add(pad);

        public string Name { get; set; }
        public string? Description { get; set; }
        public CoordRect Bounds => CoordRect.Empty;
        public Coord Height { get; set; }
        public int Layer { get; private set; } = 1;
        public string? Designator { get; }
        public IReadOnlyList<string> SchematicPath { get; init; } = [];
        public CoordPoint Location { get; private set; }
        public double Rotation { get; private set; }
        public bool Locked { get; set; }
        public IReadOnlyList<IReadOnlyList<CoordPoint>> Courtyard => _courtyard;
        public IReadOnlyList<PcbSolid> Solids => _solids;
        public IReadOnlyList<IPcbPad> Pads => _pads;

        private void Each(Func<CoordPoint, CoordPoint> to)
        {
            foreach (var p in _pads) p.Location = to(p.Location);
            _courtyard = _courtyard.Select(l => l.Select(to).ToList()).ToList();
            _solids = _solids.Select(s => s with { Outline = s.Outline.Select(to).ToList() }).ToList();
        }

        public void MoveTo(CoordPoint location)
        {
            Coord dx = location.X - Location.X, dy = location.Y - Location.Y;
            Each(p => new CoordPoint(p.X + dx, p.Y + dy));
            Location = location;
        }

        public void RotateBy(double degrees, CoordPoint? center = null)
        {
            var about = center ?? Location;
            Each(p => p.RotateAround(about, degrees));
            Location = Location.RotateAround(about, degrees);
            Rotation = ((Rotation + degrees) % 360 + 360) % 360;
        }

        public void Flip()
        {
            var x = Location.X;
            Each(p => new CoordPoint(x + x - p.X, p.Y));
            Layer = Layer == 1 ? _bottom : 1;
            foreach (var p in _pads.Where(p => p.Layer != All)) p.Layer = p.Layer == 1 ? _bottom : 1;
            _solids = _solids.Select(s => s with { Side = s.Side == PcbSide.Top ? PcbSide.Bottom : PcbSide.Top }).ToList();
            Rotation = ((180 - Rotation) % 360 + 360) % 360;
        }

        public IReadOnlyList<IPcbTrack> Tracks => [];
        public IReadOnlyList<IPcbVia> Vias => [];
        public IReadOnlyList<IPcbArc> Arcs => [];
        public IReadOnlyList<IPcbText> Texts => [];
        public IReadOnlyList<IPcbRegion> Regions => [];
        public void AddPad(IPcbPad pad) => throw new NotSupportedException();
        public bool RemovePad(IPcbPad pad) => throw new NotSupportedException();
        public void AddTrack(IPcbTrack track) => throw new NotSupportedException();
        public bool RemoveTrack(IPcbTrack track) => throw new NotSupportedException();
        public void AddVia(IPcbVia via) => throw new NotSupportedException();
        public bool RemoveVia(IPcbVia via) => throw new NotSupportedException();
        public void AddArc(IPcbArc arc) => throw new NotSupportedException();
        public bool RemoveArc(IPcbArc arc) => throw new NotSupportedException();
        public void AddText(IPcbText text) => throw new NotSupportedException();
        public bool RemoveText(IPcbText text) => throw new NotSupportedException();
        public void AddRegion(IPcbRegion region) => throw new NotSupportedException();
        public bool RemoveRegion(IPcbRegion region) => throw new NotSupportedException();
    }

    public List<Part> PartList { get; } = [];

    public Part AddPart(string designator, double x, double y, params string[] path)
    {
        var part = new Part(designator, P(x, y), Layers[^1].Id) { SchematicPath = path };
        PartList.Add(part);
        return part;
    }

    // A pad of a component, given from its reference point.
    public Pad AddPad(Part part, string net, double x, double y, double width = 1, double height = 1, double hole = 0, bool plated = true)
    {
        var at = part.At(x, y);
        var pad = AddPad(net, at.X.ToMm(), at.Y.ToMm(), width, height, hole > 0 ? All : 1, hole, plated);
        pad.Designator = (part.Pads.Count + 1).ToString();
        part.Add(pad);
        return pad;
    }

    public sealed class Arc : IPcbArc
    {
        public CoordPoint Center { get; set; }
        public Coord Radius { get; set; }
        public double StartAngle { get; set; }
        public double EndAngle { get; set; }
        public Coord Width { get; set; }
        public int Layer { get; init; }
        public string? NetName { get; set; }
        public CoordRect Bounds => CoordRect.FromCenterAndSize(Center, Radius * 2, Radius * 2);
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
    public bool TentsVias { get; init; }     // what its rules say of vias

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
    public void Rename(int layer, string name) => Layers = Layers.Select(l => l.Id == layer ? l with { Name = name } : l).ToList();
    public PcbOutline? Outline { get; set; }
    public CoordPoint Origin { get; set; }
    public List<PcbStackLayerInfo> StackupList { get; } = [];
    public List<PcbImpedanceProfile> Profiles { get; } = [];
    public IReadOnlyList<PcbStackLayerInfo> Stackup => StackupList;
    public IReadOnlyList<PcbImpedanceProfile> ImpedanceProfiles => Profiles;
    public IReadOnlyList<IPcbNet> Nets => PadList.Select(p => p.NetName).OfType<string>().Distinct().Select(n => new Net(n)).ToList();
    public IReadOnlyList<PcbClass> Classes => ClassList;
    public List<PcbSignalPath> SignalPathList { get; } = [];
    public IReadOnlyList<PcbSignalPath> SignalPaths => SignalPathList;
    public IReadOnlyList<IPcbDifferentialPair> DifferentialPairs => PairList;
    public sealed record Zone(string? Name, string? NetName, IReadOnlyList<int> Layers, IReadOnlyList<PcbOutlineEdge> Outline, int PourOrder) : IPcbZone;
    public List<Zone> ZoneList { get; } = [];
    public IReadOnlyList<IPcbZone> Zones => ZoneList;

    // A zone with the copper it was poured to: each piece a loop of corners.
    public Zone AddZone(string net, int layer, params (double X, double Y)[][] pieces)
    {
        var all = pieces.SelectMany(p => p).ToList();
        var (x0, y0, x1, y1) = (all.Min(p => p.X), all.Min(p => p.Y), all.Max(p => p.X), all.Max(p => p.Y));
        var zone = new Zone($"Z{ZoneList.Count + 1}", net, [layer], [PcbOutlineEdge.Line(P(x0, y0)), PcbOutlineEdge.Line(P(x1, y0)), PcbOutlineEdge.Line(P(x1, y1)), PcbOutlineEdge.Line(P(x0, y1))], ZoneList.Count);
        ZoneList.Add(zone);
        foreach (var piece in pieces) Poured.Add(new PcbCopperShape(new object(), PcbScopeTest.Zone, layer, net) { Areas = [new PcbCopperArea(piece.Select(p => P(p.X, p.Y)).ToList(), [])], Zone = zone });
        return zone;
    }

    public static (double, double)[] Box(double x0, double y0, double x1, double y1) => [(x0, y0), (x1, y0), (x1, y1), (x0, y1)];
    public IReadOnlyList<IPcbKeepout> Keepouts => KeepoutList;
    public IReadOnlyList<PcbDesignRule> DesignRules => Rules;
    public IReadOnlyList<IPcbComponent> Components => PartList;
    public IReadOnlyList<IPcbPad> Pads => PadList;
    public IReadOnlyList<IPcbVia> Vias => ViaList;
    public IReadOnlyList<IPcbTrack> Tracks => TrackList;
    public List<Arc> ArcList { get; } = [];
    public IReadOnlyList<IPcbArc> Arcs => ArcList;
    public IReadOnlyList<IPcbText> Texts => [];
    public IReadOnlyList<IPcbRegion> Regions => [];
    public CoordRect Bounds => CoordRect.Empty;

    public IReadOnlyList<PcbCopperShape> GetCopper()
    {
        var copper = new List<PcbCopperShape>(Poured);
        foreach (var t in TrackList) copper.Add(new PcbCopperShape(t, PcbScopeTest.Track, t.Layer, t.NetName) { Lines = [(t.Start, t.End)], Radius = t.Width / 2 });
        foreach (var a in ArcList)
        {
            var sweep = ((a.EndAngle - a.StartAngle) % 360 + 360) % 360;
            var from = new CoordPoint(a.Center.X + a.Radius, a.Center.Y);
            var points = Enumerable.Range(0, 19).Select(i => from.RotateAround(a.Center, a.StartAngle + sweep * i / 18)).ToList();
            copper.Add(new PcbCopperShape(a, PcbScopeTest.Arc, a.Layer, a.NetName) { Lines = points.Zip(points.Skip(1)).ToList(), Radius = a.Width / 2, Tolerance = Coord.FromMm(a.Radius.ToMm() * (1 - Math.Cos(sweep / 36 * Math.PI / 180))) });
        }
        foreach (var v in ViaList)
            foreach (var l in Layers) copper.Add(new PcbCopperShape(v, PcbScopeTest.Via, l.Id, v.NetName) { Lines = [(v.Location, v.Location)], Radius = v.Diameter / 2 });
        foreach (var p in PadList.Where(p => p.Size.X > Coord.Zero))
            foreach (var l in Layers.Where(l => p.Layer == All || p.Layer == l.Id))
            {
                Coord x = p.Size.X / 2, y = p.Size.Y / 2;
                CoordPoint At(Coord dx, Coord dy) => new(p.Location.X + dx, p.Location.Y + dy);
                copper.Add(new PcbCopperShape(p, p.HoleSize > Coord.Zero ? PcbScopeTest.ThroughHolePad : PcbScopeTest.SmdPad, l.Id, p.NetName)
                {
                    Areas = [new PcbCopperArea([At(-x, -y), At(x, -y), At(x, y), At(-x, y)], [])], Component = PartList.FirstOrDefault(c => c.Pads.Contains(p)),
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

    public IPcbVia CreateVia(CoordPoint location, Coord diameter, Coord holeSize, int startLayer, int endLayer, string? netName = null, IPcbVia? like = null)
    {
        var v = new Via { Location = location, Diameter = diameter, HoleSize = holeSize, StartLayer = startLayer, EndLayer = endLayer, NetName = netName, IsTentedTop = like?.IsTentedTop ?? TentsVias, IsTentedBottom = like?.IsTentedBottom ?? TentsVias };
        ViaList.Add(v);
        return v;
    }

    public IPcbArc CreateArc(CoordPoint center, Coord radius, double startAngle, double endAngle, Coord width, int layer, string? netName = null)
    {
        var a = new Arc { Center = center, Radius = radius, StartAngle = startAngle, EndAngle = endAngle, Width = width, Layer = layer, NetName = netName };
        ArcList.Add(a);
        return a;
    }

    public IPcbNet AddNet(string name) => throw new NotSupportedException();
    public IPcbDifferentialPair CreateDifferentialPair(string name, string positiveNetName, string negativeNetName)
    {
        PairList.Add(new Pair(name, positiveNetName, negativeNetName));
        return PairList[^1];
    }

    public void AddClass(PcbClass pcbClass)
    {
        RemoveClass(pcbClass.Kind, pcbClass.Name);
        ClassList.Add(pcbClass);
    }

    public bool RemoveClass(PcbClassKind kind, string name) => ClassList.RemoveAll(c => c.Kind == kind && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) > 0;

    public void AddSignalPath(PcbSignalPath path)
    {
        RemoveSignalPath(path.Name);
        SignalPathList.Add(path);
    }

    public bool RemoveSignalPath(string name) => SignalPathList.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) > 0;
    public void SetOutline(PcbOutline outline) => Outline = outline;
    public IPcbZone CreateZone(IReadOnlyList<PcbOutlineEdge> outline, int layer, string? netName = null, string? name = null, int pourOrder = 0, IPcbZone? like = null)
    {
        var zone = new Zone(name, netName, [layer], outline, pourOrder);
        ZoneList.Add(zone);
        return zone;
    }

    public bool RemoveZone(IPcbZone zone)
    {
        Poured.RemoveAll(p => ReferenceEquals(p.Zone, zone));
        return ZoneList.RemoveAll(z => ReferenceEquals(z, zone)) > 0;
    }

    public void ChangeDesignRule(string name, PcbRuleConstraint constraint)
    {
        var at = Rules.FindIndex(r => r.Name == name && r.Constraint.GetType() == constraint.GetType());
        if (at < 0) throw new ArgumentException($"no rule {name}");
        Rules[at] = Rules[at] with { Constraint = constraint };
    }

    public void CreateKeepout(IReadOnlyList<CoordPoint> outline, IReadOnlyList<int> layers, bool blocksTracks = true, bool blocksVias = true, bool blocksPours = true) =>
        KeepoutList.Add(new Keepout(outline, layers, blocksTracks, blocksVias, blocksPours));
    public void AddDesignRule(PcbDesignRule rule)
    {
        bool IsLater(PcbDesignRule r) => r.Constraint.GetType() == rule.Constraint.GetType() && r.Priority >= rule.Priority;
        if (Rules.Any(r => IsLater(r) && r.Priority == rule.Priority))
            for (var i = 0; i < Rules.Count; i++) if (IsLater(Rules[i])) Rules[i] = Rules[i] with { Priority = Rules[i].Priority + 1 };
        Rules.Add(rule);
    }

    public bool RemoveDesignRule(string name) => Rules.RemoveAll(r => r.Name == name) > 0;
    public void AddComponent(IPcbComponent component) => throw new NotSupportedException();
    public bool RemoveComponent(IPcbComponent component) => throw new NotSupportedException();
    public void AddPad(IPcbPad pad) => throw new NotSupportedException();
    public bool RemovePad(IPcbPad pad) => throw new NotSupportedException();
    public void AddVia(IPcbVia via) => throw new NotSupportedException();
    public bool RemoveVia(IPcbVia via) => ViaList.Remove((Via)via);
    public void AddTrack(IPcbTrack track) => throw new NotSupportedException();
    public bool RemoveTrack(IPcbTrack track) => TrackList.Remove((Track)track);
    public void AddArc(IPcbArc arc) => throw new NotSupportedException();
    public bool RemoveArc(IPcbArc arc) => ArcList.Remove((Arc)arc);
    public void AddText(IPcbText text) => throw new NotSupportedException();
    public bool RemoveText(IPcbText text) => throw new NotSupportedException();
    public void AddRegion(IPcbRegion region) => throw new NotSupportedException();
    public bool RemoveRegion(IPcbRegion region) => throw new NotSupportedException();
    public ValueTask SaveAsync(string path, SaveOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
    public ValueTask SaveAsync(Stream stream, SaveOptions? options = null, CancellationToken ct = default) => throw new NotSupportedException();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
