using System.Globalization;
using System.Text;
using OriginalCircuit.Eda.Models.Nets;
using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout;

/// <summary>Where a current is known from.</summary>
public enum CurrentOrigin
{
    /// <summary>Someone has stated it, in the schematic or in the options.</summary>
    Stated,

    /// <summary>The part's entry in its library has it, as a distributor or its maker gives it.</summary>
    Library,

    /// <summary>It is worked out of what is drawn further on.</summary>
    WorkedOut,
}

/// <summary>What a part draws from a supply.</summary>
/// <param name="Part">The part.</param>
/// <param name="Amperes">The current.</param>
/// <param name="Origin">Where it is known from.</param>
/// <param name="Reason">What it is for, or what tells it, in words.</param>
public sealed record SupplyLoad(INetlistPart Part, double Amperes, CurrentOrigin Origin, string Reason);

/// <summary>What flows on one net of the supplies: where it comes in, and what each part takes of it.</summary>
/// <param name="Net">The net.</param>
/// <param name="Volts">Its voltage; null when the schematics do not tell.</param>
/// <param name="From">The parts it comes in by: a regulator, an inductor, a ferrite, a connector. Empty when that is not told.</param>
/// <param name="To">What the parts on it draw, those among them that lead on to other nets.</param>
public sealed record SupplyFlow(INet Net, double? Volts, IReadOnlyList<INetlistPart> From, IReadOnlyList<SupplyLoad> To)
{
    /// <summary>What the net is stated to be made for beyond what its parts are known to draw, in amperes: where it goes is not told.</summary>
    public double Rest { get; init; }

    /// <summary>The parts supplied from it of which nothing tells what they draw.</summary>
    public IReadOnlyList<INetlistPart> Untold { get; init; } = [];

    /// <summary>All that comes in, in amperes, as far as it is told.</summary>
    public double Amperes => To.Sum(t => t.Amperes) + Rest;
}

/// <summary>What the schematics do not tell of currents.</summary>
public sealed record PowerTreeOptions
{
    /// <summary>
    /// What parts draw in amperes, or regulators give, by designator with the pin's name or the net: IC5.VDD or IC5.3V3; by designator
    /// alone for a part with one supply. These go before what the schematics state.
    /// </summary>
    public IReadOnlyDictionary<string, double> Loads { get; init; } = new Dictionary<string, double>();

    /// <summary>The voltages of nets the schematics give none for, by the schematics' names for them.</summary>
    public IReadOnlyDictionary<string, double> Volts { get; init; } = new Dictionary<string, double>();

    /// <summary>Whether what a part's library entry says of its supply current is used where nothing is stated.</summary>
    public bool UseLibrary { get; init; } = true;

    /// <summary>How much of what a switching converter takes it gives, where its part does not state an efficiency.</summary>
    public double Efficiency { get; init; } = 0.85;
}

/// <summary>
/// What flows where in a design's supplies. A current belongs to what draws it: each part states its own, and what a regulator, a ferrite
/// or a piece of copper carries is the sum of what is behind it. No branch has to be made for what goes by another.
/// </summary>
/// <remarks>
/// A part states what it draws by a parameter in the schematic, or in its library where that is the same for every use: Current for one
/// with a single supply, or Current and the name of a pin or a net, such as Current VDDIO or Current 3V3, with a value such as 250mA. At
/// the output of a regulator the same states what the supply is made for.
/// </remarks>
public sealed class PowerTree
{
    private readonly INetlist _list;

    private PowerTree(INetlist list, IReadOnlyList<SupplyFlow> flows, IReadOnlyList<RuleRemark> remarks) => (_list, Flows, Remarks) = (list, flows, remarks);

    /// <summary>What flows on each net of the supplies, the largest current first.</summary>
    public IReadOnlyList<SupplyFlow> Flows { get; }

    /// <summary>What to know besides: what is not told, and what is made to carry more than its rating.</summary>
    public IReadOnlyList<RuleRemark> Remarks { get; }

    /// <summary>Works out the currents of a design.</summary>
    /// <param name="intent">What its schematics tell.</param>
    /// <param name="options">What they do not; null for nothing.</param>
    /// <returns>The currents.</returns>
    /// <exception cref="ArgumentException">The options have a part, a pin or a net that is not there.</exception>
    public static PowerTree Read(DesignIntent intent, PowerTreeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(intent);
        var reader = new PowerTreeReader(intent, options ?? new PowerTreeOptions());
        return new PowerTree(intent.Netlist, reader.Read(), reader.Remarks);
    }

    /// <summary>The currents that are known, by the names a board has for its nets, of the parts that are on it.</summary>
    /// <param name="board">The board, of this design.</param>
    /// <returns>The currents, by net.</returns>
    public IReadOnlyDictionary<string, NetCurrents> On(IPcbDocument board)
    {
        ArgumentNullException.ThrowIfNull(board);
        var names = BoardNames.Of(board, _list);
        var there = board.Components.Select(c => c.Designator).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, NetCurrents>(StringComparer.OrdinalIgnoreCase);
        foreach (var flow in Flows)
        {
            if (!names.TryGetValue(flow.Net, out var net) || result.ContainsKey(net)) continue;
            var to = flow.To.Where(t => t.Amperes > 0 && there.Contains(t.Part.Designator)).GroupBy(t => t.Part.Designator, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Sum(t => t.Amperes), StringComparer.OrdinalIgnoreCase);
            if (to.Count > 0 || flow.Rest > 0) result[net] = new NetCurrents(net, flow.From.Select(p => p.Designator).Where(there.Contains).ToList(), to) { Rest = flow.Rest };
        }
        return result;
    }

    /// <summary>The currents in words.</summary>
    /// <param name="each">How many of anything to list.</param>
    /// <returns>The text.</returns>
    public string ToText(int each = 12)
    {
        var text = new StringBuilder();
        static string A(double v) => v >= 0.9995 ? $"{Math.Round(v, 2).ToString("0.##", CultureInfo.InvariantCulture)} A" : v >= 0.0009995 ? $"{(v * 1e3).ToString("0.#", CultureInfo.InvariantCulture)} mA" : $"{(v * 1e6).ToString("0.#", CultureInfo.InvariantCulture)} µA";
        var known = Flows.Where(f => f.Amperes > 0).ToList();
        text.AppendLine(CultureInfo.InvariantCulture, $"Supplies: {Flows.Count}, of {known.Count} of which something is known");
        foreach (var f in known.Take(each))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  {f.Net.Name}{(f.Volts is { } v ? $" ({v:0.##} V)" : "")}: {A(f.Amperes)}{(f.From.Count > 0 ? $" from {string.Join(", ", f.From.Select(p => p.Designator))}" : "")}");
            foreach (var load in f.To.OrderByDescending(t => t.Amperes).Take(each)) text.AppendLine(CultureInfo.InvariantCulture, $"    {load.Part.Designator} {A(load.Amperes)}, {load.Reason}");
            if (f.To.Count > each) text.AppendLine(CultureInfo.InvariantCulture, $"    … and {f.To.Count - each} more");
            if (f.Rest > 0) text.AppendLine(CultureInfo.InvariantCulture, $"    {A(f.Rest)} more, for what does not state its own");
            if (f.Untold.Count > 0) text.AppendLine(CultureInfo.InvariantCulture, $"    not told: {string.Join(", ", f.Untold.Take(each).Select(p => p.Designator))}{(f.Untold.Count > each ? $" and {f.Untold.Count - each} more" : "")}");
        }
        if (known.Count > each) text.AppendLine(CultureInfo.InvariantCulture, $"  … and {known.Count - each} more");
        foreach (var (what, those) in new[] { ("To settle", Remarks.Where(r => r.IsQuestion).ToList()), ("To know", Remarks.Where(r => !r.IsQuestion).ToList()) })
        {
            if (those.Count == 0) continue;
            text.AppendLine(CultureInfo.InvariantCulture, $"{what}: {those.Count}");
            foreach (var r in those.Take(each)) text.AppendLine(CultureInfo.InvariantCulture, $"  {r.Subject}: {r.Message}");
            if (those.Count > each) text.AppendLine(CultureInfo.InvariantCulture, $"  … and {those.Count - each} more");
        }
        return text.ToString();
    }
}
