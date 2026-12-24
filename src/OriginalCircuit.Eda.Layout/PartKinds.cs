using System.Globalization;
using System.Text.RegularExpressions;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Nets;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What kind of component a part is, as far as laying it out goes.</summary>
public enum PartKind
{
    /// <summary>None of the others: a mounting hole, a logo.</summary>
    Other,

    /// <summary>A capacitor.</summary>
    Capacitor,

    /// <summary>A resistor.</summary>
    Resistor,

    /// <summary>An inductor or a ferrite bead.</summary>
    Inductor,

    /// <summary>A diode.</summary>
    Diode,

    /// <summary>A transistor.</summary>
    Transistor,

    /// <summary>A crystal or resonator.</summary>
    Crystal,

    /// <summary>A connector, a wire pad or a switch: something from outside the board is at it.</summary>
    Connector,

    /// <summary>A test point.</summary>
    TestPoint,

    /// <summary>An integrated circuit, or another part with several pins.</summary>
    Chip,
}

/// <summary>Tells kinds of parts, and reads their values, by the way schematics are usually drawn.</summary>
public static partial class PartKinds
{
    /// <summary>Tells what kind of component a part is: by its pins where they are named as a transistor's, or else by its designator and how many pins it has.</summary>
    /// <param name="part">The part.</param>
    /// <returns>Its kind.</returns>
    public static PartKind Of(INetlistPart part)
    {
        var pins = part.Pins.Select(p => p.PinDesignator).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (IsTransistor(part)) return PartKind.Transistor;
        var letters = Letters().Match(part.Designator).Value.ToUpperInvariant();
        return letters switch
        {
            "C" or "CP" when pins <= 4 => PartKind.Capacitor,
            "R" or "RS" or "RT" when pins <= 4 => PartKind.Resistor,
            "L" or "FB" when pins <= 4 => PartKind.Inductor,
            "D" or "LED" or "TVS" or "ZD" => PartKind.Diode,
            "Y" or "X" or "XTAL" when pins <= 4 => PartKind.Crystal,
            "Q" or "T" or "M" when pins is >= 3 and <= 9 => PartKind.Transistor,
            "J" or "P" or "CN" or "CON" or "X" or "SW" or "S" or "K" => PartKind.Connector,
            "TP" => PartKind.TestPoint,
            _ => pins >= 3 ? PartKind.Chip : PartKind.Other,
        };
    }

    /// <summary>Reads a value with a unit, such as 10 µF, 4.7uH or 100n.</summary>
    /// <param name="text">The text; what follows the value does not matter.</param>
    /// <param name="unit">The unit, F, H or Ω. The text may leave it out only where it has a prefix.</param>
    /// <returns>The value in that unit; null when the text is not one.</returns>
    public static double? Value(string? text, char unit)
    {
        if (text is null || ValueText().Match(text) is not { Success: true } m) return null;
        var given = m.Groups["unit"].Value;
        if (given.Length == 0 ? m.Groups["prefix"].Length == 0 : !(unit == '\x3A9' ? given is "\x3A9" or "\x2126" or "R" || given.StartsWith("ohm", StringComparison.OrdinalIgnoreCase) : given[0] == unit)) return null;
        if (!double.TryParse(m.Groups["number"].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return null;
        return number * m.Groups["prefix"].Value switch { "p" => 1e-12, "n" => 1e-9, "u" or "\xB5" or "\x3BC" => 1e-6, "m" => 1e-3, "k" or "K" => 1e3, "M" => 1e6, _ => 1 };
    }

    /// <summary>A capacitor's value.</summary>
    /// <param name="part">The part.</param>
    /// <returns>Its capacitance in farads; null when the schematic does not say.</returns>
    public static double? Farads(INetlistPart part) => Value(part.Comment, 'F') ?? Value(part.Parameter("Capacitance"), 'F') ?? Value(part.Parameter("Value"), 'F');

    /// <summary>An inductor's value.</summary>
    /// <param name="part">The part.</param>
    /// <returns>Its inductance in henries; null when the schematic does not say.</returns>
    public static double? Henries(INetlistPart part) => Value(part.Comment, 'H') ?? Value(part.Parameter("Inductance"), 'H') ?? Value(part.Parameter("Value"), 'H');

    /// <summary>A resistor's value, or that of each in an array.</summary>
    /// <param name="part">The part.</param>
    /// <returns>Its resistance in ohms; null when the schematic does not say.</returns>
    public static double? Ohms(INetlistPart part) => Value(part.Comment, '\x3A9') ?? Value(part.Parameter("Resistance"), '\x3A9') ?? Value(part.Parameter("Value"), '\x3A9');

    /// <summary>Reads the voltage a supply's name tells: 3.3 for 3V3 or VDD_3V3, 12.5 for +12V5, 5 for 5V_USB.</summary>
    /// <param name="name">The net's name.</param>
    /// <returns>The voltage; null when the name does not tell one.</returns>
    public static double? VoltsOf(string name)
    {
        if (VoltageText().Match(name) is not { Success: true } m) return null;
        var whole = double.Parse(m.Groups["whole"].Value, CultureInfo.InvariantCulture);
        var part = m.Groups["part"].Success ? double.Parse("0." + m.Groups["part"].Value, CultureInfo.InvariantCulture) : 0;
        return (m.Groups["sign"].Value == "-" ? -1 : 1) * (whole + part);
    }

    // A fuse, of either kind: what is on both sides of it is one supply.
    internal static bool IsFuse(INetlistPart part) => part.Pins.Count == 2 && Letters().Match(part.Designator).Value.ToUpperInvariant() is "F" or "FU" or "PTC";

    /// <summary>
    /// The pins a part joins in pairs without being what a signal ends at: the two of a resistor, and those of each resistor in an
    /// array or each winding of a choke. Which belong together is told by the symbol, where they are drawn across from each other,
    /// and otherwise by how arrays are numbered, down one side and up the other.
    /// </summary>
    /// <param name="part">The part.</param>
    /// <returns>The pairs; empty for any other part, and for a choke whose symbol does not tell.</returns>
    public static IReadOnlyList<(INetPin A, INetPin B)> Channels(INetlistPart part)
    {
        ArgumentNullException.ThrowIfNull(part);
        var pins = part.Pins.DistinctBy(p => p.PinDesignator, StringComparer.OrdinalIgnoreCase).ToList();
        var letters = Letters().Match(part.Designator).Value.ToUpperInvariant();
        if (pins.Count == 2) return letters is "R" or "C" or "L" or "FB" or "RS" ? [(pins[0], pins[1])] : [];
        var isArray = letters is "R" or "RN" or "RA" or "RP" or "RR" or "RM" && pins.Count >= 4 && pins.Count % 2 == 0
            && part.Parameter("Circuit Type")?.Contains("bus", StringComparison.OrdinalIgnoreCase) != true;
        if (!isArray && !(letters is "L" or "FL" or "CM" or "CMC" or "FB" && pins.Count == 4)) return [];
        var drawn = new[] { Across(p => p.Location.Y, p => p.Location.X), Across(p => p.Location.X, p => p.Location.Y) }.Where(d => d.Pairs.Count > 0).ToList();
        if (drawn.Count > 0) return drawn.MaxBy(d => d.Distance).Pairs;
        if (!isArray || pins.Any(p => !int.TryParse(p.PinDesignator, out _))) return [];
        var byNumber = pins.OrderBy(p => int.Parse(p.PinDesignator, CultureInfo.InvariantCulture)).ToList();
        return Enumerable.Range(0, pins.Count / 2).Select(i => (byNumber[i], byNumber[pins.Count - 1 - i])).ToList();

        // The two in each row, when every row has two; the sides of a symbol are farther apart than its rows.
        (List<(INetPin, INetPin)> Pairs, double Distance) Across(Func<INetPin, Coord> row, Func<INetPin, Coord> along)
        {
            var rows = pins.GroupBy(p => (p.Sheet, row(p))).Select(g => g.ToList()).ToList();
            return rows.Any(r => r.Count != 2 || along(r[0]) == along(r[1])) ? ([], 0)
                : (rows.Select(r => (r[0], r[1])).ToList(), rows.Min(r => Math.Abs((along(r[0]) - along(r[1])).ToMm())));
        }
    }

    // The pins of a transistor: which end is which matters where two make a half bridge.
    // A pin a regulator gives its voltage at.
    internal static bool IsOutput(INetPin pin) => pin.ElectricalType == PinElectricalType.PowerOut
        || pin.PinName is { } n && n.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9').ToUpperInvariant() is "OUT" or "VOUT" or "OUTP" or "OUTN" or "VREG" or "VO" or "REFOUT";

    // Currents in amperes: the largest the text has, with its unit, or a number alone.
    internal static double? Amperes(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var alone)) return alone >= 0 ? alone : null;
        var found = AmpereText().Matches(text).Select(m => double.Parse(m.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture)
            * m.Groups[2].Value switch { "n" => 1e-9, "u" or "\xB5" or "\x3BC" => 1e-6, "m" => 1e-3, _ => 1 }).ToList();
        return found.Count == 0 ? null : found.Max();
    }

    [GeneratedRegex(@"(\d+(?:[.,]\d+)?)\s*([numµμ]?)A(?![a-z0-9])")]
    private static partial Regex AmpereText();

    internal static bool IsDrain(INetPin pin) => pin.PinName is { } n && (n.Equals("D", StringComparison.OrdinalIgnoreCase) || n.StartsWith("DRAIN", StringComparison.OrdinalIgnoreCase));

    internal static bool IsSource(INetPin pin) => pin.PinName is { } n && (n.Equals("S", StringComparison.OrdinalIgnoreCase) || n.StartsWith("SOURCE", StringComparison.OrdinalIgnoreCase));

    internal static bool IsGate(INetPin pin) => pin.PinName is { } n && (n.TrimEnd('1', '2').Equals("G", StringComparison.OrdinalIgnoreCase) || n.StartsWith("GATE", StringComparison.OrdinalIgnoreCase));

    private static bool IsTransistor(INetlistPart part)
    {
        bool Has(params string[] names) => part.Pins.Any(p => names.Contains(p.PinName?.TrimEnd('1', '2', '3', '4', '5') ?? "", StringComparer.OrdinalIgnoreCase));
        return part.Pins.Count <= 12 && (Has("G", "GATE") && Has("D", "DRAIN") && Has("S", "SOURCE") || Has("B", "BASE") && Has("C", "COLLECTOR") && Has("E", "EMITTER"));
    }

    [GeneratedRegex("^[A-Za-z]+")]
    private static partial Regex Letters();

    [GeneratedRegex("^\\s*(?<number>\\d+(?:[.,]\\d+)?)\\s*(?<prefix>[pnu\xB5\x3BCmkKM]?)\\s*(?<unit>F|H|\x3A9|\x2126|R|[Oo]hms?)?(?![A-Za-z])")]
    private static partial Regex ValueText();

    [GeneratedRegex(@"(?<![A-Za-z0-9.])(?<sign>[+-]?)(?<whole>\d{1,3})(?:V(?<part>\d{1,2})?|\.(?<part>\d{1,2})V)(?![0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex VoltageText();
}
