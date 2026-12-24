using System.Globalization;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Nets;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// Makes a board's rules of what its schematics tell.
internal sealed partial class RulePlanner
{
    private readonly IPcbDocument _board;
    private readonly DesignIntent _intent;
    private readonly RulePlanOptions _options;
    private readonly BoardRules _rules;
    private readonly List<PcbLayerInfo> _copper;
    private readonly Dictionary<Type, List<PcbDesignRule>> _order = [];       // of each kind, the board's rules and the new ones as they will stand
    private readonly Dictionary<INet, string> _nameOf = [];
    private readonly Dictionary<string, INet> _netOf = new(StringComparer.OrdinalIgnoreCase);

    public RulePlanner(IPcbDocument board, DesignIntent intent, RulePlanOptions options)
    {
        (_board, _intent, _options, _rules) = (board, intent, options, new BoardRules(board));
        _copper = board.Layers.Where(l => l.IsCopper).ToList();
        // The board may call a net otherwise than the schematics do; the pads on it tell.
        var pads = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in board.Components)
            foreach (var pad in part.Pads.Where(p => p.NetName is not null)) pads.TryAdd($"{part.Designator}-{pad.Designator}", pad.NetName!);
        var names = board.Nets.Select(n => n.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var net in intent.Netlist.Nets)
        {
            var name = net.Pins.Select(p => pads.GetValueOrDefault($"{p.Designator}-{p.PinDesignator}")).OfType<string>().GroupBy(n => n, StringComparer.OrdinalIgnoreCase).MaxBy(g => g.Count())?.Key
                ?? (names.Contains(net.Name) ? net.Name : null);
            if (name is null) continue;
            _nameOf[net] = name;
            _netOf.TryAdd(name, net);
        }
    }

    public List<PcbClass> Classes { get; } = [];
    public List<PcbDesignRule> Rules { get; } = [];
    public List<PcbDesignRule> Changed { get; } = [];
    public List<RuleRemark> Remarks { get; } = [];

    public void Run()
    {
        if (_options.Voltages) PlanVoltages();
        if (_options.Interfaces) PlanInterfaces();
    }

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    private static string Mm(Coord c) => F(c.ToMm());
    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string Few(IReadOnlyCollection<string> names, int most = 6) => string.Join(", ", names.Take(most)) + (names.Count > most ? $" and {names.Count - most} more" : "");

    private void Class(PcbClassKind kind, string name, IEnumerable<string> members)
    {
        var made = new PcbClass(kind, name, members.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList());
        if (_board.Classes.FirstOrDefault(c => c.Kind == kind && Same(c.Name, name)) is { } old)
        {
            if (old.Members.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(made.Members)) return;
            if (!_options.Replace)
            {
                var (more, less) = (made.Members.Except(old.Members, StringComparer.OrdinalIgnoreCase).ToList(), old.Members.Except(made.Members, StringComparer.OrdinalIgnoreCase).ToList());
                Remarks.Add(new RuleRemark(name, "the board has this class already" + (more.Count > 0 ? $", without {Few(more)}" : "") + (less.Count > 0 ? $", and with {Few(less)}, which the schematics do not put in it" : ""), true));
                return;
            }
        }
        Classes.Add(made);
    }

    // The place of a new rule among those of its kind is before the first for which this is true.
    private void Rule(PcbDesignRule rule, Func<PcbDesignRule, bool> before)
    {
        var kind = rule.Constraint.GetType();
        if (_board.DesignRules.FirstOrDefault(r => Same(r.Name, rule.Name) && r.Constraint.GetType() == kind) is { } old)
        {
            if (BoardReport.InWords(old) == BoardReport.InWords(rule)) return;
            if (_options.Replace) Changed.Add(old with { Constraint = rule.Constraint, Comment = rule.Comment });
            else Remarks.Add(new RuleRemark(rule.Name, $"the board has this rule already, with {BoardReport.InWords(old)}, and by the schematics it would be {BoardReport.InWords(rule)}", true));
            return;
        }
        if (!_order.TryGetValue(kind, out var order))
            _order[kind] = order = _board.DesignRules.Where(r => r.Constraint.GetType() == kind).OrderBy(r => r.Priority).ToList();
        var at = order.FindIndex(r => before(r));
        if (at < 0) at = order.Count;
        rule = rule with { Priority = at < order.Count ? order[at].Priority : order.Count == 0 ? 1 : order[^1].Priority + 1 };
        // Adding it moves those from there on one down, as the board will.
        for (var i = at; i < order.Count; i++) order[i] = order[i] with { Priority = order[i].Priority + 1 };
        order.Insert(at, rule);
        Rules.Add(rule);
    }

    private static PcbRuleScope InNetClass(string name) => new PcbRuleScope.Test(PcbScopeTest.NetClass, name);

    private static PcbRuleScope On(IReadOnlyList<int> layers) => new PcbRuleScope.Test(PcbScopeTest.Layer) { Layers = layers };
}
