using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class LengthTests
{
    private static PcbDesignRule Rule(PcbRuleConstraint constraint, PcbRuleScope? scope = null) => new("R", constraint, scope ?? new PcbRuleScope.All()) { Priority = 1 };

    // Two pads joined by a straight track from centre to centre.
    private static void Straight(TestBoard b, string net, double y, double length)
    {
        b.AddPad(net, 5, y);
        b.AddPad(net, 5 + length, y);
        b.CreateTrack(P(5, y), P(5 + length, y), Mm(0.2), 1, net);
    }

    [Fact]
    public void A_net_is_as_long_as_the_way_from_pad_centre_to_pad_centre()
    {
        var b = new TestBoard(40, 40);
        b.AddPad("A", 5, 5);
        b.AddPad("A", 15, 5);
        // It starts at the pad's edge, and wanders inside the other pad (from 14.5): down, along and up.
        b.CreateTrack(P(5.5, 5), P(14.6, 5), Mm(0.2), 1, "A");
        b.CreateTrack(P(14.6, 5), P(14.6, 5.4), Mm(0.2), 1, "A");
        b.CreateTrack(P(14.6, 5.4), P(15, 5.4), Mm(0.2), 1, "A");
        b.CreateTrack(P(15, 5.4), P(15, 5), Mm(0.2), 1, "A");
        var length = new BoardLengths(b).Net("A");
        Assert.True(length.IsJoined);
        Assert.Equal(10, length.Length.ToMm(), 3);
    }

    [Fact]
    public void A_track_that_reaches_a_pad_by_a_via_in_it_is_measured_to_the_vias_centre()
    {
        var b = new TestBoard(40, 40);
        b.AddPad("A", 5, 5);
        b.AddPad("A", 15, 5);
        // The vias are off the pads' centres, and the track is 9.8 mm long from one to the other.
        b.CreateVia(P(5.1, 5), Mm(0.5), Mm(0.25), 1, 2, "A");
        b.CreateVia(P(14.9, 5), Mm(0.5), Mm(0.25), 1, 2, "A");
        b.CreateTrack(P(5.1, 5), P(14.9, 5), Mm(0.2), 2, "A");
        Assert.Equal(9.8, new BoardLengths(b).Net("A").Length.ToMm(), 3);
    }

    [Fact]
    public void A_way_goes_through_a_resistor_and_vias_and_dead_ends_are_told_apart()
    {
        var b = new TestBoard(60, 40);
        b.StackupList.AddRange([
            new PcbStackLayerInfo("L1", PcbStackMaterialKind.Copper, Mm(0.035)) { Layer = 1 },
            new PcbStackLayerInfo("FR4", PcbStackMaterialKind.Dielectric, Mm(1.5)) { DielectricConstant = 4 },
            new PcbStackLayerInfo("L2", PcbStackMaterialKind.Copper, Mm(0.035)) { Layer = 2 }]);
        var from = b.AddPad(b.AddPart("U1", 5, 5), "A", 0, 0);
        var to = b.AddPad(b.AddPart("U2", 40, 5), "B", 0, 0);
        var r = b.AddPart("R1", 20, 5);
        b.AddPad(r, "A", -0.5, 0, 0.6, 0.6); b.AddPad(r, "B", 0.5, 0, 0.6, 0.6);
        b.CreateTrack(P(5, 5), P(19.5, 5), Mm(0.2), 1, "A");
        b.CreateTrack(P(10, 5), P(10, 8), Mm(0.2), 1, "A");             // a dead end, 3 mm long
        b.CreateTrack(P(20.5, 5), P(25, 5), Mm(0.2), 1, "B");
        b.CreateVia(P(25, 5), Mm(0.5), Mm(0.25), 1, 2, "B");
        b.CreateTrack(P(25, 5), P(35, 5), Mm(0.2), 2, "B");
        b.CreateVia(P(35, 5), Mm(0.5), Mm(0.25), 1, 2, "B");
        b.CreateTrack(P(35, 5), P(40, 5), Mm(0.2), 1, "B");
        var lengths = new BoardLengths(b);
        var way = lengths.Between(from, to)!;
        Assert.Equal((34.0, 2), (Math.Round(way.Length.ToMm(), 3), way.Vias));
        Assert.Equal(["A", "B"], way.Nets);
        Assert.Equal("R1", Assert.Single(way.Through).Designator);
        // Two barrels of 1.535 mm in a dielectric of 4: 6.67 ps/mm.
        Assert.Equal(2 * 1.535 * 2 / 0.299792458, way.ViaDelay, 2);
        Assert.Equal(way.ViaDelay, lengths.Net("B").ViaDelay, 6);
        Assert.Equal(way.Delay + way.ViaDelay, way.PhysicalDelay, 6);
        Assert.Equal((17.5, 3.0), (Math.Round(lengths.Net("A").Length.ToMm(), 3), Math.Round(lengths.Net("A").DeadEnds.ToMm(), 3)));
        Assert.Equal(Coord.Zero, lengths.Net("B").DeadEnds);
        Assert.Null(lengths.Between(from, to, maxParts: 0));
    }

    [Fact]
    public void Delay_comes_from_the_profile_the_nets_rule_names_and_otherwise_from_the_stackup()
    {
        var b = new TestBoard(60, 40);
        Straight(b, "A", 5, 20);
        Straight(b, "B", 10, 20);
        b.ClassList.Add(new PcbClass(PcbClassKind.Net, "FAST", ["A"]));
        b.Profiles.Add(new PcbImpedanceProfile("50R", 50, false) { ByLayer = new Dictionary<int, PcbImpedanceTrack> { [1] = new(Mm(0.2)) { Delay = 6 } } });
        b.Rules.Insert(0, Rule(new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.2), Mm(0.2), Mm(0.2))) { Profile = "50R" }, new PcbRuleScope.Test(PcbScopeTest.NetClass, "FAST")));
        b.StackupList.AddRange([
            new PcbStackLayerInfo("L1", PcbStackMaterialKind.Copper, Mm(0.035)) { Layer = 1 },
            new PcbStackLayerInfo("FR4", PcbStackMaterialKind.Dielectric, Mm(0.1)) { DielectricConstant = 4 },
            new PcbStackLayerInfo("L2", PcbStackMaterialKind.Copper, Mm(0.035)) { Layer = 2 }]);
        var lengths = new BoardLengths(b);
        Assert.Equal(120, lengths.Net("A").Delay, 3);
        Assert.False(lengths.Net("A").IsDelayEstimated);
        var estimated = lengths.Net("B");
        Assert.True(estimated.IsDelayEstimated);
        // A microstrip in FR4 of 4.0: between air's 3.34 ps/mm and the dielectric's 6.67.
        Assert.InRange(estimated.Delay / 20, 5.5, 6.2);
    }

    [Fact]
    public void Nets_to_match_are_held_against_the_longest_and_unjoined_ones_left_out()
    {
        var b = new TestBoard(60, 60);
        Straight(b, "A", 5, 20);
        Straight(b, "B", 10, 19.95);
        Straight(b, "C", 15, 18);
        Straight(b, "OTHER", 20, 5);
        Straight(b, "D", 25, 12);
        b.AddPad("D", 50, 50);
        b.ClassList.Add(new PcbClass(PcbClassKind.Net, "BUS", ["A", "B", "C", "D"]));
        b.Rules.Add(Rule(new PcbRuleConstraint.MatchedLength(Mm(0.1)), new PcbRuleScope.Test(PcbScopeTest.NetClass, "BUS")));
        b.Rules.Add(Rule(new PcbRuleConstraint.Length(Mm(10), Mm(19.97))));
        var findings = new BoardLengths(b).Check();
        var unmatched = Assert.Single(findings, f => f.Kind == LengthFindingKind.Unmatched);
        Assert.Equal(["C", "A"], unmatched.Subjects);
        Assert.Equal(2, unmatched.Actual, 3);
        Assert.Equal("OTHER", Assert.Single(findings, f => f.Kind == LengthFindingKind.TooShort).Subjects[0]);
        Assert.Equal("A", Assert.Single(findings, f => f.Kind == LengthFindingKind.TooLong).Subjects[0]);
        Assert.Equal(3, findings.Count);
    }

    [Fact]
    public void A_pair_is_measured_where_it_runs_together_and_where_it_does_not()
    {
        var b = new TestBoard(60, 40);
        b.AddPad("P", 5, 10, 0.3, 0.3); b.AddPad("N", 5, 9.65, 0.3, 0.3);
        b.AddPad("P", 25, 10, 0.3, 0.3); b.AddPad("N", 25, 9.65, 0.3, 0.3);
        b.PairList.Add(new Pair("X", "P", "N"));
        b.CreateTrack(P(5, 10), P(25, 10), Mm(0.2), 1, "P");
        // The negative net goes off by 3 mm for 5 mm.
        b.CreateTrack(P(5, 9.65), P(12, 9.65), Mm(0.2), 1, "N");
        b.CreateTrack(P(12, 9.65), P(12, 6.65), Mm(0.2), 1, "N");
        b.CreateTrack(P(12, 6.65), P(17, 6.65), Mm(0.2), 1, "N");
        b.CreateTrack(P(17, 6.65), P(17, 9.65), Mm(0.2), 1, "N");
        b.CreateTrack(P(17, 9.65), P(25, 9.65), Mm(0.2), 1, "N");
        b.Rules.Add(Rule(new PcbRuleConstraint.PairGap(new PcbValueRange(Mm(0.15), Mm(0.15), Mm(0.15))) { MaxUncoupledLength = Mm(8) }));
        b.Rules.Add(Rule(new PcbRuleConstraint.MatchedLength(Mm(1)) { WithinPairs = true, BetweenNets = false }));
        var lengths = new BoardLengths(b);
        var pair = lengths.Pair(b.PairList[0]);
        Assert.Equal(15, pair.CoupledLength.ToMm(), 1);
        Assert.Equal(11, pair.UncoupledLength.ToMm(), 1);
        Assert.Equal(0.15, pair.LeastGap!.Value.ToMm(), 3);
        var findings = lengths.Check();
        Assert.Equal([LengthFindingKind.UnmatchedInPair, LengthFindingKind.Uncoupled], findings.Select(f => f.Kind));
        Assert.Equal(6, findings[0].Actual, 3);
    }
}
