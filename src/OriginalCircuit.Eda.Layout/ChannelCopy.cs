using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>How to repeat a channel's layout.</summary>
public sealed record ChannelCopyOptions
{
    /// <summary>
    /// The part of the first channel that the copies are laid out round: its counterpart in each other channel stays where it
    /// is, and the rest is placed about it. Null for the part with the most pads.
    /// </summary>
    public IPcbComponent? Anchor { get; init; }

    /// <summary>Where the anchor's counterpart is to go in some of the channels, by the channel's name.</summary>
    public IReadOnlyDictionary<string, PartPose>? AnchorAt { get; init; }

    /// <summary>Whether to move the parts. When not, only what joins them is copied, which fits only parts that stand alike already.</summary>
    public bool MoveParts { get; init; } = true;

    /// <summary>Whether to copy tracks, arcs and vias.</summary>
    public bool CopyRouting { get; init; } = true;

    /// <summary>Whether to copy the zones that lie within the channel.</summary>
    public bool CopyZones { get; init; } = true;
}

/// <summary>A part to move.</summary>
/// <param name="Part">The part.</param>
/// <param name="From">Where it is.</param>
/// <param name="To">Where it is to go.</param>
public sealed record PartMove(IPcbComponent Part, PartPose From, PartPose To)
{
    /// <summary>How far that is.</summary>
    public Coord Distance => Coord.FromRaw((int)Math.Round(NetGraph.Length(Pt.Of(From.Location), Pt.Of(To.Location))));
}

/// <summary>A zone to add.</summary>
/// <param name="Name">Its name; null for none.</param>
/// <param name="NetName">Its net; null for none.</param>
/// <param name="Layer">Its layer's id.</param>
/// <param name="Outline">Its edge.</param>
/// <param name="PourOrder">When it is poured.</param>
/// <param name="Like">The zone it is a copy of.</param>
public sealed record CopiedZone(string? Name, string? NetName, int Layer, IReadOnlyList<PcbOutlineEdge> Outline, int PourOrder, IPcbZone Like);

/// <summary>What copying does to one channel. What is there already and right is in none of the lists.</summary>
public sealed class ChannelCopyTarget
{
    /// <summary>The channel.</summary>
    public required BoardChannel Channel { get; init; }

    /// <summary>The parts that do not stand as in the first channel, the farthest out first.</summary>
    public IReadOnlyList<PartMove> Moves { get; internal set; } = [];

    /// <summary>The tracks to add.</summary>
    public IReadOnlyList<RoutedTrack> Tracks { get; internal set; } = [];

    /// <summary>The arcs to add.</summary>
    public IReadOnlyList<RoutedArc> Arcs { get; internal set; } = [];

    /// <summary>The vias to add, each with the one it is a copy of.</summary>
    public IReadOnlyList<(RoutedVia Via, IPcbVia Like)> Vias { get; internal set; } = [];

    /// <summary>The zones to add. They are to be poured afterwards.</summary>
    public IReadOnlyList<CopiedZone> Zones { get; internal set; } = [];

    /// <summary>The channel's own tracks, arcs, vias and zones that the copies take the place of.</summary>
    public IReadOnlyList<object> Remove { get; internal set; } = [];

    /// <summary>How many of its tracks, arcs, vias and zones are right already and stay.</summary>
    public int Kept { get; internal set; }

    /// <summary>What does not correspond between the two channels, in words: parts only one has, footprints or nets that differ.</summary>
    public IReadOnlyList<string> Differences { get; internal set; } = [];

    /// <summary>The nets that lead out of the channel, or that could not be copied: for the router, once the channels are in place.</summary>
    public IReadOnlyList<string> NetsToRoute { get; internal set; } = [];

    /// <summary>What the moved parts and new copper would be too near, or otherwise break, at their new places.</summary>
    public IReadOnlyList<PlacementFinding> Findings { get; internal set; } = [];

    /// <summary>Whether the channel is laid out like the first already.</summary>
    public bool IsAlike => Moves.Count + Tracks.Count + Arcs.Count + Vias.Count + Zones.Count + Remove.Count == 0;
}

/// <summary>
/// Repeats the layout of one channel on others of the same circuit: where its parts stand, what joins them, and the zones
/// among them. Nets that all channels share stay shared. Nothing is on the board until <see cref="Apply"/>.
/// </summary>
public sealed class ChannelCopy
{
    private const double Alike = 0.001 * LayoutBoard.Millimetre;   // two places nearer than this are one

    private readonly IPcbDocument _board;
    private readonly bool _moveParts;

    private ChannelCopy(IPcbDocument board, bool moveParts) => (_board, _moveParts) = (board, moveParts);

    /// <summary>The channel that is copied.</summary>
    public required BoardChannel Source { get; init; }

    /// <summary>The part of it the copies are laid out round.</summary>
    public required IPcbComponent Anchor { get; init; }

    /// <summary>What is done to each of the other channels.</summary>
    public required IReadOnlyList<ChannelCopyTarget> Targets { get; init; }

    /// <summary>Works out what to do. All the channels are taken to change at once.</summary>
    /// <param name="board">The board.</param>
    /// <param name="source">The channel that is laid out.</param>
    /// <param name="targets">The channels to lay out like it.</param>
    /// <param name="options">How; null for the defaults.</param>
    /// <returns>The plan. It changes nothing by itself.</returns>
    /// <exception cref="ArgumentException">A channel shares parts with another, or has none that corresponds to the anchor on the same side of the board.</exception>
    public static ChannelCopy Plan(IPcbDocument board, BoardChannel source, IReadOnlyList<BoardChannel> targets, ChannelCopyOptions? options = null)
    {
        options ??= new ChannelCopyOptions();
        var taken = new HashSet<IPcbComponent>(ReferenceEqualityComparer.Instance);
        foreach (var channel in targets.Prepend(source))
            foreach (var part in channel.Parts.Values)
                if (!taken.Add(part)) throw new ArgumentException($"{part.Designator} is in more than one of the channels.", nameof(targets));

        var pairs = targets.Select(t => Match(source, t)).ToList();
        var anchor = options.Anchor ?? source.Parts.Values.Where(p => pairs.All(m => m.ContainsKey(p))).OrderByDescending(p => p.Pads.Count).ThenBy(p => p.Designator, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
            ?? throw new ArgumentException("No part of the channel has a counterpart in all the others.", nameof(targets));
        if (!source.Parts.Values.Contains(anchor, ReferenceEqualityComparer.Instance)) throw new ArgumentException($"{anchor.Designator} is not in {source.Name}.", nameof(options));

        var now = new BoardPlacement(board);
        var layout = now.Board;
        var copper = options.CopyRouting ? now.BlockCopper(source.Parts.Values.ToList()) : [];
        var zones = options.CopyZones ? LocalZones(board, now, source) : [];

        var all = copper.Count == 0 ? [] : board.Tracks.Cast<object>().Concat(board.Arcs).Concat(board.Vias).ToList();
        var results = new List<ChannelCopyTarget>();
        var shapes = new List<(ChannelCopyTarget Target, CopperShape Shape)>();
        var holes = new List<PcbHole>();
        for (var i = 0; i < targets.Count; i++)
        {
            var (channel, match) = (targets[i], pairs[i]);
            if (!match.TryGetValue(anchor, out var there)) throw new ArgumentException($"{channel.Name} has no counterpart of {anchor.Designator}.", nameof(targets));
            var (from, to) = (now.PoseOf(anchor), options.AnchorAt?.TryGetValue(channel.Name, out var asked) == true ? asked : now.PoseOf(there));
            if (from.Side != to.Side) throw new ArgumentException($"{there.Designator} is on the other side of the board than {anchor.Designator}: a channel is not turned over.", nameof(targets));
            var move = BoardPlacement.Between(from, to);
            CoordPoint At(CoordPoint p) => move.Of(Pt.Of(p)).ToCoordPoint();

            var differences = new List<string>();
            foreach (var p in source.Parts.Values.Where(p => !match.ContainsKey(p))) differences.Add($"{channel.Name} has no counterpart of {p.Designator}");
            var used = match.Values.ToHashSet<IPcbComponent>(ReferenceEqualityComparer.Instance);
            foreach (var p in channel.Parts.Values.Where(p => !used.Contains(p))) differences.Add($"{source.Name} has no counterpart of {p.Designator}");
            foreach (var (mine, other) in match) if (!SameLand(mine, other)) differences.Add($"{mine.Designator} and {other.Designator} have different footprints ({mine.Name}, {other.Name})");
            var nets = NetsBetween(match, differences);

            // The parts.
            var moves = new List<PartMove>();
            foreach (var (mine, other) in match)
            {
                var (own, at) = (now.PoseOf(mine), now.PoseOf(other));
                var pose = new PartPose(At(own.Location), Turn(own.Rotation + move.Degrees), own.Side);
                if (at.Side != pose.Side || NetGraph.Length(Pt.Of(at.Location), Pt.Of(pose.Location)) > Alike || Math.Abs(Math.IEEERemainder(at.Rotation - pose.Rotation, 360)) > 0.001) moves.Add(new PartMove(other, at, pose));
            }

            // What the channel has now, for what is right already to stay.
            var old = options.CopyRouting ? now.BlockCopper(channel.Parts.Values.ToList()).Select(s => s.Source).Distinct(ReferenceEqualityComparer.Instance).Select(o => o!).ToList() : [];
            var oldZones = options.CopyZones ? LocalZones(board, now, channel) : [];
            var kept = 0;
            bool Keep(Func<object, bool> same)
            {
                // One that is joined to something outside the channel is not the channel's own, and right all the same.
                var k = old.FindIndex(o => same(o));
                if (k < 0 && !all.Any(same)) return false;
                if (k >= 0) old.RemoveAt(k);
                kept++;
                return true;
            }
            static bool Near(CoordPoint a, CoordPoint b) => NetGraph.Length(Pt.Of(a), Pt.Of(b)) <= Alike;
            static bool Size(Coord a, Coord b) => Math.Abs(a.ToRaw() - b.ToRaw()) <= 2;
            static bool Same(string? a, string? b) => string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

            var target = new ChannelCopyTarget { Channel = channel };
            var (tracks, arcs, vias) = (new List<RoutedTrack>(), new List<RoutedArc>(), new List<(RoutedVia, IPcbVia)>());
            var lost = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in copper.GroupBy(s => s.Source, ReferenceEqualityComparer.Instance))
            {
                var net = group.First().Net;
                string? here = null;
                if (net is not null && !nets.TryGetValue(net, out here)) here = net;   // on no pad of the channel: the net of stitching vias, which is shared
                else if (net is not null && here is null) { lost.Add(net); continue; }
                object made;
                switch (group.Key)
                {
                    case IPcbTrack t:
                        var track = new RoutedTrack(here ?? "", t.Layer, At(t.Start), At(t.End), t.Width);
                        if (Keep(o => o is IPcbTrack x && x.Layer == t.Layer && Size(x.Width, t.Width) && Same(x.NetName, here) && (Near(x.Start, track.Start) && Near(x.End, track.End) || Near(x.Start, track.End) && Near(x.End, track.Start)))) continue;
                        tracks.Add(track);
                        made = track;
                        break;
                    case IPcbArc a:
                        var arc = new RoutedArc(here ?? "", a.Layer, At(a.Center), a.Radius, Turn(a.StartAngle + move.Degrees), Turn(a.EndAngle + move.Degrees), a.Width);
                        if (Keep(o => o is IPcbArc x && x.Layer == a.Layer && Size(x.Width, a.Width) && Size(x.Radius, a.Radius) && Same(x.NetName, here) && Near(x.Center, arc.Center)
                            && Math.Abs(Math.IEEERemainder(x.StartAngle - arc.StartAngle, 360)) < 0.05 && Math.Abs(Math.IEEERemainder(x.EndAngle - arc.EndAngle, 360)) < 0.05)) continue;
                        arcs.Add(arc);
                        made = arc;
                        break;
                    case IPcbVia v:
                        var via = new RoutedVia(here ?? "", At(v.Location), v.Diameter, v.HoleSize, v.StartLayer, v.EndLayer);
                        if (Keep(o => o is IPcbVia x && x.StartLayer == v.StartLayer && x.EndLayer == v.EndLayer && Size(x.Diameter, v.Diameter) && Size(x.HoleSize, v.HoleSize) && Same(x.NetName, here) && Near(x.Location, via.Location))) continue;
                        vias.Add((via, v));
                        made = via;
                        holes.Add(new PcbHole(via, via.Location, via.Location, via.HoleSize, true, group.Select(s => s.Layer).Distinct().ToList(), here));
                        break;
                    default: continue;
                }
                foreach (var s in group)
                    shapes.Add((target, new CopperShape { Source = made, Kind = s.Kind, Layer = s.Layer, Net = here, Radius = s.Radius, Slack = s.Slack, Lines = s.Lines.Select(l => (move.Of(l.A), move.Of(l.B))).ToArray() }.Measure()));
            }

            var newZones = new List<CopiedZone>();
            foreach (var z in zones)
            {
                string? here = null;
                if (z.NetName is { } net && !nets.TryGetValue(net, out here)) here = net;
                else if (z.NetName is not null && here is null) { lost.Add(z.NetName); continue; }
                var outline = z.Outline.Select(e => e with { Start = At(e.Start), Center = e.Center is { } c ? At(c) : null }).ToList();
                foreach (var layer in z.Layers)
                {
                    bool Counterpart(IPcbZone o) => o.Layers.Contains(layer) && Same(o.NetName, here);
                    var twin = oldZones.FirstOrDefault(o => Counterpart(o) && o.Outline.Count == outline.Count && o.Outline.Zip(outline).All(p => Near(p.First.Start, p.Second.Start) && p.First.Clockwise == p.Second.Clockwise
                        && (p.First.Center is null) == (p.Second.Center is null) && (p.First.Center is not { } c || Near(c, p.Second.Center!.Value))));
                    if (twin is not null)
                    {
                        oldZones.Remove(twin);
                        kept++;
                        continue;
                    }
                    // One in its place gives its name and turn; else both are made from those of the zone copied.
                    var instead = oldZones.FirstOrDefault(Counterpart);
                    if (instead is not null)
                    {
                        oldZones.Remove(instead);
                        if (ServesOthers(board, instead, channel))
                        {
                            differences.Add($"{instead.Name ?? "a zone"} ({instead.NetName ?? "no net"}) stays beside its copy, as it joins other parts too");
                            instead = null;
                        }
                        else old.Add(instead);
                    }
                    var name = instead?.Name ?? (z.Name is null ? null : z.Name.Contains(source.Name, StringComparison.OrdinalIgnoreCase) ? z.Name.Replace(source.Name, channel.Name, StringComparison.OrdinalIgnoreCase) : $"{z.Name}_{channel.Name}");
                    newZones.Add(new CopiedZone(name, here, layer, outline, instead?.PourOrder ?? z.PourOrder, z));
                }
            }
            foreach (var z in oldZones) differences.Add($"{z.Name ?? "a zone"} ({z.NetName ?? "no net"}) has no counterpart in {source.Name} and stays");

            foreach (var net in lost) differences.Add($"the copper of {net} is left out: its pads are on no one net in {channel.Name}");
            (target.Tracks, target.Arcs, target.Vias, target.Zones, target.Remove, target.Kept) = (tracks, arcs, vias, newZones, old, kept);
            target.Moves = moves.OrderByDescending(m => m.Distance).ThenBy(m => m.Part.Designator, StringComparer.OrdinalIgnoreCase).ToList();
            target.Differences = differences;
            target.NetsToRoute = Leading(layout, now, source, copper).Where(n => !lost.Contains(n)).Select(n => nets.GetValueOrDefault(n)).Concat(lost.SelectMany(n => MatchesOf(match, n))).OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            results.Add(target);
        }

        // Everything as it would be, to see what is in the way.
        var gone = results.SelectMany(r => r.Remove).ToHashSet<object>(ReferenceEqualityComparer.Instance);
        var then = new BoardPlacement(board, gone.Contains);
        then.Pretend(options.MoveParts ? results.SelectMany(r => r.Moves).Select(m => (m.Part, m.To)) : [], shapes.Select(s => s.Shape), holes);
        foreach (var target in results)
        {
            var own = pairs[results.IndexOf(target)].Values.ToHashSet<IPcbComponent>(ReferenceEqualityComparer.Instance);
            var laid = shapes.Where(s => ReferenceEquals(s.Target, target)).Select(s => s.Shape).ToList();
            var mine = laid.Select(s => s.Source).ToHashSet<object>(ReferenceEqualityComparer.Instance);
            var findings = new List<PlacementFinding>();
            // A connector that reaches over the edge, or a part that is too high, does so in the first channel too.
            var twin = pairs[results.IndexOf(target)].ToDictionary(p => p.Value, p => p.Key, (IEqualityComparer<IPcbComponent>)ReferenceEqualityComparer.Instance);
            if (options.MoveParts)
                foreach (var m in target.Moves)
                    foreach (var f in then.Examine(m.Part, own.Contains, mine.Contains))
                        if (f.Kind is not (PlacementFindingKind.OverEdge or PlacementFindingKind.Height) || !now.Examine(twin[m.Part], _ => true, _ => true).Any(g => g.Kind == f.Kind)) findings.Add(f);
            var told = new HashSet<(object, object?)>();
            foreach (var s in laid) findings.AddRange(then.Examine(s, mine.Contains).Where(f => told.Add((s.Source, f.Other))));
            target.Findings = findings;
        }
        return new ChannelCopy(board, options.MoveParts) { Source = source, Anchor = anchor, Targets = results };
    }

    /// <summary>Lays the channels out on the board. Pour the zones afterwards, then route <see cref="ChannelCopyTarget.NetsToRoute"/>.</summary>
    public void Apply()
    {
        // The new vias and zones take their settings from the old ones, so those that go are taken off last.
        foreach (var target in Targets)
        {
            if (_moveParts) foreach (var m in target.Moves) BoardPlacement.Put(m.Part, m.From, m.To);
            foreach (var t in target.Tracks) _board.CreateTrack(t.Start, t.End, t.Width, t.Layer, Net(t.NetName));
            foreach (var a in target.Arcs) _board.CreateArc(a.Center, a.Radius, a.StartAngle, a.EndAngle, a.Width, a.Layer, Net(a.NetName));
            foreach (var (v, like) in target.Vias) _board.CreateVia(v.Location, v.Diameter, v.HoleSize, v.StartLayer, v.EndLayer, Net(v.NetName), like);
            foreach (var z in target.Zones) _board.CreateZone(z.Outline, z.Layer, z.NetName, z.Name, z.PourOrder, z.Like);
        }
        foreach (var target in Targets)
        {
            RoutingRepair.Take(_board, target.Remove);
            foreach (var z in target.Remove.OfType<IPcbZone>()) _board.RemoveZone(z);
        }
        static string? Net(string name) => name.Length == 0 ? null : name;
    }

    private static double Turn(double d) => (d % 360 + 360) % 360;

    // Which part of another channel does what each part of the first does: by place in the circuit, and where that differs, as
    // a part drawn in several pieces may, by designator.
    private static Dictionary<IPcbComponent, IPcbComponent> Match(BoardChannel source, BoardChannel target)
    {
        var match = new Dictionary<IPcbComponent, IPcbComponent>(ReferenceEqualityComparer.Instance);
        foreach (var (key, part) in source.Parts) if (target.Parts.TryGetValue(key, out var other)) match[part] = other;
        var used = match.Values.ToHashSet<IPcbComponent>(ReferenceEqualityComparer.Instance);
        var left = target.Parts.Values.Where(p => !used.Contains(p) && p.Designator is not null).ToLookup(p => Stem(p.Designator!), StringComparer.OrdinalIgnoreCase);
        foreach (var part in source.Parts.Values.Where(p => !match.ContainsKey(p) && p.Designator is not null).ToList())
            if (left[Stem(part.Designator!)].ToList() is [var only] && string.Equals(only.Name, part.Name, StringComparison.OrdinalIgnoreCase)) match[part] = only;
        return match;
        static string Stem(string designator) => designator.IndexOf('_') is > 0 and var at ? designator[..at] : designator;
    }

    // Whether two parts have their pads in the same places.
    private static bool SameLand(IPcbComponent a, IPcbComponent b)
    {
        static List<(string Name, Pt At)> Land(IPcbComponent c, double turn) => c.Pads.Select(p => (p.Designator ?? "", (Pt.Of(p.Location) - Pt.Of(c.Location)).Rotate(turn))).ToList();
        // Turned over they may differ; what is seen on the board then is told by the clearances.
        if (a.Layer != b.Layer) return a.Pads.Count == b.Pads.Count;
        var (one, two) = (Land(a, -a.Rotation), Land(b, -b.Rotation));
        return one.Count == two.Count && one.All(p => two.Any(q => p.Name == q.Name && NetGraph.Length(p.At, q.At) < 0.02 * LayoutBoard.Millimetre));
    }

    // The net in one channel that does what each net does in the other; null where the pads do not agree on one.
    private static Dictionary<string, string?> NetsBetween(Dictionary<IPcbComponent, IPcbComponent> match, List<string> differences)
    {
        var votes = new Dictionary<string, List<(string? Net, string Pad)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (mine, other) in match)
        {
            var there = other.Pads.ToLookup(p => p.Designator ?? "", StringComparer.OrdinalIgnoreCase);
            foreach (var pads in mine.Pads.Where(p => p.NetName is not null).GroupBy(p => (p.Designator ?? "", Net: p.NetName!)))
                if (there[pads.Key.Item1].Select(p => p.NetName).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is [var net])
                    (votes.TryGetValue(pads.Key.Net, out var list) ? list : votes[pads.Key.Net] = []).Add((net, $"{other.Designator}.{pads.Key.Item1}"));
        }
        var nets = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (net, list) in votes)
        {
            var names = list.Where(v => v.Net is not null).GroupBy(v => v.Net!, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).ToList();
            nets[net] = names.Count == 1 ? names[0].Key : null;
            if (names.Count > 1) differences.Add($"what is {net} is several nets: {string.Join(", ", names.Select(n => $"{n.Key} at {n.First().Pad}"))}");
            else if (names.Count == 1) foreach (var (_, pad) in list.Where(v => v.Net is null)) differences.Add($"{pad} is on no net, not on {names[0].Key}");
        }
        return nets;
    }

    private static IEnumerable<string?> MatchesOf(Dictionary<IPcbComponent, IPcbComponent> match, string net) =>
        match.Where(m => m.Key.Pads.Any(p => string.Equals(p.NetName, net, StringComparison.OrdinalIgnoreCase)))
            .SelectMany(m => m.Key.Pads.Where(p => string.Equals(p.NetName, net, StringComparison.OrdinalIgnoreCase)).SelectMany(p => m.Value.Pads.Where(q => q.Designator == p.Designator)).Select(q => q.NetName));

    // The nets of a channel's pads with tracks that go on to other parts: those are not the channel's own.
    private static List<string> Leading(LayoutBoard layout, BoardPlacement placement, BoardChannel channel, List<CopperShape> own)
    {
        var mine = own.Select(s => s.Source).ToHashSet<object>(ReferenceEqualityComparer.Instance);
        var parts = channel.Parts.Values.ToHashSet<IPcbComponent>(ReferenceEqualityComparer.Instance);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pad in layout.Shapes.Where(s => s.Net is not null && s.Component is { } c && parts.Contains(c)))
            if (!result.Contains(pad.Net!) && layout.Index.Near(pad, 1).ToList().Any(o => o.Component is null && o.Zone is null && !o.IsBareHole && o.Source is IPcbTrack or IPcbArc or IPcbVia && !mine.Contains(o.Source)
                && string.Equals(o.Net, pad.Net, StringComparison.OrdinalIgnoreCase) && CopperShape.Gap(pad, o, pad.Slack + o.Slack + 1).Gap <= pad.Slack + o.Slack + 1))
                result.Add(pad.Net!);
        return result.ToList();
    }

    // The zones that are a channel's: of a net no other part is on, or on its ground.
    private static List<IPcbZone> LocalZones(IPcbDocument board, BoardPlacement placement, BoardChannel channel)
    {
        if (board.Zones.Count == 0 || placement.GroundOf(channel.Parts.Values.ToList()) is not { } ground) return [];
        var parts = channel.Parts.Values.ToHashSet<IPcbComponent>(ReferenceEqualityComparer.Instance);
        var inside = parts.SelectMany(p => p.Pads).ToHashSet<IPcbPad>(ReferenceEqualityComparer.Instance);
        var shared = board.Pads.Where(p => p.NetName is not null && !inside.Contains(p)).Select(p => p.NetName!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var own = inside.Select(p => p.NetName).OfType<string>().Where(n => !shared.Contains(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        double room = LayoutBoard.Millimetre, x0 = ground.Outer.Min(p => p.X) - room, y0 = ground.Outer.Min(p => p.Y) - room, x1 = ground.Outer.Max(p => p.X) + room, y1 = ground.Outer.Max(p => p.Y) + room;
        return board.Zones.Where(z => z.Outline.Count > 0 && (z.NetName is { } net && own.Contains(net)
            || z.Outline.All(e => Pt.Of(e.Start) is var p && p.X >= x0 && p.X <= x1 && p.Y >= y0 && p.Y <= y1))).ToList();
    }

    // Whether a zone has pads of its net in it that are not the channel's.
    private static bool ServesOthers(IPcbDocument board, IPcbZone zone, BoardChannel channel)
    {
        var inside = channel.Parts.Values.SelectMany(p => p.Pads).ToHashSet<IPcbPad>(ReferenceEqualityComparer.Instance);
        var area = new CopperArea(LayoutBoard.Flatten(zone.Outline));
        return board.Pads.Any(p => !inside.Contains(p) && string.Equals(p.NetName, zone.NetName, StringComparison.OrdinalIgnoreCase) && area.Contains(Pt.Of(p.Location)));
    }
}
