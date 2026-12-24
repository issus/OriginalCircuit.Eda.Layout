using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

// The distance from the edge of a drilled hole to copper, which a clearance rule may have beside its plain gap.
public class HoleTests
{
    private static PcbRuleConstraint.Clearance Asked(double gap, double fromHoles) => new(Mm(gap))
    {
        ByKind = new[] { PcbScopeTest.Track, PcbScopeTest.Via, PcbScopeTest.SmdPad, PcbScopeTest.ThroughHolePad, PcbScopeTest.Zone }.Select(k => new PcbRuleConstraint.KindClearance(k, PcbScopeTest.Hole, Mm(fromHoles))).ToList(),
    };

    // A clearance of 0.15 mm, and what is asked from holes if anything is.
    private static TestBoard Board(double? fromHoles)
    {
        var b = new TestBoard(40, 30, 2);
        b.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.Clearance);
        b.Rules.Add(new PcbDesignRule("Clearance", fromHoles is { } h ? Asked(0.15, h) : new PcbRuleConstraint.Clearance(Mm(0.15)), new PcbRuleScope.All()));
        return b;
    }

    [Fact]
    public void Every_hole_is_checked_whether_it_has_copper_or_not()
    {
        List<string> Found(double? fromHoles)
        {
            var b = Board(fromHoles);
            b.CreateVia(P(10, 10), Mm(0.6), Mm(0.3), 1, 2, "A");
            b.CreateTrack(P(5, 10.6), P(15, 10.6), Mm(0.2), 1, "B");         // 0.2 mm from the via's copper, 0.35 mm from its hole
            b.AddPad("", 20, 20, 0, 0, All, 1.4, false);
            b.CreateTrack(P(15, 21), P(25, 21), Mm(0.2), 1, "C");            // 0.2 mm from a hole without copper
            return ClearanceCheck.Run(b).Select(v => v.Description).ToList();
        }

        Assert.Empty(Found(null));
        Assert.Contains("0.2 mm apart", Assert.Single(Found(0.3)));
        var both = Found(0.4);
        Assert.Equal(2, both.Count);
        Assert.Contains(both, d => d.StartsWith("the hole of via (A) and track (B) are 0.35 mm apart") && d.EndsWith("not 0.4"));
    }

    [Fact]
    public void What_is_laid_keeps_the_distance_to_holes()
    {
        foreach (var fromHoles in new[] { (double?)null, 0.5 })
        {
            var b = Board(fromHoles);
            b.AddPad("A", 5, 10, 0.8, 0.8);
            b.AddPad("A", 35, 10, 0.8, 0.8);
            // Two rows of vias with a gap between them for a track, if holes ask for no more than copper.
            for (var x = 6; x < 35; x++) foreach (var y in new[] { 9.55, 10.45 }) b.CreateVia(P(x, y), Mm(0.4), Mm(0.2), 1, 2, "G");
            var hits = new ClearanceProbe(b).Track(P(9.8, 10), P(10.2, 10), Mm(0.2), 1, "A");
            Assert.Equal(fromHoles is null ? [] : ["the hole of via (G)", "the hole of via (G)"], hits.Select(h => h.Description));
            // A via's own hole asks for as much from what is there.
            Assert.Equal(fromHoles is null ? 0 : 1, new ClearanceProbe(b).Via(P(5, 10.8), Mm(0.4), Mm(0.2), "C").Count);
            var result = new Autorouter(b, new RoutingOptions()).Route();
            Assert.Empty(result.Failures);
            result.Apply(b);
            Assert.Empty(ClearanceCheck.Run(b));
        }
    }

    [Fact]
    public void An_edit_gives_a_rule_a_distance_for_holes_and_a_new_rule_keeps_it()
    {
        var b = Board(null);
        foreach (var (net, y) in new[] { ("A", 20.0), ("B", 25.0) }) b.AddPad(net, 5, y);
        b.CreateVia(P(10, 10), Mm(0.6), Mm(0.3), 1, 2, "A");
        b.CreateTrack(P(5, 10.6), P(15, 10.6), Mm(0.2), 1, "B");
        var run = BoardEdits.Parse("""[{"do": "rule", "name": "Clearance", "holeToCopper": 0.4}, {"do": "addRule", "name": "Wide", "nets": "A", "clearance": 0.18}]""").Run(b);
        Assert.True(run.IsComplete);
        Assert.Contains(run.Change!.New, p => p.Kind == ProblemKind.Clearance && p.Message.Contains("the hole of via (A)"));
        Assert.Contains(run.Change.Rules, r => r.Rule == "Clearance" && r.After!.Contains("from holes 0.4"));
        var rule = Assert.IsType<PcbRuleConstraint.Clearance>(b.DesignRules.Single(r => r.Name == "Clearance").Constraint);
        Assert.Equal(Mm(0.15), rule.Gap);
        Assert.Contains("as far from holes as rule Clearance", Assert.Single(run.Edits[1].Notes));
        Assert.Equal(rule.ByKind, ((PcbRuleConstraint.Clearance)b.DesignRules.Single(r => r.Name == "Wide").Constraint).ByKind);
        Assert.Contains("clearance", BoardEdits.Parse("""[{"do": "addRule", "name": "Holes", "holeToCopper": 0.3}]""").Run(b).Edits[0].Message);
        BoardEdits.Parse("""[{"do": "rule", "name": "Clearance", "holeToCopper": 0}]""").Run(b);
        Assert.Empty(((PcbRuleConstraint.Clearance)b.DesignRules.Single(r => r.Name == "Clearance").Constraint).ByKind);
    }

    [Fact]
    public void Vias_of_a_ball_grid_are_chosen_with_their_holes_distance()
    {
        // Balls 0.8 mm apart: the usual 0.35 mm via fits, but its 0.25 mm hole is too near where a track goes by.
        TestBoard Grid(double? fromHoles)
        {
            var b = Board(fromHoles);
            b.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.ViaSize);
            b.Rules.Add(new PcbDesignRule("Vias", new PcbRuleConstraint.ViaSize(new PcbValueRange(Mm(0.3), Mm(0.35), Mm(1)), new PcbValueRange(Mm(0.1), Mm(0.25), Mm(0.5))), new PcbRuleScope.All()));
            b.AddZone("GND", 2, Box(0.5, 0.5, 39.5, 29.5));
            var part = b.AddPart("U1", 20, 15);
            for (var i = 0; i < 6; i++) for (var j = 0; j < 6; j++) b.AddPad(part, i is 2 or 3 && j is 2 or 3 ? "GND" : "", (i - 2.5) * 0.8, (j - 2.5) * 0.8, 0.3, 0.3);
            return b;
        }

        var plain = Grid(null);
        Assert.All(FanOut.Plan(plain, plain.PartList[0]).Vias, v => Assert.Equal((Mm(0.35), Mm(0.25)), (v.Diameter, v.HoleSize)));
        var held = Grid(0.25);
        var fan = FanOut.Plan(held, held.PartList[0]);
        Assert.NotEmpty(fan.Vias);
        Assert.All(fan.Vias, v => Assert.Equal((Mm(0.35), Mm(0.15)), (v.Diameter, v.HoleSize)));
        fan.Apply(held);
        Assert.DoesNotContain(ClearanceCheck.Run(held), v => !v.Description.Contains("zone"));
    }
}
