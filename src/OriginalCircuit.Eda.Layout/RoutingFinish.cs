using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout;

/// <summary>What to do to a board once all of it is routed.</summary>
public sealed record FinishOptions
{
    /// <summary>Whether to put ground vias beside fast signals that change to a layer with another reference (see <see cref="ViaStitcher.ReturnVias"/>).</summary>
    public bool ReturnVias { get; init; } = true;

    /// <summary>Whether to bring nets and pairs to the lengths that matched length rules ask for (see <see cref="LengthTuner.TuneToRules"/>).</summary>
    public bool MatchLengths { get; init; } = true;

    /// <summary>The nets to do it for; null for all.</summary>
    public IReadOnlyCollection<string>? Nets { get; init; }

    /// <summary>Which tracks may be replaced by longer ones; null for all.</summary>
    public Func<IPcbTrack, bool>? MayChange { get; init; }
}

/// <summary>What finishing did.</summary>
/// <param name="ReturnVias">The ground vias put beside signals.</param>
/// <param name="Refused">The signal vias that have none near, and why.</param>
/// <param name="Lengths">Each net and pair that a matched length rule is about.</param>
public sealed record FinishResult(IReadOnlyList<RoutedVia> ReturnVias, IReadOnlyList<RefusedVia> Refused, IReadOnlyList<TunedLength> Lengths);

/// <summary>
/// What is left to do to a board when its nets are joined: a way for the return current of fast signals between their layers, and
/// equal lengths where rules ask for them.
/// </summary>
public static class RoutingFinish
{
    /// <summary>Finishes a board's routing. The result is on the board, poured.</summary>
    /// <param name="board">The routed board, its zones poured.</param>
    /// <param name="pour">Pours the board's zones, in place of their earlier copper.</param>
    /// <param name="options">What to do; null for all of it.</param>
    /// <returns>What was done, and what could not be.</returns>
    public static FinishResult Run(IPcbDocument board, Action pour, FinishOptions? options = null)
    {
        options ??= new FinishOptions();
        IReadOnlyList<RoutedVia> vias = [];
        IReadOnlyList<RefusedVia> refused = [];
        IReadOnlyList<TunedLength> lengths = [];
        // The vias first: they are of use in a few places only, while a track can be lengthened anywhere along it.
        if (options.ReturnVias)
        {
            var fast = new BoardRules(board);
            var result = new ViaStitcher(board).ReturnVias(options.Nets?.Where(fast.IsFast).ToList());
            (vias, refused) = (result.Vias, result.Refused);
            if (vias.Count > 0)
            {
                result.Apply(board);
                pour();
            }
        }
        if (options.MatchLengths)
        {
            var result = new LengthTuner(board, new TuningOptions { MayChange = options.MayChange }).TuneToRules();
            lengths = result.Lengths;
            if (result.Removed.Count > 0)
            {
                result.Apply(board);
                pour();
            }
        }
        return new FinishResult(vias, refused, lengths);
    }
}
