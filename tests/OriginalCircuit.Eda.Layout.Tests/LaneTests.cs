using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class LaneTests
{
    private const int Pins = 16;
    private static readonly string[] Nets = Enumerable.Range(0, Pins).Select(i => $"D{i:00}").ToArray();

    // A connector of two rows of eight, one above the other, 0.8 mm from pin to pin. Net 0 is at the bottom; the even nets are in the right
    // row, or in the left.
    private static Part Connector(TestBoard b, string name, double x, double y, bool evenRight, Func<int, string>? net = null)
    {
        var part = b.AddPart(name, x, y);
        for (var i = 0; i < Pins; i++) b.AddPad(part, net?.Invoke(i) ?? Nets[i], i % 2 == 0 == evenRight ? 2 : -2, (i / 2 - 3.5) * 0.8, 1.4, 0.45);
        return part;
    }

    // Four layers, the second a ground, and a connector at each end.
    private static TestBoard Board(bool isMirrored, Func<int, string>? net = null)
    {
        var b = new TestBoard(80, 50, 4);
        b.AddZone("GND", 2, Box(0.5, 0.5, 79.5, 49.5));
        Connector(b, "J1", 10, 15, true);
        Connector(b, "J2", 70, 30, !isMirrored, net);
        return b;
    }

    private static LaneResult Lay(TestBoard b, LaneOptions? options = null, IReadOnlyList<string>? nets = null)
    {
        var result = BusLanes.Plan(b, nets ?? Nets, options);
        result.Apply(b);
        // The ground has not been poured again round the new vias.
        Assert.Equal([], ClearanceCheck.Run(b).Select(v => v.Description).Where(d => !d.StartsWith("zone")));
        var refused = result.Refused.Select(r => r.NetName).ToHashSet();
        Assert.All(BoardConnectivity.Find(b).Where(n => (nets ?? Nets).Contains(n.Key) && !refused.Contains(n.Key)), n => Assert.Single(n.Value));
        // Everything goes straight or askew.
        Assert.All(b.TrackList, t =>
        {
            double dx = Math.Abs((t.End.X - t.Start.X).ToMm()), dy = Math.Abs((t.End.Y - t.Start.Y).ToMm());
            Assert.True(dx < 0.0002 || dy < 0.0002 || Math.Abs(dx - dy) < 0.0002, $"{t.NetName}: {dx} by {dy}");
        });
        return result;
    }

    // Where the tracks of a layer cross a line up the board, from the lowest, and how much nearer they are than there: 0.71 where they go askew.
    private static (string Net, double Y, double Lean)[] Across(TestBoard b, int layer, double x) => b.TrackList.Where(t => t.Layer == layer)
        .Select(t => (Net: t.NetName!, X0: t.Start.X.ToMm(), Y0: t.Start.Y.ToMm(), X1: t.End.X.ToMm(), Y1: t.End.Y.ToMm()))
        .Where(t => Math.Min(t.X0, t.X1) <= x && Math.Max(t.X0, t.X1) > x).Select(t => (t.Net, t.Y0 + (t.Y1 - t.Y0) * (x - t.X0) / (t.X1 - t.X0), Math.Abs(t.X1 - t.X0) / Math.Sqrt(Math.Pow(t.X1 - t.X0, 2) + Math.Pow(t.Y1 - t.Y0, 2))))
        .OrderBy(t => t.Item2).ToArray();

    private static double[] Steps((string Net, double Y, double Lean)[] at) => at.Zip(at.Skip(1)).Select(p => Math.Round((p.Second.Y - p.First.Y) * p.First.Lean, 3)).ToArray();

    [Fact]
    public void A_bus_is_laid_in_even_lanes_with_no_more_vias_than_it_takes()
    {
        var b = Board(isMirrored: true);
        var result = Lay(b);
        Assert.Empty(result.Refused);
        Assert.Equal([8, 8], result.Groups.Select(g => g.NetNames.Count));
        // The rows in front need none, and those behind them one at each end.
        Assert.Equal(Nets.Where((_, i) => i % 2 == 1), result.Vias.GroupBy(v => v.NetName).Where(g => g.Count() == 2).Select(g => g.Key).Order());
        Assert.Equal(16, result.Vias.Count);
        foreach (var g in result.Groups)
        {
            Assert.Equal(Mm(0.4), g.Pitch);
            var at = Across(b, g.Layer, 25);
            Assert.Equal(g.NetNames, at.Select(a => a.Net));
            Assert.All(Steps(at), s => Assert.Equal(0.4, s, 2));
        }
        // One within the other: each net bends as often as its neighbours.
        Assert.Single(result.Groups[0].NetNames.Select(n => b.TrackList.Count(t => t.NetName == n && t.Start.X.ToMm() > 25 && t.End.X.ToMm() < 55)).Distinct());
    }

    [Fact]
    public void Rows_that_are_front_at_one_end_and_rear_at_the_other_get_staggered_vias()
    {
        var b = Board(isMirrored: false);
        var result = Lay(b);
        Assert.Empty(result.Refused);
        Assert.Equal([(3, 8), (4, 8)], result.Groups.Select(g => (g.Layer, g.NetNames.Count)));
        Assert.All(result.Vias.GroupBy(v => v.NetName), g => Assert.Equal(2, g.Count()));
        // Those of the front row at J1 stand in two rows, so that the others get through.
        Assert.Equal(2, result.Vias.Where(v => int.Parse(v.NetName[1..]) % 2 == 0 && v.Location.X.ToMm() < 40).Select(v => Math.Round(v.Location.X.ToMm(), 2)).Distinct().Count());
    }

    [Fact]
    public void Lanes_keep_to_the_layers_given_in_their_order()
    {
        Assert.Equal([4, 1], Lay(Board(true), new LaneOptions { Layers = [4, 1] }).Groups.Select(g => g.Layer).Distinct().OrderByDescending(l => l));
        Assert.All(Lay(Board(true), new LaneOptions { Layers = [3] }).Groups, g => Assert.Equal(3, g.Layer));
        Assert.All(Lay(Board(true), new LaneOptions { MayUse = (_, layer) => layer == 4 }).Groups, g => Assert.Equal(4, g.Layer));
    }

    [Fact]
    public void Lanes_go_round_what_is_in_the_way()
    {
        var b = Board(true);
        b.AddPad("BLOCK", 40, 20, 4, 24, All, 1);
        Assert.Empty(Lay(b).Refused);
        Assert.All(new[] { 1, 3 }.SelectMany(l => Across(b, l, 40)), a => Assert.True(a.Y > 32));

        // So does an area they are kept out of, though nothing is there.
        b = Board(true);
        var area = new RoutingArea([P(35, 8), P(45, 8), P(45, 49), P(35, 49)], double.PositiveInfinity);
        Assert.Empty(Lay(b, new LaneOptions { Areas = [area] }).Refused);
        Assert.All(new[] { 1, 3 }.SelectMany(l => Across(b, l, 40)), a => Assert.True(a.Y < 8));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(42)]
    public void Lanes_go_along_a_path_and_as_wide_as_they_are_told(double y)
    {
        var b = Board(true);
        Assert.Empty(Lay(b, new LaneOptions { Path = [P(25, y), P(55, y)], Corridor = Mm(5.6) }).Refused);
        foreach (var layer in new[] { 1, 3 })
        {
            var at = Across(b, layer, 40);
            Assert.Equal(8, at.Length);
            Assert.All(at, a => Assert.InRange(a.Y, y - 3, y + 3));
            Assert.All(Steps(at), s => Assert.Equal(0.7, s, 2));
        }
    }

    [Fact]
    public void The_two_of_a_pair_are_next_to_each_other_at_its_gap()
    {
        var b = new TestBoard(60, 40);
        Part from = b.AddPart("J1", 8, 15), to = b.AddPart("J2", 52, 25);
        b.Rules.Add(new PcbDesignRule("Pairs", new PcbRuleConstraint.PairGap(new PcbValueRange(Mm(0.1), Mm(0.15), Mm(0.2)))
        {
            WidthByLayer = new Dictionary<int, PcbValueRange> { [1] = new(Mm(0.15), Mm(0.15), Mm(0.15)), [2] = new(Mm(0.15), Mm(0.15), Mm(0.15)) },
        }, new PcbRuleScope.All()));
        var nets = new List<string>();
        for (var i = 0; i < 4; i++)
        {
            b.PairList.Add(new Pair($"T{i}", $"T{i}_P", $"T{i}_N"));
            foreach (var (net, y) in new[] { ($"T{i}_P", i * 1.6), ($"T{i}_N", i * 1.6 + 0.6) })
            {
                nets.Add(net);
                b.AddPad(from, net, 0, y, 1.2, 0.35);
                b.AddPad(to, net, 0, y, 1.2, 0.35);
            }
        }
        var result = Lay(b, null, nets);
        Assert.Empty(result.Refused);
        Assert.Empty(result.Vias);
        var at = Across(b, 1, 30);
        Assert.Equal(nets, at.Select(a => a.Net));
        var steps = Steps(at);
        Assert.All(Enumerable.Range(0, 7), i => Assert.True(i % 2 == 0 ? Math.Abs(steps[i] - 0.3) < 0.01 : steps[i] > 0.29, $"{i}: {steps[i]}"));
    }

    [Fact]
    public void What_cannot_be_a_lane_is_told_with_the_reason()
    {
        // All mixed up at the other end.
        var b = Board(true, i => Nets[i * 5 % Pins]);
        b.CreateTrack(P(12, 12.2), P(14, 12.2), Mm(0.2), 1, Nets[0]);
        var result = Lay(b, new LaneOptions { Layers = [1] });
        Assert.Contains(result.Refused, r => r.NetName == Nets[0] && r.Reason.Contains("routed in part"));
        Assert.Contains(result.Refused, r => r.Reason.Contains("order"));
        Assert.Equal(Nets.Order(), result.Groups.SelectMany(g => g.NetNames).Concat(result.Refused.Select(r => r.NetName)).Order());
    }

    [Fact]
    public void Nets_to_another_place_are_a_bus_of_their_own()
    {
        var b = Board(true, i => i < 12 ? Nets[i] : "");
        var other = b.AddPart("J3", 40, 45);
        for (var i = 12; i < Pins; i++) b.AddPad(other, Nets[i], (i - 14) * 1.0, 0, 0.45, 1.4);
        var result = Lay(b);
        Assert.Empty(result.Refused);
        Assert.All(result.Groups, g => Assert.Single(g.NetNames.Select(n => int.Parse(n[1..]) < 12).Distinct()));
    }

    [Fact]
    public void The_bus_edit_lays_lanes_and_routes_the_rest()
    {
        var b = Board(true);
        b.CreateTrack(P(12, 12.2), P(14, 12.2), Mm(0.2), 1, Nets[0]);
        var run = BoardEdits.Parse("""{"edits": [{"do": "bus", "nets": "D*"}], "pour": false}""").Run(b);
        Assert.True(run.IsComplete);
        Assert.StartsWith("15 lanes, ", run.Edits[0].Message);
        Assert.Contains("the rest net by net", run.Edits[0].Message);
        Assert.Contains(run.Edits[0].Notes, n => n.StartsWith("no lane for D00: It is routed in part"));
        Assert.All(BoardConnectivity.Find(b).Where(n => n.Key.StartsWith('D')), n => Assert.Single(n.Value));

        b = Board(true);
        run = BoardEdits.Parse("""{"edits": [{"do": "bus", "nets": "D*", "lanes": false}], "pour": false}""").Run(b);
        Assert.DoesNotContain("lanes", run.Edits[0].Message);
        Assert.All(BoardConnectivity.Find(b).Where(n => n.Key.StartsWith('D')), n => Assert.Single(n.Value));
    }
}
