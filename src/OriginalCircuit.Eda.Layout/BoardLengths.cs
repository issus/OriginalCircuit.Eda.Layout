using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>How long a net's tracks are.</summary>
/// <param name="Net">The net.</param>
/// <param name="Length">The length of its tracks and arcs. Vias add nothing.</param>
/// <param name="Delay">How long a signal takes along them, in picoseconds.</param>
public sealed record NetLength(string Net, Coord Length, double Delay)
{
    /// <summary>The length on each layer, by <see cref="PcbLayerInfo.Id"/>.</summary>
    public IReadOnlyDictionary<int, Coord> ByLayer { get; init; } = new Dictionary<int, Coord>();

    /// <summary>How many vias the net has.</summary>
    public int Vias { get; init; }

    /// <summary>Whether copper joins all the net's pads.</summary>
    public bool IsJoined { get; init; }

    /// <summary>
    /// Whether the delay, or part of it, was worked out from the stackup because no impedance profile gives it. Such a delay
    /// is good to a few percent.
    /// </summary>
    public bool IsDelayEstimated { get; init; }
}

/// <summary>How a differential pair runs.</summary>
/// <param name="Pair">The pair's name.</param>
/// <param name="Positive">The positive net.</param>
/// <param name="Negative">The negative net.</param>
public sealed record PairLength(string Pair, NetLength Positive, NetLength Negative)
{
    /// <summary>How much of the pair runs side by side, no farther apart than its rule lets it.</summary>
    public Coord CoupledLength { get; init; }

    /// <summary>The longer of what each net runs away from the other.</summary>
    public Coord UncoupledLength { get; init; }

    /// <summary>The least gap between the two where they run side by side; null when they never do.</summary>
    public Coord? LeastGap { get; init; }

    /// <summary>Where the gap is least.</summary>
    public CoordPoint LeastGapAt { get; init; }

    /// <summary>The mean of the two nets' delays, in picoseconds.</summary>
    public double Delay => (Positive.Delay + Negative.Delay) / 2;
}

/// <summary>What is wrong with a net's or a pair's length.</summary>
public enum LengthFindingKind
{
    /// <summary>A net is shorter than its rule lets it be.</summary>
    TooShort,

    /// <summary>A net is longer than its rule lets it be.</summary>
    TooLong,

    /// <summary>A net is not as long as the longest of the nets it is to match.</summary>
    Unmatched,

    /// <summary>The two nets of a pair differ in length.</summary>
    UnmatchedInPair,

    /// <summary>A pair is not as long as the longest of the pairs it is to match.</summary>
    UnmatchedPair,

    /// <summary>The two tracks of a pair are too near each other.</summary>
    PairGap,

    /// <summary>The two nets of a pair run apart for too long.</summary>
    Uncoupled,
}

/// <summary>A length that breaks a rule.</summary>
/// <param name="Kind">What is wrong.</param>
/// <param name="Rule">The rule's name.</param>
/// <param name="Subjects">The nets or pairs: the one at fault first, then the one it is held against.</param>
/// <param name="Actual">What was found: millimetres, or picoseconds when <paramref name="IsDelay"/>. Of two that should match, by how much they differ.</param>
/// <param name="Limit">What the rule asks, in the same unit.</param>
/// <param name="IsDelay">Whether it is delay that was compared.</param>
/// <param name="Message">The finding in words.</param>
public sealed record LengthFinding(LengthFindingKind Kind, string Rule, IReadOnlyList<string> Subjects, double Actual, double Limit, bool IsDelay, string Message);

/// <summary>
/// Measures a board's nets and differential pairs, and checks them against its length, matched length and pair rules. It
/// reads the board once; make another when the board has changed.
/// </summary>
public sealed class BoardLengths
{
    private const double SpeedOfLight = 0.299792458;   // millimetres per picosecond
    private const double UsualDielectric = 4.2;        // where the stackup does not say
    private const double Tolerance = 1e-6;             // what rounding may add to a millimetre or a picosecond

    private readonly record struct Run(int Layer, Pt[] Points, double Width)
    {
        public double Length
        {
            get
            {
                double sum = 0;
                for (var i = 1; i < Points.Length; i++) sum += Distance(Points[i - 1], Points[i]);
                return sum;
            }
        }
    }

    private readonly LayoutBoard _board;
    private readonly BoardRules _rules;
    private readonly ILookup<string, Run> _runs;
    private readonly ILookup<string, IPcbVia> _vias;
    private readonly Dictionary<string, PcbImpedanceProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, NetLength> _measured = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PairLength> _pairs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads a board.</summary>
    /// <param name="board">The board.</param>
    public BoardLengths(IPcbDocument board)
    {
        _rules = new BoardRules(board);
        _board = new LayoutBoard(board, _rules);
        foreach (var p in board.ImpedanceProfiles) _profiles.TryAdd(p.Name, p);
        _runs = board.Tracks.Where(t => t.NetName is not null).Select(t => (Net: t.NetName!, Run: new Run(t.Layer, [Pt.Of(t.Start), Pt.Of(t.End)], t.Width.ToRaw())))
            .Concat(board.Arcs.Where(a => a.NetName is not null).Select(a => (Net: a.NetName!, Run: new Run(a.Layer, Flatten(a), a.Width.ToRaw()))))
            .ToLookup(r => r.Net, r => r.Run, StringComparer.OrdinalIgnoreCase);
        _vias = board.Vias.Where(v => v.NetName is not null).ToLookup(v => v.NetName!, StringComparer.OrdinalIgnoreCase);
    }

    private static double Distance(Pt a, Pt b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double Mm(double raw) => raw / LayoutBoard.Millimetre;

    private static Coord Whole(double raw) => Coord.FromRaw(checked((int)Math.Round(raw)));

    // An arc as short lines: fine enough that their length is the arc's to one part in ten thousand.
    private static Pt[] Flatten(IPcbArc arc)
    {
        var sweep = arc.EndAngle - arc.StartAngle;
        while (sweep <= 0) sweep += 360;
        var n = Math.Max(2, (int)Math.Ceiling(sweep / 2.5));
        var c = Pt.Of(arc.Center);
        var from = new Pt(arc.Radius.ToRaw(), 0).Rotate(arc.StartAngle);
        return Enumerable.Range(0, n + 1).Select(i => c + from.Rotate(sweep * i / n)).ToArray();
    }

    /// <summary>
    /// Measures a net. Between two pads the length is that of the way from one pad's centre to the other's: what a track does
    /// inside a pad counts as the straight line to its centre. A net with more pads is the sum of its tracks.
    /// </summary>
    /// <param name="net">The net's name.</param>
    /// <returns>Its length; nothing long when it has no tracks.</returns>
    public NetLength Net(string net)
    {
        if (_measured.TryGetValue(net, out var known)) return known;
        var byLayer = new Dictionary<int, double>();
        double delay = 0;
        var estimated = false;
        void Add(int layer, double length, double width)
        {
            byLayer[layer] = byLayer.GetValueOrDefault(layer) + length;
            var (perMm, guessed) = DelayOf(net, layer, width);
            delay += Mm(length) * perMm;
            estimated |= guessed;
        }
        foreach (var run in _runs[net]) Add(run.Layer, run.Length, run.Width);
        var pads = _board.ByNet[net].Where(s => s.Source is IPcbPad && !s.IsBareHole).GroupBy(s => s.Source, ReferenceEqualityComparer.Instance).ToList();
        if (pads.Count == 2)
            foreach (var pad in pads)
                foreach (var (layer, more, width) in InsidePad((IPcbPad)pad.Key!, pad.ToList(), net)) Add(layer, more, width);

        return _measured[net] = new NetLength(net, Whole(byLayer.Values.Sum()), delay)
        {
            ByLayer = byLayer.ToDictionary(l => l.Key, l => Whole(l.Value)), Vias = _vias[net].Count(), IsDelayEstimated = estimated,
            IsJoined = BoardConnectivity.Islands(_board, net, []).Count(i => i.Any(s => s.Source is IPcbPad)) <= 1,
        };
    }

    // What to add to a net's length at a pad so that the way inside the pad is the straight line to its centre: more where the
    // track stops short of the centre, less where it wanders.
    private IEnumerable<(int Layer, double More, double Width)> InsidePad(IPcbPad pad, List<CopperShape> shapes, string net)
    {
        foreach (var layer in _runs[net].GroupBy(r => r.Layer))
        {
            var centre = Pt.Of(pad.Location);
            if (shapes.FirstOrDefault(s => s.Layer == layer.Key) is not { } shape)
            {
                // A track on another layer reaches the pad by a via in it, and is measured to the via's centre.
                shape = _board.ByNet[net].FirstOrDefault(s => s.Kind == PcbScopeTest.Via && s.Layer == layer.Key && Inside(shapes[0], s.Lines[0].A));
                if (shape is null) continue;
                centre = shape.Lines[0].A;
            }
            var left = layer.Where(r => r.Length > 0).ToList();
            var ends = left.SelectMany(r => new[] { r.Points[0], r.Points[^1] }.Select(p => (Run: r, At: p)))
                .Where(e => GapTo(shape, e.At) <= e.Run.Width / 2 + 1).OrderBy(e => Distance(e.At, centre)).ToList();
            // Where two tracks meet in the pad neither end is the net's; start from the end nearest the centre.
            if (ends.Count == 0) continue;
            var (run, at) = ends[0];
            double walked = 0;
            var entry = at;
            while (true)
            {
                left.Remove(run);
                var points = Distance(run.Points[0], at) <= Distance(run.Points[^1], at) ? run.Points : run.Points.Reverse().ToArray();
                var outside = false;
                for (var i = 1; i < points.Length && !outside; i++)
                {
                    if (Inside(shape, points[i])) { walked += Distance(points[i - 1], points[i]); entry = points[i]; continue; }
                    double lo = 0, hi = 1;
                    if (Inside(shape, points[i - 1]))
                        for (var k = 0; k < 40; k++)
                        {
                            var mid = (lo + hi) / 2;
                            if (Inside(shape, points[i - 1] + (points[i] - points[i - 1]) * mid)) lo = mid; else hi = mid;
                        }
                    entry = points[i - 1] + (points[i] - points[i - 1]) * lo;
                    walked += Distance(points[i - 1], entry);
                    outside = true;
                }
                if (outside) break;
                at = points[^1];
                var next = left.Where(r => Distance(r.Points[0], at) <= 2 || Distance(r.Points[^1], at) <= 2).ToList();
                if (next.Count != 1) yield break;   // it ends or branches in the pad
                run = next[0];
            }
            yield return (layer.Key, Distance(entry, centre) - walked, run.Width);
        }
    }

    private static double GapTo(CopperShape shape, Pt p) => CopperShape.Gap(shape, new CopperShape
    {
        Source = shape.Source, Kind = PcbScopeTest.Track, Layer = shape.Layer, Lines = [(p, p)],
    }.Measure(), LayoutBoard.Millimetre).Gap;

    private static bool Inside(CopperShape shape, Pt p) => GapTo(shape, p) <= 0;

    // The delay of a millimetre of a net's track, in picoseconds: as the net's impedance profile has it, else worked out.
    private (double PerMm, bool Estimated) DelayOf(string net, int layer, double width) =>
        _rules.Profile(net, layer) is { } name && _profiles.TryGetValue(name, out var profile) && profile.ByLayer.TryGetValue(layer, out var track) && track.Delay is { } delay
            ? (delay, false) : (EstimateDelay(layer, Mm(width)), true);

    // The delay from the dielectrics beside the layer: a microstrip on an outer layer, a stripline on an inner one.
    private double EstimateDelay(int layer, double width)
    {
        var stack = _board.Board.Stackup;
        var at = -1;
        for (var i = 0; i < stack.Count; i++) if (stack[i].Layer == layer && stack[i].Kind == PcbStackMaterialKind.Copper) at = i;
        var above = at < 0 ? null : Beside(-1);
        var below = at < 0 ? null : Beside(1);
        double effective;
        if (above is { } a && below is { } b) effective = (a.Constant / a.Height + b.Constant / b.Height) / (1 / a.Height + 1 / b.Height);
        else
        {
            var (constant, height) = above ?? below ?? (UsualDielectric, 0.2);
            effective = (constant + 1) / 2 + (constant - 1) / 2 / Math.Sqrt(1 + 12 * height / Math.Max(width, 0.01));
            if (at < 0 && layer != _board.Copper[0].Id && layer != _board.Copper[^1].Id) effective = UsualDielectric;
        }
        return Math.Sqrt(effective) / SpeedOfLight;

        // The dielectric between the layer and the next copper that way; null when there is none.
        (double Constant, double Height)? Beside(int way)
        {
            double height = 0, weighed = 0;
            for (var i = at + way; i >= 0 && i < stack.Count; i += way)
            {
                if (stack[i].Kind == PcbStackMaterialKind.Copper) return height > 0 ? (weighed / height, height) : null;
                if (stack[i].Kind != PcbStackMaterialKind.Dielectric) continue;
                var thick = stack[i].Thickness.ToMm();
                height += thick;
                weighed += thick * (stack[i].DielectricConstant ?? UsualDielectric);
            }
            return null;
        }
    }

    /// <summary>Measures a differential pair.</summary>
    /// <param name="pair">The pair.</param>
    /// <returns>Its two nets and how they run beside each other.</returns>
    public PairLength Pair(IPcbDifferentialPair pair)
    {
        if (_pairs.TryGetValue(pair.Name, out var known)) return known;
        var (least, at) = (double.MaxValue, default(Pt));
        double Coupled(string net, string other, out double total)
        {
            double coupled = 0;
            total = 0;
            foreach (var layer in _runs[net].GroupBy(r => r.Layer))
            {
                var most = (_rules.PairGap(net, layer.Key)?.Gap.Max.ToRaw() ?? 0) + 0.005 * LayoutBoard.Millimetre;
                var beside = _runs[other].Where(r => r.Layer == layer.Key && r.Length > 0)
                    .SelectMany(r => Enumerable.Range(1, r.Points.Length - 1).Select(i => (A: r.Points[i - 1], B: r.Points[i], r.Width))).ToList();
                foreach (var run in layer)
                    for (var i = 1; i < run.Points.Length; i++)
                    {
                        Pt p = run.Points[i - 1], q = run.Points[i];
                        var length = Distance(p, q);
                        if (length <= 0) continue;
                        total += length;
                        var steps = Math.Max(1, (int)Math.Ceiling(length / (0.05 * LayoutBoard.Millimetre)));
                        for (var k = 0; k < steps; k++)
                        {
                            var here = p + (q - p) * ((k + 0.5) / steps);
                            var gap = double.MaxValue;
                            foreach (var o in beside)
                            {
                                // Side by side: roughly the same way, and level with the other rather than past its end.
                                var way = o.B - o.A;
                                var size = Distance(o.A, o.B);
                                var along = ((here.X - o.A.X) * way.X + (here.Y - o.A.Y) * way.Y) / size;
                                var turn = Math.Abs(((q.X - p.X) * way.X + (q.Y - p.Y) * way.Y) / (length * size));
                                var slack = 0.05 * LayoutBoard.Millimetre;
                                if (turn < 0.7 || along < -slack || along > size + slack) continue;
                                gap = Math.Min(gap, CopperShape.SegmentDistance(here, here, o.A, o.B).D - (run.Width + o.Width) / 2);
                            }
                            if (gap > most) continue;
                            coupled += length / steps;
                            if (gap < least) (least, at) = (gap, here);
                        }
                    }
            }
            return coupled;
        }
        var p1 = Coupled(pair.PositiveNetName, pair.NegativeNetName, out var positive);
        var n1 = Coupled(pair.NegativeNetName, pair.PositiveNetName, out var negative);
        return _pairs[pair.Name] = new PairLength(pair.Name, Net(pair.PositiveNetName), Net(pair.NegativeNetName))
        {
            CoupledLength = Whole(Math.Min(p1, n1)), UncoupledLength = Whole(Math.Max(positive - p1, negative - n1)),
            LeastGap = least == double.MaxValue ? null : Whole(least), LeastGapAt = at.ToCoordPoint(),
        };
    }

    /// <summary>
    /// Checks every net and pair against the length, matched length and pair rules. Of the rules of a kind that cover a net the
    /// most important counts, and the nets a matched length rule is on are held against the longest of them. A net with a pad
    /// still to be joined has no length yet and is left out.
    /// </summary>
    /// <returns>What breaks a rule.</returns>
    public IReadOnlyList<LengthFinding> Check()
    {
        var findings = new List<LengthFinding>();
        var nets = _runs.Select(r => r.Key).Select(Net).Where(n => n.IsJoined && n.Length > Coord.Zero).OrderBy(n => n.Net, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var n in nets)
        {
            var (rule, limit) = RuleOf<PcbRuleConstraint.Length>(new(PcbScopeTest.Track, n.Net, 0));
            if (rule is null || limit is null) continue;
            double length = n.Length.ToMm(), least = limit.Min.ToMm(), most = limit.Max.ToMm();
            if (length < least - Tolerance)
                findings.Add(new LengthFinding(LengthFindingKind.TooShort, rule, [n.Net], length, least, false, $"{n.Net} is {length:0.###} mm long, under {least:0.###} mm ({rule})"));
            if (most > 0 && length > most + Tolerance)
                findings.Add(new LengthFinding(LengthFindingKind.TooLong, rule, [n.Net], length, most, false, $"{n.Net} is {length:0.###} mm long, over {most:0.###} mm ({rule})"));
        }

        foreach (var group in nets.Select(n => (Net: n, Rule: RuleOf<PcbRuleConstraint.MatchedLength>(new(PcbScopeTest.Track, n.Net, 0))))
                     .Where(n => n.Rule.Constraint is { BetweenNets: true }).GroupBy(n => n.Rule.Name!))
            Match(LengthFindingKind.Unmatched, group.Key, group.First().Rule.Constraint!, group.Select(n => (n.Net.Net, n.Net.Length.ToMm(), n.Net.Delay)).ToList());

        var pairs = _board.Board.DifferentialPairs.Select(Pair).Where(p => p.Positive is { IsJoined: true, Length: var l1 } && l1 > Coord.Zero && p.Negative is { IsJoined: true, Length: var l2 } && l2 > Coord.Zero)
            .OrderBy(p => p.Pair, StringComparer.OrdinalIgnoreCase).ToList();
        var matched = pairs.Select(p => (Pair: p, Rule: RuleOf<PcbRuleConstraint.MatchedLength>(new(PcbScopeTest.Net, null, 0, Pair: p.Pair)))).ToList();
        foreach (var group in matched.Where(p => p.Rule.Constraint is { BetweenPairs: true }).GroupBy(p => p.Rule.Name!))
            Match(LengthFindingKind.UnmatchedPair, group.Key, group.First().Rule.Constraint!,
                group.Select(p => (p.Pair.Pair, (p.Pair.Positive.Length.ToMm() + p.Pair.Negative.Length.ToMm()) / 2, p.Pair.Delay)).ToList());
        foreach (var p in pairs)
        {
            var (name, rule) = RuleOf<PcbRuleConstraint.MatchedLength>(new(PcbScopeTest.Track, p.Positive.Net, 0));
            if (rule is { WithinPairs: true })
                Match(LengthFindingKind.UnmatchedInPair, name!, rule, [(p.Positive.Net, p.Positive.Length.ToMm(), p.Positive.Delay), (p.Negative.Net, p.Negative.Length.ToMm(), p.Negative.Delay)]);
        }

        foreach (var p in pairs)
        {
            var (rule, asked) = RuleOf<PcbRuleConstraint.PairGap>(new(PcbScopeTest.Track, p.Positive.Net, _runs[p.Positive.Net].First().Layer));
            if (rule is null || asked is null) continue;
            double apart = p.UncoupledLength.ToMm(), most = asked.MaxUncoupledLength?.ToMm() ?? double.MaxValue;
            if (apart > most + Tolerance)
                findings.Add(new LengthFinding(LengthFindingKind.Uncoupled, rule, [p.Pair], apart, most, false, $"{p.Pair} runs {apart:0.###} mm uncoupled, over {most:0.###} mm ({rule})"));
            var least = asked.ByLayer.Values.Select(g => g.Min).Append(asked.Gap.Min).Where(g => g > Coord.Zero).DefaultIfEmpty(Coord.Zero).Min().ToMm();
            if (p.LeastGap is { } gap && gap.ToMm() < least - 0.0005)
                findings.Add(new LengthFinding(LengthFindingKind.PairGap, rule, [p.Pair], gap.ToMm(), least, false,
                    $"The tracks of {p.Pair} are {gap.ToMm():0.###} mm apart at ({p.LeastGapAt.X.ToMm():0.###}, {p.LeastGapAt.Y.ToMm():0.###}), under {least:0.###} mm ({rule})"));
        }
        return findings;

        (string? Name, TConstraint? Constraint) RuleOf<TConstraint>(BoardRules.Subject s) where TConstraint : PcbRuleConstraint =>
            _rules.RuleFor<TConstraint>(s) is { } rule ? (rule.Name, (TConstraint)rule.Constraint) : (null, null);

        void Match(LengthFindingKind kind, string rule, PcbRuleConstraint.MatchedLength asked, List<(string Name, double Length, double Delay)> group)
        {
            if (group.Count < 2) return;
            var byDelay = asked.DelayTolerance is not null;
            double Of((string Name, double Length, double Delay) n) => byDelay ? n.Delay : n.Length;
            var limit = asked.DelayTolerance ?? asked.Tolerance.ToMm();
            var unit = byDelay ? "ps" : "mm";
            var longest = group.MaxBy(Of);
            foreach (var n in group)
                if (Of(longest) - Of(n) is var by && by > limit + Tolerance)
                    findings.Add(new LengthFinding(kind, rule, [n.Name, longest.Name], by, limit, byDelay,
                        $"{n.Name} is {Of(n):0.###} {unit}, {by:0.###} {unit} less than {longest.Name}, over {limit:0.###} {unit} ({rule})"));
        }
    }
}
