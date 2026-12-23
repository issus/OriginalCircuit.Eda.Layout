using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class TuningTests
{
    private static void Wire(TestBoard b, string net, double x1, double y1, double x2, double y2, double width = 0.2)
    {
        b.AddPad(net, x1, y1, 0.4, 0.4);
        b.AddPad(net, x2, y2, 0.4, 0.4);
        b.CreateTrack(P(x1, y1), P(x2, y2), Mm(width), 1, net);
    }

    // The board holds together, keeps its distances and is as long as it was said to be.
    private static BoardLengths Applied(TestBoard b, TuningResult result)
    {
        result.Apply(b);
        Assert.Empty(ClearanceCheck.Run(b));
        Assert.All(BoardConnectivity.Find(b), n => Assert.Single(n.Value));
        var lengths = new BoardLengths(b);
        Assert.All(result.Lengths.Where(l => b.PairList.All(p => p.Name != l.Name)), l => Assert.Equal(l.After, lengths.Net(l.Name).Length.ToMm(), 0.0015));
        return lengths;
    }

    [Theory]
    [InlineData(MeanderCorners.Chamfered, 0)]
    [InlineData(MeanderCorners.Rounded, 0)]
    [InlineData(MeanderCorners.Chamfered, 30)]
    [InlineData(MeanderCorners.Rounded, 30)]
    public void Shorter_nets_are_brought_to_the_length_of_the_longest(MeanderCorners corners, double angle)
    {
        var b = new TestBoard(80, 80);
        void Turned(string net, double y, double length)
        {
            var (c, s) = (Math.Cos(angle * Math.PI / 180), Math.Sin(angle * Math.PI / 180));
            Wire(b, net, 20 - s * y, 5 + c * y, 20 - s * y + c * length, 5 + c * y + s * length);
        }
        Turned("A", 0, 45);
        Turned("B", 6, 40);
        Turned("C", 12, 44.9);
        Turned("D", 18, 44.99);
        var result = new LengthTuner(b, new TuningOptions { Corners = corners }).MatchLengths(["A", "B", "C", "D"], Mm(0.02));
        Assert.All(result.Lengths, l => Assert.Null(l.Reason));
        Assert.Equal(["B", "C"], result.Removed.Select(t => t.NetName).Order());      // D is near enough as it is
        Assert.Equal(corners == MeanderCorners.Rounded, result.Arcs.Count > 0);
        var lengths = Applied(b, result);
        foreach (var net in new[] { "B", "C" }) Assert.Equal(44.99, lengths.Net(net).Length.ToMm(), 3);   // the middle of what is allowed
    }

    [Theory]
    [InlineData(MeanderCorners.Chamfered)]
    [InlineData(MeanderCorners.Rounded)]
    public void A_meander_with_room_on_both_sides_goes_straight_through_from_one_to_the_other(MeanderCorners corners)
    {
        var b = new TestBoard(60, 40);
        Wire(b, "SHORT", 5, 20, 25, 20);
        Wire(b, "ABOVE", 5, 23, 25, 23);
        Wire(b, "BELOW", 5, 17, 25, 17);
        // 2.6 mm each way, and a leg every 0.8 mm.
        var result = new LengthTuner(b, new TuningOptions { Corners = corners }).MatchLengths(["SHORT"], Mm(0.02), Mm(95));
        Assert.Null(Assert.Single(result.Lengths).Reason);
        Assert.Contains(result.Tracks, t => t.Start.X == t.End.X && Math.Abs((t.End.Y - t.Start.Y).ToMm()) > 4.5);
        Applied(b, result);
    }

    [Fact]
    public void What_is_left_short_is_tried_first_the_next_time()
    {
        // M has just enough room on both its sides together. A is shorter, and takes some of that, though it has plenty on its other side farther on.
        var b = new TestBoard(80, 60);
        Wire(b, "LONG", 5, 40, 38, 40);
        Wire(b, "A", 5, 11.6, 16.9, 11.6);
        Wire(b, "M", 5, 10, 17, 10);
        b.CreateTrack(P(4, 12.3), P(10, 12.3), Mm(0.2), 1, "WALL");
        b.CreateTrack(P(4, 8.4), P(35, 8.4), Mm(0.2), 1, "WALL2");
        b.ClassList.Add(new PcbClass(PcbClassKind.Net, "BUS", ["LONG", "A", "M"]));
        b.Rules.Add(new PcbDesignRule("Match", new PcbRuleConstraint.MatchedLength(Mm(0.1)), new PcbRuleScope.Test(PcbScopeTest.NetClass, "BUS")));
        var options = new TuningOptions();
        Assert.Contains(new LengthTuner(b, options).TuneToRules().Lengths, l => l.Reason is not null);
        var result = LengthTuner.MatchToRules(b, options);
        Assert.All(result.Lengths, l => Assert.Null(l.Reason));
        Applied(b, result);
    }

    [Fact]
    public void Meanders_keep_clear_of_what_is_there_and_say_when_there_is_no_room()
    {
        var b = new TestBoard(60, 40);
        Wire(b, "LONG", 5, 35, 50, 35);
        Wire(b, "SHORT", 5, 20, 45, 20);
        Wire(b, "ABOVE", 5, 21, 45, 21);
        Wire(b, "NEAR", 5, 18.5, 30, 18.5);        // below it there is room only on the right
        Wire(b, "SHUT", 5, 5, 45, 5);
        b.CreateTrack(P(5.6, 5.35), P(44.4, 5.35), Mm(0.2), 1, "S1");
        b.CreateTrack(P(5.6, 4.65), P(44.4, 4.65), Mm(0.2), 1, "S2");
        var result = new LengthTuner(b).MatchLengths(["LONG", "SHORT", "SHUT"], Mm(0.05));
        var done = result.Lengths.ToDictionary(l => l.Name);
        Assert.Null(done["SHORT"].Reason);
        Assert.Contains("no room", done["SHUT"].Reason);
        Assert.Equal(done["SHUT"].Before, done["SHUT"].After, 6);
        Applied(b, result);
    }

    [Theory]
    [InlineData(MeanderCorners.Chamfered)]
    [InlineData(MeanderCorners.Rounded)]
    public void A_pair_is_lengthened_as_one_and_stays_coupled(MeanderCorners corners)
    {
        var b = new TestBoard(60, 40);
        b.Rules.Insert(0, new PcbDesignRule("Pair", new PcbRuleConstraint.PairGap(new PcbValueRange(Mm(0.15), Mm(0.15), Mm(0.15))), new PcbRuleScope.All()));
        foreach (var (name, y, x) in new[] { ("D0", 10.0, 45.0), ("D1", 20.0, 41.0) })
        {
            b.PairList.Add(new Pair(name, name + "_P", name + "_N"));
            Wire(b, name + "_P", 5, y, x, y, 0.1);
            Wire(b, name + "_N", 5, y + 0.25, x, y + 0.25, 0.1);
        }
        // Pads as narrow as the tracks, so that they keep to the gap.
        var narrow = new TestBoard(60, 40);
        narrow.Rules.Clear();
        narrow.Rules.AddRange(b.Rules);
        narrow.PairList.AddRange(b.PairList);
        foreach (var p in b.PadList) narrow.AddPad(p.NetName!, p.Location.X.ToMm(), p.Location.Y.ToMm(), 0.1, 0.1);
        foreach (var t in b.TrackList) narrow.CreateTrack(t.Start, t.End, t.Width, t.Layer, t.NetName);
        var result = new LengthTuner(narrow, new TuningOptions { Corners = corners }).MatchLengths(["D0", "D1"], Mm(0.05));
        Assert.All(result.Lengths, l => Assert.Null(l.Reason));
        Assert.Equal(["D1_N", "D1_P"], result.Removed.Select(t => t.NetName).Order());
        var lengths = Applied(narrow, result);
        var pair = lengths.Pair(narrow.PairList[1]);
        Assert.Equal(39.975, pair.Positive.Length.ToMm(), 3);
        Assert.Equal(39.975, pair.Negative.Length.ToMm(), 3);
        Assert.True(pair.CoupledLength.ToMm() > 36, $"{pair.CoupledLength.ToMm()} mm are coupled");
        Assert.Equal(0.15, pair.LeastGap!.Value.ToMm(), 2);
    }

    [Fact]
    public void The_corners_of_a_meander_keep_clear_of_a_pad_beside_the_track()
    {
        // Room for one meander only, right up to a pad whose corner is where the track would leave for it.
        for (var x = 8.0; x < 12; x += 0.1)
        {
            var b = new TestBoard(60, 40);
            Wire(b, "LONG", 5, 35, 26, 35);
            Wire(b, "SHORT", 5, 20, 25, 20);
            b.AddPad("G1", x, 20.75, 2, 1);
            b.AddPad("G2", x, 19.25, 2, 1);
            var result = new LengthTuner(b).MatchLengths(["LONG", "SHORT"], Mm(0.05));
            Assert.All(result.Lengths, l => Assert.Null(l.Reason));
            Applied(b, result);
        }
    }

    [Fact]
    public void One_net_of_a_pair_does_not_go_on_alone_when_there_is_no_room_for_both()
    {
        var b = new TestBoard(60, 40);
        b.Rules.Insert(0, new PcbDesignRule("Pair", new PcbRuleConstraint.PairGap(new PcbValueRange(Mm(0.15), Mm(0.15), Mm(0.15))), new PcbRuleScope.All()));
        Wire(b, "LONG", 5, 35, 58, 35);
        b.PairList.Add(new Pair("D", "D_P", "D_N"));
        foreach (var (net, y) in new[] { ("D_P", 10.0), ("D_N", 10.25) })
        {
            b.AddPad(net, 5, y, 0.1, 0.1);
            b.AddPad(net, 40, y, 0.1, 0.1);
            b.CreateTrack(P(5, y), P(40, y), Mm(0.1), 1, net);
        }
        // Enough room beside each for a small meander, but not for that of a pair.
        b.CreateTrack(P(4, 9.0), P(41, 9.0), Mm(0.2), 1, "S1");
        b.CreateTrack(P(4, 11.25), P(41, 11.25), Mm(0.2), 1, "S2");
        var result = new LengthTuner(b).MatchLengths(["LONG", "D_P", "D_N"], Mm(0.05), Mm(90));
        var done = result.Lengths.ToDictionary(l => l.Name);
        Assert.Equal(done["D_P"].After, done["D_N"].After, 2);
        Assert.Contains("beside the pair", done["D_P"].Reason);
        Applied(b, result);
    }

    [Fact]
    public void Rules_say_what_to_match_and_how_far_it_may_go()
    {
        var b = new TestBoard(80, 60);
        Wire(b, "A", 5, 5, 45, 5);
        Wire(b, "B", 5, 10, 43, 10);
        Wire(b, "C", 5, 15, 40, 15);
        Wire(b, "X", 5, 20, 30, 20);
        b.PadList.Add(b.AddPad("Y", 5, 30));
        b.ClassList.Add(new PcbClass(PcbClassKind.Net, "BUS", ["A", "B", "C"]));
        b.Rules.Add(new PcbDesignRule("Match", new PcbRuleConstraint.MatchedLength(Mm(0.1)), new PcbRuleScope.Test(PcbScopeTest.NetClass, "BUS")));
        b.Rules.Add(new PcbDesignRule("Most", new PcbRuleConstraint.Length(Coord.Zero, Mm(38)), new PcbRuleScope.Test(PcbScopeTest.Net, "C")));
        var result = new LengthTuner(b).TuneToRules();
        Assert.Equal(["A", "B", "C"], result.Lengths.Select(l => l.Name).Order());
        var c = result.Lengths.Single(l => l.Name == "C");
        Assert.Equal(38, c.After, 3);
        Assert.Contains("length rule", c.Reason);
        result.Apply(b);
        Assert.Equal("C", Assert.Single(new BoardLengths(b).Check()).Subjects[0]);
    }

    [Fact]
    public void The_shorter_net_of_a_pair_is_evened_out_where_it_runs_alone_first()
    {
        var b = new TestBoard(60, 40);
        b.Rules.Insert(0, new PcbDesignRule("Pair", new PcbRuleConstraint.PairGap(new PcbValueRange(Mm(0.15), Mm(0.15), Mm(0.15))), new PcbRuleScope.All()));
        b.Rules.Add(new PcbDesignRule("Match", new PcbRuleConstraint.MatchedLength(Mm(0.02)) { BetweenNets = false, WithinPairs = true }, new PcbRuleScope.All()));
        b.PairList.Add(new Pair("D", "D_P", "D_N"));
        b.AddPad("D_P", 5, 10, 0.1, 0.1); b.AddPad("D_P", 40, 10, 0.1, 0.1);
        b.CreateTrack(P(5, 10), P(40, 10), Mm(0.1), 1, "D_P");
        // N goes on alone for 5 mm, then P's way is 0.6 mm longer by a detour of its own.
        b.AddPad("D_N", 5, 10.25, 0.1, 0.1); b.AddPad("D_N", 39.4, 10.25, 0.1, 0.1);
        b.CreateTrack(P(5, 10.25), P(39.4, 10.25), Mm(0.1), 1, "D_N");
        var result = new LengthTuner(b).TuneToRules();
        Assert.All(result.Lengths, l => Assert.Null(l.Reason));
        var lengths = Applied(b, result);
        Assert.Equal(34.99, lengths.Net("D_N").Length.ToMm(), 3);
        Assert.DoesNotContain(lengths.Check(), f => f.Kind == LengthFindingKind.UnmatchedInPair);
        // Bowed away from its partner by no more than twice its width.
        Assert.All(b.TrackList.Where(t => t.NetName == "D_N"), t => Assert.InRange(Math.Max(t.Start.Y.ToMm(), t.End.Y.ToMm()), 10.249, 10.4501));
    }
}
