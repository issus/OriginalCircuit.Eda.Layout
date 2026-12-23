using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class PowerTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(5.0)]
    public void A_net_known_to_carry_much_gets_tracks_to_match_between_its_large_pads(double? amperes)
    {
        var b = new TestBoard(60, 40);
        b.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.TrackWidth);
        b.Rules.Add(new PcbDesignRule("Width", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.1), Mm(0.2), Mm(5))), new PcbRuleScope.All()));
        b.AddPad(b.AddPart("J1", 5, 20), "OUT", 0, 0, 4, 4, 1.5);
        b.AddPad(b.AddPart("J2", 50, 20), "OUT", 0, 0, 4, 4, 1.5);
        b.AddPad(b.AddPart("R1", 30, 28), "OUT", 0, 0, 0.5, 0.5);      // only to be told how high it is
        b.AddPad("OTHER", 27, 5); b.AddPad("OTHER", 27, 35);
        var run = BoardEdits.Parse("{" + (amperes is null ? "" : $"\"currents\": {{\"OUT\": {amperes}}}, ") + "\"edits\": [{\"do\": \"route\"}]}").Run(b);
        Assert.True(run.IsComplete, run.ToText());
        Assert.Empty(ClearanceCheck.Run(b));
        Assert.Single(BoardConnectivity.Find(b)["OUT"]);
        Assert.Equal(amperes is not null, b.TrackList.Where(t => t.NetName == "OUT").Max(t => t.Width) > Mm(2));
        Assert.All(b.TrackList.Where(t => t.NetName == "OTHER"), t => Assert.Equal(Mm(0.2), t.Width));
        if (amperes is null) return;
        // All the way, whatever else crosses it.
        Assert.True(b.TrackList.Where(t => t.NetName == "OUT" && t.Width > Mm(2)).Sum(t => double.Hypot((t.End.X - t.Start.X).ToMm(), (t.End.Y - t.Start.Y).ToMm())) > 38, run.ToText());
        Assert.All(CurrentCheck.Run(b, "OUT", 5, b.PadList[0..1], b.PadList[1..2]), p => Assert.True(p.IsEnough, p.Capacity.ToString()));
    }

    [Theory]
    [InlineData(false, 0.3)]      // the least that carries it
    [InlineData(true, 0.2)]       // no room for any larger
    public void A_via_too_thin_for_a_known_current_gets_a_larger_hole_where_there_is_room(bool crowded, double expected)
    {
        var b = new TestBoard(30, 20);
        b.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.TrackWidth or PcbRuleConstraint.ViaSize);
        b.Rules.Add(new PcbDesignRule("Width", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.1), Mm(0.2), Mm(5))), new PcbRuleScope.All()));
        b.Rules.Add(new PcbDesignRule("Vias", new PcbRuleConstraint.ViaSize(new PcbValueRange(Mm(0.4), Mm(0.4), Mm(1)), new PcbValueRange(Mm(0.2), Mm(0.2), Mm(0.6))), new PcbRuleScope.All()));
        b.AddPad(b.AddPart("J1", 5, 10), "OUT", 0, 0, 1, 1);
        b.AddPad(b.AddPart("J2", 25, 10), "OUT", 0, 0, 1, 1);
        // Nothing but a via gets it over this and back.
        b.CreateTrack(P(15, 0.5), P(15, 19.5), Mm(0.2), 1, "WALL");
        void Route(double? amperes) => Autorouter.RouteAndPour(b, () => { }, new RoutingOptions { Nets = ["OUT"], Amperes = n => n == "OUT" ? amperes : null });
        if (crowded)
        {
            // Where the vias go when nobody tells of a current, with others as near them as may be.
            Route(null);
            foreach (var v in b.ViaList.ToList()) { b.CreateVia(v.Location + new CoordPoint(Mm(0), Mm(0.605)), Mm(0.4), Mm(0.2), 1, 32, "NEAR"); }
            Assert.NotEmpty(b.ViaList);
            foreach (var t in b.TrackList.Where(t => t.NetName == "OUT").ToList()) b.RemoveTrack(t);
            foreach (var v in b.ViaList.Where(v => v.NetName == "OUT").ToList()) b.RemoveVia(v);
        }
        Route(1.4);
        Assert.Single(BoardConnectivity.Find(b)["OUT"]);
        Assert.Empty(ClearanceCheck.Run(b));
        var vias = b.ViaList.Where(v => v.NetName == "OUT").ToList();
        Assert.NotEmpty(vias);
        if (!crowded) Assert.All(vias, v => Assert.Equal((Mm(expected), Mm(expected + 0.2)), (v.HoleSize, v.Diameter)));
    }

    [Fact]
    public void Where_one_via_does_not_carry_what_the_track_does_others_stand_beside_it_within_the_track()
    {
        var b = new TestBoard(40, 30);
        b.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.TrackWidth or PcbRuleConstraint.ViaSize);
        b.Rules.Add(new PcbDesignRule("Width", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.1), Mm(0.2), Mm(5))), new PcbRuleScope.All()));
        b.Rules.Add(new PcbDesignRule("Vias", new PcbRuleConstraint.ViaSize(new PcbValueRange(Mm(0.45), Mm(0.45), Mm(1)), new PcbValueRange(Mm(0.2), Mm(0.2), Mm(0.6))), new PcbRuleScope.All()));
        b.AddPad(b.AddPart("J1", 5, 15), "OUT", 0, 0, 2, 2);
        b.AddPad(b.AddPart("J2", 35, 15), "OUT", 0, 0, 2, 2);
        b.CreateTrack(P(20, 0.5), P(20, 29.5), Mm(0.2), 1, "WALL");
        Autorouter.RouteAndPour(b, () => { }, new RoutingOptions { Amperes = n => n == "OUT" ? 3.5 : null });
        Assert.Empty(ClearanceCheck.Run(b));
        var tracks = b.TrackList.Where(t => t.NetName == "OUT").ToList();
        var vias = b.ViaList.Where(v => v.NetName == "OUT").ToList();
        // That takes four of these at each end, and those are where the track is.
        Assert.InRange(vias.Count, 7, 10);
        Assert.All(vias, v => Assert.Contains(tracks, t => t.Layer == 2 && CopperShape.SegmentDistance(Pt.Of(v.Location), Pt.Of(v.Location), Pt.Of(t.Start), Pt.Of(t.End)).D + v.Diameter.ToRaw() / 2.0 <= t.Width.ToRaw() / 2.0 + 10));
        Assert.All(CurrentCheck.Run(b, "OUT", 3.5), p => Assert.True(p.IsEnough, $"{p.Capacity} A: {string.Join("; ", p.Limits.Select(l => l.Description))}"));
    }

    [Theory]
    [InlineData("NONE", 1, "NONE")]
    [InlineData("OUT", 0, "more than nothing")]
    public void A_current_that_cannot_be_checked_is_told_before_anything_is_done(string net, double amperes, string expected)
    {
        var b = new TestBoard(20, 20);
        b.AddPad(b.AddPart("J1", 5, 10), "OUT", 0, 0, 1, 1);
        var edits = BoardEdits.Parse($"{{\"currents\": {{\"{net}\": {amperes}}}, \"edits\": []}}");
        Assert.Contains(expected, Assert.Throws<EditException>(() => edits.Run(b)).Message);
    }

    [Fact]
    public void A_thermal_pad_is_filled_with_vias_and_refusals_are_explained()
    {
        var b = new TestBoard(40, 40);
        b.AddZone("GND", 2, Box(1, 1, 39, 39));
        var pad = b.AddPad(b.AddPart("U1", 20, 20), "GND", 0, 0, 5, 5);
        b.CreateTrack(P(10, 20), P(30, 20), Mm(0.2), 2, "SIG");
        var result = new ViaStitcher(b).Stitch(pad, new StitchOptions { Pitch = Mm(1) });
        // Five by five at this pitch would have a row on the track: the four rows between do not.
        Assert.Equal(20, result.Vias.Count);
        Assert.All(result.Vias, v => Assert.True(Math.Abs(v.Location.Y.ToMm() - 20) > 0.45));
        Assert.Empty(result.Refused);
        result.Apply(b);
        Assert.DoesNotContain(ClearanceCheck.Run(b), v => v.First is IPcbVia || v.Second is IPcbVia && v.First is IPcbTrack);
    }

    [Fact]
    public void Stitching_gives_a_reason_for_each_place()
    {
        var b = new TestBoard(40, 40);
        b.AddZone("GND", 1, Box(1, 1, 39, 39));
        b.AddZone("GND", 2, Box(1, 1, 20, 39));
        b.AddPad("X", 10, 10, 1, 1);
        b.AddPad("GND", 14, 10, 0.5, 0.5);
        var stitcher = new ViaStitcher(b);
        CoordPoint[] Round(double x, double y) => [P(x - 0.3, y - 0.3), P(x + 0.3, y - 0.3), P(x + 0.3, y + 0.3), P(x - 0.3, y + 0.3)];
        string Why(double x, double y) => stitcher.Stitch(Round(x, y), "GND", new StitchOptions { Pitch = Mm(5) }).Refused.Single(r => r.Location == P(x, y)).Reason;
        Assert.Contains("mm from", Why(10, 10));
        Assert.Contains("solder", Why(14, 10));
        Assert.Contains("one layer only", Why(30, 30));
        Assert.Single(stitcher.Stitch(Round(5, 5), "GND").Vias);
        // Another at the same place would be on the one placed before.
        b.Rules.Add(new PcbDesignRule("Holes", new PcbRuleConstraint.HoleToHole(Mm(0.25)), new PcbRuleScope.All()));
        var second = new ViaStitcher(b);
        Assert.Single(second.Stitch(Round(5, 5), "GND", new StitchOptions { Pitch = Mm(5) }).Vias);
        Assert.Empty(second.Stitch(Round(5, 5), "GND", new StitchOptions { Pitch = Mm(5) }).Vias);
        Assert.Equal(3, stitcher.Stitch([P(2, 20), P(12, 20), P(12, 30), P(2, 30)], "GND", new StitchOptions { Count = 3 }).Vias.Count);
    }

    [Fact]
    public void A_ground_via_goes_beside_a_signal_that_changes_its_reference()
    {
        var b = new TestBoard(40, 40, 4);
        b.PairList.Add(new Pair("D", "D_P", "D_N"));
        b.AddZone("GND", 2, Box(1, 1, 39, 39));
        b.AddZone("GND", 3, Box(1, 1, 39, 39));
        for (var i = 0; i < 3; i++) b.AddPad("GND", 35, 5 + i * 3, 1, 1, All, 0.5);
        foreach (var (net, y) in new[] { ("D_P", 20.0), ("D_N", 20.8), ("SLOW", 30.0) })
        {
            b.AddPad(net, 5, y, 0.4, 0.4);
            b.AddPad(net, 30, y, 0.4, 0.4, 4);
            b.CreateTrack(P(5, y), P(15, y), Mm(0.15), 1, net);
            b.CreateVia(P(15, y), Mm(0.5), Mm(0.25), 1, 4, net);
            b.CreateTrack(P(15, y), P(30, y), Mm(0.15), 4, net);
        }
        var before = Assert.Single(RoutingReview.Of(b).Remarks, r => r.Kind == RoutingFlaw.NoReturnVia);
        Assert.Contains("at 15.0,20", before.Message);
        var result = new ViaStitcher(b).ReturnVias();
        // One does for both nets of the pair; the net without an impedance is left alone.
        var via = Assert.Single(result.Vias);
        Assert.Equal("GND", via.NetName);
        Assert.InRange(Math.Sqrt(Math.Pow(via.Location.X.ToMm() - 15, 2) + Math.Pow(via.Location.Y.ToMm() - 20.8, 2)), 0.5, 1.5);
        result.Apply(b);
        Assert.Empty(new ViaStitcher(b).ReturnVias().Vias);
        Assert.DoesNotContain(RoutingReview.Of(b).Remarks, r => r.Kind == RoutingFlaw.NoReturnVia);
    }

    [Fact]
    public void Finishing_adds_return_vias_and_matches_lengths_out_of_the_supplies_areas()
    {
        var b = new TestBoard(60, 40, 4);
        b.AddZone("GND", 2, Box(1, 1, 59, 39));
        b.AddZone("GND", 3, Box(1, 1, 59, 39));
        for (var i = 0; i < 3; i++) b.AddPad("GND", 55, 5 + i * 3, 1, 1, All, 0.5);
        // A supply's area above the shorter net: its meanders have to go below.
        for (var i = 0; i < 4; i++) b.AddPad("+3V3", 10 + i * 10, 26, 1, 1);
        b.AddZone("+3V3", 1, Box(4, 20.5, 50, 30));
        foreach (var (net, y, x) in new[] { ("A0", 20.0, 40.0), ("A1", 10.0, 46.0) })
        {
            b.AddPad(net, 5, y, 0.4, 0.4);
            b.AddPad(net, x, y, 0.4, 0.4);
            b.CreateTrack(P(5, y), P(x, y), Mm(0.15), 1, net);
        }
        b.PairList.Add(new Pair("D", "D_P", "D_N"));
        foreach (var (net, y) in new[] { ("D_P", 35.0), ("D_N", 35.8) })
        {
            b.AddPad(net, 5, y, 0.4, 0.4);
            b.AddPad(net, 30, y, 0.4, 0.4, 4);
            b.CreateTrack(P(5, y), P(15, y), Mm(0.15), 1, net);
            b.CreateVia(P(15, y), Mm(0.5), Mm(0.25), 1, 4, net);
            b.CreateTrack(P(15, y), P(30, y), Mm(0.15), 4, net);
        }
        b.ClassList.Add(new PcbClass(PcbClassKind.Net, "BUS", ["A0", "A1"]));
        b.Rules.Add(new PcbDesignRule("Match", new PcbRuleConstraint.MatchedLength(Mm(0.1)), new PcbRuleScope.Test(PcbScopeTest.NetClass, "BUS")));
        var pours = 0;

        var result = RoutingFinish.Run(b, () => pours++);

        Assert.Equal(2, pours);
        Assert.Single(result.ReturnVias);
        Assert.All(result.Lengths, l => Assert.Null(l.Reason));
        Assert.Empty(new BoardLengths(b).Check());
        Assert.All(b.TrackList.Where(t => t.NetName == "A0"), t => Assert.True(Math.Max(t.Start.Y.ToMm(), t.End.Y.ToMm()) < 20.5));
        Assert.DoesNotContain(ClearanceCheck.Run(b), v => v.First is IPcbTrack or IPcbVia && v.Second is IPcbTrack or IPcbVia or IPcbPad);     // the zones are not poured here
    }

    private static TestBoard Supply(out Part from, out Part to)
    {
        var b = new TestBoard(60, 40);
        from = b.AddPart("U1", 5, 20);
        to = b.AddPart("J1", 50, 20);
        b.AddPad(from, "5V", 0, 0, 4, 4);
        b.AddPad(to, "5V", 0, 0, 3, 3);
        return b;
    }

    [Fact]
    public void A_thin_track_limits_a_current_and_two_carry_more_than_one()
    {
        var b = Supply(out _, out _);
        b.CreateTrack(P(5, 20), P(25, 20), Mm(2), 1, "5V");
        b.CreateTrack(P(25, 20), P(35, 20), Mm(0.3), 1, "5V");
        b.CreateTrack(P(35, 20), P(50, 20), Mm(2), 1, "5V");
        var one = Assert.Single(CurrentCheck.Run(b, "5V", 2));
        Assert.Equal(("U1", "J1", false), (one.From, one.To, one.IsEnough));
        // IPC-2221: 0.048 × 10^0.44 × (11.81 × 1.378)^0.725
        Assert.Equal(0.048 * Math.Pow(10, 0.44) * Math.Pow(0.3 / 0.0254 * 0.035 / 0.0254, 0.725), one.Capacity, 3);
        var limit = Assert.Single(one.Limits);
        Assert.Equal((0.3, 30.0), (Math.Round(limit.Width.ToMm(), 3), Math.Round(limit.At.X.ToMm(), 3)));
        Assert.Equal(0.3, one.NarrowestTrack!.Value.ToMm(), 3);
        b.CreateTrack(P(25, 20), P(25, 25), Mm(2), 1, "5V");
        b.CreateTrack(P(25, 25), P(35, 25), Mm(0.3), 1, "5V");
        b.CreateTrack(P(35, 25), P(35, 20), Mm(2), 1, "5V");
        var two = Assert.Single(CurrentCheck.Run(b, "5V", 2));
        Assert.Equal(2 * one.Capacity, two.Capacity, 3);
        Assert.Equal(2, two.Limits.Count);
    }

    [Fact]
    public void Vias_and_necks_in_pours_limit_a_current()
    {
        var b = Supply(out var from, out var to);
        // A pour from one to the other, with a neck 0.6 mm wide in the middle.
        b.AddZone("5V", 1, [(2, 10), (25, 10), (25, 19.7), (30, 19.7), (30, 10), (55, 10), (55, 30), (30, 30), (30, 20.3), (25, 20.3), (25, 30), (2, 30)]);
        var neck = Assert.Single(CurrentCheck.Run(b, "5V", 3, from.Pads, to.Pads));
        Assert.False(neck.IsEnough);
        var limit = Assert.Single(neck.Limits);
        Assert.InRange(limit.Width.ToMm(), 0.45, 0.75);
        Assert.InRange(limit.At.X.ToMm(), 24.5, 30.5);
        Assert.True(Assert.Single(CurrentCheck.Run(b, "5V", 0.5)).IsEnough);

        // Over the other layer by three vias each way.
        var v = Supply(out _, out _);
        v.AddZone("5V", 1, Box(2, 10, 20, 30), Box(40, 10, 55, 30));
        v.AddZone("5V", 2, Box(10, 10, 50, 30));
        foreach (var x in new[] { 15, 45 }) for (var i = 0; i < 3; i++) v.CreateVia(P(x, 15 + i * 5), Mm(0.5), Mm(0.25), 1, 2, "5V");
        var vias = Assert.Single(CurrentCheck.Run(v, "5V", 10));
        Assert.False(vias.IsEnough);
        Assert.Equal((3, 2), (vias.Limits.Count(l => l.Object is IPcbVia), vias.Vias));
        Assert.Null(vias.NarrowestTrack);
        // No copper, no current.
        Assert.Equal(0, Assert.Single(CurrentCheck.Run(Supply(out _, out _), "5V", 1)).Capacity);
    }

    [Fact]
    public void A_zone_cut_in_two_names_the_net_that_cut_it()
    {
        var b = new TestBoard(40, 40);
        b.AddZone("5V", 1, Box(2, 2, 19.7, 38), Box(20.3, 2, 38, 38));
        b.AddZone("GND", 2, Box(2, 2, 38, 38));
        b.CreateTrack(P(20, 1), P(20, 39), Mm(0.3), 1, "USB_P");
        b.CreateTrack(P(5, 1), P(5, 1.5), Mm(0.3), 1, "OTHER");
        var split = Assert.Single(ZoneCheck.FindSplits(b));
        Assert.Equal(("Z1", 2), (split.Zone.Name, split.Pieces.Count));
        Assert.All(split.Pieces, p => Assert.Equal(["USB_P"], p.CutOffBy));
        Assert.Contains("cut by USB_P", split.Description);
    }
}
