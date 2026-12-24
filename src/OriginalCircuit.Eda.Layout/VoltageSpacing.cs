using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What is round two conductors with a voltage between them.</summary>
public enum Insulation
{
    /// <summary>The board's own material: both are on an inner layer.</summary>
    Inside,

    /// <summary>Solder mask, over tracks and pours on the outside.</summary>
    Covered,

    /// <summary>Air alone, as between pads, up to 3050 m above the sea.</summary>
    Bare,
}

/// <summary>
/// How far apart conductors are to be for the voltage between them, by table 6-1 of IPC-2221. Its editions differ in places;
/// this has the larger figure of B and C. It is what keeps a board working. What keeps people safe from mains and other
/// dangerous voltages is more, and for safety standards to say.
/// </summary>
/// <remarks>The figures are from published copies of the table, not from the standard itself.</remarks>
public static class VoltageSpacing
{
    /// <summary>A steady voltage above this can hurt a person.</summary>
    public const double Dangerous = 60;

    private static readonly double[] UpTo = [15, 30, 50, 100, 150, 170, 250, 300, 500];

    // Millimetres for each of those, and for each volt past the last.
    private static (double[] Table, double PerVolt) Of(Insulation insulation) => insulation switch
    {
        Insulation.Inside => ([0.05, 0.05, 0.1, 0.1, 0.2, 0.2, 0.2, 0.2, 0.25], 0.0025),
        Insulation.Covered => ([0.075, 0.075, 0.3, 0.3, 0.8, 0.8, 0.8, 0.8, 1.6], 0.00305),
        Insulation.Bare => ([0.1, 0.1, 0.64, 0.64, 0.64, 1.25, 1.25, 1.25, 2.5], 0.005),
        _ => throw new ArgumentOutOfRangeException(nameof(insulation)),
    };

    /// <summary>How far apart two conductors are to be.</summary>
    /// <param name="volts">The highest voltage between them, of an alternating one its peak. Which way round does not matter.</param>
    /// <param name="insulation">What is round them.</param>
    /// <returns>The least distance.</returns>
    public static Coord Between(double volts, Insulation insulation)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(double.IsFinite(volts), true, nameof(volts));
        var (table, more) = Of(insulation);
        var v = Math.Abs(volts);
        var at = Array.FindIndex(UpTo, u => v <= u);
        return Coord.FromMm(at >= 0 ? table[at] : table[^1] + (v - UpTo[^1]) * more);
    }

    // The highest voltage that needs no more room than this one.
    internal static double BandOf(double volts) => Array.Find(UpTo, u => Math.Abs(volts) <= u) is > 0 and var up ? up : Math.Ceiling(Math.Abs(volts) / 100) * 100;
}
