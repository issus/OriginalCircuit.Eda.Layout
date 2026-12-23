using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public sealed class AutorouterTests
{
    // Routes a board, puts the result on it, and checks it as a stranger would.
    private static RoutingResult RouteAndCheck(TestBoard board, RoutingOptions? options = null, bool complete = true)
    {
        var result = new Autorouter(board, options).Route();
        result.Apply(board);
        Assert.Equal([], ClearanceCheck.Run(board).Select(v => v.Description));
        if (complete)
        {
            Assert.Equal([], result.Failures.Select(f => $"{f.NetName}: {f.From}: {f.Reason} {string.Join(", ", f.Blockers)}"));
            Assert.All(BoardConnectivity.Find(board), n => Assert.True(n.Value.Count == 1, $"{n.Key} is in {n.Value.Count} pieces"));
        }
        return result;
    }

    [Fact]
    public void Two_pads_are_joined_by_a_straight_track()
    {
        var board = new TestBoard(20, 10);
        board.AddPad("A", 3, 5);
        board.AddPad("A", 17, 5);

        var result = RouteAndCheck(board);

        var track = Assert.Single(result.Tracks);
        Assert.Equal((P(3, 5), P(17, 5), Mm(0.2)), (track.Start.X < track.End.X ? track.Start : track.End, track.Start.X < track.End.X ? track.End : track.Start, track.Width));
        Assert.Empty(result.Vias);
    }

    [Fact]
    public void Tracks_that_must_cross_change_layer()
    {
        var board = new TestBoard(20, 20);
        board.AddPad("A", 3, 10);
        board.AddPad("A", 17, 10);
        board.AddPad("B", 10, 3);
        board.AddPad("B", 10, 17);
        board.CreateTrack(P(10, 3), P(10, 17), Mm(0.2), 1, "B");
        board.CreateTrack(P(10, 0.3), P(10, 3), Mm(0.2), 1, "B");
        board.CreateTrack(P(10, 17), P(10, 19.7), Mm(0.2), 1, "B");

        var result = RouteAndCheck(board);

        Assert.Equal(2, result.Vias.Count);
        Assert.Contains(result.Tracks, t => t.Layer == 2);
    }

    [Fact]
    public void Nets_that_want_the_same_way_share_the_board()
    {
        // Ten nets from a column of pads to another in the opposite order, on two layers.
        var board = new TestBoard(30, 16);
        for (var i = 0; i < 10; i++)
        {
            board.AddPad($"N{i}", 3, 2 + i * 1.27, 1.2, 0.7);
            board.AddPad($"N{i}", 27, 2 + (9 - i) * 1.27, 1.2, 0.7);
        }
        RouteAndCheck(board);
    }

    [Fact]
    public void Fine_pitch_pads_off_the_grid_are_reached()
    {
        var board = new TestBoard(24, 14);
        for (var i = 0; i < 20; i++)
        {
            board.AddPad($"N{i}", 5.013, 3.007 + i * 0.4, 1.2, 0.2);
            board.AddPad($"N{i}", 18.021, 2.013 + i * 0.5, 1.2, 0.25);
        }
        RouteAndCheck(board);
    }

    [Fact]
    public void Rules_set_each_layers_width_and_each_nets_gap()
    {
        var board = new TestBoard(20, 10, 4);
        board.AddPad("RF", 3, 5);
        board.AddPad("RF", 17, 5, layer: 4);
        board.ClassList.Add(new PcbClass(PcbClassKind.Net, "50R", ["RF"]));
        board.Rules.Add(new PcbDesignRule("RF width", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.1), Mm(0.3), Mm(0.5)))
        {
            Impedance = 50, ByLayer = new Dictionary<int, PcbValueRange> { [1] = new(Mm(0.15), Mm(0.15), Mm(0.15)), [4] = new(Mm(0.17), Mm(0.17), Mm(0.17)) },
        }, new PcbRuleScope.Test(PcbScopeTest.NetClass, "50R")));

        var result = RouteAndCheck(board);

        Assert.All(result.Tracks, t => Assert.Equal(t.Layer == 1 ? Mm(0.15) : Mm(0.17), t.Width));
        Assert.All(result.Tracks, t => Assert.Contains(t.Layer, new[] { 1, 4 }));
        Assert.Single(result.Vias);
    }

    [Fact]
    public void Holes_without_copper_edges_and_keepouts_are_kept_clear_of()
    {
        var board = new TestBoard(20, 10);
        board.AddPad("A", 3, 5);
        board.AddPad("A", 17, 5);
        board.AddPad("A", 10, 5, 0, 0, All, hole: 2, plated: false);   // even its own net's track may not cross the hole
        board.KeepoutList.Add(new Keepout([P(9, 6), P(11, 6), P(11, 10), P(9, 10)], [1, 2]));

        var result = RouteAndCheck(board, complete: false);

        Assert.NotEmpty(result.Tracks);
        foreach (var t in result.Tracks)
            for (var k = 0; k <= 50; k++)
            {
                double x = t.Start.X.ToMm() + (t.End.X - t.Start.X).ToMm() * k / 50, y = t.Start.Y.ToMm() + (t.End.Y - t.Start.Y).ToMm() * k / 50;
                Assert.True(Math.Sqrt((x - 10) * (x - 10) + (y - 5) * (y - 5)) >= 1 + 0.1 + 0.149, $"({x:0.00}, {y:0.00}) is too near the hole");
                Assert.True(y >= 0.3 + 0.099 && !(x is > 8.9 and < 11.1 && y > 5.9), $"({x:0.00}, {y:0.00}) is off limits");
            }
    }

    [Fact]
    public void A_pad_walled_in_is_reported_with_what_walls_it_in()
    {
        var board = new TestBoard(20, 10);
        var pad = board.AddPad("A", 5, 5, 0.5, 0.5);
        board.AddPad("A", 17, 5);
        foreach (var (a, b) in new[] { (P(4.4, 4.4), P(5.6, 4.4)), (P(5.6, 4.4), P(5.6, 5.6)), (P(5.6, 5.6), P(4.4, 5.6)), (P(4.4, 5.6), P(4.4, 4.4)) })
            board.CreateTrack(a, b, Mm(0.2), 1, "WALL");

        var result = RouteAndCheck(board, new RoutingOptions { ViaInPad = ViaInPad.Never }, complete: false);

        var failure = Assert.Single(result.Failures);
        Assert.Equal("A", failure.NetName);
        Assert.Contains(failure.Blockers, b => b.Contains("WALL"));
        Assert.Empty(result.Tracks);
    }

    [Fact]
    public void A_via_goes_in_a_small_pad_only_when_nothing_else_will_do()
    {
        static TestBoard Board(bool walled)
        {
            var board = new TestBoard(20, 10);
            board.AddPad("A", 5, 5, 0.5, 0.5);
            board.AddPad("A", 17, 5, layer: 2);
            if (walled)
                foreach (var (a, b) in new[] { (P(4.4, 4.4), P(5.6, 4.4)), (P(5.6, 4.4), P(5.6, 5.6)), (P(5.6, 5.6), P(4.4, 5.6)), (P(4.4, 5.6), P(4.4, 4.4)) })
                    board.CreateTrack(a, b, Mm(0.2), 1, "WALL");
            return board;
        }
        Assert.False(Assert.Single(RouteAndCheck(Board(false)).Vias).TouchesPad);
        Assert.True(Assert.Single(RouteAndCheck(Board(true)).Vias).TouchesPad);
    }

    [Fact]
    public void A_pad_reaches_poured_copper_by_a_via()
    {
        var board = new TestBoard(20, 10, 4);
        board.AddPad("GND", 3, 5);
        board.AddPad("GND", 17, 5, layer: 4);
        board.Poured.Add(new PcbCopperShape(new object(), PcbScopeTest.Zone, 2, "GND") { Areas = [new PcbCopperArea([P(0.5, 0.5), P(19.5, 0.5), P(19.5, 9.5), P(0.5, 9.5)], [])] });

        var result = RouteAndCheck(board);

        Assert.Equal(2, result.Vias.Count);
        Assert.All(result.Tracks, t => Assert.True(t.Start.DistanceTo(t.End) < 2.5 * Coord.UnitsPerMm));
        Assert.DoesNotContain(result.Tracks, t => t.Layer == 2);
    }

    // B runs round A's right-hand pad on a board of one layer, though it could go another way.
    private static (TestBoard Board, List<object> Wall) WalledIn()
    {
        var board = new TestBoard(20, 20, layers: 1);
        board.AddPad("A", 3, 10);
        board.AddPad("A", 17, 10);
        board.AddPad("B", 14, 1);
        board.AddPad("B", 14, 19);
        return (board, [board.CreateTrack(P(14, 1), P(14, 19), Mm(0.2), 1, "B")]);
    }

    [Fact]
    public void What_is_on_the_board_stays_unless_it_may_move()
    {
        var (fixedBoard, _) = WalledIn();
        Assert.Single(new Autorouter(fixedBoard).Route().Failures);

        var (board, wall) = WalledIn();
        var result = RouteAndCheck(board, new RoutingOptions { MayMove = wall.Contains });

        Assert.Equal(wall, result.Removed);
        Assert.DoesNotContain(wall[0], board.TrackList);
        Assert.Equal(["A", "B"], result.Tracks.Select(t => t.NetName).Distinct().Order());
    }

    // The pour joins A's pads until B's track cuts it in two; the next round joins them again.
    [Fact]
    public void Routing_and_pouring_in_turn_joins_what_the_pour_no_longer_reaches()
    {
        var board = new TestBoard(20, 20);
        board.AddPad("A", 3, 10);
        board.AddPad("A", 17, 10);
        board.AddPad("B", 10, 1);
        board.AddPad("B", 10, 19);
        var pours = 0;
        void Pour()
        {
            pours++;
            board.Poured.Clear();
            var cut = board.TrackList.Any(t => t.NetName == "B" && t.Layer == 1);
            foreach (var (x0, x1) in cut ? new[] { (1.0, 9.0), (11.0, 19.0) } : [(1.0, 19.0)])
                board.Poured.Add(new PcbCopperShape(new object(), PcbScopeTest.Zone, 1, "A") { Areas = [new PcbCopperArea([P(x0, 2), P(x1, 2), P(x1, 18), P(x0, 18)], [])] });
        }

        var rounds = Autorouter.RouteAndPour(board, Pour);

        Assert.True(rounds[^1].IsComplete);
        Assert.InRange(pours, 2, 6);
        Assert.All(BoardConnectivity.Find(board), n => Assert.Single(n.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_walls_a_pad_in_makes_way_when_it_may(bool makeWay)
    {
        // B's track shuts A's pad in against the board's edge, though it could go the short way behind it.
        var board = new TestBoard(20, 20, 1);
        board.AddPad("A", 5, 10);
        board.AddPad("A", 17, 10);
        board.AddPad("B", 0.7, 3);
        board.AddPad("B", 0.7, 17);
        board.AddPad("C", 10, 1.5);
        board.AddPad("C", 18, 1.5);
        foreach (var (x0, y0, x1, y1) in new[] { (0.7, 3.0, 8.0, 3.0), (8.0, 3.0, 8.0, 17.0), (8.0, 17.0, 0.7, 17.0) }) board.CreateTrack(P(x0, y0), P(x1, y1), Mm(0.2), 1, "B");
        var kept = board.CreateTrack(P(10, 1.5), P(18, 1.5), Mm(0.2), 1, "C");

        var rounds = Autorouter.RouteAndPour(board, () => { }, new RoutingOptions { Nets = ["A"], MakeWay = makeWay });

        Assert.Equal(makeWay, rounds[^1].IsComplete);
        Assert.Equal(makeWay ? 1 : 2, BoardConnectivity.Find(board)["A"].Count);
        Assert.Single(BoardConnectivity.Find(board)["B"]);
        Assert.Contains(kept, board.TrackList);
        Assert.Empty(ClearanceCheck.Run(board));
        if (!makeWay) Assert.Equal(4, board.TrackList.Count);
    }

    // A's pads at both sides, and a loop of B round the left one.
    private static TestBoard InALoop(double right, double width)
    {
        var board = new TestBoard(20, 20, 1);
        board.AddPad("A", 1, 10, 1.6, 1);
        board.AddPad("A", right, 10, width, 1);
        board.AddPad("B", 0.7, 3);
        board.AddPad("B", 0.7, 17);
        foreach (var (x0, y0, x1, y1) in new[] { (0.7, 3.0, 8.0, 3.0), (8.0, 3.0, 8.0, 17.0), (8.0, 17.0, 0.7, 17.0) }) board.CreateTrack(P(x0, y0), P(x1, y1), Mm(0.2), 1, "B");
        return board;
    }

    [Fact]
    public void What_walls_a_pad_in_makes_way_where_it_can_go_round_the_other()
    {
        var board = InALoop(17, 1);
        Assert.True(Autorouter.RouteAndPour(board, () => { }, new RoutingOptions { Nets = ["A"], MakeWay = true })[^1].IsComplete);
        Assert.Equal([], ClearanceCheck.Run(board).Select(v => v.Description));
        Assert.All(BoardConnectivity.Find(board), n => Assert.Single(n.Value));
    }

    [Fact]
    public void What_walls_a_pad_in_stays_when_moving_it_gains_nothing()
    {
        // B can only go where it is: the board ends just behind both of A's pads.
        var board = InALoop(19, 1.6);
        var before = board.TrackList.ToList();

        var rounds = Autorouter.RouteAndPour(board, () => { }, new RoutingOptions { Nets = ["A"], MakeWay = true });

        Assert.False(rounds[^1].IsComplete);
        Assert.Equal(before, board.TrackList);
    }

    [Fact]
    public void A_net_its_pour_keeps_leaving_is_joined_without_it()
    {
        var board = new TestBoard(20, 20, 1);
        board.AddPad("A", 3, 10);
        board.AddPad("A", 17, 10);
        // The pour reaches from the pad on the right to 1 mm short of the track that is to meet it, wherever that ends.
        void Pour()
        {
            board.Poured.Clear();
            var x = Math.Min(16.0, board.TrackList.Select(t => Math.Max(t.Start.X.ToMm(), t.End.X.ToMm()) + 1).DefaultIfEmpty(8).Max());
            board.Poured.Add(new PcbCopperShape(new object(), PcbScopeTest.Zone, 1, "A") { Areas = [new PcbCopperArea([P(x, 9.6), P(17.4, 9.6), P(17.4, 10.4), P(x, 10.4)], [])] });
        }

        var rounds = Autorouter.RouteAndPour(board, Pour);

        Assert.InRange(rounds.Count, 2, 3);
        Assert.Single(BoardConnectivity.Find(board)["A"]);
    }

    [Fact]
    public void Where_routing_had_to_make_way_before_is_dearer()
    {
        var board = new TestBoard(20, 20, 1);
        board.AddPad("A", 3, 10);
        board.AddPad("A", 17, 10);
        board.AddPad("B", 10, 10.2, 1, 4);   // a little nearer to go round below
        RoutingResult Route(IReadOnlyList<object> fought) => new Autorouter(board, new RoutingOptions { Fought = fought }).Route();
        var laid = Route([]).Apply(board);
        RoutingRepair.Take(board, laid);

        Assert.True(Route([]).Tracks.Min(t => t.End.Y.ToMm()) < 9);
        Assert.True(Route(Enumerable.Repeat(laid, 3).SelectMany(o => o).ToList()).Tracks.Max(t => t.End.Y.ToMm()) > 11);
    }

    [Fact]
    public void What_is_not_in_the_way_does_not_move()
    {
        var board = new TestBoard(20, 20);
        board.AddPad("A", 3, 10);
        board.AddPad("A", 17, 10);
        board.AddPad("B", 3, 3);
        board.AddPad("B", 17, 3);
        var track = board.CreateTrack(P(3, 3), P(17, 3), Mm(0.2), 1, "B");

        var result = RouteAndCheck(board, new RoutingOptions { MayMove = _ => true });

        Assert.Empty(result.Removed);
        Assert.Contains(track, board.TrackList);
        Assert.All(result.Tracks, t => Assert.Equal("A", t.NetName));
    }

    [Fact]
    public void The_same_board_routes_the_same_way()
    {
        static TestBoard Board()
        {
            var board = new TestBoard(30, 16);
            for (var i = 0; i < 8; i++)
            {
                board.AddPad($"N{i}", 3 + i * 0.3, 2 + i * 1.5, 0.6, 0.6);
                board.AddPad($"N{i}", 26 - i * 0.2, 2 + (i * 3 % 8) * 1.5, 0.6, 0.6);
            }
            return board;
        }
        var one = new Autorouter(Board()).Route();
        var two = new Autorouter(Board()).Route();
        Assert.Equal(one.Tracks, two.Tracks);
        Assert.Equal(one.Vias, two.Vias);
    }
}
