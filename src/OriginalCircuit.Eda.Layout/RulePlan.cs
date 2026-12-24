using System.Globalization;
using System.Text;
using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What to make rules of, and what the schematics do not tell.</summary>
public sealed record RulePlanOptions
{
    /// <summary>Whether to make clearance rules of the voltages of nets.</summary>
    public bool Voltages { get; init; } = true;

    /// <summary>The voltages of nets the schematics give none for, or another, by the board's names for the nets.</summary>
    public IReadOnlyDictionary<string, double> Volts { get; init; } = new Dictionary<string, double>();

    /// <summary>
    /// Whether rules and classes that are there under the names this gives them are to have what it makes of them now. When not,
    /// they stay as they are, and it is told where they differ.
    /// </summary>
    public bool Replace { get; init; }
}

/// <summary>Something to know about a design's rules.</summary>
/// <param name="Subject">What it is about.</param>
/// <param name="Message">What there is to say.</param>
/// <param name="IsQuestion">Whether someone has to look at it, or tell something the schematics do not.</param>
public sealed record RuleRemark(string Subject, string Message, bool IsQuestion = false);

/// <summary>
/// The design rules a board needs by what its schematics tell. They are the board's own rules once they are applied: whatever
/// routes the board or checks it, here or in the program it was drawn in, goes by them.
/// </summary>
/// <remarks>
/// Each rule tells in its comment what it comes from. A rule the board has for a net already is left as it is, and it is told
/// where it asks for less.
/// </remarks>
public sealed partial class RulePlan
{
    /// <summary>The classes to add, or to give other members.</summary>
    public IReadOnlyList<PcbClass> Classes { get; private init; } = [];

    /// <summary>The rules to add, in the order they are to be added in.</summary>
    public IReadOnlyList<PcbDesignRule> Rules { get; private init; } = [];

    /// <summary>The board's rules that are to have other limits, as they will be.</summary>
    public IReadOnlyList<PcbDesignRule> Changed { get; private init; } = [];

    /// <summary>What to know besides.</summary>
    public IReadOnlyList<RuleRemark> Remarks { get; private init; } = [];

    /// <summary>Whether the board has all of it already.</summary>
    public bool IsDone => Classes.Count + Rules.Count + Changed.Count == 0;

    /// <summary>Works out the rules a board needs.</summary>
    /// <param name="board">The board. It is not changed.</param>
    /// <param name="intent">What its schematics tell.</param>
    /// <param name="options">What to make rules of; null for all there is.</param>
    /// <returns>The rules.</returns>
    public static RulePlan Make(IPcbDocument board, DesignIntent intent, RulePlanOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(board);
        ArgumentNullException.ThrowIfNull(intent);
        var planner = new RulePlanner(board, intent, options ?? new RulePlanOptions());
        planner.Run();
        return new RulePlan { Classes = planner.Classes, Rules = planner.Rules, Changed = planner.Changed, Remarks = planner.Remarks };
    }

    /// <summary>Gives the board its rules.</summary>
    /// <param name="board">The board the plan was made for, as it was then.</param>
    /// <returns>The rules the board's format cannot state, each with why; they were left out.</returns>
    public IReadOnlyList<string> Apply(IPcbDocument board)
    {
        ArgumentNullException.ThrowIfNull(board);
        var refused = new List<string>();
        foreach (var c in Classes) board.AddClass(c);
        foreach (var rule in Rules)
            try { board.AddDesignRule(rule); }
            catch (NotSupportedException e) { refused.Add($"{rule.Name}: {e.Message}"); }
        foreach (var rule in Changed)
            try { board.ChangeDesignRule(rule.Name, rule.Constraint); }
            catch (NotSupportedException e) { refused.Add($"{rule.Name}: {e.Message}"); }
        return refused;
    }

    /// <summary>What a rule limits, in words.</summary>
    /// <param name="rule">The rule.</param>
    /// <returns>The words.</returns>
    public static string Describe(PcbDesignRule rule) => BoardReport.InWords(rule);

    /// <summary>The plan in words.</summary>
    /// <param name="each">How many of anything to list.</param>
    /// <returns>The text.</returns>
    public string ToText(int each = 12)
    {
        var text = new StringBuilder();
        void List<T>(string what, IReadOnlyList<T> those, Func<T, string> words)
        {
            if (those.Count == 0) return;
            text.AppendLine(CultureInfo.InvariantCulture, $"{what}: {those.Count}");
            foreach (var t in those.Take(each)) text.AppendLine(CultureInfo.InvariantCulture, $"  {words(t)}");
            if (those.Count > each) text.AppendLine(CultureInfo.InvariantCulture, $"  … and {those.Count - each} more");
        }
        if (IsDone) text.AppendLine("The board has all the rules its schematics ask for.");
        List("Classes", Classes, c => $"{c.Name}: {string.Join(", ", c.Members.Take(each))}{(c.Members.Count > each ? $" and {c.Members.Count - each} more" : "")}");
        List("Rules to add", Rules, r => $"{r.Name}: {BoardReport.InWords(r)}{(r.Comment is { } why ? $". {why}" : "")}");
        List("Rules to change", Changed, r => $"{r.Name}: {BoardReport.InWords(r)}{(r.Comment is { } why ? $". {why}" : "")}");
        List("To settle", Remarks.Where(r => r.IsQuestion).ToList(), r => $"{r.Subject}: {r.Message}");
        List("To know", Remarks.Where(r => !r.IsQuestion).ToList(), r => $"{r.Subject}: {r.Message}");
        return text.ToString();
    }
}
