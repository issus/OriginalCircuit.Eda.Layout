using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>How to route a board. Widths, gaps, via sizes and layers come from the board's design rules.</summary>
public sealed record RoutingOptions
{
    /// <summary>The nets to route; null for every net that is not fully joined.</summary>
    public IReadOnlyCollection<string>? Nets { get; init; }

    /// <summary>
    /// The layers to route on, by id; null for the signal layers a net's rules allow, less inner layers one net's poured
    /// copper takes up most of.
    /// </summary>
    public IReadOnlyCollection<int>? Layers { get; init; }

    /// <summary>
    /// What some copper layers are given to, by id, where <see cref="LayerUses.Read"/> would not tell it right from their names, planes
    /// and pours; null for none. Signals are not routed on layers for ground or supplies unless <see cref="Layers"/> names them.
    /// </summary>
    public IReadOnlyDictionary<int, LayerUse>? LayerUses { get; init; }

    /// <summary>
    /// Whether to find the ways of all tracks first, as bands that can be pushed aside, and their exact places afterwards. This
    /// packs tracks as closely as their rules allow. What cannot be joined so is routed on a grid, as everything is when false.
    /// </summary>
    public bool Bands { get; init; } = true;

    /// <summary>Whether tracks may run at any angle, the shortest way, rather than straight or diagonally wherever there is room.</summary>
    public bool AnyAngle { get; init; }

    /// <summary>The distance between the places a track can turn; null to choose it from the widths and gaps.</summary>
    public Coord? Grid { get; init; }

    /// <summary>How many times to route again what is in the way of something else.</summary>
    public int MaxPasses { get; init; } = 40;

    /// <summary>The length of track a via is worth avoiding.</summary>
    public Coord ViaCost { get; init; } = Coord.FromMm(2);

    /// <summary>
    /// How many times as dear a via is on a net that is fast (see <see cref="BoardRules.IsFast"/>): its return current has to change
    /// layers beside it, and its impedance is not the track's.
    /// </summary>
    public double FastViaCost { get; init; } = 3;

    /// <summary>
    /// Whether a via may touch a surface pad of its net, where it can draw the solder away. A pad four vias wide or more has
    /// room for one either way.
    /// </summary>
    public ViaInPad ViaInPad { get; init; } = ViaInPad.LastResort;

    /// <summary>Whether to keep clear of poured copper of other nets. When false, zones are to be poured again after routing.</summary>
    public bool KeepClearOfZones { get; init; }

    /// <summary>The track width where no rule gives one.</summary>
    public Coord DefaultWidth { get; init; } = Coord.FromMm(0.2);

    /// <summary>The distance between nets where no rule gives one.</summary>
    public Coord DefaultClearance { get; init; } = Coord.FromMm(0.2);

    /// <summary>The via diameter where no rule gives one.</summary>
    public Coord DefaultViaDiameter { get; init; } = Coord.FromMm(0.6);

    /// <summary>The via hole where no rule gives one.</summary>
    public Coord DefaultViaHole { get; init; } = Coord.FromMm(0.3);

    /// <summary>
    /// The tracks and vias on the board that may be taken up when they are in the way, and their nets routed again; null for
    /// none. Only straight tracks and vias through the whole board can be.
    /// </summary>
    public Func<object, bool>? MayMove { get; init; }

    /// <summary>
    /// For <see cref="Autorouter.RouteAndPour"/>: whether routing already on the board that walls in a connection may move, though
    /// <see cref="MayMove"/> does not name it. It is moved only where that leaves less unjoined, and its nets are routed again.
    /// Differential pairs, and tracks and vias that cannot be moved, stay.
    /// </summary>
    public bool MakeWay { get; init; }

    // The nets to join between pads, tracks and vias where there is a way, and not by their poured copper.
    internal IReadOnlySet<string>? Firm { get; init; }

    // Tracks and vias that had to make way before, as often as they had to: where they were is dearer.
    internal IReadOnlyList<object> Fought { get; init; } = [];

    /// <summary>What to do otherwise for some nets; null, or a null answer, for nothing. See also <see cref="Areas"/>.</summary>
    public Func<string, NetRouting?>? ForNet { get; init; }

    /// <summary>Nets to run side by side, each group along a path of its own if one is given. Where <see cref="Bands"/> is false only their layers count.</summary>
    public IReadOnlyList<RoutingBus> Buses { get; init; } = [];

    /// <summary>Areas nets are to stay out of, or go through only where the way round is much longer.</summary>
    public IReadOnlyList<RoutingArea> Areas { get; init; } = [];

    /// <summary>
    /// Whether a net may run on a layer, by the layer's id, besides what the rules and <see cref="LayerUses"/> say: to keep a layer for some
    /// nets. Null for yes. Pads on a layer that is not for their net are led down from.
    /// </summary>
    public Func<string, int, bool>? MayUse { get; init; }

    /// <summary>
    /// How many times as dear a track of a differential pair, or of a net with a controlled impedance, is where no supply copper
    /// lies on a layer next to it. This keeps such tracks from crossing the splits between pours. 1 to pay no heed.
    /// </summary>
    public double ReferenceGapCost { get; init; } = 5;

    /// <summary>
    /// How wide to make the tracks of supplies, as far as their rules let them be and there is room; no less than their rules prefer.
    /// Copper that is known to carry more is better given a width of its own by <see cref="ForNet"/>, or an area.
    /// </summary>
    public Coord SupplyWidth { get; init; } = Coord.FromMm(0.5);

    /// <summary>
    /// The currents of nets in amperes, where they are known; null, or a null answer, for the others. What joins large pads and copper of
    /// such a net is made as wide as its current asks, as far as there is room; what leads to its other pads no wider than four times
    /// <see cref="SupplyWidth"/>. Areas carry large currents better: see <see cref="PowerPlan"/>.
    /// </summary>
    public Func<string, double?>? Amperes { get; init; }

    /// <summary>
    /// What flows on nets and what each part draws of it, where that is known and <see cref="Amperes"/> does not tell of all of a net:
    /// <see cref="PowerTree.On"/> gives it. Each connection is then made for what is behind it, and no more.
    /// </summary>
    public Func<string, NetCurrents?>? Supplies { get; init; }

    /// <summary>
    /// For <see cref="Autorouter.RouteAndPour"/>: whether to lead the pads of grounds and supplies down to their copper on other layers
    /// before anything else, as <see cref="FanOut.Supplies"/> does. Only of the nets that are routed.
    /// </summary>
    public bool DropSupplies { get; init; } = true;

    /// <summary>
    /// How many times as dear a track is where it would cut the poured copper of another net's supply, whose current then has to go
    /// round it. 1 to pay no heed.
    /// </summary>
    public double SupplyCutCost { get; init; } = 4;

    /// <summary>
    /// The same for the ground on a board that has no layer for it: how many times as dear a track is on the layer with the most of
    /// it, so that it stays whole beneath the others' tracks. 1 to pay no heed.
    /// </summary>
    public double GroundCutCost { get; init; } = 1.7;

    /// <summary>
    /// Whether to plan first where everything goes, as <see cref="BoardPlan"/> does, and to keep the fast signals that belong together
    /// (see <see cref="NetGroup"/>) to the layers that has them on.
    /// </summary>
    public bool PlanFirst { get; init; } = true;

    // The layers planned for fast nets, when that is done already.
    internal IReadOnlyDictionary<string, IReadOnlySet<int>>? Planned { get; init; }

    /// <summary>When to stop improving and settle for what can be kept; null for no limit.</summary>
    public TimeSpan? TimeLimit { get; init; }
}

/// <summary>How to route one net where it is to differ from the others.</summary>
public sealed record NetRouting
{
    /// <summary>The layers to route it on, by id, in place of <see cref="RoutingOptions.Layers"/>; null for those. Its rules still hold.</summary>
    public IReadOnlyCollection<int>? Layers { get; init; }

    /// <summary>When it is routed: lower goes first.</summary>
    public int Order { get; init; }

    /// <summary>How wide to make its tracks, within what its rules allow; null for what they prefer.</summary>
    public Coord? Width { get; init; }
}

/// <summary>
/// Nets that belong together. Each is led beside the others and along the path, unless the way round is much longer or there is
/// no room. Differential pairs among them, and nets with a dearer <see cref="RoutingArea"/> on their way, keep to its layers only.
/// </summary>
/// <param name="Nets">The nets, in the order to route them.</param>
public sealed record RoutingBus(IReadOnlyList<string> Nets)
{
    /// <summary>Where it is to run: the middle of it, from near one end to near the other; empty to leave that to the router.</summary>
    public IReadOnlyList<CoordPoint> Path { get; init; } = [];

    /// <summary>How wide a strip along the path it is to keep to; null for a third more than it needs on one layer.</summary>
    public Coord? Corridor { get; init; }

    /// <summary>The layers to route it on, by id, in place of <see cref="RoutingOptions.Layers"/>; null for those.</summary>
    public IReadOnlyCollection<int>? Layers { get; init; }
}

/// <summary>An area that is dearer to route in.</summary>
/// <param name="Outline">Its corners.</param>
/// <param name="Cost">How many times as dear a track is in it; infinity for no tracks and vias at all, which leaves pads in it out of reach.</param>
public sealed record RoutingArea(IReadOnlyList<CoordPoint> Outline, double Cost)
{
    /// <summary>The layers it is on, by id; null for all.</summary>
    public IReadOnlyCollection<int>? Layers { get; init; }

    /// <summary>The nets it is for, such as the digital ones for an analogue area; null for all.</summary>
    public Func<string, bool>? AppliesTo { get; init; }

    // Whether it is closed to a net's tracks, on a layer, or to its vias, which go through all of them.
    internal bool Closes(string net, int? layer) => double.IsPositiveInfinity(Cost) && Outline.Count >= 3 && (layer is not { } on || Layers?.Contains(on) != false) && AppliesTo?.Invoke(net) != false;
}

/// <summary>Whether vias may touch the surface pads of their net.</summary>
public enum ViaInPad
{
    /// <summary>They may not.</summary>
    Never,

    /// <summary>They may where any other way is much longer, or there is none.</summary>
    LastResort,

    /// <summary>
    /// They may, as anywhere else, and one straight down from the pad is as good as any. This is for boards made with vias in pads
    /// filled with epoxy and capped with copper, which draw no solder away: <see cref="RoutedVia.TouchesPad"/> tells which have to be.
    /// </summary>
    Freely,
}

/// <summary>How far routing has come.</summary>
/// <param name="Pass">The pass, from 1.</param>
/// <param name="Net">The net just worked on.</param>
/// <param name="Routed">The connections routed.</param>
/// <param name="Conflicts">The connections in the way of another when the last pass ended.</param>
/// <param name="Failed">The connections found to have no way through.</param>
public sealed record RoutingProgress(int Pass, string Net, int Routed, int Conflicts, int Failed);

/// <summary>A straight piece of track to add.</summary>
/// <param name="NetName">The net.</param>
/// <param name="Layer">The layer's id.</param>
/// <param name="Start">One end.</param>
/// <param name="End">The other.</param>
/// <param name="Width">The width.</param>
public sealed record RoutedTrack(string NetName, int Layer, CoordPoint Start, CoordPoint End, Coord Width);

/// <summary>A via to add, through the whole board.</summary>
/// <param name="NetName">The net.</param>
/// <param name="Location">Its centre.</param>
/// <param name="Diameter">The copper's diameter.</param>
/// <param name="HoleSize">The hole's.</param>
/// <param name="StartLayer">The top layer's id.</param>
/// <param name="EndLayer">The bottom layer's id.</param>
/// <param name="TouchesPad">Whether it touches a surface pad of its net that is not much larger than it.</param>
public sealed record RoutedVia(string NetName, CoordPoint Location, Coord Diameter, Coord HoleSize, int StartLayer, int EndLayer, bool TouchesPad = false);

/// <summary>How a differential pair came out. Lengths are of the new tracks, vias left out.</summary>
/// <param name="Name">The pair.</param>
/// <param name="PositiveLength">The length of the positive net's tracks.</param>
/// <param name="NegativeLength">The length of the negative net's.</param>
/// <param name="CoupledLength">How much of the positive net runs beside the negative one at the pair's gap.</param>
/// <param name="MaxUncoupledLength">How far its rule lets the two run apart; null when it does not say.</param>
public sealed record RoutedPair(string Name, Coord PositiveLength, Coord NegativeLength, Coord CoupledLength, Coord? MaxUncoupledLength)
{
    /// <summary>The longer of what each net runs away from the other.</summary>
    public Coord UncoupledLength => Coord.FromRaw(Math.Max(0, Math.Max(PositiveLength.ToRaw(), NegativeLength.ToRaw()) - CoupledLength.ToRaw()));
}

/// <summary>A part of a net that could not be joined to the rest.</summary>
/// <param name="NetName">The net.</param>
/// <param name="From">What could not be joined, in words.</param>
/// <param name="At">Where it is.</param>
/// <param name="Reason">Why.</param>
/// <param name="Blockers">What walls it in, the most in the way first.</param>
public sealed record RoutingFailure(string NetName, string From, CoordPoint At, string Reason, IReadOnlyList<string> Blockers)
{
    // The board's tracks and vias among what walls it in.
    internal IReadOnlyList<object> Walls { get; init; } = [];
}

/// <summary>What the router made. Nothing is on the board until <see cref="Apply"/>.</summary>
/// <param name="Tracks">The tracks.</param>
/// <param name="Vias">The vias.</param>
/// <param name="Failures">What could not be joined.</param>
/// <param name="Connections">How many connections were made.</param>
/// <param name="Passes">How many passes it took.</param>
public sealed record RoutingResult(IReadOnlyList<RoutedTrack> Tracks, IReadOnlyList<RoutedVia> Vias, IReadOnlyList<RoutingFailure> Failures, int Connections, int Passes)
{
    /// <summary>The tracks and vias to take off the board (see <see cref="RoutingOptions.MayMove"/>).</summary>
    public IReadOnlyList<object> Removed { get; init; } = [];

    // How many pieces of nets were still to be joined before and after, by what routing can see.
    internal int OpenBefore { get; init; }
    internal int OpenAfter { get; init; }

    /// <summary>The differential pairs routed, with how much of each runs side by side.</summary>
    public IReadOnlyList<RoutedPair> Pairs { get; init; } = [];

    /// <summary>Whether every net asked for is fully joined.</summary>
    public bool IsComplete => Failures.Count == 0;

    /// <summary>Takes off the board what was moved, and puts the new tracks and vias on it.</summary>
    /// <param name="board">The board that was routed.</param>
    /// <returns>The tracks and vias added.</returns>
    public IReadOnlyList<object> Apply(IPcbDocument board)
    {
        foreach (var o in Removed)
        {
            if (o is IPcbTrack track) board.RemoveTrack(track);
            else if (o is IPcbVia via) board.RemoveVia(via);
        }
        var added = new List<object>(Tracks.Count + Vias.Count);
        foreach (var t in Tracks) added.Add(board.CreateTrack(t.Start, t.End, t.Width, t.Layer, t.NetName));
        foreach (var v in Vias) added.Add(board.CreateVia(v.Location, v.Diameter, v.HoleSize, v.StartLayer, v.EndLayer, v.NetName));
        return added;
    }
}
