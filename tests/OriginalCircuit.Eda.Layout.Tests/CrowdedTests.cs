using Xunit;

namespace OriginalCircuit.Eda.Layout.Tests;

// Boards of pads strewn about, some with more nets than there is room for: what is routed is to be right, however much stays open.
public class CrowdedTests
{
    private static TestBoard Strewn(int seed, double size, int nets)
    {
        var random = new Random(seed);
        var b = new TestBoard(size, size);
        var taken = new List<(double X, double Y)>();
        for (var n = 0; n < nets; n++)
            for (var k = 0; k < 2 + random.Next(2); k++)
                for (var tries = 0; tries < 50; tries++)
                {
                    var (x, y) = (1 + Math.Round(random.NextDouble() * (size - 2), 1), 1 + Math.Round(random.NextDouble() * (size - 2), 1));
                    if (taken.Any(t => double.Hypot(t.X - x, t.Y - y) < 1.1)) continue;
                    taken.Add((x, y));
                    b.AddPad($"N{n}", x, y, 0.6, 0.6);
                    break;
                }
        return b;
    }

    [Theory]
    [InlineData(50011, 12, 25)]     // goes back to what it had, after some of that was drawn anew
    [InlineData(33703, 8, 18)]      // these come as near to a via and a pad as they may
    [InlineData(377, 12, 13)]
    public void Nothing_that_is_routed_comes_too_near_to_anything(int seed, double size, int nets)
    {
        var b = Strewn(seed, size, nets);
        new Autorouter(b, new RoutingOptions { TimeLimit = null, MaxPasses = 20 }).Route().Apply(b);
        Assert.Empty(ClearanceCheck.Run(b).Select(v => v.Description));
    }
}
