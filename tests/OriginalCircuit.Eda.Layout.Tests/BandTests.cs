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
}
