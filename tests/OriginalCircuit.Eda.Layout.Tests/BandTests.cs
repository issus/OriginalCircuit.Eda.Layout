using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

// Tracks laid as bands: packed as closely as the rules allow, in an order that fits.
public sealed class BandTests
{
    private static RoutingResult RouteAndCheck(TestBoard board, RoutingOptions options)
    {
        var result = new Autorouter(board, options).Route();
        result.Apply(board);
        Assert.Equal([], ClearanceCheck.Run(board).Select(v => v.Description));
        Assert.Equal([], result.Failures.Select(f => $"{f.NetName}: {f.From}: {f.Reason} {string.Join(", ", f.Blockers)}"));
        Assert.All(BoardConnectivity.Find(board), n => Assert.True(n.Value.Count == 1, $"{n.Key} is in {n.Value.Count} pieces"));
        return result;
    }

    // Sixteen nets through a slot that holds sixteen side by side, with 0.03 mm to spare, on one layer.
    [Theory]
    [InlineData(0.09, 0.09)]
    [InlineData(0.1, 0.1)]
    [InlineData(0.2, 0.15)]
    public void A_slot_is_filled_with_as_many_tracks_as_it_holds(double width, double gap)
    {
        const int n = 16;
        var board = new TestBoard(40, 22);
        board.Rules.RemoveAll(r => r.Name is "Clearance" or "Width");
        board.Rules.Add(new PcbDesignRule("Clearance", new PcbRuleConstraint.Clearance(Mm(gap)), new PcbRuleScope.All()));
        board.Rules.Add(new PcbDesignRule("Width", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(width), Mm(width), Mm(1))), new PcbRuleScope.All()));
        var room = n * width + (n + 1) * gap + 0.03;
        var side = (22 - room) / 2;
        board.AddPad("WALL", 20, side / 2, 1, side);
        board.AddPad("WALL2", 20, 22 - side / 2, 1, side);
        for (var i = 0; i < n; i++)
        {
            board.AddPad($"N{i:00}", 4, 11 + (i - 7.5) * 1.0, 0.6, 0.5);
            board.AddPad($"N{i:00}", 36, 11 + (i - 7.5) * 1.0, 0.6, 0.5);
        }
        var result = RouteAndCheck(board, new RoutingOptions { Layers = [1], MaxPasses = 2 });
        Assert.Empty(result.Vias);
    }

    // A slot with room for four tracks has three in it, spread out; B is where the fourth would have to go.
    private static (TestBoard Board, List<IPcbTrack> Tracks) HalfFull()
    {
        var board = new TestBoard(30, 12);
        board.AddPad("WALL", 15, 2.575, 1, 5.15);
        board.AddPad("WALL2", 15, 9.425, 1, 5.15);     // 1.7 mm between them
        var tracks = new List<IPcbTrack>();
        foreach (var (net, y) in new[] { ("A", 5.5), ("B", 6.0), ("C", 6.5) })
        {
            board.AddPad(net, 3, y + (y - 6) * 3, 0.5, 0.5);
            board.AddPad(net, 27, y + (y - 6) * 3, 0.5, 0.5);
            tracks.Add(board.CreateTrack(P(3, y + (y - 6) * 3), P(12, y), Mm(0.2), 1, net));
            tracks.Add(board.CreateTrack(P(12, y), P(18, y), Mm(0.2), 1, net));
            tracks.Add(board.CreateTrack(P(18, y), P(27, y + (y - 6) * 3), Mm(0.2), 1, net));
        }
        board.AddPad("FAR", 3, 1, 0.5, 0.5);
        board.AddPad("FAR", 12, 1, 0.5, 0.5);
        tracks.Add(board.CreateTrack(P(3, 1), P(12, 1), Mm(0.2), 1, "FAR"));
        board.AddPad("NEW", 3, 5.2, 0.5, 0.5);
        board.AddPad("NEW", 27, 5.2, 0.5, 0.5);
        return (board, tracks);
    }

    [Fact]
    public void A_new_track_pushes_those_in_its_way_aside()
    {
        var (board, tracks) = HalfFull();
        var result = RouteAndCheck(board, new RoutingOptions { Layers = [1], MayMove = _ => true });

        Assert.Empty(result.Vias);
        Assert.Contains(tracks[^1], board.Tracks);                                     // nobody pressed on that one
        Assert.DoesNotContain(result.Removed, o => ReferenceEquals(o, tracks[^1]));
        Assert.NotEmpty(result.Removed);
        // Those pushed keep their order through the slot.
        double At(string net) => board.TrackList.Where(t => t.NetName == net && Math.Min(t.Start.X.ToMm(), t.End.X.ToMm()) <= 15 && Math.Max(t.Start.X.ToMm(), t.End.X.ToMm()) >= 15)
            .Select(t => t.Start.Y.ToMm() + (t.End.Y - t.Start.Y).ToMm() * (15 - t.Start.X.ToMm()) / (t.End.X - t.Start.X).ToMm()).Single();
        Assert.True(At("A") < At("NEW") && At("NEW") < At("B") && At("B") < At("C"));
    }

    [Fact]
    public void Nothing_is_pushed_that_may_not_move()
    {
        var (board, tracks) = HalfFull();
        var result = new Autorouter(board, new RoutingOptions { Layers = [1] }).Route();
        Assert.Empty(result.Removed);
        Assert.Equal("NEW", Assert.Single(result.Failures).NetName);
    }

    [Fact]
    public void Where_there_is_room_beside_nothing_is_pushed()
    {
        var board = new TestBoard(30, 12);
        board.AddPad("A", 3, 5);
        board.AddPad("A", 27, 5);
        var track = board.CreateTrack(P(3, 5), P(27, 5), Mm(0.2), 1, "A");
        board.AddPad("B", 5, 6, 0.5, 0.5);
        board.AddPad("B", 25, 6, 0.5, 0.5);
        board.AddPad("X", 15, 6.4, 0.5, 1);           // B has to go round this, on A's side
        board.AddPad("Y", 15, 9.5, 0.5, 4.5);

        var result = RouteAndCheck(board, new RoutingOptions { Layers = [1], MayMove = _ => true });

        Assert.Empty(result.Removed);
        Assert.Contains(track, board.Tracks);
    }

    [Fact]
    public void A_net_with_meeting_tracks_and_vias_is_pushed_whole()
    {
        var board = new TestBoard(30, 12);
        foreach (var (x, y) in new[] { (3.0, 6.0), (27.0, 6.0), (20.0, 9.0) }) board.AddPad("T", x, y, 0.5, 0.5, layer: x == 20 ? 2 : 1);
        board.CreateTrack(P(3, 6), P(20, 6), Mm(0.2), 1, "T");
        board.CreateTrack(P(20, 6), P(27, 6), Mm(0.2), 1, "T");
        board.CreateTrack(P(20, 6), P(20, 7), Mm(0.2), 1, "T");
        board.CreateVia(P(20, 7), Mm(0.5), Mm(0.25), 1, 2, "T");
        board.CreateTrack(P(20, 7), P(20, 9), Mm(0.2), 2, "T");
        board.AddPad("WALL", 10, 2.725, 1, 5.45);
        board.AddPad("WALL2", 10, 9.275, 1, 5.45);     // 1.1 mm: room for two, but not with one in the middle
        board.AddPad("NEW", 5, 5, 0.5, 0.5);
        board.AddPad("NEW", 15, 5, 0.5, 0.5);
        var result = RouteAndCheck(board, new RoutingOptions { Layers = [1], MayMove = _ => true });
        Assert.NotEmpty(result.Removed);
        Assert.All(result.Tracks, t => Assert.Equal(Mm(0.2), t.Width));
    }

    // Crowded boards of all kinds: whatever comes of them, it is clean, and what is not joined is said.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(24)]
    [InlineData(25)]
    [InlineData(26)]
    [InlineData(27)]
    [InlineData(28)]
    [InlineData(29)]
    [InlineData(30)]
    public void What_is_not_joined_is_reported(int seed)
    {
        var random = new Random(seed);
        var board = new TestBoard(24, 24, 2 + seed % 2 * 2);
        var last = board.Layers.Count;
        var taken = new List<(double X, double Y)>();
        for (var i = 0; i < 90; i++)
        {
            double x = Math.Round(1.2 + random.NextDouble() * 21.6, 3), y = Math.Round(1.2 + random.NextDouble() * 21.6, 3);
            if (taken.Any(t => Math.Abs(t.X - x) < 1.3 && Math.Abs(t.Y - y) < 1.3)) continue;
            taken.Add((x, y));
            board.AddPad($"N{random.Next(22)}", x, y, 0.4 + random.NextDouble() * 0.6, 0.4 + random.NextDouble() * 0.6, layer: random.Next(4) == 0 ? last : 1);
        }
        for (var round = 0; round < 2; round++)
        {
            // Half of the nets first; then the rest, with those there free to move.
            var nets = board.PadList.Select(p => p.NetName!).Distinct().Where(n => round == 1 || int.Parse(n[1..]) % 2 == 0).ToList();
            var result = new Autorouter(board, new RoutingOptions { Nets = nets, MaxPasses = 8, MayMove = round == 1 ? _ => true : null }).Route();
            result.Apply(board);
            Assert.Equal([], ClearanceCheck.Run(board).Select(v => v.Description));
            var open = BoardConnectivity.Find(board).Where(n => n.Value.Count > 1 && nets.Contains(n.Key)).Select(n => n.Key).Order();
            Assert.Equal([], open.Except(result.Failures.Select(f => f.NetName)));
        }
    }

    private static double Length(RoutingResult result) => result.Tracks.Sum(t => Math.Sqrt(Math.Pow((t.End.X - t.Start.X).ToMm(), 2) + Math.Pow((t.End.Y - t.Start.Y).ToMm(), 2)));

    [Fact]
    public void A_net_of_three_meets_on_the_way()
    {
        var board = new TestBoard(20, 20);
        board.AddPad("T", 3, 5, 0.5, 0.5);
        board.AddPad("T", 15, 5, 0.5, 0.5);
        board.AddPad("T", 9, 15, 0.5, 0.5);
        var result = RouteAndCheck(board, new RoutingOptions { Layers = [1] });
        Assert.InRange(Length(result), 20.96, 20.98);      // two diagonals and a straight; from pad to pad it is 24.97
    }

    [Fact]
    public void A_joint_is_taken_up_with_what_it_joins()
    {
        // Many nets of three and four in little room: joints come and go as they fight over it.
        var board = new TestBoard(20, 20);
        for (var n = 0; n < 9; n++)
            for (var k = 0; k < 4; k++) board.AddPad($"N{n}", 2 + 4.0 * k + n % 3 * 1.3, 2 + (n * 5 + k * 7) % 16 + n / 3 * 0.4, 0.4, 0.4);
        RouteAndCheck(board, new RoutingOptions());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_track_is_narrow_only_where_it_has_to_be(bool bands)
    {
        // Out between two pads with room for 0.2, on a net that is to be 0.5 wide.
        var board = new TestBoard(40, 20, 1);
        board.AddPad("P", 5, 10, 0.3, 0.3);
        board.AddPad("P", 35, 10, 1, 1);
        board.AddPad("WALL", 8, 5.15, 1, 9.3);
        board.AddPad("WALL2", 8, 14.85, 1, 9.3);         // 0.4 + 0.2 mm between them
        board.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.TrackWidth);
        board.Rules.Add(new PcbDesignRule("Width", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.1), Mm(0.5), Mm(1))), new PcbRuleScope.All()));
        var result = RouteAndCheck(board, new RoutingOptions { Bands = bands });
        var narrow = result.Tracks.Where(t => t.Width < Mm(0.49)).ToList();
        Assert.NotEmpty(narrow);
        Assert.All(narrow, t => Assert.InRange(Math.Max(t.Start.X.ToMm(), t.End.X.ToMm()), 5, 11));
        Assert.Contains(result.Tracks, t => t.Width == Mm(0.5) && Math.Max(t.Start.X.ToMm(), t.End.X.ToMm()) > 30);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_track_thin_at_a_pad_goes_where_there_is_room_for_its_width_from_there_on(bool bands)
    {
        // A pin with others beside it, which only a thin track can leave; on the straight way from it another place with room for no more, and room round that.
        var board = new TestBoard(40, 20, 1);
        for (var i = -1; i <= 1; i++) board.AddPad(i == 0 ? "P" : $"PIN{i}", 5, 10 + i * 0.6, 1.5, 0.3);
        board.AddPad("P", 35, 10, 1, 1);
        board.AddPad("WALL", 20, 9.2, 1, 1);
        board.AddPad("WALL2", 20, 10.8, 1, 1);
        board.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.TrackWidth);
        board.Rules.Add(new PcbDesignRule("Width", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.1), Mm(0.5), Mm(1))), new PcbRuleScope.All()));
        var result = RouteAndCheck(board, new RoutingOptions { Bands = bands });
        Assert.All(result.Tracks.Where(t => t.Width < Mm(0.49)), t => Assert.InRange(Math.Max(t.Start.X.ToMm(), t.End.X.ToMm()), 5, 8));
        Assert.InRange(Length(result), 30, 32.5);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.1, 0.3)]
    [InlineData(0.35, 0.15)]
    public void A_ball_grid_is_led_out_to_a_connector(double dx, double dy)
    {
        // Eight by eight balls, 0.8 mm apart, each to a pin of two rows beside it, in an order that suits neither.
        var board = new TestBoard(40, 30, 4);
        for (var i = 0; i < 64; i++)
        {
            board.AddPad($"B{i}", 8 + dx + i % 8 * 0.8, 12 + dy + i / 8 * 0.8, 0.4, 0.4);
            board.AddPad($"B{i}", 30 + i % 2 * 2.5, 3 + i / 2 * 0.75, 1.5, 0.4);
        }
        board.Rules.RemoveAll(r => r.Constraint is PcbRuleConstraint.TrackWidth or PcbRuleConstraint.Clearance);
        board.Rules.Add(new PcbDesignRule("Clearance", new PcbRuleConstraint.Clearance(Mm(0.1)), new PcbRuleScope.All()));
        board.Rules.Add(new PcbDesignRule("Width", new PcbRuleConstraint.TrackWidth(new PcbValueRange(Mm(0.1), Mm(0.1), Mm(0.2))), new PcbRuleScope.All()));
        RouteAndCheck(board, new RoutingOptions { DefaultClearance = Mm(0.1), DefaultViaDiameter = Mm(0.4), DefaultViaHole = Mm(0.2) });
    }
}
