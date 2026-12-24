using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout.Tests;

// The guides for agents say what the code does. What of that can be held against it, is.
public partial class GuideTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "guides");

    public static TheoryData<string> Guides => [.. Directory.GetFiles(Folder, "*.md").Select(f => Path.GetFileName(f)!).Order()];

    private static string Text(string guide) => File.ReadAllText(Path.Combine(Folder, guide)).ReplaceLineEndings("\n");

    // What a heading has under it, up to the next of its rank or higher.
    private static string Section(string guide, string heading)
    {
        var lines = Text(guide).Split('\n');
        var from = Array.FindIndex(lines, l => l.TrimStart('#').Trim() == heading && l.StartsWith('#'));
        Assert.True(from >= 0, $"{guide} has nothing on {heading}");
        var rank = lines[from].TakeWhile(c => c == '#').Count();
        return string.Join("\n", lines.Skip(from + 1).TakeWhile(l => !(l.StartsWith('#') && l.TakeWhile(c => c == '#').Count() <= rank)));
    }

    private static IEnumerable<string> Blocks(string text, string language) => Block().Matches(text).Where(m => m.Groups[1].Value == language).Select(m => m.Groups[2].Value);
    private static HashSet<string> Names(string text) => Code().Matches(text).Select(m => m.Groups[1].Value).ToHashSet();
    private static IEnumerable<string[]> Rows(string text) => text.Split('\n').Where(l => l.StartsWith('|') && !l.StartsWith("|-")).Skip(1).Select(l => l.Trim('|', ' ').Split(" | "));

    [Fact]
    public void Every_edit_and_each_of_its_fields_is_told_of()
    {
        foreach (var operation in BoardEdits.Operations)
        {
            var section = Section("edits.md", operation.Name);
            var fields = operation.Fields.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(f => f.TrimEnd('?')).ToHashSet();
            var missing = fields.Except(Names(section)).ToList();
            Assert.True(missing.Count == 0, $"edits.md does not tell of {operation.Name}'s {string.Join(", ", missing)}");
            var unknown = Rows(section).SelectMany(r => Names(r[0])).Except(fields).ToList();
            Assert.True(unknown.Count == 0, $"edits.md gives {operation.Name} the fields {string.Join(", ", unknown)}, which it does not have");
            Assert.Contains(Blocks(section, "json"), b => b.Contains($"\"do\": \"{operation.Name}\""));
        }
    }

    [Theory]
    [MemberData(nameof(Guides))]
    public void Every_list_of_edits_is_one_the_tool_takes(string guide)
    {
        foreach (var block in Blocks(Text(guide), "json"))
        {
            try
            {
                Assert.NotNull(BoardEdits.Parse(block));
                using var json = JsonDocument.Parse(block);
                var edits = json.RootElement.ValueKind == JsonValueKind.Array ? json.RootElement : json.RootElement.GetProperty("edits");
                foreach (var edit in edits.EnumerateArray())
                    if (edit.TryGetProperty("library", out var library)) Assert.NotEmpty(InterfaceLibrary.Read(library.GetRawText(), InterfaceLibrary.Default).Kinds);
            }
            catch (Exception e) when (e is EditException or FormatException or JsonException) { Assert.Fail($"{guide}: {e.Message}\n{block}"); }
        }
    }

    [Fact]
    public void Every_kind_of_problem_is_told_of()
    {
        var told = Names(Text("checks.md"));
        Assert.Empty(Enum.GetNames<ProblemKind>().Concat(Enum.GetNames<RoutingFlaw>()).Concat(Enum.GetNames<PlacementFindingKind>()).Except(told));
        var errors = Names(string.Join("\n", Rows(Section("checks.md", "Errors")).Select(r => r[0])));
        Assert.Equal(Enum.GetValues<ProblemKind>().Where(k => new BoardProblem(k, "", "").IsError).Select(k => k.ToString()).Order(), errors.Order());
    }

    [Fact]
    public void Every_routing_option_is_told_of_with_its_default()
    {
        var section = Section("routing.md", "From code");
        var rows = Rows(section).ToDictionary(r => r[0].Trim('`'), r => r[1]);
        var usual = new RoutingOptions();
        var options = typeof(RoutingOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance).ToList();
        Assert.Equal(options.Select(o => o.Name).Order(), rows.Keys.Order());
        foreach (var option in options)
        {
            var value = option.GetValue(usual) switch
            {
                Coord c => $"{c.ToMm().ToString("0.###", CultureInfo.InvariantCulture)} mm",
                bool b => b ? "true" : "false",
                Enum e => $"`{e}`",
                IFormattable n => n.ToString(null, CultureInfo.InvariantCulture),
                _ => null,
            };
            if (value is not null) Assert.True(rows[option.Name] == value, $"{option.Name} is {value}, not {rows[option.Name]}");
        }
        var told = Names(section);
        Assert.Empty(new[] { typeof(NetRouting), typeof(RoutingBus), typeof(RoutingArea) }.SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)).Select(p => p.Name).Except([.. told, "Nets", "Outline"]));
        Assert.Empty(Enum.GetNames<ViaInPad>().Select(n => char.ToLowerInvariant(n[0]) + n[1..]).Except(Names(Text("routing.md"))));
    }

    [Fact]
    public void Every_layer_use_and_interface_is_told_of()
    {
        Assert.Empty(Enum.GetNames<LayerUse>().Select(n => char.ToLowerInvariant(n[0]) + n[1..]).Except(Names(Section("laying-out-a-board.md", "Layers"))));
        var interfaces = Section("rules-and-currents.md", "Interfaces");
        Assert.All(InterfaceLibrary.Default.Kinds, k => Assert.Matches($@"\b{k.Name}\b", interfaces));
    }

    // The options of each command, from the source of the tool.
    private static Dictionary<string, HashSet<string>> Commands()
    {
        var found = new Dictionary<string, HashSet<string>>();
        foreach (var source in Directory.GetFiles(Path.Combine(Folder, "cli"), "*.cs").Select(File.ReadAllText))
            foreach (Match m in Command().Matches(source))
            {
                string[] names = m.Groups[1].Value switch { "Edit" => ["try", "apply"], "Flows" => ["currents"], "Operations" => ["ops"], var one => [one.ToLowerInvariant()] };
                foreach (var name in names) found[name] = Option().Matches(m.Groups[2].Value).Select(o => o.Groups[1].Value).ToHashSet();
            }
        return found;
    }

    [Fact]
    public void Every_command_and_option_is_told_of()
    {
        var commands = Commands();
        Assert.True(commands.Count >= 12, string.Join(", ", commands.Keys));
        foreach (var (name, options) in commands)
        {
            var section = Section("commands.md", name is "try" or "apply" ? "try and apply" : name);
            var missing = options.Except(["json", "each"]).Where(o => !Regex.IsMatch(section, $@"--{o}\b")).ToList();
            Assert.True(missing.Count == 0, $"commands.md does not tell of {name} --{string.Join(", --", missing)}");
        }
    }

    [Theory]
    [MemberData(nameof(Guides))]
    public void Every_command_line_is_one_the_tool_takes(string guide)
    {
        var commands = Commands();
        foreach (var line in Blocks(Text(guide), "").SelectMany(b => b.Split('\n')).SelectMany(l => l.Split('|')).Select(l => l.Split('#')[0].Trim()).Where(l => l.StartsWith("eda-layout ")))
        {
            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Assert.True(commands.TryGetValue(words[1], out var options), $"{guide}: {line}");
            var unknown = words.Where(w => w.StartsWith("--")).Select(w => w[2..]).Except(options!).ToList();
            Assert.True(unknown.Count == 0, $"{guide}: {words[1]} has no option {string.Join(", ", unknown)}: {line}");
        }
    }

    [Theory]
    [MemberData(nameof(Guides))]
    public void Every_link_leads_somewhere(string guide)
    {
        foreach (Match m in Link().Matches(Block().Replace(Text(guide), "")))
        {
            var (file, anchor) = (m.Groups[1].Value, m.Groups[2].Value);
            if (file.StartsWith("http") || file.StartsWith("..")) continue;
            var to = file.Length == 0 ? guide : file;
            Assert.True(File.Exists(Path.Combine(Folder, to)), $"{guide} links to {to}, which is not there");
            if (anchor.Length > 0) Assert.True(Block().Replace(Text(to), "").Split('\n').Any(l => l.StartsWith('#') && Anchor(l) == anchor), $"{guide} links to {to}#{anchor}, which is not there");
        }
    }

    private static string Anchor(string heading) => string.Concat(heading.TrimStart('#').Trim().ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_')).Replace(' ', '-');

    [GeneratedRegex(@"^```([a-z]*)\n(.*?)^```$", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Block();

    [GeneratedRegex(@"`""?(\w+)""?`")]
    private static partial Regex Code();

    [GeneratedRegex(@"\]\(([^)#]*)#?([^)]*)\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"static (?:async Task<int>|int) (\w+)\(Arguments a[^)]*\)\s*\{\s*(?:if \(save\) )?a\.Allow\(\d((?:, ""\w+"")*)\)")]
    private static partial Regex Command();

    [GeneratedRegex(@"""(\w+)""")]
    private static partial Regex Option();
}
