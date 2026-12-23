using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

/// <summary>What is said of boards on which everything is joined, but not as it should be; and which signals belong together.</summary>
public class ReviewTests
{
    // Two parts with four signals from one to the other, the first two a pair, and ground.
    private static TestBoard Board(int layers = 4)
    {
        var board = new TestBoard(40, 20, layers);
        board.PairList.Add(new Pair("CK", "A0", "A1"));
        var (u1, u2) = (board.AddPart("U1", 5, 10), board.AddPart("U2", 35, 10));
        foreach (var part in new[] { u1, u2 })
        {
            for (var i = 0; i < 4; i++) board.AddPad(part, $"A{i}", 0, 3 - 2 * i, 0.4, 0.4);
            board.AddPad(part, "GND", 0, -8);
            board.AddPad(part, "GND", 0, 8);
        }
        return board;
    }

    // A signal's track straight across, on another layer but for its ends when one is given.
    private static void Across(TestBoard board, int signal, int layer = 1)
    {
        var (net, y) = ($"A{signal}", 13.0 - 2 * signal);
        if (layer == 1) { board.CreateTrack(P(5, y), P(35, y), Mm(0.2), 1, net); return; }
        foreach (var (pad, via) in new[] { (5, 6), (35, 34) })
        {
            board.CreateTrack(P(pad, y), P(via, y), Mm(0.2), 1, net);
            board.CreateVia(P(via, y), Mm(0.5), Mm(0.25), 1, board.Layers.Count, net);
        }
        board.CreateTrack(P(6, y), P(34, y), Mm(0.2), layer, net);
    }

    private static TestBoard Grounded(TestBoard board, params int[] layers)
    {
        foreach (var layer in layers) board.AddZone("GND", layer, Box(0.5, 0.5, 39.5, 19.5));
        return board;
    }

    private static readonly RoutingReviewOptions Wide = new() { ApartAtPads = Mm(100) };

    [Fact]
    public void A_board_as_it_should_be_gets_no_remarks()
    {
        var board = Grounded(Board(), 2);
        for (var i = 0; i < 4; i++) Across(board, i);

        var review = RoutingReview.Of(board, Wide);

        Assert.Equal([], review.Remarks.Select(r => r.Message));
        Assert.Equal(["A0", "A1"], review.FastNets.Select(n => n.Net));
        Assert.Contains("nothing to remark", review.ToText());
    }

    [Fact]
    public void A_pair_on_two_layers_or_far_from_each_other_has_parted()
    {
        var board = Grounded(Board(), 2);
        Across(board, 0);
        Across(board, 1);
        var apart = Assert.Single(RoutingReview.Of(board).Remarks);
        Assert.Equal((RoutingFlaw.PartedPair, "CK", 30), (apart.Kind, apart.Subject, Math.Round(apart.Amount)));

        board = Grounded(Board(), 2);
        Across(board, 0);
        Across(board, 1, 4);
        var parted = Assert.Single(RoutingReview.Of(board, Wide).Remarks, r => r.Kind == RoutingFlaw.PartedPair);
        Assert.Contains("A1 on L4 with 2", parted.Message);
    }

    [Fact]
    public void A_fast_net_without_copper_next_to_it_has_no_reference()
    {
        var board = Board();
        Across(board, 0);
        board.AddZone("GND", 2, Box(0.5, 0.5, 15, 19.5), Box(25, 0.5, 39.5, 19.5));   // a gap of 10 mm in the ground

        var review = RoutingReview.Of(board, Wide);

        Assert.Equal(("A0", 10), (review.Remarks.Single().Subject, Math.Round(review.Total(RoutingFlaw.NoReference))));
        Assert.Empty(RoutingReview.Of(Grounded(board, 2), Wide).Remarks);
    }

    [Fact]
    public void One_trip_down_and_up_is_let_pass_and_no_more()
    {
        var board = Grounded(Board(), 2, 3);
        Across(board, 0, 4);
        Across(board, 1, 4);
        Assert.All(RoutingReview.Of(board, Wide).Remarks, r => Assert.Equal(RoutingFlaw.NoReturnVia, r.Kind));      // there is none on this board

        foreach (var x in new[] { 15, 25 }) board.CreateVia(P(x, 13), Mm(0.5), Mm(0.25), 1, 4, "A0");
        Assert.Equal((RoutingFlaw.NeedlessVias, "A0", 2.0), RoutingReview.Of(board, Wide).Remarks.Where(r => r.Kind == RoutingFlaw.NeedlessVias).Select(r => (r.Kind, r.Subject, r.Amount)).Single());
    }

    // Two areas of copper 4 mm wide on one net, with 20 mm between them.
    private static TestBoard Mains()
    {
        var board = new TestBoard(60, 20);
        foreach (var x in new[] { 5.0, 45.0 })
        {
            board.Poured.Add(new PcbCopperShape(new object(), PcbScopeTest.Region, 1, "L") { Areas = [new PcbCopperArea([P(x, 8), P(x + 10, 8), P(x + 10, 12), P(x, 12)], [])] });
            board.AddPad("L", x + 5, 10, 3, 3);
        }
        return board;
    }

    [Theory]
    [InlineData(0.3, true)]
    [InlineData(3, false)]
    public void Wide_copper_joined_by_a_thin_track_is_a_bottleneck(double width, bool isThin)
    {
        var board = Mains();
        Assert.Empty(RoutingReview.Of(board).Remarks);          // open is another matter
        board.CreateTrack(P(14, 10), P(46, 10), Mm(width), 1, "L");

        Assert.Equal(isThin ? [(RoutingFlaw.Bottleneck, "L", 32.0)] : [], RoutingReview.Of(board).Remarks.Select(r => (r.Kind, r.Subject, Math.Round(r.Amount, 3))));
    }

    [Fact]
    public void Tracks_between_wide_copper_are_made_as_wide_as_there_is_room_for()
    {
        var board = Mains();
        board.Rules.RemoveAll(r => r.Name == "Width");
        board.Rules.Add(new PcbDesignRule("Width", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.2), Mm(0.2), Mm(2))), new PcbRuleScope.All()));
        board.AddPad("A", 2, 2);
        board.AddPad("A", 58, 2);

        var result = new Autorouter(board).Route();
        result.Apply(board);

        Assert.True(result.IsComplete);
        Assert.Equal([], ClearanceCheck.Run(board).Select(v => v.Description));
        Assert.Contains(result.Tracks, t => t.NetName == "L" && t.Width == Mm(2));      // no wider than its rule lets it be
        Assert.All(result.Tracks.Where(t => t.NetName == "A"), t => Assert.Equal(Mm(0.2), t.Width));
        Assert.Empty(RoutingReview.Of(board).Remarks);
    }

    [Fact]
    public void What_joins_wide_copper_goes_straight_and_signals_go_round_it()
    {
        // A signal across the way between the two areas, that would be the shorter one and first in line.
        var board = Mains();
        board.Rules.RemoveAll(r => r.Name == "Width");
        board.Rules.Add(new PcbDesignRule("Width", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.2), Mm(0.2), Mm(5))), new PcbRuleScope.All()));
        board.AddPad("A", 30, 6);
        board.AddPad("A", 30, 14);
        board.AddPad("L", 30, 2, 0.5, 0.5);

        var result = new Autorouter(board).Route();
        result.Apply(board);

        Assert.True(result.IsComplete);
        Assert.Empty(RoutingReview.Of(board).Remarks);
        var trunk = result.Tracks.Where(t => t.NetName == "L" && t.Width > Mm(1)).ToList();
        Assert.InRange(trunk.Sum(t => double.Hypot((t.End.X - t.Start.X).ToMm(), (t.End.Y - t.Start.Y).ToMm())), 28, 36);
        Assert.Contains(result.Tracks, t => t.NetName == "L" && t.Width == Mm(0.2));      // the small pad's
        Assert.Equal(2, result.Vias.Count(v => v.NetName == "A"));
    }

    [Fact]
    public void Signals_of_a_bus_all_over_the_layers_are_a_spread_group()
    {
        var board = Grounded(Board(6), 2, 5);
        Across(board, 0);
        Across(board, 1);
        Across(board, 2, 3);
        Across(board, 3, 6);
        // Slow ones that run with them may be where they like.
        Assert.Empty(RoutingReview.Of(board, Wide).Remarks);
        board.Rules.Insert(0, new PcbDesignRule("50R", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.2), Mm(0.2), Mm(0.2))) { Impedance = 50 }, new PcbRuleScope.Or(new PcbRuleScope.Test(PcbScopeTest.Net, "A2"), new PcbRuleScope.Test(PcbScopeTest.Net, "A3"))));

        var spread = Assert.Single(RoutingReview.Of(board, Wide).Remarks, r => r.Kind != RoutingFlaw.NoReturnVia);

        Assert.Equal((RoutingFlaw.SpreadGroup, "U1 to U2", 3.0), (spread.Kind, spread.Subject, spread.Amount));
    }

    [Fact]
    public void A_signal_through_a_supplys_area_cuts_it()
    {
        var board = Grounded(Board(), 2);
        foreach (var x in new[] { 15, 20, 25 }) board.AddPad("VCC", x, 9.6, 0.4, 0.4);
        board.AddZone("VCC", 1, Box(12, 7.5, 28, 9.8), Box(12, 10.2, 28, 14));
        Across(board, 2);   // at y 9: along the lower part
        board.TrackList[^1].Start = P(5, 9);

        var cut = Assert.Single(RoutingReview.Of(board, Wide).Remarks);

        Assert.Equal((RoutingFlaw.CutSupply, "VCC", 16), (cut.Kind, cut.Subject, Math.Round(cut.Amount)));
    }

    [Fact]
    public void Signals_between_the_same_parts_are_a_group_through_the_resistors_in_their_way()
    {
        var board = Board();
        for (var i = 0; i < 3; i++)
        {
            // From U1 through a resistor to U3, beside those from U1 to U2.
            var r = board.AddPart($"R{i}", 10, 2 + 2 * i);
            board.AddPad(r, $"D{i}", -0.5, 0, 0.4, 0.4);
            board.AddPad(r, $"D{i}_R", 0.5, 0, 0.4, 0.4);
            board.AddPad(board.PartList[0], $"D{i}", 1, -7 + 2 * i, 0.4, 0.4);
        }
        var u3 = board.AddPart("U3", 20, 3);
        for (var i = 0; i < 3; i++) board.AddPad(u3, $"D{i}_R", 0, i, 0.4, 0.4);
        board.AddPad(u3, "GND", 3, 0);

        var groups = NetGroup.Find(board);

        Assert.Equal(2, groups.Count);
        Assert.Equal(("U1,U3", "D0,D0_R,D1,D1_R,D2,D2_R", false), (string.Join(',', groups[0].Between), string.Join(',', groups[0].Nets), groups[0].IsFast));
        Assert.Equal(("U1,U2", "A0,A1,A2,A3", true), (string.Join(',', groups[1].Between), string.Join(',', groups[1].Nets), groups[1].IsFast));
        Assert.Empty(NetGroup.Find(board, least: 5));
    }
}
