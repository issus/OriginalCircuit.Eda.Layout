using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class InterfaceTests
{
    private static IReadOnlyList<DesignInterface> Find(TestNetlist list, params (string Part, string Is)[] told) =>
        DesignInterfaces.Find(DesignIntent.Read(list), told: told.ToDictionary(t => t.Part, t => t.Is));

    // A board with every part of a design in a row and its pads on their nets, on four layers: signals outside, ground and supplies within.
    private static TestBoard For(TestNetlist list, bool isBuilt = true)
    {
        var b = new TestBoard(400, 50, 4);
        b.Rename(2, "GND");
        b.Rename(3, "PWR");
        foreach (var (part, at) in list.Parts.Select((p, i) => (p, i)))
        {
            var placed = b.AddPart(part.Designator, 5 + 10 * at, 25);
            foreach (var (pin, i) in part.Pins.Select((p, i) => (p, i))) b.AddPad(placed, list.NetOf(part.Designator, pin.PinDesignator)!.Name, i % 8, i / 8, 0.3, 0.3).Designator = pin.PinDesignator;
        }
        if (!isBuilt) return b;
        PcbStackLayerInfo Copper(int layer) => new($"L{layer}", PcbStackMaterialKind.Copper, Mm(0.035)) { Layer = layer };
        PcbStackLayerInfo Laminate(double thick) => new("D", PcbStackMaterialKind.Dielectric, Mm(thick)) { DielectricConstant = 4.2 };
        b.StackupList.AddRange([Copper(1), Laminate(0.12), Copper(2), Laminate(1.2), Copper(3), Laminate(0.12), Copper(4)]);
        return b;
    }

    // A memory of 16 bits, or more of them on one bus of addresses, at a controller whose pins tell nothing.
    private static TestNetlist Memory(string controller = "CPU", int count = 1)
    {
        var list = new TestNetlist().With("IC1", controller);
        for (var m = 0; m < count; m++) list.With($"IC{m + 2}", "MT41K128M16");
        var pin = 100;
        void All(string net, string name) => list.Wire(net, string.Join(' ', Enumerable.Range(0, count).Select(m => $"IC{m + 2}.{name.TrimEnd('#')}{(name.EndsWith('#') ? "n" : "")}:{name}").Append($"IC1.{pin++}:P{pin}")));
        void Each(string net, string name)
        {
            for (var m = 0; m < count; m++) list.Wire(count > 1 ? $"{net}_{m}" : net, $"IC{m + 2}.{name.TrimEnd('#')}{(name.EndsWith('#') ? "n" : "")}:{name} IC1.{pin++}:P{pin}");
        }
        for (var i = 0; i < 14; i++) All($"ADDR{i}", $"A{i}");
        foreach (var (net, name) in new[] { ("BANK0", "BA0"), ("RAS", "RAS#"), ("CAS", "CAS#"), ("WE", "WE#"), ("CKP", "CK"), ("CKN", "CK#"), ("CKE", "CKE") }) All(net, name);
        for (var i = 0; i < 16; i++) Each($"DATA{i}", $"DQ{i}");
        foreach (var (net, name) in new[] { ("SL_P", "LDQS"), ("SL_N", "LDQS#"), ("SU_P", "UDQS"), ("SU_N", "UDQS#"), ("ML", "LDM"), ("MU", "UDM") }) Each(net, name);
        return list;
    }

    private static PcbDesignRule Rule(IEnumerable<PcbDesignRule> rules, string name) => Assert.Single(rules, r => r.Name == name);
    private static string Members(RulePlan plan, string name) => string.Join(' ', Assert.Single(plan.Classes, c => c.Name == name).Members);

    [Fact]
    public void A_memory_is_told_by_its_pins_with_its_lanes()
    {
        var found = Assert.Single(Find(Memory()));
        Assert.Equal(("DDR3", "IC1", "IC2"), (found.Name, Assert.Single(found.Hosts).Designator, Assert.Single(found.Devices).Designator));
        Assert.Equal(43, found.Signals.Count);
        Assert.Equal(["IC2/0", "IC2/1"], found.Signals.Select(s => s.Lane).Where(l => l.Length > 0).Distinct().Order());
        var strobe = Assert.Single(found.Signals, s => s is { Signal: "DQS", Key: "U", IsNegative: true });
        Assert.Equal(("SU_N", "IC2/1"), (Assert.Single(strobe.Nets).Name, strobe.Lane));
        Assert.Contains(found.Signals, s => s is { Signal: "DQ", Key: "9", Lane: "IC2/1" });
    }

    [Fact]
    public void A_memory_gets_its_impedances_lanes_and_addresses_as_rules_and_a_second_look_finds_nothing_more()
    {
        var list = Memory();
        var b = For(list);
        var plan = RulePlan.Make(b, DesignIntent.Read(list));
        Assert.Equal("DDR3_CK:CKP,CKN DDR3_DQSL:SL_P,SL_N DDR3_DQSU:SU_P,SU_N", string.Join(' ', plan.Pairs.OrderBy(p => p.PositiveNet, StringComparer.Ordinal).Select(p => $"{p.Name}:{p.PositiveNet},{p.NegativeNet}")));
        Assert.StartsWith("DATA0 DATA1 DATA2 DATA3 DATA4 DATA5 DATA6 DATA7 ML SL_N SL_P", Members(plan, "DDR3_Lane0"), StringComparison.Ordinal);
        Assert.Contains("ADDR13", Members(plan, "DDR3_Control"), StringComparison.Ordinal);
        Assert.Contains("CKN", Members(plan, "DDR3_Control"), StringComparison.Ordinal);
        Assert.DoesNotContain("DATA", Members(plan, "DDR3_Control"), StringComparison.Ordinal);

        var width = (PcbRuleConstraint.TrackWidth)Rule(plan.Rules, "DDR3_Single").Constraint;
        Assert.Equal(50, width.Impedance);
        Assert.Equal([1, 4], width.ByLayer.Keys.Order());
        Assert.InRange(width.ByLayer[1].Preferred.ToMm(), 0.18, 0.26);
        Assert.Contains("TI SPRABI1", Rule(plan.Rules, "DDR3_Single").Comment, StringComparison.Ordinal);
        Assert.Equal(100, ((PcbRuleConstraint.PairGap)Rule(plan.Rules, "DDR3_Pairs").Constraint).Impedance);
        // Without a profile no delay is known, so a length stands for it that is surely no longer.
        Assert.Equal((1.428, null), (((PcbRuleConstraint.MatchedLength)Rule(plan.Rules, "DDR3_Lane1").Constraint) is var m ? Math.Round(m.Tolerance.ToMm(), 3) : 0, m.DelayTolerance));
        // The strobes are pairs and the data are not, and all are matched to each other.
        Assert.True((PcbRuleConstraint.MatchedLength)Rule(plan.Rules, "DDR3_Lane1").Constraint is { BetweenNets: true, BetweenPairs: true, WithinPairs: false });
        Assert.DoesNotContain(plan.Rules, r => r.Constraint is PcbRuleConstraint.Topology or PcbRuleConstraint.ReturnPath);

        Assert.Empty(plan.Apply(b));
        Assert.Equal(3, b.PairList.Count);
        var again = RulePlan.Make(b, DesignIntent.Read(list));
        Assert.True(again.IsDone, again.ToText());
        Assert.DoesNotContain(again.Remarks, r => r.IsQuestion);
    }

    [Fact]
    public void The_guide_of_the_chip_at_the_other_end_goes_first()
    {
        var found = Assert.Single(Find(Memory("XC7Z010-1CLG400C")));
        Assert.Equal((40.0, 80.0, "AMD UG933"), (found.Limits.Single!.Ohms!.Value, found.Limits.Pair!.Ohms!.Value, found.Limits.Single.From));
        Assert.Equal("5 mil", found.Limits.Pair.Within);        // what it does not say is as for any
        Assert.Equal("10 mil", Assert.Single(Find(Memory("TMS320C6678"))).Limits.Groups[0].Within);
    }

    [Fact]
    public void Several_memories_on_a_bus_are_one_interface_matched_to_each_and_joined_in_a_chain()
    {
        var list = Memory(count: 2);
        var found = Assert.Single(Find(list));
        Assert.Equal(["IC2", "IC3"], found.Devices.Select(d => d.Designator).Order());
        var b = For(list);
        var plan = RulePlan.Make(b, DesignIntent.Read(list));
        Assert.Equal(["DDR3_Lane0", "DDR3_Lane1", "DDR3_Lane2", "DDR3_Lane3"], plan.Rules.Select(r => r.Name).Where(n => n.StartsWith("DDR3_Lane", StringComparison.Ordinal)).Order());
        // To each memory the way is another, though the nets are the same.
        var path = Assert.Single(plan.SignalPaths, p => p.Name == "DDR3_A3_IC3");
        Assert.Equal("IC3-A3", path.Pads[^1]);
        Assert.Equal(PcbScopeTest.SignalPathClass, Assert.IsType<PcbRuleScope.Test>(Rule(plan.Rules, "DDR3_Control_IC3").Scope).Kind);
        Assert.Equal(PcbTopology.DaisyChain, ((PcbRuleConstraint.Topology)Rule(plan.Rules, "DDR3_Control_Chain").Constraint).Order);
        plan.Apply(b);
        Assert.True(new BoardRules(b).IsChain("ADDR3"));
        Assert.True(RulePlan.Make(b, DesignIntent.Read(list)) is { IsDone: true });
    }

    [Fact]
    public void What_is_matched_closely_is_fast_whether_or_not_the_file_keeps_an_impedance()
    {
        var b = new TestBoard(40, 20, 2);
        foreach (var (net, i) in new[] { "D0", "D1", "S0", "S1" }.Select((n, i) => (n, i))) b.AddPad(b.AddPart($"R{i}", 5 * i + 5, 5), net, 0, 0, 0.5, 0.5);
        b.AddClass(new PcbClass(PcbClassKind.Net, "Bus", ["D0", "D1"]));
        b.AddClass(new PcbClass(PcbClassKind.Net, "Slow", ["S0", "S1"]));
        b.Rules.Add(new PcbDesignRule("Every", new PcbRuleConstraint.MatchedLength(Mm(1)), new PcbRuleScope.All()));
        Assert.False(new BoardRules(b).IsFast("D0"));
        b.Rules.Insert(0, new PcbDesignRule("Close", new PcbRuleConstraint.MatchedLength(Mm(2)), new PcbRuleScope.Test(PcbScopeTest.NetClass, "Bus")));
        b.Rules.Insert(1, new PcbDesignRule("Loose", new PcbRuleConstraint.MatchedLength(Mm(20)), new PcbRuleScope.Test(PcbScopeTest.NetClass, "Slow")));
        var rules = new BoardRules(b);
        Assert.Equal([true, true, false, false], new[] { "D0", "D1", "S0", "S1" }.Select(rules.IsFast));
    }

    [Fact]
    public void The_edit_gives_a_board_its_interfaces_rules()
    {
        var list = Usb();
        var b = For(list);
        EditOutcome Do(string json) => Assert.Single(BoardEdits.Parse(json).Run(b, intent: DesignIntent.Read(list)).Edits);
        Assert.Contains("no interface Wire", Do("""[{ "do": "rules", "parts": { "J1": "Wire" } }]""").Message, StringComparison.Ordinal);
        Assert.Contains("has all the rules", Do("""[{ "do": "rules", "interfaces": false }]""").Message, StringComparison.Ordinal);
        var done = Do("""[{ "do": "rules", "narrowest": 0.15 }]""");
        Assert.True(done.Done, done.Message);
        Assert.Contains("2 pairs", done.Message, StringComparison.Ordinal);
        Assert.Contains(done.Notes, n => n.StartsWith("USB2_Pairs: ", StringComparison.Ordinal));
        Assert.Contains(b.Rules, r => r.Name == "USB2_Skew");
        done = Do("""[{ "do": "rules", "replace": true, "library": [{ "name": "USB2", "limits": { "pair": { "within": "1 mm", "from": "us" } } }] }]""");
        Assert.Contains("0 rules added and 1 changed", done.Message, StringComparison.Ordinal);
        Assert.Equal(Mm(1), ((PcbRuleConstraint.MatchedLength)Rule(b.Rules, "USB2_Skew").Constraint).Tolerance);
        Assert.False(Do("""[{ "do": "rules", "library": [{ "name": "X" }] }]""").Done);
    }

    // USB from a connector through resistors to a chip.
    private static TestNetlist Usb(string plus = "DP", string minus = "DM") => new TestNetlist().With("J1", "USB receptacle").With("IC1", "PHY").With("R1 R2", "22R").With("D1", "ESD array")
        .Wire("CONN_P", "J1.2:D+ R1.1 D1.1").Wire("CONN_N", "J1.3:D- R2.1 D1.2").Wire("PHY_P", $"R1.2 IC1.18:{plus}").Wire("PHY_N", $"R2.2 IC1.19:{minus}")
        .Wire("*GND", "J1.4:GND IC1.1:GND D1.3").Wire("*VBUS", "J1.1:VBUS IC1.2:VBUS");

    [Fact]
    public void A_pair_through_resistors_is_two_pairs_matched_as_a_whole()
    {
        var list = Usb();
        var b = For(list);
        var plan = RulePlan.Make(b, DesignIntent.Read(list));
        Assert.Equal("CONN:CONN_P,CONN_N PHY:PHY_P,PHY_N", string.Join(' ', plan.Pairs.OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => $"{p.Name}:{p.PositiveNet},{p.NegativeNet}")));
        Assert.Equal("CONN PHY", Members(plan, "USB2_Pairs"));
        var skew = Rule(plan.Rules, "USB2_Skew");
        Assert.Equal((1.27, true, false), ((PcbRuleConstraint.MatchedLength)skew.Constraint is var m ? Math.Round(m.Tolerance.ToMm(), 3) : 0, m.WithinPairs, m.BetweenNets));
        Assert.Equal(PcbScopeTest.SignalPathClass, Assert.IsType<PcbRuleScope.Test>(skew.Scope).Kind);
        Assert.Equal(4, Assert.Single(plan.SignalPaths, p => p.Name == "USB2_D_P").Pads.Count);
        Assert.DoesNotContain(plan.Remarks, r => r.Message.Contains("crossed", StringComparison.Ordinal));
        Assert.Contains(RulePlan.Make(b, DesignIntent.Read(Usb("DM", "DP"))).Remarks, r => r.IsQuestion && r.Message.Contains("crossed", StringComparison.Ordinal));
    }

    [Fact]
    public void The_boards_own_rules_and_profiles_stand_and_are_compared()
    {
        var list = Usb();
        var b = For(list);
        b.CreateDifferentialPair("Mine", "CONN_P", "CONN_N");
        b.AddClass(new PcbClass(PcbClassKind.DifferentialPair, "USB", ["Mine"]));
        var range = new PcbValueRange(Mm(0.2), Mm(0.2), Mm(0.2));
        b.Rules.Add(new PcbDesignRule("Own", new PcbRuleConstraint.PairGap(range) { Impedance = 120 }, new PcbRuleScope.Test(PcbScopeTest.DifferentialPairClass, "USB")));
        b.Profiles.Add(new PcbImpedanceProfile("USB lines", 90, true) { ByLayer = new Dictionary<int, PcbImpedanceTrack> { [1] = new(Mm(0.17)) { Gap = Mm(0.15), Delay = 6 } } });
        var plan = RulePlan.Make(b, DesignIntent.Read(list));
        Assert.Equal("PHY", Members(plan, "USB2_Pairs"));
        var rule = Rule(plan.Rules, "USB2_Pairs");
        var made = (PcbRuleConstraint.PairGap)rule.Constraint;
        Assert.Equal(("USB lines", Mm(0.15), Mm(0.17)), (made.Profile, made.ByLayer[1].Preferred, made.WidthByLayer[1].Preferred));
        Assert.Contains(plan.Remarks, r => r.IsQuestion && r.Message.Contains("Own makes CONN_P 120 ohm, and 90 is asked by TI SPRAAR7J", StringComparison.Ordinal));
        // The profile tells what to run over, and that there is no such track on the other side.
        Assert.Equal("USB lines", ((PcbRuleConstraint.ReturnPath)Rule(plan.Rules, "USB2_Pairs_Return").Constraint).Profile);
        Assert.Equal([1], ((PcbRuleConstraint.RoutingLayers)Rule(plan.Rules, "USB2_Pairs_Layers").Constraint).Layers);
    }

    [Fact]
    public void A_match_for_every_pair_does_and_a_looser_one_is_added_to()
    {
        var list = Usb();
        foreach (var (tolerance, count) in new[] { (0.5, 0), (25.0, 1) })
        {
            var b = For(list);
            b.CreateDifferentialPair("A", "CONN_P", "CONN_N");
            b.CreateDifferentialPair("B", "PHY_P", "PHY_N");
            b.Rules.Add(new PcbDesignRule("AllPairs", new PcbRuleConstraint.MatchedLength(Mm(tolerance)) { BetweenNets = false, WithinPairs = true }, new PcbRuleScope.All()));
            Assert.Equal(count, RulePlan.Make(b, DesignIntent.Read(list)).Rules.Count(r => r.Name == "USB2_Skew"));
        }
    }

    // A parallel bus through arrays of four resistors: 1 to 8, 2 to 7 and so on.
    private static TestNetlist Video()
    {
        var list = new TestNetlist().With("IC1 IC2").With("RN1 RN2 RN3", "33R");
        var names = Enumerable.Range(0, 8).Select(i => $"D{i}").Concat(["HSYNC", "VSYNC", "DE", "PCLK"]).ToList();
        foreach (var (name, i) in names.Select((n, i) => (n, i)))
            list.Wire($"FROM_{name}", $"IC1.{i + 1} RN{i / 4 + 1}.{i % 4 + 1}").Wire($"TO_{name}", $"RN{i / 4 + 1}.{8 - i % 4} IC2.{i + 20}:{name}");
        return list;
    }

    [Fact]
    public void A_bus_is_followed_through_the_right_resistors_of_an_array()
    {
        var list = Video();
        var found = Assert.Single(Find(list));
        Assert.Equal(("Video", 12), (found.Name, found.Signals.Count));
        Assert.Equal("IC1-3 RN1-3 RN1-6 IC2-22", string.Join(' ', Assert.Single(found.Signals, s => s is { Signal: "D", Key: "2" }).Pins.Select(p => $"{p.Designator}-{p.PinDesignator}")));
        Assert.Equal(12, Assert.Single(DesignIntent.Read(list).Bundles).Paths.Count);
        var b = For(list);
        b.AddSignalPath(new PcbSignalPath("Wrong", ["IC1-3", "RN1-3", "RN1-8", "IC2-20"]));
        var plan = RulePlan.Make(b, DesignIntent.Read(list));
        Assert.Contains(plan.Remarks, r => r.Subject == "RN1" && r.Message.Contains("Wrong by 3 and 8", StringComparison.Ordinal));
        Assert.Equal(12, Assert.Single(plan.Classes, c => c.Name == "Video_Bus").Members.Count);
    }

    [Fact]
    public void A_signal_a_rule_leaves_out_of_its_bus_is_told()
    {
        var list = Video();
        var b = For(list);
        RulePlan.Make(b, DesignIntent.Read(list)).Apply(b);
        b.Rules.RemoveAll(r => r.Name == "Video_Bus");
        b.Rules.Add(new PcbDesignRule("Mine", new PcbRuleConstraint.MatchedLength(Mm(10)), new PcbRuleScope.Test(PcbScopeTest.SignalPathClass, "Bus")));
        b.AddClass(new PcbClass(PcbClassKind.SignalPath, "Bus", b.SignalPathList.Where(p => !p.Name.EndsWith("D5", StringComparison.Ordinal)).Select(p => p.Name).ToList()));
        var plan = RulePlan.Make(b, DesignIntent.Read(list));
        Assert.DoesNotContain(plan.Rules, r => r.Name == "Video_Bus");
        Assert.Contains(plan.Remarks, r => r.IsQuestion && r.Message.Contains("Mine matches the others of Video_Bus, and leaves out TO_D5", StringComparison.Ordinal));
    }

    [Fact]
    public void A_chip_with_several_uses_of_its_pins_has_the_interface_that_explains_the_most()
    {
        // The receive pins may be a serial interface as well.
        var list = new TestNetlist().With("IC1", "CPU").With("IC2", "DP83867 Ethernet PHY").With("J1", "RJ45");
        var pins = new[] { "TX_D0/SGMII_SIN", "TX_D1/SGMII_SIP", "TX_D2", "TX_D3", "TX_CTRL", "GTX_CLK", "RX_D0/SGMII_COP", "RX_D1/SGMII_CON", "RX_D2/SGMII_SOP", "RX_D3/SGMII_SON", "RX_CTRL", "RX_CLK" };
        foreach (var (name, i) in pins.Select((n, i) => (n, i))) list.Wire($"MAC{i}", $"IC1.{i + 1} IC2.{i + 1}:{name}");
        foreach (var (pair, i) in "ABCD".Select((c, i) => (c, i))) list.Wire($"MDI{i}_P", $"IC2.{20 + 2 * i}:TD_P_{pair} J1.{2 * i + 1}:TRD{i + 1}+").Wire($"MDI{i}_N", $"IC2.{21 + 2 * i}:TD_M_{pair} J1.{2 * i + 2}:TRD{i + 1}-");
        var found = Find(list);
        Assert.Equal("Ethernet RGMII", string.Join(' ', found.Select(f => f.Name)));
        Assert.Equal((4, 12), (found[0].Signals.Count(s => s.IsNegative == true), found[1].Signals.Count));
        Assert.Equal("20 mil", found[1].Limits.Groups[0].Within);
        Assert.Equal(["RGMII"], Find(list, ("IC2", "RGMII"), ("J1", "none")).Select(f => f.Name));
        Assert.Contains("no interface", Assert.Throws<ArgumentException>(() => Find(list, ("IC2", "Wire"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Lines_at_a_coaxial_connector_are_of_fifty_ohms_through_what_is_in_their_way()
    {
        var list = new TestNetlist().With("J1", "SMA jack").With("IC1 IC2", "Amplifier").With("C1 C2", "100p").With("R1", "10k")
            .Wire("*GND", "J1.2:GND IC1.3:GND IC2.3:GND").Wire("IN", "J1.1:Signal C1.1").Wire("IN_A", "C1.2 IC1.1:RFIN R1.1").Wire("MID", "IC1.2:RFOUT C2.1").Wire("MID_A", "C2.2 IC2.1:RF_IN").Wire("SENSE", "R1.2 IC2.5:EN");
        var b = For(list);
        var plan = RulePlan.Make(b, DesignIntent.Read(list));
        Assert.Equal("RF", Assert.Single(plan.Interfaces).Name);
        Assert.Equal("IN IN_A MID MID_A", Members(plan, "RF_Single"));
    }

    [Fact]
    public void Without_a_ground_or_a_build_no_width_can_be_given()
    {
        var list = Usb();
        Assert.Contains(RulePlan.Make(For(list, false), DesignIntent.Read(list)).Remarks, r => r.IsQuestion && r.Message.Contains("does not tell what its layers are made of", StringComparison.Ordinal));
        var b = For(list);
        b.Rename(2, "Mid 1");
        b.Rename(3, "Mid 2");
        Assert.Contains(RulePlan.Make(b, DesignIntent.Read(list)).Remarks, r => r.IsQuestion && r.Message.Contains("no layer is whole ground", StringComparison.Ordinal));
        var off = RulePlan.Make(b, DesignIntent.Read(list), new RulePlanOptions { Interfaces = false });
        Assert.True(off is { IsDone: true, Interfaces.Count: 0 });
    }

    [Fact]
    public void Interfaces_can_be_added_and_replaced()
    {
        var library = InterfaceLibrary.Read("""
            { "interfaces": [
                { "name": "Link", "signals": { "D": "LINK{i}{p}" }, "pairs": ["D"], "needs": ["D*2"], "limits": { "pair": { "ohms": 95, "within": "3 ps", "from": "us" } },
                  "hosts": [{ "parts": "^AB", "limits": { "pair": { "ohms": 85, "from": "them" } } }] },
                { "name": "USB2", "signals": { "D": "Q" }, "needs": ["D"] }
            ] }
            """, InterfaceLibrary.Default);
        var list = new TestNetlist().With("IC1").With("IC2", "AB12").Wire("A_P", "IC1.1 IC2.1:LINK0+").Wire("A_N", "IC1.2 IC2.2:LINK0-").Wire("B_P", "IC1.3 IC2.3:LINK1+").Wire("B_N", "IC1.4 IC2.4:LINK1-");
        var found = Assert.Single(DesignInterfaces.Find(DesignIntent.Read(list), library));
        Assert.Equal(("Link", 85.0, "them", "3 ps"), (found.Name, found.Limits.Pair!.Ohms!.Value, found.Limits.Pair.From, found.Limits.Pair.Within));
        Assert.Empty(DesignInterfaces.Find(DesignIntent.Read(Usb()), library));
        Assert.Single(DesignInterfaces.Find(DesignIntent.Read(Memory()), library));

        Assert.Throws<FormatException>(() => InterfaceLibrary.Read("{"));
        Assert.Throws<FormatException>(() => InterfaceLibrary.Read("""{ "interfaces": [{ "name": "X", "signals": { "D": "(" } }] }"""));
        Assert.Throws<FormatException>(() => InterfaceLibrary.Read("""{ "interfaces": [{ "name": "X", "signals": { "D": "D" }, "needs": ["E"] }] }"""));
        Assert.Throws<FormatException>(() => InterfaceLibrary.Read("""{ "interfaces": [{ "name": "X", "signals": { "D": "D" }, "limits": { "longest": { "length": "far" } } }] }"""));
    }

    [Fact]
    public void What_a_known_interface_asks_can_be_changed_without_telling_it_again()
    {
        var own = InterfaceLibrary.Read("""
            { "interfaces": [
                { "name": "DDR3", "limits": { "single": { "ohms": 45 }, "groups": [{ "name": "Lane", "within": "5 ps", "from": "our own rules" }] } },
                { "name": "Fast", "like": "USB2", "limits": { "pair": { "within": "1 mm", "from": "us" } } }
            ] }
            """, InterfaceLibrary.Default);
        InterfaceLimits Asked(InterfaceLibrary library, TestNetlist list) => DesignInterfaces.Find(DesignIntent.Read(list), library)[0].Limits;
        // It goes before the guide of the chip as well, and nobody else is named for it. The rest stays as it was.
        var limits = Asked(own, Memory("XC7Z010-1CLG400C"));
        Assert.Equal((45.0, InterfaceLibrary.Unnamed), (limits.Single!.Ohms!.Value, limits.Single.From));
        Assert.Equal((80.0, "AMD UG933"), (limits.Pair!.Ohms!.Value, limits.Pair.From));
        Assert.Equal([("Lane", "5 ps", "our own rules"), ("Control", "10 ps", "AMD UG933")], limits.Groups.Select(g => (g.Name, g.Within!, g.From!)));
        Assert.Equal(InterfaceLibrary.Default.Kinds.Count + 1, own.Kinds.Count);
        // The list by itself will do.
        Assert.Equal(45, Asked(InterfaceLibrary.Read("""[{ "name": "DDR3", "limits": { "single": { "ohms": 45 } } }]""", InterfaceLibrary.Default), Memory("XC7Z010-1CLG400C")).Single!.Ohms);
        // One like another is told as that is, and here goes first.
        var fast = Assert.Single(DesignInterfaces.Find(DesignIntent.Read(Usb()), own));
        Assert.Equal(("Fast", 90.0, "TI SPRAAR7J", "1 mm", "us"), (fast.Name, fast.Limits.Pair!.Ohms!.Value, fast.Limits.Pair.From, fast.Limits.Pair.Within, fast.Limits.Pair.WithinFrom));
        Assert.Contains("other limits", Assert.Throws<FormatException>(() => InterfaceLibrary.Read("""{ "interfaces": [{ "name": "DDR3", "needs": ["DQ"] }] }""", InterfaceLibrary.Default)).Message, StringComparison.Ordinal);
        Assert.Throws<FormatException>(() => InterfaceLibrary.Read("""{ "interfaces": [{ "name": "X", "like": "Y" }] }""", InterfaceLibrary.Default));
    }

    [Fact]
    public void Every_limit_in_the_library_tells_where_it_is_from()
    {
        foreach (var kind in InterfaceLibrary.Default.Kinds)
        {
            var l = kind.Limits;
            Assert.All(new[] { l.Single?.From, l.Pair?.From, l.Pair?.WithinFrom, l.Longest?.From }.Zip(new[] { l.Single is not null, l.Pair is not null, l.Pair is not null, l.Longest is not null }), s => Assert.Equal(s.Second, s.First is { Length: > 0 }));
            Assert.All(l.Groups, g => Assert.True(g.From is { Length: > 0 } && g.Within is not null && g.Of.Count > 1));
            foreach (var a in kind.Hosts.Select(h => InterfaceLibrary.Build((kind.Data.Limits ?? new()).With(h.Limits))).Append(l))
                Assert.DoesNotContain(InterfaceLibrary.Unnamed, new[] { a.Single?.From, a.Pair?.From, a.Pair?.WithinFrom, a.Longest?.From }.Concat(a.Groups.Select(g => g.From)));
        }
    }
}
