using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout.Tests;

// The map the topological router works on: whatever is done to it, its triangles stay whole and its bands stay uncrossed.
public sealed class SketchTests
{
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
    public void Bands_stay_uncrossed_while_points_come_and_go(int seed)
    {
        var random = new Random(seed);
        var sketch = new Sketch(0, 0, 100_000, 100_000);
        var wall = new Obstacle { IsEdge = true };
        // On a coarse grid, so that many points are in line.
        long At() => random.Next(1, 40) * 2500;
        for (var i = 0; i < 25; i++)
        {
            sketch.AddWall(sketch.Insert(At(), At()), sketch.Insert(At(), At()), [wall]);
            Assert.Null(sketch.Check());
        }
        var points = Enumerable.Range(0, 60).Select(_ => sketch.Insert(At(), At())).Distinct().ToList();
        Assert.Null(sketch.Check());

        var bands = new List<Sketch.Band>();
        var loose = new List<Sketch.Vertex>();
        for (var i = 0; i < 400; i++)
        {
            var what = random.Next(5);
            switch (what)
            {
                case 0 or 1:
                    var (a, b) = (points[random.Next(points.Count)], points[random.Next(points.Count)]);
                    if (!ReferenceEquals(a, b) && Lay(sketch, a, b, random) is { } band) bands.Add(band);
                    break;
                case 2:
                    var before = sketch.Vertices.Count();
                    var v = sketch.Insert(random.Next(100, 99_900), random.Next(100, 99_900));
                    if (sketch.Vertices.Count() > before) loose.Add(v);
                    break;
                case 3 when loose.Count > 0:
                    var gone = loose[random.Next(loose.Count)];
                    loose.Remove(gone);
                    sketch.Remove(gone);
                    break;
                case 4 when bands.Count > 6:
                    var old = bands[random.Next(bands.Count)];
                    bands.Remove(old);
                    sketch.Remove(old);
                    break;
            }
            Assert.True(sketch.Check() is null, $"step {i}, doing {what}: {sketch.Check()}");
            foreach (var x in bands) Assert.True(x.First.Vertex is not null && x.Last.Vertex is not null && Whole(x), $"step {i}: a band has come apart");
        }
        Assert.True(bands.Count > 5);

        static bool Whole(Sketch.Band band)
        {
            var n = band.First;
            for (var i = 0; i < 100_000; i++, n = n.Next) if (n.Next is null) return ReferenceEquals(n, band.Last); else if (!ReferenceEquals(n.Next.Prev, n)) return false;
            return false;
        }
    }

    // Lays a band some way from one point to another without crossing others or walls.
    private static Sketch.Band? Lay(Sketch sketch, Sketch.Vertex from, Sketch.Vertex to, Random random)
    {
        var came = new Dictionary<(int H, int Gap), (int H, int Gap)>();
        var open = new List<(int H, int Gap)>();
        var seen = new HashSet<(Sketch.Face, int)>();      // a way through one region twice would cross itself
        void Reach(Sketch.Face face, int region, (int, int) by, int except)
        {
            for (var s = 0; s < 3; s++)
            {
                var h = face.Sides[s];
                if (h == except || sketch.Walls(h >> 1) is not null || sketch.BandAlong(h >> 1) is not null || !sketch.IsFace(h ^ 1)) continue;
                for (var g = 0; g <= sketch.CountOn(h >> 1); g++)
                    if (face.RegionAfter[face.First[s] + g] == region && came.TryAdd((h ^ 1, sketch.CountOn(h >> 1) - g), by)) open.Add((h ^ 1, sketch.CountOn(h >> 1) - g));
            }
        }
        foreach (var h in sketch.Around(from).Where(sketch.IsFace))
        {
            var face = sketch.Look(h);
            var s = Array.IndexOf(face.Sides, h);
            foreach (var region in face.CornerRegions[s])
            {
                if (!seen.Add((face, region))) continue;
                if (sketch.EdgeBetween(from, to) is var e and >= 0 && sketch.BandAlong(e >> 1) is null && sketch.CountOn(e >> 1) == 0) return sketch.Lay(New(), from, to, []);
                // Only by the side across.
                var across = face.Sides[(s + 1) % 3];
                if (sketch.Walls(across >> 1) is null && sketch.BandAlong(across >> 1) is null && sketch.IsFace(across ^ 1))
                    for (var g = 0; g <= sketch.CountOn(across >> 1); g++)
                        if (face.RegionAfter[face.First[(s + 1) % 3] + g] == region && came.TryAdd((across ^ 1, sketch.CountOn(across >> 1) - g), (-1, 0))) open.Add((across ^ 1, sketch.CountOn(across >> 1) - g));
            }
        }
        while (open.Count > 0)
        {
            var k = random.Next(open.Count);
            var at = open[k];
            open.RemoveAt(k);
            var face = sketch.Look(at.H);
            var s = Array.IndexOf(face.Sides, at.H);
            var region = face.RegionAfter[face.First[s] + at.Gap];
            if (!seen.Add((face, region))) continue;
            if (ReferenceEquals(sketch.Apex(at.H), to) && face.CornerRegions[(s + 2) % 3].Contains(region))
            {
                var gaps = new List<(int, Sketch.Node?)>();
                for (var g = at; g.H >= 0; g = came[g])
                {
                    var after = (g.H & 1) == 0 ? g.Gap : sketch.CountOn(g.H >> 1) - g.Gap;
                    gaps.Add((g.H >> 1, after == 0 ? null : sketch.Crossing(g.H & ~1, after - 1)));
                }
                gaps.Reverse();
                // A way that crosses one edge twice would have to be told apart; the router never makes one.
                if (gaps.Select(g => g.Item1).Distinct().Count() < gaps.Count) return null;
                return sketch.Lay(New(), from, to, gaps);
            }
            Reach(face, region, at, at.H);
        }
        return null;

        static Sketch.Band New() => new() { Look = new CopperShape { Source = "", Kind = PcbScopeTest.Track, Layer = 1 }, Width = 1, Owner = "" };
    }
}
