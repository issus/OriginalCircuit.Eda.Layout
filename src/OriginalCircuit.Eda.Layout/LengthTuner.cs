using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>How the corners of a meander are made.</summary>
public enum MeanderCorners
{
    /// <summary>Cut at 45 degrees.</summary>
    Chamfered,

    /// <summary>Rounded, with arcs.</summary>
    Rounded,
}

/// <summary>How to lengthen tracks. Clearances and pair gaps come from the board's design rules.</summary>
public sealed record TuningOptions
{
    /// <summary>How far a meander may reach from its track. A few long legs make fewer corners than many short ones.</summary>
    public Coord MaxAmplitude { get; init; } = Coord.FromMm(4);

    /// <summary>The gap between the legs of a meander, and from it to other tracks of its own net; null for three times the track's width, and for a pair at least one and a half times what its two tracks take up.</summary>
    public Coord? Gap { get; init; }

    /// <summary>
    /// How far one net of a differential pair may bow away from the other where the two run side by side, to even out their
    /// lengths; null for twice the track's width. The parts of a pair that run alone are used first.
    /// </summary>
    public Coord? SkewAmplitude { get; init; }

    /// <summary>How corners are made.</summary>
    public MeanderCorners Corners { get; init; } = MeanderCorners.Chamfered;

    /// <summary>The layers to lengthen tracks on, by id; null for all.</summary>
    public IReadOnlyCollection<int>? Layers { get; init; }

    /// <summary>The tracks that may be changed; null for all that belong to no component.</summary>
    public Func<IPcbTrack, bool>? MayChange { get; init; }

    // The nets and pairs that have the choice of room before others. Of the rest, what is shortest goes first.
    internal IReadOnlyList<string> First { get; init; } = [];
}

/// <summary>How a net or a pair came out of tuning. Lengths are in millimetres, or picoseconds when delays were matched.</summary>
/// <param name="Name">The net, or the pair.</param>
/// <param name="Before">What it was.</param>
/// <param name="Target">What it was to be.</param>
/// <param name="After">What it is.</param>
/// <param name="Reason">Why it is not what it was to be, within the tolerance; null when it is.</param>
public sealed record TunedLength(string Name, double Before, double Target, double After, string? Reason);

/// <summary>A piece of arc to add, anticlockwise from its start to its end.</summary>
/// <param name="NetName">The net.</param>
/// <param name="Layer">The layer's id.</param>
/// <param name="Center">The centre.</param>
/// <param name="Radius">The radius.</param>
/// <param name="StartAngle">Where it starts, in degrees.</param>
/// <param name="EndAngle">Where it ends.</param>
/// <param name="Width">The width.</param>
public sealed record RoutedArc(string NetName, int Layer, CoordPoint Center, Coord Radius, double StartAngle, double EndAngle, Coord Width);

/// <summary>What tuning changes. Nothing is on the board until <see cref="Apply"/>.</summary>
/// <param name="Lengths">Each net and pair looked at.</param>
/// <param name="Removed">The tracks to take off the board.</param>
/// <param name="Tracks">The tracks to put in their place.</param>
/// <param name="Arcs">The arcs to put in their place.</param>
public sealed record TuningResult(IReadOnlyList<TunedLength> Lengths, IReadOnlyList<IPcbTrack> Removed, IReadOnlyList<RoutedTrack> Tracks, IReadOnlyList<RoutedArc> Arcs)
{
    /// <summary>Carries the changes out on the board. Zones are to be poured again after it.</summary>
    /// <param name="board">The board that was tuned.</param>
    public void Apply(IPcbDocument board)
    {
        foreach (var t in Removed) board.RemoveTrack(t);
        foreach (var t in Tracks) board.CreateTrack(t.Start, t.End, t.Width, t.Layer, t.NetName);
        foreach (var a in Arcs) board.CreateArc(a.Center, a.Radius, a.StartAngle, a.EndAngle, a.Width, a.Layer, a.NetName);
    }
}

/// <summary>
/// Lengthens tracks with meanders until nets and differential pairs match. A pair is lengthened as one, so that its two tracks
/// stay side by side, and gain the same. What is too short is brought to the middle of what the tolerance allows, and what is
/// within it is left alone.
/// </summary>
public sealed class LengthTuner
{
    // A straight track or an arc as it would be on the board.
    private sealed class Piece
    {
        public required string Net;
        public required CopperShape Shape;
        public Pt A, B;
        public double Width;
        public IPcbTrack? Original;      // null for a new one
        public object? Root;             // the track on the board it is, or takes the place of part of
        public RoutedArc? Arc;
    }

    // One track of a run: it lies at an offset to the left of the run's centre line, from one place along it to another.
    private readonly record struct Strand(Piece Piece, double Offset, double From, double To);

    private readonly record struct Bump(double At, int Way, double Height);

    private readonly IPcbDocument _document;
    private readonly TuningOptions _options;
    private readonly BoardRules _rules;
    private readonly LayoutBoard _board;
    private readonly BoardLengths _lengths;
    private readonly Dictionary<string, List<Piece>> _pieces = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (double Length, double Delay)> _added = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<object, (double Length, double Delay)> _addedOn = new(ReferenceEqualityComparer.Instance);    // by the track it was
    private readonly Dictionary<string, IPcbDifferentialPair> _pairOf = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TunedLength> _done = new(StringComparer.OrdinalIgnoreCase);

    // Where the pads of the larger parts are: the room between them is for getting at them.
    private readonly List<(double MinX, double MinY, double MaxX, double MaxY)> _parts;
    private const int ManyPads = 8;

    // The supplies' areas, by layer: a meander there would cut them up.
    private readonly ILookup<int, CopperArea> _supplies;

    // What a corner takes off the two legs that meet in it, for each unit its cut is long.
    private readonly double _saved;

    /// <summary>Reads a board.</summary>
    /// <param name="board">The board.</param>
    /// <param name="options">How to lengthen tracks; null for the defaults.</param>
    public LengthTuner(IPcbDocument board, TuningOptions? options = null)
    {
        _document = board;
        _options = options ?? new TuningOptions();
        _rules = new BoardRules(board);
        _board = new LayoutBoard(board, _rules);
        _lengths = new BoardLengths(board);
        _parts = _board.Shapes.Where(s => s is { Component: not null, Source: IPcbPad }).GroupBy(s => s.Component!, ReferenceEqualityComparer.Instance)
            .Where(g => g.Select(s => s.Source).Distinct(ReferenceEqualityComparer.Instance).Count() >= ManyPads)
            .Select(g => (g.Min(s => s.MinX), g.Min(s => s.MinY), g.Max(s => s.MaxX), g.Max(s => s.MaxY))).ToList();
        _supplies = board.Zones.Where(z => z.NetName is { } n && _rules.RoleOf(n) == NetRole.Power && z.Outline.Count >= 3)
            .SelectMany(z => z.Layers.Select(l => (Layer: l, Area: new CopperArea(LayoutBoard.Flatten(z.Outline))))).ToLookup(z => z.Layer, z => z.Area);
        foreach (var p in board.DifferentialPairs) _pairOf[p.PositiveNetName] = _pairOf[p.NegativeNetName] = p;
        _saved = _options.Corners == MeanderCorners.Rounded ? 2 - Math.PI / 2 : 2 - Math.Sqrt(2);
    }

    /// <summary>
    /// Lengthens whatever a matched length rule finds too short. Where that leaves some without room, it is done over with those going
    /// first, and the best of it is what counts.
    /// </summary>
    /// <param name="board">The board.</param>
    /// <param name="options">How to lengthen tracks; null for the defaults.</param>
    /// <returns>The changes, and what could not be matched.</returns>
    public static TuningResult MatchToRules(IPcbDocument board, TuningOptions? options = null)
    {
        options ??= new TuningOptions();
        TuningResult? best = null;
        static (int, double) Short(TuningResult r) => (r.Lengths.Count(l => l.Reason is not null), r.Lengths.Where(l => l.Reason is not null).Sum(l => Math.Abs(l.Target - l.After)));
        for (var round = 0; round < Rounds; round++)
        {
            var result = new LengthTuner(board, options).TuneToRules();
            if (best is null || Short(result).CompareTo(Short(best)) < 0) best = result;
            var wanting = result.Lengths.Where(l => l.Reason is not null && l.After > l.Before).OrderByDescending(l => l.Target - l.After).Select(l => l.Name).ToList();
            var first = wanting.Concat(options.First.Except(wanting, StringComparer.OrdinalIgnoreCase)).ToList();
            if (wanting.Count == 0 || first.SequenceEqual(options.First)) break;
            options = options with { First = first };
        }
        return best!;
    }

    private const int Rounds = 5;

    /// <summary>Lengthens whatever a matched length rule finds too short.</summary>
    /// <returns>The changes, and what could not be matched.</returns>
    public TuningResult TuneToRules()
    {
        // The nets of a pair first, since evening them out changes how long the pair is.
        foreach (var g in _lengths.Matched().OrderBy(g => g.Kind != LengthFindingKind.UnmatchedInPair))
        {
            var (byDelay, tolerance) = (g.ByDelay, g.Tolerance);
            double Is(string m) => g.IsPaths ? PathNow(m, byDelay) : Now(m, byDelay);
            var target = g.Members.Max(Is);
            if (g.Members.All(m => target - Is(m) <= tolerance)) foreach (var m in g.Members) Tell(m, target, tolerance, byDelay, null, g.IsPaths);
            else if (g.IsPaths) TunePaths(g.Members, target, tolerance, byDelay);
            else Tune(g.Members, target, tolerance, byDelay);
        }
        return Result();
    }

    /// <summary>Lengthens the shorter of some nets or pairs until their delays match.</summary>
    /// <param name="names">The nets, or differential pairs, by name. Of a pair the mean of its two nets counts.</param>
    /// <param name="tolerance">How far apart they may stay, in picoseconds.</param>
    /// <param name="target">The delay to reach; null for that of the longest.</param>
    /// <returns>The changes so far, and what could not be matched.</returns>
    public TuningResult MatchDelays(IReadOnlyCollection<string> names, double tolerance, double? target = null)
    {
        Tune(names, target ?? names.Max(n => Now(n, true)), tolerance, true);
        return Result();
    }

    /// <summary>Lengthens the shorter of some nets or pairs until their lengths match.</summary>
    /// <param name="names">The nets, or differential pairs, by name. Of a pair the mean of its two nets counts.</param>
    /// <param name="tolerance">How far apart they may stay.</param>
    /// <param name="target">The length to reach; null for that of the longest.</param>
    /// <returns>The changes so far, and what could not be matched.</returns>
    public TuningResult MatchLengths(IReadOnlyCollection<string> names, Coord tolerance, Coord? target = null)
    {
        Tune(names, target?.ToMm() ?? names.Max(n => Now(n, false)), tolerance.ToMm(), false);
        return Result();
    }

    private TuningResult Result()
    {
        var alive = _pieces.Values.SelectMany(p => p).Where(p => p.Original is null).ToList();
        var kept = _pieces.Values.SelectMany(p => p).Select(p => p.Original).OfType<IPcbTrack>().ToHashSet<object>(ReferenceEqualityComparer.Instance);
        return new TuningResult(_done.Values.ToList(), _taken.Where(t => !kept.Contains(t)).ToList(),
            alive.Where(p => p.Arc is null).Select(p => new RoutedTrack(p.Net, p.Shape.Layer, p.A.ToCoordPoint(), p.B.ToCoordPoint(), Whole(p.Width))).ToList(),
            alive.Select(p => p.Arc).OfType<RoutedArc>().ToList());
    }

    private readonly List<IPcbTrack> _taken = [];

    private static Coord Whole(double raw) => Coord.FromRaw((int)Math.Round(raw));

    private IPcbDifferentialPair? PairNamed(string name) => _document.DifferentialPairs.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    private bool IsNet(string name) => _board.ByNet.Contains(name);

    // How long a net or a pair is now, in millimetres or picoseconds.
    private double Now(string name, bool byDelay)
    {
        if (!IsNet(name) && PairNamed(name) is { } pair) return (Now(pair.PositiveNetName, byDelay) + Now(pair.NegativeNetName, byDelay)) / 2;
        var was = _lengths.Net(name);
        var added = _added.GetValueOrDefault(name);
        return byDelay ? was.Delay + added.Delay : was.Length.ToMm() + added.Length;
    }

    private double Before(string name, bool byDelay)
    {
        if (!IsNet(name) && PairNamed(name) is { } pair) return (Before(pair.PositiveNetName, byDelay) + Before(pair.NegativeNetName, byDelay)) / 2;
        var was = _lengths.Net(name);
        return byDelay ? was.Delay : was.Length.ToMm();
    }

    private void Tell(string name, double target, double tolerance, bool byDelay, string? reason, bool isPath = false)
    {
        var now = isPath ? PathNow(name, byDelay) : Now(name, byDelay);
        var was = !isPath ? Before(name, byDelay) : byDelay ? _lengths.SignalPath(name)!.Delay : _lengths.SignalPath(name)!.Length.ToMm();
        _done[name] = new TunedLength(name, was, target, now, Math.Abs(target - now) <= tolerance ? null : reason ?? "It is longer than it was to be.");
    }

    // How long a signal path is now: what its nets gained elsewhere is not on its way.
    private double PathNow(string name, bool byDelay)
    {
        var was = _lengths.SignalPath(name)!;
        double length = was.Length.ToMm(), delay = was.Delay;
        foreach (var track in was.Along)
            if (_addedOn.TryGetValue(track, out var added)) (length, delay) = (length + added.Length, delay + added.Delay);
        return byDelay ? delay : length;
    }

    // Lengthens signal paths, each on tracks of its own: another that shares one would get longer with it.
    private void TunePaths(IReadOnlyCollection<string> names, double target, double tolerance, bool byDelay)
    {
        var aim = target - tolerance / 2;
        var left = names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(TurnOf).ThenBy(n => PathNow(n, byDelay)).ToList();
        bool Matches(string n) => target - PathNow(n, byDelay) <= tolerance * 0.9;
        while (left.Count > 0)
        {
            var way = _rules.Ways.Named(left[0])!;
            left.RemoveAt(0);
            var partner = _rules.Ways.PartnerOf(way) is { } other && left.FindIndex(n => string.Equals(n, other.Name, StringComparison.OrdinalIgnoreCase)) is >= 0 and var at ? other : null;
            if (partner is not null) left.RemoveAll(n => string.Equals(n, partner.Name, StringComparison.OrdinalIgnoreCase));
            var both = partner is null ? new[] { way } : [way, partner];
            if (both.All(w => Matches(w.Name)))
            {
                foreach (var w in both) Tell(w.Name, target, tolerance, byDelay, null, true);
                continue;
            }
            // The two of a pair together as far as the longer of them needs, and the shorter by itself for the rest.
            var most = aim;
            if (partner is not null)
            {
                foreach (var net in way.Nets.Where(_pairOf.ContainsKey).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var need = aim - Math.Max(PathNow(way.Name, byDelay), PathNow(partner.Name, byDelay));
                    if (OnlyOn(both, () => LengthenPair(_pairOf[net], need, byDelay)) is null) break;
                }
                most = Math.Min(aim, Math.Max(PathNow(way.Name, byDelay), PathNow(partner.Name, byDelay)));
            }
            foreach (var w in both)
            {
                string? reason = null;
                // On the net with the longest straight track first; what that has no room for goes on the others.
                foreach (var net in w.Nets.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => PiecesOf(n).Where(p => p.Arc is null).Select(p => Length(p.A, p.B)).DefaultIfEmpty(0).Max()))
                    if ((reason = OnlyOn([w], () => Lengthen(net, most - PathNow(w.Name, byDelay), byDelay))) is null) break;
                Tell(w.Name, target, tolerance, byDelay, reason, true);
            }
        }
    }

    private HashSet<object>? _may;

    // Does something to only those tracks that some paths go along, and that no other path does.
    private string? OnlyOn(IReadOnlyCollection<SignalWays.Way> ways, Func<string?> what)
    {
        _may = ways.SelectMany(w => _lengths.SignalPath(w.Name)!.Along).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var other in ways.SelectMany(w => w.Nets).Distinct(StringComparer.OrdinalIgnoreCase).SelectMany(n => _rules.Ways.ByNet[n]).Distinct().Where(o => !ways.Contains(o)))
            if (_lengths.SignalPath(other.Name) is { } path) _may.ExceptWith(path.Along);
        try { return what(); }
        finally { _may = null; }
    }

    private bool MayUse(Piece p) => _may is null || p.Root is not null && _may.Contains(p.Root);

    // What needs the most has the choice of room.
    private int TurnOf(string name)
    {
        var at = _options.First.ToList().FindIndex(f => string.Equals(f, name, StringComparison.OrdinalIgnoreCase));
        return at < 0 ? int.MaxValue : at;
    }

    private void Tune(IReadOnlyCollection<string> names, double target, double tolerance, bool byDelay)
    {
        // What matches already is left alone, unless only just: another program may measure it a little differently.
        bool Matches(string n) => target - Now(n, byDelay) <= tolerance * 0.9;
        var aim = target - tolerance / 2;      // no more copper than it takes, and well within what is allowed
        var left = names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(TurnOf).ThenBy(n => Now(n, byDelay)).ToList();
        while (left.Count > 0)
        {
            var name = left[0];
            left.RemoveAt(0);
            string? reason;
            if (Matches(name) && (!_pairOf.TryGetValue(name, out var its) || Matches(Other(its, name))))
            {
                Tell(name, target, tolerance, byDelay, null);
                continue;
            }
            if (!IsNet(name) && PairNamed(name) is { } whole)
            {
                reason = Joined(whole.PositiveNetName) ?? Joined(whole.NegativeNetName) ?? LengthenPair(whole, aim - Now(name, byDelay), byDelay);
                Tell(name, target, tolerance, byDelay, reason);
                continue;
            }
            // Both nets of a pair: together as far as the longer of them needs, and the shorter by itself for the rest.
            if (_pairOf.TryGetValue(name, out var pair) && Other(pair, name) is var other && left.FindIndex(n => string.Equals(n, other, StringComparison.OrdinalIgnoreCase)) is >= 0 and var at)
            {
                left.RemoveAt(at);
                reason = Joined(name) ?? Joined(other);
                if (reason is null)
                {
                    LengthenPair(pair, aim - Math.Max(Now(name, byDelay), Now(other, byDelay)), byDelay);
                    // One by itself no further than the other: they are better short together than right apart.
                    var both = Math.Min(aim, Math.Max(Now(name, byDelay), Now(other, byDelay)));
                    foreach (var n in new[] { name, other }) Tell(n, target, tolerance, byDelay, Lengthen(n, both - Now(n, byDelay), byDelay) ?? "There is no room beside the pair for all it is short of.");
                }
                else foreach (var n in new[] { name, other }) Tell(n, target, tolerance, byDelay, reason);
                continue;
            }
            Tell(name, target, tolerance, byDelay, Joined(name) ?? Lengthen(name, aim - Now(name, byDelay), byDelay));
        }
    }

    private static string Other(IPcbDifferentialPair pair, string net) =>
        string.Equals(pair.PositiveNetName, net, StringComparison.OrdinalIgnoreCase) ? pair.NegativeNetName : pair.PositiveNetName;

    private string? Joined(string net) => !_board.ByNet.Contains(net) ? "The board has no copper on it." : _lengths.Net(net) is { IsJoined: true, Length: var l } && l > Coord.Zero ? null : "It is not fully routed.";

    // The tracks of a net that may be changed, as they are now.
    private List<Piece> PiecesOf(string net)
    {
        if (_pieces.TryGetValue(net, out var known)) return known;
        var shapes = _board.ByNet[net].Where(s => s is { Component: null, Zone: null, Source: IPcbTrack }).ToList();
        return _pieces[net] = shapes.Where(s => s.Lines.Length == 1).Select(s => (Shape: s, Track: (IPcbTrack)s.Source))
            .Where(t => (_options.Layers is null || _options.Layers.Contains(t.Shape.Layer)) && _options.MayChange?.Invoke(t.Track) != false)
            .Select(t => new Piece { Net = net, Shape = t.Shape, A = t.Shape.Lines[0].A, B = t.Shape.Lines[0].B, Width = t.Shape.Radius * 2, Original = t.Track, Root = t.Track }).ToList();
    }

    private const string NoRoom = "There is no room beside its tracks for all it is short of.";

    // How much longer a net may get by its own length rule, in millimetres.
    private double RoomToGrow(string net) =>
        _rules.RuleFor<PcbRuleConstraint.Length>(new(PcbScopeTest.Track, net, 0))?.Constraint is PcbRuleConstraint.Length { Max: var most } && most > Coord.Zero
            ? Math.Max(0, most.ToMm() - Now(net, false) - 0.0001) : double.MaxValue;

    // Lengthens one net by itself. Returns why it is still short; null when it is not.
    private string? Lengthen(string net, double need, bool byDelay)
    {
        var least = byDelay ? 0.003 : 0.0005;
        if (need <= least) return null;
        var partner = _pairOf.TryGetValue(net, out var pair) ? Other(pair, net) : null;
        var runs = PiecesOf(net).Where(p => p.Arc is null && Length(p.A, p.B) > 0 && MayUse(p))
            .Select(p => (Piece: p, Beside: partner is not null && RunsBeside(p, partner))).OrderBy(r => r.Beside).ThenByDescending(r => Length(r.Piece.A, r.Piece.B)).ToList();
        foreach (var (piece, beside) in runs)
        {
            var most = beside ? (_options.SkewAmplitude?.ToRaw() ?? piece.Width * 2) : _options.MaxAmplitude.ToRaw();
            var added = Meander([new Strand(piece, 0, 0, Length(piece.A, piece.B))], piece.A, (piece.B - piece.A) * (1 / Length(piece.A, piece.B)), 0, need, byDelay, most, out var capped);
            need -= added;
            if (need <= least) return null;
            if (capped) return "Its length rule lets it be no longer.";
        }
        return NoRoom;
    }

    // Lengthens a pair where its two tracks run side by side.
    private string? LengthenPair(IPcbDifferentialPair pair, double need, bool byDelay)
    {
        var least = byDelay ? 0.003 : 0.0005;
        if (need <= least) return null;
        var runs = new List<(double Length, Piece P, Piece N)>();
        foreach (var p in PiecesOf(pair.PositiveNetName).Where(p => p.Arc is null && MayUse(p)))
            foreach (var n in PiecesOf(pair.NegativeNetName).Where(n => n.Arc is null && n.Shape.Layer == p.Shape.Layer && MayUse(n)))
                if (Beside(p, n) is { } b) runs.Add((b.To - b.From, p, n));
        foreach (var (_, p, n) in runs.OrderByDescending(r => r.Length))
        {
            if (!PiecesOf(p.Net).Contains(p) || !PiecesOf(n.Net).Contains(n) || Beside(p, n) is not { } b) continue;   // used up by an earlier run
            var u = b.Along;
            var left = new Pt(-u.Y, u.X);
            var h = b.Apart / 2;
            var origin = p.A - left * h;
            double Place(Pt x) => (x.X - origin.X) * u.X + (x.Y - origin.Y) * u.Y;
            Strand Of(Piece piece, double offset) => new(piece, offset, Math.Min(Place(piece.A), Place(piece.B)), Math.Max(Place(piece.A), Place(piece.B)));
            need -= Meander([Of(p, h), Of(n, -h)], origin, u, Math.Abs(h), need, byDelay, _options.MaxAmplitude.ToRaw(), out var capped);
            if (need <= least) return null;
            if (capped) return "The length rule of its nets lets it be no longer.";
        }
        return "There is no room beside the pair for all it is short of.";
    }

    private static double Length(Pt a, Pt b) => NetGraph.Length(a, b);

    // Whether two tracks run side by side as a pair: the way they go, how far the first lies to the left of the second, and from where to where along the first.
    private (Pt Along, double Apart, double From, double To)? Beside(Piece p, Piece n)
    {
        double size = Length(p.A, p.B), other = Length(n.A, n.B);
        if (size < 1 || other < 1) return null;
        var u = (p.B - p.A) * (1 / size);
        var way = (n.B - n.A) * (1 / other);
        if (Math.Abs(u.X * way.Y - u.Y * way.X) > 1e-3) return null;
        double Across(Pt x) => -(x.X - p.A.X) * u.Y + (x.Y - p.A.Y) * u.X;
        double Along(Pt x) => (x.X - p.A.X) * u.X + (x.Y - p.A.Y) * u.Y;
        var apart = -(Across(n.A) + Across(n.B)) / 2;
        var most = (_rules.PairGap(p.Net, p.Shape.Layer)?.Gap.Max.ToRaw() ?? 2 * p.Width) + 0.005 * LayoutBoard.Millimetre;
        if (Math.Abs(apart) - (p.Width + n.Width) / 2 > most) return null;
        double from = Math.Max(0, Math.Min(Along(n.A), Along(n.B))), to = Math.Min(size, Math.Max(Along(n.A), Along(n.B)));
        return to - from > p.Width ? (u, apart, from, to) : null;
    }

    private bool RunsBeside(Piece piece, string partner) =>
        _board.ByNet[partner].Where(s => s.Source is IPcbTrack && s.Layer == piece.Shape.Layer && s.Lines.Length == 1)
            .Any(s => Beside(piece, new Piece { Net = partner, Shape = s, A = s.Lines[0].A, B = s.Lines[0].B, Width = s.Radius * 2 }) is not null);

    // What a bump of a height adds to each strand, with corners cut by no more than `cut`.
    private double Gain(double height, double cut) => 2 * height - 4 * Math.Min(cut, height / 2) * _saved;

    // Puts bumps along a run until it is as much longer as asked, or has room for no more. Returns what each strand gained, in
    // the unit asked for.
    private double Meander(IReadOnlyList<Strand> strands, Pt origin, Pt u, double half, double need, bool byDelay, double most, out bool capped)
    {
        capped = false;
        var first = strands[0].Piece;
        var layer = first.Shape.Layer;
        double width = strands.Max(s => s.Piece.Width);
        var perMm = strands.Average(s => _lengths.DelayOf(s.Piece.Net, layer, s.Piece.Width).PerMm);
        var asked = need / (byDelay ? perMm : 1);
        var room = strands.Min(s => RoomToGrow(s.Piece.Net));
        if (asked > room) (asked, capped) = (room, true);
        asked *= LayoutBoard.Millimetre;

        // Leg to leg, along the centre line. The two tracks of a pair go round a corner on circles or cuts of their own, and the
        // inner one needs some corner left.
        var gap = _options.Gap?.ToRaw() ?? Math.Max(3 * width, half > 0 ? 1.5 * (2 * half + width) : 0);
        var pitch = gap + 2 * half + width;
        var leastCut = half <= 0 ? 0 : half * (_options.Corners == MeanderCorners.Rounded ? 1 : _saved) + width / 2;
        var mostCut = _options.Corners == MeanderCorners.Rounded ? pitch / 2 : (pitch - 2 * (1 - _saved) * half) / 2;
        var cut = Math.Clamp(pitch / 4, leastCut, Math.Max(leastCut, mostCut));
        var leastHeight = 2 * leastCut;
        var leastWorth = Math.Max(leastHeight, width / 2);       // no lower bumps than this are tried for
        double from = strands.Max(s => s.From) + cut + half, to = strands.Min(s => s.To) - cut - half;
        if (to - from < pitch || most < leastWorth || asked < 1) return 0;

        var left = new Pt(-u.Y, u.X);
        Pt At(double along, double across) => origin + u * along + left * across;
        var own = strands.Select(s => s.Piece.Shape).ToHashSet<object>(ReferenceEqualityComparer.Instance);
        var bumps = new List<Bump>();
        // Whether one follows on the one before from the other side of the track: the leg between them goes straight through.
        bool Follows(int i) => i > 0 && i < bumps.Count && bumps[i].Way == -bumps[i - 1].Way && bumps[i].At - bumps[i - 1].At < 1.5 * pitch;
        double Total() => bumps.Select((b, i) => Gain(b.Height, cut) + (Follows(i) ? (Math.Min(cut, b.Height / 2) + Math.Min(cut, bumps[i - 1].Height / 2)) * _saved : 0)).Sum();
        for (var t = from; t + pitch <= to && Total() < asked;)
        {
            var best = default(Bump);
            var follows = bumps.Count > 0 && t - bumps[^1].At < 1.5 * pitch;
            foreach (var way in follows ? [-bumps[^1].Way] : new[] { 1, -1 })
                for (var step = 12; step >= 1; step--)
                {
                    var height = leastWorth + (most - leastWorth) * (step - 1) / 11;
                    if (height <= best.Height * 1.25) break;      // the other side is as good
                    if (!strands.All(s => IsFree(s, t, way, height))) continue;
                    best = new Bump(t, way, height);
                    break;
                }
            if (best.Way == 0) { t = follows ? bumps[^1].At + 2 * pitch : t + pitch / 4; continue; }
            bumps.Add(best);
            t += pitch;
        }
        if (bumps.Count == 0) return 0;

        // Take back what is too much, from the last bump first.
        if (Total() > asked)
        {
            // Where all of them at their lowest are too much still, one can be done without; at worst it stays a little short.
            var all = bumps.ToList();
            for (var without = -1; !Lower() && without < all.Count - 1;)
            {
                do
                {
                    without++;
                    bumps.Clear();
                    bumps.AddRange(all.Where((_, i) => i != without));
                } while (Total() < asked && without < all.Count - 1);
            }
            bumps.RemoveAll(b => b.Height <= 1);
        }
        if (bumps.Count == 0) return 0;
        var made = Total() / LayoutBoard.Millimetre;

        foreach (var s in strands) Replace(s);
        return made * (byDelay ? perMm : 1);

        bool Lower()
        {
            for (var i = bumps.Count - 1; i >= 0 && Total() > asked; i--)
            {
                // One that shares a leg with another has to be there for that.
                var (low, high) = (Follows(i) || Follows(i + 1) ? leastWorth : Math.Max(leastHeight, 1), bumps[i].Height);
                bumps[i] = bumps[i] with { Height = low };
                if (Total() > asked) continue;
                for (var k = 0; k < 40; k++)
                {
                    var middle = (low + high) / 2;
                    bumps[i] = bumps[i] with { Height = middle };
                    if (Total() > asked) high = middle; else low = middle;
                }
                bumps[i] = bumps[i] with { Height = low };
            }
            return Total() <= asked + 1;
        }

        // The corners of a bump as a strand goes round it: farther out on the outside of a turn.
        (double Along, double Across)[] Corners(Strand s, double t, int way, double height)
        {
            var o = s.Offset;
            return [(t - way * o, o), (t - way * o, way * height + o), (t + pitch + way * o, way * height + o), (t + pitch + way * o, o)];
        }

        bool IsFree(Strand s, double t, int way, double height)
        {
            var c = Corners(s, t, way, height).Select(p => At(p.Along, p.Across)).ToArray();
            // The corners where it leaves the track and comes back to it are cut on the outside.
            var size = Math.Min(cut, height / 2) + Math.Abs(s.Offset);
            var up = left * (way * size);
            var shape = new CopperShape
            {
                Source = own, Kind = PcbScopeTest.Track, Layer = layer, Net = s.Piece.Net, Radius = s.Piece.Width / 2,
                Lines = [(c[0], c[1]), (c[1], c[2]), (c[2], c[3]), (c[0] - u * size, c[0] + up), (c[3] + up, c[3] + u * size)],
            }.Measure();
            if (_parts.Any(p => shape.MaxX > p.MinX && shape.MinX < p.MaxX && shape.MaxY > p.MinY && shape.MinY < p.MaxY)) return false;
            if (_supplies[layer].Any(a => shape.Lines.Any(l => Enumerable.Range(0, 5).Any(k => a.Contains(Pt.Lerp(l.Item1, l.Item2, k / 4.0)))))) return false;
            var under = new CopperShape { Source = own, Kind = PcbScopeTest.Track, Layer = layer, Net = s.Piece.Net, Lines = [(c[0], c[3])], Radius = s.Piece.Width / 2 }.Measure();
            foreach (var o in _board.Index.Near(shape, Math.Max(gap, _rules.LargestClearance)).ToList())
            {
                if (own.Contains(o)) continue;
                if (o.Zone is not null || o.Kind == PcbScopeTest.Zone)
                {
                    // Poured copper makes way, but one that joins the track to something is its connection.
                    if (string.Equals(o.Net, s.Piece.Net, StringComparison.OrdinalIgnoreCase) && CopperShape.Gap(under, o, 1).Gap <= 0) return false;
                    continue;
                }
                var same = !o.IsBareHole && string.Equals(o.Net, s.Piece.Net, StringComparison.OrdinalIgnoreCase);
                var required = same ? gap : _rules.Clearance(shape, o);
                // The other of a pair may be no nearer than the pair is to be.
                if (o.Net is { } next && _pairOf.TryGetValue(s.Piece.Net, out var pair) && string.Equals(next, Other(pair, s.Piece.Net), StringComparison.OrdinalIgnoreCase))
                    required = Math.Max(required, _rules.PairGap(s.Piece.Net, layer)?.Gap.Min.ToRaw() ?? 0);
                if (CopperShape.Gap(shape, o, required).Gap + o.Slack + 2 < required) return false;
                if (same && CopperShape.Gap(under, o, 1).Gap <= 0) return false;      // something joins the track here
            }
            return _board.HasRoomFor(shape);
        }

        void Replace(Strand s)
        {
            var piece = s.Piece;
            var list = PiecesOf(piece.Net);
            list.Remove(piece);
            _board.Index.Remove(piece.Shape);
            if (piece.Original is { } track) _taken.Add(track);
            var here = At(s.From, s.Offset);
            for (var n = 0; n < bumps.Count; n++)
            {
                var b = bumps[n];
                var c = Corners(s, b.At, b.Way, b.Height);
                var size = Math.Min(cut, b.Height / 2);
                // It turns towards the bump, back along the track, down and back again.
                foreach (var (corner, i) in c.Select((p, i) => (p, i)))
                {
                    if (i == 0 && Follows(n) || i == 3 && Follows(n + 1)) continue;
                    var turn = i is 0 or 3 ? b.Way : -b.Way;      // 1 to the left
                    Pt into = i switch { 1 => left * b.Way, 3 => left * -b.Way, _ => u }, on = i switch { 0 => left * b.Way, 2 => left * -b.Way, _ => u };
                    var at = At(corner.Along, corner.Across);
                    var size1 = size - turn * s.Offset * (_options.Corners == MeanderCorners.Rounded ? 1 : _saved);
                    Pt start = at - into * size1, end = at + on * size1;
                    Straight(here, start);
                    if (_options.Corners == MeanderCorners.Rounded) Round(start, end, into, turn, size1);
                    else Straight(start, end);
                    here = end;
                }
            }
            Straight(here, At(s.To, s.Offset));
            var length = made;
            var (was, delay) = _added.GetValueOrDefault(piece.Net);
            var slower = length * _lengths.DelayOf(piece.Net, layer, piece.Width).PerMm;
            _added[piece.Net] = (was + length, delay + slower);
            if (piece.Root is { } root)
            {
                var (had, late) = _addedOn.GetValueOrDefault(root);
                _addedOn[root] = (had + length, late + slower);
            }

            void Straight(Pt a, Pt b)
            {
                if (Length(a, b) < 1) return;
                Add(new Piece { Net = piece.Net, A = a, B = b, Width = piece.Width, Shape = ShapeOf([(a, b)]) });
            }

            void Round(Pt a, Pt b, Pt into, int turn, double radius)
            {
                var centre = a + new Pt(-into.Y, into.X) * (radius * turn);
                static double Angle(Pt d) => (Math.Atan2(d.Y, d.X) * 180 / Math.PI + 360) % 360;
                double start = Angle((turn > 0 ? a : b) - centre), end = Angle((turn > 0 ? b : a) - centre);
                var lines = Enumerable.Range(0, 6).Select(i => (centre + ((turn > 0 ? a : b) - centre).Rotate(i * 15), centre + ((turn > 0 ? a : b) - centre).Rotate((i + 1) * 15))).ToArray();
                Add(new Piece
                {
                    Net = piece.Net, A = a, B = b, Width = piece.Width, Shape = ShapeOf(lines),
                    Arc = new RoutedArc(piece.Net, layer, centre.ToCoordPoint(), Whole(radius), start, end, Whole(piece.Width)),
                });
            }

            CopperShape ShapeOf((Pt, Pt)[] lines) => new CopperShape { Source = new object(), Kind = lines.Length > 1 ? PcbScopeTest.Arc : PcbScopeTest.Track, Layer = layer, Net = piece.Net, Lines = lines, Radius = piece.Width / 2 }.Measure();

            void Add(Piece p)
            {
                p.Root = piece.Root;
                list.Add(p);
                _board.Index.Add(p.Shape);
            }
        }
    }
}
