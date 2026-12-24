using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

/// <summary>Rules on whole signal paths, on the order pads are joined in, and on the copper return currents run in.</summary>
public class SignalPathTests
{
    private static PcbRuleScope Is(PcbScopeTest kind, string? name = null) => new PcbRuleScope.Test(kind, name);

    private static PcbDesignRule Matched(double mm, PcbRuleScope scope, bool withinPairs = false) =>
        new("Match", new PcbRuleConstraint.MatchedLength(Mm(mm)) { BetweenNets = !withinPairs, WithinPairs = withinPairs }, scope) { Priority = 1 };

    // Signals from U1 at the left to U2 at the right, each through a resistor somewhere on the way, all in straight lines. The end of
    // each is where its length is told by.
    private static TestBoard Board(params (string Name, double Y, double Resistor, double End)[] signals)
    {
        var b = new TestBoard(80, 40);
        TestBoard.Part u1 = b.AddPart("U1", 5, 0), u2 = b.AddPart("U2", 5, 0);
        foreach (var (name, y, resistor, end) in signals)
        {
            var r = b.AddPart("R" + name, resistor, y);
            string near = name, far = name + "_R";
            var from = b.AddPad(u1, near, 0, y, 0.4, 0.4);
            b.AddPad(r, near, -0.5, 0, 0.4, 0.4);
            b.AddPad(r, far, 0.5, 0, 0.4, 0.4);
            var to = b.AddPad(u2, far, end - 5, y, 0.4, 0.4);
            b.CreateTrack(P(5, y), P(resistor - 0.5, y), Mm(0.2), 1, near);
            b.CreateTrack(P(resistor + 0.5, y), P(end, y), Mm(0.2), 1, far);
            b.AddSignalPath(new PcbSignalPath(name + "_PP1", [$"U1-{from.Designator}", $"R{name}-1", $"R{name}-2", $"U2-{to.Designator}"]));
        }
        b.AddClass(new PcbClass(PcbClassKind.SignalPath, "BUS", signals.Select(s => s.Name + "_PP1").ToList()));
        return b;
    }

    [Fact]
    public void A_path_is_measured_through_what_is_in_series_with_it()
    {
        var b = Board(("A", 5, 20, 45), ("B", 10, 30, 45));
        var path = new BoardLengths(b).SignalPath("A_PP1")!;
        Assert.Equal(39, path.Length.ToMm(), 3);
        Assert.Equal(["A", "A_R"], path.Nets);
        Assert.Equal(["RA"], path.Through.Select(p => p.Designator));
        Assert.Null(new BoardLengths(b).SignalPath("C"));
        b.TrackList.RemoveAt(1);
        Assert.Null(new BoardLengths(b).SignalPath("A_PP1"));
    }

    [Fact]
    public void Paths_are_matched_as_a_whole_and_their_nets_are_not()
    {
        // The resistors are at different places, so the nets differ by 10 mm, and the paths not at all.
        var b = Board(("A", 5, 20, 45), ("B", 10, 30, 45));
        b.Rules.Add(Matched(1, Is(PcbScopeTest.SignalPathClass, "BUS")));
        Assert.Empty(new BoardLengths(b).Check());
        Assert.Equal(["A_PP1", "B_PP1"], Assert.Single(BoardReport.Of(b).Matched).Members.Keys.Order());
        Assert.Equal(["B", "B_R"], new BoardRules(b).For("A", 1).MatchedWith);

        var c = Board(("A", 5, 20, 45), ("B", 10, 30, 50));
        c.Rules.Add(Matched(1, Is(PcbScopeTest.SignalPathClass, "BUS")));
        var finding = Assert.Single(new BoardLengths(c).Check());
        Assert.Equal((LengthFindingKind.Unmatched, "A_PP1", "B_PP1", 5.0), (finding.Kind, finding.Subjects[0], finding.Subjects[1], Math.Round(finding.Actual, 3)));
    }

    [Fact]
    public void Every_matched_length_rule_counts_and_not_only_the_first()
    {
        var b = Board(("A", 5, 20, 45), ("B", 10, 20, 48), ("C", 15, 20, 60));
        b.AddClass(new PcbClass(PcbClassKind.Net, "LANE", ["A_R", "B_R"]));
        b.Rules.Add(Matched(2, Is(PcbScopeTest.NetClass, "LANE")));
        b.Rules.Add(Matched(10, new PcbRuleScope.Or(Is(PcbScopeTest.NetClass, "LANE"), Is(PcbScopeTest.Net, "C_R"))) with { Name = "Loose", Priority = 2 });
        Assert.Equal([("A_R", "B_R", "Match"), ("A_R", "C_R", "Loose"), ("B_R", "C_R", "Loose")], new BoardLengths(b).Check().Select(f => (f.Subjects[0], f.Subjects[1], f.Rule)));
    }

    [Fact]
    public void A_path_can_have_a_limit_of_its_own()
    {
        var b = Board(("A", 5, 20, 45), ("B", 10, 30, 60));
        b.Rules.Add(new PcbDesignRule("Long", new PcbRuleConstraint.Length(Coord.Zero, Mm(50)), Is(PcbScopeTest.SignalPathClass, "BUS")) { Priority = 1 });
        var finding = Assert.Single(new BoardLengths(b).Check());
        Assert.Equal((LengthFindingKind.TooLong, "B_PP1"), (finding.Kind, finding.Subjects[0]));
    }

    [Fact]
    public void The_shorter_paths_are_lengthened_until_they_match()
    {
        var b = Board(("A", 5, 20, 45), ("B", 15, 30, 52), ("C", 25, 12, 50));
        b.Rules.Add(Matched(0.5, Is(PcbScopeTest.SignalPathClass, "BUS")));
        var result = LengthTuner.MatchToRules(b);
        Assert.All(result.Lengths, l => Assert.Null(l.Reason));
        result.Apply(b);
        Assert.Empty(new BoardLengths(b).Check());
        Assert.Empty(ClearanceCheck.Run(b));
        Assert.Empty(Ratsnest.Find(b));
    }

    [Fact]
    public void What_two_paths_share_is_left_as_it_is()
    {
        // From U1 past U2 to U3: the way to U2 is right, and only that from there to U3 may get longer.
        var b = new TestBoard(80, 40);
        TestBoard.Part u1 = b.AddPart("U1", 5, 5), u2 = b.AddPart("U2", 25, 5), u3 = b.AddPart("U3", 45, 5);
        foreach (var part in new[] { u1, u2, u3 }) b.AddPad(part, "A", 0, 0, 0.4, 0.4);
        b.CreateTrack(P(5, 5), P(25, 5), Mm(0.2), 1, "A");
        b.CreateTrack(P(25, 5), P(45, 5), Mm(0.2), 1, "A");
        b.AddPad(u1, "B", 0, 10, 0.4, 0.4); b.AddPad(u3, "B", 5, 10, 0.4, 0.4);
        b.CreateTrack(P(5, 15), P(50, 15), Mm(0.2), 1, "B");
        b.AddSignalPath(new PcbSignalPath("A_2", ["U1-1", "U2-1"]));
        b.AddSignalPath(new PcbSignalPath("A_3", ["U1-1", "U3-1"]));
        b.AddSignalPath(new PcbSignalPath("B_3", ["U1-2", "U3-2"]));
        b.AddClass(new PcbClass(PcbClassKind.SignalPath, "TO3", ["A_3", "B_3"]));
        b.Rules.Add(Matched(0.5, Is(PcbScopeTest.SignalPathClass, "TO3")));
        LengthTuner.MatchToRules(b).Apply(b);
        var lengths = new BoardLengths(b);
        Assert.Empty(lengths.Check());
        Assert.Equal(20, lengths.SignalPath("A_2")!.Length.ToMm(), 3);
        Assert.InRange(lengths.SignalPath("A_3")!.Length.ToMm(), 44.5, 45);
    }

    [Fact]
    public void The_two_paths_of_a_pair_are_matched_to_each_other()
    {
        var b = Board(("P", 5, 20, 45), ("N", 5.6, 20, 46), ("X", 20, 20, 60));
        b.PairList.Add(new Pair("D", "P", "N"));
        b.PairList.Add(new Pair("D_R", "P_R", "N_R"));
        b.Rules.Add(Matched(0.2, Is(PcbScopeTest.SignalPathClass, "BUS"), withinPairs: true));
        var finding = Assert.Single(new BoardLengths(b).Check());
        Assert.Equal((LengthFindingKind.UnmatchedInPair, "P_PP1", "N_PP1"), (finding.Kind, finding.Subjects[0], finding.Subjects[1]));
        LengthTuner.MatchToRules(b, new TuningOptions { SkewAmplitude = Mm(1) }).Apply(b);
        Assert.DoesNotContain(new BoardLengths(b).Check(), f => f.Kind == LengthFindingKind.UnmatchedInPair);
    }

    // One controller, four chips in a row above it and a resistor to a supply at the end; the address lines are to fly by each.
    private static TestBoard FlyBy(PcbTopology order, int lines = 3)
    {
        var b = new TestBoard(90, 50, 4);
        var u1 = b.AddPart("U1", 10, 10);
        for (var i = 0; i < lines; i++) b.AddPad(u1, $"A{i}", i * 1.2, 0, 0.5, 0.5);
        for (var c = 0; c < 4; c++)
        {
            var chip = b.AddPart($"U{c + 2}", 20 + c * 14, 30);
            for (var i = 0; i < lines; i++) b.AddPad(chip, $"A{i}", i * 1.2, 0, 0.5, 0.5);
        }
        for (var i = 0; i < lines; i++)
        {
            var r = b.AddPart($"R{i + 1}", 78, 24 + i * 3);
            b.AddPad(r, $"A{i}", 0, 0, 0.6, 0.6);
            b.AddPad(r, "VTT", 1.5, 0, 0.6, 0.6);
        }
        b.Rules.Add(new PcbDesignRule("Order", new PcbRuleConstraint.Topology(order), new PcbRuleScope.Not(Is(PcbScopeTest.Net, "VTT"))) { Priority = 1 });
        b.Rules.Add(new PcbDesignRule("Supply", new PcbRuleConstraint.Supply(0.6), Is(PcbScopeTest.Net, "VTT")) { Priority = 1 });
        return b;
    }

    [Fact]
    public void A_daisy_chain_is_routed_from_pad_to_pad()
    {
        var b = FlyBy(PcbTopology.DaisyChain);
        Assert.True(new BoardRules(b).For("A0", 1).IsChain);
        new Autorouter(b, new RoutingOptions { Nets = ["A0", "A1", "A2"] }).Route().Apply(b);
        Assert.DoesNotContain(Ratsnest.Find(b), m => m.NetName != "VTT");
        Assert.Empty(ClearanceCheck.Run(b));
        Assert.DoesNotContain(RuleCheck.Run(b), f => f.Kind == RuleFindingKind.Topology);
        // In order, from the controller to the resistor that ends it.
        var lengths = new BoardLengths(b);
        var from = b.PartList[0].Pads[0];
        var ways = Enumerable.Range(1, 4).Select(c => lengths.Between(from, b.PartList[c].Pads[0], 0)!.Length).Append(lengths.Between(from, b.PartList[5].Pads[0], 0)!.Length).ToList();
        Assert.Equal(ways.Order(), ways);
        Assert.InRange(ways[4].ToMm(), lengths.Net("A0").Length.ToMm() - 3, lengths.Net("A0").Length.ToMm() + 0.5);
    }

    [Fact]
    public void A_pad_on_a_branch_of_a_daisy_chain_is_told_of()
    {
        var b = new TestBoard(60, 40);
        foreach (var (name, x, y) in new[] { ("U1", 5.0, 5.0), ("U2", 25.0, 15.0), ("U3", 45.0, 5.0) }) b.AddPad(b.AddPart(name, x, y), "A", 0, 0);
        b.CreateTrack(P(5, 5), P(45, 5), Mm(0.2), 1, "A");
        b.CreateTrack(P(25, 5), P(25, 15), Mm(0.2), 1, "A");
        Assert.Empty(RuleCheck.Run(b));
        b.Rules.Add(new PcbDesignRule("Order", new PcbRuleConstraint.Topology(PcbTopology.DaisyChain), new PcbRuleScope.All()));
        var finding = Assert.Single(RuleCheck.Run(b));
        Assert.Equal((RuleFindingKind.Topology, 10.0), (finding.Kind, Math.Round(finding.Actual.ToMm(), 2)));
        Assert.Equal(1, BoardReport.Of(b).Count(ProblemKind.Topology));
    }

    [Fact]
    public void A_rule_on_a_footprint_leaves_other_parts_alone()
    {
        var b = new TestBoard(40, 20);
        TestBoard.Part u1 = b.AddPart("U1", 5, 5), u2 = b.AddPart("U2", 15, 5);
        u1.Name = "BGA";
        foreach (var part in new[] { u1, u2 }) { b.AddPad(part, "A", 0, 0); b.AddPad(part, "B", 1.3, 0); }
        b.Rules.Add(new PcbDesignRule("Wide", new PcbRuleConstraint.Clearance(Mm(0.5)), Is(PcbScopeTest.Footprint, "BGA")) { Priority = 1 });
        Assert.Same(u1.Pads[0], Assert.Single(ClearanceCheck.Run(b)) is var v && ReferenceEquals(v.First, u1.Pads[0]) ? v.First : v.Second);
        Assert.Contains("not 0.5 (Wide)", Assert.Single(BoardReport.Of(b).Problems, p => p.Kind == ProblemKind.Clearance).Message);
    }

    [Theory]
    [InlineData(20, 0)]     // whole copper below
    [InlineData(10.2, 1)]   // the track is over it, but too near its edge
    [InlineData(9, 1)]      // half of the way it is not there at all
    public void A_track_is_to_have_whole_copper_for_its_return_current(double top, int findings)
    {
        var b = new TestBoard(60, 40);
        b.AddPad("CLK", 5, 10); b.AddPad("CLK", 45, 10);
        b.CreateTrack(P(5, 10), P(45, 10), Mm(0.2), 1, "CLK");
        b.AddPad("GND", 5, 30); b.AddPad("GND", 15, 30); b.AddPad("GND", 25, 30);
        b.Rules.Add(new PcbDesignRule("Under", new PcbRuleConstraint.ReturnPath(Mm(0.5)), Is(PcbScopeTest.Net, "CLK")) { Priority = 1 });
        Assert.True(new BoardRules(b).IsFast("CLK"));
        b.Poured.Add(new PcbCopperShape(new object(), PcbScopeTest.Zone, 2, "GND") { Areas = [new PcbCopperArea([P(1, 1), P(59, 1), P(59, top), P(1, top)], [])] });
        Assert.Equal(findings, RuleCheck.Run(b).Count(f => f.Kind == RuleFindingKind.ReturnPath));
    }
}
