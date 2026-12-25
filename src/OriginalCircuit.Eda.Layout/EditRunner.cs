using System.Globalization;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

// Carries edits out on a board, one by one, and keeps up with what they touch.
internal sealed class EditRunner
{
    private const double Millimetre = LayoutBoard.Millimetre;

    private readonly IPcbDocument _board;
    private readonly Action<IReadOnlyList<IPcbZone>>? _pour;
    private readonly DesignIntent? _intent;
    private readonly ReportOptions _told;
    private readonly IReadOnlyDictionary<int, LayerUse>? _uses;
    private readonly CancellationToken _cancellation;
    private readonly List<RoutingArea> _keptOut = [];       // areas and layers some nets are to stay out of, for the edits that follow
    private readonly List<(IReadOnlyList<int> Layers, Func<string, bool> Applies)> _reserved = [];
    private IReadOnlyList<RoutingArea> _keepOff = [];       // where the power copper wants no other tracks
    private readonly HashSet<object> _fixed;        // copper that belongs to parts and pours: no edit is about it
    private readonly List<PcbLayerInfo> _copper;
    private Dictionary<object, (CoordRect Box, int Layer, string Key)> _poured;   // the copper as it was at the last pour
    private Dictionary<object, string> _zones;
    private readonly List<(CoordRect Box, IReadOnlyList<int> Layers)> _goneZones = [];

    // Readings of the board, dropped when it changes under them.
    private BoardPlacement? _placement;
    private Probe? _probe;

    public EditRunner(IPcbDocument board, Action<IReadOnlyList<IPcbZone>>? pour, DesignIntent? intent, ReportOptions told, IReadOnlyDictionary<int, LayerUse>? uses, CancellationToken cancellation)
    {
        (_board, _pour, _intent, _told, _uses, _cancellation) = (board, pour, intent, told, uses, cancellation);
        _fixed = board.GetCopper().Where(c => c.Component is not null || c.Zone is not null).Select(c => c.Source).ToHashSet<object>(ReferenceEqualityComparer.Instance);
        _copper = board.Layers.Where(l => l.IsCopper).ToList();
        (_poured, _zones) = (Copper(), Zones());
    }

    public List<string> Notes { get; } = [];

    private BoardPlacement Placement => _placement ??= new BoardPlacement(_board);
    private Probe Room => _probe ??= new Probe(_board);
    private double? Current(string net) => _told.Currents.TryGetValue(net, out var amperes) ? amperes : null;

    private NetCurrents? Drawn(string net) => _told.Supplies.GetValueOrDefault(net);

    private void Changed() => (_placement, _probe) = (null, null);

    // Parts.

    public string Move(EditArguments a)
    {
        var part = a.Part("part");
        var was = Placement.PoseOf(part);
        if (!a.Has("to") && !a.Has("by") && !a.Has("rotation") && !a.Has("turn") && !a.Has("side")) throw new EditException("it says neither where to nor how to turn it");
        var at = a.Has("to") ? a.Place("to").At : was.Location;
        if (a.Has("by")) at = new CoordPoint(at.X + a.Vector("by").X, at.Y + a.Vector("by").Y);
        return Stand(part, was, Turned(a, was) with { Location = at }, a.MmOr("fit"));
    }

    private static PartPose Turned(EditArguments a, PartPose was) => was with
    {
        Rotation = (((a.NumberOr("rotation") ?? was.Rotation) + (a.Has("turn") ? a.Number("turn") : 0)) % 360 + 360) % 360,
        Side = a.Choice("side", was.Side) is PcbSide.None ? throw new EditException("\"side\" is to be top or bottom") : a.Choice("side", was.Side),
    };

    public string Beside(EditArguments a)
    {
        var (part, of) = (a.Part("part"), a.Part("of"));
        if (ReferenceEquals(part, of)) throw new EditException("a part cannot stand beside itself");
        var was = Placement.PoseOf(part);
        return Stand(part, was, Placement.Beside(part, a.Choice("way", Direction.Right), of, a.MmOr("gap") ?? Coord.FromMm(0.25), a.Choice("lineUp", LineUp.Middles), Turned(a, was)), null);
    }

    public string PadAt(EditArguments a)
    {
        var part = a.Part("part");
        var pad = a.Pad($"{part.Designator}.{a.Text("pad")}");
        var axis = a.TextOr("axis")?.ToLowerInvariant() ?? "both";
        if (axis is not ("x" or "y" or "both")) throw new EditException("\"axis\" is to be x, y or both");
        return Stand(part, Placement.PoseOf(part), Placement.WithPadAt(part, pad, a.Place("to").At, axis != "y", axis != "x"), null);
    }

    // Puts a part somewhere, and says what it hits there and where it would fit.
    private string Stand(IPcbComponent part, PartPose was, PartPose pose, Coord? fit)
    {
        var hits = Placement.Try(part, pose);
        var moved = "";
        if (hits.Count > 0)
        {
            var near = Placement.NearestFit(part, pose, fit ?? Coord.FromMm(2));
            if (fit is not null && near is { } room)
            {
                moved = $", {Mm(NetGraph.Length(Pt.Of(pose.Location), Pt.Of(room.Location)))} mm from where it was asked, as it fits there";
                (pose, hits) = (room, []);
            }
            else if (fit is not null) throw new EditException($"{part.Designator} fits nowhere within {fit.Value.ToMm().ToString("0.###", CultureInfo.InvariantCulture)} mm of {At(pose.Location)}: {hits[0].Message}");
            Notes.AddRange(hits.Select(h => h.Message));
            if (hits.Count > 0) Notes.Add(near is { } other ? $"the nearest place where it hits nothing is {At(other.Location)}" : "there is no place within 2 mm where it hits nothing");
        }
        Placement.Place(part, pose);
        _probe = null;
        return $"{part.Designator} from {At(was.Location)} {was.Rotation.ToString("0.##", CultureInfo.InvariantCulture)}° to {At(pose.Location)} {pose.Rotation.ToString("0.##", CultureInfo.InvariantCulture)}° {(pose.Side == PcbSide.Bottom ? "bottom" : "top")}{moved}";
    }

    public string MoveGroup(EditArguments a)
    {
        var parts = a.Parts("parts");
        var (x, y) = a.Has("by") ? a.Vector("by") : default;
        var (turn, copper) = (a.NumberOr("turn") ?? 0, a.Flag("copper", true));
        CoordPoint? about = a.Has("about") ? a.Place("about").At : null;
        Notes.AddRange(Placement.TryGroup(parts, x, y, turn, about, copper).Select(f => f.Message));
        var went = Placement.MoveGroup(parts, x, y, turn, about, copper);
        _probe = null;
        return $"{parts.Count} parts and {went.Count} tracks and vias by ({x.ToMm().ToString("0.###", CultureInfo.InvariantCulture)}, {y.ToMm().ToString("0.###", CultureInfo.InvariantCulture)}) mm" + (turn == 0 ? "" : $", turned by {turn.ToString("0.##", CultureInfo.InvariantCulture)}°");
    }

    public string Place(EditArguments a)
    {
        var only = a.Has("parts") ? a.Parts("parts").ToHashSet<object>(ReferenceEqualityComparer.Instance) : null;
        var usual = new PlacementOptions();
        var plan = PlacementPlan.Make(_board, usual with
        {
            Intent = _intent, Routing = new RoutingOptions { LayerUses = _uses }, MayMove = only is null ? null : only.Contains, Within = a.MmOr("within") ?? usual.Within, Far = a.MmOr("far") ?? usual.Far, LeastGain = a.MmOr("leastGain") ?? usual.LeastGain,
            Turn = a.Flag("turn", true), Swap = a.Flag("swap", true), Blocks = a.Flag("blocks", true), TimeLimit = a.NumberOr("seconds") is { } s ? TimeSpan.FromSeconds(s) : usual.TimeLimit,
        });
        foreach (var m in plan.Moves) Notes.Add($"{m}; {At(m.From.Location)} at {F(m.From.Rotation)}° -> {At(m.To.Location)} at {F(m.To.Rotation)}°");
        if (_intent is null) Notes.Add("No schematics were given, so which pins a small part is for is a guess, and none was moved far");
        plan.Apply(_board);
        Changed();
        return plan.Moves.Count == 0 ? "no part has a better place" : $"{plan.Moves.Count} parts moved; the routing planned comes to {F(Math.Round(plan.After.Length.ToMm()))} mm with {plan.After.Vias} vias, and came to {F(Math.Round(plan.Before.Length.ToMm()))} with {plan.Before.Vias}";
    }

    public string CopyChannel(EditArguments a)
    {
        var (set, from) = a.Channel(a.Text("from"));
        var to = a.Has("to") ? a.Names("to").Select(n => set.Channels.FirstOrDefault(c => string.Equals(c.Name, n, StringComparison.OrdinalIgnoreCase)) ?? throw new EditException($"{n} is no channel like {from.Name}; there are {string.Join(", ", set.Channels.Select(c => c.Name))}")).ToList()
            : set.Channels.Where(c => !ReferenceEquals(c, from)).ToList();
        var plan = ChannelCopy.Plan(_board, from, to, new ChannelCopyOptions
        {
            Anchor = a.Has("anchor") ? a.Part("anchor") : null, MoveParts = a.Flag("parts", true), CopyRouting = a.Flag("routing", true), CopyZones = a.Flag("zones", true),
        });
        if (a.Has("at"))
        {
            var (at, about) = (a.Inner("at"), Placement.PoseOf(plan.Anchor));
            var places = new Dictionary<string, PartPose>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in at.FieldNames) places[to.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))?.Name ?? throw new EditException($"\"at\" has {name}, which is not among the channels")] = about with { Location = at.Place(name).At };
            plan = ChannelCopy.Plan(_board, from, to, new ChannelCopyOptions { Anchor = plan.Anchor, AnchorAt = places, MoveParts = a.Flag("parts", true), CopyRouting = a.Flag("routing", true), CopyZones = a.Flag("zones", true) });
        }
        foreach (var t in plan.Targets)
        {
            Notes.Add($"{t.Channel.Name}: " + (t.IsAlike ? "alike already" : $"{t.Moves.Count} parts moved, {t.Tracks.Count + t.Arcs.Count + t.Vias.Count} tracks and vias and {t.Zones.Count} zones added, {t.Remove.Count} taken up, {t.Kept} right already")
                + (t.NetsToRoute.Count > 0 && a.Flag("routing", true) ? $"; leading out, not copied: {string.Join(", ", t.NetsToRoute)}" : ""));
            if (t.Moves.Count > 0) Notes.Add($"{t.Channel.Name}: parts that stood otherwise: {string.Join(", ", t.Moves.Take(20).Select(m => $"{m.Part.Designator} by {m.Distance.ToMm().ToString("0.###", CultureInfo.InvariantCulture)}"))}{(t.Moves.Count > 20 ? ", …" : "")}");
            Notes.AddRange(t.Differences.Select(d => $"{t.Channel.Name}: {d}"));
            Notes.AddRange(t.Findings.Select(f => $"{t.Channel.Name}: {f.Message} at {At(f.At)}"));
        }
        foreach (var z in plan.Targets.SelectMany(t => t.Remove).OfType<IPcbZone>()) Forget(z);
        plan.Apply();
        Changed();
        return $"{from.Name} to {string.Join(", ", to.Select(c => c.Name))}, laid out round {plan.Anchor.Designator}";
    }

    // Tracks and vias.

    public string Track(EditArguments a)
    {
        var places = a.Places("points", 2);
        var layer = a.Layer("layer");
        var pads = places.Where(p => p.Pad is not null).Select(p => p.Pad!).ToList();
        var net = a.Has("net") ? a.Net("net") : pads.FirstOrDefault()?.NetName ?? NetAt(places[0].At, layer) ?? NetAt(places[^1].At, layer)
            ?? throw new EditException("it needs \"net\", as neither end is on a pad, a via or a track that has one");
        if (pads.FirstOrDefault(p => !Same(p.NetName, net)) is { } wrong) throw new EditException($"pad {wrong.Designator} is on {wrong.NetName ?? "no net"}, not on {net}");
        if (pads.FirstOrDefault(p => p.HoleSize == Coord.Zero && p.Layer != layer) is { } other) throw new EditException($"pad {other.Designator} is on {Name(other.Layer)}, not on {Name(layer)}");
        var width = a.MmOr("width") ?? Room.Rules.For(net, layer).Width?.Preferred ?? throw new EditException($"the rules give {net} no width on {Name(layer)}: say \"width\"");
        var made = new List<object>();
        double length = 0;
        for (var i = 1; i < places.Count; i++)
        {
            var (from, to) = (places[i - 1].At, places[i].At);
            if (from == to) continue;
            NoteHits(Room.Track(from, to, width, layer, net), $"from {At(from)} to {At(to)}");
            made.Add(_board.CreateTrack(from, to, width, layer, net));
            length += NetGraph.Length(Pt.Of(from), Pt.Of(to));
        }
        foreach (var t in made) Room.Put(t);
        _placement = null;
        return $"{net} on {Name(layer)}, {(made.Count == 1 ? "1 piece" : $"{made.Count} pieces")}, {Mm(length)} mm long and {Mm(width.ToRaw())} wide";
    }

    // The net of the via, track or pad a place is on; null for none, or for more than one.
    private string? NetAt(CoordPoint at, int layer)
    {
        var spot = new CopperShape { Source = this, Kind = PcbScopeTest.Track, Layer = layer, Lines = [(Pt.Of(at), Pt.Of(at))] }.Measure();
        var nets = Room.Touching(spot).Where(s => s is { Zone: null, IsBareHole: false, Net: not null } && s.Kind != PcbScopeTest.Zone).Select(s => s.Net!).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
        return nets.Count == 1 ? nets[0] : null;
    }

    public string Via(EditArguments a)
    {
        var (at, pad) = a.Place("at");
        var net = a.Has("net") ? a.Net("net") : pad?.NetName ?? throw new EditException("it needs \"net\"");
        (Coord Diameter, Coord Hole)? size = Room.Rules.ViaSize(net) is null ? null : Room.Rules.ViaToUse(net);
        var diameter = a.MmOr("diameter") ?? size?.Diameter ?? throw new EditException($"the rules give {net} no via: say \"diameter\" and \"hole\"");
        var hole = a.MmOr("hole") ?? size?.Hole ?? throw new EditException("it needs \"hole\"");
        at = Fitting(at, a.MmOr("fit"), p => Room.Via(p, diameter, hole, net), "the via");
        var cover = a.Cover("cover");
        var via = _board.CreateVia(at, diameter, hole, _copper[0].Id, _copper[^1].Id, net);
        Cover([via], cover);
        Room.Put(via);
        _placement = null;
        return $"{net} at {At(at)}, {Mm(diameter.ToRaw())} mm with a {Mm(hole.ToRaw())} mm hole";
    }

    // Vias are covered with solder mask as the board's rules say, unless the edit says otherwise.
    private static void Cover(IEnumerable<IPcbVia> vias, (bool Top, bool Bottom)? cover)
    {
        if (cover is not var (top, bottom)) return;
        foreach (var v in vias) (v.IsTentedTop, v.IsTentedBottom) = (top, bottom);
    }

    // The place asked for, or with "fit" the nearest that is clear. What is in the way goes to the notes, and where there would be room.
    private CoordPoint Fitting(CoordPoint at, Coord? fit, Func<CoordPoint, IReadOnlyList<ProbeHit>> hits, string what)
    {
        var found = hits(at);
        if (found.Count == 0) return at;
        CoordPoint? room = null;
        foreach (var p in BoardPlacement.Around(at, Coord.FromMm(0.025), fit ?? Coord.FromMm(0.5)))
            if (hits(p).Count == 0) { room = p; break; }
        if (fit is null)
        {
            NoteHits(found, $"at {At(at)}");
            Notes.Add(room is { } r ? $"the nearest place that is clear is {At(r)}" : "nowhere within 0.5 mm is clear");
            return at;
        }
        if (room is not { } clear) throw new EditException($"{what} fits nowhere within {Mm(fit.Value.ToRaw())} mm of {At(at)}: it would be {Words(found[0])}");
        Notes.Add($"moved {Mm(NetGraph.Length(Pt.Of(at), Pt.Of(clear)))} mm from where it was asked, as it would be {Words(found[0])}");
        return clear;
    }

    public string MoveVia(EditArguments a)
    {
        var (at, _) = a.Place("at");
        var net = a.Has("net") ? a.Net("net") : null;
        if (a.Has("to") == a.Has("by")) throw new EditException("it needs either \"to\" or \"by\"");
        var via = ViaAt(at, net);
        var to = a.Has("to") ? a.Place("to").At : a.Vector("by") is var (x, y) ? new CoordPoint(via.Location.X + x, via.Location.Y + y) : default;

        // What ends on the via goes with it: a track by its end, an arc by a short track from its end.
        var (was, r) = (Pt.Of(via.Location), via.Diameter.ToRaw() / 2.0);
        bool On(CoordPoint p) => NetGraph.Length(Pt.Of(p), was) < r;
        var ends = _board.Tracks.Where(t => !_fixed.Contains(t) && Same(t.NetName, via.NetName)).Select(t => (Track: t, Start: On(t.Start), End: On(t.End))).Where(t => t.Start || t.End).ToList();
        var links = _board.Arcs.Where(c => !_fixed.Contains(c) && Same(c.NetName, via.NetName)).SelectMany(c => new[] { c.StartAngle, c.EndAngle }.Select(d => (Arc: c, At: new CoordPoint(c.Center.X + c.Radius, c.Center.Y).RotateAround(c.Center, d)))).Where(c => On(c.At)).ToList();

        Room.Drop(via);
        foreach (var e in ends) Room.Drop(e.Track);
        IReadOnlyList<ProbeHit> Hits(CoordPoint p) =>
            Room.Via(p, via.Diameter, via.HoleSize, via.NetName)
                .Concat(ends.Where(e => !(e.Start && e.End)).SelectMany(e => Room.Track(e.Start ? p : e.Track.Start, e.End ? p : e.Track.End, e.Track.Width, e.Track.Layer, e.Track.NetName)))
                .Concat(links.SelectMany(l => Room.Track(l.At, p, l.Arc.Width, l.Arc.Layer, l.Arc.NetName))).OrderByDescending(h => h.Required.ToRaw() - h.Gap.ToRaw()).ToList();
        to = Fitting(to, a.MmOr("fit"), Hits, "the via");
        var from = via.Location;
        via.Location = to;
        Room.Put(via);
        var gone = 0;
        foreach (var (track, start, end) in ends)
        {
            if (start) track.Start = to;
            if (end) track.End = to;
            if (track.Start == track.End) { _board.RemoveTrack(track); gone++; }
            else Room.Put(track);
        }
        foreach (var l in links.Where(l => l.At != to)) Room.Put(_board.CreateTrack(l.At, to, l.Arc.Width, l.Arc.Layer, l.Arc.NetName));
        _placement = null;
        if (gone > 0) Notes.Add($"{gone} tracks that lay wholly on the via are gone");
        return $"{via.NetName ?? "no net"} from {At(from)} to {At(to)}, with the ends of {ends.Count - gone + links.Count} tracks";
    }

    private IPcbVia ViaAt(CoordPoint at, string? net)
    {
        var near = _board.Vias.Where(v => !_fixed.Contains(v) && (net is null || Same(v.NetName, net))).Select(v => (Via: v, D: NetGraph.Length(Pt.Of(v.Location), Pt.Of(at)))).OrderBy(v => v.D).Take(2).ToList();
        if (near.Count == 0 || near[0].D > near[0].Via.Diameter.ToRaw() / 2.0)
            throw new EditException($"there is no via{(net is null ? "" : $" of {net}")} at {At(at)}" + (near.Count > 0 ? $"; the nearest is {near[0].Via.NetName ?? "of no net"} at {At(near[0].Via.Location)}" : ""));
        return near[0].Via;
    }

    public string Delete(EditArguments a)
    {
        var kinds = (a.Has("kinds") ? a.Names("kinds") : ["track", "arc", "via"]).Select(k => k.ToLowerInvariant().TrimEnd('s')).ToList();
        if (kinds.FirstOrDefault(k => k is not ("track" or "arc" or "via")) is { } bad) throw new EditException($"\"kinds\" has {bad}: it can have track, arc and via");
        if (!a.Has("nets") && !a.Has("area") && !a.Has("at")) throw new EditException("it needs \"nets\", \"area\" or \"at\", so as not to take up everything");
        var nets = a.Has("nets") ? a.Nets("nets").ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var layers = a.Has("layers") ? a.Layers("layers") : null;
        var area = a.Has("area") ? new CopperArea(a.Area("area").Select(Pt.Of).ToArray()) : null;
        CoordPoint? at = a.Has("at") ? a.Place("at").At : null;
        var touching = a.Flag("touching", false);

        bool Wanted(CopperShape s)
        {
            if (s.Component is not null || s.Zone is not null || s.IsBareHole || _fixed.Contains(s.Source)) return false;
            if (!kinds.Contains(s.Source switch { IPcbTrack => "track", IPcbArc => "arc", IPcbVia => "via", _ => "" })) return false;
            if (nets is not null && (s.Net is null || !nets.Contains(s.Net)) || layers is not null && s.Source is not IPcbVia && !layers.Contains(s.Layer)) return false;
            if (area is not null)
            {
                var inside = s.Lines.All(l => area.Contains(l.A) && area.Contains(l.B));
                if (!inside && !(touching && (s.Lines.Any(l => area.Contains(l.A) || area.Contains(l.B)) || area.GapToEdges(s, 0).Gap <= 0))) return false;
            }
            return at is not { } p || s.Lines.Any(l => NetGraph.Length(Pt.Of(p), CopperShape.Closest(Pt.Of(p), l.A, l.B)) <= s.Radius);
        }
        var gone = new LayoutBoard(_board, new BoardRules(_board)).Shapes.Where(Wanted).GroupBy(s => s.Source, ReferenceEqualityComparer.Instance).Select(g => (Object: g.Key!, g.First().Net)).ToList();
        if (gone.Count == 0)
        {
            // As when a list is run again.
            Notes.Add("nothing is there to take up");
            return "nothing";
        }
        if (at is not null && nets is null && gone.Select(g => g.Net ?? "").Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1) throw new EditException($"copper of several nets is there: say which of {string.Join(", ", gone.Select(g => g.Net ?? "no net").Distinct())}");
        Take(gone.Select(g => g.Object).ToList());
        return Tally(gone.Select(g => g.Object)) + $" of {List(gone.Select(g => g.Net ?? "no net"))}";
    }

    private void Take(IReadOnlyCollection<object> objects)
    {
        RoutingRepair.Take(_board, objects);
        if (_probe is not null) foreach (var o in objects) _probe.Drop(o);
        _placement = null;
    }

    public string DeadEnds(EditArguments a)
    {
        // A track may end on poured copper: that has to be there first.
        if (PourTouched() is { } first) Notes.Add($"before looking: {first}");
        else if (_pour is null && Touched().Count > 0) Notes.Add("the zones could not be poured first: a track that ends on one may be among those taken up");
        var (taken, added) = RoutingRepair.TakeDeadEnds(_board, o => !_fixed.Contains(o), a.Has("nets") ? a.Nets("nets").ToList() : null);
        if (taken.Count == 0) return "there are none";
        Changed();
        return $"{Tally(taken)} of {List(taken.Select(NetOf))}" + (added.Count > 0 ? $", with {added.Count} shorter track{(added.Count == 1 ? "" : "s")} in place of some that did join things on their way" : "");
    }

    // Routing.

    public string Repair(EditArguments a)
    {
        var only = a.Has("nets") ? a.Nets("nets").ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var route = a.Flag("route", true);
        var plan = RoutingRepair.Plan(_board, new RepairOptions { KeepPairsWhole = a.Flag("pairs", true), Local = route && a.Flag("local", true), Keep = o => _fixed.Contains(o) || only is not null && !(NetOf(o) is { } n && only.Contains(n)) });
        foreach (var c in plan.Clashes) Notes.Add($"{c.Description} at {At(c.At)}");
        plan.Apply();
        Changed();
        if (plan.Remove.Count == 0) return plan.Clashes.Count == 0 ? "nothing clashes" : "nothing had to give way";
        var done = new List<string>();
        var mended = plan.Mend(new RoutingOptions { LayerUses = _uses, Areas = [.. _keepOff, .. _keptOut], MayUse = MayUse }, () => PourTouched(), null, _cancellation);
        Changed();
        var round = mended.Where(m => m.Reason is null).ToList();
        if (round.Count > 0) done.Add($"led {List(round.Select(m => m.Net))} round what was in the way, {(round.Max(m => m.Longer.ToRaw()) is > 0 and var most ? $"{Mm(most)} mm longer at most" : "none of them longer")}");
        foreach (var m in round.Where(m => m.Vias > 0)) Notes.Add($"{m.Net} goes round by another layer, with {m.Vias} vias");
        foreach (var m in round) if (m.Narrower is var (was, now)) Notes.Add($"{m.Net} is down to {Mm(now.ToRaw())} mm wide where it goes round, from {Mm(was.ToRaw())}: there is no room for more");
        foreach (var m in mended.Where(m => m.Reason is not null)) Notes.Add($"{m.Net} could not be led round what is in its way, as {m.Reason}: the whole connection was taken up");
        var rest = plan.Nets.Except(round.Select(m => m.Net), StringComparer.OrdinalIgnoreCase).ToList();
        if (rest.Count > 0) done.Add(mended.Count == 0 ? $"took up {Tally(plan.Remove)} of {List(rest)}" : $"took up the connections of {List(rest)}");
        if (rest.Count > 0 && route) done.Add(Routed(new RoutingOptions { Nets = rest }, 10));
        return string.Join("; ", done);
    }

    public string Unroute(EditArguments a) => $"took up {Tally(TakeRouting(a.Has("nets") ? a.Nets("nets") : null))}";

    // Takes up what routing there is, of some nets or all. The vias under large pads are for the heat, and belong to the part.
    private List<object> TakeRouting(IEnumerable<string>? nets)
    {
        var names = nets?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var isRouting = PlacementPlan.IsRouting(_board);
        var old = _board.Tracks.Cast<object>().Concat(_board.Arcs).Concat(_board.Vias).Where(o => NetOf(o) is { } net && names?.Contains(net) != false && !_fixed.Contains(o) && isRouting(o)).ToList();
        Take(old);
        return old;
    }

    public string Route(EditArguments a) => Route(a, null);

    public string KeepOut(EditArguments a)
    {
        if (a.Has("nets") && a.Has("except")) throw new EditException("it takes \"nets\" to keep out, or \"except\" for those that may, not both");
        if (!a.Has("area") && !a.Has("layers")) throw new EditException("it needs an \"area\", \"layers\", or both");
        var layers = a.Has("layers") ? a.Layers("layers") : null;
        var cost = a.NumberOr("cost");
        if (cost is <= 1) throw new EditException("\"cost\" is how many times as dear it is: more than 1");
        if (cost is not null && !a.Has("area")) throw new EditException("\"cost\" is for an \"area\"");
        var named = a.Has("nets") || a.Has("except") ? a.Nets(a.Has("nets") ? "nets" : "except").ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var isOut = a.Has("nets");
        bool Applies(string net) => named is null || named.Contains(net) == isOut;
        var on = layers is null ? "all layers" : string.Join(", ", layers.Select(Name));
        var who = named is null ? "all nets" : isOut ? List(named) : $"all but {List(named)}";
        if (!a.Has("area"))
        {
            _reserved.Add((layers!, Applies));
            var there = _board.Tracks.Where(t => layers!.Contains(t.Layer) && t.NetName is { } n && Applies(n)).Select(t => t.NetName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (there.Count > 0) Notes.Add($"There already, and left: tracks of {List(there)}");
            return $"{who} kept off {on} from here on";
        }
        var outline = a.Area("area");
        _keptOut.Add(new RoutingArea(outline, cost ?? double.PositiveInfinity) { Layers = layers, AppliesTo = Applies });
        var area = new CopperArea(outline.Select(Pt.Of).ToArray());
        var within = _copper.Where(l => layers?.Contains(l.Id) != false).SelectMany(l => Room.Touching(new CopperShape { Source = this, Kind = PcbScopeTest.Region, Layer = l.Id, Areas = [area] }.Measure()))
            .Where(s => s is { Zone: null, Net: not null } && s.Kind != PcbScopeTest.Zone && Applies(s.Net)).DistinctBy(s => s.Source, ReferenceEqualityComparer.Instance).ToList();
        if (within.Where(s => s.Source is not IPcbPad).Select(s => s.Net).Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } laid) Notes.Add($"There already, and left: tracks or vias of {List(laid)}");
        if (cost is null && within.Where(s => s.Source is IPcbPad).Select(LayoutBoard.Describe).ToList() is { Count: > 0 } pads) Notes.Add($"Out of reach in it: {List(pads)}");
        return cost is null ? $"{who} kept out of it on {on} from here on" : $"{who} pay {F(cost.Value)} times as much in it on {on} from here on";
    }

    public string Bus(EditArguments a)
    {
        var bus = new RoutingBus(a.Nets("nets"))
        {
            Path = a.Has("path") ? a.Places("path", 2).Select(p => p.At).ToList() : [], Corridor = a.MmOr("corridor"), Layers = a.Has("layers") ? a.Layers("layers") : null,
        };
        if (!a.Flag("lanes", true)) return Route(a, bus);
        if (a.Flag("replace", false)) Notes.Add($"took up {Tally(TakeRouting(bus.Nets))} first");
        var result = BusLanes.Plan(_board, bus.Nets, new LaneOptions
        {
            Layers = bus.Layers, Path = bus.Path, Corridor = bus.Corridor, LayerUses = _uses, ViaInPad = a.Choice("viaInPad", ViaInPad.LastResort), Areas = [.. _keepOff, .. _keptOut], MayUse = MayUse,
        });
        result.Apply(_board);
        Changed();
        foreach (var g in result.Refused.GroupBy(r => r.Reason)) Notes.Add($"no lane for {string.Join(", ", g.Select(r => r.NetName))}: {g.Key.TrimEnd('.')}");
        var lanes = result.Groups.Count == 0 ? "no lanes" : $"{result.Groups.Sum(g => g.NetNames.Count)} lanes, {string.Join(", ", result.Groups.Select(g => $"{g.NetNames.Count} on {Name(g.Layer)} {Mm(g.Pitch.ToRaw())} mm apart"))}, with {result.Vias.Count} vias";
        var joined = BoardConnectivity.Find(_board);
        return bus.Nets.All(n => !joined.TryGetValue(n, out var islands) || islands.Count < 2) ? $"{lanes}; all is joined" : $"{lanes}; the rest net by net: {Route(a, bus, false)}";
    }

    private Func<string, int, bool>? MayUse => _reserved.Count == 0 ? null : (net, layer) => !_reserved.Any(r => r.Layers.Contains(layer) && r.Applies(net));

    private string Route(EditArguments a, RoutingBus? bus, bool mayReplace = true)
    {
        var nets = a.Has("nets") ? a.Nets("nets") : null;
        if (mayReplace && a.Flag("replace", false))
        {
            if (nets is null) throw new EditException("\"replace\" needs \"nets\"");
            Notes.Add($"took up {Tally(TakeRouting(nets))} first");
        }
        var options = new RoutingOptions
        {
            Nets = nets, Layers = a.Has("layers") ? a.Layers("layers") : null, MakeWay = a.Flag("makeWay", false), Grid = a.Has("grid") ? a.Mm("grid") : null, Buses = bus is null ? [] : [bus],
            TimeLimit = a.NumberOr("seconds") is { } s ? TimeSpan.FromSeconds(s) : null, ViaInPad = a.Choice("viaInPad", ViaInPad.LastResort),
        };
        if (a.Has("viaCost")) options = options with { ViaCost = a.Mm("viaCost") };
        if (a.Has("supplyWidth")) options = options with { SupplyWidth = a.Mm("supplyWidth") };
        var routed = Routed(options, (int)(a.NumberOr("rounds") ?? 10));
        return a.Flag("finish", false) ? $"{routed}; {Finished(new FinishOptions { Nets = nets })}" : routed;
    }

    public string Finish(EditArguments a) => Finished(new FinishOptions { Nets = a.Has("nets") ? a.Nets("nets") : null, ReturnVias = a.Flag("returnVias", true), MatchLengths = a.Flag("lengths", true) });

    private string Finished(FinishOptions options)
    {
        var result = RoutingFinish.Run(_board, () => PourTouched(), options);
        Changed();
        foreach (var r in result.Refused) Notes.Add($"no ground via at {At(r.Location)}: {r.Reason}");
        foreach (var n in result.Lengths.Where(n => n.Reason is not null)) Notes.Add($"{n.Name}: {F(n.Before)} -> {F(n.After)}, wanted {F(n.Target)}: {n.Reason}");
        return $"{result.ReturnVias.Count} return vias, {result.Refused.Count} without room; {result.Lengths.Count(n => n.Reason is null)} of {result.Lengths.Count} brought to length";
    }

    public string Power(EditArguments a)
    {
        var only = a.Has("nets") ? a.Nets("nets").ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var rules = new BoardRules(_board);
        var gone = !a.Flag("replace", false) ? [] : _board.Zones.Where(z => z.NetName is { } n && (only?.Contains(n) ?? rules.RoleOf(n) is NetRole.Ground or NetRole.Power)).ToList();
        foreach (var zone in gone)
        {
            Forget(zone);
            _board.RemoveZone(zone);
        }
        var usual = new PowerPlanOptions();
        var plan = PowerPlan.Make(_board, usual with
        {
            Intent = _intent, LayerUses = _uses, Nets = only is null ? null : only.Contains, Width = a.MmOr("width") ?? usual.Width, Flood = a.Flag("flood", true), Amperes = Current, Supplies = Drawn,
        });
        plan.Apply(_board);
        _keepOff = plan.KeepOff;
        Changed();
        foreach (var g in plan.Areas.GroupBy(p => (p.Layer, p.Use))) Notes.Add($"{g.Key.Use} on {Name(g.Key.Layer)}: {string.Join(", ", g.OrderByDescending(p => p.Size).Select(p => $"{p.NetName} {p.Size:0} mm²"))}");
        foreach (var g in plan.Gaps) Notes.Add($"{g.NetName}'s area on {Name(g.Layer)} does not reach {g.At.Count} pads, such as at {At(g.At[0])}: they are left to tracks");
        if (_copper.Count > 2 && !LayerUses.Read(_board, _uses).Values.Contains(LayerUse.Ground))
            Notes.Add($"No layer is given to ground, by its name or by what is on it. The list can say so with \"layerUses\"; usual from the top down is {string.Join(", ", LayerUses.Suggest(_copper.Count).Select(u => char.ToLowerInvariant(u.ToString()[0]) + u.ToString()[1..]))}");
        if (_intent is null) Notes.Add("No schematics were given, so the loops of converters got no areas");
        return $"{plan.Areas.Count} areas{(gone.Count == 0 ? "" : $" in place of {gone.Count} zones")}, {plan.Vias.Count} vias between them, {plan.Gaps.Count} not whole";
    }

    // The vias in surface pads that would draw their solder away; those under large pads lead heat, and boards are made for that.
    private int InPads()
    {
        var pads = _board.Pads.Where(p => p.HoleSize == Coord.Zero && p.NetName is not null && Coord.Min(p.Size.X, p.Size.Y) < Coord.FromMm(1.5)).ToLookup(p => p.NetName!, StringComparer.OrdinalIgnoreCase);
        return _board.Vias.Count(v => v.NetName is { } net && pads[net].Any(p => p.Bounds is var b && v.Location.X > b.Min.X && v.Location.X < b.Max.X && v.Location.Y > b.Min.Y && v.Location.Y < b.Max.Y));
    }

    private string Routed(RoutingOptions options, int rounds)
    {
        var inPads = InPads();
        var results = Autorouter.RouteAndPour(_board, () => PourTouched(), options with { LayerUses = _uses, Amperes = Current, Supplies = Drawn, Areas = [.. options.Areas, .. _keepOff, .. _keptOut], MayUse = MayUse }, rounds, null, _cancellation);
        Changed();
        if (InPads() - inPads is > 0 and var more) Notes.Add($"{more} of the vias stand in surface pads: those have to be filled and capped, which the board's maker has to be told");
        if (results.Count == 0) return "nothing could be routed";
        var last = results[^1];
        foreach (var f in last.Failures) Notes.Add($"{f.NetName}: {f.From} at {At(f.At)} is not joined: {f.Reason.TrimEnd('.')}{(f.Blockers.Count > 0 ? ", behind " + string.Join(", ", f.Blockers.Take(4)) : "")}");
        foreach (var p in results.SelectMany(r => r.Pairs).GroupBy(p => p.Name).Select(g => g.Last()).Where(p => p.MaxUncoupledLength is { } most && p.UncoupledLength > most)) Notes.Add($"{p.Name} runs {Mm(p.UncoupledLength.ToRaw())} mm uncoupled, over {Mm(p.MaxUncoupledLength!.Value.ToRaw())}");
        return $"made {results.Sum(r => r.Connections)} connections with {results.Sum(r => r.Tracks.Count)} tracks and {results.Sum(r => r.Vias.Count)} vias; {(last.Failures.Count == 0 ? "all is joined" : $"{last.Failures.Count} are still open")}";
    }

    public string FanOut(EditArguments a)
    {
        var options = new FanOutOptions { Amperes = Current, Supplies = Drawn, Areas = [.. _keptOut] };
        if (a.Has("reach")) options = options with { Reach = a.Mm("reach") };
        var fan = Layout.FanOut.Plan(_board, a.Parts("parts"), options);
        foreach (var r in fan.Refused) Notes.Add($"pad {r.Pad.Designator} ({r.Pad.NetName ?? "no net"}): {r.Reason}");
        fan.Apply(_board);
        Changed();
        return $"{fan.Vias.Count} vias, {fan.Refused.Count} pads without room";
    }

    public string Stitch(EditArguments a)
    {
        var options = new StitchOptions { Pitch = a.MmOr("pitch"), Diameter = a.MmOr("diameter"), HoleSize = a.MmOr("hole"), Count = (int?)a.NumberOr("count"), TouchPads = a.Flag("touchPads", false) };
        if (a.Has("pad") == a.Has("area")) throw new EditException("it needs either \"pad\", or \"area\" and \"net\"");
        return Stitched(a.Has("pad") ? new ViaStitcher(_board).Stitch(a.Pad(a.Text("pad")), options) : new ViaStitcher(_board).Stitch(a.Area("area"), a.Net("net"), options), a.Cover("cover"));
    }

    public string ReturnVias(EditArguments a) => Stitched(new ViaStitcher(_board).ReturnVias(a.Has("nets") ? a.Nets("nets") : null, a.MmOr("within")), a.Cover("cover"));

    private string Stitched(StitchResult result, (bool Top, bool Bottom)? cover)
    {
        foreach (var r in result.Refused) Notes.Add($"none at {At(r.Location)}: {r.Reason}");
        Cover(result.Apply(_board), cover);
        Changed();
        var bare = result.Refused.Count(r => r.LacksCopper);
        var text = $"{result.Vias.Count} vias, {result.Refused.Count - bare} places without room";
        return bare == 0 ? text : $"{text}, {bare} where the net has copper on fewer than two layers to join: pour its zones or route it first";
    }

    public string Round(EditArguments a)
    {
        var result = CornerRounding.Plan(_board, a.Nets("nets"), a.MmOr("radius"), _fixed.Contains);
        foreach (var c in result.Corners.Where(c => c.Reason is not null)) Notes.Add($"{c.NetName} at {At(c.Location)}: {(c.Radius is { } r ? $"only {Mm(r.ToRaw())} mm" : "left as it is")}. {c.Reason}");
        result.Apply(_board);
        Changed();
        return $"{result.Arcs.Count} of {result.Corners.Count} corners rounded";
    }

    public string Fence(EditArguments a)
    {
        var options = new FenceOptions { Pitch = a.MmOr("pitch"), Gap = a.MmOr("gap"), CutSupplies = a.Flag("cutSupplies", false), Vias = new StitchOptions { Diameter = a.MmOr("diameter"), HoleSize = a.MmOr("hole") } };
        if (a.Has("frequency")) options = options with { Frequency = a.Number("frequency") };
        FenceResult result;
        try { result = new ViaStitcher(_board).Fence(a.Nets("nets"), a.Has("net") ? a.Net("net") : null, options); }
        catch (ArgumentException e) { throw new EditException(e.Message); }
        foreach (var g in result.Gaps) Notes.Add($"{Mm(g.Length.ToRaw())} mm without a via beside {g.NetName}, from {At(g.From)} to {At(g.To)}: {g.Reason}");
        Cover(result.Apply(_board), a.Cover("cover"));
        Changed();
        return $"{result.Vias.Count} vias, {Mm(result.Pitch.ToRaw())} mm apart, with {result.Gaps.Count} gaps";
    }

    public string Tune(EditArguments a)
    {
        var options = new TuningOptions { Gap = a.MmOr("gap"), Corners = a.Choice("corners", MeanderCorners.Chamfered) };
        if (a.Has("amplitude")) options = options with { MaxAmplitude = a.Mm("amplitude") };
        TuningResult result;
        var unit = "";
        if (!a.Has("nets") && !a.Has("pairs")) result = LengthTuner.MatchToRules(_board, options);
        else
        {
            var tuner = new LengthTuner(_board, options);
            var names = (a.Has("nets") ? a.Nets("nets") : []).Concat(a.Has("pairs") ? a.Names("pairs").SelectMany(p => _board.DifferentialPairs.Select(d => d.Name).Where(d => EditArguments.Like(d, p)).ToList() is { Count: > 0 } some ? some
                : throw new EditException($"the board has no pair {p}; it has {List(_board.DifferentialPairs.Select(d => d.Name))}")) : []).ToList();
            if (a.Has("tolerance") == a.Has("delay")) throw new EditException("it needs either \"tolerance\" in millimetres or \"delay\" in picoseconds");
            result = a.Has("delay") ? tuner.MatchDelays(names, a.Number("delay"), a.NumberOr("target")) : tuner.MatchLengths(names, a.Mm("tolerance"), a.MmOr("target"));
            unit = a.Has("delay") ? " ps" : " mm";
        }
        foreach (var n in result.Lengths) Notes.Add($"{n.Name}: {F(n.Before)} -> {F(n.After)}{unit}, wanted {F(n.Target)}{(n.Reason is { } why ? $": {why}" : "")}");
        result.Apply(_board);
        Changed();
        return $"{result.Lengths.Count(n => n.Reason is null)} of {result.Lengths.Count} brought to length";
    }

    // Zones.

    private IPcbZone ZoneNamed(string name) => _board.Zones.Where(z => Same(z.Name, name)).ToList() switch
    {
        [var one] => one,
        [] => throw new EditException($"the board has no zone {name}; it has {List(_board.Zones.Select(z => z.Name ?? "one without a name"))}"),
        var several => throw new EditException($"the board has {several.Count} zones named {name}"),
    };

    public string Zone(EditArguments a)
    {
        var (net, layer) = (a.Net("net"), a.Layer("layer"));
        var like = a.Has("like") ? ZoneNamed(a.Text("like")) : null;
        var order = (int?)a.NumberOr("order") ?? _board.Zones.Select(z => z.PourOrder).DefaultIfEmpty(-1).Max() + 1;
        var zone = _board.CreateZone(a.Area("outline").Select(PcbOutlineEdge.Line).ToList(), layer, net, a.TextOr("name"), order, like);
        Changed();
        return $"{zone.Name ?? "a zone"} ({net}) on {Name(layer)}, poured as number {order}";
    }

    public string ChangeZone(EditArguments a)
    {
        var old = ZoneNamed(a.Text("name"));
        if (old.Layers.Count != 1) throw new EditException("a zone on several layers cannot be changed");
        var outline = a.Has("outline") ? a.Area("outline").Select(PcbOutlineEdge.Line).ToList() : old.Outline;
        var zone = _board.CreateZone(outline, a.Has("layer") ? a.Layer("layer") : old.Layers[0], a.Has("net") ? a.Net("net") : old.NetName, old.Name, (int?)a.NumberOr("order") ?? old.PourOrder, old);
        Forget(old);
        _board.RemoveZone(old);
        Changed();
        return $"{zone.Name} ({zone.NetName ?? "no net"}) on {Name(zone.Layers[0])}";
    }

    public string DeleteZone(EditArguments a)
    {
        var zone = ZoneNamed(a.Text("name"));
        Forget(zone);
        _board.RemoveZone(zone);
        Changed();
        return $"{zone.Name} ({zone.NetName ?? "no net"})";
    }

    // Zones that flowed round one that goes are touched by it.
    private void Forget(IPcbZone zone) => _goneZones.Add((BoxOf(zone), zone.Layers));

    public string PourZones(EditArguments a)
    {
        if (_pour is null) throw new EditException("nothing here can pour zones");
        if (a.Flag("all", false)) return Poured(_board.Zones);
        if (a.Has("zones")) return Poured(a.Names("zones").Select(ZoneNamed).Concat(Touched()).Distinct<IPcbZone>(ReferenceEqualityComparer.Instance).ToList());
        return PourTouched() ?? "nothing the zones flow round has changed";
    }

    public string? PourTouched()
    {
        if (_pour is null || Touched() is not { Count: > 0 } touched) return null;
        return Poured(touched);
    }

    private string Poured(IReadOnlyList<IPcbZone> zones)
    {
        var order = zones.OrderBy(z => z.PourOrder).ToList();
        _pour!(order);
        (_poured, _zones) = (Copper(), Zones());
        _goneZones.Clear();
        Changed();
        return $"poured {(order.Count == _board.Zones.Count ? $"all {order.Count} zones" : $"{order.Count} of {_board.Zones.Count} zones: {List(order.Select(z => z.Name ?? $"one of {z.NetName ?? "no net"}"))}")}";
    }

    // The zones round copper that is not as it was when they were poured.
    private List<IPcbZone> Touched()
    {
        var now = Copper();
        var changes = new List<(CoordRect Box, IReadOnlyList<int>? Layers)>();
        IReadOnlyList<int>? On(int layer) => _copper.Any(l => l.Id == layer) ? [layer] : null;   // null for all
        foreach (var (o, state) in now)
        {
            if (_poured.TryGetValue(o, out var was))
            {
                if (was.Key == state.Key) continue;
                changes.Add((was.Box, On(was.Layer)));
            }
            changes.Add((state.Box, On(state.Layer)));
        }
        foreach (var (o, was) in _poured) if (!now.ContainsKey(o)) changes.Add((was.Box, On(was.Layer)));
        foreach (var (box, layers) in _goneZones) changes.Add((box, layers));
        var zones = Zones();
        var fresh = _board.Zones.Where(z => !_zones.TryGetValue(z, out var was) || was != zones[z]).ToHashSet<IPcbZone>(ReferenceEqualityComparer.Instance);
        foreach (var z in fresh) changes.Add((BoxOf(z), z.Layers));
        if (changes.Count == 0) return [];

        var reach = new BoardRules(_board).LargestClearance + 0.1 * Millimetre;
        return _board.Zones.Where(z => z.Outline.Count >= 2 && (fresh.Contains(z) || Meets(z))).ToList();

        bool Meets(IPcbZone zone)
        {
            var area = new CopperArea(LayoutBoard.Flatten(zone.Outline));
            foreach (var (box, layers) in changes)
            {
                if (layers is not null && !layers.Any(zone.Layers.Contains)) continue;
                var ring = Corners(box);
                if (area.Contains(ring[0]) || area.Contains((ring[0] + ring[2]) * 0.5) || CopperArea.InRing(ring, area.Outer[0])) return true;
                if (area.GapToEdges(new CopperShape { Source = zone, Kind = PcbScopeTest.Region, Layer = 0, Areas = [new CopperArea(ring)] }.Measure(), reach).Gap <= reach) return true;
            }
            return false;
        }
        static Pt[] Corners(CoordRect box)
        {
            double x0 = box.Min.X.ToRaw(), y0 = box.Min.Y.ToRaw(), x1 = box.Max.X.ToRaw(), y1 = box.Max.Y.ToRaw();
            return [new(x0, y0), new(x1 + 1, y0), new(x1 + 1, y1 + 1), new(x0, y1 + 1)];
        }
    }

    private Dictionary<object, (CoordRect Box, int Layer, string Key)> Copper()
    {
        var state = new Dictionary<object, (CoordRect, int, string)>(ReferenceEqualityComparer.Instance);
        static CoordRect Box(CoordPoint a, CoordPoint b, Coord grow)
        {
            var g = grow.ToRaw();
            return new CoordRect(new CoordPoint(Coord.FromRaw(Math.Min(a.X.ToRaw(), b.X.ToRaw()) - g), Coord.FromRaw(Math.Min(a.Y.ToRaw(), b.Y.ToRaw()) - g)),
                new CoordPoint(Coord.FromRaw(Math.Max(a.X.ToRaw(), b.X.ToRaw()) + g), Coord.FromRaw(Math.Max(a.Y.ToRaw(), b.Y.ToRaw()) + g)));
        }
        foreach (var t in _board.Tracks) state[t] = (Box(t.Start, t.End, t.Width / 2), t.Layer, $"{t.Start.X.ToRaw()} {t.Start.Y.ToRaw()} {t.End.X.ToRaw()} {t.End.Y.ToRaw()} {t.Width.ToRaw()} {t.NetName}");
        foreach (var c in _board.Arcs) state[c] = (Box(c.Center, c.Center, c.Radius + c.Width / 2), c.Layer, $"{c.Center.X.ToRaw()} {c.Center.Y.ToRaw()} {c.Radius.ToRaw()} {c.StartAngle.ToString("R", CultureInfo.InvariantCulture)} {c.EndAngle.ToString("R", CultureInfo.InvariantCulture)} {c.Width.ToRaw()} {c.NetName}");
        foreach (var v in _board.Vias) state[v] = (Box(v.Location, v.Location, v.Diameter / 2), -1, $"{v.Location.X.ToRaw()} {v.Location.Y.ToRaw()} {v.Diameter.ToRaw()} {v.HoleSize.ToRaw()} {v.NetName}");
        foreach (var p in _board.Pads) state[p] = (Box(p.Location, p.Location, Coord.FromRaw((int)(double.Hypot(p.Size.X.ToRaw(), p.Size.Y.ToRaw()) / 2))), p.HoleSize > Coord.Zero ? -1 : p.Layer, $"{p.Location.X.ToRaw()} {p.Location.Y.ToRaw()} {p.Rotation.ToString("R", CultureInfo.InvariantCulture)} {p.Layer} {p.NetName}");
        return state;
    }

    private Dictionary<object, string> Zones() => _board.Zones.ToDictionary(z => (object)z, z => $"{z.NetName} {string.Join(",", z.Layers)} {z.PourOrder} {string.Join(" ", z.Outline.Select(e => $"{e.Start.X.ToRaw()},{e.Start.Y.ToRaw()}"))}", (IEqualityComparer<object>)ReferenceEqualityComparer.Instance);

    private static CoordRect BoxOf(IPcbZone zone)
    {
        var ring = zone.Outline.Count == 0 ? [default] : LayoutBoard.Flatten(zone.Outline);
        return new CoordRect(new Pt(ring.Min(p => p.X), ring.Min(p => p.Y)).ToCoordPoint(), new Pt(ring.Max(p => p.X), ring.Max(p => p.Y)).ToCoordPoint());
    }

    // Nets and rules.

    public string PadNet(EditArguments a)
    {
        var (pad, net) = (a.Pad(a.Text("pad")), a.Net("net"));
        var was = pad.NetName;
        pad.NetName = net;
        Changed();
        return $"{a.Text("pad")} from {was ?? "no net"} to {net}";
    }

    public string Rules(EditArguments a)
    {
        if (_intent is null) throw new EditException("no schematics were given to make rules of");
        var volts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (a.Has("volts")) foreach (var name in a.Inner("volts").FieldNames) volts[a.NetNamed(name)] = a.Inner("volts").Number(name);
        var parts = a.Has("parts") ? a.Inner("parts").FieldNames.ToDictionary(p => p, p => a.Inner("parts").Text(p), StringComparer.OrdinalIgnoreCase) : [];
        RulePlan plan;
        try
        {
            plan = RulePlan.Make(_board, _intent, new RulePlanOptions
            {
                Voltages = a.Flag("voltages", true), Interfaces = a.Flag("interfaces", true), PartInterfaces = parts,
                Library = a.Has("library") ? InterfaceLibrary.Read(a.Raw("library"), InterfaceLibrary.Default) : null, Narrowest = a.MmOr("narrowest"), LayerUses = _uses, Volts = volts, Replace = a.Flag("replace", false),
            });
        }
        catch (Exception x) when (x is ArgumentException or FormatException) { throw new EditException(char.ToLowerInvariant(x.Message[0]) + x.Message[1..].TrimEnd('.')); }
        Notes.AddRange(plan.Interfaces.Select(i => i.ToString()));
        Notes.AddRange(plan.Rules.Concat(plan.Changed).Select(r => $"{r.Name}: {BoardReport.InWords(r)}{(r.Comment is { } why ? $". {why}" : "")}"));
        Notes.AddRange(plan.Remarks.Select(r => $"{r.Subject}: {r.Message}"));
        Notes.AddRange(plan.Apply(_board).Select(r => $"left out, as the board's format cannot state it: {r}"));
        Changed();
        return plan.IsDone ? "the board has all the rules its schematics ask for" : $"{plan.Rules.Count} rules added and {plan.Changed.Count} changed, with {plan.Classes.Count} classes, {plan.Pairs.Count} pairs and {plan.SignalPaths.Count} signal paths";
    }

    public string Rule(EditArguments a)
    {
        var name = a.Text("name");
        var rules = _board.DesignRules.Where(r => Same(r.Name, name)).ToList();
        if (rules.Count == 0) throw new EditException($"the board has no rule {name}; it has {string.Join(", ", _board.DesignRules.Where(r => r.Constraint is not PcbRuleConstraint.Other).Select(r => r.Name))}");
        foreach (var rule in rules)
            if (Limit(a, rule.Constraint) is { } limit)
            {
                _board.ChangeDesignRule(rule.Name, limit);
                Changed();
                return $"{rule.Name}";
            }
        throw new EditException($"{name} is a rule for {string.Join(", ", rules.Select(r => r.Constraint.GetType().Name))}, and none of the fields given is its limit");
    }

    private static readonly PcbScopeTest[] Coppers = [PcbScopeTest.Track, PcbScopeTest.Arc, PcbScopeTest.SmdPad, PcbScopeTest.ThroughHolePad, PcbScopeTest.Via, PcbScopeTest.Fill, PcbScopeTest.Zone, PcbScopeTest.Region, PcbScopeTest.Text];
    private static bool IsOfHoles(PcbRuleConstraint.KindClearance k) => k.First == PcbScopeTest.Hole || k.Second == PcbScopeTest.Hole;

    // A rule's limit with what an edit says of it; null when that is nothing.
    private static PcbRuleConstraint? Limit(EditArguments a, PcbRuleConstraint c) => c switch
    {
        PcbRuleConstraint.Clearance x when a.Has("clearance") || a.Has("holeToCopper") => x with
        {
            Gap = a.MmOr("clearance") ?? x.Gap,
            ByKind = a.Has("holeToCopper") ? [.. x.ByKind.Where(k => !IsOfHoles(k)), .. a.Mm("holeToCopper") is var gap && gap > Coord.Zero ? Coppers.Select(k => new PcbRuleConstraint.KindClearance(k, PcbScopeTest.Hole, gap)) : []] : x.ByKind,
        },
        PcbRuleConstraint.EdgeClearance x when a.Has("clearance") => x with { Gap = a.Mm("clearance") },
        PcbRuleConstraint.HoleToHole x when a.Has("clearance") => x with { Gap = a.Mm("clearance") },
        PcbRuleConstraint.ComponentClearance x when a.Has("clearance") => x with { Gap = a.Mm("clearance") },
        PcbRuleConstraint.TrackWidth x when a.Has("width") => x with { Width = a.Range("width") },
        PcbRuleConstraint.ViaSize x when a.Has("diameter") || a.Has("hole") => new PcbRuleConstraint.ViaSize(a.Has("diameter") ? a.Range("diameter") : x.Diameter, a.Has("hole") ? a.Range("hole") : x.Hole),
        PcbRuleConstraint.PairGap x when a.Has("gap") || a.Has("uncoupled") => x with { Gap = a.Has("gap") ? a.Range("gap") : x.Gap, MaxUncoupledLength = a.MmOr("uncoupled") ?? x.MaxUncoupledLength },
        PcbRuleConstraint.MatchedLength x when a.Has("tolerance") || a.Has("delay") => x with { Tolerance = a.MmOr("tolerance") ?? x.Tolerance, DelayTolerance = a.Has("delay") ? a.Number("delay") : a.Has("tolerance") ? null : x.DelayTolerance },
        PcbRuleConstraint.Length when a.Has("length") && a.Numbers("length", 2) is var l => new PcbRuleConstraint.Length(Coord.FromMm(l[0]), Coord.FromMm(l[1])),
        _ => null,
    };

    public string AddRule(EditArguments a)
    {
        var name = a.Text("name");
        if (_board.DesignRules.Any(r => Same(r.Name, name))) throw new EditException($"the board has a rule {name} already");
        PcbRuleScope scope = new PcbRuleScope.All();
        if (a.Has("class")) scope = new PcbRuleScope.Test(PcbScopeTest.NetClass, _board.Classes.FirstOrDefault(c => c.Kind == PcbClassKind.Net && Same(c.Name, a.Text("class")))?.Name ?? throw new EditException($"the board has no net class {a.Text("class")}"));
        else if (a.Has("nets")) scope = a.Nets("nets").Select(n => (PcbRuleScope)new PcbRuleScope.Test(PcbScopeTest.Net, n)).Aggregate((x, y) => new PcbRuleScope.Or(x, y));
        if (a.Has("holeToCopper") && !a.Has("clearance")) throw new EditException("\"holeToCopper\" is part of a rule for clearance: give \"clearance\" too");
        if (a.Has("diameter") != a.Has("hole")) throw new EditException("a rule for vias needs both \"diameter\" and \"hole\"");
        var kinds = new PcbRuleConstraint[] { new PcbRuleConstraint.ViaSize(default, default), new PcbRuleConstraint.Clearance(default), new PcbRuleConstraint.TrackWidth(default), new PcbRuleConstraint.MatchedLength(default) { BetweenPairs = true }, new PcbRuleConstraint.Length(default, default) }.Select(c => Limit(a, c)).OfType<PcbRuleConstraint>().ToList();
        if (kinds.Count != 1) throw new EditException("it needs one of \"clearance\", \"width\", \"diameter\" with \"hole\", \"tolerance\", \"delay\" and \"length\"");
        // It goes before the board's own rule: what that keeps from holes would be lost for these nets.
        if (kinds[0] is PcbRuleConstraint.Clearance { ByKind.Count: 0 } mine && !a.Has("holeToCopper")
            && _board.DesignRules.Where(r => r is { Enabled: true, Constraint: PcbRuleConstraint.Clearance }).OrderByDescending(r => r.Priority).FirstOrDefault(r => ((PcbRuleConstraint.Clearance)r.Constraint).ByKind.Any(IsOfHoles)) is { } general)
        {
            kinds[0] = mine with { ByKind = ((PcbRuleConstraint.Clearance)general.Constraint).ByKind.Where(IsOfHoles).ToList() };
            Notes.Add($"it keeps copper as far from holes as rule {general.Name} does; \"holeToCopper\" gives it another distance");
        }
        _board.AddDesignRule(new PcbDesignRule(name, kinds[0], scope) { Priority = (int)(a.NumberOr("priority") ?? 1) });
        Changed();
        return name;
    }

    public string RemoveRule(EditArguments a)
    {
        if (!_board.RemoveDesignRule(a.Text("name"))) throw new EditException($"the board has no rule {a.Text("name")}");
        Changed();
        return a.Text("name");
    }

    // Words.

    private string At(CoordPoint p) => BoardReport.Place(p, _board.Origin);
    private string Name(int layer) => _copper.FirstOrDefault(l => l.Id == layer)?.Name ?? $"layer {layer}";
    private static string Mm(double raw) => (raw / Millimetre).ToString("0.###", CultureInfo.InvariantCulture);
    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static string? NetOf(object o) => o switch { IPcbTrack t => t.NetName, IPcbArc a => a.NetName, IPcbVia v => v.NetName, _ => null };
    private static string Tally(IEnumerable<object> objects) => objects.ToList() is var all ? $"{all.Count(o => o is IPcbTrack or IPcbArc)} tracks and {all.Count(o => o is IPcbVia)} vias" : "";

    private static string List(IEnumerable<string?> names)
    {
        var all = names.Select(n => n ?? "no net").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return string.Join(", ", all.Take(12)) + (all.Count > 12 ? $" and {all.Count - 12} more" : "");
    }

    private string Words(ProbeHit h) => $"{Mm(h.Gap.ToRaw())} mm from {h.Description} on {Name(h.Layer)}, not {Mm(h.Required.ToRaw())}{(h.Rule is null ? "" : $" ({h.Rule})")}";
    private void NoteHits(IReadOnlyList<ProbeHit> hits, string where) => Notes.AddRange(hits.Select(h => $"{where} it is {Words(h)}").Distinct());

    // A probe that follows the edits, so that the board need not be read again for each.
    private sealed class Probe(IPcbDocument board)
    {
        private readonly ClearanceProbe _probe = new(board);
        private readonly HashSet<object> _gone = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<object, object> _standIns = new(ReferenceEqualityComparer.Instance);

        public BoardRules Rules => _probe.Rules;
        public IReadOnlyList<ProbeHit> Track(CoordPoint from, CoordPoint to, Coord width, int layer, string? net) => Left(_probe.Track(from, to, width, layer, net));
        public IReadOnlyList<ProbeHit> Via(CoordPoint at, Coord diameter, Coord hole, string? net) => Left(_probe.Via(at, diameter, hole, net));
        private List<ProbeHit> Left(IReadOnlyList<ProbeHit> hits) => hits.Where(h => h.Object is null || !_gone.Contains(h.Object)).ToList();

        public IEnumerable<CopperShape> Touching(CopperShape shape) => _probe.Board.Index.Near(shape, 1).Where(s => !_gone.Contains(s.Source) && CopperShape.Gap(shape, s, 1).Gap <= s.Slack).ToList();

        public void Drop(object o) => _gone.Add(_standIns.Remove(o, out var standIn) ? standIn : o);

        // Takes an object as it is now.
        public void Put(object o)
        {
            switch (o)
            {
                case IPcbTrack t:
                    var track = new RoutedTrack(t.NetName ?? "", t.Layer, t.Start, t.End, t.Width);
                    _probe.Add(track);
                    _standIns[o] = track;
                    break;
                case IPcbVia v:
                    var via = new RoutedVia(v.NetName ?? "", v.Location, v.Diameter, v.HoleSize, v.StartLayer, v.EndLayer);
                    _probe.Add(via);
                    _standIns[o] = via;
                    break;
            }
        }
    }
}
