using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What a net is for, as far as the board tells.</summary>
public enum NetRole
{
    /// <summary>An ordinary signal.</summary>
    Signal,

    /// <summary>A signal whose tracks have an impedance to keep.</summary>
    Controlled,

    /// <summary>One of a differential pair.</summary>
    Pair,

    /// <summary>A supply: a rule gives it a voltage, or a plane or zones carry it.</summary>
    Power,

    /// <summary>A ground: a rule gives it no volts, or it is the supply with the most pads and is named as one.</summary>
    Ground,
}

/// <summary>Everything the design rules say of routing a net on a layer (see <see cref="BoardRules.For"/>).</summary>
/// <param name="Net">The net.</param>
/// <param name="Layer">The layer's id.</param>
public sealed record NetRules(string Net, int Layer)
{
    /// <summary>What the net is for.</summary>
    public NetRole Role { get; init; }

    /// <summary>Whether the net may be routed on the layer.</summary>
    public bool MayRoute { get; init; }

    /// <summary>How wide its tracks are here: a pair's, or its own; null when no rule says, or when an impedance cannot be had on this layer.</summary>
    public PcbValueRange? Width { get; init; }

    /// <summary>The distance its tracks keep from another net's.</summary>
    public Coord Clearance { get; init; }

    /// <summary>The copper of its vias; null when no rule says.</summary>
    public PcbValueRange? ViaDiameter { get; init; }

    /// <summary>The holes of its vias; null when no rule says.</summary>
    public PcbValueRange? ViaHole { get; init; }

    /// <summary>The impedance its tracks are to have, in ohms: a pair's differential impedance. Null for none.</summary>
    public double? Impedance { get; init; }

    /// <summary>How long a signal takes along a millimetre of its track, in picoseconds; null when no impedance profile gives it.</summary>
    public double? DelayPerMillimetre { get; init; }

    /// <summary>The differential pair it is one of; null for none.</summary>
    public string? Pair { get; init; }

    /// <summary>The pair's other net.</summary>
    public string? Partner { get; init; }

    /// <summary>The gap between the pair's tracks here.</summary>
    public PcbValueRange? PairGap { get; init; }

    /// <summary>How far the pair may run apart; null for no limit.</summary>
    public Coord? MaxUncoupledLength { get; init; }

    /// <summary>The nets its length is to match, by itself or as part of a signal path; empty for none.</summary>
    public IReadOnlyList<string> MatchedWith { get; init; } = [];

    /// <summary>Whether its pads are to be joined one after another, with no branches.</summary>
    public bool IsChain { get; init; }
}
