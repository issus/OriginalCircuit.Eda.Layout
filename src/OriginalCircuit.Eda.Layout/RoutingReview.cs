using System.Globalization;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What is joined, but not as it should be.</summary>
public enum RoutingFlaw
{
    /// <summary>The two nets of a pair go different ways: over other layers, or apart from each other.</summary>
    PartedPair,

    /// <summary>A fast net goes through more vias than one trip to another layer and back takes.</summary>
    NeedlessVias,

    /// <summary>A fast net runs where no supply's or ground's copper lies on a layer next to it, so that its current has to return some other way.</summary>
    NoReference,

    /// <summary>A fast net changes to a layer that has another reference beside it, with no ground via near for its current to change by as well.</summary>
    NoReturnVia,

    /// <summary>Fast signals between the same parts are spread over more layers than two.</summary>
    SpreadGroup,

    /// <summary>A signal's track runs through a supply's area and cuts it up.</summary>
    CutSupply,

    /// <summary>Wide copper is joined to the rest of its net by nothing but thin tracks.</summary>
    Bottleneck,
}

/// <summary>Something that is joined, but not as it should be.</summary>
/// <param name="Kind">What.</param>
/// <param name="Subject">The net, pair or group.</param>
/// <param name="Amount">How bad it is: millimetres, vias or layers.</param>
/// <param name="Message">It in words.</param>
public sealed record RoutingRemark(RoutingFlaw Kind, string Subject, double Amount, string Message);

/// <summary>
/// Looks at a routed board as a person would who asks not whether it is joined, but whether it will work: pairs that parted, fast nets
/// with needless vias, nothing to return by or no way for it to change layers, buses all over the place, supplies that are cut up, and wide copper that ends in a thin track. None of this breaks a rule.
/// The zones have to be poured.
/// </summary>
public sealed class RoutingReview
{
    private static readonly CultureInfo Plain = CultureInfo.InvariantCulture;

    private readonly LayoutBoard _board;
    private readonly BoardRules _rules;
    private readonly BoardLengths _lengths;
    private readonly List<RoutingRemark> _remarks = [];

    private RoutingReview(IPcbDocument board, RoutingReviewOptions options)
    {
        _rules = new BoardRules(board);
        _board = new LayoutBoard(board, _rules);
        _lengths = new BoardLengths(board);
        FastNets = board.Nets.Select(n => n.Name).Where(_rules.IsFast).Order(StringComparer.OrdinalIgnoreCase).Select(_lengths.Net).ToList();
        Pairs(board, options);
        Vias();
        References(options);
        Returns(board);
        Groups(board, options);
        Supplies(options);
        Bottlenecks();
    }

    /// <summary>What was found, the kinds in their order and the worst of each first.</summary>
    public IReadOnlyList<RoutingRemark> Remarks => _remarks;

    /// <summary>Every fast net as it was measured.</summary>
    public IReadOnlyList<NetLength> FastNets { get; }

    /// <summary>What there is of a kind, all together.</summary>
    /// <param name="kind">The kind.</param>
    /// <returns>The sum of the amounts; 0 when there is none.</returns>
    public double Total(RoutingFlaw kind) => _remarks.Where(r => r.Kind == kind).Sum(r => r.Amount);

    /// <summary>Looks at a board.</summary>
    /// <param name="board">The board, routed and poured.</param>
    /// <param name="options">What to let pass; null for the usual.</param>
    /// <returns>What was found.</returns>
    public static RoutingReview Of(IPcbDocument board, RoutingReviewOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(board);
        return new RoutingReview(board, options ?? new RoutingReviewOptions());
    }

    private static string F(double v) => v.ToString("0.#", Plain);

    private void Add(RoutingFlaw kind, IEnumerable<(string Subject, double Amount, string Message)> found) =>
        _remarks.AddRange(found.OrderByDescending(f => f.Amount).ThenBy(f => f.Subject, StringComparer.OrdinalIgnoreCase).Select(f => new RoutingRemark(kind, f.Subject, f.Amount, f.Message)));

    private string Layers(IEnumerable<int> layers) => string.Join(", ", _board.Copper.Where(c => layers.Contains(c.Id)).Select(c => c.Name));

    // The layers a net runs on, but for the bits that only lead from a pad to a via.
    private static int[] LayersOf(NetLength net) => net.ByLayer.Where(l => l.Value.ToMm() > Stub).Select(l => l.Key).Order().ToArray();

    private const double Stub = 2.5;

    private void Pairs(IPcbDocument board, RoutingReviewOptions options)
    {
        var found = new List<(string, double, string)>();
        foreach (var pair in board.DifferentialPairs)
        {
            var p = _lengths.Pair(pair);
            if (!p.Positive.IsJoined || !p.Negative.IsJoined) continue;
            int[] one = LayersOf(p.Positive), two = LayersOf(p.Negative);
            var apart = p.UncoupledLength.ToMm();
            // Up to the first and from the last place where they can meet, two pads' tracks have to go their own ways.
            var ports = Math.Max(1, _board.ByNet[pair.PositiveNetName].Where(s => s.Source is IPcbPad).Select(s => s.Source).Distinct(ReferenceEqualityComparer.Instance).Count());
            var most = Math.Max(_rules.PairGap(pair.PositiveNetName, _board.Copper[0].Id)?.MaxUncoupledLength?.ToMm() ?? 0, ports * options.ApartAtPads.ToMm());
            if (one.SequenceEqual(two) && p.Positive.Vias == p.Negative.Vias && apart <= most) continue;
            found.Add((pair.Name, apart, !one.SequenceEqual(two) || p.Positive.Vias != p.Negative.Vias
                ? $"{pair.Name} goes apart: {pair.PositiveNetName} on {Layers(one)} with {p.Positive.Vias} vias, {pair.NegativeNetName} on {Layers(two)} with {p.Negative.Vias}; {F(apart)} mm not side by side"
                : $"{pair.Name} runs {F(apart)} mm not side by side, of {F(Math.Max(p.Positive.Length.ToMm(), p.Negative.Length.ToMm()))}"));
        }
        Add(RoutingFlaw.PartedPair, found);
    }

    private void Vias() => Add(RoutingFlaw.NeedlessVias, FastNets.Where(n => n.IsJoined).Select(n =>
    {
        var pads = _board.ByNet[n.Net].Where(s => s.Source is IPcbPad).GroupBy(s => s.Source, ReferenceEqualityComparer.Instance).Select(g => g.Select(s => s.Layer).ToHashSet()).ToList();
        var most = Math.Max(pads.Count - 1, 1) + (pads.Count == 0 || _board.Signal.Any(l => pads.All(p => p.Contains(l))) ? 1 : 0);
        return (n.Net, (double)(n.Vias - most), $"{n.Net} has {n.Vias} vias over {F(n.Length.ToMm())} mm, on {Layers(LayersOf(n))}");
    }).Where(v => v.Item2 > 0));

    private void Returns(IPcbDocument board)
    {
        var result = new ViaStitcher(board).ReturnVias();
        Add(RoutingFlaw.NoReturnVia, result.Beside.GroupBy(r => r.NetName, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, (double)g.Count(), $"{g.Key} changes to a layer with another reference, with no ground via near, at {string.Join(" and ", g.Take(4).Select(r => $"{r.Location.X.ToMm().ToString("0.0", Plain)},{r.Location.Y.ToMm().ToString("0.0", Plain)}"))}")));
    }

    // Where one of a net's tracks is, every so often.
    private IEnumerable<(Pt At, double Length)> Along(CopperShape s)
    {
        foreach (var (a, b) in s.Lines)
        {
            var length = NetGraph.Length(a, b);
            var steps = Math.Max(1, (int)Math.Ceiling(length / (0.2 * LayoutBoard.Millimetre)));
            for (var k = 0; k < steps; k++) yield return (Pt.Lerp(a, b, (k + 0.5) / steps), length / steps / LayoutBoard.Millimetre);
        }
    }

    private static bool Over(CopperShape s, Pt at) => at.X >= s.MinX && at.X <= s.MaxX && at.Y >= s.MinY && at.Y <= s.MaxY && s.Areas.Any(a => a.Contains(at));

    private void References(RoutingReviewOptions options)
    {
        var supplies = _board.Shapes.Where(s => s is { Kind: PcbScopeTest.Zone, Net: not null } && _rules.RoleOf(s.Net) is NetRole.Ground or NetRole.Power).ToLookup(s => s.Layer);
        // The clearance round a via is no gap: a track passes it on the way.
        Add(RoutingFlaw.NoReference, FastNets.Select(n =>
        {
            double bare = 0;
            foreach (var s in _board.ByNet[n.Net].Where(s => s.Kind is PcbScopeTest.Track or PcbScopeTest.Arc && s.Component is null))
            {
                var at = _board.Copper.FindIndex(c => c.Id == s.Layer);
                var beside = new[] { at - 1, at + 1 }.Where(i => i >= 0 && i < _board.Copper.Count).Select(i => _board.Copper[i].Id).ToList();
                if (beside.Any(_board.Planes.ContainsKey)) continue;
                foreach (var (place, length) in Along(s)) if (!beside.Any(l => supplies[l].Any(z => Over(z, place)))) bare += length;
            }
            return (n.Net, bare, $"{n.Net} runs {F(bare)} mm of {F(n.Length.ToMm())} with no supply's copper next to it");
        }).Where(b => b.bare > options.WithoutReference.ToMm()));
    }

    private void Groups(IPcbDocument board, RoutingReviewOptions options)
    {
        var found = new List<(string, double, string)>();
        foreach (var group in NetGroup.Find(board, _rules).Where(g => g.IsFast))
        {
            var layers = group.Nets.Where(_rules.IsFast).Select(n => (Net: n, On: LayersOf(_lengths.Net(n)))).Where(n => n.On.Length > 0).ToList();
            var all = layers.SelectMany(n => n.On).Distinct().Count();
            if (all <= options.GroupLayers) continue;
            var name = $"{string.Join(" to ", group.Between)}";
            found.Add((name, all, $"{layers.Count} fast nets of {name} are spread over {all} layers: " + string.Join("; ", layers.GroupBy(n => Layers(n.On)).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} on {g.Key}"))));
        }
        Add(RoutingFlaw.SpreadGroup, found);
    }

    private void Supplies(RoutingReviewOptions options)
    {
        var cuts = new Dictionary<(string Zone, int Layer), Dictionary<string, double>>();
        foreach (var zone in _board.Board.Zones.Where(z => z.NetName is { } n && _rules.RoleOf(n) == NetRole.Power && z.Outline.Count >= 3))
        {
            var area = new CopperArea(LayoutBoard.Flatten(zone.Outline));
            foreach (var layer in zone.Layers)
                foreach (var s in _board.Shapes.Where(s => s.Layer == layer && s.Kind is PcbScopeTest.Track or PcbScopeTest.Arc && s is { Component: null, Net: not null } && _rules.RoleOf(s.Net) is not (NetRole.Power or NetRole.Ground)))
                {
                    var through = Along(s).Where(p => area.Contains(p.At)).Sum(p => p.Length);
                    if (through <= 0) continue;
                    if (!cuts.TryGetValue((zone.NetName!, layer), out var by)) cuts[(zone.NetName!, layer)] = by = new(StringComparer.OrdinalIgnoreCase);
                    by[s.Net!] = by.GetValueOrDefault(s.Net!) + through;
                }
        }
        Add(RoutingFlaw.CutSupply, cuts.Select(c => (c.Key.Zone, c.Value.Values.Sum(), $"{F(c.Value.Values.Sum())} mm of signals run through {c.Key.Zone} on {_board.LayerName(c.Key.Layer)}: {string.Join(", ", c.Value.OrderByDescending(n => n.Value).Take(4).Select(n => $"{n.Key} {F(n.Value)}"))}"))
            .Where(c => c.Item2 > options.ThroughSupply.ToMm()));
    }

    // What is wide on a net is wide for its current, all the way: without the thin tracks it should still be joined.
    private void Bottlenecks()
    {
        var found = new List<(string, double, string)>();
        foreach (var net in _board.ByNet)
        {
            if (_board.WideCopper(net.Key) is not (>= LayoutBoard.Wide and var wide)) continue;
            bool IsThin(CopperShape s) => s.Kind is PcbScopeTest.Track or PcbScopeTest.Arc && s.Radius * 2 < wide / 4;
            int Pieces(Func<CopperShape, bool>? without) => BoardConnectivity.Islands(_board, net.Key, [], without: without).Count(i => i.Any(LayoutBoard.IsLarge));
            if (Pieces(IsThin) is var apart && apart <= Pieces(null)) continue;
            var thin = net.Where(IsThin).Sum(s => s.Lines.Sum(l => NetGraph.Length(l.A, l.B))) / LayoutBoard.Millimetre;
            found.Add((net.Key, thin, $"{net.Key} has copper {F(wide / LayoutBoard.Millimetre)} mm wide, in {apart} pieces joined by {F(thin)} mm of track down to {net.Where(IsThin).Min(s => s.Radius * 2) / LayoutBoard.Millimetre:0.##} mm wide"));
        }
        Add(RoutingFlaw.Bottleneck, found);
    }

    /// <summary>The review in words: how much of each kind, then the worst of it.</summary>
    /// <param name="each">How many of a kind to list.</param>
    /// <returns>The text.</returns>
    public string ToText(int each = 10)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine($"{FastNets.Count} fast nets, {F(FastNets.Sum(n => n.Length.ToMm()))} mm with {FastNets.Sum(n => n.Vias)} vias" + (_remarks.Count == 0 ? "; nothing to remark" : ""));
        foreach (var kind in _remarks.GroupBy(r => r.Kind))
        {
            text.AppendLine($"{kind.Key}: {kind.Count()}");
            foreach (var r in kind.Take(each)) text.AppendLine($"  {r.Message}");
            if (kind.Count() > each && each > 0) text.AppendLine($"  … and {kind.Count() - each} more");
        }
        return text.ToString();
    }
}

/// <summary>What a review lets pass.</summary>
public sealed record RoutingReviewOptions
{
    /// <summary>How far the nets of a pair may go their own ways at each pair of pads, where its rule does not allow more.</summary>
    public Coord ApartAtPads { get; init; } = Coord.FromMm(2);

    /// <summary>How far a fast net may run with nothing to return by.</summary>
    public Coord WithoutReference { get; init; } = Coord.FromMm(2);

    /// <summary>How far signals may run through one supply's area.</summary>
    public Coord ThroughSupply { get; init; } = Coord.FromMm(2);

    /// <summary>How many layers the signals of a group may be spread over.</summary>
    public int GroupLayers { get; init; } = 2;
}
