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
        var (areas, overGaps) = OwnTolls(net, layer);
        // Nets that have no poured copper themselves all pay the same for cutting others'.
        var poured = _board.ByNet[net].Any(s => s.Kind == PcbScopeTest.Zone);
        var cuts = Pours(layer).Where(p => !Same(p.Shape.Net, net)).ToList();
        var which = $"{string.Join(",", areas)}{(overGaps ? "g" : "")}{(cuts.Count == 0 ? "" : poured ? $"c{net}" : "c")}";
        if (!_tolls.TryGetValue((which, layer), out var tolls)) _tolls[(which, layer)] = tolls = which.Length == 0 ? null : Draw(areas, overGaps, cuts, layer);
        return _tollsOf[(net, layer)] = tolls;

        float[]? Draw(List<int> areas, bool overGaps, List<(CopperShape Shape, float Cost)> cuts, int layer)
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
            foreach (var (shape, cost) in cuts)
                foreach (var area in shape.Areas)
                    foreach (var cell in CellsIn(area)) (any, map[cell]) = (true, Math.Max(map[cell], cost));
            return any ? map : null;
        }
    }

    // What a net pays that others do not: areas that are for it, and copper to run along.
    private (List<int> Areas, bool OverGaps) OwnTolls(string net, int layer)
    {
        _areas ??= _options.Areas.Where(a => a.Outline.Count >= 3).Select(a => (a, new CopperArea(a.Outline.Select(Pt.Of).ToArray()))).ToList();
        return (Enumerable.Range(0, _areas.Count).Where(i => _areas[i].Area is var a && a.Cost > 1 && a.Layers?.Contains(layer) != false && a.AppliesTo?.Invoke(net) != false).ToList(),
            _options.ReferenceGapCost > 1 && _rules.RoleOf(net) is NetRole.Pair or NetRole.Controlled);
    }

    private readonly Dictionary<int, List<(CopperShape Shape, float Cost)>> _pours = new();
    private int? _groundLayer;
    private string? _ground;

    // The poured copper of a layer that is worse for being cut, and by how much a millimetre through it is dearer. Where a track has
    // cut it already there is none, so others can run beside that one for nothing.
    private List<(CopperShape Shape, float Cost)> Pours(int layer)
    {
        if (_pours.TryGetValue(layer, out var known)) return known;
        _groundLayer ??= _board.Planes.Values.Any(BoardRules.IsNamedGround) || _uses.Values.Contains(LayerUse.Ground) ? -1
            : _board.Shapes.Where(s => IsPour(s) && _rules.RoleOf(s.Net!) == NetRole.Ground).GroupBy(s => s.Layer).OrderByDescending(g => g.Sum(s => s.Areas.Sum(a => LayerUses.Size(a.Outer)))).FirstOrDefault()?.Key ?? -1;
        // The ground of the board, and not one of its own for a part of it, such as that of a motor's current.
        _ground ??= _board.ByNet.Where(g => _rules.RoleOf(g.Key) == NetRole.Ground).OrderByDescending(g => g.Count(s => s.Source is IPcbPad)).FirstOrDefault()?.Key ?? "";
        var isInner = layer != _board.Copper[0].Id && layer != _board.Copper[^1].Id;
        var pours = new List<(CopperShape, float)>();
        foreach (var s in _board.Shapes.Where(s => s.Layer == layer && IsPour(s)))
            if ((!Same(s.Net, _ground) ? isInner && HasLayer(s.Net!) ? 1 + (_options.SupplyCutCost - 1) / 6 : _options.SupplyCutCost
                : layer == _groundLayer ? _options.GroundCutCost : 1) is var cost and > 1) pours.Add((s, (float)(cost - 1)));
        return _pours[layer] = pours;

        // Whether a layer for grounds or supplies has the net too: that carries its current then, but for what goes from part to part on the outside.
        bool HasLayer(string net) => _board.Planes.ContainsValue(net)
            || _document.Zones.Any(z => Same(z.NetName, net) && z.Layers.Any(l => _uses.GetValueOrDefault(l) is LayerUse.Ground or LayerUse.Power));

        static bool IsPour(CopperShape s) => s is { Kind: PcbScopeTest.Zone, Net: not null };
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
    private double Toll(float[] tolls, Pt a, Pt b, int steps = 1)
    {
        var length = Distance(a, b);
        var n = Math.Max(1, (int)Math.Ceiling(length / (steps * _pitch)));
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
