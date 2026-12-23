using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class PlacementPlanTests
{
    private static Part Small(TestBoard b, string name, double x, double y, string one, string two, params string[] path)
    {
        var part = b.AddPart(name, x, y, path).WithCourtyard(-1.2, -0.6, 1.2, 0.6);
        part.Name = "0603";
        b.AddPad(part, one, -0.75, 0, 0.7, 0.8);
        b.AddPad(part, two, 0.75, 0, 0.7, 0.8);
        return part;
    }

    // A chip with ten pins, five to a side from the top down, 1 mm apart.
    private static Part Chip(TestBoard b, string name, double x, double y, string[] nets, params string[] path)
    {
        var part = b.AddPart(name, x, y, path).WithCourtyard(-3, -3, 3, 3);
        for (var i = 0; i < 10; i++) b.AddPad(part, nets[i], i < 5 ? -2.4 : 2.4, 2 - i % 5, 0.8, 0.5);
        return part;
    }

    private static string[] Nets(string prefix, string supply = "+3V3") => [supply, "GND", prefix + "0", prefix + "1", prefix + "2", prefix + "3", prefix + "4", prefix + "5", prefix + "6", prefix + "7"];

    private static double Reach(Part one, int pad, Part other, int to) => double.Hypot((one.Pads[pad].Location.X - other.Pads[to].Location.X).ToMm(), (one.Pads[pad].Location.Y - other.Pads[to].Location.Y).ToMm());

    private static TestBoard Board()
    {
        var b = new TestBoard(60, 40, 4);
        b.AddZone("GND", 2, Box(1, 1, 59, 39));
        b.AddZone("+3V3", 3, Box(1, 1, 59, 39));
        return b;
    }

    // Two chips on one supply, whose capacitors only the schematic tells apart.
    private static (TestBoard Board, DesignIntent Intent) TwoChips(double c1, double c2)
    {
        var b = Board();
        Chip(b, "IC1", 12, 20, Nets("A"));
        Chip(b, "IC2", 46, 20, Nets("B"));
        Small(b, "C1", c1, 23.7, "+3V3", "GND");
        Small(b, "C2", c2, 23.7, "+3V3", "GND");
        var list = new TestNetlist().With("IC1 IC2").With("C1 C2", "100 nF").Wire("*+3V3", "IC1.1 C1.1").Wire("*+3V3", "IC2.1 C2.1").Wire("*GND", "IC1.2 IC2.2 C1.2 C2.2").Wire("A0", "IC1.3").Wire("B0", "IC2.3");
        return (b, DesignIntent.Read(list));
    }

    [Fact]
    public void A_capacitor_far_from_the_pin_it_is_drawn_at_goes_there_and_what_stands_well_stays()
    {
        var (b, intent) = TwoChips(30, 43.6);
        var plan = PlacementPlan.Make(b, new PlacementOptions { Intent = intent });
        var move = Assert.Single(plan.Moves);
        Assert.Equal("C1", move.Component.Designator);
        Assert.Contains("mm from IC1.1", move.Reason);
        Assert.Equal(30, b.Components.Single(c => c.Designator == "C1").Location.X.ToMm(), 4);      // nothing has moved yet

        plan.Apply(b);

        Part c1 = (Part)b.Components.Single(c => c.Designator == "C1"), ic1 = (Part)b.Components.Single(c => c.Designator == "IC1");
        Assert.InRange(Reach(c1, 0, ic1, 0), 0.5, 2.5);
        Assert.Empty(new BoardPlacement(b).Check());
        Assert.Empty(PlacementPlan.Make(b, new PlacementOptions { Intent = intent }).Moves);
    }

    [Fact]
    public void Without_a_schematic_no_part_goes_a_long_way()
    {
        var (b, _) = TwoChips(21, 43.6);       // 8 mm from the chip it is nearest to
        Assert.All(PlacementPlan.Make(b).Moves, m => Assert.True(double.Hypot((m.To.Location.X - m.From.Location.X).ToMm(), (m.To.Location.Y - m.From.Location.Y).ToMm()) < 3.01, m.ToString()));
    }

    [Fact]
    public void What_is_locked_or_not_to_move_stays()
    {
        var (b, intent) = TwoChips(30, 43.6);
        var c1 = b.Components.Single(c => c.Designator == "C1");
        Assert.Empty(PlacementPlan.Make(b, new PlacementOptions { Intent = intent, MayMove = c => c.Designator != "C1" }).Moves);
        c1.Locked = true;
        Assert.Empty(PlacementPlan.Make(b, new PlacementOptions { Intent = intent }).Moves);
        Assert.Empty(PlacementPlan.Make(b, new PlacementOptions { Intent = intent, MayMove = _ => true }).Moves);
    }

    [Fact]
    public void Two_alike_that_stand_at_each_others_place_change_places()
    {
        // The supplies differ, and where the capacitors stand there is room for no other.
        var b = Board();
        Chip(b, "IC1", 12, 20, Nets("A"));
        Chip(b, "IC2", 46, 20, Nets("B", "+5V"));
        var (c1, c2) = (Small(b, "C1", 43.6, 23.7, "+3V3", "GND"), Small(b, "C2", 9.6, 23.7, "+5V", "GND"));
        foreach (var (x, i) in new[] { 12.0, 46 }.Select((x, i) => (x, i)))
            foreach (var (dx, dy, w, h) in new[] { (-9.0, 0.0, 4.0, 14.0), (6.0, 0, 2, 14), (0, 8.5, 8, 3), (1.5, 4.5, 2.4, 1.2), (0, -6, 8, 5) }) b.AddPart($"H{i}{dx}{dy}", x + dx, 20 + dy).WithCourtyard(-w / 2, -h / 2, w / 2, h / 2);
        var list = new TestNetlist().With("IC1 IC2").With("C1 C2", "100 nF").Wire("*+3V3", "IC1.1 C1.1").Wire("*+5V", "IC2.1 C2.1").Wire("*GND", "IC1.2 IC2.2 C1.2 C2.2").Wire("A0", "IC1.3").Wire("B0", "IC2.3");
        PlacementPlan.Make(b, new PlacementOptions { Intent = DesignIntent.Read(list) }).Apply(b);
        Assert.Equal((9.6, 43.6), (Math.Round(c1.Location.X.ToMm(), 3), Math.Round(c2.Location.X.ToMm(), 3)));      // and are not moved about further
        Assert.Empty(new BoardPlacement(b).Check());
    }

    [Fact]
    public void The_same_part_of_every_channel_moves_alike()
    {
        var b = Board();
        var list = new TestNetlist();
        for (var i = 0; i < 3; i++)
        {
            Chip(b, $"IC1_{i}", 10 + i * 18, 24, Nets($"N{i}_"), $"S{i}", "U");
            Small(b, $"C1_{i}", 12 + i * 18, 13, "+3V3", "GND", $"S{i}", "C");
            list.With($"IC1_{i}").With($"C1_{i}", "100 nF").Wire("*+3V3", $"IC1_{i}.1 C1_{i}.1").Wire("*GND", $"IC1_{i}.2 C1_{i}.2").Wire($"N{i}_0", $"IC1_{i}.3");
        }
        var plan = PlacementPlan.Make(b, new PlacementOptions { Intent = DesignIntent.Read(list) });
        Assert.Equal(["C1_0", "C1_1", "C1_2"], plan.Moves.Select(m => m.Component.Designator!).Order());
        plan.Apply(b);
        var apart = Enumerable.Range(0, 3).Select(i => (C: b.Components.Single(c => c.Designator == $"C1_{i}"), U: b.Components.Single(c => c.Designator == $"IC1_{i}")))
            .Select(p => (Math.Round((p.C.Location.X - p.U.Location.X).ToMm(), 3), Math.Round((p.C.Location.Y - p.U.Location.Y).ToMm(), 3), p.C.Rotation)).Distinct();
        Assert.Single(apart);
        Assert.Empty(new BoardPlacement(b).Check());
    }

    [Fact]
    public void A_chip_that_is_the_wrong_way_round_is_turned_with_what_belongs_to_it()
    {
        // All its signals go to the connector on the left, and leave it on the right.
        var b = new TestBoard(60, 40);
        var chip = Chip(b, "IC1", 30, 20, ["N1", "N2", "N3", "GND", "VREF", "A0", "A1", "A2", "A3", "A4"]);
        var c = Small(b, "C1", 27.6, 16.3, "VREF", "GND");
        var j = b.AddPart("J1", 5, 20).WithCourtyard(-1, -6, 1, 6);
        for (var i = 0; i < 5; i++) b.AddPad(j, $"A{i}", 0, 4 - i * 2, 1.2, 1.2);
        foreach (var (net, i) in new[] { "N1", "N2", "N3" }.Select((n, i) => (n, i))) b.AddPad(net, 52, 24 - i * 2);
        var list = new TestNetlist().With("IC1").With("C1", "100 nF").With("J1").Wire("VREF", "IC1.5 C1.1").Wire("*GND", "IC1.4 C1.2");
        for (var i = 0; i < 5; i++) list.Wire($"A{i}", $"IC1.{i + 6} J1.{i + 1}");

        var plan = PlacementPlan.Make(b, new PlacementOptions { Intent = DesignIntent.Read(list) });
        plan.Apply(b);

        Assert.True(plan.After.Length < plan.Before.Length);
        Assert.Equal(180, chip.Rotation, 3);
        Assert.InRange(Reach(c, 0, chip, 4), 0.5, 2.5);
        Assert.Empty(new BoardPlacement(b).Check());
        Assert.Empty(PlacementPlan.Make(b, new PlacementOptions { Intent = DesignIntent.Read(list), Blocks = false }).Moves);
    }

    [Fact]
    public void The_far_side_of_a_chips_large_pad_is_left_to_its_vias()
    {
        var b = Board();
        var chip = Chip(b, "IC1", 12, 20, Nets("A"));
        b.AddPad(chip, "GND", 0, 0, 3.4, 3.4);
        var c = Small(b, "C1", 30, 20, "+3V3", "GND");
        c.Flip();
        // On that side there is no room but under the chip.
        b.AddPart("H1", 4.5, 20).WithCourtyard(-3.2, -15, 3.2, 15).Flip();
        var list = new TestNetlist().With("IC1").With("C1", "100 nF").Wire("*+3V3", "IC1.1 C1.1").Wire("*GND", "IC1.2 C1.2").Wire("A0", "IC1.3");
        PlacementPlan.Make(b, new PlacementOptions { Intent = DesignIntent.Read(list) }).Apply(b);
        Assert.True(c.Location.X.ToMm() < 25);
        Assert.All(c.Pads, p => Assert.True(Math.Abs(p.Location.X.ToMm() - 12) > 1.7 || Math.Abs(p.Location.Y.ToMm() - 20) > 1.7, $"{p.Location}"));
    }
}
