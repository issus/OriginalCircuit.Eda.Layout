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
        var found = new List<ClearanceViolation>();
        var number = new Dictionary<CopperShape, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < layout.Shapes.Count; i++) number[layout.Shapes[i]] = i;
        foreach (var a in layout.Shapes)
            foreach (var b in layout.Index.Near(a, layout.Rules.LargestClearance).ToList())
            {
                if (number[b] <= number[a] || !Differ(a, b)) continue;
                var required = layout.Rules.Clearance(a, b);
                var (gap, at) = CopperShape.Gap(a, b, required);
                if (gap + a.Slack + b.Slack + 2 >= required || layout.Rules.LeftToFootprint(a, b)) continue;
                var name = layout.LayerName(a.Layer);
                found.Add(new ClearanceViolation(a.Source, b.Source, a.Layer, at.ToCoordPoint(), Raw(Math.Max(gap, 0)), Raw(required),
                    $"{LayoutBoard.Describe(a)} and {LayoutBoard.Describe(b)} are {Raw(Math.Max(gap, 0)).ToMm():0.###} mm apart on {name}, not {Raw(required).ToMm():0.###}"));
            }
        return found.OrderBy(v => v.Layer).ToList();
        static Coord Raw(double v) => Coord.FromRaw((int)Math.Round(v));
    }

    // Whether two shapes have to keep apart. What a component is made of is its footprint's business.
    internal static bool Differ(CopperShape a, CopperShape b)
    {
        if (ReferenceEquals(a.Source, b.Source)) return false;
        if (a.Component is not null && ReferenceEquals(a.Component, b.Component) && (a.Net is null || b.Net is null)) return false;
        if (a.IsBareHole || b.IsBareHole) return true;
        return a.Net is null || b.Net is null || !string.Equals(a.Net, b.Net, StringComparison.OrdinalIgnoreCase);
    }
}
