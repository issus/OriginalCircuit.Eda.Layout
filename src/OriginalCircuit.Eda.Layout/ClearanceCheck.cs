using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>Two objects of different nets nearer each other than their rule allows.</summary>
/// <param name="First">One object.</param>
/// <param name="Second">The other.</param>
/// <param name="Layer">The layer's id.</param>
/// <param name="At">Where they come nearest.</param>
/// <param name="Gap">How near; zero where they touch.</param>
/// <param name="Required">The distance the rule asks for.</param>
/// <param name="Description">The same in words.</param>
public sealed record ClearanceViolation(object First, object Second, int Layer, CoordPoint At, Coord Gap, Coord Required, string Description);

/// <summary>Checks the distances between a board's copper against its clearance rules.</summary>
public static class ClearanceCheck
{
    /// <summary>Finds every two objects of different nets that are too near each other.</summary>
    /// <param name="board">The board.</param>
    /// <returns>What it finds, by layer; empty when all is well.</returns>
    public static IReadOnlyList<ClearanceViolation> Run(IPcbDocument board)
    {
        var layout = new LayoutBoard(board, new BoardRules(board));
        return Find(layout).OrderBy(v => v.A.Layer).Select(v => new ClearanceViolation(v.A.Source, v.B.Source, v.A.Layer, v.At.ToCoordPoint(), Raw(Math.Max(v.Gap, 0)), Raw(v.Required),
            $"{LayoutBoard.Describe(v.A)} and {LayoutBoard.Describe(v.B)} are {LayoutBoard.GapInWords(Math.Max(v.Gap, 0), v.Required)} mm apart on {layout.LayerName(v.A.Layer)}, not {LayoutBoard.InMm(v.Required)}")).ToList();
        static Coord Raw(double v) => Coord.FromRaw((int)Math.Round(v));
    }

    // Every two shapes too near each other, once.
    internal static IEnumerable<(CopperShape A, CopperShape B, double Gap, Pt At, double Required)> Find(LayoutBoard layout)
    {
        var number = new Dictionary<CopperShape, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < layout.Shapes.Count; i++) number[layout.Shapes[i]] = i;
        var told = new HashSet<(object, object, int)>();
        foreach (var a in layout.Shapes)
            foreach (var b in layout.Index.Near(a, layout.Rules.LargestClearance).ToList())
            {
                if (number[b] <= number[a] || !Differ(a, b)) continue;
                var required = layout.Rules.CopperGap(a, b);
                var (gap, at) = CopperShape.Gap(a, b, required);
                if (gap + a.Slack + b.Slack + 2 < required)
                {
                    if (!layout.Rules.LeftToFootprint(a, b)) yield return (a, b, gap, at, required);
                    continue;
                }
                if (!layout.Rules.HolesMatter) continue;
                foreach (var (drilled, other) in new[] { (a, b), (b, a) })
                    if (NearHole(layout.Rules, drilled, other) is { } near && told.Add((drilled.Source, other.Source, a.Layer)))
                        yield return (drilled.Drill!, other, near.Gap, near.At, near.Required);
            }
    }

    // Whether the hole through one shape is nearer another shape than a rule for holes allows: a drill may wander. What is within a
    // component is its footprint's business.
    internal static (double Gap, Pt At, double Required)? NearHole(BoardRules rules, CopperShape drilled, CopperShape other)
    {
        if (drilled.Hole is null || drilled.Component is not null && ReferenceEquals(drilled.Component, other.Component)) return null;
        if (rules.HoleGap(drilled, other) is not (> 0 and var required)) return null;
        var (gap, at) = CopperShape.Gap(drilled.Drill!, other, required);
        return gap + other.Slack + 2 < required ? (gap, at, required) : null;
    }

    // Whether two shapes have to keep apart. What a component is made of is its footprint's business.
    internal static bool Differ(CopperShape a, CopperShape b)
    {
        if (ReferenceEquals(a.Source, b.Source)) return false;
        if (a.Component is not null && ReferenceEquals(a.Component, b.Component) && (a.Net is null || b.Net is null)) return false;
        if (a.IsBareHole || b.IsBareHole) return true;
        // Two tracks that have both lost their net may well be one route.
        if (a.Net is null && b.Net is null && a.Component is null && b.Component is null && a.Source is not IPcbPad && b.Source is not IPcbPad) return false;
        return a.Net is null || b.Net is null || !string.Equals(a.Net, b.Net, StringComparison.OrdinalIgnoreCase);
    }
}
