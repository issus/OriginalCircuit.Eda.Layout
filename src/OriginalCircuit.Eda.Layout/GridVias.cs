using System.Runtime.CompilerServices;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// The vias for the balls of grid arrays. The size a rule prefers is meant for the whole board, and is often too large to stand between the
// balls, or leaves no way for a track between two of them. There the largest is taken that fits, of what the rule allows.
internal sealed class GridVias(IPcbDocument board, BoardRules rules)
{
    private const double Mm = LayoutBoard.Millimetre;
    private const int Balls = 16;                       // what has fewer is led out on its own layer

    // What makers offer, where the board has none of its own that fits.
    private static readonly (Coord Diameter, Coord Hole)[] Usual = new[] { (0.5, 0.25), (0.45, 0.2), (0.4, 0.2), (0.35, 0.15), (0.3, 0.15), (0.25, 0.1) }.Select(s => (Coord.FromMm(s.Item1), Coord.FromMm(s.Item2))).ToArray();

    private readonly ConditionalWeakTable<IPcbComponent, StrongBox<double>> _pitches = [];
    private readonly Dictionary<string, (Coord, Coord)?> _byNet = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<Dictionary<object, IPcbComponent>> _parts = new(() =>
    {
        var parts = new Dictionary<object, IPcbComponent>(ReferenceEqualityComparer.Instance);
        foreach (var c in board.Components) foreach (var p in c.Pads) parts[p] = c;
        return parts;
    });
    private readonly Lazy<ILookup<string, IPcbPad>> _pads = new(() => board.Pads.Where(p => p.NetName is not null && p.HoleSize <= Coord.Zero).ToLookup(p => p.NetName!, StringComparer.OrdinalIgnoreCase));
    private readonly Lazy<List<(Coord Diameter, Coord Hole)>> _there = new(() => board.Vias.Select(v => (v.Diameter, v.HoleSize)).Distinct().ToList());

    // The size for all of a net's vias where one of its pads is in a grid that the usual one does not fit; null for the usual one.
    public (Coord Diameter, Coord Hole)? For(string net)
    {
        if (_byNet.TryGetValue(net, out var known)) return known;
        (Coord Diameter, Coord Hole)? least = null;
        foreach (var pad in _pads.Value[net])
            if (For(pad) is { } size && (least is null || size.Diameter < least.Value.Diameter)) least = size;
        return _byNet[net] = least;
    }

    // The size for a pad of a grid that the usual one does not fit; null for the usual one.
    public (Coord Diameter, Coord Hole)? For(IPcbPad pad)
    {
        if (pad.NetName is not { } net || pad.HoleSize > Coord.Zero || rules.ViaSize(net) is not { } rule || !_parts.Value.TryGetValue(pad, out var part) || PitchOf(part) is not (> 0 and var pitch)) return null;
        CopperShape via = Look(PcbScopeTest.Via, net), ball = Look(PcbScopeTest.SmdPad, "\0"), track = Look(PcbScopeTest.Track, "\0");
        var size = Math.Max(pad.Size.X.ToRaw(), pad.Size.Y.ToRaw()) * (pad.Shape == PadShape.Rect ? Math.Sqrt(2) : 1);
        // Between four balls, and with a track between it and the next via.
        var between = Math.Sqrt(2) * pitch - size - 2 * rules.CopperGap(via, ball);
        var narrowest = rules.TrackWidth(net, pad.Layer)?.Min.ToRaw() ?? 0.1 * Mm;
        var passed = Math.Min(between, pitch - narrowest - 2 * rules.CopperGap(via, track));
        // The same for the hole, which may have a distance of its own to keep.
        var holeBetween = Math.Sqrt(2) * pitch - size - 2 * rules.HoleGap(via, ball);
        var holePassed = Math.Min(holeBetween, pitch - narrowest - 2 * rules.HoleGap(via, track));
        var usual = rules.ViaToUse(net);
        if (usual.Diameter.ToRaw() <= passed + 2 && usual.Hole.ToRaw() <= holePassed + 2) return null;
        var ring = rules.AnnularRing(net) ?? Coord.Zero;
        bool IsAllowed((Coord Diameter, Coord Hole) s) => s.Diameter >= rule.Diameter.Min && s.Hole >= rule.Hole.Min && s.Hole + ring * 2 <= s.Diameter && s.Diameter <= usual.Diameter && s != usual;
        (Coord Diameter, Coord Hole)? Largest(IEnumerable<(Coord Diameter, Coord Hole)> sizes, double most, double mostHole) =>
            sizes.Where(s => IsAllowed(s) && s.Diameter.ToRaw() <= most + 2 && s.Hole.ToRaw() <= mostHole + 2).OrderByDescending(s => s.Diameter).ThenByDescending(s => s.Hole).Select(s => ((Coord, Coord)?)s).FirstOrDefault();
        var offered = Usual.Append((Coord.Max(rule.Diameter.Min, rule.Hole.Min + ring * 2), rule.Hole.Min)).ToList();
        // One the board has already saves its maker a drill.
        return Largest(_there.Value, passed, holePassed) ?? Largest(offered, passed, holePassed)
            ?? (usual.Diameter.ToRaw() <= between + 2 && usual.Hole.ToRaw() <= holeBetween + 2 ? null : Largest(_there.Value, between, holeBetween) ?? Largest(offered, between, holeBetween));

        CopperShape Look(PcbScopeTest kind, string of) => new() { Source = this, Kind = kind, Layer = pad.Layer, Net = of };
    }

    // From ball to ball, where most have others on all sides; 0 for other parts.
    private double PitchOf(IPcbComponent part) => _pitches.GetValue(part, p =>
    {
        var at = p.Pads.Where(x => x.HoleSize <= Coord.Zero).Select(x => Pt.Of(x.Location)).ToList();
        if (at.Count < Balls) return new StrongBox<double>(0);
        var nearest = at.Select((a, i) => at.Where((_, j) => j != i).Min(b => NetGraph.Length(a, b))).Order().ToList();
        var pitch = nearest[nearest.Count / 2];
        var surrounded = at.Count(a => at.Count(b => NetGraph.Length(a, b) is > 1 and var d && d < 1.05 * pitch) >= 3);
        return new StrongBox<double>(surrounded * 3 >= at.Count ? pitch : 0);
    }).Value;
}
