using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Layout;
using OriginalCircuit.Eda.Layout.Cli;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

const string Usage = """
    eda-layout: checks boards and edits them from a list.

      eda-layout check <board> [--against <earlier board>]   What is wrong with it, or what has changed
      eda-layout try <board> <edits.json>                    What a list of edits would do; saves nothing
      eda-layout apply <board> <edits.json> --out <board>    Does it, and saves the board if it is no worse
      eda-layout review <board>                              How well it is routed: returns, pairs, supplies, detours
      eda-layout plan <board>                                Where its nets would run, and where there is no room
      eda-layout intent <project>                            What the schematics tell of how parts belong together
      eda-layout rules <board> --project <project>           The design rules its schematics ask for and it lacks
      eda-layout currents <project>                          What flows in its supplies, by what the parts state that they draw
      eda-layout show <board> --net|--part|--area|--at <x>   What is there: nets, parts, or copper in [x1,y1,x2,y2] or round x,y
      eda-layout draw <board> --out <folder or .png>         Pictures of it, zones and all, to see whether it looks right
      eda-layout channels <board>                            The parts of the design that are there several times
      eda-layout ops                                         The edits there are, and their fields

      --project <p>     (check, try, apply, plan) The project with the schematics, by which parts are placed and power is laid out,
                        and which state what parts draw
      --afresh          (plan) As though nothing were routed yet, and not only what is open
      --json            The result as JSON
      --each <n>        How many of anything to list (12)
      --currents <l>    Currents to check the copper for, in amperes: 5V=3,12V=1.5
      --loads <l>       (check, currents) What parts draw, in amperes, where the schematics do not state it: IC5.VDD=0.5,J3=2
      --volts <l>       (check, currents, rules) Voltages the schematics do not give: VBATT=50
      --parts <l>       (rules) What is at parts whose pins do not tell it: J5=USB3,IC2=none
      --library <f>     (rules) Interfaces to know besides those there are, a JSON file
      --narrowest <mm>  (rules) The least track to work out for an impedance (0.1)
      --anyway          (apply) Save although something is worse
      --force           (apply, draw) Write over a file that is there
      --layers <l>      (draw) Only these, such as top,L3; a folder gets a picture of each, a .png all of them in one
      --area <a>        (draw) Only this part of the board, x1,y1,x2,y2
      --net <n>         (draw) These nets bright and the others dim, such as USB_*,VBUS
      --problems        (draw) Mark what check finds
      --scale <s>       (draw) Pixels to a millimetre

    <edits.json> may be - for standard input. Places are in millimetres from the board's origin.
    It ends with 0 when all is well, 1 when a board has errors, is worse or an edit could not be done, and 2 when it was called wrongly.
    """;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.OutputEncoding = System.Text.Encoding.UTF8;
try
{
    var a = new Arguments(args);
    return a.Command switch
    {
        "check" => await Check(a),
        "try" => await Edit(a, false),
        "apply" => await Edit(a, true),
        "review" => await Review(a),
        "plan" => await Plan(a),
        "intent" => await Intent(a),
        "rules" => await Rules(a),
        "currents" => await Flows(a),
        "show" => await Show(a),
        "draw" => await Pictures.Draw(a),
        "channels" => await Channels(a),
        "ops" => Operations(a),
        "" or "help" => Say(Usage, 0),
        var other => throw new UsageException($"there is no command {other}"),
    };
}
catch (Exception e) when (e is UsageException or EditException)
{
    Console.Error.WriteLine($"{e.Message}{(e is UsageException ? ". Run eda-layout with nothing after it for help." : "")}");
    return 2;
}
catch (Exception e) when (e is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(e.Message);
    return 2;
}

static int Say(string text, int code)
{
    Console.WriteLine(text);
    return code;
}

static async Task<int> Check(Arguments a)
{
    a.Allow(1, "against", "json", "each", "currents", "project", "loads", "volts");
    var options = new ReportOptions { Currents = a.Currents() };
    if (a.Value("project") is null && (a.Has("loads") || a.Has("volts"))) throw new UsageException("--loads and --volts need --project, the schematics the parts are in");
    var tree = a.Value("project") is { } project ? await Tree(a, project) : null;
    var file = await BoardFile.Open(a.Files[0]);
    if (tree is not null) options = options with { Supplies = tree.On(file.Board) };
    foreach (var p in file.Problems) Console.Error.WriteLine(p);
    if (options.WrongCurrent(file.Board) is { } wrong) throw new UsageException(wrong);
    var report = BoardReport.Of(file.Board, options);
    if (a.Value("against") is not { } earlier) return Say(a.Json ? Json.Of(Json.Report(report)) : report.ToText(a.Each), report.Errors > 0 ? 1 : 0);
    var change = BoardComparison.Between(BoardReport.Of((await BoardFile.Open(earlier)).Board, options), report);
    return Say(a.Json ? Json.Of(Json.Change(change)) : change.ToText(a.Each), change.Verdict is Verdict.Worse or Verdict.Mixed ? 1 : 0);
}

static async Task<int> Edit(Arguments a, bool save)
{
    if (save) a.Allow(2, "json", "each", "project", "out", "anyway", "force"); else a.Allow(2, "json", "each", "project");
    var to = save ? Path.GetFullPath(a.Value("out") ?? throw new UsageException("apply needs --out, the file to save to")) : null;
    if (to is not null && !a.Has("force") && File.Exists(to)) throw new UsageException($"{to} is there already: --force writes over it");
    if (to is not null && !Directory.Exists(Path.GetDirectoryName(to))) throw new UsageException($"there is no folder {Path.GetDirectoryName(to)}");
    if (a.Files[1] != "-" && !File.Exists(a.Files[1])) throw new FileNotFoundException($"There is no file {a.Files[1]}");
    var edits = BoardEdits.Parse(a.Files[1] == "-" ? await Console.In.ReadToEndAsync() : await File.ReadAllTextAsync(a.Files[1]));   // before the board, as it is quick
    var file = await BoardFile.Open(a.Files[0]);
    foreach (var p in file.Problems) Console.Error.WriteLine(p);
    var intent = a.Value("project") is { } project ? await BoardFile.Intent(project) : null;
    var clock = Stopwatch.StartNew();
    var run = edits.Run(file.Board, file.Pour, intent);

    var worse = run.Change?.Verdict is Verdict.Worse or Verdict.Mixed;
    var saved = false;
    if (to is not null && run.IsComplete && (!worse || a.Has("anyway")))
    {
        // Beside its place first, so that a board half written never stands there.
        var part = Path.Combine(Path.GetDirectoryName(to)!, $".{Path.GetFileName(to)}.{Environment.ProcessId}.part");
        try
        {
            await file.Save(part);
            File.Move(part, to, true);
            saved = true;
        }
        finally
        {
            File.Delete(part);
        }
    }
    var state = !save ? "Nothing was saved: this was a try." : saved ? $"Saved to {to}" : !run.IsComplete ? "Not saved: an edit could not be done." : "Not saved, as something is worse: --anyway saves it all the same.";
    if (a.Json) Say(Json.Of(new { Complete = run.IsComplete, Saved = saved ? to : null, Seconds = Math.Round(clock.Elapsed.TotalSeconds, 1), run.Edits, Change = run.Change is { } c ? Json.Change(c) : null }), 0);
    else Say(run.ToText(a.Each) + state, 0);
    return !run.IsComplete || worse ? 1 : 0;
}

static async Task<int> Review(Arguments a)
{
    a.Allow(1, "json", "each");
    var review = RoutingReview.Of((await BoardFile.Open(a.Files[0])).Board);
    return Say(a.Json ? Json.Of(new { FastNets = review.FastNets.Select(n => new { n.Net, Length = Json.Mm(n.Length), n.Vias }), Remarks = review.Remarks.Select(r => new { r.Kind, r.Subject, Amount = Math.Round(r.Amount, 3), r.Message }) }) : review.ToText(a.Each), 0);
}

static async Task<int> Plan(Arguments a)
{
    a.Allow(1, "json", "each", "project", "afresh");
    var board = (await BoardFile.Open(a.Files[0])).Board;
    var plan = BoardPlan.Make(board, new PlanOptions { Afresh = a.Has("afresh"), Intent = a.Value("project") is { } project ? await BoardFile.Intent(project) : null });
    double[] At(CoordPoint p) => [Json.Mm(p.X - board.Origin.X), Json.Mm(p.Y - board.Origin.Y)];
    string Layer(int id) => board.Layers.FirstOrDefault(l => l.Id == id)?.Name ?? $"layer {id}";
    if (a.Json)
        return Say(Json.Of(new
        {
            Length = Json.Mm(plan.Length), plan.Vias, plan.Cut, TightSpots = plan.TightSpots.Select(s => new { At = At(s.At), Layer = Layer(s.Layer), Wanted = Math.Round(s.Wanted, 1), Room = Math.Round(s.Room, 1), s.Nets, s.Near }),
            Ways = plan.Ways.Select(w => new { w.Net, Length = Json.Mm(w.Length), w.Vias, Legs = w.Legs.Select(l => new { Layer = Layer(l.Layer), From = At(l.Start), To = At(l.End) }) }),
        }), 0);
    if (plan.Ways.Count == 0 && !a.Has("afresh")) return Say("Everything is joined: --afresh plans it as though nothing were routed.", 0);
    Console.WriteLine($"{plan.Ways.Count} nets, {plan.Length.ToMm():0} mm with {plan.Vias} vias{(plan.TightSpots.Count == 0 && plan.Cut.Count == 0 ? "; all of it fits" : "")}");
    if (plan.Cut.Count > 0) Console.WriteLine($"No way at all for {string.Join(", ", plan.Cut.Take(a.Each))}{(plan.Cut.Count > a.Each ? $" and {plan.Cut.Count - a.Each} more" : "")}");
    foreach (var s in plan.TightSpots.Take(a.Each)) Console.WriteLine($"Tight at {At(s.At)[0]:0.##}, {At(s.At)[1]:0.##} on {Layer(s.Layer)}: {s.Wanted:0.#} tracks want through where {s.Room:0.#} fit{(s.Near.Count > 0 ? $", by {string.Join(", ", s.Near.Take(4))}" : "")}{(s.Nets.Count > 0 ? $": {string.Join(", ", s.Nets.Take(6))}" : "")}");
    if (plan.TightSpots.Count > a.Each) Console.WriteLine($"… and {plan.TightSpots.Count - a.Each} more tight places");
    return 0;
}

static async Task<int> Intent(Arguments a)
{
    a.Allow(1, "json", "each");
    var intent = await BoardFile.Intent(a.Files[0]);
    if (a.Json)
        return Say(Json.Of(new
        {
            Loops = intent.Loops.Select(l => new { Node = l.Node.Name, Supply = l.Supply.Name, Return = l.Return.Name, Switches = l.Switches.Select(p => p.Designator), Capacitors = l.Capacitors.Select(p => p.Designator), Inductor = l.Inductor?.Designator, Output = l.Output?.Name, l.Evidence }),
            Attachments = intent.Attachments.Select(t => new { Part = t.Part.Designator, To = t.Anchor.Designator, Pins = t.Pins.Select(p => p.PinDesignator).Distinct(), Net = t.Net.Name, t.Kind, t.Evidence, t.Steps }),
            Rails = intent.Rails.Select(r => new { Net = r.Net.Name, r.Volts, Sources = r.Sources.Select(p => p.Designator), Loads = r.Loads.Select(p => p.Designator), Microfarads = Math.Round(r.Farads * 1e6, 3) }),
            Bundles = intent.Bundles.Select(b => new { b.Between, b.ByParts, Signals = b.Paths.Select(p => p.Nets.Select(n => n.Name)) }),
        }), 0);
    void List<T>(string what, IReadOnlyList<T> those)
    {
        Console.WriteLine($"{what}: {those.Count}");
        foreach (var t in those.Take(a.Each)) Console.WriteLine($"  {t}");
        if (those.Count > a.Each) Console.WriteLine($"  … and {those.Count - a.Each} more");
    }
    List("Loops to keep tight", intent.Loops);
    List("Small parts and where they belong", intent.Attachments);
    List("Supplies", intent.Rails);
    List("Signals that go together", intent.Bundles);
    return 0;
}

static async Task<int> Rules(Arguments a)
{
    a.Allow(1, "json", "each", "project", "volts", "parts", "library", "narrowest", "replace");
    var intent = await BoardFile.Intent(a.Value("project") ?? throw new UsageException("rules needs --project, with the schematics to make them of"));
    var board = (await BoardFile.Open(a.Files[0])).Board;
    RulePlan plan;
    try
    {
        plan = RulePlan.Make(board, intent, new RulePlanOptions
        {
            Volts = a.Amounts("volts"), PartInterfaces = a.Names("parts"), Library = a.Value("library") is { } more ? InterfaceLibrary.Read(await File.ReadAllTextAsync(more), InterfaceLibrary.Default) : null,
            Narrowest = a.Has("narrowest") ? Coord.FromMm(a.Numbers("narrowest", 1)[0]) : null, Replace = a.Has("replace"),
        });
    }
    catch (Exception e) when (e is ArgumentException or FormatException) { throw new UsageException(e.Message.TrimEnd('.')); }
    if (a.Json)
        return Say(Json.Of(new
        {
            Interfaces = plan.Interfaces.Select(i => new
            {
                i.Name, Kind = i.Kind.Name, i.Kind.Title, Hosts = i.Hosts.Select(h => h.Designator), Devices = i.Devices.Select(d => d.Designator),
                Signals = i.Signals.Select(s => new { Name = s.Signal + s.Key, s.IsNegative, Pins = s.Pins.Select(p => $"{p.Designator}-{p.PinDesignator}"), Nets = s.Nets.Select(n => n.Name) }),
            }),
            plan.Pairs, SignalPaths = plan.SignalPaths.Select(s => new { s.Name, s.Pads }), Classes = plan.Classes.Select(c => new { c.Kind, c.Name, c.Members }), Rules = plan.Rules.Select(r => new { r.Name, Limit = RulePlan.Describe(r), r.Comment }),
            Changed = plan.Changed.Select(r => new { r.Name, Limit = RulePlan.Describe(r), r.Comment }), Remarks = plan.Remarks.Select(r => new { r.Subject, r.Message, Question = r.IsQuestion }),
        }), 0);
    return Say(plan.ToText(a.Each) + (plan.IsDone ? "" : "Nothing was changed: the edit {\"do\": \"rules\"} gives them to the board."), 0);
}

static async Task<PowerTree> Tree(Arguments a, string project)
{
    try { return PowerTree.Read(await BoardFile.Intent(project), new PowerTreeOptions { Loads = a.Amounts("loads"), Volts = a.Has("volts") ? a.Amounts("volts") : new Dictionary<string, double>() }); }
    catch (ArgumentException e) { throw new UsageException(e.Message.TrimEnd('.')); }
}

static async Task<int> Flows(Arguments a)
{
    a.Allow(1, "json", "each", "loads", "volts");
    var tree = await Tree(a, a.Files[0]);
    if (!a.Json) return Say(tree.ToText(a.Each), 0);
    return Say(Json.Of(new
    {
        Supplies = tree.Flows.Select(f => new
        {
            Net = f.Net.Name, f.Volts, f.Amperes, From = f.From.Select(p => p.Designator), To = f.To.Select(t => new { Part = t.Part.Designator, t.Amperes, t.Origin, t.Reason }), f.Rest, Untold = f.Untold.Select(p => p.Designator),
        }),
        Remarks = tree.Remarks.Select(r => new { r.Subject, r.Message, Question = r.IsQuestion }),
    }), 0);
}

static async Task<int> Channels(Arguments a)
{
    a.Allow(1, "json");
    var sets = BoardChannels.Find((await BoardFile.Open(a.Files[0])).Board);
    if (a.Json) return Say(Json.Of(sets.Select(s => s.Channels.Select(c => new { c.Name, Parts = c.Parts.Values.Select(p => p.Designator) }))), 0);
    if (sets.Count == 0) return Say("No part of the design is on the board more than once.", 0);
    foreach (var s in sets) Console.WriteLine($"{string.Join(", ", s.Channels.Select(c => c.Name))}: {s.Channels[0].Parts.Count} parts each, such as {string.Join(", ", s.Channels[0].Parts.Values.Take(4).Select(p => p.Designator))}");
    return 0;
}

static int Operations(Arguments a)
{
    a.Allow(0, "json");
    if (a.Json) return Say(Json.Of(BoardEdits.Operations), 0);
    foreach (var o in BoardEdits.Operations) Console.WriteLine($"{o.Name}  {o.Fields}{Environment.NewLine}    {o.Summary}");
    return Say("""

        A question mark: the field may be left out. Every edit may have a "note".
        Places: [x, y] in millimetres from the origin, or a pad, "U1.3". Areas: [x1, y1, x2, y2], or a list of places.
        Nets: a name, "DDR_*", "class:NAME", or a list. Parts: a name, "C1*", "channel:NAME", or a list. Layers: a name, its number, "top" or "bottom".
        """, 0);
}

static async Task<int> Show(Arguments a)
{
    a.Allow(1, "net", "part", "area", "at", "json");
    var board = (await BoardFile.Open(a.Files[0])).Board;
    if (new[] { "net", "part", "area", "at" }.Count(a.Has) != 1) throw new UsageException("show needs one of --net, --part, --area and --at");
    var found = new Listing(board);
    var things = a.Value("net") is { } net ? found.Net(net) : a.Value("part") is { } part ? found.Part(part) : a.Has("area") ? found.Area(a.Numbers("area", 4)) : found.Near(a.Numbers("at", 2));
    if (things.Count == 0) return Say("There is nothing there.", 1);
    return Say(a.Json ? Json.Of(things) : string.Join(Environment.NewLine, things.Select(t => t.ToText())), 0);
}

namespace OriginalCircuit.Eda.Layout.Cli
{
    internal sealed class UsageException(string message) : Exception(message);

    internal sealed class Arguments
    {
        private static readonly string[] Switches = ["json", "anyway", "force", "afresh", "problems", "replace"];
        private readonly Dictionary<string, string> _options = [];

        public Arguments(string[] args)
        {
            for (var i = 0; i < args.Length; i++)
                if (args[i] is "-h" or "--help") Command = "help";
                else if (!args[i].StartsWith("--", StringComparison.Ordinal)) { if (Command is null) Command = args[i]; else Files.Add(args[i]); }
                else if (Switches.Contains(args[i][2..])) _options[args[i][2..]] = "";
                else _options[args[i][2..]] = i + 1 < args.Length ? args[++i] : throw new UsageException($"{args[i]} needs a value");
            Command ??= "";
        }

        public string Command { get; private set; }
        public List<string> Files { get; } = [];
        public bool Json => Has("json");
        public int Each => Value("each") is not { } n ? 12 : int.TryParse(n, out var v) && v >= 0 ? v : throw new UsageException("--each needs a number");
        public bool Has(string name) => _options.ContainsKey(name);
        public string? Value(string name) => _options.GetValueOrDefault(name);

        public void Allow(int files, params string[] options)
        {
            if (Files.Count != files) throw new UsageException($"{Command} needs {files} file{(files == 1 ? "" : "s")}, and was given {Files.Count}");
            if (_options.Keys.FirstOrDefault(o => !options.Contains(o)) is { } bad) throw new UsageException($"{Command} has no --{bad}");
        }

        public double[] Numbers(string name, int count)
        {
            var parts = Value(name)!.Trim('[', ']').Split(',');
            return parts.Length == count && parts.All(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) ? parts.Select(p => double.Parse(p, CultureInfo.InvariantCulture)).ToArray()
                : throw new UsageException($"--{name} needs {count} numbers with commas between");
        }

        public IReadOnlyDictionary<string, double> Currents() => Amounts("currents");

        public IReadOnlyDictionary<string, string> Names(string name)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var one in (Value(name) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (one.LastIndexOf('=') is > 0 and var i && i + 1 < one.Length) result[one[..i]] = one[(i + 1)..];
                else throw new UsageException($"--{name} needs parts and interfaces, such as J5=USB3,IC2=none");
            return result;
        }

        public IReadOnlyDictionary<string, double> Amounts(string name)
        {
            var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var one in (Value(name) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (one.LastIndexOf('=') is > 0 and var i && double.TryParse(one[(i + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var amperes)) result[one[..i]] = amperes;
                else throw new UsageException($"--{name} needs nets and numbers, such as 5V=3,12V=1.5");
            return result;
        }
    }

    internal static class Json
    {
        private static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        };

        public static string Of(object value) => JsonSerializer.Serialize(value, Options);

        private static double[] At(CoordPoint p, CoordPoint origin) => [Mm(p.X - origin.X), Mm(p.Y - origin.Y)];
        public static double Mm(Coord c) => Math.Round(c.ToMm(), 4);

        private static object Problem(BoardProblem p, CoordPoint origin) => new { p.Kind, Error = p.IsError, p.Subject, p.Message, At = p.At is { } at ? At(at, origin) : null };
        private static object Net(NetState n) => new { Length = Mm(n.Length), Delay = Math.Round(n.Delay, 2), n.Vias };
        private static object? Pose(PartPose? p, CoordPoint origin) => p is { } q ? new { At = At(q.Location, origin), q.Rotation, q.Side } : null;

        public static object Report(BoardReport r) => new
        {
            r.Errors, Warnings = r.Problems.Count - r.Errors, Counts = r.Problems.GroupBy(p => p.Kind).ToDictionary(g => g.Key.ToString(), g => g.Count()),
            Problems = r.Problems.Select(p => Problem(p, r.Origin)),
            Matched = r.Matched.Select(m => new { m.Rule, Unit = m.IsDelay ? "ps" : "mm", Limit = Math.Round(m.Limit, 3), Spread = Math.Round(m.Spread, 3), Members = m.Members.ToDictionary(x => x.Key, x => Math.Round(x.Value, 3)) }),
            Nets = r.Nets.Where(n => n.Value.Copper.Count > 0).ToDictionary(n => n.Key, n => Net(n.Value)), r.NotChecked,
        };

        public static object Change(BoardComparison c) => new
        {
            c.Verdict, Errors = new[] { c.Before.Errors, c.After.Errors },
            Counts = Enum.GetValues<ProblemKind>().Where(k => c.Before.Count(k) + c.After.Count(k) > 0).ToDictionary(k => k.ToString(), k => new[] { c.Before.Count(k), c.After.Count(k) }),
            New = c.New.Select(p => Problem(p, c.After.Origin)), Gone = c.Gone.Select(p => Problem(p, c.Before.Origin)),
            Nets = c.Nets.Select(n => new { n.After.Net, n.Added, n.Removed, Before = Net(n.Before), After = Net(n.After), n.Matches }),
            NetsUnchanged = c.After.Nets.Count - c.Nets.Count(n => c.After.Nets.ContainsKey(n.After.Net)),
            ViasOtherwiseCovered = c.OtherwiseCovered.Select(v => new { v.Net, At = At(v.At, c.After.Origin), v.Top, v.Bottom }),
            Parts = c.Parts.Select(p => new { p.Part, Before = Pose(p.Before, c.Before.Origin), After = Pose(p.After, c.After.Origin) }),
            Zones = c.Zones.Select(z => new { z.Zone, Before = Math.Round(z.Before, 3), After = Math.Round(z.After, 3) }),
            Rules = c.Rules.Select(r => new { r.Rule, r.Before, r.After }), c.After.NotChecked,
        };
    }
}
