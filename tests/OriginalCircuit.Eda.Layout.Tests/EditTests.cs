using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class EditTests
{
    private static Part Chip(TestBoard b, string name, double x, double y, string net1, string net2, params string[] path)
    {
        var part = b.AddPart(name, x, y, path).WithCourtyard(-1.5, -1, 1.5, 1);
        b.AddPad(part, net1, -0.8, 0, 0.8, 1).Designator = "1";
        b.AddPad(part, net2, 0.8, 0, 0.8, 1).Designator = "2";
        return part;
    }

    private static EditRun Run(TestBoard b, string edits, Action<IReadOnlyList<IPcbZone>>? pour = null) => BoardEdits.Parse(edits).Run(b, pour);

    private static bool Near(OriginalCircuit.Eda.Primitives.CoordPoint p, double x, double y) => Math.Abs(p.X.ToMm() - x) < 0.0001 && Math.Abs(p.Y.ToMm() - y) < 0.0001;

    // Two joined chips, 10 mm apart, with a via in the way of nothing.
    private static TestBoard TwoChips()
    {
        var b = new TestBoard(40, 40);
        Chip(b, "R1", 10, 10, "A", "B");
        Chip(b, "R2", 20, 10, "B", "C");
        b.CreateTrack(P(10.8, 10), P(19.2, 10), Mm(0.2), 1, "B");
        return b;
    }

    [Theory]
    [InlineData("{", "not JSON")]
    [InlineData("""[{"part": "R1"}]""", "Edit 1 has no \"do\"")]
    [InlineData("""[{"do": "fly"}]""", "there is no \"fly\"; there are move,")]
    [InlineData("""[{"do": "move", "part": "R1", "too": [1, 2]}]""", "Edit 1 (move) has no field \"too\"; it has part, to?")]
    [InlineData("""[{"do": "via", "net": "A"}]""", "Edit 1 (via) needs \"at\"")]
    [InlineData("""{"edits": [], "por": false}""", "\"por\" is not understood")]
    [InlineData("""{"edits": [], "layerUses": 2}""", "\"layerUses\" is not understood")]
    public void A_list_with_a_mistake_is_refused_before_anything_is_done(string json, string why) =>
        Assert.Contains(why, Assert.Throws<EditException>(() => BoardEdits.Parse(json)).Message);

    [Fact]
    public void What_opens_a_net_is_worse_and_what_joins_it_again_better()
    {
        var b = TwoChips();
        var run = Run(b, """[{"do": "delete", "nets": "B", "note": "to be laid again"}]""");
        Assert.True(run.IsComplete);
        Assert.Equal(Verdict.Worse, run.Change!.Verdict);
        Assert.Equal((ProblemKind.Unrouted, "B"), Assert.Single(run.Change.New.Select(p => (p.Kind, p.Subject))));
        var net = Assert.Single(run.Change.Nets);
        Assert.Equal(("B", 0, 1), (net.After.Net, net.Added, net.Removed));

        run = Run(b, """[{"do": "track", "points": ["R1.2", [15, 12], "R2.1"], "layer": "top"}]""");
        Assert.Equal(Verdict.Better, run.Change!.Verdict);
        Assert.Equal(2, b.TrackList.Count);
        Assert.All(b.TrackList, t => Assert.Equal(("B", Mm(0.2)), (t.NetName, t.Width)));
    }

    [Fact]
    public void A_track_takes_its_net_from_what_it_ends_on()
    {
        var b = TwoChips();
        b.CreateVia(P(15, 20), Mm(0.5), Mm(0.25), 1, 2, "C");
        Run(b, """[{"do": "track", "points": [[15, 20], [25, 20]], "layer": "bottom"}, {"do": "track", "points": [[25, 25], [25, 20]], "layer": "bottom"}]""");
        Assert.Equal(["B", "C", "C"], b.TrackList.Select(t => t.NetName));
        var run = Run(b, """[{"do": "track", "points": [[5, 30], [8, 30]], "layer": "bottom"}]""");
        Assert.False(run.IsComplete);
        Assert.Contains("neither end is on a pad, a via or a track", run.ToText());
    }

    [Theory]
    [InlineData("CK0", "CK0", true)]
    [InlineData("CK0", "ck0", true)]
    [InlineData("CK0", "CK", false)]
    [InlineData("CK0CK0", "CK0", false)]
    [InlineData("CK0", "CK0*", true)]
    [InlineData("CK0", "*0", true)]
    [InlineData("CK0", "C*0*0", false)]
    public void A_name_without_a_star_is_that_name(string text, string pattern, bool isLike) => Assert.Equal(isLike, EditArguments.Like(text, pattern));

    [Fact]
    public void Problems_are_the_same_under_another_name_of_their_layer()
    {
        var b = TwoChips();
        b.CreateTrack(P(5, 20), P(15, 20), Mm(0.2), 1, "A");
        b.CreateTrack(P(5, 20.3), P(15, 20.3), Mm(0.2), 1, "C");
        b.AddZone("C", 2, Box(1, 1, 5, 5));
        b.CreateZone([PcbOutlineEdge.Line(P(30, 30)), PcbOutlineEdge.Line(P(35, 30)), PcbOutlineEdge.Line(P(35, 35))], 1, "A", "EMPTY");
        var before = BoardReport.Of(b);
        Assert.Contains(before.Problems, p => p.Kind == ProblemKind.Clearance);
        Assert.Contains(before.Problems, p => p.Kind == ProblemKind.DeadEnd);
        Assert.Contains(before.Problems, p => p.Kind == ProblemKind.UnpouredZone);
        b.Rename(1, "Top Layer");
        b.Rename(2, "Bottom Layer");
        b.Rules[0] = b.Rules[0] with { Constraint = new PcbRuleConstraint.Clearance(Mm(0.2)) };
        var change = BoardComparison.Between(before, BoardReport.Of(b));
        Assert.Equal((0, 0, 0, 0), (change.New.Count, change.Gone.Count, change.Nets.Count, change.Zones.Count));
        Assert.Equal(Verdict.Same, change.Verdict);
    }

    // Two nets from left to right, with an area between that only one of them may go through.
    [Theory]
    [InlineData(""" "except": "CK" """)]
    [InlineData(""" "nets": ["CTRL"] """)]
    public void Nets_can_be_kept_out_of_an_area(string who)
    {
        var b = new TestBoard(40, 30, 4);
        foreach (var (net, y) in new[] { ("CK", 12.0), ("CTRL", 15) })
        {
            b.AddPad(net, 5, y, 0.5, 0.5);
            b.AddPad(net, 35, y, 0.5, 0.5);
        }
        b.AddPad("CTRL", 20, 14, 0.5, 0.5);
        var run = Run(b, $$"""[{"do": "keepOut", "area": [15, 5, 25, 20], {{who}}}, {"do": "route"}]""");
        Assert.Contains("Out of reach in it: pad", run.ToText());
        Assert.All(b.TrackList.Where(t => t.NetName == "CK"), t => Assert.Equal(P(0, 12).Y, t.Start.Y));
        // Its two pads outside are joined round the area, on no layer through it.
        Assert.Equal(2, BoardConnectivity.Find(b)["CTRL"].Count);
        Assert.All(b.TrackList.Where(t => t.NetName == "CTRL"), t => Assert.True(new[] { 0.0, 0.25, 0.5, 0.75, 1 }.All(k =>
            !(t.Start.X.ToMm() + (t.End.X - t.Start.X).ToMm() * k is > 15 and < 25 && t.Start.Y.ToMm() + (t.End.Y - t.Start.Y).ToMm() * k is > 5 and < 20))));
        Assert.DoesNotContain(b.ViaList, v => v.NetName == "CTRL" && v.Location.X.ToMm() is > 14.8 and < 25.2 && v.Location.Y.ToMm() is > 4.8 and < 20.2);
    }

    [Fact]
    public void A_fan_out_sets_no_via_in_an_area_its_net_is_kept_out_of()
    {
        // A chip's pad with room on its right only when the area there is open to it.
        List<double> Vias(string first)
        {
            var b = new TestBoard(20, 20, 4);
            var chip = b.AddPart("U1", 10, 10);
            b.AddPad(chip, "GND", 0, 0, 0.3, 0.3);
            b.AddPad("GND", 18, 18, 0.5, 0.5);
            b.AddZone("GND", 2, [(1, 1), (19, 1), (19, 19), (1, 19)]);
            var run = Run(b, $$"""[{{first}}{"do": "fanOut", "parts": "U1"}]""");
            Assert.True(run.IsComplete, run.ToText());
            return b.ViaList.Select(v => v.Location.X.ToMm()).ToList();
        }
        Assert.Single(Vias(""));
        Assert.Empty(Vias("""{"do": "keepOut", "area": [5, 5, 15, 15], "nets": "GND"}, """));
        Assert.True(Assert.Single(Vias("""{"do": "keepOut", "area": [5, 5, 10.2, 15], "nets": "GND"}, """)) > 10.2);
        // Nor one in the pad itself.
        var grid = new TestBoard(20, 20, 4);
        var part = grid.AddPart("U1", 10, 10);
        grid.AddPad(part, "GND", 0, 0, 0.6, 0.6);
        grid.AddPad("GND", 18, 18, 0.5, 0.5);
        grid.AddZone("GND", 2, [(1, 1), (19, 1), (19, 19), (1, 19)]);
        var options = new FanOutOptions { ViaInPad = ViaInPad.Freely };
        Assert.True(Assert.Single(FanOut.Plan(grid, part, options).Vias).TouchesPad);
        Assert.Empty(FanOut.Plan(grid, part, options with { Areas = [new RoutingArea([P(5, 5), P(15, 5), P(15, 15), P(5, 15)], double.PositiveInfinity)] }).Vias);
    }

    [Fact]
    public void A_layer_can_be_kept_for_some_nets()
    {
        var b = new TestBoard(40, 30, 4);
        for (var i = 0; i < 6; i++)
        {
            b.AddPad($"D{i}", 5, 8 + i, 0.5, 0.5);
            b.AddPad($"D{i}", 35, 13 - i, 0.5, 0.5);         // the other way round: they have to cross
        }
        b.AddPad("CK0", 5, 20, 0.5, 0.5);
        b.AddPad("CK0", 35, 20, 0.5, 0.5);
        var run = Run(b, """[{"do": "keepOut", "layers": ["L2", "L3"], "except": "CK*"}, {"do": "route", "nets": "CK*", "layers": "L2"}, {"do": "route"}]""");
        Assert.True(run.IsComplete, run.ToText());
        Assert.All(BoardConnectivity.Find(b), n => Assert.Single(n.Value));
        Assert.All(b.TrackList.Where(t => t.NetName![0] == 'D'), t => Assert.Contains(t.Layer, (int[])[1, 4]));
        Assert.Contains(b.TrackList, t => t is { NetName: "CK0", Layer: 2 });
        Assert.Contains("needs an \"area\"", Run(b, """[{"do": "keepOut", "nets": "D1"}]""").ToText());
    }

    [Fact]
    public void A_hole_without_a_number_goes_by_its_part()
    {
        var b = TwoChips();
        var part = b.AddPart("J1", 30, 30, []);
        b.AddPad(part, "", 0, 0, 0, 0, 1, plated: false).Designator = "";
        b.CreateTrack(P(25, 30.55), P(35, 30.55), Mm(0.2), 1, "B");
        Assert.Contains(BoardReport.Of(b).Problems, p => p.Kind is ProblemKind.Clearance or ProblemKind.Short && p.Message.Contains("J1, hole without a number"));
    }

    // A chip whose capacitor stands far off, on four layers.
    private static (TestBoard Board, DesignIntent Intent) FarCapacitor()
    {
        var b = new TestBoard(60, 40, 4);
        var chip = b.AddPart("IC1", 12, 20).WithCourtyard(-3, -3, 3, 3);
        foreach (var (net, i) in new[] { "+3V3", "GND", "A0", "A1", "A2", "A3", "A4", "A5", "A6", "A7" }.Select((n, i) => (n, i))) b.AddPad(chip, net, i < 5 ? -2.4 : 2.4, 2 - i % 5, 0.8, 0.5);
        Chip(b, "C1", 40, 20, "+3V3", "GND");
        b.AddPad("A7", 50, 10);
        b.AddPad("+3V3", 50, 14);
        b.AddPad("GND", 50, 17);
        var list = new TestNetlist().With("IC1").With("C1", "100 nF").Wire("*+3V3", "IC1.1 C1.1").Wire("*GND", "IC1.2 C1.2").Wire("A0", "IC1.3");
        return (b, DesignIntent.Read(list));
    }

    [Fact]
    public void Parts_are_placed_by_the_schematics_and_the_power_copper_laid_out_before_routing()
    {
        var (b, intent) = FarCapacitor();
        void Pour(IReadOnlyList<IPcbZone> zones)
        {
            b.Poured.RemoveAll(s => zones.Contains(s.Zone));
            foreach (var z in zones) b.Poured.Add(new PcbCopperShape(new object(), PcbScopeTest.Zone, z.Layers[0], z.NetName) { Areas = [new PcbCopperArea(z.Outline.Select(e => e.Start).ToList(), [])], Zone = z });
        }
        var run = BoardEdits.Parse("""{"layerUses": {"L2": "ground", "3": "power"}, "edits": [{"do": "place"}, {"do": "power", "flood": false}, {"do": "route", "viaInPad": "freely", "finish": true}]}""").Run(b, Pour, intent);
        Assert.True(run.IsComplete, run.ToText());
        Assert.Contains("1 parts moved", run.Edits[0].Message);
        Assert.Contains(run.Edits[0].Notes, n => n.StartsWith("C1: ", StringComparison.Ordinal) && n.Contains("IC1.1"));
        Assert.True(b.PartList.Single(p => p.Designator == "C1").Location.X.ToMm() < 18);
        Assert.Contains(run.Edits[1].Notes, n => n.StartsWith("Ground on L2: GND", StringComparison.Ordinal));
        Assert.Contains(run.Edits[1].Notes, n => n.StartsWith("Supply on L3: +3V3", StringComparison.Ordinal));
        Assert.Contains("all is joined", run.Edits[2].Message);
        Assert.Contains("return vias", run.Edits[2].Message);
        Assert.Contains(run.Edits[2].Notes, n => n.Contains("filled and capped"));
        Assert.Empty(ClearanceCheck.Run(b).Where(v => v.First is not IPcbZone && v.Second is not IPcbZone && !v.Description.Contains("zone")).Select(v => v.Description));     // this pour cuts nothing out
    }

    [Theory]
    [InlineData("""{"layerUses": {"L9": "ground"}, "edits": []}""", "there is no copper layer")]
    [InlineData("""{"layerUses": {"L2": "earth"}, "edits": []}""", "one of signal, highspeed, ground, power")]
    public void What_a_layer_is_for_has_to_make_sense(string json, string why) => Assert.Contains(why, Assert.Throws<EditException>(() => BoardEdits.Parse(json).Run(FarCapacitor().Board)).Message);

    [Fact]
    public void Without_schematics_placing_says_that_it_guesses_and_only_named_parts_move()
    {
        var (b, intent) = FarCapacitor();
        Assert.Contains(Run(b, """[{"do": "place"}]""").Edits[0].Notes, n => n.Contains("No schematics"));
        var run = BoardEdits.Parse("""[{"do": "place", "parts": "IC1"}]""").Run(b, null, intent);
        Assert.Equal(40, b.PartList.Single(p => p.Designator == "C1").Location.X.ToMm(), 3);
        Assert.True(run.IsComplete);
    }

    [Fact]
    public void Taking_up_the_routing_leaves_the_vias_that_lead_a_parts_heat()
    {
        var b = TwoChips();
        b.AddPad(b.PartList[0], "GND", 0, -3, 3, 3);
        b.CreateVia(P(10, 7), Mm(0.5), Mm(0.25), 1, 2, "GND");
        b.CreateVia(P(15, 10), Mm(0.5), Mm(0.25), 1, 2, "B");
        var run = Run(b, """[{"do": "unroute"}]""");
        Assert.Contains("took up 1 tracks and 1 vias", run.Edits[0].Message);
        Assert.Equal("GND", Assert.Single(b.ViaList).NetName);
    }

    [Fact]
    public void Vias_have_the_copper_round_their_holes_that_a_rule_asks_for()
    {
        var b = TwoChips();
        foreach (var layer in new[] { 1, 2 }) b.AddZone("C", layer, Box(24, 24, 33, 33));
        b.Rules.Add(new PcbDesignRule("Ring", new PcbRuleConstraint.AnnularRing(Mm(0.2)), new PcbRuleScope.All()) { Priority = 9 });
        var run = Run(b, """[{"do": "via", "at": [15, 15], "net": "A"}, {"do": "stitch", "area": [25, 25, 32, 32], "net": "C", "count": 2}, {"do": "fanOut", "parts": "R1"}]""");
        Assert.True(run.IsComplete, run.ToText());
        Assert.True(b.ViaList.Count >= 3, run.ToText());
        Assert.All(b.ViaList, v => Assert.True((v.Diameter - v.HoleSize).ToMm() / 2 > 0.1999, $"{v.NetName} {v.Diameter.ToMm()} {v.HoleSize.ToMm()}"));
    }

    [Fact]
    public void Power_copper_takes_the_place_of_zones_only_when_asked()
    {
        var (b, intent) = FarCapacitor();
        b.AddZone("GND", 2, Box(1, 1, 30, 39));
        var kept = BoardEdits.Parse("""{"edits": [{"do": "power", "flood": false}], "pour": false}""").Run(b, null, intent).Edits[0];
        Assert.DoesNotContain("in place of", kept.Message);
        Assert.Contains(kept.Notes, n => n.Contains("usual from the top down is signal, ground, power, signal"));
        Assert.Contains(b.ZoneList, z => z.Outline.Max(e => e.Start.X.ToMm()) < 31 && z.NetName == "GND");
        Assert.Contains("in place of", BoardEdits.Parse("""{"edits": [{"do": "power", "flood": false, "replace": true}], "pour": false}""").Run(b, null, intent).Edits[0].Message);
        Assert.DoesNotContain(b.ZoneList, z => z.Outline.Max(e => e.Start.X.ToMm()) < 31 && z.NetName == "GND");
    }

    [Fact]
    public void An_edit_that_cannot_be_done_stops_the_list_and_says_why()
    {
        var run = Run(TwoChips(), """[{"do": "move", "part": "R1", "by": [0, 1]}, {"do": "move", "part": "R", "by": [0, 1]}, {"do": "deadEnds"}]""");
        Assert.False(run.IsComplete);
        Assert.Equal([true, false], run.Edits.Select(e => e.Done));
        Assert.Contains("no part R; there is R1, R2", run.Edits[1].Message);
    }

    [Fact]
    public void A_via_moves_with_the_ends_of_its_tracks()
    {
        var b = TwoChips();
        b.CreateVia(P(20, 20), Mm(0.5), Mm(0.25), 1, 2, "B");
        b.CreateTrack(P(19.2, 10), P(20.05, 20), Mm(0.2), 1, "B");    // a little beside its centre
        b.CreateTrack(P(20, 20), P(25, 20), Mm(0.2), 2, "B");
        var run = Run(b, """[{"do": "moveVia", "at": [20.1, 20], "by": [1, 0.5]}]""");
        Assert.Empty(run.Edits[0].Notes);
        Assert.Equal(P(21, 20.5), Assert.Single(b.ViaList).Location);
        Assert.Equal(P(21, 20.5), b.TrackList[1].End);
        Assert.Equal(P(21, 20.5), b.TrackList[2].Start);
        Assert.Equal(P(25, 20), b.TrackList[2].End);
        Assert.Contains(run.Change!.Gone, p => p.Kind == ProblemKind.OffCentre);
    }

    [Fact]
    public void A_via_in_the_way_is_told_of_with_the_nearest_clear_place_and_goes_there_when_asked_to_fit()
    {
        var b = TwoChips();
        b.CreateTrack(P(5, 30), P(35, 30), Mm(0.2), 1, "C");
        var run = Run(b, """[{"do": "via", "at": [20, 30.3], "net": "B"}]""");
        Assert.Contains("mm from track (C) on L1, not 0.15 (Clearance)", run.Edits[0].Notes[0]);
        Assert.StartsWith("the nearest place that is clear is (20, 30.5", run.Edits[0].Notes[1]);
        Assert.Equal(P(20, 30.3), Assert.Single(b.ViaList).Location);

        run = Run(b, """[{"do": "delete", "at": [20, 30.3], "nets": "B", "kinds": "via"}, {"do": "via", "at": [20, 30.3], "net": "B", "fit": 0.5}]""");
        Assert.True(run.IsComplete);
        Assert.InRange(Assert.Single(b.ViaList).Location.Y.ToMm(), 30.499, 30.55);
        Assert.Equal(0, run.Change!.After.Count(ProblemKind.Clearance));
    }

    [Fact]
    public void New_vias_are_covered_as_the_board_says_or_the_edit_and_others_than_before_are_told_of()
    {
        var b = new TestBoard(20, 10) { TentsVias = true };
        b.AddPad("A", 2, 5);
        b.CreateVia(P(10, 5), Mm(0.5), Mm(0.25), 1, 2, "A");

        var usual = Run(b, """[{ "do": "via", "at": [4, 5], "net": "A" }]""");
        var others = Run(b, """[{ "do": "via", "at": [6, 5], "net": "A", "cover": false }, { "do": "via", "at": [8, 5], "net": "A", "cover": "top" }]""");

        Assert.Equal([(true, true), (true, true), (false, false), (true, false)], b.ViaList.Select(v => (v.IsTentedTop, v.IsTentedBottom)));
        Assert.Empty(usual.Change!.OtherwiseCovered);
        Assert.DoesNotContain("Warning", usual.ToText());
        Assert.Equal(2, others.Change!.OtherwiseCovered.Count);
        Assert.Contains("Warning: 1 new or changed via is open on both sides, and 2 of the 2 vias before were covered with solder mask: A at (6, 5)", others.ToText());
        Assert.Contains("true, false", Assert.Throws<EditException>(() => new EditArguments(System.Text.Json.JsonDocument.Parse("""{ "cover": 1 }""").RootElement, b).Cover("cover")).Message);
    }

    [Fact]
    public void A_part_that_hits_another_can_take_the_nearest_place_that_fits()
    {
        var b = TwoChips();
        var run = Run(b, """[{"do": "move", "part": "R1", "to": [20, 11.5]}]""");
        Assert.Contains(run.Edits[0].Notes, n => n.Contains("The courtyards of R1 and R2 overlap by 0.5 mm"));
        Assert.Contains(run.Edits[0].Notes, n => n.StartsWith("the nearest place where it hits nothing is (20, 12", StringComparison.Ordinal));
        run = Run(b, """[{"do": "move", "part": "R1", "to": [20, 11.5], "fit": 2}]""");
        Assert.Empty(run.Edits[0].Notes);
        Assert.InRange(b.PartList[0].Location.Y.ToMm(), 11.999, 12.1);
        Assert.Empty(new BoardPlacement(b).Check());
    }

    [Fact]
    public void Taking_up_needs_a_net_an_area_or_a_place_and_an_area_takes_what_is_wholly_in_it()
    {
        var b = TwoChips();
        b.CreateTrack(P(5, 30), P(8, 30), Mm(0.2), 1, "C");
        b.CreateTrack(P(5, 30), P(35, 30), Mm(0.2), 2, "C");
        Assert.Contains("needs", Run(b, """[{"do": "delete", "kinds": "track"}]""").Edits[0].Message);
        Run(b, """[{"do": "delete", "area": [4, 29, 9, 31]}]""");
        Assert.Equal(2, b.TrackList.Count);
        Run(b, """[{"do": "delete", "area": [4, 29, 9, 31], "touching": true}]""");
        Assert.Equal("B", Assert.Single(b.TrackList).NetName);
    }

    [Fact]
    public void Only_the_zones_round_what_has_changed_are_poured_and_only_once()
    {
        var b = TwoChips();
        var near = b.AddZone("C", 1, Box(5, 5, 25, 15));
        var under = b.AddZone("C", 2, Box(5, 5, 25, 15));
        var far = b.AddZone("C", 1, Box(5, 25, 25, 35));
        var poured = new List<IPcbZone>();
        var run = Run(b, """[{"do": "delete", "nets": "B"}, {"do": "track", "points": ["R1.2", "R2.1"], "layer": 1}, {"do": "pour"}]""", poured.AddRange);
        Assert.Equal([near], poured);
        Assert.Equal(3, run.Edits.Count);

        poured.Clear();
        Run(b, """[{"do": "via", "at": [15, 8], "net": "B"}]""", poured.AddRange);      // on both layers
        Assert.Equal([near, under], poured);
        poured.Clear();
        Run(b, """{"edits": [{"do": "via", "at": [15, 30], "net": "B"}], "pour": false}""", poured.AddRange);
        Assert.Empty(poured);
        Assert.Contains(far, b.Zones);
    }

    [Fact]
    public void A_zone_given_another_edge_keeps_its_name_and_order()
    {
        var b = TwoChips();
        b.CreateZone(Box(5, 25, 25, 35).Select(p => PcbOutlineEdge.Line(P(p.Item1, p.Item2))).ToList(), 1, "C", "C_POUR", 7);
        var run = Run(b, """[{"do": "changeZone", "name": "C_POUR", "outline": [5, 25, 15, 35]}]""");
        Assert.True(run.IsComplete);
        var zone = Assert.Single(b.Zones);
        Assert.Equal(("C_POUR", "C", 7), (zone.Name, zone.NetName, zone.PourOrder));
        Assert.Equal(15, zone.Outline.Max(e => e.Start.X.ToMm()), 3);
        Run(b, """[{"do": "deleteZone", "name": "C_POUR"}]""");
        Assert.Empty(b.Zones);
    }

    [Fact]
    public void Rules_and_pad_nets_can_be_changed_and_the_change_is_told()
    {
        var b = TwoChips();
        var run = Run(b, """[{"do": "rule", "name": "Width", "width": [0.3, 0.3, 1]}, {"do": "addRule", "name": "Wide", "nets": "B", "clearance": 0.4}, {"do": "padNet", "pad": "R1.1", "net": "C"}]""");
        Assert.True(run.IsComplete);
        Assert.Equal(["Wide", "Width"], run.Change!.Rules.Select(r => r.Rule).Order());
        Assert.Contains(run.Change.New, p => p.Kind == ProblemKind.Width && p.Message.Contains("under 0.3"));
        Assert.Equal("C", b.PartList[0].Pads[0].NetName);
        Assert.Contains("none of the fields", Run(b, """[{"do": "rule", "name": "Width", "clearance": 0.3}]""").Edits[0].Message);
    }

    [Fact]
    public void Taking_up_what_is_not_there_does_not_stop_a_list()
    {
        var b = TwoChips();
        Run(b, """[{"do": "delete", "nets": "B"}]""");
        var again = Run(b, """[{"do": "delete", "nets": "B"}, {"do": "track", "points": ["R1.2", "R2.1"], "layer": 1}]""");
        Assert.True(again.IsComplete);
        Assert.Equal(["nothing", "nothing is there to take up"], [again.Edits[0].Message, .. again.Edits[0].Notes]);
        Assert.NotEmpty(b.TrackList);
    }

    [Fact]
    public void A_rule_can_give_vias_a_range_of_sizes()
    {
        var b = TwoChips();
        b.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.ViaSize);
        Assert.Contains("both", Run(b, """[{"do": "addRule", "name": "Small vias", "diameter": 0.4}]""").Edits[0].Message);
        Assert.True(Run(b, """[{"do": "addRule", "name": "Small vias", "diameter": 0.4, "hole": 0.2}]""").IsComplete);
        Assert.True(Run(b, """[{"do": "rule", "name": "Small vias", "diameter": [0.3, 0.5, 1]}]""").IsComplete);
        var size = Assert.IsType<PcbRuleConstraint.ViaSize>(b.DesignRules.Single(r => r.Name == "Small vias").Constraint);
        Assert.Equal((Mm(0.3), Mm(0.5), Mm(1)), (size.Diameter.Min, size.Diameter.Preferred, size.Diameter.Max));
        Assert.Equal(Mm(0.2), size.Hole.Preferred);
    }

    [Fact]
    public void Routing_joins_what_is_open()
    {
        var b = TwoChips();
        b.TrackList.Clear();
        var run = Run(b, """[{"do": "route", "nets": "B"}]""");
        Assert.Contains("all is joined", run.Edits[0].Message);
        Assert.Equal(Verdict.Better, run.Change!.Verdict);
    }

    // Two channels of one sheet: R and C each, the second as yet unrouted and with its C elsewhere.
    private static TestBoard Channels()
    {
        var b = new TestBoard(60, 40);
        Chip(b, "R1_A", 10, 10, "IN_A", "MID_A", "ROOMA", "IDR");
        Chip(b, "C1_A", 15, 10, "MID_A", "GND", "ROOMA", "IDC");
        Chip(b, "R1_B", 30, 10, "IN_B", "MID_B", "ROOMB", "IDR");
        Chip(b, "C1_B", 35, 14, "MID_B", "GND", "ROOMB", "IDC");
        b.CreateTrack(P(10.8, 10), P(14.2, 10), Mm(0.2), 1, "MID_A");
        b.CreateVia(P(15.8, 11.5), Mm(0.5), Mm(0.25), 1, 2, "GND");
        b.CreateTrack(P(15.8, 10), P(15.8, 11.5), Mm(0.2), 1, "GND");
        return b;
    }

    [Fact]
    public void The_channels_of_a_board_are_found_and_named()
    {
        var set = Assert.Single(BoardChannels.Find(Channels()));
        Assert.Equal(["A", "B"], set.Channels.Select(c => c.Name));
        Assert.All(set.Channels, c => Assert.Equal(2, c.Parts.Count));
        Assert.Equal("B", BoardChannels.Named([set], "C1_B")!.Value.Channel.Name);
    }

    [Fact]
    public void A_channel_is_laid_out_like_another_with_its_own_nets_and_shared_ones_kept()
    {
        var b = Channels();
        var run = Run(b, """[{"do": "copyChannel", "from": "A", "to": "B", "anchor": "R1_A"}]""");
        Assert.True(run.IsComplete, run.ToText());
        Assert.True(Near(b.PartList[3].Location, 35, 10));
        Assert.Contains(b.TrackList, t => t.NetName == "MID_B" && Near(t.Start, 30.8, 10) && Near(t.End, 34.2, 10));
        Assert.Contains(b.ViaList, v => v.NetName == "GND" && Near(v.Location, 35.8, 11.5));
        Assert.Equal(["C1_B"], run.Change!.Parts.Select(p => p.Part));
        Assert.Contains(run.Change.Gone, p => p.Subject == "MID_B");

        // Once is enough: the second time there is nothing left to do.
        run = Run(b, """[{"do": "copyChannel", "from": "A"}]""");
        Assert.Contains("B: alike already", run.Edits[0].Notes);
        Assert.Empty(run.Change!.Nets);
    }

    [Fact]
    public void What_a_copied_channel_would_hit_is_told_where_it_is()
    {
        var b = Channels();
        b.CreateTrack(P(32, 5), P(32, 20), Mm(0.2), 1, "IN_A");
        var run = Run(b, """[{"do": "copyChannel", "from": "A", "to": "B", "anchor": "R1_A"}]""");
        Assert.Contains(run.Edits[0].Notes, n => n.StartsWith("B: ", StringComparison.Ordinal) && n.Contains("(MID_B)") && n.Contains("track (IN_A)") && n.Contains("at (32"));
        Assert.Equal(Verdict.Mixed, run.Change!.Verdict);
    }

    [Fact]
    public void Several_problems_alike_are_counted_and_not_taken_for_one()
    {
        var b = TwoChips();
        b.CreateTrack(P(5, 30), P(8, 30), Mm(0.1), 1, "C");
        var before = BoardReport.Of(b);
        b.CreateTrack(P(5, 33), P(8, 33), Mm(0.1), 1, "C");
        var change = BoardComparison.Between(before, BoardReport.Of(b));
        var width = Assert.Single(change.New, p => p.Kind == ProblemKind.Width);
        Assert.Equal(33, width.At!.Value.Y.ToMm(), 3);
        Assert.Equal((1, 2), (change.Before.Count(ProblemKind.Width), change.After.Count(ProblemKind.Width)));
    }

    [Fact]
    public void Drills_and_rings_are_held_to_their_rules()
    {
        var b = new TestBoard(40, 40);
        b.CreateVia(P(10, 10), Mm(0.4), Mm(0.25), 1, 2, "A");      // copper under 0.5
        b.CreateVia(P(20, 10), Mm(0.6), Mm(0.25), 1, 2, "A");
        b.CreateVia(P(30, 10), Mm(0.6), Mm(0.25), 1, 2, "A");
        b.CreateVia(P(30.3, 10), Mm(0.6), Mm(0.25), 1, 2, "A");    // 0.05 between the holes
        b.CreateTrack(P(39.8, 5), P(39.8, 20), Mm(0.2), 1, "A");   // 0.1 from the edge
        b.Rules.Add(new PcbDesignRule("Holes", new PcbRuleConstraint.HoleToHole(Mm(0.2)), new PcbRuleScope.All()));
        var found = RuleCheck.Run(b).Select(f => f.Kind).Order().ToList();
        Assert.Equal(new[] { RuleFindingKind.ViaSize, RuleFindingKind.HoleToHole, RuleFindingKind.EdgeClearance }.Order(), found);
    }
}
