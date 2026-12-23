using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

/// <summary>Grounds and supplies: which nets are, how their pads get to their copper, and what others do about that copper.</summary>
public class SupplyTests
{
    // A chip and its capacitor on four layers, ground on the second and a supply on the third.
    private static TestBoard Four()
    {
        var b = new TestBoard(40, 30, 4);
        var chip = b.AddPart("U1", 12, 15);
        b.AddPad(chip, "3V3", -3, 1, 0.6, 0.6);
        b.AddPad(chip, "GND", -3, -1, 0.6, 0.6);
        b.AddPad(chip, "A", 3, 0, 0.6, 0.6);
        var capacitor = b.AddPart("C1", 6, 15);
        b.AddPad(capacitor, "3V3", 0, 1, 0.8, 0.8);
        b.AddPad(capacitor, "GND", 0, -1, 0.8, 0.8);
        b.AddPad("A", 35, 15);
        b.AddPad("GND", 35, 5, 4, 4);
        b.AddPad("3V3", 35, 25);
        b.AddZone("GND", 2, Box(0.5, 0.5, 39.5, 29.5));
        b.AddZone("3V3", 3, Box(0.5, 0.5, 39.5, 29.5));
        return b;
    }

    private static double Along(RoutingResult r, string net, int layer, Func<double, double, bool> within) => r.Tracks.Where(t => t.NetName == net && t.Layer == layer).Sum(t =>
    {
        double x0 = t.Start.X.ToMm(), y0 = t.Start.Y.ToMm(), dx = t.End.X.ToMm() - x0, dy = t.End.Y.ToMm() - y0;
        return Enumerable.Range(0, 200).Count(i => within(x0 + dx * (i + 0.5) / 200, y0 + dy * (i + 0.5) / 200)) / 200.0 * Math.Sqrt(dx * dx + dy * dy);
    });

    [Fact]
    public void Every_supply_pad_gets_a_via_of_its_own_and_a_wide_one_many()
    {
        var b = Four();
        var fan = FanOut.Supplies(b);
        Assert.Empty(fan.Refused);
        Assert.DoesNotContain(fan.Vias, v => v.NetName == "A");
        // Two pads of the chip and two of the capacitor, each with one near it; pads of no part are left alone.
        Assert.Equal(4, fan.Vias.Count);
        foreach (var pad in b.PartList.SelectMany(p => p.Pads).Where(p => p.NetName != "A"))
            Assert.Contains(fan.Vias, v => v.NetName == pad.NetName && Math.Abs((v.Location.X - pad.Location.X).ToMm()) < 1.2 && Math.Abs((v.Location.Y - pad.Location.Y).ToMm()) < 1.2);
        fan.Apply(b);
        Assert.Empty(Between(b));

        var tab = b.AddPart("U2", 25, 8);
        b.AddPad(tab, "GND", 0, 0, 4, 4);
        Assert.InRange(FanOut.Supplies(b).Vias.Count(v => v.TouchesPad), 4, 100);
        Assert.DoesNotContain(FanOut.Supplies(b, new FanOutOptions { ViaInPad = ViaInPad.Never }).Vias, v => v.TouchesPad);
    }

    [Fact]
    public void A_supply_goes_down_beside_the_way_out_of_fast_pads_not_on_it()
    {
        // Ground between the two pads of a pair, on the right of a chip: its via belongs under the chip, not where the pair comes out.
        var b = new TestBoard(40, 30, 4);
        b.PairList.Add(new Pair("CK", "CK_P", "CK_N"));
        var chip = b.AddPart("U1", 10, 15);
        b.AddPad(chip, "CK_P", 3, 0.5, 1.2, 0.3);
        b.AddPad(chip, "GND", 3, 0, 1.2, 0.3);
        b.AddPad(chip, "CK_N", 3, -0.5, 1.2, 0.3);
        foreach (var net in new[] { "CK_P", "CK_N", "GND", "GND" }) b.AddPad(net, 35, 5 + b.PadList.Count * 2);
        b.AddZone("GND", 2, Box(0.5, 0.5, 39.5, 29.5));

        var via = Assert.Single(FanOut.Supplies(b, new FanOutOptions { ViaInPad = ViaInPad.Never }).Vias);

        Assert.InRange(via.Location.X.ToMm(), 10, 12.4);
        Assert.InRange(via.Location.Y.ToMm(), 14, 16);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Supplies_go_down_before_signals_are_routed_unless_told_not_to(bool drop)
    {
        var b = Four();
        // A ground on the top reaches the ground pads, but tracks may cut it up later.
        b.AddZone("GND", 1, Box(4, 13, 14, 15));
        var rounds = Autorouter.RouteAndPour(b, () => { }, new RoutingOptions { DropSupplies = drop });
        Assert.True(rounds[^1].IsComplete);
        var ground = b.PartList.SelectMany(p => p.Pads).Where(p => p.NetName == "GND").ToList();
        Assert.Equal(drop, ground.All(p => b.ViaList.Any(v => v.NetName == "GND" && Math.Abs((v.Location.X - p.Location.X).ToMm()) < 1.2 && Math.Abs((v.Location.Y - p.Location.Y).ToMm()) < 1.2)));
        Assert.Empty(Between(b));
    }

    // What is too near, but for the zones: nothing here pours them again.
    private static IEnumerable<ClearanceViolation> Between(TestBoard b) => ClearanceCheck.Run(b).Where(v => !v.Description.Contains("zone"));

    [Fact]
    public void A_supply_rule_of_no_volts_makes_a_ground_only_of_a_net_named_so()
    {
        var b = new TestBoard(40, 30);
        foreach (var net in new[] { "GND", "VBATT", "FETGND", "3V3_EN", "12V" }) for (var i = 0; i < 3; i++) b.AddPad(net, 3 + 5 * i, 3 + b.PadList.Count);
        b.AddPad("5V", 30, 5);
        b.AddPad("5V", 30, 15);
        foreach (var net in new[] { "GND", "VBATT", "FETGND" }) b.Rules.Insert(0, new PcbDesignRule($"S {net}", new PcbRuleConstraint.Supply(0), new PcbRuleScope.Test(PcbScopeTest.Net, net)));
        var rules = new BoardRules(b);
        Assert.Equal([NetRole.Ground, NetRole.Power, NetRole.Ground, NetRole.Signal, NetRole.Power, NetRole.Signal], new[] { "GND", "VBATT", "FETGND", "3V3_EN", "12V", "5V" }.Select(rules.RoleOf));
    }

    [Theory]
    [InlineData(4.0, true)]
    [InlineData(1.0, false)]
    public void Signals_go_round_a_supplys_copper_rather_than_through_it(double cost, bool round)
    {
        var b = new TestBoard(40, 30);
        b.AddPad("A", 5, 10);
        b.AddPad("A", 35, 10);
        foreach (var x in new[] { 16, 20, 24 }) b.AddPad("VBATT", x, 14);
        b.AddZone("VBATT", 1, Box(15, 5, 25, 16));
        var r = new Autorouter(b, new RoutingOptions { SupplyCutCost = cost, Layers = [1] }).Route();
        Assert.True(r.IsComplete);
        Assert.Equal(round, Along(r, "A", 1, (x, y) => x is > 15.3 and < 24.7 && y is > 5.3 and < 15.7) < 0.5);
    }

    [Fact]
    public void Supplies_with_no_copper_of_their_own_are_routed_wide()
    {
        var b = new TestBoard(40, 30);
        foreach (var x in new[] { 5, 20, 35 }) b.AddPad("12V", x, 10);
        b.AddPad("A", 5, 20);
        b.AddPad("A", 35, 20);
        var r = new Autorouter(b, new RoutingOptions { SupplyWidth = Mm(0.6) }).Route();
        Assert.True(r.IsComplete);
        Assert.All(r.Tracks, t => Assert.Equal(t.NetName == "12V" ? 0.6 : 0.2, t.Width.ToMm(), 3));
    }

    [Fact]
    public void Tracks_keep_out_of_the_gap_between_two_grounds()
    {
        // The way down the middle is the shortest, but it is there to keep the two sides apart.
        var b = new TestBoard(40, 40);
        b.AddPad("A", 18.7, 4, 0.6, 0.6);
        b.AddPad("A", 18.7, 36, 0.6, 0.6);
        foreach (var layer in new[] { 1, 2 })
        {
            b.AddZone("GND", layer, Box(0.5, 0.5, 19, 39.5));
            b.AddZone("GND_ISO", layer, Box(21, 0.5, 39.5, 39.5));
        }
        foreach (var (net, x) in new[] { ("GND", 3), ("GND_ISO", 37) }) foreach (var y in new[] { 5, 20, 35 }) b.AddPad(net, x, y, hole: 0.5, layer: All);
        var r = new Autorouter(b, new RoutingOptions { GroundCutCost = 1.7 }).Route();
        Assert.True(r.IsComplete);
        Assert.True(Along(r, "A", 1, (x, _) => x is > 19.1 and < 20.9) + Along(r, "A", 2, (x, _) => x is > 19.1 and < 20.9) < 1);
    }
}
