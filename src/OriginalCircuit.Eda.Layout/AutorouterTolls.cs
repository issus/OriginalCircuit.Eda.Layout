using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout;

// Where tracks may go but had better not: areas the options make dearer, and places without supply copper beneath, for nets
// whose impedance and return current depend on it.
public sealed partial class Autorouter
{
    private readonly Dictionary<(string Which, int Layer), float[]?> _tolls = new();
    private readonly Dictionary<(string Net, int Layer), float[]?> _tollsOf = new();
    private List<(RoutingArea Area, CopperArea Outline)>? _areas;

    // How much more a millimetre costs at each place of a layer, on the grid the history is on; null when nowhere does.
    private float[]? Tolls(string net, int layer)
    {
        if (_tollsOf.TryGetValue((net, layer), out var known)) return known;
        _areas ??= _options.Areas.Where(a => a.Outline.Count >= 3).Select(a => (a, new CopperArea(a.Outline.Select(Pt.Of).ToArray()))).ToList();
        var areas = Enumerable.Range(0, _areas.Count).Where(i => _areas[i].Area is var a && a.Cost > 1 && a.Layers?.Contains(layer) != false && a.AppliesTo?.Invoke(net) != false).ToList();
        var overGaps = _options.ReferenceGapCost > 1 && _rules.RoleOf(net) is NetRole.Pair or NetRole.Controlled;
        var which = $"{string.Join(",", areas)}{(overGaps ? "g" : "")}";
        if (!_tolls.TryGetValue((which, layer), out var tolls)) _tolls[(which, layer)] = tolls = which.Length == 0 ? null : Draw(areas, overGaps, layer);
        return _tollsOf[(net, layer)] = tolls;

        float[]? Draw(List<int> areas, bool overGaps, int layer)
        {
            var map = new float[((_gridWidth + 1) / 2) * ((_gridHeight + 1) / 2 + 1)];
            var any = false;
            if (overGaps && Covered(layer) is { } covered)
            {
                any = true;
                for (var i = 0; i < map.Length; i++) if (!covered[i]) map[i] = (float)(_options.ReferenceGapCost - 1);
            }
            foreach (var i in areas)
            {
                any = true;
                foreach (var cell in CellsIn(_areas![i].Outline)) map[cell] = Math.Max(map[cell], (float)(_areas[i].Area.Cost - 1));
            }
            return any ? map : null;
        }
    }

    // Where a layer has supply copper on one next to it; null when none has any.
    private bool[]? Covered(int layer)
    {
        var at = _board.Copper.FindIndex(c => c.Id == layer);
        var beside = new[] { at - 1, at + 1 }.Where(i => i >= 0 && i < _board.Copper.Count).Select(i => _board.Copper[i].Id).ToHashSet();
        if (_board.Planes.Keys.Any(beside.Contains)) return null;       // a whole plane: covered everywhere
        var map = new bool[((_gridWidth + 1) / 2) * ((_gridHeight + 1) / 2 + 1)];
        var any = false;
        foreach (var s in _board.Shapes.Where(s => s.Kind == PcbScopeTest.Zone && beside.Contains(s.Layer) && s.Net is not null && _rules.RoleOf(s.Net) is NetRole.Ground or NetRole.Power))
            foreach (var area in s.Areas)
                foreach (var cell in CellsIn(area)) any = map[cell] = true;
        return any ? map : null;
    }

    // The places of the history's grid inside an area.
    private IEnumerable<int> CellsIn(CopperArea area)
    {
        int width = (_gridWidth + 1) / 2, height = (_gridHeight + 1) / 2;
        double x0 = _origin.X + _pitch / 2, step = 2 * _pitch;
        foreach (var (y, from, to) in area.Rows(_origin.Y + _pitch / 2, step, height))
            for (var x = Math.Max(0, (int)Math.Ceiling((from - x0) / step)); x <= Math.Min(width - 1, (int)Math.Floor((to - x0) / step)); x++) yield return y * width + x;
    }

    // What a straight piece costs on top of its length.
    private double Toll(float[] tolls, Pt a, Pt b)
    {
        var length = Distance(a, b);
        var n = Math.Max(1, (int)Math.Ceiling(length / _pitch));
        double sum = 0;
        for (var i = 0; i < n; i++)
        {
            var p = a + (b - a) * ((i + 0.5) / n);
            var cell = ((int)Math.Round((p.Y - _origin.Y) / _pitch) >> 1) * ((_gridWidth + 1) / 2) + ((int)Math.Round((p.X - _origin.X) / _pitch) >> 1);
            if (cell >= 0 && cell < tolls.Length) sum += Math.Min(tolls[cell], 1e6) * length / n;
        }
        return sum;
    }
}
