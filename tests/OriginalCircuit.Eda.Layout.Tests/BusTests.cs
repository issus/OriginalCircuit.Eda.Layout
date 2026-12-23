using OriginalCircuit.Eda.Primitives;
using Xunit;

namespace OriginalCircuit.Eda.Layout.Tests;

public class BusTests
{
    private static CoordPoint P(double x, double y) => new(Coord.FromMm(x), Coord.FromMm(y));
    private static readonly string[] Bus = ["D0", "D1", "D2", "D3", "D4", "D5"];

    // Six nets from left to right, 1 mm apart, in the middle of a board 40 by 30.
    private static TestBoard Rows(bool block)
    {
        var board = new TestBoard(40, 30);
        for (var i = 0; i < Bus.Length; i++)
        {
            board.AddPad(Bus[i], 3, 12.5 + i, 0.5, 0.5);
            board.AddPad(Bus[i], 37, 12.5 + i, 0.5, 0.5);
        }
        if (block) board.AddPad("BLOCK", 20, 15, 4, 12);
        return board;
    }

    // Where each net of the bus is at an x.
    private static double[] At(TestBoard board, double x) => Bus.Select(n => board.TrackList.Where(t => t.NetName == n)
        .Select(t => (X0: t.Start.X.ToMm(), Y0: t.Start.Y.ToMm(), X1: t.End.X.ToMm(), Y1: t.End.Y.ToMm()))
        .Where(t => Math.Min(t.X0, t.X1) <= x && Math.Max(t.X0, t.X1) >= x && t.X0 != t.X1)
        .Select(t => t.Y0 + (t.Y1 - t.Y0) * (x - t.X0) / (t.X1 - t.X0)).First()).ToArray();

    private static void Route(TestBoard board, params RoutingBus[] buses)
    {
        var result = new Autorouter(board, new RoutingOptions { Layers = [1], Buses = buses }).Route();
        Assert.Empty(result.Failures);
        result.Apply(board);
        Assert.Equal([], ClearanceCheck.Run(board).Select(v => v.Description));
        Assert.All(BoardConnectivity.Find(board), n => Assert.Single(n.Value));
    }

    [Fact]
    public void A_bus_goes_round_things_on_one_side()
    {
        var alone = Rows(block: true);
        Route(alone);
        Assert.Contains(At(alone, 20), y => y > 15);
        Assert.Contains(At(alone, 20), y => y < 15);      // each its shortest way

        var together = Rows(block: true);
        Route(together, new RoutingBus(Bus));
        var at = At(together, 20);
        Assert.True(at.All(y => y > 15) || at.All(y => y < 15), string.Join(" ", at));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(26)]
    public void A_bus_goes_the_way_it_is_told(double y)
    {
        var board = Rows(block: true);
        Route(board, new RoutingBus(Bus) { Path = [P(6, 15), P(14, y), P(26, y), P(34, 15)] });
        Assert.All(At(board, 20), at => Assert.Equal(y > 15, at > 15));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(26)]
    public void A_bus_keeps_to_its_path_where_nothing_is_in_the_way(double y)
    {
        var board = Rows(block: false);
        Route(board, new RoutingBus(Bus) { Path = [P(6, 15), P(14, y), P(26, y), P(34, 15)], Corridor = Coord.FromMm(4) });
        Assert.All(At(board, 20), at => Assert.InRange(at, y - 2.1, y + 2.1));
    }

    [Fact]
    public void Others_pay_no_heed_to_the_path()
    {
        var board = Rows(block: false);
        board.AddPad("X", 14, 13, 0.5, 0.5, layer: 2);
        board.AddPad("X", 26, 13, 0.5, 0.5, layer: 2);
        var result = new Autorouter(board, new RoutingOptions { Buses = [new RoutingBus(Bus) { Layers = [1], Path = [P(6, 15), P(20, 4), P(34, 15)] }] }).Route();
        Assert.Empty(result.Failures);
        Assert.All(result.Tracks.Where(t => t.NetName != "X"), t => Assert.Equal(1, t.Layer));
        var x = Assert.Single(result.Tracks, t => t.NetName == "X");
        Assert.Equal(x.Start.Y, x.End.Y);
    }

    [Fact]
    public void A_bus_can_be_asked_for_in_a_list_of_edits()
    {
        var board = Rows(block: true);
        var run = BoardEdits.Parse("""[{"do": "bus", "nets": "D*", "path": [[6, 15], [14, 26], [26, 26], [34, 15]], "layers": 1}]""").Run(board);
        Assert.All(At(board, 20), at => Assert.True(at > 15));
        Assert.Empty(ClearanceCheck.Run(board));
        Assert.Contains("all is joined", run.ToText());
    }
}
