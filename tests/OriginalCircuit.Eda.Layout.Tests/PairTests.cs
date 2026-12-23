using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public sealed class PairTests
{
    // A board with a pair from the left to the right, its pads 1 mm apart, and a rule for 0.15 mm tracks 0.12 mm apart.
    private static TestBoard Board(bool swapped = false)
    {
        var board = new TestBoard(40, 20);
        board.PairList.Add(new Pair("USB", "D_P", "D_N"));
        board.Rules.Add(new PcbDesignRule("Pairs", new PcbRuleConstraint.PairGap(new PcbValueRange(Mm(0.1), Mm(0.12), Mm(0.2)))
        {
            WidthByLayer = new Dictionary<int, PcbValueRange> { [1] = new(Mm(0.15), Mm(0.15), Mm(0.15)), [2] = new(Mm(0.15), Mm(0.15), Mm(0.15)) },
            MaxUncoupledLength = Mm(5),
        }, new PcbRuleScope.All()));
        board.AddPad("D_P", 5, 10.5, 0.6, 0.6);
        board.AddPad("D_N", 5, 9.5, 0.6, 0.6);
        board.AddPad("D_P", 35, swapped ? 9.5 : 10.5, 0.6, 0.6);
        board.AddPad("D_N", 35, swapped ? 10.5 : 9.5, 0.6, 0.6);
        return board;
    }

    private static RoutingResult RouteAndCheck(TestBoard board)
    {
        var result = new Autorouter(board).Route();
        result.Apply(board);
        Assert.Equal([], result.Failures.Select(f => $"{f.NetName}: {f.Reason}"));
        Assert.Equal([], ClearanceCheck.Run(board).Select(v => v.Description));
        Assert.All(BoardConnectivity.Find(board), n => Assert.Single(n.Value));
        return result;
    }

    // The distance between the edges of the two nets' long tracks on one layer.
    private static double Gap(RoutingResult result, int layer)
    {
        var p = result.Tracks.Where(t => t.NetName == "D_P" && t.Layer == layer).MaxBy(t => Math.Abs((t.End.X - t.Start.X).ToMm()))!;
        var n = result.Tracks.Where(t => t.NetName == "D_N" && t.Layer == layer).MaxBy(t => Math.Abs((t.End.X - t.Start.X).ToMm()))!;
        return Math.Round(Math.Abs((p.Start.Y - n.Start.Y).ToMm()) - 0.15, 3);
    }

    [Fact]
    public void A_pair_runs_side_by_side_at_its_gap()
    {
        var result = RouteAndCheck(Board());

        var pair = Assert.Single(result.Pairs);
        Assert.Equal(("USB", Mm(5)), (pair.Name, pair.MaxUncoupledLength));
        Assert.Empty(result.Vias);
        Assert.InRange(pair.CoupledLength.ToMm(), 26, 30);
        Assert.InRange(pair.UncoupledLength.ToMm(), 0, 5);
        Assert.InRange(Math.Abs((pair.PositiveLength - pair.NegativeLength).ToMm()), 0, 0.5);
        Assert.Equal(0.12, Gap(result, 1));
        Assert.All(result.Tracks, t => Assert.Equal(Mm(0.15), t.Width));
    }

    [Fact]
    public void A_pair_changes_layer_together()
    {
        var board = Board();
        board.CreateTrack(P(20, 0.5), P(20, 19.5), Mm(0.2), 1);
        board.CreateTrack(P(12, 0.5), P(12, 19.5), Mm(0.2), 2);
        board.CreateTrack(P(28, 0.5), P(28, 19.5), Mm(0.2), 2);

        var result = RouteAndCheck(board);

        Assert.Equal((2, 2), (result.Vias.Count(v => v.NetName == "D_P"), result.Vias.Count(v => v.NetName == "D_N")));
        Assert.Equal((0.12, 0.12), (Gap(result, 1), Gap(result, 2)));
        Assert.InRange(Assert.Single(result.Pairs).CoupledLength.ToMm(), 24, 33);
    }

    [Fact]
    public void A_pair_with_its_ends_the_other_way_round_is_still_joined()
    {
        var result = RouteAndCheck(Board(swapped: true));

        Assert.InRange(Assert.Single(result.Pairs).CoupledLength.ToMm(), 20, 60);
    }

    [Fact]
    public void A_pair_rule_for_everything_leaves_other_nets_their_own_width()
    {
        var board = Board();
        board.AddPad("A", 5, 3);
        board.AddPad("A", 35, 3);

        Assert.All(RouteAndCheck(board).Tracks, t => Assert.Equal(t.NetName == "A" ? Mm(0.2) : Mm(0.15), t.Width));
    }

    [Fact]
    public void Pairs_that_cross_share_the_board()
    {
        var board = Board();
        board.PairList.Add(new Pair("CLK", "C_P", "C_N"));
        board.AddPad("C_P", 19.5, 3, 0.6, 0.6);
        board.AddPad("C_N", 20.5, 3, 0.6, 0.6);
        board.AddPad("C_P", 19.5, 17, 0.6, 0.6);
        board.AddPad("C_N", 20.5, 17, 0.6, 0.6);

        var result = RouteAndCheck(board);

        Assert.All(result.Pairs, p => Assert.True(p.CoupledLength.ToMm() > 8, $"{p}"));
    }

    [Fact]
    public void A_pair_goes_straight_through_the_parts_in_its_way()
    {
        // As at a socket: a choke, two arrestors and two capacitors hard behind each other, all in line.
        var board = Board();
        foreach (var x in new[] { 6.7, 8.5, 10.3 })
        {
            board.AddPad("D_P", x, 10.5, 0.8, 0.6);
            board.AddPad("D_N", x, 9.5, 0.8, 0.6);
        }

        var result = RouteAndCheck(board);

        Assert.Empty(result.Vias);
        foreach (var net in new[] { "D_P", "D_N" })
            Assert.All(result.Tracks.Where(t => t.NetName == net && t.End.X < Mm(10.4) && t.Start.X < Mm(10.4)), t => Assert.Equal(net == "D_P" ? 10.5 : 9.5, t.Start.Y.ToMm(), 3));
        Assert.InRange(Assert.Single(result.Pairs).PositiveLength.ToMm(), 30, 31.5);
    }

    [Fact]
    public void A_pair_from_pads_far_apart_still_runs_together()
    {
        // The pads of a connector with others between them.
        var board = Board();
        board.PadList.RemoveRange(0, 2);
        var plug = board.AddPart("J1", 5, 10);
        board.AddPad(plug, "D_P", 0, 2, 0.6, 2);
        board.AddPad(plug, "D_N", 0, -2, 0.6, 2);

        var pair = Assert.Single(RouteAndCheck(board).Pairs);

        Assert.InRange(pair.CoupledLength.ToMm(), 24, 30);
        Assert.InRange(Math.Abs((pair.PositiveLength - pair.NegativeLength).ToMm()), 0, 1);
    }

    [Fact]
    public void A_pair_shut_in_goes_down_beside_its_pads_together()
    {
        var board = Board();
        foreach (var x in new[] { 3.0, 7.0 }) board.CreateTrack(P(x, 0.5), P(x, 19.5), Mm(0.2), 1);

        var result = RouteAndCheck(board);

        Assert.Equal((2, 2), (result.Vias.Count(v => v.NetName == "D_P"), result.Vias.Count(v => v.NetName == "D_N")));
        Assert.InRange(Assert.Single(result.Pairs).UncoupledLength.ToMm(), 0, 5);
    }

    [Fact]
    public void Pads_that_face_each_other_across_a_part_are_met_halfway()
    {
        // A connector on the bottom with a row of pads on either side, the pair's in line with each other, and the pair coming in on the top.
        var board = Board();
        board.PadList.RemoveRange(0, 2);
        var plug = board.AddPart("J1", 5, 10);
        foreach (var (x, p, n) in new[] { (-1.0, "GND", "GND"), (0.0, "D_P", "D_N"), (1.0, "GND", "GND") })
        {
            board.AddPad(plug, p, x, 2, 0.5, 1.5).Layer = 2;
            board.AddPad(plug, n, x, -2, 0.5, 1.5).Layer = 2;
        }
        var result = new Autorouter(board, new RoutingOptions { Nets = ["D_P", "D_N"] }).Route();

        Assert.True(result.IsComplete);
        double Bottom(string net) => result.Tracks.Where(t => t.Layer == 2 && t.NetName == net).Sum(t => double.Hypot((t.End.X - t.Start.X).ToMm(), (t.End.Y - t.Start.Y).ToMm()));
        Assert.Equal((1, 1), (result.Vias.Count(v => v.NetName == "D_P"), result.Vias.Count(v => v.NetName == "D_N")));
        Assert.InRange(Math.Abs(Bottom("D_P") - Bottom("D_N")), 0, 0.5);
        var pair = Assert.Single(result.Pairs);
        Assert.InRange(Math.Abs((pair.PositiveLength - pair.NegativeLength).ToMm()), 0, 0.8);
    }

    [Fact]
    public void A_pair_comes_together_as_near_its_pads_as_there_is_room_for()
    {
        // An obstacle right in front of the pads on either side.
        Coord Uncoupled(double most)
        {
            var board = Board();
            var at = board.Rules.FindIndex(r => r.Name == "Pairs");
            board.Rules[at] = board.Rules[at] with { Constraint = (PcbRuleConstraint.PairGap)board.Rules[at].Constraint with { MaxUncoupledLength = Mm(most) } };
            foreach (var x in new[] { 6.5, 33.5 }) board.AddPad($"X{x}", x, 10, 2, 0.4);
            var result = RouteAndCheck(board);
            Assert.True(result.IsComplete);
            Assert.Empty(result.Vias);          // round the obstacle at both ends, not under it
            var pair = Assert.Single(result.Pairs);
            Assert.InRange(Math.Abs((pair.PositiveLength - pair.NegativeLength).ToMm()), 0, 2);
            return pair.UncoupledLength;
        }

        Assert.All(new[] { Uncoupled(100), Uncoupled(0.5) }, u => Assert.InRange(u.ToMm(), 0, 3.2));
    }
}
