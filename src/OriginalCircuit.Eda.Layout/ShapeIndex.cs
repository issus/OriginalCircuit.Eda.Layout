namespace OriginalCircuit.Eda.Layout;

// Shapes in square buckets, layer by layer, to find those near a place.
internal sealed class ShapeIndex(double bucket)
{
    private readonly Dictionary<(int Layer, int X, int Y), List<CopperShape>> _buckets = new();
    private readonly Dictionary<int, List<CopperShape>> _large = new();   // shapes over too many buckets to be put in each
    private readonly List<CopperShape> _found = [];
    private static int _stamp;

    private (int, int, int, int) Span(double minX, double minY, double maxX, double maxY) =>
        ((int)Math.Floor(minX / bucket), (int)Math.Floor(minY / bucket), (int)Math.Floor(maxX / bucket), (int)Math.Floor(maxY / bucket));

    private IEnumerable<List<CopperShape>> ListsFor(CopperShape s)
    {
        var (x0, y0, x1, y1) = Span(s.MinX, s.MinY, s.MaxX, s.MaxY);
        if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) > 400)
        {
            if (!_large.TryGetValue(s.Layer, out var large)) _large[s.Layer] = large = [];
            yield return large;
            yield break;
        }
        for (var x = x0; x <= x1; x++)
            for (var y = y0; y <= y1; y++)
            {
                if (!_buckets.TryGetValue((s.Layer, x, y), out var list)) _buckets[(s.Layer, x, y)] = list = [];
                yield return list;
            }
    }

    public void Add(CopperShape s)
    {
        foreach (var list in ListsFor(s)) list.Add(s);
    }

    public void Clear()
    {
        _buckets.Clear();
        _large.Clear();
    }

    public void Remove(CopperShape s)
    {
        foreach (var list in ListsFor(s)) list.Remove(s);
    }

    // The shapes on a layer whose boxes meet a box, each once. The list is reused by the next query.
    public List<CopperShape> Near(int layer, double minX, double minY, double maxX, double maxY)
    {
        _found.Clear();
        var stamp = Interlocked.Increment(ref _stamp);
        void Take(List<CopperShape> list)
        {
            foreach (var s in list)
            {
                if (s.Stamp == stamp) continue;
                s.Stamp = stamp;
                if (s.MinX <= maxX && s.MaxX >= minX && s.MinY <= maxY && s.MaxY >= minY) _found.Add(s);
            }
        }
        if (_large.TryGetValue(layer, out var large)) Take(large);
        var (x0, y0, x1, y1) = Span(minX, minY, maxX, maxY);
        for (var x = x0; x <= x1; x++)
            for (var y = y0; y <= y1; y++)
                if (_buckets.TryGetValue((layer, x, y), out var list)) Take(list);
        return _found;
    }

    public List<CopperShape> Near(CopperShape s, double reach) => Near(s.Layer, s.MinX - reach, s.MinY - reach, s.MaxX + reach, s.MaxY + reach);
}
