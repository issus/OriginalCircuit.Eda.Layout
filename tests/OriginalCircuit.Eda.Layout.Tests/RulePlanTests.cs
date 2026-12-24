using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class RulePlanTests
{
    // A supply of 48 V through a fuse to a converter that makes 5 V of it.
    private static TestNetlist Supply() => new TestNetlist().With("J1").With("F1").With("IC1 IC2").With("L1", "10 uH").With("C1 C2", "10 uF").With("R1 R2", "100k")
        .Wire("*48V", "J1.1 F1.1").Wire("VIN_F", "F1.2 IC1.VIN C1.1 R1.1").Wire("SW", "IC1.SW L1.1").Wire("*5V", "L1.2 C2.1 IC2.1").Wire("EN", "R1.2 R2.1 IC1.EN").Wire("D", "IC1.3 IC2.2").Wire("*GND", "J1.2 IC1.GND IC2.3 C1.2 C2.2 R2.2");

    // A board with a pad for each net.
    private static TestBoard For(TestNetlist list, int layers = 4)
    {
        var b = new TestBoard(100, 20, layers);
        foreach (var (net, i) in list.Nets.Select((n, i) => (n, i))) b.AddPad(net.Name, 5 + 5 * i, 10);
        return b;
    }

    private static PcbDesignRule Rule(IEnumerable<PcbDesignRule> rules, string name) => Assert.Single(rules, r => r.Name == name);
    private static double Gap(PcbDesignRule r) => ((PcbRuleConstraint.Clearance)r.Constraint).Gap.ToMm();

    [Theory]
    [InlineData(12, Insulation.Covered, 0.075)]
    [InlineData(-48, Insulation.Covered, 0.3)]
    [InlineData(48, Insulation.Bare, 0.64)]
    [InlineData(48, Insulation.Inside, 0.1)]
    [InlineData(325, Insulation.Bare, 2.5)]
    [InlineData(700, Insulation.Bare, 3.5)]
    public void A_voltage_needs_room(double volts, Insulation insulation, double millimetres) => Assert.Equal(millimetres, VoltageSpacing.Between(volts, insulation).ToMm(), 3);

    [Fact]
    public void Nets_with_a_voltage_that_needs_more_room_than_the_board_keeps_get_a_rule()
    {
        var list = Supply();
        var b = For(list);
        var plan = RulePlan.Make(b, DesignIntent.Read(list));
        // What the converter switches and what is behind the fuse has the same voltage; the 5 V has room enough.
        Assert.Equal("48V SW VIN_F", string.Join(' ', Assert.Single(plan.Classes).Members));
        var outside = Rule(plan.Rules, "Voltage_50V_Outside");
        Assert.Equal((Mm(0.3), Mm(0.64)), (((PcbRuleConstraint.Clearance)outside.Constraint).Gap, Assert.Single(((PcbRuleConstraint.Clearance)outside.Constraint).ByKind).Gap));
        Assert.Contains("IPC-2221", outside.Comment);
        Assert.Contains(plan.Remarks, r => r.IsQuestion && r.Subject == "EN");      // it may be at 48 V behind that resistor

        Assert.Empty(plan.Apply(b));
        foreach (var layer in new[] { 1, 2 })
        {
            b.CreateTrack(P(5, 2), P(20, 2), Mm(0.2), layer, "SW");
            b.CreateTrack(P(5, 2.4), P(20, 2.4), Mm(0.2), layer, "D");      // 0.2 mm apart
        }
        var wrong = Assert.Single(ClearanceCheck.Run(b));
        Assert.Equal((1, Mm(0.3)), (wrong.Layer, wrong.Required));

        // A via is on the outside and inside: a pour within need only be as far as any, and one without farther.
        b.TrackList.Clear();
        b.CreateVia(P(50, 5), Mm(0.6), Mm(0.3), 1, 4, "SW");
        foreach (var layer in new[] { 1, 2 }) b.CreateTrack(P(45, 5.6), P(55, 5.6), Mm(0.2), layer, "D");
        Assert.Equal(1, Assert.Single(ClearanceCheck.Run(b)).Layer);

        var again = RulePlan.Make(b, DesignIntent.Read(list));
        Assert.True(again.IsDone);
        Assert.DoesNotContain(again.Remarks, r => r.Message.Contains("already", StringComparison.Ordinal));
    }

    [Fact]
    public void Rules_that_ask_for_more_stay_before_the_new_one_and_one_made_for_the_net_stands()
    {
        var list = Supply();
        var b = For(list);
        b.Rules.Add(new PcbDesignRule("Pours", new PcbRuleConstraint.Clearance(Mm(0.5)), new PcbRuleScope.Test(PcbScopeTest.Zone)) { Priority = 1 });
        b.Rules.Add(new PcbDesignRule("Mine", new PcbRuleConstraint.Clearance(Mm(0.2)), new PcbRuleScope.Test(PcbScopeTest.Net, "SW")) { Priority = 2 });
        var plan = RulePlan.Make(b, DesignIntent.Read(list));
        Assert.Equal("48V VIN_F", string.Join(' ', Assert.Single(plan.Classes).Members));
        Assert.Contains(plan.Remarks, r => r.Subject == "SW" && r.Message.Contains("Mine", StringComparison.Ordinal));
        plan.Apply(b);
        Assert.Equal("Pours Voltage_50V_Inside Voltage_50V_Outside Mine Clearance", string.Join(' ', b.Rules.Where(r => r.Constraint is PcbRuleConstraint.Clearance).OrderBy(r => r.Priority).Select(r => r.Name)));
    }

    [Fact]
    public void Between_a_voltage_above_ground_and_one_below_there_is_the_sum_of_both()
    {
        var list = new TestNetlist().With("J1").With("IC1").Wire("*POS", "J1.1 IC1.1").Wire("*NEG", "J1.2 IC1.2").Wire("*GND", "J1.3 IC1.3").Volts("POS", 80).Volts("NEG", -80);
        var b = For(list, 2);
        var plan = RulePlan.Make(b, DesignIntent.Read(list));
        Assert.Equal("Voltage_-100V Voltage_100V", string.Join(' ', plan.Classes.Select(c => c.Name).Order(StringComparer.Ordinal)));
        Assert.Equal(0.8, Gap(Rule(plan.Rules, "Voltage_100V_to_-100V")), 3);
        plan.Apply(b);
        Assert.True(Rule(b.Rules, "Voltage_100V_to_-100V").Priority < Math.Min(Rule(b.Rules, "Voltage_100V").Priority, Rule(b.Rules, "Voltage_-100V").Priority));
        Assert.Contains(plan.Remarks, r => r.Message.Contains("hurt a person", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(12, -12, 0)]
    [InlineData(24, -24, 1)]        // 48 V between them, though neither needs more than usual by itself
    public void Low_voltages_need_no_rules_but_two_on_either_side_of_ground_may(double up, double down, int rules)
    {
        var list = new TestNetlist().With("J1").With("IC1").Wire("*POS", "J1.1 IC1.1").Wire("*NEG", "J1.2 IC1.2").Wire("*GND", "J1.3 IC1.3").Volts("POS", up).Volts("NEG", down);
        var b = For(list, 2);
        b.Rules[0] = b.Rules[0] with { Constraint = new PcbRuleConstraint.Clearance(Mm(0.09)) };
        Assert.Equal(rules, RulePlan.Make(b, DesignIntent.Read(list)).Rules.Count);
    }

    [Fact]
    public void What_rides_on_a_net_that_swings_keeps_away_from_ground_and_may_be_near_that_net()
    {
        var list = new TestNetlist().With("J1").With("Q1 Q2").With("IC1").With("C1 C2", "1 uF").With("R1", "10R")
            .Wire("*48V", "J1.1 Q1.D C1.1").Wire("PHASE", "Q1.S Q2.D C2.1 IC1.SH J1.3").Wire("*GND", "J1.2 Q2.S IC1.GND C1.2").Wire("GH", "Q1.G R1.1").Wire("HO", "R1.2 IC1.HO").Wire("GL", "Q2.G IC1.LO").Wire("BST", "C2.2 IC1.VB");
        var read = DesignIntent.Read(list);
        Assert.Equal("BST GH HO", string.Join(' ', read.Riding.Keys.Select(n => n.Name).Order(StringComparer.Ordinal)));
        var b = For(list);
        RulePlan.Make(b, read).Apply(b);
        Assert.Equal("BST GH HO PHASE", string.Join(' ', Assert.Single(b.ClassList, c => c.Name == "Riding_on_PHASE").Members));
        foreach (var (net, y) in new[] { ("PHASE", 2.0), ("GH", 2.4), ("GL", 2.8) }) b.CreateTrack(P(5, y), P(20, y), Mm(0.2), 1, net);       // 0.2 mm apart
        Assert.Contains("GH", Assert.Single(ClearanceCheck.Run(b)).Description, StringComparison.Ordinal);
        Assert.True(RulePlan.Make(b, read).IsDone);
    }

    [Fact]
    public void A_supply_nobody_told_the_voltage_of_is_asked_about_and_may_be_given()
    {
        var list = new TestNetlist().With("J1").With("IC1").With("C1", "1 uF").Wire("*VBATT", "J1.1 IC1.1 C1.1").Wire("*GND", "J1.3 IC1.3 C1.2");
        var b = For(list);
        var plan = RulePlan.Make(b, DesignIntent.Read(list));
        Assert.True(plan.IsDone);
        Assert.Contains(plan.Remarks, r => r.IsQuestion && r.Subject == "VBATT");
        Assert.Equal("VBATT", Assert.Single(Assert.Single(RulePlan.Make(b, DesignIntent.Read(list), new RulePlanOptions { Volts = new Dictionary<string, double> { ["VBATT"] = 55 } }).Classes).Members));
    }
}
