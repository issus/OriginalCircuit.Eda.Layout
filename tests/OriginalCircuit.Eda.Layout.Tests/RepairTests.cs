using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class RepairTests
{
    private static IPcbTrack Track(TestBoard b, string? net, double x1, double y1, double x2, double y2) => b.CreateTrack(P(x1, y1), P(x2, y2), Mm(0.2), 1, net);

    [Fact]
    public void Only_what_clashes_goes_and_what_that_leaves_hanging_back_to_the_junction()
    {
        var b = new TestBoard(40, 40);
        b.AddPad("A", 5, 5); b.AddPad("A", 25, 5); b.AddPad("A", 15, 15);
        var kept = new[] { Track(b, "A", 5, 5, 15, 5), Track(b, "A", 15, 5, 15, 15) };
        var hanging = Track(b, "A", 15, 5, 20, 5);
        var clashing = Track(b, "A", 20, 5, 25, 5);
        b.AddPad("B", 22, 5);
        var plan = RoutingRepair.Plan(b);
        var clash = Assert.Single(plan.Clashes);
        Assert.Same(clashing, clash.Remove);
        Assert.Equal(Coord.Zero, clash.Gap);
        Assert.Equal(["A"], plan.Nets);
        Assert.Equal(4, b.TrackList.Count);   // nothing has gone yet
        plan.Apply();
        Assert.Equal(kept, b.TrackList);
        Assert.DoesNotContain(hanging, b.TrackList);
        Assert.Empty(ClearanceCheck.Run(b));
    }

    // A net along y = 5 from pad to pad with a corner, and a via of another net set into it.
    private static TestBoard WithViaInTheWay(double width = 0.2)
    {
        var b = new TestBoard(40, 12);
        b.AddPad("A", 2, 5);
        b.AddPad("A", 36, 9);
        b.CreateTrack(P(2, 5), P(32, 5), Mm(width), 1, "A");
        b.CreateTrack(P(32, 5), P(36, 9), Mm(width), 1, "A");
        b.AddPad("G", 15, 1);
        b.CreateVia(P(15, 5.1), Mm(0.5), Mm(0.25), 1, 2, "G");
        return b;
    }

    private static double Length(IPcbTrack t) => Math.Sqrt(Math.Pow((t.End.X - t.Start.X).ToMm(), 2) + Math.Pow((t.End.Y - t.Start.Y).ToMm(), 2));

    [Fact]
    public void A_track_is_led_round_a_via_and_the_rest_of_it_left()
    {
        var b = WithViaInTheWay(0.3);
        var far = b.TrackList[1];

        var plan = RoutingRepair.Plan(b, new RepairOptions { Local = true });
        plan.Apply();
        var net = Assert.Single(plan.Mend());

        Assert.Equal(("A", null, 0), (net.Net, net.Reason, net.Vias));
        Assert.InRange(net.Longer.ToMm(), 0.01, 0.6);
        Assert.Contains(far, b.TrackList);
        Assert.All(b.TrackList, t => Assert.Equal((1, Mm(0.3)), (t.Layer, t.Width)));
        Assert.Contains(b.TrackList, t => t.Start == P(2, 5) && t.End.Y == Mm(5) && t.End.X.ToMm() > 12.5);
        Assert.Single(b.ViaList);
        Assert.Empty(RoutingRepair.Plan(b).Clashes);
        Assert.Empty(RoutingRepair.FindDeadEnds(b, ["A"]));
        Assert.Empty(new Autorouter(b, new RoutingOptions { Nets = ["A"] }).Route().Tracks);      // all is joined
    }

    [Fact]
    public void A_branch_beside_the_place_stays_joined()
    {
        var b = WithViaInTheWay();
        b.AddPad("A", 14, 9);
        var branch = b.CreateTrack(P(14, 5), P(14, 9), Mm(0.2), 1, "A");

        var plan = RoutingRepair.Plan(b, new RepairOptions { Local = true });
        plan.Apply();

        Assert.Null(Assert.Single(plan.Mend()).Reason);
        Assert.Contains(branch, b.TrackList);
        Assert.Contains(b.TrackList, t => t.Start == P(2, 5) && t.End.X.ToMm() > 13.99);
        Assert.Empty(RoutingRepair.Plan(b).Clashes);
        Assert.Empty(new Autorouter(b, new RoutingOptions { Nets = ["A"] }).Route().Tracks);
    }

    [Theory]
    [InlineData(1, 2)]      // walled in on its own layer: over the other one
    [InlineData(2, null)]   // on both: it has to be routed otherwise
    public void Where_there_is_no_way_round_on_its_layer_a_track_takes_another_or_is_taken_up(int walls, int? vias)
    {
        var b = WithViaInTheWay();
        for (var layer = 1; layer <= walls; layer++) b.AddPad("G", 15, 6, 0.6, 11.4, layer);

        var plan = RoutingRepair.Plan(b, new RepairOptions { Local = true });
        plan.Apply();
        var net = Assert.Single(plan.Mend());

        if (vias is null)
        {
            Assert.Equal("there is no way round", net.Reason);
            Assert.Empty(b.TrackList);
        }
        else
        {
            Assert.Null(net.Reason);
            Assert.Equal(vias, net.Vias);
            Assert.Contains(b.TrackList, t => t.Layer == 2 && Length(t) < 6);
            Assert.Empty(RoutingRepair.Plan(b).Clashes);
        }
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(", \"local\": false", false)]
    public void The_repair_edit_leaves_what_it_can_unless_told_to_route_afresh(string how, bool stays)
    {
        var b = WithViaInTheWay();
        var far = b.TrackList[1];

        var run = BoardEdits.Parse($$"""[{ "do": "repair", "nets": "A"{{how}} }]""").Run(b);

        Assert.Equal(stays, b.TrackList.Contains(far));
        Assert.StartsWith(stays ? "led A round what was in the way" : "took up 2 tracks and 0 vias of A", run.Edits[0].Message);
        Assert.Equal(0, run.Change!.After.Count(ProblemKind.Short) + run.Change.After.Count(ProblemKind.Clearance));
        Assert.DoesNotContain(run.Change.After.Problems, p => p.Kind == ProblemKind.Unrouted && p.Subject == "A");
    }

    [Fact]
    public void A_track_too_near_by_a_rounding_stays_and_the_gap_is_told_exactly()
    {
        var b = new TestBoard(40, 12);
        foreach (var (net, y) in new[] { ("A", 5.0), ("B", 5.349993) })
        {
            b.AddPad(net, 2, y, 0.2, 0.2);
            b.AddPad(net, 36, y, 0.2, 0.2);
            b.CreateTrack(P(2, y), P(36, y), Mm(0.2), 1, net);
        }

        var run = BoardEdits.Parse("""[{ "do": "repair", "nets": "A" }]""").Run(b);

        Assert.Contains(run.Edits[0].Notes, n => n.Contains(" is 0.14999") && n.Contains("not 0.15; that is rounding, and stays"));
        Assert.Equal("nothing had to give way", run.Edits[0].Message);
        Assert.All(b.TrackList, t => Assert.Equal(Mm(0.2), t.Width));
    }

    [Fact]
    public void A_track_that_ends_beside_a_vias_centre_is_led_on_to_it_once()
    {
        var b = new TestBoard(40, 40);
        b.CreateVia(P(10, 10), Mm(0.6), Mm(0.3), 1, 2, "A");
        var beside = Track(b, "A", 5, 10, 9.9, 10);
        Track(b, "A", 10, 10, 15, 10);                          // ends at the centre
        Track(b, "A", 5, 11, 9.5, 11);                          // ends beside the via
        Track(b, "B", 10.05, 5, 10.05, 9);                      // another net's
        Assert.Empty(RoutingRepair.EndAtCentres(b, t => t.NetName == "B"));
        Assert.Equal(1, BoardReport.Of(b).Count(ProblemKind.OffCentre));
        var added = Assert.Single(RoutingRepair.EndAtCentres(b));
        Assert.Equal((beside.End, P(10, 10), beside.Width, "A"), (added.Start, added.End, added.Width, added.NetName));
        Assert.Empty(RoutingRepair.EndAtCentres(b));
        Assert.Equal(5, b.TrackList.Count);
        Track(b, "A", 10.1, 10.1, 10, 10);                      // begins beside it, and goes there
        Assert.Equal(0, BoardReport.Of(b).Count(ProblemKind.OffCentre));
    }

    [Fact]
    public void A_track_that_joins_two_others_near_its_start_is_cut_back_and_not_taken()
    {
        var b = new TestBoard(40, 40);
        b.AddPad("A", 5, 10, 0.4, 0.4); b.AddPad("A", 15, 5, 0.4, 0.4);
        b.CreateTrack(P(5, 10), P(10, 10), Mm(0.15), 1, "A");
        Track(b, "A", 15, 5, 10.19, 10);
        Track(b, "A", 10, 10, 12, 10);
        Assert.Single(RoutingRepair.TakeDeadEnds(b).Taken);
        Assert.Single(BoardConnectivity.Find(b)["A"]);
        Assert.Empty(RoutingRepair.FindDeadEnds(b));
        Assert.Equal(P(10.19, 10), b.TrackList[^1].End);
    }

    [Fact]
    public void What_leads_nowhere_goes_and_what_is_of_use_part_of_the_way_is_cut_back()
    {
        var b = new TestBoard(40, 40);
        b.AddPad("A", 5, 10); b.AddPad("A", 15, 5);
        Track(b, "A", 5, 10, 20, 10);                           // of use as far as the next one's end
        var joins = Track(b, "A", 15, 5, 15, 10.05);
        Track(b, "A", 20, 10, 20, 12);                          // on from there to nothing
        b.CreateVia(P(20, 12), Mm(0.6), Mm(0.3), 1, 2, "A");
        b.CreateTrack(P(20, 12), P(25, 12), Mm(0.2), 2, "A");
        Track(b, "A", 15, 5, 25, 5);                            // from a pad to nothing
        var mine = Track(b, "B", 5, 20, 10, 20);
        var (taken, added) = RoutingRepair.TakeDeadEnds(b, o => o != mine);
        Assert.Equal(5, taken.Count);
        var cut = Assert.Single(added);
        Assert.Equal((P(5, 10), P(15, 10), Mm(0.2), 1, "A"), (cut.Start, cut.End, cut.Width, cut.Layer, cut.NetName));
        Assert.Equal(new object[] { joins, mine, cut }.ToHashSet(), b.TrackList.ToHashSet<object>());
        Assert.Empty(b.ViaList);
        Assert.Single(BoardConnectivity.Find(b)["A"]);
        Assert.Equal([mine], RoutingRepair.FindDeadEnds(b));
        Assert.Empty(RoutingRepair.TakeDeadEnds(b, o => o != mine).Taken);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void A_pair_goes_whole_or_as_two_nets(bool whole, int left)
    {
        var b = new TestBoard(40, 40);
        foreach (var (net, y) in new[] { ("D_P", 10.0), ("D_N", 11.5) })
        {
            b.AddPad(net, 5, y); b.AddPad(net, 25, y);
            Track(b, net, 5, y, 25, y);
        }
        b.PairList.Add(new Pair("D", "D_P", "D_N"));
        b.AddPad("X", 15, 9.4);
        var plan = RoutingRepair.Plan(b, new RepairOptions { KeepPairsWhole = whole });
        Assert.Equal("D", Assert.Single(plan.Clashes).Pair);
        Assert.Equal(whole ? ["D"] : Array.Empty<string>(), plan.Pairs);
        plan.Apply();
        Assert.Equal(left, b.TrackList.Count);
    }

    [Fact]
    public void Of_two_tracks_the_one_in_more_clashes_goes_unless_it_is_to_stay()
    {
        TestBoard Board()
        {
            var b = new TestBoard(40, 40);
            b.AddPad("A", 5, 10); b.AddPad("A", 25, 10);
            Track(b, "A", 5, 10, 25, 10);
            foreach (var (net, x) in new[] { ("B", 10.0), ("C", 15.0) })
            {
                b.AddPad(net, x, 5); b.AddPad(net, x, 15);
                Track(b, net, x, 5, x, 15);
            }
            return b;
        }
        var b = Board();
        Assert.Equal(["A"], RoutingRepair.Plan(b).Nets);
        var kept = b.TrackList[0];
        Assert.Equal(["B", "C"], RoutingRepair.Plan(b, new RepairOptions { Keep = o => ReferenceEquals(o, kept) }).Nets);
    }

    [Fact]
    public void Copper_that_lost_its_net_gets_it_back_from_the_pads_it_joins()
    {
        var b = new TestBoard(40, 40);
        b.AddPad("A", 5, 5); b.AddPad("A", 15, 15);
        Track(b, null, 5, 5, 15, 5); Track(b, null, 15, 5, 15, 15);
        b.AddPad("B", 25, 5); b.AddPad("C", 35, 5);
        Track(b, null, 25, 5, 35, 5);   // joins two nets: whose it was, nobody can tell
        var plan = RoutingRepair.Plan(b, new RepairOptions { Keep = _ => true });
        Assert.Equal(["A", "A"], plan.Restore.Select(r => r.Net));
        plan.Apply();
        Assert.Equal(["A", "A", null], b.TrackList.Select(t => t.NetName));
    }

    [Fact]
    public void Dead_ends_and_vias_that_join_nothing_are_found_with_poured_copper_as_something_to_touch()
    {
        var b = new TestBoard(40, 40);
        b.AddPad("A", 5, 5);
        var stub = Track(b, "A", 5, 5, 10, 5);
        var lone = b.CreateVia(P(10, 5), Mm(0.5), Mm(0.25), 1, 2, "A");
        b.AddPad("G", 5, 20);
        Track(b, "G", 5, 20, 10, 20);
        b.CreateVia(P(10, 20), Mm(0.5), Mm(0.25), 1, 2, "G");
        b.Poured.Add(new PcbCopperShape(new object(), PcbScopeTest.Zone, 2, "G") { Areas = [new PcbCopperArea([P(8, 18), P(30, 18), P(30, 30), P(8, 30)], [])] });
        Assert.Equal(new object[] { stub, lone }.ToHashSet(), RoutingRepair.FindDeadEnds(b).ToHashSet());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 4)]
    public void A_dead_end_is_found_though_its_last_piece_is_shorter_than_it_is_wide(bool isJoined, int left)
    {
        var b = new TestBoard(40, 40);
        b.AddPad("A", 5, 10, 0.4, 0.4);
        Track(b, "A", 5, 10, 8, 10);
        Track(b, "A", 8, 10, 8.07, 10.07);
        Track(b, "A", 8.07, 10.07, 8.12, 10.07);
        if (isJoined)
        {
            b.AddPad("A", 12, 10.07, 0.4, 0.4);
            Track(b, "A", 8.12, 10.07, 12, 10.07);
        }

        Assert.Equal(isJoined ? 0 : 3, RoutingRepair.FindDeadEnds(b).Count);
        RoutingRepair.TakeDeadEnds(b);
        Assert.Equal(left, b.TrackList.Count);
    }

    [Fact]
    public void A_speck_in_the_round_end_of_a_track_is_no_dead_end()
    {
        var b = new TestBoard(40, 40);
        b.AddPad("A", 5, 10, 0.4, 0.4); b.AddPad("A", 12, 10, 0.4, 0.4);
        Track(b, "A", 5, 10, 8, 10);
        Track(b, "A", 8, 10, 12, 10);
        Track(b, "A", 8, 10, 8.03, 10.05);
        Assert.Empty(RoutingRepair.FindDeadEnds(b));
        Assert.Empty(RoutingRepair.TakeDeadEnds(b).Taken);
    }

    [Fact]
    public void A_probe_tells_what_new_copper_would_be_too_near()
    {
        var b = new TestBoard(40, 40);
        var pad = b.AddPad("A", 10, 10);
        var track = Track(b, "B", 10, 12, 20, 12);
        var probe = new ClearanceProbe(b);
        // 0.2 mm wide, 0.1 mm from the pad (its edge is at y 10.5).
        var hit = Assert.Single(probe.Track(P(5, 10.7), P(15, 10.7), Mm(0.2), 1, "C"));
        Assert.Same(pad, hit.Object);
        Assert.Equal(0.1, hit.Gap.ToMm(), 3);
        Assert.Equal(0.15, hit.Required.ToMm(), 3);
        Assert.Equal("Clearance", hit.Rule);
        Assert.Empty(probe.Track(P(5, 10.7), P(15, 10.7), Mm(0.2), 1, "A"));
        Assert.Empty(probe.Track(P(5, 10.7), P(15, 10.7), Mm(0.2), 2, "C"));
        Assert.Same(track, probe.Via(P(15, 12.2), Mm(0.5), Mm(0.25), "C")[0].Object);
        Assert.Null(Assert.Single(probe.Track(P(5, 0.2), P(15, 0.2), Mm(0.2), 1, "C")).Object);   // the board's edge
        Assert.Empty(new ClearanceProbe(b, o => ReferenceEquals(o, track)).Track(P(5, 12), P(15, 12), Mm(0.2), 1, "C"));
    }

    [Fact]
    public void The_rules_answer_for_a_net_and_a_layer_in_one_place()
    {
        var b = new TestBoard(40, 40);
        foreach (var net in new[] { "D_P", "D_N", "GND", "RF", "IO", "3V3" }) b.AddPad(net, 5, 5 + b.PadList.Count * 3);
        b.PairList.Add(new Pair("D", "D_P", "D_N"));
        PcbRuleScope Net(string n) => new PcbRuleScope.Test(PcbScopeTest.Net, n);
        b.Rules.Insert(0, new PcbDesignRule("Pair", new PcbRuleConstraint.PairGap(new PcbValueRange(Mm(0.1), Mm(0.12), Mm(0.2))) { MaxUncoupledLength = Mm(5) }, new PcbRuleScope.All()));
        b.Rules.Insert(0, new PcbDesignRule("RF", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.3), Mm(0.3), Mm(0.3))) { Impedance = 50 }, Net("RF")));
        b.Rules.Insert(0, new PcbDesignRule("Ground", new PcbRuleConstraint.Supply(0), Net("GND")));
        b.Rules.Insert(0, new PcbDesignRule("3V3", new PcbRuleConstraint.Supply(3.3), Net("3V3")));
        var rules = new BoardRules(b);
        var p = rules.For("D_P", 1);
        Assert.Equal((NetRole.Pair, "D", "D_N"), (p.Role, p.Pair, p.Partner));
        Assert.Equal(0.12, p.PairGap!.Value.Preferred.ToMm(), 3);
        Assert.Equal(5, p.MaxUncoupledLength!.Value.ToMm(), 3);
        var rf = rules.For("RF", 1);
        Assert.Equal((NetRole.Controlled, 50.0), (rf.Role, rf.Impedance));
        Assert.Equal(0.3, rf.Width!.Value.Preferred.ToMm(), 3);
        Assert.Equal(0.15, rf.Clearance.ToMm(), 3);
        Assert.True(rf.MayRoute);
        Assert.Equal([NetRole.Ground, NetRole.Power, NetRole.Signal], new[] { "GND", "3V3", "IO" }.Select(rules.RoleOf));
    }
}
