using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What is wrong with where a component is.</summary>
public enum PlacementFindingKind
{
    /// <summary>Its courtyard and another component's on the same side overlap.</summary>
    CourtyardOverlap,

    /// <summary>A pad with a hole is under a component on the other side.</summary>
    LeadUnderPart,

    /// <summary>A pad, or the whole component, is off the board or in a cut-out.</summary>
    OffBoard,

    /// <summary>Its courtyard reaches over the board's edge, as a connector's may.</summary>
    OverEdge,

    /// <summary>A pad is nearer the board's edge than its rule allows.</summary>
    NearEdge,

    /// <summary>A pad is too near another component's.</summary>
    PadsTooNear,

    /// <summary>A hole is too near another.</summary>
    HolesTooNear,

    /// <summary>A pad is too near a track, via or other copper of another net.</summary>
    OnCopper,

    /// <summary>A pad is in a keepout.</summary>
    InKeepout,

    /// <summary>It is higher, or lower, than its rule allows.</summary>
    Height,

    /// <summary>It is nearer another component than their rule allows, or does not fit under or over it.</summary>
    TooNear,
}

/// <summary>Something wrong with where a component is.</summary>
/// <param name="Kind">What.</param>
/// <param name="Component">The component; null for copper moved with a group.</param>
/// <param name="Other">What it is wrong with: another component, a track or via, a keepout; null for the board's edge.</param>
/// <param name="At">Where.</param>
/// <param name="Actual">How deep the overlap is or how far over the edge, or the distance or height found.</param>
/// <param name="Required">The distance or height asked for; zero for an overlap.</param>
/// <param name="Message">The finding in words.</param>
public sealed record PlacementFinding(PlacementFindingKind Kind, IPcbComponent? Component, object? Other, CoordPoint At, Coord Actual, Coord Required, string Message);

/// <summary>Where a component stands.</summary>
/// <param name="Location">Its reference point.</param>
/// <param name="Rotation">How far it is turned, in degrees anticlockwise, as <see cref="IPcbComponent.Rotation"/> has it.</param>
/// <param name="Side">The side of the board it is on.</param>
public readonly record struct PartPose(CoordPoint Location, double Rotation, PcbSide Side);

/// <summary>A way on the board as seen from the top.</summary>
public enum Direction
{
    /// <summary>Towards lower X.</summary>
    Left,

    /// <summary>Towards higher X.</summary>
    Right,

    /// <summary>Towards higher Y.</summary>
    Up,

    /// <summary>Towards lower Y.</summary>
    Down,
}

/// <summary>What of two components to line up.</summary>
public enum LineUp
{
    /// <summary>The middles of their courtyards.</summary>
    Middles,

    /// <summary>Their left or lower edges.</summary>
    LowEdges,

    /// <summary>Their right or upper edges.</summary>
    HighEdges,

    /// <summary>Their reference points.</summary>
    Origins,
}

/// <summary>A way round through pads, as the current of a switching converter takes it.</summary>
/// <param name="Area">The area it encloses, in square millimetres.</param>
/// <param name="Length">Its length.</param>
public sealed record PadLoop(double Area, Coord Length);

/// <summary>A pad on the way along a net.</summary>
/// <param name="Pad">The pad.</param>
/// <param name="Component">The component it is of; null for a free pad.</param>
/// <param name="Distance">How far along the copper it is; across a pour in a straight line.</param>
/// <param name="Vias">How many vias are passed on the way.</param>
/// <param name="Behind">The pad last passed on the way to it, which the current has to cross; null when none is.</param>
public sealed record PathStep(IPcbPad Pad, IPcbComponent? Component, Coord Distance, int Vias, IPcbPad? Behind);

/// <summary>Which way a connector opens, and where the board's edge is.</summary>
/// <param name="Opening">The way it opens, in degrees anticlockwise from the right; null when its shape does not tell.</param>
/// <param name="Edge">The way to the nearest edge of the board, in degrees.</param>
/// <param name="EdgeDistance">How far its courtyard is from that edge; negative when it reaches over it.</param>
public sealed record ConnectorFacing(double? Opening, double Edge, Coord EdgeDistance)
{
    /// <summary>Whether it opens towards the edge; null when that cannot be told.</summary>
    public bool? FacesEdge => Opening is { } o ? Math.Abs(Math.IEEERemainder(o - Edge, 360)) <= 45 : null;
}

/// <summary>
/// Places a board's components: checks where they are, says what one would hit elsewhere before it is moved, and moves it.
/// It reads the board once and keeps up with what it moves itself; make another when the board has changed otherwise.
/// </summary>
public sealed class BoardPlacement
{
    private const double Least = 0.001 * LayoutBoard.Millimetre;   // an overlap less than this is rounding

    // A component with all that matters of it, where it stands or would stand.
    private sealed class Part
    {
        public required IPcbComponent Component;
        public required PartPose Pose;
        public required CopperArea[] Courtyard;
        public required bool IsEstimated;                         // no courtyard is drawn: the ground its pads and solids cover
        public required (CopperArea Area, double Bottom, double Top, PcbSide Side)[] Solids;
        public required List<CopperShape> Copper;
        public required List<(PcbHole Hole, Pt Start, Pt End)> Holes;
        public double MinX, MinY, MaxX, MaxY;

        public string Name => Component.Designator ?? Component.Name;

        public Part Measure()
        {
            var points = Courtyard.SelectMany(a => a.Outer).ToList();
            if (points.Count == 0) (MinX, MinY, MaxX, MaxY) = (1, 1, 0, 0);
            else (MinX, MinY, MaxX, MaxY) = (points.Min(p => p.X), points.Min(p => p.Y), points.Max(p => p.X), points.Max(p => p.Y));
            return this;
        }
    }

    // A move without stretching: mirrored left to right first when asked, then turned, both about a point, then shifted.
    internal readonly record struct Move(Pt About, bool Mirror, double Degrees, Pt Shift)
    {
        public Pt Of(Pt p)
        {
            var d = p - About;
            if (Mirror) d = new Pt(-d.X, d.Y);
            return About + d.Rotate(Degrees) + Shift;
        }

        public CopperArea Of(CopperArea a)
        {
            var move = this;
            return new CopperArea(a.Outer.Select(p => move.Of(p)).ToArray(), a.Holes.Select(h => h.Select(p => move.Of(p)).ToArray()).ToArray());
        }
    }

    private readonly LayoutBoard _board;
    private readonly BoardRules _rules;
    private readonly Dictionary<IPcbComponent, Part> _parts = new(ReferenceEqualityComparer.Instance);
    private readonly int[] _layers;
    private readonly List<(PcbHole Hole, Pt Start, Pt End)> _loose;   // the holes that belong to no component

    /// <summary>Reads a board.</summary>
    /// <param name="board">The board.</param>
    /// <param name="leaveOut">Copper to take as not there, such as routing to be done again; null for none.</param>
    public BoardPlacement(IPcbDocument board, Func<object, bool>? leaveOut = null)
    {
        _rules = new BoardRules(board);
        _board = new LayoutBoard(board, _rules, leaveOut);
        _layers = _board.Copper.Select(l => l.Id).ToArray();
        var copper = _board.Shapes.Where(s => s.Component is not null).ToLookup(s => s.Component!, (IEqualityComparer<IPcbComponent>)ReferenceEqualityComparer.Instance);
        var owner = new Dictionary<object, IPcbComponent>(ReferenceEqualityComparer.Instance);
        foreach (var c in board.Components) foreach (var pad in c.Pads) owner[pad] = c;
        var holes = _board.Holes.Where(h => owner.ContainsKey(h.Source)).ToLookup(h => owner[h.Source], (IEqualityComparer<IPcbComponent>)ReferenceEqualityComparer.Instance);
        _loose = _board.Holes.Where(h => !owner.ContainsKey(h.Source)).Select(h => (h, Pt.Of(h.Start), Pt.Of(h.End))).ToList();
        foreach (var c in board.Components)
        {
            var shapes = copper[c].ToList();
            var solids = c.Solids.Where(s => s.Outline.Count >= 3).Select(s => (new CopperArea(s.Outline.Select(Pt.Of).ToArray()), (double)s.Bottom.ToRaw(), (double)s.Top.ToRaw(), s.Side)).ToArray();
            var courtyard = c.Courtyard.Where(l => l.Count >= 3).Select(l => new CopperArea(l.Select(Pt.Of).ToArray())).ToArray();
            var estimated = courtyard.Length == 0;
            if (estimated && Hull(shapes.SelectMany(Corners).Concat(solids.SelectMany(s => s.Item1.Outer))) is { Length: >= 3 } hull) courtyard = [new CopperArea(hull)];
            _parts[c] = new Part
            {
                Component = c, Pose = new PartPose(c.Location, c.Rotation, SideOf(c)), Courtyard = courtyard, IsEstimated = estimated, Solids = solids, Copper = shapes,
                Holes = holes[c].Select(h => (h, Pt.Of(h.Start), Pt.Of(h.End))).ToList(),
            }.Measure();
        }
    }

    private PcbSide SideOf(IPcbComponent c) => _board.Copper.FirstOrDefault(l => l.Id == c.Layer)?.Side is PcbSide.Bottom ? PcbSide.Bottom : PcbSide.Top;

    private Part Of(IPcbComponent c) => _parts.TryGetValue(c, out var part) ? part : throw new ArgumentException("The component is not on the board.", nameof(c));

    /// <summary>The components' own poses, to start from.</summary>
    /// <param name="component">The component.</param>
    /// <returns>Where it stands.</returns>
    public PartPose PoseOf(IPcbComponent component) => Of(component).Pose;

    /// <summary>Finds everything wrong with where the components are.</summary>
    /// <returns>What it finds, each two components once.</returns>
    public IReadOnlyList<PlacementFinding> Check()
    {
        var number = 0;
        var order = _parts.Values.ToDictionary(p => p.Component, _ => number++, (IEqualityComparer<IPcbComponent>)ReferenceEqualityComparer.Instance);
        return _parts.Values.SelectMany(p => Examine(p, o => order[o] < order[p.Component], null)).ToList();
    }

    /// <summary>Says what a component would hit somewhere, without moving it.</summary>
    /// <param name="component">The component.</param>
    /// <param name="pose">Where it would stand.</param>
    /// <returns>What would be wrong; empty when it fits.</returns>
    public IReadOnlyList<PlacementFinding> Try(IPcbComponent component, PartPose pose) =>
        Examine(Moved(Of(component), MoveTo(Of(component).Pose, pose), pose), o => ReferenceEquals(o, component), null).ToList();

    /// <summary>Finds the nearest place to the one asked for where a component hits nothing.</summary>
    /// <param name="component">The component.</param>
    /// <param name="pose">Where it would best stand.</param>
    /// <param name="within">How far from there to look.</param>
    /// <returns>The pose, turned as asked; null when there is no room that near.</returns>
    public PartPose? NearestFit(IPcbComponent component, PartPose pose, Coord within)
    {
        if (Try(component, pose).Count == 0) return pose;
        foreach (var at in Around(pose.Location, Coord.FromMm(0.1), within))
            if (Try(component, pose with { Location = at }) is { Count: 0 }) return pose with { Location = at };
        return null;
    }

    // Places round one, the nearest first.
    internal static IEnumerable<CoordPoint> Around(CoordPoint centre, Coord step, Coord within)
    {
        for (var ring = 1; ring * (long)step.ToRaw() <= within.ToRaw(); ring++)
        {
            var count = 8 * Math.Max(1, (ring * 6 + 7) / 8);   // straight along the axes among them
            for (var i = 0; i < count; i++)
                yield return (Pt.Of(centre) + new Pt(ring * (double)step.ToRaw(), 0).Rotate(360.0 * i / count)).ToCoordPoint();
        }
    }

    /// <summary>Moves a component on the board. What it was joined to stays behind; see <see cref="RoutingRepair"/>.</summary>
    /// <param name="component">The component.</param>
    /// <param name="pose">Where it is to stand.</param>
    public void Place(IPcbComponent component, PartPose pose)
    {
        var part = Of(component);
        var moved = Moved(part, MoveTo(part.Pose, pose), pose);
        Put(component, part.Pose, pose);
        Replace(part, moved);
    }

    internal static void Put(IPcbComponent component, PartPose from, PartPose to)
    {
        if (to.Side != from.Side) component.Flip();
        if (Math.IEEERemainder(to.Rotation - component.Rotation, 360) is var turn && Math.Abs(turn) > 1e-9) component.RotateBy(turn);
        component.MoveTo(to.Location);
    }

    private void Replace(Part old, Part moved)
    {
        foreach (var s in old.Copper) _board.Index.Remove(s);
        foreach (var s in moved.Copper) _board.Index.Add(s);
        _parts[old.Component] = moved;
    }

    /// <summary>Works out where a component stands beside another, its courtyard a gap away from the other's.</summary>
    /// <param name="component">The component to place.</param>
    /// <param name="way">The side of the other it goes on.</param>
    /// <param name="other">The other component.</param>
    /// <param name="gap">The distance between the courtyards.</param>
    /// <param name="lineUp">What of the two to line up along the other axis.</param>
    /// <param name="pose">How it is to be turned and on which side of the board; null for as it is.</param>
    /// <returns>The pose, for <see cref="Try"/> or <see cref="Place"/>.</returns>
    public PartPose Beside(IPcbComponent component, Direction way, IPcbComponent other, Coord gap, LineUp lineUp = LineUp.Middles, PartPose? pose = null)
    {
        var start = pose ?? PoseOf(component);
        var a = Moved(Of(component), MoveTo(PoseOf(component), start), start);
        var b = Of(other);
        if (a.Courtyard.Length == 0 || b.Courtyard.Length == 0) throw new ArgumentException("A component without a courtyard, pads or solids has no edges.");
        double g = gap.ToRaw(), dx = 0, dy = 0;
        switch (way)
        {
            case Direction.Left: dx = b.MinX - g - a.MaxX; break;
            case Direction.Right: dx = b.MaxX + g - a.MinX; break;
            case Direction.Up: dy = b.MaxY + g - a.MinY; break;
            case Direction.Down: dy = b.MinY - g - a.MaxY; break;
        }
        double Along(double minA, double maxA, Coord originA, double minB, double maxB, Coord originB) => lineUp switch
        {
            LineUp.LowEdges => minB - minA,
            LineUp.HighEdges => maxB - maxA,
            LineUp.Origins => originB.ToRaw() - originA.ToRaw(),
            _ => (minB + maxB - minA - maxA) / 2,
        };
        if (way is Direction.Left or Direction.Right) dy = Along(a.MinY, a.MaxY, start.Location.Y, b.MinY, b.MaxY, b.Pose.Location.Y);
        else dx = Along(a.MinX, a.MaxX, start.Location.X, b.MinX, b.MaxX, b.Pose.Location.X);
        return start with { Location = (Pt.Of(start.Location) + new Pt(dx, dy)).ToCoordPoint() };
    }

    /// <summary>Works out where a component stands with one of its pads at a place.</summary>
    /// <param name="component">The component to place.</param>
    /// <param name="pad">One of its pads.</param>
    /// <param name="target">Where the pad's centre is to be, such as another pad's.</param>
    /// <param name="alongX">Whether to line the pad up in X.</param>
    /// <param name="alongY">Whether to line it up in Y.</param>
    /// <param name="pose">How it is to be turned and on which side, and where it is in what is not lined up; null for as it is.</param>
    /// <returns>The pose, for <see cref="Try"/> or <see cref="Place"/>.</returns>
    public PartPose WithPadAt(IPcbComponent component, IPcbPad pad, CoordPoint target, bool alongX = true, bool alongY = true, PartPose? pose = null)
    {
        var start = pose ?? PoseOf(component);
        var at = MoveTo(PoseOf(component), start).Of(Pt.Of(pad.Location));
        var to = Pt.Of(target) - at;
        return start with { Location = (Pt.Of(start.Location) + new Pt(alongX ? to.X : 0, alongY ? to.Y : 0)).ToCoordPoint() };
    }

    /// <summary>Says what a group of components would hit if it moved as a block.</summary>
    /// <param name="components">The components.</param>
    /// <param name="dx">How far to the right.</param>
    /// <param name="dy">How far up.</param>
    /// <param name="degrees">How far to turn the block anticlockwise about <paramref name="about"/> first.</param>
    /// <param name="about">The point to turn it about; null for the middle of the block.</param>
    /// <param name="withCopper">Whether the tracks and vias that join only pads of the group go with it.</param>
    /// <returns>What would be wrong; what is already wrong within the group is left out.</returns>
    public IReadOnlyList<PlacementFinding> TryGroup(IReadOnlyCollection<IPcbComponent> components, Coord dx, Coord dy, double degrees = 0, CoordPoint? about = null, bool withCopper = true)
    {
        var (parts, copper, _) = Group(components, dx, dy, degrees, about, withCopper);
        var group = components.ToHashSet<IPcbComponent>(ReferenceEqualityComparer.Instance);
        var gone = copper.Select(c => c.Old.Source).ToHashSet<object>(ReferenceEqualityComparer.Instance);
        var findings = parts.SelectMany(p => Examine(p.New, group.Contains, gone.Contains)).ToList();
        foreach (var (_, s) in copper)
            foreach (var o in _board.Index.Near(s, _rules.LargestClearance).ToList())
                if (o.Zone is null && !gone.Contains(o.Source) && !(o.Component is { } c && group.Contains(c)) && ClearanceCheck.Differ(s, o)
                    && Nearness(s, o) is var (gap, required, at))
                    findings.Add(new PlacementFinding(PlacementFindingKind.OnCopper, o.Component, o.Source, at.ToCoordPoint(), Whole(gap), Whole(required),
                        $"{LayoutBoard.Describe(s)} would be {Mm(gap)} mm from {LayoutBoard.Describe(o)}, not {Mm(required)}"));
        return findings;
    }

    /// <summary>Moves a group of components as a block.</summary>
    /// <param name="components">The components.</param>
    /// <param name="dx">How far to the right.</param>
    /// <param name="dy">How far up.</param>
    /// <param name="degrees">How far to turn the block anticlockwise about <paramref name="about"/> first.</param>
    /// <param name="about">The point to turn it about; null for the middle of the block.</param>
    /// <param name="withCopper">Whether the tracks and vias that join only pads of the group go with it. Zones stay.</param>
    /// <returns>The tracks, arcs and vias that went with it.</returns>
    public IReadOnlyList<object> MoveGroup(IReadOnlyCollection<IPcbComponent> components, Coord dx, Coord dy, double degrees = 0, CoordPoint? about = null, bool withCopper = true)
    {
        var (parts, copper, move) = Group(components, dx, dy, degrees, about, withCopper);
        foreach (var (old, moved) in parts)
        {
            if (degrees != 0) old.Component.RotateBy(degrees);
            old.Component.MoveTo(moved.Pose.Location);
            Replace(old, moved);
        }
        CoordPoint At(CoordPoint p) => move.Of(Pt.Of(p)).ToCoordPoint();
        var sources = copper.Select(c => c.Old.Source).Distinct(ReferenceEqualityComparer.Instance).ToList();
        foreach (var o in sources)
            switch (o)
            {
                case IPcbTrack t: (t.Start, t.End) = (At(t.Start), At(t.End)); break;
                case IPcbVia v: v.Location = At(v.Location); break;
                case IPcbArc a: a.Center = At(a.Center); a.StartAngle += degrees; a.EndAngle += degrees; break;
            }
        for (var i = 0; i < _loose.Count; i++)
            if (sources.Contains(_loose[i].Hole.Source, ReferenceEqualityComparer.Instance)) _loose[i] = (_loose[i].Hole, move.Of(_loose[i].Start), move.Of(_loose[i].End));
        foreach (var (old, moved) in copper)
        {
            _board.Index.Remove(old);
            _board.Index.Add(moved);
            _board.Shapes.Remove(old);
            _board.Shapes.Add(moved);
        }
        return sources!;
    }

    private (List<(Part Old, Part New)> Parts, List<(CopperShape Old, CopperShape New)> Copper, Move Move) Group(IReadOnlyCollection<IPcbComponent> components, Coord dx, Coord dy, double degrees, CoordPoint? about, bool withCopper)
    {
        var parts = components.Select(Of).ToList();
        var boxed = parts.Where(p => p.Courtyard.Length > 0).ToList();
        var centre = about is { } a ? Pt.Of(a) : boxed.Count == 0 ? default : new Pt((boxed.Min(p => p.MinX) + boxed.Max(p => p.MaxX)) / 2, (boxed.Min(p => p.MinY) + boxed.Max(p => p.MaxY)) / 2);
        var move = new Move(centre, false, degrees, new Pt(dx.ToRaw(), dy.ToRaw()));
        var moved = parts.Select(p => (p, Moved(p, move, p.Pose with { Location = move.Of(Pt.Of(p.Pose.Location)).ToCoordPoint(), Rotation = p.Pose.Rotation + degrees }))).ToList();
        var copper = withCopper ? OwnCopper(components.ToHashSet<IPcbComponent>(ReferenceEqualityComparer.Instance)).Select(s => (s, Moved(s, move, s.Layer))).ToList() : [];
        return (moved, copper, move);
    }

    // The routing joined to pads of the group and to no others. Poured copper and planes join nothing here.
    private List<CopperShape> OwnCopper(HashSet<IPcbComponent> group)
    {
        static bool IsRouting(CopperShape s) => s.Component is null && s.Zone is null && !s.IsBareHole && s.Source is IPcbTrack or IPcbArc or IPcbVia;
        var bySource = _board.Shapes.Where(IsRouting).ToLookup(s => s.Source, (IEqualityComparer<object>)ReferenceEqualityComparer.Instance);
        var result = new List<CopperShape>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var pad in group.SelectMany(c => _parts[c].Copper))
            foreach (var start in Touching(pad).Where(IsRouting))
            {
                if (!seen.Add(start.Source)) continue;
                var piece = new List<object> { start.Source };
                var own = true;
                for (var i = 0; i < piece.Count; i++)
                    foreach (var s in bySource[piece[i]])
                        foreach (var o in Touching(s))
                            if (IsRouting(o)) { if (seen.Add(o.Source)) piece.Add(o.Source); }
                            else if (o.Source is IPcbPad && !(o.Component is { } c && group.Contains(c))) own = false;
                if (own) result.AddRange(piece.SelectMany(p => bySource[p]));
            }
        return result;

        List<CopperShape> Touching(CopperShape s) => _board.Index.Near(s, 1).ToList().Where(o => !ReferenceEquals(o.Source, s.Source) && !o.IsBareHole
            && string.Equals(o.Net, s.Net, StringComparison.OrdinalIgnoreCase) && CopperShape.Gap(s, o, s.Slack + o.Slack + 1).Gap <= s.Slack + o.Slack + 1).ToList();
    }

    // The routing that belongs to a block of parts: what joins only them, and what joins no pad at all and lies on their ground,
    // such as stitching vias.
    internal List<CopperShape> BlockCopper(IReadOnlyCollection<IPcbComponent> block)
    {
        var group = block.ToHashSet<IPcbComponent>(ReferenceEqualityComparer.Instance);
        var result = OwnCopper(group);
        if (GroundOf(block) is not { } ground) return result;
        static bool IsRouting(CopperShape s) => s.Component is null && s.Zone is null && !s.IsBareHole && s.Source is IPcbTrack or IPcbArc or IPcbVia;
        var bySource = _board.Shapes.Where(IsRouting).ToLookup(s => s.Source, (IEqualityComparer<object>)ReferenceEqualityComparer.Instance);
        var seen = result.Select(s => s.Source).ToHashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var start in _board.Shapes.Where(s => IsRouting(s) && Within(s)).ToList())
        {
            if (!seen.Add(start.Source)) continue;
            var piece = new List<object> { start.Source };
            var own = true;
            for (var i = 0; i < piece.Count; i++)
                foreach (var s in bySource[piece[i]])
                {
                    own &= Within(s);
                    foreach (var o in _board.Index.Near(s, 1).ToList())
                    {
                        if (ReferenceEquals(o.Source, s.Source) || o.IsBareHole || o.Zone is not null || !string.Equals(o.Net, s.Net, StringComparison.OrdinalIgnoreCase)
                            || CopperShape.Gap(s, o, s.Slack + o.Slack + 1).Gap > s.Slack + o.Slack + 1) continue;
                        if (!IsRouting(o)) own = false;
                        else if (seen.Add(o.Source)) piece.Add(o.Source);
                    }
                }
            if (own) result.AddRange(piece.SelectMany(p => bySource[p]));
        }
        return result;

        bool Within(CopperShape s) => s.Lines.Length > 0 && s.Lines.All(l => ground.Contains(l.A) && ground.Contains(l.B));
    }

    // The ground a block of parts covers, with what lies between them.
    internal CopperArea? GroundOf(IReadOnlyCollection<IPcbComponent> block) =>
        Hull(block.SelectMany(c => Of(c).Courtyard).SelectMany(a => a.Outer)) is { Length: >= 3 } hull ? new CopperArea(hull) : null;

    internal LayoutBoard Board => _board;

    // The board with its parts where they are taken to be.
    internal LayoutBoard AsPlaced() => new(_board, _board.Shapes.Where(s => s.Component is null || !_parts.ContainsKey(s.Component)).Concat(_parts.Values.SelectMany(p => p.Copper)));

    // The move that takes a part from one pose to another.
    internal static Move Between(PartPose from, PartPose to) => MoveTo(from, to);

    // Takes parts as moved and copper as laid, in this reading of the board and not on the board itself.
    internal void Pretend(IEnumerable<(IPcbComponent Part, PartPose Pose)> moves, IEnumerable<CopperShape> copper, IEnumerable<PcbHole> holes)
    {
        foreach (var (c, pose) in moves)
        {
            var part = Of(c);
            Replace(part, Moved(part, MoveTo(part.Pose, pose), pose));
        }
        foreach (var s in copper)
        {
            _board.Index.Add(s);
            _board.Shapes.Add(s);
        }
        _loose.AddRange(holes.Select(h => (h, Pt.Of(h.Start), Pt.Of(h.End))));
    }

    // What is wrong with a part where it is taken to be, some parts and copper left out of it.
    internal IEnumerable<PlacementFinding> Examine(IPcbComponent component, Func<IPcbComponent, bool> skip, Func<object, bool> gone) => Examine(Of(component), skip, gone);

    // What a piece of copper is too near, some objects left out.
    internal IEnumerable<PlacementFinding> Examine(CopperShape s, Func<object, bool> skip)
    {
        foreach (var o in _board.Index.Near(s, _rules.LargestClearance).ToList())
            if (o.Zone is null && !skip(o.Source) && ClearanceCheck.Differ(s, o) && Nearness(s, o) is var (gap, required, at))
                yield return new PlacementFinding(PlacementFindingKind.OnCopper, o.Component, o.Source, at.ToCoordPoint(), Whole(gap), Whole(required),
                    $"{LayoutBoard.Describe(s)} would be {Mm(gap)} mm from {LayoutBoard.Describe(o)} on {_board.LayerName(s.Layer)}, not {Mm(required)}");
        if (!_board.HasRoomFor(s))
            yield return new PlacementFinding(PlacementFindingKind.OffBoard, null, null, s.Lines[0].A.ToCoordPoint(), Coord.Zero, Coord.Zero,
                $"{LayoutBoard.Describe(s)} on {_board.LayerName(s.Layer)} would be off the board, too near its edge or in a keepout");
    }

    /// <summary>
    /// Measures the way round through some pads in order and back to the first, in straight lines between their centres: the
    /// loop a switching converter's current takes, from its input capacitor through its switches and back.
    /// </summary>
    /// <param name="pads">The pads, in order.</param>
    /// <returns>The area it encloses and its length.</returns>
    public static PadLoop Loop(IReadOnlyList<IPcbPad> pads)
    {
        double area = 0, length = 0;
        for (var i = 0; i < pads.Count; i++)
        {
            Pt a = Pt.Of(pads[i].Location), b = Pt.Of(pads[(i + 1) % pads.Count].Location);
            area += a.X * b.Y - b.X * a.Y;
            length += NetGraph.Length(a, b);
        }
        return new PadLoop(Math.Abs(area) / 2 / LayoutBoard.Millimetre / LayoutBoard.Millimetre, Whole(length));
    }

    /// <summary>
    /// Lists the pads a net's copper reaches from one of them, nearest first, to see for one that protection comes before what it
    /// protects.
    /// </summary>
    /// <param name="pad">The pad to start from, such as a connector's.</param>
    /// <returns>The other pads that copper joins to it.</returns>
    public IReadOnlyList<PathStep> PathFrom(IPcbPad pad)
    {
        if (pad.NetName is not { } net) return [];
        var graph = new NetGraph(_board, net);
        if (!graph.Places.TryGetValue(pad, out var start)) return [];
        var reached = graph.From(start);
        var steps = new List<PathStep>();
        foreach (var (o, node) in graph.Places)
        {
            if (o is not IPcbPad p || ReferenceEquals(p, pad) || !reached.TryGetValue(node, out var r)) continue;
            var vias = 0;
            IPcbPad? behind = null;
            for (var n = r.From; n is not null && !ReferenceEquals(n, start); n = reached[n].From)
            {
                if (n.Source is IPcbVia) vias++;
                behind ??= n.Source as IPcbPad;
            }
            steps.Add(new PathStep(p, _parts.Values.FirstOrDefault(x => x.Component.Pads.Contains(p, ReferenceEqualityComparer.Instance))?.Component, Whole(r.Length), vias, behind));
        }
        return steps.OrderBy(s => s.Distance).ToList();
    }

    /// <summary>
    /// Finds which way a connector opens and whether that is towards the nearest edge of the board. Unless told, it is taken to
    /// open on the side where its body reaches farthest beyond its pads, which is right for most connectors that lie on the
    /// board and says nothing of those that stand on it.
    /// </summary>
    /// <param name="component">The connector.</param>
    /// <param name="opening">The way it opens when it is not turned, in degrees anticlockwise from the right; null to work it out.</param>
    /// <returns>The way it opens and where the edge is; null for a board without an outline or a component with no shape.</returns>
    public ConnectorFacing? Facing(IPcbComponent component, double? opening = null)
    {
        var part = Of(component);
        if (_board.Edge is not { } edge || part.Courtyard.Length == 0) return null;
        var middle = new Pt((part.MinX + part.MaxX) / 2, (part.MinY + part.MaxY) / 2);
        double? way = opening is { } own ? Turn(part.Pose.Side == PcbSide.Bottom ? part.Pose.Rotation - own : part.Pose.Rotation + own) : null;
        if (way is null && part.Copper.Count > 0)
        {
            // In the footprint's own frame, so that a part turned by 45 degrees is seen square.
            var turned = part.Pose.Rotation;
            var body = (part.Solids.Length > 0 ? part.Solids.SelectMany(s => s.Area.Outer) : part.Courtyard.SelectMany(a => a.Outer)).Select(p => (p - middle).Rotate(-turned)).ToList();
            var pads = part.Copper.SelectMany(Corners).Select(p => (p - middle).Rotate(-turned)).ToList();
            var beyond = new[]
            {
                (Way: 0.0, By: body.Max(p => p.X) - pads.Max(p => p.X)), (Way: 180.0, By: pads.Min(p => p.X) - body.Min(p => p.X)),
                (Way: 90.0, By: body.Max(p => p.Y) - pads.Max(p => p.Y)), (Way: 270.0, By: pads.Min(p => p.Y) - body.Min(p => p.Y)),
            }.OrderByDescending(b => b.By).ToList();
            var opposite = beyond.First(b => b.Way == (beyond[0].Way + 180) % 360).By;
            if (beyond[0].By - opposite > 0.5 * LayoutBoard.Millimetre && beyond[0].By - beyond[1].By > 0.25 * LayoutBoard.Millimetre) way = Turn(beyond[0].Way + turned);
        }

        var (nearest, at) = (double.MaxValue, default(Pt));
        foreach (var (a, b) in edge.Edges)
        {
            var q = CopperShape.Closest(middle, a, b);
            if (NetGraph.Length(middle, q) is var d && d < nearest) (nearest, at) = (d, q);
        }
        var towards = edge.Contains(middle) ? at - middle : middle - at;
        var distance = part.Courtyard.Min(a => a.Outer.Min(p => (edge.Contains(p) ? 1 : -1) * edge.Edges.Min(e => NetGraph.Length(p, CopperShape.Closest(p, e.A, e.B)))));
        return new ConnectorFacing(way, Turn(Math.Atan2(towards.Y, towards.X) * 180 / Math.PI), Whole(distance));
        static double Turn(double d) => (d % 360 + 360) % 360;
    }

    private static Move MoveTo(PartPose from, PartPose to)
    {
        var mirror = from.Side != to.Side;
        return new Move(Pt.Of(from.Location), mirror, to.Rotation - (mirror ? 180 - from.Rotation : from.Rotation), Pt.Of(to.Location) - Pt.Of(from.Location));
    }

    private int Opposite(int layer) => Array.IndexOf(_layers, layer) is >= 0 and var i ? _layers[_layers.Length - 1 - i] : layer;

    private Part Moved(Part p, Move m, PartPose pose) => new Part
    {
        Component = p.Component, Pose = pose, IsEstimated = p.IsEstimated,
        Courtyard = p.Courtyard.Select(m.Of).ToArray(),
        Solids = p.Solids.Select(s => (m.Of(s.Area), s.Bottom, s.Top, m.Mirror ? s.Side == PcbSide.Top ? PcbSide.Bottom : PcbSide.Top : s.Side)).ToArray(),
        Copper = p.Copper.Select(s => Moved(s, m, m.Mirror ? Opposite(s.Layer) : s.Layer)).ToList(),
        Holes = p.Holes.Select(h => (h.Hole, m.Of(h.Start), m.Of(h.End))).ToList(),
    }.Measure();

    private static CopperShape Moved(CopperShape s, Move m, int layer) => new CopperShape
    {
        Source = s.Source, Kind = s.Kind, Layer = layer, Net = s.Net, Component = s.Component, Zone = s.Zone, IsBareHole = s.IsBareHole, Radius = s.Radius, Slack = s.Slack,
        Lines = s.Lines.Select(l => (m.Of(l.A), m.Of(l.B))).ToArray(), Areas = s.Areas.Select(m.Of).ToArray(),
    }.Measure();

    private static Coord Whole(double raw) => Coord.FromRaw((int)Math.Round(Math.Clamp(raw, int.MinValue, int.MaxValue)));

    private static string Mm(double raw) => (raw / LayoutBoard.Millimetre).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    // How near two pieces of copper are when that is too near.
    private (double Gap, double Required, Pt At)? Nearness(CopperShape a, CopperShape b)
    {
        var required = _rules.Clearance(a, b);
        var (gap, at) = CopperShape.Gap(a, b, required);
        return gap + a.Slack + b.Slack + 2 < required ? (Math.Max(gap, 0), required, at) : null;
    }

    private IEnumerable<PlacementFinding> Examine(Part p, Func<IPcbComponent, bool> skip, Func<object, bool>? gone)
    {
        PlacementFinding Found(PlacementFindingKind kind, object? other, Pt at, double actual, double required, string message) =>
            new(kind, p.Component, other, at.ToCoordPoint(), Whole(actual), Whole(required), message);

        foreach (var o in _parts.Values)
        {
            if (ReferenceEquals(o.Component, p.Component) || skip(o.Component)) continue;
            foreach (var f in Against(o)) yield return f;
        }

        // Pads against other pads and copper, holes against holes. Poured copper makes way when it is poured again.
        var told = new HashSet<(object, object)>();
        foreach (var s in p.Copper)
            foreach (var o in _board.Index.Near(s, _rules.LargestClearance).ToList())
            {
                if (o.Zone is not null || ReferenceEquals(o.Component, p.Component) || o.Component is { } c && skip(c) || gone?.Invoke(o.Source) == true || !ClearanceCheck.Differ(s, o)) continue;
                if (Nearness(s, o) is not var (gap, required, at) || !told.Add((s.Source, o.Source))) continue;
                yield return Found(o.Component is not null ? PlacementFindingKind.PadsTooNear : PlacementFindingKind.OnCopper, o.Component is not null ? o.Component : o.Source, at, gap, required,
                    $"{LayoutBoard.Describe(s)} is {Mm(gap)} mm from {LayoutBoard.Describe(o)} on {_board.LayerName(s.Layer)}, not {Mm(required)}");
            }
        foreach (var (h, start, end) in p.Holes)
        {
            var asked = _rules.HoleToHole(h.NetName) ?? 0;
            var others = _parts.Values.Where(o => !ReferenceEquals(o, p) && !ReferenceEquals(o.Component, p.Component) && !skip(o.Component)).SelectMany(o => o.Holes.Select(x => (x.Hole, x.Start, x.End, Of: (object)o.Component, o.Name)))
                .Concat(_loose.Where(x => gone?.Invoke(x.Hole.Source) != true).Select(x => (x.Hole, x.Start, x.End, Of: x.Hole.Source, Name: x.Hole.Source is IPcbVia ? $"a via ({x.Hole.NetName ?? "no net"})" : "a free pad")));
            foreach (var o in others)
            {
                var reach = asked + (h.Diameter.ToRaw() + o.Hole.Diameter.ToRaw()) / 2.0;
                if (Math.Abs(start.X - o.Start.X) > reach + NetGraph.Length(start, end) + NetGraph.Length(o.Start, o.End)) continue;
                var (d, a, b) = CopperShape.SegmentDistance(start, end, o.Start, o.End);
                var gap = d - (h.Diameter.ToRaw() + o.Hole.Diameter.ToRaw()) / 2.0;
                if (gap + 2 < asked) yield return Found(PlacementFindingKind.HolesTooNear, o.Of, (a + b) * 0.5, Math.Max(gap, 0), asked, $"A hole of {p.Name} is {Mm(Math.Max(gap, 0))} mm from one of {o.Name}, not {Mm(asked)}");
            }
        }

        foreach (var f in AtEdge()) yield return f;

        foreach (var (keepout, area) in _board.Keepouts)
            if (keepout.BlocksTracks && p.Copper.FirstOrDefault(s => keepout.Layers.Contains(s.Layer) && (Corners(s).Any(area.Contains) || area.GapToEdges(s, 0).Gap < -2)) is { } inside)
                yield return Found(PlacementFindingKind.InKeepout, keepout, Corners(inside).First(), 0, 0, $"{LayoutBoard.Describe(inside)} is in a keepout on {_board.LayerName(inside.Layer)}");

        var height = p.Solids.Length > 0 ? p.Solids.Max(s => s.Top) : p.Component.Height.ToRaw();
        if (_rules.RuleFor<PcbRuleConstraint.ComponentHeight>(About(p)) is { Constraint: PcbRuleConstraint.ComponentHeight limit } rule
            && (height > limit.Max.ToRaw() + 2 && limit.Max > Coord.Zero || height + 2 < limit.Min.ToRaw()))
        {
            double asked = height + 2 < limit.Min.ToRaw() ? limit.Min.ToRaw() : limit.Max.ToRaw();
            yield return Found(PlacementFindingKind.Height, null, Pt.Of(p.Pose.Location), height, asked, $"{p.Name} is {Mm(height)} mm high, {(height > asked ? "over" : "under")} the {Mm(asked)} mm of {rule.Name}");
        }

        IEnumerable<PlacementFinding> Against(Part o)
        {
            if (p.Courtyard.Length > 0 && o.Courtyard.Length > 0 && p.MinX < o.MaxX && p.MaxX > o.MinX && p.MinY < o.MaxY && p.MaxY > o.MinY)
            {
                if (p.Pose.Side == o.Pose.Side)
                {
                    var worst = (Depth: 0.0, At: default(Pt));
                    foreach (var a in p.Courtyard) foreach (var b in o.Courtyard) if (Overlap(a, b) is var (depth, at) && depth > worst.Depth) worst = (depth, at);
                    if (worst.Depth > Least)
                        yield return Found(PlacementFindingKind.CourtyardOverlap, o.Component, worst.At, worst.Depth, 0,
                            $"The courtyards of {p.Name} and {o.Name} overlap by {Mm(worst.Depth)} mm" + (p.IsEstimated || o.IsEstimated ? $" ({(p.IsEstimated ? p.Name : o.Name)} draws none: its pads and body are taken)" : ""));
                }
                else
                    foreach (var (lead, under) in new[] { (p, o), (o, p) })
                        if (!under.IsEstimated && lead.Holes.FirstOrDefault(h => h.Hole.IsPlated && under.Courtyard.Any(c => c.Contains((h.Start + h.End) * 0.5))) is { Hole: not null } hit)
                            yield return Found(PlacementFindingKind.LeadUnderPart, o.Component, (hit.Start + hit.End) * 0.5, 0, 0, $"A lead of {lead.Name} comes through under {under.Name} on the other side");
            }

            if (_rules.RuleBetween<PcbRuleConstraint.ComponentClearance>(About(p), About(o)) is not { Constraint: PcbRuleConstraint.ComponentClearance clear } rule) yield break;
            double gap = clear.Gap.ToRaw(), over = (clear.VerticalGap ?? clear.Gap).ToRaw();
            foreach (var a in p.Solids)
                foreach (var b in o.Solids)
                {
                    if (a.Side != b.Side || Math.Max(a.Bottom, b.Bottom) - Math.Min(a.Top, b.Top) + 2 >= over) continue;   // one passes over the other
                    var (apart, at) = CopperShape.Gap(Outline(a.Area), Outline(b.Area), Math.Max(gap, 0));
                    if (apart + 2 >= gap && !(apart < 0 && gap >= 0)) continue;
                    yield return Found(PlacementFindingKind.TooNear, o.Component, at, Math.Max(apart, 0), gap, $"{p.Name} is {Mm(Math.Max(apart, 0))} mm from {o.Name}, not the {Mm(gap)} of {rule.Name}");
                    yield break;
                }
        }

        IEnumerable<PlacementFinding> AtEdge()
        {
            if (_board.Edge is not { } edge) yield break;
            foreach (var s in p.Copper)
            {
                var outside = Corners(s).Where(q => !edge.Contains(q) || _board.Cutouts.Any(c => c.Contains(q))).ToList();
                if (outside.Count == 0) continue;
                yield return Found(PlacementFindingKind.OffBoard, null, outside[0], 0, 0, $"{LayoutBoard.Describe(s)} is off the board");
                yield break;
            }
            foreach (var s in p.Copper)
            {
                if (_rules.EdgeClearance(s.Net, s.Layer, s.Kind) is not { } asked) continue;
                var (gap, at) = _board.Cutouts.Append(edge).Select(a => a.GapToEdges(s, asked)).MinBy(g => g.Gap);
                if (gap + s.Slack + 2 >= asked) continue;
                yield return Found(PlacementFindingKind.NearEdge, null, at, Math.Max(gap, 0), asked, $"{LayoutBoard.Describe(s)} is {Mm(Math.Max(gap, 0))} mm from the board's edge, not {Mm(asked)}");
                break;
            }
            var over = p.Courtyard.SelectMany(a => a.Outer).Where(q => !edge.Contains(q)).Select(q => (At: q, By: edge.Edges.Min(e => NetGraph.Length(q, CopperShape.Closest(q, e.A, e.B))))).Where(q => q.By > Least).ToList();
            if (over.Count == 0) yield break;
            var most = over.MaxBy(q => q.By);
            var all = over.Count == p.Courtyard.Sum(a => a.Outer.Length) && !p.Courtyard.Any(a => edge.Outer.Any(a.Contains));
            yield return Found(all ? PlacementFindingKind.OffBoard : PlacementFindingKind.OverEdge, null, most.At, most.By, 0,
                all ? $"{p.Name} is off the board" : $"{p.Name} reaches {Mm(most.By)} mm over the board's edge");
        }
    }

    private BoardRules.Subject About(Part p) => new(PcbScopeTest.AnyComponent, null, p.Component.Layer, p.Component);

    private static CopperShape Outline(CopperArea a) => new CopperShape { Source = a, Kind = PcbScopeTest.Region, Layer = 0, Areas = [a] }.Measure();

    // Points all round a piece of copper.
    private static IEnumerable<Pt> Corners(CopperShape s)
    {
        foreach (var p in s.Areas.SelectMany(a => a.Outer).Concat(s.Lines.SelectMany(l => new[] { l.A, l.B })))
            if (s.Radius <= 0) yield return p;
            else
            {
                for (var i = 0; i < 16; i++) yield return p + new Pt(s.Radius, 0).Rotate(i * 22.5);
            }
    }

    private static Pt[] Hull(IEnumerable<Pt> points)
    {
        var sorted = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        if (sorted.Count < 3) return [];
        static double Turn(Pt a, Pt b, Pt c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
        List<Pt> Half(IEnumerable<Pt> from)
        {
            var half = new List<Pt>();
            foreach (var p in from)
            {
                while (half.Count >= 2 && Turn(half[^2], half[^1], p) <= 0) half.RemoveAt(half.Count - 1);
                half.Add(p);
            }
            half.RemoveAt(half.Count - 1);
            return half;
        }
        var hull = Half(sorted).Concat(Half(Enumerable.Reverse(sorted))).ToArray();
        return hull.Length >= 3 ? hull : [];
    }

    // How deep two areas overlap: the shortest move that would part them, their hollows taken as filled. Null when they are apart.
    private static (double Depth, Pt At)? Overlap(CopperArea a, CopperArea b)
    {
        var (gap, at) = CopperShape.Gap(Outline(a), Outline(b), 0);
        if (gap > 0) return null;
        Pt[] p = Hull(a.Outer), q = Hull(b.Outer);
        if (p.Length < 3 || q.Length < 3) return null;
        var depth = double.MaxValue;
        foreach (var ring in new[] { p, q })
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            {
                var size = NetGraph.Length(ring[i], ring[j]);
                if (size < 1) continue;
                var n = new Pt((ring[i].Y - ring[j].Y) / size, (ring[j].X - ring[i].X) / size);
                double minP = p.Min(Along), maxP = p.Max(Along), minQ = q.Min(Along), maxQ = q.Max(Along);
                depth = Math.Min(depth, Math.Min(maxP - minQ, maxQ - minP));
                double Along(Pt x) => x.X * n.X + x.Y * n.Y;
            }
        return depth <= 0 ? null : (depth, at);
    }
}

/// <summary>A component whose pads are not where they were.</summary>
/// <param name="Designator">The component.</param>
/// <param name="Degrees">How far its pads are turned about their middle, anticlockwise; null when no turn explains it.</param>
/// <param name="Moved">How far the pad that moved most did.</param>
/// <param name="Pads">The pads that moved, by designator.</param>
public sealed record TurnedPart(string Designator, double? Degrees, Coord Moved, IReadOnlyList<string> Pads);

/// <summary>Where every component's pads are, to be held against where they are after footprints have been changed.</summary>
public sealed class PadPositions
{
    private readonly Dictionary<string, List<(string Pad, Pt At)>> _parts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Notes where the pads are.</summary>
    /// <param name="board">The board.</param>
    public PadPositions(IPcbDocument board)
    {
        foreach (var c in board.Components)
            if (c.Designator is { } name) _parts.TryAdd(name, c.Pads.Where(p => !string.IsNullOrEmpty(p.Designator)).Select(p => (p.Designator!, Pt.Of(p.Location))).ToList());
    }

    /// <summary>
    /// Finds the components whose pads are not where these are, as when a new footprint has pin 1 at another corner or its two
    /// pads the other way round.
    /// </summary>
    /// <param name="after">Where the pads are now.</param>
    /// <param name="tolerance">How far a pad may move and be left out; 0.25 mm when null, as land patterns differ a little.</param>
    /// <returns>The components, those that turned first.</returns>
    public IReadOnlyList<TurnedPart> ChangedIn(PadPositions after, Coord? tolerance = null)
    {
        double slack = (tolerance ?? Coord.FromMm(0.25)).ToRaw();
        var found = new List<TurnedPart>();
        foreach (var (name, before) in _parts)
        {
            if (!after._parts.TryGetValue(name, out var now)) continue;
            // Pads that share a designator cannot be told apart.
            var then = before.GroupBy(p => p.Pad).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First().At);
            var both = now.GroupBy(p => p.Pad).Where(g => g.Count() == 1 && then.ContainsKey(g.Key)).Select(g => (Pad: g.Key, Was: then[g.Key], Is: g.First().At)).ToList();
            var moved = both.Where(p => NetGraph.Length(p.Was, p.Is) > slack).ToList();
            if (moved.Count == 0) continue;
            var m1 = Middle(both.Select(p => p.Was));
            var m2 = Middle(both.Select(p => p.Is));
            var best = new[] { 0.0, 90, 180, 270 }.Select(d => (Degrees: d, Worst: both.Max(p => NetGraph.Length((p.Was - m1).Rotate(d), p.Is - m2)))).MinBy(t => t.Worst);
            var spread = both.Max(p => NetGraph.Length(p.Was, m1));
            found.Add(new TurnedPart(name, best.Worst <= Math.Max(slack, spread * 0.35) ? best.Degrees : null,
                Coord.FromRaw((int)Math.Round(moved.Max(p => NetGraph.Length(p.Was, p.Is)))), moved.Select(p => p.Pad).ToList()));
        }
        return found.OrderBy(f => f.Degrees == 0).ThenBy(f => f.Designator, StringComparer.OrdinalIgnoreCase).ToList();
        static Pt Middle(IEnumerable<Pt> points) { var l = points.ToList(); return new Pt(l.Average(p => p.X), l.Average(p => p.Y)); }
    }
}
