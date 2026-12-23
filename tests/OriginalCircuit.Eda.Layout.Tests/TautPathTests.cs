namespace OriginalCircuit.Eda.Layout.Tests;

public sealed class TautPathTests
{
    private static double Turn(Pt a, Pt b, Pt c) => (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X);

    [Fact]
    public void A_way_goes_over_what_it_must_leave_on_its_right()
    {
        var way = TautPath.Find(new Pt(0, 0), new Pt(1000, 0), [new TautPath.Peg(new Pt(500, 200), 50, -1, new Pt(500, 1000), 0)]);
        Assert.True(way.Count > 2, string.Join(" ", way));
        Assert.All(way.Zip(way.Skip(1)), s => Assert.True(CopperShape.SegmentDistance(s.First, s.Second, new Pt(500, 200), new Pt(500, 200)).D > 49.9));
        Assert.All(way.Zip(way.Skip(1), way.Skip(2)), s => Assert.True(Turn(s.First, s.Second, s.Third) < 0));
    }

    [Fact]
    public void What_is_out_of_the_way_does_not_bend_it()
        => Assert.Equal(2, TautPath.Find(new Pt(0, 0), new Pt(1000, 0), [new TautPath.Peg(new Pt(500, 200), 50, 1, null, 0), new TautPath.Peg(new Pt(700, -60), 50, -1, null, 1)]).Count);

    [Fact]
    public void A_way_winds_between_two()
    {
        var way = TautPath.Find(new Pt(0, 0), new Pt(1000, 0), [new TautPath.Peg(new Pt(300, 100), 50, -1, new Pt(300, 900), 0), new TautPath.Peg(new Pt(700, -100), 50, 1, new Pt(700, -900), 1)]);
        Assert.True(way.Count >= 4, string.Join(" ", way));
        Assert.Contains(way, p => p.Y > 140);
        Assert.Contains(way, p => p.Y < -140);
    }

    [Fact]
    public void A_way_may_go_all_round_something()
    {
        // Down past it, round below and back up on the other side.
        Pt peg = new(0, 0);
        TautPath.Peg At(double x, double y, int gate) => new(peg, 100, 1, new Pt(x, y), gate);
        var way = TautPath.Find(new Pt(-100, 1000), new Pt(100, 1000), [At(-900, 0, 0), At(0, -900, 1), At(900, 0, 2)]);
        Assert.Contains(way, p => p.Y < -99);
        Assert.All(way.Zip(way.Skip(1)), s => Assert.True(CopperShape.SegmentDistance(s.First, s.Second, peg, peg).D > 99.9));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void One_peg_inside_the_circle_of_another_counts_for_nothing(int side)
    {
        // Down round two points and up again, outside a track that goes round them already.
        Pt P(double x, double y) => new(x, y * side);
        TautPath.Peg At(double x, double y, double distance, int gate) => new(P(x, y), distance, side, P(x < 20000 ? 0 : 40000, 0), gate);
        TautPath.Peg[] pegs = [At(15000, 6000, 100, 0), At(14978, 5900, 350, 1), At(15000, 6000, 100, 1), At(15000, 6000, 100, 2), At(25000, 6000, 100, 3), At(25022, 5900, 350, 4), At(25000, 6000, 100, 4), At(25000, 6000, 100, 5)];
        var way = TautPath.Find(P(3000, 16500), P(37000, 16500), pegs);
        Assert.All(way.Zip(way.Skip(1)), s => Assert.True(CopperShape.SegmentDistance(s.First, s.Second, P(14978, 5900), P(25022, 5900)).D > 349));
        // It turns one way all along, and not back on itself.
        Assert.All(way.Zip(way.Skip(1), way.Skip(2)), s => Assert.True(Turn(s.First, s.Second, s.Third) * side > 0, string.Join(" ", way)));
        Assert.All(way.Zip(way.Skip(1)), s => Assert.True(s.Second.X > s.First.X, string.Join(" ", way)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void A_way_may_turn_more_than_half_round(int side)
    {
        // From above to the right past below a peg, round it and back over the top: 230 degrees in all.
        Pt P(double x, double y) => new(x, y * side);
        TautPath.Peg[] At(double x, double y, int gate) => [new(P(0, 0), 500, side, P(x, y), gate), new(P(x, y), 100, -side, P(0, 0), gate)];
        var way = TautPath.Find(P(-7000, 6500), P(-6000, 400), [.. At(-9000, -5000, 0), .. At(0, -9000, 1), .. At(9000, 0, 2), .. At(0, 9000, 3)]);
        Assert.All(way.Zip(way.Skip(1)), s => Assert.True(CopperShape.SegmentDistance(s.First, s.Second, P(0, 0), P(0, 0)).D > 499, string.Join(" ", way)));
        Assert.Contains(way, p => p.X > 400);
        Assert.All(way.Zip(way.Skip(1), way.Skip(2)), s => Assert.True(Turn(s.First, s.Second, s.Third) * side > 0, string.Join(" ", way)));
    }

    [Fact]
    public void Between_two_with_just_enough_room_it_goes_through_the_middle()
    {
        var way = TautPath.Find(new Pt(-5000, 3000), new Pt(5000, -3000),
            [new(new Pt(0, 200), 200, 1, new Pt(0, -200), 0), new(new Pt(0, -200), 200, -1, new Pt(0, 200), 0)]);
        Assert.All(way.Zip(way.Skip(1)), s => Assert.All(new[] { new Pt(0, 200), new Pt(0, -200) }, p => Assert.True(CopperShape.SegmentDistance(s.First, s.Second, p, p).D > 199, string.Join(" ", way))));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void A_gate_passed_while_going_round_a_peg_is_not_missed(int side)
    {
        // Out of a pad beside others: round the corner of the next one, by when it is through the gate at its own corner already.
        Pt P(double x, double y) => new(x * 100, y * side * 100);
        TautPath.Peg At(double x, double y, double distance, int way, double ax, double ay, int gate) => new(P(x, y), distance * 100, way * side, P(ax, ay), gate);
        var way = TautPath.Find(P(1815, 1097), P(323, 182),
        [
            At(2000, 999, 0, 1, 1085, 680, 0), At(1085, 680, 450, -1, 2000, 999, 0), At(2000, 999, 0, 1, 1085, 335, 1), At(1085, 335, 0, -1, 2000, 999, 1),
            At(1085, 30, 0, 1, 1085, 335, 2), At(1085, 335, 0, -1, 1085, 30, 2),
        ]);
        Assert.All(way.Zip(way.Skip(1)), s => Assert.True(CopperShape.SegmentDistance(s.First, s.Second, P(1085, 680), P(1085, 680)).D > 44900, string.Join(" ", way)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void Corners_of_neighbours_that_lie_behind_do_not_lead_it_back(int side)
    {
        // Past a point, with one neighbour bent round that and another on the outside whose corners come a little earlier.
        Pt P(double x, double y) => new(x * 100, y * side * 100);
        var pegs = new List<TautPath.Peg>();
        void Gate(double x, params (double X, double Y, int Way)[] corners)
        {
            var gate = pegs.Count == 0 ? 0 : pegs[^1].Gate + 1;
            pegs.Add(new(P(4713, 5400), 10000, side, P(x, 0), gate));
            pegs.Add(new(P(x, 0), 40000, -side, P(4713, 5400), gate));
            foreach (var c in corners) pegs.Add(new(P(c.X, c.Y), 35000, c.Way * side, c.Way > 0 ? P(x, 0) : P(4713, 5400), gate, true));
        }
        Gate(1000);
        Gate(2000, (4499, 5004, 1), (4534, 4987, 1), (4128, 4410, -1), (4177, 4381, -1), (4245, 4350, -1));
        Gate(3000, (4572, 4972, 1), (4611, 4961, 1));
        Gate(4000, (4652, 4954, 1), (4692, 4950, 1), (4469, 4277, -1), (4541, 4262, -1), (4615, 4254, -1));
        Gate(5000);
        Gate(6000);
        var way = TautPath.Find(P(0, 7000), P(9000, 4600), pegs);
        Assert.All(way.Zip(way.Skip(1)), s => Assert.True(s.Second.X > s.First.X, string.Join(" ", way)));
    }
}
