using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class RoutingCostTests
{
    private static TestBoard Two()
    {
        var b = new TestBoard(40, 30);
        b.AddPad("A", 5, 10);
        b.AddPad("A", 35, 10);
        return b;
    }

    // How much of a net's track is in a box, in millimetres.
    private static double Within(RoutingResult r, string net, double x0, double y0, double x1, double y1) => r.Tracks.Where(t => t.NetName == net).Sum(t =>
        Enumerable.Range(0, 200).Count(i =>
        {
            double x = t.Start.X.ToMm() + (t.End.X - t.Start.X).ToMm() * (i + 0.5) / 200, y = t.Start.Y.ToMm() + (t.End.Y - t.Start.Y).ToMm() * (i + 0.5) / 200;
            return x > x0 && x < x1 && y > y0 && y < y1;
        }) / 200.0 * Math.Sqrt(Math.Pow((t.End.X - t.Start.X).ToMm(), 2) + Math.Pow((t.End.Y - t.Start.Y).ToMm(), 2)));

    [Theory]
    [InlineData(5.0, true)]
    [InlineData(1.2, false)]
    [InlineData(double.PositiveInfinity, true)]
    public void A_dear_area_is_gone_round_when_the_way_round_is_cheaper(double cost, bool round)
    {
        var b = Two();
        var area = new RoutingArea([P(15, 5), P(25, 5), P(25, 16), P(15, 16)], cost);
        var result = new Autorouter(b, new RoutingOptions { Areas = [area] }).Route();
        Assert.True(result.IsComplete);
        Assert.Equal(round, Within(result, "A", 15.2, 5.2, 24.8, 15.8) < 0.5);
        // It is for other nets, or on another layer: then it is of no account.
        foreach (var other in new[] { area with { AppliesTo = n => n != "A" }, area with { Layers = [2] } })
            Assert.InRange(Within(new Autorouter(b, new RoutingOptions { Areas = [other] }).Route(), "A", 15, 5, 25, 16), 9.9, 10.1);
    }

    [Fact]
    public void A_net_can_have_layers_of_its_own_and_go_first()
    {
        var b = Two();
        b.AddPad("B", 20, 3, 1, 1, All, 0.5);
        b.AddPad("B", 20, 25, 1, 1, All, 0.5);
        // They cross: whoever goes first keeps the straight way on the top, unless told to use the bottom.
        var bottom = new Autorouter(b, new RoutingOptions { ForNet = n => n == "B" ? new NetRouting { Layers = [2] } : null }).Route();
        Assert.True(bottom.IsComplete);
        Assert.All(bottom.Tracks, t => Assert.Equal(t.NetName == "B" ? 2 : 1, t.Layer));
        Assert.Empty(bottom.Vias);
    }

    // Pads on the top, and a layer within the board to run on.
    [Theory]
    [InlineData(ViaInPad.Never)]
    [InlineData(ViaInPad.LastResort)]
    [InlineData(ViaInPad.Freely)]
    public void A_net_on_an_inner_layer_is_led_down_from_its_pads(ViaInPad vias)
    {
        var b = new TestBoard(40, 30, 4);
        for (var i = 0; i < 4; i++)
        {
            b.AddPad($"D{i}", 5, 10 + i, 0.5, 0.5);
            b.AddPad($"D{i}", 35, 10 + i, 0.5, 0.5);
        }
        var r = new Autorouter(b, new RoutingOptions { Layers = [3], ViaInPad = vias }).Route();
        Assert.Empty(r.Failures);
        r.Apply(b);
        Assert.Empty(ClearanceCheck.Run(b));
        Assert.All(BoardConnectivity.Find(b), n => Assert.Single(n.Value));
        Assert.Equal(8, r.Vias.Count);
        Assert.All(r.Tracks, t => Assert.Contains(t.Layer, (int[])[1, 3]));
        double On(int layer) => r.Tracks.Where(t => t.Layer == layer).Sum(t => NetGraph.Length(Pt.Of(t.Start), Pt.Of(t.End)) / LayoutBoard.Millimetre);
        Assert.InRange(On(1), 0, 8 * 1.5);
        Assert.InRange(On(3), 100, 130);
    }

    [Fact]
    public void A_bus_and_a_pair_go_down_to_the_layer_they_are_to_be_on()
    {
        var b = new TestBoard(40, 30, 4);
        foreach (var (net, y) in new[] { ("D0", 10.0), ("D1", 11), ("D2", 12), ("P", 20), ("N", 20.5) })
        {
            b.AddPad(net, 5, y, 0.5, 0.25);
            b.AddPad(net, 35, y, 0.5, 0.25);
        }
        b.PairList.Add(new Pair("X", "P", "N"));
        b.Rules.Add(new PcbDesignRule("Pairs", new PcbRuleConstraint.PairGap(new PcbValueRange(Mm(0.15), Mm(0.2), Mm(0.3))), new PcbRuleScope.All()));
        var r = new Autorouter(b, new RoutingOptions { Buses = [new RoutingBus(["D0", "D1", "D2"]) { Layers = [2] }], ForNet = n => n is "P" or "N" ? new NetRouting { Layers = [3] } : null }).Route();
        Assert.Empty(r.Failures);
        r.Apply(b);
        Assert.Empty(ClearanceCheck.Run(b));
        Assert.All(r.Tracks.Where(t => NetGraph.Length(Pt.Of(t.Start), Pt.Of(t.End)) > 5 * LayoutBoard.Millimetre), t => Assert.Equal(t.NetName[0] == 'D' ? 2 : 3, t.Layer));
    }

    // Rules that allow the inner layer only: no track may leave the pads, and that is what is to be told.
    [Fact]
    public void Pads_on_a_layer_their_net_may_not_use_are_told_of()
    {
        var b = new TestBoard(40, 30, 4);
        b.AddPad("A", 5, 10);
        b.AddPad("A", 35, 10);
        b.AddPad("B", 5, 20);
        b.AddPad("B", 35, 20);
        b.Rules.Add(new PcbDesignRule("Inner", new PcbRuleConstraint.RoutingLayers([3]), new PcbRuleScope.Test(PcbScopeTest.Net, "A")));
        var r = new Autorouter(b, new RoutingOptions()).Route();
        var failure = Assert.Single(r.Failures);
        Assert.Equal("A", failure.NetName);
        Assert.Contains("It is on L1, where the net may have no track, and no via leads from it to L3", failure.Reason);
        Assert.Empty(failure.Blockers);
        // With vias there already it is routed.
        foreach (var x in new[] { 5, 35 }) b.CreateVia(P(x, 10), Mm(0.5), Mm(0.25), 1, 4, "A");
        Assert.Empty(new Autorouter(b, new RoutingOptions()).Route().Failures);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Between_the_pads_of_a_part_a_fast_signal_goes_through_is_no_way_for_others(bool fast)
    {
        var b = new TestBoard(40, 30, 1);
        var r = b.AddPart("R1", 20, 10);
        b.AddPad(r, "CLK_IN", 0, -1.2);
        b.AddPad(r, "CLK", 0, 1.2);
        b.AddPad("CLK_IN", 20, 5);
        b.AddPad("CLK", 20, 15);
        b.AddPad("A", 5, 10);
        b.AddPad("A", 35, 10);
        if (fast) b.Rules.Insert(0, new PcbDesignRule("50R", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.2), Mm(0.2), Mm(0.2))) { Impedance = 50 }, new PcbRuleScope.Test(PcbScopeTest.Net, "CLK")));
        Assert.Equal(fast, new BoardRules(b).IsFast("CLK_IN"));
        var result = new Autorouter(b).Route();
        // On one layer there is no other way past the clock but round its far ends: only for a fast one is that worth it.
        Assert.Equal(!fast, Within(result, "A", 19, 9.4, 21, 10.6) > 1);
        Assert.True(result.IsComplete);
    }

    [Fact]
    public void What_leads_to_a_controlled_net_through_a_series_part_is_fast_too()
    {
        var b = new TestBoard(40, 30);
        var (r1, r2) = (b.AddPart("R1", 10, 10), b.AddPart("R2", 20, 10));
        b.AddPad(r1, "CLK_IN", -1, 0);
        b.AddPad(r1, "CLK", 1, 0);
        b.AddPad(r2, "CLK", -1, 0);
        b.AddPad(r2, "GND", 1, 0);
        b.AddPad("CLK_IN", 3, 10);
        b.AddPad("CLK", 30, 10);
        b.AddPad("OTHER", 3, 20);
        b.AddPad("OTHER", 30, 20);
        foreach (var x in new[] { 5, 15, 25 }) b.AddPad("GND", x, 25);
        Assert.False(new BoardRules(b).IsFast("CLK"));
        b.Rules.Insert(0, new PcbDesignRule("50R", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.2), Mm(0.2), Mm(0.2))) { Impedance = 50 }, new PcbRuleScope.Test(PcbScopeTest.Net, "CLK")));
        var rules = new BoardRules(b);
        Assert.Equal([true, true, false, false], new[] { "CLK", "CLK_IN", "GND", "OTHER" }.Select(rules.IsFast));
        Assert.Equal(NetRole.Signal, rules.RoleOf("CLK_IN"));
    }

    [Theory]
    [InlineData(3.0, true)]
    [InlineData(1.0, false)]
    public void Fast_nets_go_farther_to_stay_on_their_layer(double cost, bool stays)
    {
        // A wall on the top that a pair of vias would get past: 4 mm of track's worth, against some 7 mm more to go round it.
        var b = Two();
        b.CreateKeepout([P(19, 0), P(21, 0), P(21, 18), P(19, 18)], [1]);
        b.Rules.Insert(0, new PcbDesignRule("50R", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.2), Mm(0.2), Mm(0.2))) { Impedance = 50 }, new PcbRuleScope.Test(PcbScopeTest.Net, "A")));
        foreach (var bands in new[] { true, false })
        {
            var r = new Autorouter(b, new RoutingOptions { FastViaCost = cost, Bands = bands }).Route();
            Assert.True(r.IsComplete);
            Assert.Equal(stays ? 0 : 2, r.Vias.Count);
        }
    }

    [Fact]
    public void Controlled_tracks_keep_over_their_reference()
    {
        var b = Two();
        b.Rules.Insert(0, new PcbDesignRule("50R", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.2), Mm(0.2), Mm(0.2))) { Impedance = 50 }, new PcbRuleScope.Test(PcbScopeTest.Net, "A")));
        // Ground beneath, with a slot across the straight way that ends short of the top.
        b.AddZone("GND", 2, [(1, 1), (18, 1), (18, 13), (22, 13), (22, 1), (39, 1), (39, 29), (1, 29)]);
        for (var i = 0; i < 3; i++) b.AddPad("GND", 3 + i * 3, 27, 1, 1, All, 0.5);
        var over = new Autorouter(b, new RoutingOptions { Nets = ["A"], ReferenceGapCost = 1 }).Route();
        Assert.True(Within(over, "A", 18, 1, 22, 12.9) > 3.9);
        var round = new Autorouter(b, new RoutingOptions { Nets = ["A"] }).Route();
        Assert.True(round.IsComplete);
        Assert.True(Within(round, "A", 18.2, 1, 21.8, 12.8) < 0.3);
    }

    [Fact]
    public void A_ball_grid_is_led_out_and_can_be_routed()
    {
        var b = new TestBoard(40, 40, 4);
        b.AddZone("GND", 2, Box(1, 1, 39, 39));
        b.Poured.Clear();        // it is still to be poured
        b.Rules.RemoveAll(r => r.Name is "Vias" or "Clearance");
        b.Rules.Add(new PcbDesignRule("Vias", new PcbRuleConstraint.ViaSize(new PcbValueRange(Mm(0.4), Mm(0.4), Mm(1)), new PcbValueRange(Mm(0.2), Mm(0.2), Mm(0.5))), new PcbRuleScope.All()));
        b.Rules.Add(new PcbDesignRule("Clearance", new PcbRuleConstraint.Clearance(Mm(0.1)), new PcbRuleScope.All()));
        var u = b.AddPart("U1", 20, 20);
        for (var x = 0; x < 8; x++)
            for (var y = 0; y < 8; y++)
            {
                var inner = x is 3 or 4 && y is 3 or 4;
                var net = inner ? "GND" : $"N{x}{y}";
                b.AddPad(u, net, (x - 3.5) * 0.8, (y - 3.5) * 0.8, 0.36, 0.36);
                if (!inner) b.AddPad(net, x < 4 ? 2 + y % 2 * 1.5 : 38 - y % 2 * 1.5, 4 + (x < 4 ? x : 7 - x) * 8 + y, 0.5, 0.5);
            }
        var fan = FanOut.Plan(b, u);
        Assert.Empty(fan.Refused);
        // The third row in and the fourth: 4 × 4 pads.
        Assert.Equal((16, 4), (fan.Vias.Count, fan.Vias.Count(v => v.NetName == "GND")));
        fan.Apply(b);
        Assert.Empty(ClearanceCheck.Run(b));
        Assert.Empty(FanOut.Plan(b, u).Vias);
        var result = new Autorouter(b, new RoutingOptions()).Route();
        Assert.Empty(result.Failures);
        result.Apply(b);
        Assert.Empty(ClearanceCheck.Run(b));
    }
}
