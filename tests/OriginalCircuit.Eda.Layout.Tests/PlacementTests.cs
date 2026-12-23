using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class PlacementTests
{
    // A two-pad part, 3 by 2 mm with its courtyard.
    private static Part Chip(TestBoard b, string name, double x, double y, string net1, string net2)
    {
        var part = b.AddPart(name, x, y).WithCourtyard(-1.5, -1, 1.5, 1).WithSolid(-1, -0.5, 1, 0.5, 0, 0.8);
        b.AddPad(part, net1, -0.8, 0, 0.8, 1);
        b.AddPad(part, net2, 0.8, 0, 0.8, 1);
        return part;
    }

    private static void Near(CoordPoint expected, CoordPoint actual) =>
        Assert.True(Math.Abs((expected.X - actual.X).ToMm()) < 0.001 && Math.Abs((expected.Y - actual.Y).ToMm()) < 0.001, $"{actual} is not {expected}");

    private static void SameKinds(IReadOnlyList<PlacementFinding> findings, params PlacementFindingKind[] kinds) => Assert.Equal(kinds.Order(), findings.Select(f => f.Kind).Order());

    [Fact]
    public void Courtyards_that_overlap_are_found_once_with_their_depth_and_touching_ones_left_alone()
    {
        var b = new TestBoard(40, 40);
        Chip(b, "C1", 10, 10, "A", "B");
        Chip(b, "C2", 12.6, 10, "B", "C");       // 0.4 mm into C1
        Chip(b, "C3", 10, 12, "A", "B");         // its courtyard touches C1's
        var f = Assert.Single(new BoardPlacement(b).Check(), f => f.Kind == PlacementFindingKind.CourtyardOverlap && f.Component!.Designator == "C1");
        Assert.Equal("C2", ((IPcbComponent)f.Other!).Designator);
        Assert.Equal(0.4, f.Actual.ToMm(), 3);
        Assert.Contains("C1 and C2 overlap by 0.4 mm", f.Message);
    }

    [Fact]
    public void Trying_a_place_tells_what_is_in_the_way_there_and_moves_nothing()
    {
        var b = new TestBoard(40, 40);
        var c = Chip(b, "C1", 10, 10, "A", "B");
        var trace = b.CreateTrack(P(5, 20.65), P(35, 20.65), Mm(0.2), 1, "ETH");
        b.CreateTrack(P(5, 30), P(35, 30), Mm(0.2), 1, "A");
        var placement = new BoardPlacement(b);
        var pose = placement.PoseOf(c);
        // The pads reach to 20.5, the track starts at 20.55.
        var hit = placement.Try(c, pose with { Location = P(20, 20) });
        Assert.Equal(2, hit.Count);
        Assert.All(hit, h => Assert.Equal((PlacementFindingKind.OnCopper, trace), (h.Kind, h.Other)));
        Assert.Equal(0.05, hit[0].Actual.ToMm(), 3);
        Assert.Empty(placement.Try(c, pose with { Location = P(20, 20), Side = PcbSide.Bottom }));
        Assert.Empty(new BoardPlacement(b, o => ReferenceEquals(o, trace)).Try(c, pose with { Location = P(20, 20) }));
        // On a track of one pad's net, the other pad is what hits it.
        Assert.Equal("B", Assert.Single(placement.Try(c, pose with { Location = P(20, 30) })).Message.Split('(', ')')[1]);
        Assert.Equal(P(10, 10), c.Location);
    }

    [Fact]
    public void The_edge_the_holes_and_the_heights_are_looked_at()
    {
        var b = new TestBoard(40, 40);
        b.Rules.Add(new PcbDesignRule("Low", new PcbRuleConstraint.ComponentHeight(Coord.Zero, Mm(2)), new PcbRuleScope.All()));
        b.Rules.Add(new PcbDesignRule("Holes", new PcbRuleConstraint.HoleToHole(Mm(0.25)), new PcbRuleScope.All()));
        var c = Chip(b, "C1", 10, 10, "A", "B");
        var j = b.AddPart("J1", 20, 20).WithCourtyard(-1, -1, 1, 1);
        b.AddPad(j, "A", 0, 0, 1.5, 1.5, 1);
        j.Height = Mm(3);
        b.CreateVia(P(20, 30), Mm(0.5), Mm(0.25), 1, 2, "A");
        var placement = new BoardPlacement(b);
        SameKinds(placement.Check(), PlacementFindingKind.Height);
        var pose = placement.PoseOf(c);
        SameKinds(placement.Try(c, pose with { Location = P(1, 10) }), PlacementFindingKind.OffBoard);
        SameKinds(placement.Try(c, pose with { Location = P(1.4, 10) }), PlacementFindingKind.NearEdge, PlacementFindingKind.OverEdge);
        SameKinds(placement.Try(c, pose with { Location = P(-5, 10) }), PlacementFindingKind.OffBoard);
        // J1's lead comes through under C1 on the bottom, next to the pad of its own net.
        SameKinds(placement.Try(c, new PartPose(P(20.5, 20.9), 90, PcbSide.Bottom)), PlacementFindingKind.LeadUnderPart);
        SameKinds(placement.Try(j, placement.PoseOf(j) with { Location = P(20.8, 30) }), PlacementFindingKind.HolesTooNear, PlacementFindingKind.Height);
    }

    [Fact]
    public void Components_keep_their_rules_distance_unless_one_passes_over_the_other()
    {
        var b = new TestBoard(40, 40);
        b.Rules.Add(new PcbDesignRule("Apart", new PcbRuleConstraint.ComponentClearance(Mm(0.5)), new PcbRuleScope.All()));
        b.AddPart("U1", 10, 10).WithCourtyard(-2, -2, 2, 2).WithSolid(-2, -2, 2, 2, 0, 1);
        var u2 = b.AddPart("U2", 14.3, 10).WithCourtyard(-2, -2, 2, 2).WithSolid(-2, -2, 2, 2, 0, 1);
        var near = Assert.Single(new BoardPlacement(b).Check());
        Assert.Equal((PlacementFindingKind.TooNear, 0.3, 0.5), (near.Kind, Math.Round(near.Actual.ToMm(), 3), Math.Round(near.Required.ToMm(), 3)));
        b.PartList.Remove(u2);
        b.AddPart("U3", 14.3, 10).WithCourtyard(-2, -2, 2, 2).WithSolid(-2, -2, 2, 2, 1.6, 3);
        Assert.Empty(new BoardPlacement(b).Check());
    }

    [Theory]
    [InlineData(0, PcbSide.Top)]
    [InlineData(90, PcbSide.Top)]
    [InlineData(0, PcbSide.Bottom)]
    [InlineData(210, PcbSide.Bottom)]
    public void Placing_puts_a_component_where_trying_it_said_it_would_be(double rotation, PcbSide side)
    {
        var b = new TestBoard(40, 40, 4);
        var c = Chip(b, "C1", 10, 10, "A", "B");
        var pose = new PartPose(P(25, 20), rotation, side);
        var placement = new BoardPlacement(b);
        var pad = placement.WithPadAt(c, c.Pads[1], P(30, 31), pose: pose);
        placement.Place(c, pad);
        Assert.Equal((30.0, 31.0), (Math.Round(c.Pads[1].Location.X.ToMm(), 3), Math.Round(c.Pads[1].Location.Y.ToMm(), 3)));
        Assert.Equal((rotation, side == PcbSide.Top ? 1 : 4), (Math.Round(c.Rotation, 6), c.Layer));
        // What it keeps in mind is what the board has: a track over pad 2 is hit by both, and only there.
        b.CreateTrack(P(30, 31), P(30.2, 31), Mm(0.2), c.Layer, "X");
        var fresh = new BoardPlacement(b);
        Assert.Equal("B", Assert.Single(fresh.Check()).Message.Split('(', ')')[1]);
        Assert.Empty(fresh.Try(c, fresh.PoseOf(c) with { Location = P(10, 10) }));
        placement.Place(c, pad with { Location = P(10, 10) });
        Assert.Empty(new BoardPlacement(b).Check());
    }

    [Fact]
    public void Parts_go_beside_others_by_their_courtyards()
    {
        var b = new TestBoard(40, 40);
        var u = b.AddPart("U1", 20, 20).WithCourtyard(-3, -2, 3, 4);
        var c = Chip(b, "C1", 5, 5, "A", "B");
        var placement = new BoardPlacement(b);
        var turned = placement.PoseOf(c) with { Rotation = 90 };   // 2 wide and 3 high
        Near(P(24.2, 21), placement.Beside(c, Direction.Right, u, Mm(0.2), pose: turned).Location);
        Near(P(15.5, 19), placement.Beside(c, Direction.Left, u, Coord.Zero, LineUp.LowEdges).Location);
        Near(P(21.5, 25), placement.Beside(c, Direction.Up, u, Coord.Zero, LineUp.HighEdges).Location);
        Near(P(20, 17), placement.Beside(c, Direction.Down, u, Coord.Zero, LineUp.Origins).Location);
        placement.Place(c, placement.Beside(c, Direction.Right, u, Mm(0.2), pose: turned));
        Assert.Empty(placement.Check());
    }

    [Fact]
    public void A_group_moves_as_a_block_with_the_copper_that_is_its_own()
    {
        var b = new TestBoard(60, 60);
        var c1 = Chip(b, "C1", 10, 10, "A", "B");
        var c2 = Chip(b, "C2", 16, 10, "B", "C");
        b.AddPad("C", 30, 10);
        var own = b.CreateTrack(P(10.8, 10), P(15.2, 10), Mm(0.2), 1, "B");
        var via = b.CreateVia(P(13, 10), Mm(0.5), Mm(0.25), 1, 2, "B");
        var out1 = b.CreateTrack(P(16.8, 10), P(30, 10), Mm(0.2), 1, "C");
        b.CreateTrack(P(5, 40), P(50, 40), Mm(0.2), 1, "X");
        var placement = new BoardPlacement(b);
        Assert.Empty(placement.TryGroup([c1, c2], Mm(20), Mm(10)));
        Assert.Contains(placement.TryGroup([c1, c2], Coord.Zero, Mm(30)), f => f.Component is null && f.Message.StartsWith("via (B)"));
        // Turned a quarter about the middle of the block, (13, 10): C1 below C2.
        Assert.Equal(new object[] { own, via }.ToHashSet(), placement.MoveGroup([c1, c2], Mm(20), Mm(10), 90).ToHashSet());
        Near(P(33, 17), c1.Location);
        Near(P(33, 23), c2.Location);
        Assert.Equal(90, c1.Rotation);
        Near(P(33, 17.8), own.Start);
        Near(P(33, 22.2), own.End);
        Near(P(33, 20), via.Location);
        Assert.Equal(P(16.8, 10), out1.Start);
        Assert.Single(BoardConnectivity.Find(b)["B"]);
        Assert.Empty(ClearanceCheck.Run(b));
    }

    [Fact]
    public void A_loop_through_pads_has_an_area_and_a_length()
    {
        var b = new TestBoard(40, 40);
        var loop = BoardPlacement.Loop([b.AddPad("VIN", 5, 5), b.AddPad("SW", 9, 5), b.AddPad("GND", 9, 8)]);
        Assert.Equal((6.0, 12.0), (Math.Round(loop.Area, 3), Math.Round(loop.Length.ToMm(), 3)));
    }

    [Fact]
    public void Pads_are_listed_in_the_order_a_net_reaches_them()
    {
        var b = new TestBoard(60, 40, 2);
        var j = b.AddPart("J1", 5, 10); var d = b.AddPart("D1", 15, 10); var u = b.AddPart("U1", 40, 10); var r = b.AddPart("R1", 25, 20);
        var from = b.AddPad(j, "USB", 0, 0); b.AddPad(d, "USB", 0, 0); b.AddPad(u, "USB", 0, 0); b.AddPad(r, "USB", 0, 0);
        b.CreateTrack(P(5, 10), P(15, 10), Mm(0.2), 1, "USB");
        b.CreateTrack(P(15, 10), P(30, 10), Mm(0.2), 1, "USB");
        b.CreateVia(P(30, 10), Mm(0.5), Mm(0.25), 1, 2, "USB");
        b.CreateTrack(P(30, 10), P(39.8, 10), Mm(0.2), 2, "USB");
        b.CreateVia(P(39.8, 10), Mm(0.5), Mm(0.25), 1, 2, "USB");
        b.CreateTrack(P(25, 10), P(25, 20), Mm(0.2), 1, "USB");   // branches off in the middle of a track
        var steps = new BoardPlacement(b).PathFrom(from);
        Assert.Equal([("D1", 10.0, 0, null), ("R1", 30.0, 0, "D1"), ("U1", 35.0, 2, "D1")],
            steps.Select(s => (s.Component!.Designator!, Math.Round(s.Distance.ToMm(), 3), s.Vias, s.Behind is { } p ? b.PartList.First(c => c.Pads.Contains(p)).Designator : null)));
    }

    [Theory]
    [InlineData(0, 90.0, false)]
    [InlineData(90, 180.0, true)]
    [InlineData(180, 270.0, false)]
    public void A_connector_opens_where_its_body_reaches_beyond_its_pads(double rotation, double opens, bool faces)
    {
        var b = new TestBoard(60, 60);
        var j = b.AddPart("J1", 6, 30).WithCourtyard(-4, -1, 4, 6);
        for (var x = -3; x <= 3; x++) b.AddPad(j, $"P{x}", x, 0, 0.5, 1);
        j.RotateBy(rotation);
        var facing = new BoardPlacement(b).Facing(j)!;
        Assert.Equal((opens, 180.0, faces), (Math.Round(facing.Opening!.Value, 6), facing.Edge, facing.FacesEdge));
        // Told the way it opens, on either side of the board.
        Assert.Equal(opens, new BoardPlacement(b).Facing(j, 90)!.Opening!.Value, 6);
        j.Flip();
        Assert.Equal((180 - opens + 360) % 360, new BoardPlacement(b).Facing(j)!.Opening!.Value, 6);
        Assert.Equal((180 - opens + 360) % 360, new BoardPlacement(b).Facing(j, 90)!.Opening!.Value, 6);
    }

    [Fact]
    public void Parts_whose_pads_turned_with_a_new_footprint_are_listed()
    {
        TestBoard Board(bool after)
        {
            var b = new TestBoard(40, 40);
            var c1 = Chip(b, "C1", 10, 10, "A", "B");
            Chip(b, "C2", 20, 10, "A", "B");
            var u = b.AddPart("U1", 20, 20);
            foreach (var (x, y) in after ? new[] { (2, -2), (2, 2), (-2, 2), (-2, -2) } : [(-2, -2), (2, -2), (2, 2), (-2, 2)]) b.AddPad(u, "N", x, y);
            if (after) c1.RotateBy(180);
            return b;
        }
        var turned = new PadPositions(Board(false)).ChangedIn(new PadPositions(Board(true)));
        Assert.Equal([("C1", 180.0), ("U1", 90.0)], turned.Select(t => (t.Designator, t.Degrees!.Value)));
        Assert.Equal(1.6, turned[0].Moved.ToMm(), 3);
        Assert.Equal(["1", "2"], turned[0].Pads);
    }
}
