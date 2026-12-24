using OriginalCircuit.Eda.Primitives;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

// Lines for fast signals: round corners, and vias along both sides.
public class LineTests
{
    private static double Apart(CoordPoint a, CoordPoint b) => Math.Sqrt(Math.Pow((a.X - b.X).ToMm(), 2) + Math.Pow((a.Y - b.Y).ToMm(), 2));

    // Pads joined by a track with the corners given.
    private static TestBoard Line(int layers, params (double X, double Y)[] points)
    {
        var b = new TestBoard(40, 40, layers);
        b.AddPad("RF", points[0].X, points[0].Y, 0.5, 0.5);
        b.AddPad("RF", points[^1].X, points[^1].Y, 0.5, 0.5);
        foreach (var (p, q) in points.Zip(points.Skip(1))) b.CreateTrack(P(p.X, p.Y), P(q.X, q.Y), Mm(0.3), 1, "RF");
        return b;
    }

    private static void IsWhole(TestBoard b)
    {
        Assert.Equal([], ClearanceCheck.Run(b).Select(v => v.Description));
        Assert.All(BoardConnectivity.Find(b), n => Assert.Single(n.Value));
    }

    [Theory]
    [InlineData(30, 10)]      // turned left
    [InlineData(10, 30)]      // and right
    public void A_corner_becomes_an_arc(double x, double y)
    {
        var b = Line(2, (5, y), (20, y), (20, x));
        var before = BoardLengthsOf(b);
        var result = CornerRounding.Plan(b, ["RF"]);
        Assert.Equal(2, b.TrackList.Count);                 // nothing yet
        result.Apply(b);

        var arc = Assert.Single(b.ArcList);
        Assert.Equal(0.9, arc.Radius.ToMm(), 4);
        Assert.Equal(90, arc.EndAngle - arc.StartAngle, 3);
        Assert.Null(Assert.Single(result.Corners).Reason);
        IsWhole(b);
        // The arc saves (2 - pi / 2) of its radius.
        Assert.Equal(before - (2 - Math.PI / 2) * 0.9, BoardLengthsOf(b), 2);

        static double BoardLengthsOf(TestBoard b) => new BoardLengths(b).Net("RF").Length.ToMm();
    }

    [Fact]
    public void Corners_near_each_other_share_the_track_between_them()
    {
        var b = Line(2, (5, 10), (20, 10), (20, 12), (35, 12));
        var result = CornerRounding.Plan(b, ["RF"], Mm(3));
        result.Apply(b);
        Assert.Equal(2, b.ArcList.Count);
        Assert.All(b.ArcList, a => Assert.Equal(1, a.Radius.ToMm(), 3));
        Assert.All(result.Corners, c => Assert.Contains("too short", c.Reason));
        IsWhole(b);
    }

    [Fact]
    public void An_arc_is_smaller_where_something_is_in_the_way()
    {
        var b = Line(2, (5, 10), (20, 10), (20, 30));
        b.AddPad("X", 18.2, 11.8, 0.5, 0.5);          // an arc of 6 mm would run over it, one of 4 passes outside
        var result = CornerRounding.Plan(b, ["RF"], Mm(6));
        result.Apply(b);
        var arc = Assert.Single(b.ArcList);
        Assert.InRange(arc.Radius.ToMm(), 3, 4.5);
        Assert.Contains("from pad", Assert.Single(result.Corners).Reason);
        IsWhole(b);
    }

    [Fact]
    public void Where_more_than_two_tracks_meet_nothing_is_rounded()
    {
        var b = Line(2, (5, 10), (20, 10), (20, 30));
        b.AddPad("RF", 30, 10, 0.5, 0.5);
        b.CreateTrack(P(20, 10), P(30, 10), Mm(0.3), 1, "RF");
        Assert.Empty(CornerRounding.Plan(b, ["RF"]).Corners);
    }

    private static TestBoard Grounded(params (double X, double Y)[] points)
    {
        var b = Line(2, points);
        b.AddZone("GND", 1, Box(1, 1, 39, 39));
        b.AddZone("GND", 2, Box(1, 1, 39, 39));
        b.Poured.RemoveAll(s => s.Layer == 1);          // to be poured round the line later
        for (var i = 0; i < 3; i++) b.AddPad("GND", 3 + i * 3, 36, 1, 1, 1, 0.5);
        return b;
    }

    [Fact]
    public void A_fence_runs_along_both_sides()
    {
        var b = Grounded((5, 10), (20, 10), (20, 30));
        CornerRounding.Plan(b, ["RF"], Mm(3)).Apply(b);
        var result = new ViaStitcher(b).Fence(["RF"], options: new FenceOptions { Pitch = Mm(1), Gap = Mm(0.4) });
        Assert.Empty(result.Gaps);
        Assert.All(result.Vias, v => Assert.Equal("GND", v.NetName));
        Assert.InRange(result.Vias.Count, 66, 72);          // 35 mm of line less the corner, on two sides
        // Each as far from the line as it should be, whichever way that runs.
        var off = 0.15 + 0.4 + result.Vias[0].Diameter.ToMm() / 2;
        double ToLine(CoordPoint p) => b.TrackList.Select(t => CopperShape.SegmentDistance(Pt.Of(p), Pt.Of(p), Pt.Of(t.Start), Pt.Of(t.End)).D / LayoutBoard.Millimetre)
            .Append(p.X.ToMm() > 17 && p.Y.ToMm() < 13 ? Math.Abs(Apart(p, b.ArcList[0].Center) - 3) : 99).Min();      // the arc's quarter of its circle
        Assert.All(result.Vias, v => Assert.InRange(ToLine(v.Location), off - 0.02, off + 0.02));
        result.Apply(b);
        Assert.DoesNotContain(ClearanceCheck.Run(b), v => v.Description.Contains("via"));
    }

    [Fact]
    public void The_frequency_sets_how_near_the_vias_are()
    {
        var b = Grounded((5, 10), (35, 10));
        // At 10 GHz a wave is 14.6 mm long in glass and epoxy of 4.2.
        Assert.Equal(0.731, new ViaStitcher(b).Fence(["RF"], options: new FenceOptions { Vias = new StitchOptions { Diameter = Mm(0.4), HoleSize = Mm(0.2) } }).Pitch.ToMm(), 3);
        Assert.Equal(2.439, new ViaStitcher(b).Fence(["RF"], options: new FenceOptions { Frequency = 3 }).Pitch.ToMm(), 2);
    }

    [Fact]
    public void A_pair_is_fenced_as_one_line()
    {
        var b = Grounded((5, 10), (35, 10));
        b.AddPad("RN", 5, 10.6, 0.3, 0.3);
        b.CreateTrack(P(5, 10.5), P(35, 10.5), Mm(0.3), 1, "RN");
        b.PairList.Add(new Pair("RF", "RF", "RN"));
        var result = new ViaStitcher(b).Fence(["RF", "RN"], "GND", new FenceOptions { Pitch = Mm(1), Gap = Mm(0.4) });
        Assert.Empty(result.Gaps);
        var off = 0.15 + 0.4 + result.Vias[0].Diameter.ToMm() / 2;
        // One row below the one net and one above the other, and none in between.
        Assert.Equal([Math.Round(10 - off, 2), Math.Round(10.5 + off, 2)], result.Vias.Select(v => Math.Round(v.Location.Y.ToMm(), 2)).Distinct().Order());
        Assert.InRange(result.Vias.Count, 60, 64);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_fence_leaves_a_supply_its_area(bool cut)
    {
        var b = new TestBoard(40, 40, 4);
        b.AddPad("RF", 5, 10, 0.5, 0.5);
        b.AddPad("RF", 35, 10, 0.5, 0.5);
        b.CreateTrack(P(5, 10), P(35, 10), Mm(0.3), 1, "RF");
        for (var i = 0; i < 3; i++) b.AddPad("GND", 3 + i * 3, 36, 1, 1, All, 0.5);
        for (var i = 0; i < 3; i++) b.AddPad("5V", 18 + i, 36, 1, 1, All, 0.5);
        b.AddZone("GND", 2, Box(1, 1, 39, 39));
        b.AddZone("GND", 4, Box(1, 1, 39, 39));
        b.AddZone("5V", 3, Box(16, 5, 24, 37));
        var result = new ViaStitcher(b).Fence(["RF"], "GND", new FenceOptions { Pitch = Mm(0.7), Gap = Mm(0.4), CutSupplies = cut });
        // On each side, what the holes for its vias leave of the 8 mm the supply is wide: 0.5 mm vias with 0.15 round them.
        foreach (var side in result.Vias.Where(v => v.Location.X.ToMm() is > 16 and < 24).GroupBy(v => v.Location.Y.ToRaw()))
        {
            var left = 8 - side.Count() * 0.8;
            if (cut) Assert.True(left < 1);
            else Assert.InRange(left, 4, 6);
        }
        Assert.Equal(cut, result.Gaps.Count == 0);
        Assert.All(result.Gaps, g => Assert.Contains("5V's area on L3", g.Reason));
    }

    [Fact]
    public void No_via_goes_into_a_cutout_of_the_pours()
    {
        var b = Grounded((5, 10), (35, 10));
        b.KeepoutList.Add(new Keepout([P(18, 8), P(22, 8), P(22, 12), P(18, 12)], [1], BlocksTracks: false, BlocksVias: false));
        var result = new ViaStitcher(b).Fence(["RF"], "GND", new FenceOptions { Pitch = Mm(1), Gap = Mm(0.4) });
        Assert.DoesNotContain(result.Vias, v => v.Location.X.ToMm() is > 17.8 and < 22.2);
        Assert.Equal(2, result.Gaps.Count);
        Assert.All(result.Gaps, g => Assert.Contains("cutout of the pours on L1", g.Reason));
        var stitched = new ViaStitcher(b).Stitch([P(16, 14), P(24, 14), P(24, 6), P(16, 6)], "GND", new StitchOptions { Pitch = Mm(1) });
        Assert.NotEmpty(stitched.Vias);
        Assert.DoesNotContain(stitched.Vias, v => v.Location.X.ToMm() is > 17.8 and < 22.2 && v.Location.Y.ToMm() is > 7.8 and < 12.2);
    }

    [Fact]
    public void A_gap_in_the_fence_is_told()
    {
        var b = Grounded((5, 10), (35, 10));
        b.AddPad("X", 20, 11.5, 4, 1.5);
        var result = new ViaStitcher(b).Fence(["RF"], "GND", new FenceOptions { Pitch = Mm(1), Gap = Mm(0.4) });
        var gap = Assert.Single(result.Gaps);
        Assert.InRange(gap.Length.ToMm(), 4, 6);
        Assert.InRange(gap.From.X.ToMm(), 16, 18);
        Assert.Contains("pad", gap.Reason);
        result.Apply(b);
        Assert.DoesNotContain(ClearanceCheck.Run(b), v => v.Description.Contains("via"));
    }

    [Fact]
    public void Both_can_be_asked_for_in_a_list_of_edits()
    {
        var b = Grounded((5, 10), (20, 10), (20, 30));
        var text = BoardEdits.Parse("""[{"do": "round", "nets": "RF", "radius": 2}, {"do": "fence", "nets": "RF", "pitch": 1.5}]""").Run(b).ToText();
        Assert.Contains("1 of 1 corners rounded", text);
        Assert.Contains("1.5 mm apart", text);
        Assert.Single(b.ArcList);
        Assert.InRange(b.ViaList.Count, 40, 50);
    }
}
