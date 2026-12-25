using System.Globalization;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>Whether a board is better than it was.</summary>
public enum Verdict
{
    /// <summary>There is as much wrong as before.</summary>
    Same,

    /// <summary>There is less of something wrong, and more of nothing.</summary>
    Better,

    /// <summary>There is more of something wrong, and less of nothing.</summary>
    Worse,

    /// <summary>There is less of one thing wrong and more of another.</summary>
    Mixed,
}

/// <summary>A net whose tracks, arcs or vias are not as they were.</summary>
/// <param name="Before">The net before.</param>
/// <param name="After">The net now.</param>
/// <param name="Added">How many tracks, arcs and vias are new, a changed one among them.</param>
/// <param name="Removed">How many are gone, a changed one among them.</param>
public sealed record NetChange(NetState Before, NetState After, int Added, int Removed)
{
    /// <summary>The matched length rules it is under, each with how far the net is short of the longest, before and now.</summary>
    public IReadOnlyList<MatchChange> Matches { get; init; } = [];
}

/// <summary>How far a net or pair is short of the longest it is to match.</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Member">The net or pair.</param>
/// <param name="ShortBefore">Before, in millimetres or picoseconds; null when it was not joined.</param>
/// <param name="ShortAfter">Now; null when it is not joined.</param>
/// <param name="Limit">What the rule allows.</param>
/// <param name="IsDelay">Whether these are picoseconds.</param>
public sealed record MatchChange(string Rule, string Member, double? ShortBefore, double? ShortAfter, double Limit, bool IsDelay);

/// <summary>What has changed on a board between two reports, for better or worse.</summary>
public sealed class BoardComparison
{
    private static readonly CultureInfo Plain = CultureInfo.InvariantCulture;

    private BoardComparison(BoardReport before, BoardReport after) => (Before, After) = (before, after);

    /// <summary>The board before.</summary>
    public BoardReport Before { get; }

    /// <summary>The board now.</summary>
    public BoardReport After { get; }

    /// <summary>The problems it did not have before.</summary>
    public IReadOnlyList<BoardProblem> New { get; private init; } = [];

    /// <summary>The problems it no longer has.</summary>
    public IReadOnlyList<BoardProblem> Gone { get; private init; } = [];

    /// <summary>The nets with other tracks, arcs or vias than before. All others have exactly the same.</summary>
    public IReadOnlyList<NetChange> Nets { get; private init; } = [];

    /// <summary>
    /// The new vias, and those changed, that solder mask covers otherwise than most of the vias there were: most often one more thing to
    /// put right, as <see cref="Verdict"/> does not heed it.
    /// </summary>
    public IReadOnlyList<ViaCover> OtherwiseCovered { get; private init; } = [];

    /// <summary>The parts that have moved, by designator, and those that are new or gone.</summary>
    public IReadOnlyList<(string Part, PartPose? Before, PartPose? After)> Parts { get; private init; } = [];

    /// <summary>The zones with more or less copper than before, in square millimetres.</summary>
    public IReadOnlyList<(string Zone, double Before, double After)> Zones { get; private init; } = [];

    /// <summary>The design rules that have changed, in words; null where there was, or is, none.</summary>
    public IReadOnlyList<(string Rule, string? Before, string? After)> Rules { get; private init; } = [];

    /// <summary>Whether the board is better, by how many problems of each kind it has.</summary>
    public Verdict Verdict
    {
        get
        {
            var by = Enum.GetValues<ProblemKind>().Select(k => After.Count(k) - Before.Count(k)).ToList();
            return (by.Any(n => n < 0), by.Any(n => n > 0)) switch { (true, true) => Verdict.Mixed, (true, false) => Verdict.Better, (false, true) => Verdict.Worse, _ => Verdict.Same };
        }
    }

    /// <summary>Holds two reports of a board against each other.</summary>
    /// <param name="before">The earlier one.</param>
    /// <param name="after">The later one.</param>
    /// <returns>What differs.</returns>
    public static BoardComparison Between(BoardReport before, BoardReport after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        // Of several problems with one subject, those nearest each other are the same one.
        var (added, gone) = (new List<BoardProblem>(), new List<BoardProblem>());
        var then = before.Problems.ToLookup(p => (p.Kind, p.Subject));
        var now = after.Problems.ToLookup(p => (p.Kind, p.Subject));
        foreach (var key in then.Select(g => g.Key).Union(now.Select(g => g.Key)))
        {
            var (old, left) = (then[key].ToList(), now[key].ToList());
            foreach (var (p, q) in old.SelectMany(p => left.Select(q => (p, q))).OrderBy(x => Apart(x.p.At, x.q.At)).ToList())
                if (old.Contains(p, ReferenceEqualityComparer.Instance) && left.Contains(q, ReferenceEqualityComparer.Instance))
                {
                    old.RemoveAt(old.FindIndex(x => ReferenceEquals(x, p)));
                    left.RemoveAt(left.FindIndex(x => ReferenceEquals(x, q)));
                }
            gone.AddRange(old);
            added.AddRange(left);
        }

        var nets = new List<NetChange>();
        foreach (var name in before.Nets.Keys.Union(after.Nets.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var one = before.Nets.GetValueOrDefault(name) ?? new NetState(name, Coord.Zero, 0, 0, []);
            var two = after.Nets.GetValueOrDefault(name) ?? new NetState(name, Coord.Zero, 0, 0, []);
            var count = new Dictionary<string, int>();
            foreach (var c in one.Copper) count[c] = count.GetValueOrDefault(c) - 1;
            foreach (var c in two.Copper) count[c] = count.GetValueOrDefault(c) + 1;
            var (more, less) = (count.Values.Where(v => v > 0).Sum(), -count.Values.Where(v => v < 0).Sum());
            if (more + less == 0) continue;
            nets.Add(new NetChange(one, two, more, less) { Matches = Matches(name) });
        }
        IReadOnlyList<MatchChange> Matches(string net)
        {
            var list = new List<MatchChange>();
            foreach (var key in before.Matched.Concat(after.Matched).Where(g => g.Members.ContainsKey(net)).Select(Key).Distinct())
            {
                var (a, b) = (before.Matched.FirstOrDefault(g => Key(g) == key && g.Members.ContainsKey(net)), after.Matched.FirstOrDefault(g => Key(g) == key && g.Members.ContainsKey(net)));
                list.Add(new MatchChange(key.Rule, net, a is null ? null : a.Members.Values.Max() - a.Members[net], b is null ? null : b.Members.Values.Max() - b.Members[net], (b ?? a)!.Limit, key.IsDelay));
            }
            return list;
            // The two nets of a pair make a group of their own under the same rule.
            static (string Rule, bool IsDelay, string First) Key(MatchedGroup g) => (g.Rule, g.IsDelay, g.Members.Count == 2 ? string.Join('/', g.Members.Keys) : "");
        }

        var there = before.Vias.ToHashSet();
        var otherwise = UsualCover(before) is var (top, bottom, _) ? after.Vias.Where(v => (v.Top, v.Bottom) != (top, bottom) && !there.Contains(v)).ToList() : [];

        var parts = new List<(string, PartPose?, PartPose?)>();
        foreach (var name in before.Parts.Keys.Union(after.Parts.Keys, StringComparer.OrdinalIgnoreCase))
        {
            PartPose? a = before.Parts.TryGetValue(name, out var p) ? p : null, b = after.Parts.TryGetValue(name, out var q) ? q : null;
            if (a is null || b is null || a.Value.Location != b.Value.Location || a.Value.Side != b.Value.Side || Math.Abs(Math.IEEERemainder(a.Value.Rotation - b.Value.Rotation, 360)) > 0.001) parts.Add((name, a, b));
        }
        // Zones are told by their layers' names too: by those the layers have now.
        var zones = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var (zone, area) in before.Zones)
        {
            var renamed = before.LayerNames.Count != after.LayerNames.Count ? null
                : before.LayerNames.Zip(after.LayerNames).Where(l => l.First != l.Second && zone.EndsWith($" on {l.First}", StringComparison.Ordinal)).Select(l => zone[..^l.First.Length] + l.Second).FirstOrDefault();
            zones[renamed ?? zone] = zones.GetValueOrDefault(renamed ?? zone) + area;
        }
        return new BoardComparison(before, after)
        {
            New = added.OrderBy(p => p.Kind).ToList(), Gone = gone.OrderBy(p => p.Kind).ToList(),
            Nets = nets.OrderBy(n => n.After.Net, StringComparer.OrdinalIgnoreCase).ToList(), OtherwiseCovered = otherwise,
            Parts = parts.OrderBy(p => p.Item1, StringComparer.OrdinalIgnoreCase).ToList(),
            Zones = zones.Keys.Union(after.Zones.Keys, StringComparer.OrdinalIgnoreCase).Select(z => (z, zones.GetValueOrDefault(z), after.Zones.GetValueOrDefault(z)))
                .Where(z => Math.Abs(z.Item2 - z.Item3) > 0.005 || zones.ContainsKey(z.z) != after.Zones.ContainsKey(z.z)).OrderBy(z => z.z, StringComparer.OrdinalIgnoreCase).ToList(),
            Rules = before.Rules.Keys.Union(after.Rules.Keys, StringComparer.OrdinalIgnoreCase).Select(r => (r, before.Rules.GetValueOrDefault(r), after.Rules.GetValueOrDefault(r))).Where(r => r.Item2 != r.Item3).ToList(),
        };

        static double Apart(CoordPoint? a, CoordPoint? b) => a is { } p && b is { } q ? NetGraph.Length(Pt.Of(p), Pt.Of(q)) : a is null && b is null ? 0 : 1e12;
    }

    // How more than half of a board's vias are covered; null when no more than half are alike.
    private static (bool Top, bool Bottom, int Count)? UsualCover(BoardReport report) =>
        report.Vias.GroupBy(v => (v.Top, v.Bottom)).FirstOrDefault(g => 2 * g.Count() > report.Vias.Count) is { } most ? (most.Key.Top, most.Key.Bottom, most.Count()) : null;

    /// <summary>The comparison in words.</summary>
    /// <param name="each">How many of anything to list.</param>
    /// <returns>The text.</returns>
    public string ToText(int each = 12)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine(Verdict switch
        {
            Verdict.Better => "Better: less is wrong than before.", Verdict.Worse => "Worse: more is wrong than before.",
            Verdict.Mixed => "Mixed: some things are better and some worse.", _ => "The same number of problems of each kind as before.",
        });
        text.AppendLine($"Errors {Before.Errors} -> {After.Errors}, warnings {Before.Problems.Count - Before.Errors} -> {After.Problems.Count - After.Errors}");
        foreach (var kind in Enum.GetValues<ProblemKind>().Where(k => Before.Count(k) != After.Count(k))) text.AppendLine($"  {kind} {Before.Count(kind)} -> {After.Count(kind)}");

        void Problems(string title, IReadOnlyList<BoardProblem> list)
        {
            if (list.Count == 0) return;
            text.AppendLine($"{title}:");
            foreach (var p in list.Take(each)) text.AppendLine($"  {p.Kind}: {p.Message}{(p.At is { } at ? " at " + BoardReport.Place(at, After.Origin) : "")}");
            if (list.Count > each) text.AppendLine($"  … and {list.Count - each} more");
        }
        Problems("New", New);
        Problems("Gone", Gone);

        var others = After.Nets.Count - Nets.Count(n => After.Nets.ContainsKey(n.After.Net));
        text.AppendLine(Nets.Count == 0 ? "No net's tracks or vias have changed." : $"Nets with other tracks or vias: {Nets.Count}. The other {others} are exactly as they were.");
        foreach (var n in Nets.Take(each))
        {
            text.AppendLine($"  {(n.After.Net.Length == 0 ? "(no net)" : n.After.Net)}: +{n.Added} -{n.Removed}, {Mm(n.Before.Length)} -> {Mm(n.After.Length)} mm"
                + (n.Before.Delay > 0 || n.After.Delay > 0 ? $", {F(n.Before.Delay)} -> {F(n.After.Delay)} ps" : "") + (n.Before.Vias != n.After.Vias ? $", vias {n.Before.Vias} -> {n.After.Vias}" : ""));
            foreach (var m in n.Matches)
                text.AppendLine($"    {m.Rule}: short of the longest by {(m.ShortBefore is { } a ? F(a) : "?")} -> {(m.ShortAfter is { } b ? F(b) : "? (not joined)")} {(m.IsDelay ? "ps" : "mm")}, limit {F(m.Limit)}");
        }
        if (Nets.Count > each) text.AppendLine($"  … and {Nets.Count - each} more: {string.Join(", ", Nets.Skip(each).Take(60).Select(n => n.After.Net))}{(Nets.Count > each + 60 ? ", …" : "")}");

        if (UsualCover(Before) is var (top, bottom, alike))
            foreach (var g in OtherwiseCovered.GroupBy(v => v.InWords))
                text.AppendLine($"Warning: {g.Count()} new or changed {(g.Count() == 1 ? "via is" : "vias are")} {g.Key}, and {alike} of the {Before.Vias.Count} vias before were {new ViaCover(null, default, top, bottom).InWords}:"
                    + $" {string.Join("; ", g.Take(3).Select(v => $"{v.Net ?? "no net"} at {BoardReport.Place(v.At, After.Origin)}"))}{(g.Count() > 3 ? "; …" : "")}");

        if (Parts.Count > 0) text.AppendLine($"Parts moved: {Parts.Count}");
        foreach (var (part, a, b) in Parts.Take(each))
            text.AppendLine($"  {part}: {(a is { } p ? Pose(p) : "new")} -> {(b is { } q ? Pose(q) : "gone")}");
        if (Parts.Count > each) text.AppendLine($"  … and {Parts.Count - each} more");
        if (Zones.Count > 0) text.AppendLine($"Pours with other copper: {Zones.Count}");
        foreach (var (zone, a, b) in Zones.OrderByDescending(z => Math.Abs(z.After - z.Before)).Take(each)) text.AppendLine($"  {zone}: {a.ToString("0.##", Plain)} -> {b.ToString("0.##", Plain)} mm²");
        if (Zones.Count > each) text.AppendLine($"  … and {Zones.Count - each} more");
        foreach (var (rule, a, b) in Rules) text.AppendLine($"Rule {rule}: {a ?? "none"} -> {b ?? "none"}");
        return text.ToString();

        string Pose(PartPose p) => $"{BoardReport.Place(p.Location, After.Origin)} {F(p.Rotation)}° {(p.Side == Eda.Enums.PcbSide.Bottom ? "bottom" : "top")}";
        static string F(double v) => v.ToString("0.##", Plain);
        static string Mm(Coord c) => c.ToMm().ToString("0.###", Plain);
    }
}
