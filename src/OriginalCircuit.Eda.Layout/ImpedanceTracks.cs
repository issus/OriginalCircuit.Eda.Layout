using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>Works out the tracks that have an impedance on a board's layers, from what the board is made of.</summary>
public sealed class ImpedanceTracks
{
    private const double UsualPermittivity = 4.2;

    private readonly IPcbDocument _board;
    private readonly IImpedanceSolver _solver;
    private readonly List<PcbStackLayerInfo> _stack;
    private readonly IReadOnlyDictionary<int, LayerUse> _uses;
    private readonly Dictionary<(Coord Width, Coord? Gap, Coord Thickness, string Around), TrackImpedance> _known = [];
    private readonly Dictionary<(string Around, Coord Thickness, double Ohms, bool IsPair, Coord Least), (PcbImpedanceTrack Track, Coord Narrowest, Coord Widest)?> _found = [];

    /// <summary>Reads a board's build.</summary>
    /// <param name="board">The board.</param>
    /// <param name="solver">What works out an impedance; null for a <see cref="StaticFieldSolver"/>.</param>
    /// <param name="uses">What some layers are for, by id, where the board does not tell.</param>
    public ImpedanceTracks(IPcbDocument board, IImpedanceSolver? solver = null, IReadOnlyDictionary<int, LayerUse>? uses = null)
    {
        ArgumentNullException.ThrowIfNull(board);
        (_board, _solver, _uses) = (board, solver ?? new StaticFieldSolver(), LayerUses.Read(board, uses));
        _stack = board.Stackup.ToList();
    }

    /// <summary>Whether the board tells what it is made of: without that there is nothing to work out.</summary>
    public bool IsKnown => _stack.Any(s => s.Kind == PcbStackMaterialKind.Dielectric && s.Thickness > Coord.Zero);

    /// <summary>What a track on a layer looks like cut across.</summary>
    /// <param name="layer">The layer's id.</param>
    /// <param name="width">How wide the track is.</param>
    /// <param name="gap">The gap to the other of a pair; null for a single one.</param>
    /// <param name="references">The layers its return current is on; none for the nearest of ground or supplies on either side.</param>
    /// <returns>The section; null when the board has no such layer for return currents, or does not tell what it is made of.</returns>
    public TrackSection? Section(int layer, Coord width, Coord? gap = null, IReadOnlyList<int>? references = null)
    {
        var at = _stack.FindIndex(s => s.Layer == layer);
        if (at < 0 || !IsKnown) return null;
        var (up, down) = (Toward(-1), Toward(1));
        // The nearer one is taken for the one below.
        var (below, above) = (up, down) switch
        {
            (null, null) => (null, null),
            (null, { } d) => (d, null),
            ({ } u, null) => (u, null),
            var (u, d) => u!.Sum(s => s.Thickness.ToMm()) < d!.Sum(s => s.Thickness.ToMm()) ? (u, d) : (d, u),
        };
        if (below is null) return null;
        var outside = above ?? Mask(ReferenceEquals(below, up) ? 1 : -1);
        return new TrackSection(width, gap, _stack[at].Thickness > Coord.Zero ? _stack[at].Thickness : Coord.FromMm(0.035)) { Below = below, Above = outside, IsClosed = above is not null };

        bool IsReference(int id) => references is { Count: > 0 } ? references.Contains(id) : _uses.GetValueOrDefault(id) is LayerUse.Ground or LayerUse.Power;

        List<Slab>? Toward(int way)
        {
            var slabs = new List<Slab>();
            for (var i = at + way; i >= 0 && i < _stack.Count; i += way)
            {
                if (_stack[i].Layer is { } id && _stack[i].Kind == PcbStackMaterialKind.Copper)
                {
                    if (IsReference(id)) return slabs.Count > 0 ? slabs : null;
                    // Tracks of other signals are in the way of nothing: what is between them counts.
                    if (slabs.Count > 0) slabs.Add(slabs[^1] with { Thickness = _stack[i].Thickness });
                }
                else if (_stack[i].Kind == PcbStackMaterialKind.Dielectric && _stack[i].Thickness > Coord.Zero) slabs.Add(new Slab(_stack[i].Thickness, _stack[i].DielectricConstant is > 1 and var er ? er : UsualPermittivity));
            }
            return null;
        }

        List<Slab> Mask(int way)
        {
            for (var i = at + way; i >= 0 && i < _stack.Count; i += way)
                if (_stack[i].Kind == PcbStackMaterialKind.SolderMask && _stack[i].Thickness > Coord.Zero) return [new Slab(_stack[i].Thickness, _stack[i].DielectricConstant is > 1 and var er ? er : 3.5)];
                else if (_stack[i].Kind == PcbStackMaterialKind.Dielectric) return [new Slab(_stack[i].Thickness, _stack[i].DielectricConstant ?? UsualPermittivity)];
            return [];
        }
    }

    /// <summary>The impedance of a section.</summary>
    /// <param name="section">The section.</param>
    /// <returns>Its impedance and delay.</returns>
    public TrackImpedance Of(TrackSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        // Layers that are alike are worked out once.
        var key = (section.Width, section.Gap, section.Thickness, Around(section));
        return _known.TryGetValue(key, out var known) ? known : _known[key] = _solver.Solve(section);
    }

    /// <summary>The track that has an impedance on a layer.</summary>
    /// <param name="layer">The layer's id.</param>
    /// <param name="ohms">The impedance: of a pair the differential one.</param>
    /// <param name="isPair">Whether it is for a pair.</param>
    /// <param name="least">The narrowest track, and the narrowest gap in a pair, that can be made.</param>
    /// <returns>
    /// The track with what it comes to, and the widths between which it stays within a tenth of the impedance; null when the board
    /// has no layer for its return current, or a track of that impedance would be narrower than can be made or wider than makes sense.
    /// </returns>
    public (PcbImpedanceTrack Track, Coord Narrowest, Coord Widest)? For(int layer, double ohms, bool isPair, Coord least)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ohms);
        if (Section(layer, least) is not { } shape) return null;
        var like = (Around(shape), shape.Thickness, ohms, isPair, least);
        if (_found.TryGetValue(like, out var before)) return before is { } b ? (b.Track with { References = References(layer) }, b.Narrowest, b.Widest) : null;
        return _found[like] = Find(shape, layer, ohms, isPair, least);
    }

    private static string Around(TrackSection s) => string.Join(' ', s.Below) + (s.IsClosed ? "|" : "/") + string.Join(' ', s.Above);

    // The layers above and below that a layer's return currents are on.
    private List<int> References(int layer)
    {
        var at = _stack.FindIndex(s => s.Layer == layer);
        var found = new List<int>();
        foreach (var way in new[] { -1, 1 })
            for (var i = at + way; i >= 0 && i < _stack.Count; i += way)
                if (_stack[i].Layer is { } id && _uses.GetValueOrDefault(id) is LayerUse.Ground or LayerUse.Power)
                {
                    found.Add(id);
                    break;
                }
        return found;
    }

    private (PcbImpedanceTrack Track, Coord Narrowest, Coord Widest)? Find(TrackSection shape, int layer, double ohms, bool isPair, Coord least)
    {
        var height = shape.Below.Sum(s => s.Thickness.ToMm());
        double narrow = least.ToMm(), wide = Math.Max(6 * height, 4 * narrow);
        // The two of a pair a width apart; farther where the tracks would be too narrow otherwise.
        double apart = 1;
        Coord? Gap(double width) => isPair ? Coord.Max(least, Coord.FromMm(width * apart)) : null;
        var width = Width(ohms, null);
        for (; width is null && isPair && apart < 3; width = Width(ohms, null)) apart += 0.5;
        if (width is null) return null;
        var best = Math.Round(width.Value, 3);
        var gap = Gap(best);
        var found = Of(Section(layer, Coord.FromMm(best), gap)!);
        double from = Width(ohms * 1.1, gap) ?? narrow, to = Width(ohms * 0.9, gap) ?? wide;
        return (new PcbImpedanceTrack(Coord.FromMm(best)) { Gap = gap, Impedance = found.Ohms, Delay = found.Delay, References = References(layer) }, Coord.FromMm(Math.Ceiling(from * 1000) / 1000), Coord.FromMm(Math.Floor(to * 1000) / 1000));

        // The wider, the lower; null when no width between the narrowest and the widest has it.
        double? Width(double asked, Coord? fixedGap)
        {
            double At(double w) => Of(Section(layer, Coord.FromMm(w), isPair ? fixedGap ?? Gap(w) : null)!).Ohms;
            double low = narrow, high = wide, over = At(low) - asked;
            if (over < 0) return null;
            double under = At(high) - asked;
            if (under > 0) return null;
            // Impedance goes about by the logarithm of the width. An end that stays put for long loses weight.
            for (var (i, last) = (0, 0); i < 30; i++)
            {
                var guess = low * Math.Pow(high / low, Math.Clamp(over / (over - under), 0.02, 0.98));
                var off = At(guess) - asked;
                if (Math.Abs(off) < asked * 0.0005 || high - low < 0.0004) return guess;
                if (off > 0)
                {
                    (low, over) = (guess, off);
                    if (last > 0) under /= 2;
                }
                else
                {
                    (high, under) = (guess, off);
                    if (last < 0) over /= 2;
                }
                last = Math.Sign(off);
            }
            return Math.Sqrt(low * high);
        }
    }
}
