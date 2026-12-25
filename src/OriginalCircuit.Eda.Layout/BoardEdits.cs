using System.Globalization;
using System.Text.Json;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>A kind of edit.</summary>
/// <param name="Name">What an edit's "do" says for it.</param>
/// <param name="Fields">Its fields, those that may be left out with a question mark.</param>
/// <param name="Summary">What it does.</param>
public sealed record EditOperation(string Name, string Fields, string Summary);

/// <summary>What one edit did.</summary>
/// <param name="Number">Its place in the list, from 1.</param>
/// <param name="Operation">What it was to do.</param>
/// <param name="Done">Whether it was done.</param>
/// <param name="Message">What it did, or why it could not.</param>
/// <param name="Notes">What to know about it: what is now too near what, and where there would be room.</param>
public sealed record EditOutcome(int Number, string Operation, bool Done, string Message, IReadOnlyList<string> Notes);

/// <summary>What a list of edits did to a board.</summary>
/// <param name="Edits">The edits that were tried: all of them, or up to the first that could not be done.</param>
/// <param name="Change">The board before and after; null when an edit could not be done.</param>
public sealed record EditRun(IReadOnlyList<EditOutcome> Edits, BoardComparison? Change)
{
    /// <summary>Whether every edit was done.</summary>
    public bool IsComplete => Change is not null;

    /// <summary>The run in words: each edit, then what changed.</summary>
    /// <param name="each">How many of anything to list.</param>
    /// <returns>The text.</returns>
    public string ToText(int each = 12)
    {
        var text = new System.Text.StringBuilder();
        foreach (var e in Edits)
        {
            text.AppendLine($"{e.Number}. {e.Operation}: {(e.Done ? "" : "NOT DONE: ")}{e.Message}");
            foreach (var n in e.Notes.Take(each)) text.AppendLine($"   - {n}");
            if (e.Notes.Count > each) text.AppendLine($"   - … and {e.Notes.Count - each} more");
        }
        text.AppendLine();
        text.Append(Change is null ? "The list was not finished, so the board is not to be used." + Environment.NewLine : Change.ToText(each));
        return text.ToString();
    }
}

/// <summary>
/// A list of edits to a board, as JSON: parts to move, tracks and vias to lay and take up, routing, tuning, pouring. Running it
/// tells what each edit did and whether the board is better for it. Try it on a board opened for the purpose, and keep that
/// board only if it is.
/// </summary>
public sealed class BoardEdits
{
    private sealed record Operation(string Name, string Fields, string Summary, Func<EditRunner, EditArguments, string> Do);

    private static readonly Operation[] Table =
    [
        new("move", "part to? by? rotation? turn? side? fit?", "Moves a part: \"to\" a place or \"by\" [dx, dy], to a \"rotation\" or by a \"turn\", to the \"side\" top or bottom. \"fit\": 2 takes the nearest place within 2 mm where it hits nothing.", (r, a) => r.Move(a)),
        new("beside", "part of way gap? lineUp? rotation? side?", "Puts a part beside another, courtyard to courtyard. \"way\": left, right, up, down. \"lineUp\": middles, lowEdges, highEdges, origins.", (r, a) => r.Beside(a)),
        new("padAt", "part pad to axis?", "Moves a part so that one of its pads is at a place, or in line with it: \"axis\" x, y or both.", (r, a) => r.PadAt(a)),
        new("moveGroup", "parts by? turn? about? copper?", "Moves parts as a block, with the tracks and vias that join only them.", (r, a) => r.MoveGroup(a)),
        new("place", "parts? within? far? leastGain? turn? swap? blocks? seconds?", "Finds better places for parts, before routing: small parts by the pins they are drawn at, what is in the way of routing, chips turned the wrong way. \"parts\": only these. Locked parts stay, and unless named so do connectors and the like. Tracks stay behind: repair or route next.", (r, a) => r.Place(a)),
        new("copyChannel", "from to? anchor? at? parts? routing? zones?", "Lays channels out like the one named: parts, routing and local zones. \"to\": all others of its kind when left out. \"at\": {\"DRV2\": [x, y]} places a channel's anchor part.", (r, a) => r.CopyChannel(a)),
        new("track", "points layer net? width?", "Lays a track through two places or more, on the net of what is at either end or the one named, as wide as its rule prefers.", (r, a) => r.Track(a)),
        new("via", "at net? diameter? hole? fit? cover?", "Adds a via. \"fit\": 0.5 takes the nearest place within 0.5 mm that is clear. Solder mask covers it as the board's rules say, unless \"cover\" says otherwise: true, false, top or bottom.", (r, a) => r.Via(a)),
        new("moveVia", "at net? to? by? fit?", "Moves the via at a place. The tracks that end on it follow, and end on its centre.", (r, a) => r.MoveVia(a)),
        new("delete", "nets? area? layers? kinds? at? touching?", "Takes up tracks, arcs and vias (\"kinds\"): of nets, wholly in an area (or \"touching\" it), or the one at a place.", (r, a) => r.Delete(a)),
        new("deadEnds", "nets?", "Takes up the tracks and vias that lead nowhere, and cuts tracks that go on past the last thing they join back to there. Zones that have to be are poured first, as a track may end on one.", (r, a) => r.DeadEnds(a)),
        new("power", "nets? width? flood? replace?", "Gives grounds, supplies and the loops of converters their copper, before routing: layers of ground, supplies dividing theirs, areas at the parts of a loop. What has zones is left as it is, unless \"replace\" takes them away first.", (r, a) => r.Power(a)),
        new("repair", "nets? pairs? route? local?", "Leads tracks that clash round what is in their way, as after a via was set or parts have moved, and leaves the rest of their nets. Where there is no such way, and for pairs, it takes up the connection and routes it again; \"local\": false does that for all. \"route\": false only takes up.", (r, a) => r.Repair(a)),
        new("unroute", "nets?", "Takes up the tracks, arcs and vias of nets, or of all: all but the vias under large pads, which lead heat.", (r, a) => r.Unroute(a)),
        new("route", "nets? layers? makeWay? replace? seconds? grid? viaCost? rounds? viaInPad? supplyWidth? finish?", "Routes what is open. \"replace\" takes the nets' routing up first; \"makeWay\" lets other routing be moved. \"viaInPad\": never, lastResort or, for boards made with filled and capped vias, freely. \"finish\": true does what \"finish\" does afterwards.", (r, a) => r.Route(a)),
        new("keepOut", "area? layers? nets? except? cost?", "Keeps nets out of an area, or off whole layers, in all routing further down the list: those in \"nets\", or all but those in \"except\". \"cost\": 5 only makes tracks in the area as many times as dear.", (r, a) => r.KeepOut(a)),
        new("bus", "nets path? layers? corridor? lanes? viaInPad? makeWay? replace? seconds? viaCost? rounds?", "Lays nets from one place to another as even lanes with bends one within the other, along a \"path\" of places when one is given, in a strip \"corridor\" mm wide. What has no lane is routed net by net, as all are with \"lanes\": false.", (r, a) => r.Bus(a)),
        new("fanOut", "parts reach?", "Gives inner pads and supply pads of large parts a via each.", (r, a) => r.FanOut(a)),
        new("stitch", "area? net? pad? pitch? count? diameter? hole? touchPads? cover?", "Joins a net's layers with vias, over an area or under a pad. \"cover\": as for a via.", (r, a) => r.Stitch(a)),
        new("returnVias", "nets? within? cover?", "Adds ground vias beside signals that change to a layer with another reference. \"cover\": as for a via.", (r, a) => r.ReturnVias(a)),
        new("finish", "nets? returnVias? lengths?", "Finishes what is routed: ground vias beside fast signals that change layers, then lengths to the matched length rules. Either can be left out with false.", (r, a) => r.Finish(a)),
        new("round", "nets radius?", "Makes the corners of nets' tracks into arcs, of three times the track's width unless \"radius\" says otherwise, or less where there is no room.", (r, a) => r.Round(a)),
        new("fence", "nets net? pitch? frequency? gap? diameter? hole? cutSupplies? cover?", "Sets ground vias along both sides of nets' tracks (a pair's on its outside, and past the folds of a line made longer), \"pitch\" mm apart or close enough for a \"frequency\" in GHz (10 when neither is given). \"cover\": as for a via.", (r, a) => r.Fence(a)),
        new("tune", "nets? pairs? tolerance? delay? target? amplitude? gap? corners?", "Lengthens nets or pairs to match, within \"tolerance\" mm or \"delay\" ps; with neither, everything to its matched length rules.", (r, a) => r.Tune(a)),
        new("zone", "net layer outline name? order? like?", "Adds a zone. \"like\" names one whose settings it gets.", (r, a) => r.Zone(a)),
        new("changeZone", "name outline? net? layer? order?", "Gives a zone another edge, net, layer or pour order.", (r, a) => r.ChangeZone(a)),
        new("deleteZone", "name", "Removes a zone and its copper.", (r, a) => r.DeleteZone(a)),
        new("pour", "zones? all?", "Pours the zones the edits have touched, those named, or \"all\". What has been touched is poured at the end in any case.", (r, a) => r.PourZones(a)),
        new("padNet", "pad net", "Puts a pad on another net. The schematic has to follow.", (r, a) => r.PadNet(a)),
        new("rules", "voltages? volts? interfaces? parts? library? narrowest? replace?", "Gives the board the design rules its schematics ask for: clearances for the voltages of nets, and impedances, matched lengths, pairs and signal paths for the interfaces its parts have, such as DDR3, USB or HDMI. \"volts\": {\"VBATT\": 50} and \"parts\": {\"J5\": \"USB3\", \"IC2\": \"none\"} tell what they do not; \"library\": [{\"name\": \"DDR3\", \"limits\": {\"single\": {\"ohms\": 45}}}] changes what an interface asks, or adds one; \"narrowest\" is the least track in mm to work out for an impedance. Rules the board has stay as they are, unless \"replace\" gives those of the same name what they would have now.", (r, a) => r.Rules(a)),
        new("rule", "name clearance? holeToCopper? width? diameter? hole? gap? tolerance? delay? length? uncoupled?", "Changes a design rule's limit. Widths, gaps, vias' diameters and holes, and lengths are [least, usual, most] or [least, most].", (r, a) => r.Rule(a)),
        new("addRule", "name nets? class? clearance? holeToCopper? width? diameter? hole? tolerance? delay? length? priority?", "Adds a design rule for nets, a net class or everything.", (r, a) => r.AddRule(a)),
        new("removeRule", "name", "Removes a design rule.", (r, a) => r.RemoveRule(a)),
    ];

    /// <summary>The kinds of edit there are.</summary>
    public static IReadOnlyList<EditOperation> Operations { get; } = Table.Select(o => new EditOperation(o.Name, o.Fields, o.Summary)).ToList();

    private readonly List<(Operation Operation, JsonElement Json)> _edits = [];
    private bool _pour = true;
    private JsonElement? _uses;       // the list itself, when it tells what layers are for
    private Dictionary<string, double>? _loads;

    private BoardEdits()
    {
    }

    /// <summary>What to measure besides, as the list says.</summary>
    public ReportOptions Report { get; private set; } = new();

    /// <summary>How many edits there are.</summary>
    public int Count => _edits.Count;

    /// <summary>
    /// Reads a list: an array of edits, each an object with a "do" and its fields, or an object with "edits" and, if wanted,
    /// "currents" (amperes by net, to be checked, and for how wide supplies are), "loads" (amperes that parts draw, as "IC5.VDD", where
    /// the schematics do not state them), "layerUses" (what copper layers are for, where their
    /// names do not tell: signal, highSpeed, ground or power) and "pour": false (to leave touched zones unpoured).
    /// </summary>
    /// <param name="json">The text. Comments are allowed.</param>
    /// <returns>The list.</returns>
    /// <exception cref="EditException">The text is no such list, or an edit is unknown or has a field it cannot have.</exception>
    public static BoardEdits Parse(string json)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            root = document.RootElement.Clone();
        }
        catch (JsonException e)
        {
            throw new EditException($"The list is not JSON: {e.Message}");
        }
        var result = new BoardEdits();
        var list = root;
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in root.EnumerateObject())
                switch (p.Name)
                {
                    case "edits": break;
                    case "currents" when p.Value.ValueKind == JsonValueKind.Object && p.Value.EnumerateObject().All(c => c.Value.ValueKind == JsonValueKind.Number):
                        result.Report = new ReportOptions { Currents = p.Value.EnumerateObject().ToDictionary(c => c.Name, c => c.Value.GetDouble(), StringComparer.OrdinalIgnoreCase) };
                        break;
                    case "loads" when p.Value.ValueKind == JsonValueKind.Object && p.Value.EnumerateObject().All(c => c.Value.ValueKind == JsonValueKind.Number):
                        result._loads = p.Value.EnumerateObject().ToDictionary(c => c.Name, c => c.Value.GetDouble(), StringComparer.OrdinalIgnoreCase);
                        break;
                    case "layerUses" when p.Value.ValueKind == JsonValueKind.Object: result._uses = root; break;
                    case "pour" when p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False: result._pour = p.Value.GetBoolean(); break;
                    default: throw new EditException($"\"{p.Name}\" is not understood: a list has \"edits\", \"currents\" ({{\"5V\": 3}}), \"loads\" ({{\"IC5.VDD\": 0.5}}), \"layerUses\" ({{\"L2\": \"ground\"}}) and \"pour\" (true or false)");
                }
            list = root.TryGetProperty("edits", out var edits) ? edits : throw new EditException("The list has no \"edits\"");
        }
        if (list.ValueKind != JsonValueKind.Array) throw new EditException("The edits are to be a list");
        foreach (var e in list.EnumerateArray())
        {
            var number = result._edits.Count + 1;
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("do", out var name) || name.ValueKind != JsonValueKind.String) throw new EditException($"Edit {number} has no \"do\"");
            var operation = Table.FirstOrDefault(o => string.Equals(o.Name, name.GetString(), StringComparison.OrdinalIgnoreCase))
                ?? throw new EditException($"Edit {number}: there is no \"{name.GetString()}\"; there are {string.Join(", ", Table.Select(o => o.Name))}");
            var fields = operation.Fields.Split(' ');
            foreach (var p in e.EnumerateObject())
                if (p.Name is not ("do" or "note") && !fields.Any(f => f.TrimEnd('?') == p.Name)) throw new EditException($"Edit {number} ({operation.Name}) has no field \"{p.Name}\"; it has {string.Join(", ", fields)}");
            foreach (var f in fields.Where(f => !f.EndsWith('?')))
                if (!e.TryGetProperty(f, out _)) throw new EditException($"Edit {number} ({operation.Name}) needs \"{f}\"");
            result._edits.Add((operation, e));
        }
        return result;
    }

    /// <summary>
    /// Carries the edits out on a board, one after another, and measures it before and after. It stops at the first that cannot
    /// be done; the board is then half changed and not to be kept.
    /// </summary>
    /// <param name="board">The board.</param>
    /// <param name="pour">Pours the zones given, in that order, in place of their earlier copper: the format's library does that. Null when it cannot.</param>
    /// <param name="intent">What the schematics tell, for "place", "power" and "route", and of what parts draw; null when there are none.</param>
    /// <param name="cancellationToken">Stops the work.</param>
    /// <returns>What was done, and what it made better and worse.</returns>
    /// <exception cref="EditException">The list tells what a layer is for, or what a net carries, that the board does not have.</exception>
    public EditRun Run(IPcbDocument board, Action<IReadOnlyList<IPcbZone>>? pour = null, DesignIntent? intent = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(board);
        if (Report.WrongCurrent(board) is { } wrong) throw new EditException(wrong);
        var report = Report;
        if (intent is null && _loads is not null) throw new EditException("\"loads\" are of parts in the schematics, and no schematics are given");
        if (intent is not null)
            try { report = Report with { Supplies = PowerTree.Read(intent, new PowerTreeOptions { Loads = _loads ?? [] }).On(board) }; }
            catch (ArgumentException e) { throw new EditException(e.Message); }
        var before = BoardReport.Of(board, report);
        var runner = new EditRunner(board, pour, intent, report, _uses is { } told ? new EditArguments(told, board).LayerUses("layerUses") : null, cancellationToken);
        var done = new List<EditOutcome>();
        foreach (var (operation, json) in _edits)
        {
            cancellationToken.ThrowIfCancellationRequested();
            runner.Notes.Clear();
            try
            {
                var message = operation.Do(runner, new EditArguments(json, board));
                done.Add(new EditOutcome(done.Count + 1, operation.Name, true, message, runner.Notes.ToList()));
            }
            catch (Exception e) when (e is EditException or ArgumentException or NotSupportedException or InvalidOperationException)
            {
                done.Add(new EditOutcome(done.Count + 1, operation.Name, false, e.Message, runner.Notes.ToList()));
                return new EditRun(done, null);
            }
        }
        runner.Notes.Clear();
        if (_pour && runner.PourTouched() is { } poured) done.Add(new EditOutcome(done.Count + 1, "pour", true, poured, runner.Notes.ToList()));
        return new EditRun(done, BoardComparison.Between(before, BoardReport.Of(board, report)));
    }
}
