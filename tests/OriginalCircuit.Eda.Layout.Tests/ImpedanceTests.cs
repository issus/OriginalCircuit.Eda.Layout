using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using Xunit;

namespace OriginalCircuit.Eda.Layout.Tests;

public class ImpedanceTests
{
    private static Coord Mm(double v) => Coord.FromMm(v);

    // Of a strip without thickness midway between two planes: Cohn's exact answer, 30 pi / sqrt(er) * K(k') / K(k).
    private static double Midway(double width, double between, double er)
    {
        var k = Math.Tanh(Math.PI * width / (2 * between));
        return 30 * Math.PI / Math.Sqrt(er) * Mean(1, Math.Sqrt(1 - k * k)) / Mean(1, k) is var ratio ? ratio : 0;
        static double Mean(double a, double b)
        {
            while (Math.Abs(a - b) > 1e-12) (a, b) = ((a + b) / 2, Math.Sqrt(a * b));
            return a;
        }
    }

    [Theory]
    [InlineData(0.1, 0.3, 4.0)]
    [InlineData(0.2, 0.3, 4.0)]
    [InlineData(0.15, 0.5, 3.5)]
    public void A_strip_midway_between_two_planes_is_as_the_exact_formula_has_it(double width, double between, double er)
    {
        var half = new Slab(Mm(between / 2), er);
        var found = new StaticFieldSolver().Solve(new TrackSection(Mm(width), null, Mm(0.001)) { Below = [half], Above = [half], IsClosed = true });
        Assert.InRange(found.Ohms / Midway(width, between, er), 0.97, 1.01);         // a little less, for the thickness it has
        Assert.Equal(3.33564 * Math.Sqrt(er), found.Delay, 3);
    }

    // Four layers: signals outside, ground and power within.
    private static TestBoard Four()
    {
        var b = new TestBoard(50, 50, 4);
        b.Rename(2, "GND");
        b.Rename(3, "PWR");
        PcbStackLayerInfo Copper(int layer) => new($"L{layer}", PcbStackMaterialKind.Copper, Mm(0.035)) { Layer = layer };
        PcbStackLayerInfo Laminate(double thick, double er) => new("D", PcbStackMaterialKind.Dielectric, Mm(thick)) { DielectricConstant = er };
        PcbStackLayerInfo mask = new("M", PcbStackMaterialKind.SolderMask, Mm(0.02)) { DielectricConstant = 3.5 };
        b.StackupList.AddRange([mask, Copper(1), Laminate(0.2, 4.2), Copper(2), Laminate(1.1, 4.4), Copper(3), Laminate(0.2, 4.2), Copper(4), mask]);
        return b;
    }

    [Fact]
    public void A_board_that_tells_its_build_gives_the_track_for_an_impedance()
    {
        var tracks = new ImpedanceTracks(Four());
        var single = tracks.For(1, 50, false, Mm(0.1))!.Value;
        Assert.InRange(single.Track.Width.ToMm(), 0.3, 0.4);            // about twice what is below it, as ever on such boards
        Assert.Equal(50, single.Track.Impedance!.Value, 0.5);
        Assert.Equal(2, Assert.Single(single.Track.References));
        Assert.True(single.Narrowest < single.Track.Width && single.Track.Width < single.Widest);
        Assert.InRange(single.Track.Delay!.Value, 5.4, 6.4);

        var pair = tracks.For(4, 100, true, Mm(0.1))!.Value;
        Assert.Equal(100, pair.Track.Impedance!.Value, 1.0);
        Assert.True(pair.Track.Width < single.Track.Width && pair.Track.Gap > Coord.Zero);
        Assert.Equal(3, Assert.Single(pair.Track.References));

        Assert.Null(tracks.For(1, 200, false, Mm(0.1)));                // too narrow to make
        Assert.Null(new ImpedanceTracks(new TestBoard(10, 10)).For(1, 50, false, Mm(0.1)));
    }
}
