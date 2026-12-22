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

    /// <summary>The distance between the places a track can turn; null to choose it from the widths and gaps.</summary>
    public Coord? Grid { get; init; }

    /// <summary>How many times to route again what is in the way of something else.</summary>
    public int MaxPasses { get; init; } = 40;

    /// <summary>The length of track a via is worth avoiding.</summary>
    public Coord ViaCost { get; init; } = Coord.FromMm(2);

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

    /// <summary>When to stop improving and settle for what can be kept; null for no limit.</summary>
    public TimeSpan? TimeLimit { get; init; }
}

/// <summary>Whether vias may touch the surface pads of their net.</summary>
public enum ViaInPad
{
    /// <summary>They may not.</summary>
    Never,

    /// <summary>They may where any other way is much longer, or there is none.</summary>
    LastResort,

    /// <summary>They may, as anywhere else.</summary>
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

/// <summary>A part of a net that could not be joined to the rest.</summary>
/// <param name="NetName">The net.</param>
/// <param name="From">What could not be joined, in words.</param>
/// <param name="At">Where it is.</param>
/// <param name="Reason">Why.</param>
/// <param name="Blockers">What walls it in, the most in the way first.</param>
public sealed record RoutingFailure(string NetName, string From, CoordPoint At, string Reason, IReadOnlyList<string> Blockers);

/// <summary>What the router made. Nothing is on the board until <see cref="Apply"/>.</summary>
/// <param name="Tracks">The tracks.</param>
/// <param name="Vias">The vias.</param>
/// <param name="Failures">What could not be joined.</param>
/// <param name="Connections">How many connections were made.</param>
/// <param name="Passes">How many passes it took.</param>
public sealed record RoutingResult(IReadOnlyList<RoutedTrack> Tracks, IReadOnlyList<RoutedVia> Vias, IReadOnlyList<RoutingFailure> Failures, int Connections, int Passes)
{
    /// <summary>Whether every net asked for is fully joined.</summary>
    public bool IsComplete => Failures.Count == 0;

    /// <summary>Puts the tracks and vias on a board.</summary>
    /// <param name="board">The board that was routed.</param>
    public void Apply(IPcbDocument board)
    {
        foreach (var t in Tracks) board.CreateTrack(t.Start, t.End, t.Width, t.Layer, t.NetName);
        foreach (var v in Vias) board.CreateVia(v.Location, v.Diameter, v.HoleSize, v.StartLayer, v.EndLayer, v.NetName);
    }
}
