using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class PlanTests
{
    // Pairs of pads facing each other across the board, in rows.
    private static TestBoard Facing(int nets, double pitch, int layers = 2)
    {
        var b = new TestBoard(40, 10 + nets * pitch, layers);
        for (var i = 0; i < nets; i++)
        {
            b.AddPad($"N{i}", 4, 5 + i * pitch, 0.5, 0.3);
            b.AddPad($"N{i}", 36, 5 + i * pitch, 0.5, 0.3);
        }
        return b;
    }

    [Fact]
    public void Nets_with_room_are_planned_straight_and_nothing_is_tight()
    {
        var b = Facing(6, 2);
        var plan = BoardPlan.Make(b);
        Assert.Equal(6, plan.Ways.Count);
        Assert.Empty(plan.TightSpots);
        Assert.Empty(plan.Cut);
        Assert.Equal(0, plan.Vias);
        Assert.InRange(plan.Length.ToMm(), 6 * 30, 6 * 35);
        Assert.Empty(b.Tracks);
    }

    // Two parts with a bus of eight 50 ohm signals between them, and a wall on the top that all but two of them run into.
    private static TestBoard Bus()
    {
        var b = new TestBoard(40, 20, 4);
        var (u1, u2) = (b.AddPart("U1", 4, 10), b.AddPart("U2", 36, 10));
        foreach (var part in new[] { u1, u2 })
            for (var i = 0; i < 8; i++) b.AddPad(part, $"D{i}", 0, i - 3.5, 0.4, 0.4);
        b.Rules.Insert(0, new PcbDesignRule("50R", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.2), Mm(0.2), Mm(0.2))) { Impedance = 50 }, new PcbRuleScope.All()));
        return b;
    }

    private static double On(RoutingResult r, int layer) => r.Tracks.Where(t => t.Layer == layer).Sum(t => double.Hypot((t.End.X - t.Start.X).ToMm(), (t.End.Y - t.Start.Y).ToMm()));

    [Fact]
    public void Fast_signals_that_belong_together_keep_to_the_layers_planned_for_them()
    {
        var on = Enumerable.Range(0, 8).ToDictionary(i => $"D{i}", _ => (IReadOnlySet<int>)new HashSet<int> { 3 });

        var free = new Autorouter(Bus(), new RoutingOptions { PlanFirst = false }).Route();
        var led = new Autorouter(Bus(), new RoutingOptions { Planned = on }).Route();

        Assert.True(free.IsComplete && led.IsComplete);
        Assert.Equal((8 * 32, 0, 0), (Math.Round(On(free, 1)), Math.Round(On(free, 3)), free.Vias.Count));
        Assert.Equal(16, led.Vias.Count);
        Assert.InRange(On(led, 3), 8 * 28, 8 * 34);
        Assert.InRange(On(led, 1), 0, 8 * 4);
    }

    [Fact]
    public void A_bus_goes_down_as_a_whole_rather_than_the_part_that_has_to()
    {
        var b = Bus();
        b.CreateKeepout([P(19, 0), P(21, 0), P(21, 17), P(19, 17)], [1]);     // on the top there is room for some of them only

        var r = new Autorouter(b).Route();
        r.Apply(b);

        Assert.True(r.IsComplete);
        Assert.Empty(RoutingReview.Of(b).Remarks.Where(m => m.Kind == RoutingFlaw.SpreadGroup).Select(m => m.Message));
    }

    [Fact]
    public void A_slot_too_narrow_for_what_wants_through_is_told_with_how_much_fits()
    {
        var b = Facing(12, 1, layers: 1);
        // A wall across the middle with a slot of 2 mm: at 0.4 mm from track to track not more than five go through.
        double middle = 5 + 5.5, height = 22;
        b.CreateKeepout([P(19, -1), P(21, -1), P(21, middle - 1), P(19, middle - 1)], [1]);
        b.CreateKeepout([P(19, middle + 1), P(21, middle + 1), P(21, height + 1), P(19, height + 1)], [1]);
        var plan = BoardPlan.Make(b);
        var spot = plan.TightSpots[0];
        Assert.InRange(spot.At.X.ToMm(), 17, 23);
        Assert.True(plan.Excess > 4, $"only {plan.Excess} too many");
        Assert.True(spot.Nets.Count >= 8);
    }

    [Fact]
    public void Nets_that_cross_are_planned_on_layers_of_their_own()
    {
        var b = new TestBoard(40, 40, 2);
        for (var i = 0; i < 6; i++)
        {
            b.AddPad($"H{i}", 4, 14 + i * 2, 1, 1);
            b.AddPad($"H{i}", 36, 14 + i * 2, 1, 1);
            b.AddPad($"V{i}", 14 + i * 2, 4, 1, 1);
            b.AddPad($"V{i}", 14 + i * 2, 36, 1, 1);
        }
        var plan = BoardPlan.Make(b);
        Assert.InRange(plan.Vias, 6, 16);        // one lot goes below, and not every one of both
        Assert.Empty(plan.TightSpots);
    }

    [Theory]
    [InlineData("L2-GND", LayerUse.Ground)]
    [InlineData("1 GND", LayerUse.Ground)]
    [InlineData("AGND plane", LayerUse.Ground)]
    [InlineData("L7-PWR", LayerUse.Power)]
    [InlineData("L3-HS", LayerUse.HighSpeed)]
    [InlineData("L5-LS", LayerUse.Signal)]
    [InlineData("L3-GATES", LayerUse.Signal)]
    [InlineData("Mid-Layer 1", LayerUse.Signal)]
    public void Inner_layers_tell_by_their_names_what_they_are_for(string name, LayerUse use)
    {
        var b = new TestBoard(20, 20, 4);
        b.Rename(2, name);
        var uses = LayerUses.Read(b);
        Assert.Equal(use, uses[2]);
        Assert.Equal(LayerUse.Signal, uses[1]);
        Assert.Equal(LayerUse.Power, LayerUses.Read(b, new Dictionary<int, LayerUse> { [2] = LayerUse.Power })[2]);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    [InlineData(8)]
    [InlineData(10)]
    [InlineData(12)]
    [InlineData(14)]
    [InlineData(16)]
    public void Suggested_layers_have_a_ground_beside_every_signal_and_supply(int layers)
    {
        var uses = LayerUses.Suggest(layers);
        Assert.Equal(layers, uses.Count);
        Assert.Contains(LayerUse.Power, uses);
        for (var i = 0; i < layers; i++)
            if (uses[i] is not LayerUse.Ground && !(layers == 4 && i == 3))      // the bottom of four has the supplies beside it
                Assert.True(i > 0 && uses[i - 1] == LayerUse.Ground || i + 1 < layers && uses[i + 1] == LayerUse.Ground, $"layer {i + 1} of {string.Join(' ', uses)}");
    }

    [Fact]
    public void Signals_are_not_routed_on_layers_named_for_ground_or_supplies()
    {
        var b = Facing(4, 2, layers: 4);
        b.Rename(2, "L2-GND");
        b.Rename(3, "L3-PWR");
        // The way across is shut on both outer layers, so that the inner ones would be needed.
        b.CreateKeepout([P(19, -1), P(21, -1), P(21, 30), P(19, 30)], [b.Layers.First(l => l.IsCopper).Id, b.Layers.Last(l => l.IsCopper).Id], blocksVias: false);
        var r = new Autorouter(b, new RoutingOptions { TimeLimit = TimeSpan.FromSeconds(10) }).Route();
        Assert.Equal(4, r.Failures.Count);
        Assert.DoesNotContain(r.Tracks, t => t.Layer is 2 or 3);
        var told = new Autorouter(b, new RoutingOptions { LayerUses = new Dictionary<int, LayerUse> { [3] = LayerUse.Signal }, TimeLimit = TimeSpan.FromSeconds(20) }).Route();
        Assert.Empty(told.Failures);
        Assert.Contains(told.Tracks, t => t.Layer == 3);
    }

    [Fact]
    public void Ball_grids_that_bands_cannot_settle_are_routed_by_agreeing_on_prices()
    {
        const int n = 7;
        var b = new TestBoard(20 + n * 2.6, 6 + n * n / 2 * 0.75, 4);
        var bottom = (6 + n * n / 2 * 0.75) / 2 - n * 0.4;
        for (var i = 0; i < n * n; i++)
        {
            b.AddPad($"B{i}", 8 + i % n * 0.8, bottom + i / n * 0.8, 0.4, 0.4);
            b.AddPad($"B{i}", 12 + n * 2.2 + i % 2 * 2.5, 3 + i / 2 * 0.75, 1.5, 0.4);
        }
        b.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.TrackWidth or PcbRuleConstraint.Clearance);
        b.Rules.Add(new PcbDesignRule("Clearance", new PcbRuleConstraint.Clearance(Mm(0.1)), new PcbRuleScope.All()));
        b.Rules.Add(new PcbDesignRule("Width", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.1), Mm(0.1), Mm(0.2))), new PcbRuleScope.All()));
        var r = new Autorouter(b, new RoutingOptions { DefaultViaDiameter = Mm(0.4), DefaultViaHole = Mm(0.2) }).Route();
        Assert.Empty(r.Failures);
        r.Apply(b);
        Assert.Empty(ClearanceCheck.Run(b));
        Assert.All(BoardConnectivity.Find(b).Values, i => Assert.Single(i));
    }

    [Fact]
    public void Vias_drop_from_the_pads_where_they_are_filled_and_the_result_tells_which()
    {
        // Pads walled in on their layer, on all sides.
        TestBoard Boxed()
        {
            var b = new TestBoard(30, 20, 4);
            foreach (var x in new[] { 6.0, 24 })
            {
                b.AddPad("A", x, 10, 0.6, 0.6);
                foreach (var (dx, dy, w, h) in new[] { (0.0, 0.7, 2.0, 0.4), (0, -0.7, 2, 0.4), (0.7, 0, 0.4, 1), (-0.7, 0, 0.4, 1) }) b.AddPad("", x + dx, 10 + dy, w, h);
            }
            return b;
        }
        var b = Boxed();
        Assert.NotEmpty(new Autorouter(b, new RoutingOptions { ViaInPad = ViaInPad.Never }).Route().Failures);
        foreach (var bands in new[] { true, false })
        {
            var r = new Autorouter(b, new RoutingOptions { ViaInPad = ViaInPad.Freely, Bands = bands }).Route();
            Assert.Empty(r.Failures);
            Assert.Equal(2, r.Vias.Count);
            Assert.All(r.Vias, v => Assert.True(v.TouchesPad));
        }

        var part = b.AddPart("U1", 15, 10);
        var pad = b.AddPad(part, "GND", 0, 0, 0.6, 0.6);
        b.AddPad("GND", 2, 2, 1, 1);
        b.AddPad("GND", 28, 2, 1, 1);
        b.AddZone("GND", 2, Box(0, 0, 30, 20));
        var fan = FanOut.Plan(b, part, new FanOutOptions { ViaInPad = ViaInPad.Freely });
        Assert.Equal((pad.Location, true), (Assert.Single(fan.Vias).Location, fan.Vias[0].TouchesPad));
        Assert.Empty(fan.Tracks);
        Assert.False(Assert.Single(FanOut.Plan(b, part).Vias).TouchesPad);
    }
}
