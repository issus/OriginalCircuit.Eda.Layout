using OriginalCircuit.Eda.Models.Pcb;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class GridViaTests
{
    // A ball grid of 8 by 8, 0.8 mm apart, whose inner balls lead to pads round it, and ground in its middle. The usual via of 0.6 mm does not
    // fit between the balls; the rule allows 0.3 mm.
    private static (TestBoard Board, Part Grid) Board()
    {
        var b = new TestBoard(40, 40, 4);
        b.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.ViaSize);
        b.Rules.Add(new PcbDesignRule("Vias", new PcbRuleConstraint.ViaSize(new PcbValueRange(Mm(0.3), Mm(0.6), Mm(1.2)), new PcbValueRange(Mm(0.15), Mm(0.3), Mm(0.6))), new PcbRuleScope.All()) { Priority = 9 });
        b.AddZone("GND", 2, Box(0.5, 0.5, 39.5, 39.5));
        var grid = b.AddPart("U1", 20, 20);
        for (var i = 0; i < 8; i++)
            for (var j = 0; j < 8; j++)
                b.AddPad(grid, i is 3 or 4 && j is 3 or 4 ? "GND" : i is 2 or 5 && j is > 1 and < 6 ? $"S{i}{j}" : "", (i - 3.5) * 0.8, (j - 3.5) * 0.8, 0.3, 0.3);
        foreach (var i in new[] { 2, 5 })
            for (var j = 2; j < 6; j++) b.AddPad($"S{i}{j}", i == 2 ? 5 : 35, 14 + j * 2, 0.8, 0.8);
        b.AddPad("GND", 5, 5, 1.5, 1.5);
        return (b, grid);
    }

    [Fact]
    public void The_balls_of_a_grid_get_vias_that_fit_between_them()
    {
        var (b, grid) = Board();
        var fan = FanOut.Plan(b, grid);
        Assert.Empty(fan.Refused);
        // 0.35 mm leaves a track a way between two of them.
        Assert.All(fan.Vias, v => Assert.Equal((Mm(0.35), Mm(0.15)), (v.Diameter, v.HoleSize)));
        fan.Apply(b);
        Assert.Equal([], ClearanceCheck.Run(b).Select(v => v.Description).Where(d => !d.StartsWith("zone")));

        // Where the board has a size of its own that fits, that is taken.
        (b, grid) = Board();
        b.CreateVia(P(3, 35), Mm(0.32), Mm(0.16), 1, 4, "GND");
        Assert.All(FanOut.Plan(b, grid).Vias, v => Assert.Equal(Mm(0.32), v.Diameter));
    }

    [Fact]
    public void The_router_gets_out_of_a_grid_with_them_and_has_the_usual_ones_elsewhere()
    {
        var (b, _) = Board();
        // Two pads that can only be joined by vias, far from the grid.
        b.AddPad("FAR", 5, 36, 0.8, 0.8);
        b.AddPad("FAR", 35, 36, 0.8, 0.8);
        b.AddPad("WALL", 20, 20, 0.5, 39, 1).Location = P(12, 20);
        var result = new Autorouter(b, new RoutingOptions { Layers = [1, 3, 4] }).Route();
        Assert.Empty(result.Failures);
        Assert.All(result.Vias.Where(v => v.NetName.StartsWith('S')), v => Assert.Equal(Mm(0.35), v.Diameter));
        Assert.Equal([Mm(0.6)], result.Vias.Where(v => v.NetName == "FAR").Select(v => v.Diameter).Distinct());
        result.Apply(b);
        Assert.Equal([], ClearanceCheck.Run(b).Select(v => v.Description).Where(d => !d.StartsWith("zone")));
    }

    [Fact]
    public void The_usual_via_stays_where_it_fits_or_the_rule_allows_no_other()
    {
        var (b, grid) = Board();
        b.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.ViaSize);
        b.Rules.Add(new PcbDesignRule("Vias", new PcbRuleConstraint.ViaSize(new PcbValueRange(Mm(0.6), Mm(0.6), Mm(1.2)), new PcbValueRange(Mm(0.3), Mm(0.3), Mm(0.6))), new PcbRuleScope.All()) { Priority = 9 });
        Assert.NotEmpty(FanOut.Plan(b, grid).Refused);
        // Rows of a connector are no grid.
        var row = new TestBoard(40, 40, 4);
        row.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.ViaSize);
        row.Rules.Add(new PcbDesignRule("Vias", new PcbRuleConstraint.ViaSize(new PcbValueRange(Mm(0.3), Mm(0.5), Mm(1.2)), new PcbValueRange(Mm(0.15), Mm(0.25), Mm(0.6))), new PcbRuleScope.All()) { Priority = 9 });
        row.AddZone("GND", 2, Box(0.5, 0.5, 39.5, 39.5));
        var part = row.AddPart("J1", 20, 20);
        for (var i = 0; i < 20; i++) row.AddPad(part, i % 4 == 0 ? "GND" : "", (i / 2 - 4.5) * 0.8, i % 2 == 0 ? 2 : -2, 0.4, 1.4);
        Assert.All(FanOut.Plan(row, part).Vias, v => Assert.Equal(Mm(0.5), v.Diameter));
    }
}
