using OriginalCircuit.Eda.Models.Nets;
using OriginalCircuit.Eda.Models.Pcb;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class PowerTreeTests
{
    // 12 V in, a step-down converter with its inductor to 5 V, and on that a linear regulator to 3.3 V, two chips and one that says nothing.
    private static TestNetlist Tree() => new TestNetlist().With("J1").With("IC1", "Buck converter").With("L1", "4.7 uH").With("IC2", "LDO").With("IC3 IC4 IC5 IC6").With("C1 C2 C3 C4", "10 uF")
        .Wire("*12V", "J1.1 J1.2 IC1.VIN C1.1").Wire("SW", "IC1.SW L1.1").Wire("*5V", "L1.2 C2.1 IC2.VIN IC3.VCC IC6.VCC").Wire("*3V3", "IC2.VOUT C3.1 IC4.VDD IC5.VDDIO")
        .Wire("*1V8", "IC5.VDD C4.1").Wire("*GND", "J1.3 J1.4 IC1.GND C1.2 C2.2 C3.2 C4.2 IC2.GND IC3.GND IC4.GND IC5.GND IC6.GND").Wire("DATA", "IC3.D IC4.D").Wire("BUSY", "IC5.D IC6.D");

    private static SupplyFlow Flow(PowerTree tree, string net) => tree.Flows.Single(f => f.Net.Name == net);

    private static double Load(SupplyFlow flow, string part) => flow.To.Single(t => t.Part.Designator == part).Amperes;

    [Fact]
    public void A_current_belongs_to_what_draws_it_and_adds_up_from_there()
    {
        var list = Tree().Say("IC3", "Current=200mA").Say("IC4", "Current VDD=0.1 A").Say("IC5", "Current 3V3=50mA", "Current VDD=300 mA");
        var tree = PowerTree.Read(DesignIntent.Read(list));

        var low = Flow(tree, "3V3");
        Assert.Equal(("IC2", 0.15), (Assert.Single(low.From).Designator, Math.Round(low.Amperes, 6)));
        Assert.Equal((0.1, 0.05), (Load(low, "IC4"), Load(low, "IC5")));

        // What the regulator passes on is all it draws, and the chip beside it adds its own and no more.
        var middle = Flow(tree, "5V");
        Assert.Equal(("L1", 0.15, 0.2), (Assert.Single(middle.From).Designator, Math.Round(Load(middle, "IC2"), 6), Load(middle, "IC3")));
        Assert.Equal("IC6", Assert.Single(middle.Untold).Designator);

        // A switching one takes less of a higher voltage.
        var high = Flow(tree, "12V");
        Assert.Equal(("J1", Math.Round(5 * 0.35 / (12 * 0.85), 6)), (Assert.Single(high.From).Designator, Math.Round(Load(high, "IC1"), 6)));
        Assert.Equal(0.35, Flow(tree, "SW").Amperes, 6);

        Assert.Contains("IC6", Assert.Single(tree.Remarks, r => r.IsQuestion).Message);
        Assert.Contains("5V (5 V): 350 mA from L1", tree.ToText());
    }

    [Fact]
    public void What_a_regulator_is_stated_to_give_counts_for_what_says_nothing_itself()
    {
        var list = new TestNetlist().With("J1").With("IC1", "LDO").With("FB1", "Ferrite bead").With("IC2 IC3").With("C1 C2", "10 uF")
            .Wire("*5V", "J1.1 J1.2 IC1.VIN").Wire("3V3_REG", "IC1.VOUT FB1.1 C1.1").Wire("*3V3", "FB1.2 C2.1 IC2.VDD IC3.VDD").Wire("*GND", "J1.3 IC1.GND C1.2 C2.2 IC2.GND IC3.GND").Wire("D", "IC2.D IC3.D")
            .Say("IC1", "Current VOUT=500mA").Say("IC2", "Current=100mA").Say("FB1", "Current Rating (Amps)=400mA");
        var tree = PowerTree.Read(DesignIntent.Read(list));
        var last = Flow(tree, "3V3");
        Assert.Equal(("FB1", 0.5, 0.4), (Assert.Single(last.From).Designator, last.Amperes, Math.Round(last.Rest, 6)));
        Assert.Equal(0.5, Load(Flow(tree, "3V3_REG"), "FB1"), 6);
        Assert.Equal(0.5, Load(Flow(tree, "5V"), "IC1"), 6);
        // It is not put on the chip that says nothing.
        Assert.DoesNotContain(last.To, t => t.Part.Designator == "IC3");
        Assert.Contains(tree.Remarks, r => r.Subject == "FB1" && r.Message.Contains("rated for 0.4", StringComparison.Ordinal));
    }

    [Fact]
    public void What_is_given_goes_before_what_is_stated_and_that_before_the_library()
    {
        var list = Tree().Say("IC3", "Current - Supply=30mA").Say("IC4", "Current - Supply=30mA", "Current=80mA").Say("IC6", "Current - Supply=5 mA, 20 mA");
        var intent = DesignIntent.Read(list);
        var tree = PowerTree.Read(intent, new PowerTreeOptions { Loads = new Dictionary<string, double> { ["IC3"] = 0.25, ["IC5.VDD"] = 0.4 } });
        var (middle, low) = (Flow(tree, "5V"), Flow(tree, "3V3"));
        Assert.Equal([("IC3", 0.25, CurrentOrigin.Stated), ("IC6", 0.02, CurrentOrigin.Library)], middle.To.Where(t => t.Part.Designator is "IC3" or "IC6").Select(t => (t.Part.Designator, t.Amperes, t.Origin)).Order());
        Assert.Equal((0.08, CurrentOrigin.Stated), (Load(low, "IC4"), low.To.Single(t => t.Part.Designator == "IC4").Origin));
        Assert.Equal(0.4, Load(Flow(tree, "1V8"), "IC5"));
        Assert.DoesNotContain(Flow(PowerTree.Read(intent, new PowerTreeOptions { UseLibrary = false }), "5V").To, t => t.Origin == CurrentOrigin.Library);

        Assert.Throws<ArgumentException>(() => PowerTree.Read(intent, new PowerTreeOptions { Loads = new Dictionary<string, double> { ["IC99"] = 1 } }));
        Assert.Throws<ArgumentException>(() => PowerTree.Read(intent, new PowerTreeOptions { Loads = new Dictionary<string, double> { ["IC3.NONE"] = 1 } }));
    }

    [Theory]
    [InlineData("Current VBAT=1A", "neither a pin nor a net VBAT")]
    [InlineData("Current=plenty", "no current such as 250mA")]
    public void What_cannot_be_understood_is_asked_about(string says, string expected)
    {
        var tree = PowerTree.Read(DesignIntent.Read(Tree().Say("IC3", says)));
        Assert.Contains(tree.Remarks, r => r.IsQuestion && r.Subject == "IC3" && r.Message.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Supplies_come_in_through_diodes_and_amplifiers_draw_by_their_outputs()
    {
        var list = new TestNetlist().With("J1 J2").With("D1 D2").With("IC1", "LDO").With("IC2", "Amplifier").With("L1", "100 nH").With("C1 C2 C3", "1 uF")
            .Wire("IN1", "J1.1 D1.A").Wire("IN2", "J2.1 D2.A").Wire("*VIN", "D1.K D2.K IC1.VIN C1.1").Wire("*5V", "IC1.VOUT L1.1 C2.1").Wire("RF", "L1.2 IC2.RFOUT C3.1")
            .Wire("OUT", "C3.2 J1.4").Wire("IN", "J2.4 IC2.RFIN").Wire("*GND", "J1.2 J2.2 J1.3 J2.3 IC1.GND IC2.GND C1.2 C2.2").Say("IC2", "Current=60mA");
        var tree = PowerTree.Read(DesignIntent.Read(list));
        Assert.Equal(0.06, Load(Flow(tree, "5V"), "L1"), 6);
        Assert.Equal(["D1", "D2"], Flow(tree, "VIN").From.Select(p => p.Designator).Order());
        // Either may have to bring it all.
        Assert.Equal((0.06, 0.06), (Math.Round(Load(Flow(tree, "IN1"), "D1"), 6), Math.Round(Load(Flow(tree, "IN2"), "D2"), 6)));
    }

    [Fact]
    public void The_phases_of_a_motor_share_what_comes_in()
    {
        var list = new TestNetlist().With("J1 J2 J3 J4").With("Q1 Q2 Q3 Q4 Q5 Q6").With("IC1", "Gate driver").With("C1", "100 uF").Wire("*VBATT", "J1.1 Q1.D Q3.D Q5.D C1.1")
            .Wire("PHASEA", "Q1.S Q2.D J2.1 IC1.SHA").Wire("PHASEB", "Q3.S Q4.D J3.1 IC1.SHB").Wire("PHASEC", "Q5.S Q6.D J4.1 IC1.SHC")
            .Wire("HA", "Q1.G IC1.GHA").Wire("HB", "Q3.G IC1.GHB").Wire("HC", "Q5.G IC1.GHC").Wire("LA", "Q2.G IC1.GLA").Wire("LB", "Q4.G IC1.GLB").Wire("LC", "Q6.G IC1.GLC")
            .Wire("*GND", "J1.2 Q2.S Q4.S Q6.S C1.2 IC1.GND");
        var silent = PowerTree.Read(DesignIntent.Read(list));
        Assert.Contains(silent.Remarks, r => r.IsQuestion && r.Message.Contains("J2, J3, J4", StringComparison.Ordinal));

        var tree = PowerTree.Read(DesignIntent.Read(list.Say("J2", "Current=30A").Say("J3", "Current=30A").Say("J4", "Current=30A").Say("J1", "Current=35A")));
        Assert.Equal((30, "Q1"), (Flow(tree, "PHASEA").Amperes, Assert.Single(Flow(tree, "PHASEA").From).Designator));
        var battery = Flow(tree, "VBATT");
        Assert.Equal((35, 5, 10), (Math.Round(battery.Amperes, 6), Math.Round(battery.Rest, 6), Math.Round(Load(battery, "Q3"), 6)));
        Assert.Equal("J1", Assert.Single(battery.From).Designator);
        Assert.DoesNotContain(tree.Remarks, r => r.IsQuestion && r.Subject == "VBATT");
    }

    [Fact]
    public void A_part_with_several_supplies_has_to_say_which_one_it_means()
    {
        var tree = PowerTree.Read(DesignIntent.Read(Tree().Say("IC5", "Current=1A")));
        Assert.Contains(tree.Remarks, r => r.IsQuestion && r.Subject == "IC5" && r.Message.Contains("2 supplies", StringComparison.Ordinal));
        tree = PowerTree.Read(DesignIntent.Read(Tree().Say("IC2", "Current=1A")));
        Assert.Contains(tree.Remarks, r => r.IsQuestion && r.Subject == "IC2" && r.Message.Contains("Current 5V or Current 3V3", StringComparison.Ordinal));
    }

    // J1 feeds IC1, which draws much, and IC2, which draws little.
    private static TestBoard Board()
    {
        var b = new TestBoard(60, 40);
        b.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.TrackWidth);
        b.Rules.Add(new PcbDesignRule("Width", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.1), Mm(0.2), Mm(5))), new PcbRuleScope.All()));
        b.AddPad(b.AddPart("J1", 5, 20), "VCC", 0, 0, 2, 2);
        b.AddPad(b.AddPart("IC1", 45, 20), "VCC", 0, 0, 2, 2);
        b.AddPad(b.AddPart("IC2", 25, 35), "VCC", 0, 0, 0.6, 0.6);
        return b;
    }

    private static NetCurrents Draws(double much, double little) => new("VCC", ["J1"], new Dictionary<string, double> { ["IC1"] = much, ["IC2"] = little });

    [Fact]
    public void Each_branch_is_checked_for_what_is_behind_it()
    {
        var b = Board();
        b.CreateTrack(P(5, 20), P(25, 20), Mm(1.5), 1, "VCC");
        b.CreateTrack(P(25, 20), P(45, 20), Mm(1.5), 1, "VCC");
        b.CreateTrack(P(25, 20), P(25, 35), Mm(0.2), 1, "VCC");
        Assert.Empty(CurrentCheck.Supply(b, Draws(2, 0.05)));
        // As a current of the whole net, the way to the small one would be found too thin.
        Assert.Contains(CurrentCheck.Run(b, "VCC", 2.05), p => p is { To: "IC2", IsEnough: false });

        var branch = Assert.Single(CurrentCheck.Supply(b, Draws(0.5, 1.5)));
        Assert.Equal(("IC2", 1.5, 0.2), (Assert.Single(branch.Parts), branch.Needed, Math.Round(branch.Limits[0].Width.ToMm(), 3)));
        var trunk = Assert.Single(CurrentCheck.Supply(b, Draws(3, 0.6)), n => n.Parts.Count == 2);
        Assert.Equal((3.6, 1.5), (Math.Round(trunk.Needed, 6), Math.Round(trunk.Limits[0].Width.ToMm(), 3)));
    }

    [Fact]
    public void The_report_and_edit_lists_check_what_the_schematics_state()
    {
        var b = Board();
        b.CreateTrack(P(5, 20), P(25, 20), Mm(3), 1, "VCC");
        b.CreateTrack(P(25, 20), P(45, 20), Mm(0.3), 1, "VCC");
        b.CreateTrack(P(25, 20), P(25, 35), Mm(0.2), 1, "VCC");
        var list = new TestNetlist().With("J1 IC1 IC2").Wire("*VCC", "J1.1 IC1.1:VDD IC2.1:VDD").Wire("*GND", "J1.2 J1.3 IC1.2:GND IC2.2:GND").Wire("D", "IC1.3:D IC2.3:D").Say("IC1", "Current=2A").Say("IC2", "Current=50mA");
        var supplies = PowerTree.Read(DesignIntent.Read(list)).On(b);
        Assert.Equal((2, 0.05), (supplies["VCC"].To["IC1"], supplies["VCC"].To["IC2"]));
        var problem = Assert.Single(BoardReport.Of(b, new ReportOptions { Supplies = supplies }).Problems, p => p.Kind == ProblemKind.Current);
        Assert.Contains("to IC1", problem.Message);

        var run = BoardEdits.Parse("""{"loads": {"IC2.VDD": 1.8}, "edits": [{"do": "delete", "at": [25, 30]}, {"do": "track", "points": [[25, 20], [25, 35]], "layer": 1, "width": 2, "net": "VCC"}]}""").Run(b, null, DesignIntent.Read(list));
        Assert.True(run.IsComplete, string.Join("; ", run.Edits.Select(e => e.Message)));
        // The branch had been too thin for what is told here.
        Assert.Contains(run.Change!.Gone, p => p.Kind == ProblemKind.Current);
        Assert.Throws<EditException>(() => BoardEdits.Parse("""{"loads": {"IC2.VDD": 1.8}, "edits": []}""").Run(b));
    }

    [Fact]
    public void Each_connection_is_made_for_what_is_behind_it()
    {
        var b = Board();
        Autorouter.RouteAndPour(b, () => { }, new RoutingOptions { Supplies = n => n == "VCC" ? Draws(2.5, 0.05) : null });
        Assert.Single(BoardConnectivity.Find(b)["VCC"]);
        Assert.Empty(ClearanceCheck.Run(b));
        Assert.Empty(CurrentCheck.Supply(b, Draws(2.5, 0.05)));
        // The one that draws little has a track as supplies usually have, and no wider.
        Assert.All(b.TrackList.Where(t => t.Start == P(25, 35) || t.End == P(25, 35)), t => Assert.InRange(t.Width.ToMm(), 0.2, 0.55));
    }

    [Fact]
    public void An_edit_that_fans_out_goes_by_what_parts_draw()
    {
        double Hole(string edits)
        {
            var b = Board();
            b.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.ViaSize);
            b.Rules.Add(new PcbDesignRule("Vias", new PcbRuleConstraint.ViaSize(new PcbValueRange(Mm(0.4), Mm(0.4), Mm(1)), new PcbValueRange(Mm(0.2), Mm(0.2), Mm(0.6))), new PcbRuleScope.All()));
            var run = BoardEdits.Parse(edits).Run(b);
            Assert.True(run.IsComplete, string.Join("; ", run.Edits.Select(e => e.Message)));
            return b.ViaList.Where(v => v.NetName == "VCC").Max(v => v.HoleSize.ToMm());
        }
        Assert.Equal(0.2, Hole("""[{"do": "fanOut", "parts": "IC1"}]"""), 3);
        Assert.InRange(Hole("""{"currents": {"VCC": 1.4}, "edits": [{"do": "fanOut", "parts": "IC1"}]}"""), 0.25, 0.6);
    }

    [Theory]
    [InlineData(1.4, 0.05, 0.3)]
    [InlineData(0.05, 1.4, 0.2)]
    public void A_via_is_made_for_what_goes_through_it(double much, double little, double hole)
    {
        var b = Board();
        b.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.ViaSize);
        b.Rules.Add(new PcbDesignRule("Vias", new PcbRuleConstraint.ViaSize(new PcbValueRange(Mm(0.4), Mm(0.4), Mm(1)), new PcbValueRange(Mm(0.2), Mm(0.2), Mm(0.6))), new PcbRuleScope.All()));
        // IC1 alone is behind this.
        b.CreateTrack(P(35, 0.5), P(35, 39.5), Mm(0.2), 1, "WALL");
        Autorouter.RouteAndPour(b, () => { }, new RoutingOptions { Supplies = n => n == "VCC" ? Draws(much, little) : null });
        Assert.Single(BoardConnectivity.Find(b)["VCC"]);
        Assert.Empty(CurrentCheck.Supply(b, Draws(much, little)));
        var vias = b.ViaList.Where(v => v.NetName == "VCC").ToList();
        Assert.NotEmpty(vias);
        Assert.All(vias, v => Assert.Equal(hole, v.HoleSize.ToMm(), 3));
    }
}
