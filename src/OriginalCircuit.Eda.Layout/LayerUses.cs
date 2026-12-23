using System.Text.RegularExpressions;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What a copper layer of a board is given to.</summary>
public enum LayerUse
{
    /// <summary>Tracks of any signal.</summary>
    Signal,

    /// <summary>Tracks whose impedance and return current matter: pairs, and nets with an impedance to keep. Others stay off it where they can.</summary>
    HighSpeed,

    /// <summary>Ground, whole: signals on the layers next to it return through it. Nothing is routed on it.</summary>
    Ground,

    /// <summary>Supplies, each with an area of copper of its own. No signal is routed on it.</summary>
    Power,
}

/// <summary>Tells what a board's copper layers are given to, and what they had better be.</summary>
public static partial class LayerUses
{
    /// <summary>
    /// Tells what each copper layer is given to. In this order: what is told, a plane's net, the layer's name (such as L2-GND,
    /// PWR, L3-HS, L4-GATES), and a net poured over most of an inner layer that has no other's tracks. Any other layer is for signals,
    /// and so are the two outer ones unless told otherwise, as parts are on them.
    /// </summary>
    /// <param name="board">The board.</param>
    /// <param name="told">What some layers are for, by id; null for nothing.</param>
    /// <returns>The use of each copper layer, by id.</returns>
    public static IReadOnlyDictionary<int, LayerUse> Read(IPcbDocument board, IReadOnlyDictionary<int, LayerUse>? told = null)
    {
        ArgumentNullException.ThrowIfNull(board);
        var copper = board.Layers.Where(l => l.IsCopper).ToList();
        var whole = board.Outline is { } outline ? Size(LayoutBoard.Flatten(outline.Edges)) : 0;
        var uses = new Dictionary<int, LayerUse>();
        for (var i = 0; i < copper.Count; i++)
        {
            var layer = copper[i];
            uses[layer.Id] = told is not null && told.TryGetValue(layer.Id, out var use) ? use
                : layer.Kind == PcbLayerKind.Plane ? layer.PlaneNet is { } net && BoardRules.IsNamedGround(net) ? LayerUse.Ground : LayerUse.Power
                : i == 0 || i == copper.Count - 1 ? LayerUse.Signal
                : Named(layer.Name) ?? Filled(layer.Id);
        }
        return uses;

        // By the one net whose zones take most of it, if there is one.
        LayerUse Filled(int id) => whole > 0 && board.Zones.Where(z => z.Layers.Contains(id) && z.NetName is not null).GroupBy(z => z.NetName!, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Sum(z => Size(LayoutBoard.Flatten(z.Outline))) > whole / 2)?.Key is { } net
            && !board.Tracks.Any(t => t.Layer == id && t.NetName is { } n && !string.Equals(n, net, StringComparison.OrdinalIgnoreCase))
                ? BoardRules.IsNamedGround(net) ? LayerUse.Ground : LayerUse.Power : LayerUse.Signal;
    }

    /// <summary>
    /// What to give the layers of a new board to: every signal layer next to a ground, and from four layers on one for supplies,
    /// itself next to a ground, with more of them than one only above fourteen.
    /// </summary>
    /// <param name="layers">How many copper layers it has.</param>
    /// <returns>The uses from the top down.</returns>
    public static IReadOnlyList<LayerUse> Suggest(int layers)
    {
        const LayerUse s = LayerUse.Signal, h = LayerUse.HighSpeed, g = LayerUse.Ground, p = LayerUse.Power;
        ArgumentOutOfRangeException.ThrowIfLessThan(layers, 1);
        switch (layers)
        {
            case <= 3: return Enumerable.Range(0, layers).Select(i => i == 1 && layers == 3 ? g : s).ToList();
            case 4: return [s, g, p, s];
            case 6: return [s, g, h, p, g, s];
            case 8: return [s, g, h, g, p, h, g, s];
        }
        // Signals and grounds by turns from either side, with the supplies in the middle where the turns do not meet.
        var uses = new LayerUse[layers];
        for (var i = 0; i < layers; i++)
        {
            var depth = Math.Min(i, layers - 1 - i);
            uses[i] = depth % 2 == 1 ? g : depth == 0 ? s : h;
        }
        var middle = layers / 2;
        uses[middle] = p;
        if (layers > 14) uses[Array.FindLastIndex(uses, middle - 1, u => u == h)] = p;
        if (uses[middle - 1] is s or h && uses[Math.Min(middle + 1, layers - 1)] is s or h) uses[middle - 1] = g;
        return uses;
    }

    private static LayerUse? Named(string name) =>
        GroundName().IsMatch(name) ? LayerUse.Ground
        : PowerName().IsMatch(name) ? LayerUse.Power
        : HighSpeedName().IsMatch(name) ? LayerUse.HighSpeed
        // Any other name that somebody gave it tells that it is for something of the kind.
        : SignalName().IsMatch(name) || CommonName().Replace(name, "").Any(char.IsLetter) ? LayerUse.Signal : null;

    internal static double Size(Pt[] points)
    {
        double sum = 0;
        for (int i = 0, j = points.Length - 1; i < points.Length; j = i++) sum += points[j].X * points[i].Y - points[i].X * points[j].Y;
        return Math.Abs(sum) / 2;
    }

    [GeneratedRegex(@"(?<![A-Za-z])(A|D|P|S)?(GND|GROUND|VSS)", RegexOptions.IgnoreCase)]
    private static partial Regex GroundName();

    [GeneratedRegex(@"(?<![A-Za-z])(PWR|POWER|SUPPLY|SUPPLIES|VCC|VDD)(?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex PowerName();

    [GeneratedRegex(@"(?<![A-Za-z])(HS|HIGH[ _-]?SPEED|RF|DDR)(?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex HighSpeedName();

    [GeneratedRegex(@"(?<![A-Za-z])(L(?=[ _-]?\d)|LAYER|MID|INNER|INTERNAL|INT|IN|CU|COPPER|SIGNAL|PLANE|ART(WORK)?)(?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex CommonName();

    [GeneratedRegex(@"(?<![A-Za-z])(LS|SIG)(?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex SignalName();
}
