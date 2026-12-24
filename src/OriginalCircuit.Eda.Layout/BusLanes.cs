using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>How to lay a bus in lanes.</summary>
public sealed record LaneOptions
{
    /// <summary>The layers it may use, by id; null for all that are neither a ground nor, if there are others, for supplies.</summary>
    public IReadOnlyCollection<int>? Layers { get; init; }

    /// <summary>Where it is to run: the middle of it, from near one end to near the other; empty to have the way found.</summary>
    public IReadOnlyList<CoordPoint> Path { get; init; } = [];

    /// <summary>How wide the lanes of a layer are to be together; null for lanes a track's width or the clearance apart, whichever is more.</summary>
    public Coord? Corridor { get; init; }

    /// <summary>What layers are for, by id, where their names and copper do not tell; null to go by those.</summary>
    public IReadOnlyDictionary<int, LayerUse>? LayerUses { get; init; }

    /// <summary>Whether vias may stand in the nets' surface pads: only <see cref="ViaInPad.Freely"/> puts them there.</summary>
    public ViaInPad ViaInPad { get; init; } = ViaInPad.LastResort;

    /// <summary>Areas to keep out of. Only those closed altogether count.</summary>
    public IReadOnlyList<RoutingArea> Areas { get; init; } = [];

    /// <summary>Whether a net may have tracks on a layer, on top of the board's rules; null for any.</summary>
    public Func<string, int, bool>? MayUse { get; init; }
}

/// <summary>The lanes on one layer.</summary>
/// <param name="Layer">The layer's id.</param>
/// <param name="NetNames">The nets, in the order they lie.</param>
/// <param name="Pitch">From lane to lane; the two of a differential pair are nearer.</param>
public sealed record LaneGroup(int Layer, IReadOnlyList<string> NetNames, Coord Pitch);

/// <summary>A net that has no lane.</summary>
/// <param name="NetName">The net.</param>
/// <param name="Reason">Why.</param>
public sealed record LaneRefusal(string NetName, string Reason);

/// <summary>A bus in lanes. Nothing is on the board until <see cref="Apply"/>.</summary>
/// <param name="Tracks">The tracks.</param>
/// <param name="Vias">The vias.</param>
/// <param name="Groups">The nets on each layer.</param>
/// <param name="Refused">The nets left out: they are to be routed one by one.</param>
public sealed record LaneResult(IReadOnlyList<RoutedTrack> Tracks, IReadOnlyList<RoutedVia> Vias, IReadOnlyList<LaneGroup> Groups, IReadOnlyList<LaneRefusal> Refused)
{
    /// <summary>Puts the tracks and vias on the board.</summary>
    /// <param name="board">The board.</param>
    /// <returns>What was added.</returns>
    public IReadOnlyList<object> Apply(IPcbDocument board) => new RoutingResult(Tracks, Vias, [], 0, 0).Apply(board);
}

/// <summary>
/// Lays nets that lead from one place to another as lanes: even, side by side from end to end, with bends one within the other. Each net
/// keeps to one layer, on which the order of the pads is the same at both ends, and has no vias but those that lead its pads down to it.
/// </summary>
public static class BusLanes
{
    /// <summary>Plans the lanes of a bus. Nets that lead between other places than the most are taken as buses of their own.</summary>
    /// <param name="board">The board.</param>
    /// <param name="nets">The nets.</param>
    /// <param name="options">Where to go; null for the defaults.</param>
    /// <returns>The tracks and vias, all within the rules, and the nets that have no lane.</returns>
    public static LaneResult Plan(IPcbDocument board, IReadOnlyList<string> nets, LaneOptions? options = null) => new LanePlanner(board, options ?? new LaneOptions()).Run(nets);
}
