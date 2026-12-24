using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

/// <summary>Power copper as areas, planned before anything is routed: grounds, supplies that share layers, and the loops of converters.</summary>
public class PowerPlanTests
{
    private static readonly Dictionary<int, LayerUse> Inner = new() { [2] = LayerUse.Ground, [3] = LayerUse.Power };

    private static PowerPlan Plan(TestBoard b, DesignIntent? intent = null) => PowerPlan.Make(b, new PowerPlanOptions { LayerUses = Inner, Intent = intent });

    private static bool Has(PowerArea area, double x, double y) => new CopperArea(area.Outline.Select(Pt.Of).ToArray()).Contains(Pt.Of(P(x, y)));

    private static IEnumerable<string> At(PowerPlan plan, int layer, double x, double y) => plan.Areas.Where(a => a.Layer == layer && Has(a, x, y)).Select(a => a.NetName);

    // Places all over the board, for what is to be so everywhere.
    private static IEnumerable<(double X, double Y)> Everywhere(double width, double height) =>
        from x in Enumerable.Range(1, (int)width - 1) from y in Enumerable.Range(1, (int)height - 1) select (x + 0.13, y + 0.17);

    [Fact]
    public void One_ground_gets_its_layers_whole_and_floods_the_outer_ones()
    {
        var b = new TestBoard(40, 30, 4);
        b.AddPad("GND", 5, 5);
        b.AddPad("GND", 35, 25);
        b.AddPad("GND", 35, 5);
        b.AddPad("A", 20, 15);
        var plan = Plan(b);
        Assert.Equal([(2, PowerAreaUse.Ground), (1, PowerAreaUse.Flood), (4, PowerAreaUse.Flood)], plan.Areas.Select(a => (a.Layer, a.Use)));
        Assert.All(plan.Areas, a => Assert.Equal(("GND", 1200.0), (a.NetName, Math.Round(a.Size))));
        Assert.Empty(plan.Gaps);
        Assert.Equal([PowerAreaUse.Ground], PowerPlan.Make(b, new PowerPlanOptions { LayerUses = Inner, Flood = false }).Areas.Select(a => a.Use));
        Assert.Empty(PowerPlan.Make(b, new PowerPlanOptions { LayerUses = Inner, Nets = n => n != "GND" }).Areas);
    }

    [Fact]
    public void Two_grounds_divide_the_board_the_same_way_on_every_layer()
    {
        var b = new TestBoard(40, 30, 4);
        for (var y = 5; y <= 25; y += 5)
        {
            b.AddPad("AGND", 5, y);
            b.AddPad("AGND", 14, y);
            b.AddPad("PGND", 26, y);
            b.AddPad("PGND", 35, y);
        }
        var plan = Plan(b);
        Assert.Empty(plan.Gaps);
        Assert.Equal(6, plan.Areas.Count);
        foreach (var pad in b.PadList)
            foreach (var layer in new[] { 1, 2, 4 }) Assert.Equal([pad.NetName!], At(plan, layer, pad.Location.X.ToMm(), pad.Location.Y.ToMm()));
        foreach (var (x, y) in Everywhere(40, 30))
        {
            Assert.InRange(At(plan, 2, x, y).Count(), 0, 1);
            Assert.Equal(At(plan, 2, x, y), At(plan, 1, x, y));
        }
    }

    [Fact]
    public void Two_grounds_divide_a_board_that_is_routed_as_though_it_were_not()
    {
        var b = new TestBoard(40, 30);
        for (var y = 5; y <= 25; y += 5)
        {
            b.AddPad("AGND", 5, y);
            b.AddPad("PGND", 35, y);
        }
        double[] Sizes() => PowerPlan.Make(b).Areas.OrderBy(a => a.NetName).ThenBy(a => a.Layer).Select(a => Math.Round(a.Size)).ToArray();
        var before = Sizes();
        Assert.Equal(4, before.Length);
        for (var y = 2.5; y < 30; y += 2.5) b.CreateTrack(P(1, y), P(39, y), Mm(0.2), 1, $"S{y}");
        b.CreateTrack(P(12, 1), P(12, 29), Mm(0.2), 2, "ACROSS");
        Assert.Equal(before, Sizes());
        Assert.Empty(PowerPlan.Make(b).Gaps);
    }

    [Fact]
    public void Supplies_share_their_layer_and_reach_all_their_pads()
    {
        var b = new TestBoard(40, 30, 4);
        foreach (var (net, x, y) in new[] { ("5V", 4, 4), ("5V", 16, 5), ("5V", 5, 14), ("3V3", 24, 5), ("3V3", 36, 14), ("3V3", 30, 25), ("12V", 5, 25), ("12V", 18, 26), ("12V", 12, 22) }) b.AddPad(net, x, y);
        b.AddPad("1V8", 20, 15);
        b.AddPad("1V8", 22, 15);
        b.AddPad("1V8", 21, 13);                // all in one place: a track will do
        var plan = Plan(b);
        Assert.Empty(plan.Gaps);
        Assert.Equal(["12V", "3V3", "5V"], plan.Areas.Select(a => a.NetName).Order());
        Assert.All(plan.Areas, a => Assert.Equal((3, PowerAreaUse.Supply), (a.Layer, a.Use)));
        foreach (var pad in b.PadList.Where(p => p.NetName != "1V8")) Assert.Contains(pad.NetName!, At(plan, 3, pad.Location.X.ToMm(), pad.Location.Y.ToMm()));
        Assert.All(Everywhere(40, 30), p => Assert.InRange(At(plan, 3, p.X, p.Y).Count(), 0, 1));
        Assert.InRange(plan.Areas.Sum(a => a.Size), 1000, 1200);        // none of the layer is left over
    }

    [Fact]
    public void Supplies_that_cross_are_told_of_where_one_layer_is_all_there_is()
    {
        TestBoard Crossing()
        {
            var b = new TestBoard(40, 30, 5);
            // Plated holes at the edges, wide enough that nothing goes round their ends.
            b.AddPad("5V", 1.5, 15, 2, 2, All, 1);
            b.AddPad("5V", 38.5, 15, 2, 2, All, 1);
            b.AddPad("5V", 38.5, 20, 2, 2, All, 1);
            for (var i = 0; i < 3; i++) b.AddPad("3V3", 20, 5 + 10 * i, 1, 10, 3);
            return b;
        }
        var one = PowerPlan.Make(Crossing(), new PowerPlanOptions { LayerUses = new Dictionary<int, LayerUse> { [2] = LayerUse.Ground, [3] = LayerUse.Power, [4] = LayerUse.Signal }, LeastSpan = Mm(0) });
        Assert.Contains(one.Gaps, g => g is { NetName: "5V", Layer: 3, Use: PowerAreaUse.Supply, At.Count: >= 1 });
        var two = PowerPlan.Make(Crossing(), new PowerPlanOptions { LayerUses = new Dictionary<int, LayerUse> { [2] = LayerUse.Ground, [3] = LayerUse.Power, [4] = LayerUse.Power }, LeastSpan = Mm(0) });
        Assert.DoesNotContain(two.Gaps, g => g.NetName == "5V");
        Assert.Equal(4, Assert.Single(two.Areas, a => a.NetName == "5V").Layer);
    }

    // A step-down converter: the chip, its input capacitor, the inductor and the output capacitor.
    private static (TestBoard Board, DesignIntent Intent) StepDown()
    {
        var b = new TestBoard(40, 30, 4);
        var chip = b.AddPart("IC1", 15, 15);
        b.AddPad(chip, "VIN", -1.5, 1, 0.8, 0.8);
        b.AddPad(chip, "GND", -1.5, -1, 0.8, 0.8);
        b.AddPad(chip, "SW", 1.5, 1, 0.8, 0.8);
        b.AddPad(chip, "FB", 1.5, -1, 0.8, 0.8);
        var input = b.AddPart("C1", 11, 15);
        b.AddPad(input, "VIN", 0, 1);
        b.AddPad(input, "GND", 0, -1);
        var coil = b.AddPart("L1", 21, 16);
        b.AddPad(coil, "SW", -2, 0, 1.5, 3);
        b.AddPad(coil, "3V3", 2, 0, 1.5, 3);
        var output = b.AddPart("C2", 27, 15);
        b.AddPad(output, "3V3", 0, 1);
        b.AddPad(output, "GND", 0, -1);
        b.AddPad("A", 3, 3);
        b.AddPad("A", 37, 27);
        var list = new TestNetlist().With("IC1").With("L1", "10 uH").With("C1 C2", "10 uF")
            .Wire("*VIN", "IC1.VIN C1.1").Wire("SW", "IC1.SW L1.1").Wire("*3V3", "L1.2 C2.1").Wire("FB", "IC1.FB").Wire("*GND", "IC1.GND C1.2 C2.2");
        return (b, DesignIntent.Read(list));
    }

    [Fact]
    public void The_loop_of_a_converter_is_areas_beside_its_parts()
    {
        var (b, intent) = StepDown();
        var plan = Plan(b, intent);
        var loop = plan.Areas.Where(a => a.Use == PowerAreaUse.Loop).ToList();
        Assert.Equal(["3V3", "GND", "SW", "VIN"], loop.Select(a => a.NetName).Distinct().Order());
        Assert.All(loop, a => Assert.Equal(1, a.Layer));
        foreach (var pad in b.PartList.Where(p => p.Designator != "C2").SelectMany(p => p.Pads).Where(p => p.NetName != "FB"))
            Assert.Equal([pad.NetName!], loop.Where(a => Has(a, pad.Location.X.ToMm(), pad.Location.Y.ToMm())).Select(a => a.NetName));
        Assert.All(Everywhere(40, 30), p => Assert.InRange(loop.Count(a => Has(a, p.X, p.Y)), 0, 1));
        // What swings is kept small, and others are kept off all of it.
        Assert.True(loop.Single(a => a.NetName == "SW").Size < 25, $"SW has {loop.Single(a => a.NetName == "SW").Size} mm2");
        Assert.All(plan.KeepOff, a => Assert.Equal((true, false), (a.AppliesTo!("A"), a.AppliesTo("SW"))));

        plan.Apply(b);
        Assert.Equal(plan.Areas.Count, b.ZoneList.Count);
        Assert.Equal(b.ZoneList.OrderBy(z => z.PourOrder).Select(z => z.NetName), plan.Areas.Select(a => a.NetName));
        Assert.Equal(PowerAreaUse.Loop, plan.Areas[0].Use);
        Assert.Equal(PowerAreaUse.Flood, plan.Areas[^1].Use);
    }

    [Fact]
    public void A_motors_supply_goes_on_to_where_the_battery_is()
    {
        // A half bridge with its capacitor, wire pads for the motor and both sides of the battery, and a small regulator on the same supply.
        (TestBoard Board, DesignIntent Intent) Drive()
        {
            var b = new TestBoard(50, 30, 4);
            var high = b.AddPart("Q1", 32, 18);
            b.AddPad(high, "VBATT", 0, 2, 3, 2);
            b.AddPad(high, "MOTOR", 0, -1.5, 3, 1);
            b.AddPad(high, "GH", -2.5, -1.5, 0.6, 1);
            var low = b.AddPart("Q2", 32, 12);
            b.AddPad(low, "MOTOR", 0, 1.5, 3, 1);
            b.AddPad(low, "PGND", 0, -2, 3, 2);
            b.AddPad(low, "GL", -2.5, -2, 0.6, 1);
            var store = b.AddPart("C1", 25, 15);
            b.AddPad(store, "VBATT", 0, 3, 2, 2);
            b.AddPad(store, "PGND", 0, -3, 2, 2);
            foreach (var (name, net, x, y) in new[] { ("J1", "VBATT", 8, 25), ("J2", "PGND", 8, 5), ("J3", "MOTOR", 45, 15) }) b.AddPad(b.AddPart(name, x, y), net, 0, 0, 4, 4);
            // A connector for signals has the same ground on a small pad: no motor's current goes there.
            var signals = b.AddPart("J4", 20, 27);
            b.AddPad(signals, "PGND", 0, 0, 0.6, 0.6);
            b.AddPad(signals, "GH", 1, 0, 0.6, 0.6);
            b.AddPad(signals, "GL", 2, 0, 0.6, 0.6);
            var list = new TestNetlist().With("Q1").With("Q2").With("C1", "100 uF").With("J1").With("J2").With("J3").With("J4")
                .Wire("*VBATT", "Q1.D C1.1 J1.1").Wire("MOTOR", "Q1.S Q2.D J3.1").Wire("*PGND", "Q2.S C1.2 J2.1 J4.1").Wire("GH", "Q1.G J4.2").Wire("GL", "Q2.G J4.3");
            return (b, DesignIntent.Read(list));
        }
        var (b, intent) = Drive();
        Assert.Null(Assert.Single(intent.Loops).Inductor);
        IEnumerable<string> Copper(PowerPlan plan, double x, double y) => plan.Areas.Where(a => a.Use == PowerAreaUse.Loop && Has(a, x, y)).Select(a => a.NetName);
        PowerPlan With(params (string Part, double Amperes)[] of) => PowerPlan.Make(b, new PowerPlanOptions
        {
            LayerUses = Inner, Intent = intent, Supplies = n => n == "VBATT" ? new NetCurrents(n, ["J1"], of.ToDictionary(o => o.Part, o => o.Amperes)) : null,
        });
        foreach (var plan in new[] { Plan(b, intent), With(("Q1", 10)), With(("IC9", 0.01)) })
        {
            Assert.Equal(["VBATT"], Copper(plan, 8, 25));
            Assert.Equal(["PGND"], Copper(plan, 8, 5));
            Assert.DoesNotContain("PGND", Copper(plan, 20, 27));
        }
        // It is another matter where the bridge has only a small share.
        Assert.Empty(Copper(With(("Q1", 1), ("IC9", 20)), 8, 25));
    }

    [Fact]
    public void A_processors_own_converter_keeps_to_the_side_its_switch_is_on()
    {
        // A ball grid with supply and ground all over, that feeds its own core through a coil on its left.
        var b = new TestBoard(40, 30, 4);
        var chip = b.AddPart("IC1", 20, 15);
        var list = new TestNetlist().With("IC1").With("L1", "2.2 uH").With("C1 C2", "10 uF");
        List<string> supply = ["C1.1"], ground = ["C1.2", "C2.2"], swing = ["L1.1"], core = ["L1.2", "C2.1"];
        for (var x = 0; x < 10; x++)
            for (var y = 0; y < 10; y++)
            {
                var pin = x == 0 && y is 4 or 5 ? $"VLX{y}" : $"P{x}{y}";
                var (net, pins) = pin[0] == 'V' ? ("VLX", swing) : (x + y) % 3 == 0 ? ("1V8", supply) : (x + y) % 3 == 1 ? ("GND", ground) : x is > 3 and < 6 ? ("VCORE", core) : ($"N{x}{y}", null);
                b.AddPad(chip, net, (x - 4.5) * 0.8, (y - 4.5) * 0.8, 0.4, 0.4).Designator = pin;
                pins?.Add($"IC1.{pin}");
            }
        var input = b.AddPart("C1", 13.5, 18);
        b.AddPad(input, "1V8", 0, 0.8);
        b.AddPad(input, "GND", 0, -0.8);
        var coil = b.AddPart("L1", 11, 15);
        b.AddPad(coil, "VLX", 1.5, 0, 1, 2);
        b.AddPad(coil, "VCORE", -1.5, 0, 1, 2);
        var output = b.AddPart("C2", 9, 11);
        b.AddPad(output, "VCORE", 0, 0.8);
        b.AddPad(output, "GND", 0, -0.8);
        list.Wire("*1V8", string.Join(' ', supply)).Wire("*GND", string.Join(' ', ground)).Wire("VLX", string.Join(' ', swing)).Wire("*VCORE", string.Join(' ', core));
        var intent = DesignIntent.Read(list);
        Assert.Single(intent.Loops);

        var loop = Plan(b, intent).Areas.Where(a => a.Use == PowerAreaUse.Loop).ToList();

        Assert.Contains("VLX", loop.Select(a => a.NetName));
        Assert.All(loop, a => Assert.DoesNotContain(a.Outline, p => p.X.ToMm() > 21));
        Assert.True(loop.Sum(a => a.Size) < 100, $"{loop.Sum(a => a.Size)} mm2");
    }

    [Fact]
    public void Loops_beside_each_other_share_the_room_and_what_is_on_both_sides_is_joined_by_vias()
    {
        // Two half bridges off one supply, the upper switches on the top and the lower ones below them.
        var b = new TestBoard(40, 30, 4);
        var list = new TestNetlist().With("Q1 Q2 Q3 Q4").With("J1 J2").With("C1", "10 uF");
        foreach (var (at, phase, high, low) in new[] { (8, "PHA", "Q1", "Q2"), (22, "PHB", "Q3", "Q4") })
        {
            var upper = b.AddPart(high, 15, at);
            b.AddPad(upper, "VBAT", -2.5, 0, 2, 4);
            b.AddPad(upper, phase, 2.5, 0, 4, 4);
            var lower = b.AddPart(low, 15, at);
            b.AddPad(lower, "GND", -2.5, 0, 2, 4).Layer = 4;
            b.AddPad(lower, phase, 2.5, 0, 4, 4).Layer = 4;
            list.Wire("*VBAT", $"{high}.D").Wire(phase, $"{high}.S {low}.D J{(at == 8 ? 1 : 2)}.1").Wire("*GND", $"{low}.S").Wire("G" + high, $"{high}.G").Wire("G" + low, $"{low}.G");
        }
        var bulk = b.AddPart("C1", 9, 15);
        b.AddPad(bulk, "VBAT", 0, 1.5, 2, 2);
        b.AddPad(bulk, "GND", 0, -1.5, 2, 2);
        list.Wire("*VBAT", "C1.1").Wire("*GND", "C1.2");
        var intent = DesignIntent.Read(list);
        Assert.Equal(2, intent.Loops.Count);
        var plan = Plan(b, intent);

        // One area takes in both switches and the capacitor, not one a loop.
        var supply = Assert.Single(plan.Areas, a => a is { NetName: "VBAT", Layer: 1, Use: PowerAreaUse.Loop });
        Assert.True(Has(supply, 12.5, 8) && Has(supply, 12.5, 22) && Has(supply, 9, 16.5));

        foreach (var phase in new[] { "PHA", "PHB" }) Assert.InRange(plan.Vias.Count(v => v.NetName == phase), 4, 12);
        Assert.All(plan.Vias, v => Assert.True(v.TouchesPad));
        Assert.DoesNotContain(plan.Vias, v => v.NetName is "VBAT" or "GND");
        plan.Apply(b);
        Assert.Equal(plan.Vias.Count, b.ViaList.Count);
        Assert.DoesNotContain(ClearanceCheck.Run(b), v => !v.Description.Contains("zone"));
    }

    [Fact]
    public void Zones_that_are_there_are_left_and_poured_after_the_areas_within_them()
    {
        var (b, intent) = StepDown();
        b.AddZone("GND", 1, Box(0.5, 0.5, 39.5, 29.5));
        b.AddZone("GND", 2, Box(0.5, 0.5, 39.5, 29.5));
        var plan = Plan(b, intent);
        Assert.DoesNotContain(plan.Areas, a => a.NetName == "GND" && a.Layer != 4 && a.Use != PowerAreaUse.Loop);
        plan.Apply(b);
        var top = b.ZoneList.Where(z => z.Layers.Contains(1)).OrderBy(z => z.PourOrder).ToList();
        Assert.Equal(("Z1", "GND"), (top[^1].Name, top[^1].NetName));
        Assert.Contains(top, z => z.NetName == "VIN");
        Assert.Single(b.ZoneList, z => z.Layers.Contains(2));
    }
}
