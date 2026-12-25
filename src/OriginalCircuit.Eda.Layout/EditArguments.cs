using System.Text.Json;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout;

/// <summary>An edit that cannot be read or carried out.</summary>
/// <param name="message">Why.</param>
public sealed class EditException(string message) : Exception(message);

// One edit's fields, read as what they stand for on a board: places, parts, nets, layers.
internal sealed class EditArguments(JsonElement json, IPcbDocument board)
{
    private readonly CoordPoint _origin = board.Origin;

    public bool Has(string name) => json.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;

    private JsonElement Get(string name) => Has(name) ? json.GetProperty(name) : throw new EditException($"it needs \"{name}\"");

    public EditArguments Inner(string name) => Get(name) is { ValueKind: JsonValueKind.Object } v ? new EditArguments(v, board) : throw new EditException($"\"{name}\" is to be an object");
    public string Raw(string name) => Get(name).GetRawText();
    public IEnumerable<string> FieldNames => json.EnumerateObject().Select(p => p.Name);

    public string Text(string name) => Get(name) is { ValueKind: JsonValueKind.String } v ? v.GetString()! : throw new EditException($"\"{name}\" is to be a text");
    public string? TextOr(string name) => Has(name) ? Text(name) : null;
    public double Number(string name) => Number(Get(name), name);
    private static double Number(JsonElement v, string name) => v.ValueKind == JsonValueKind.Number ? v.GetDouble() : throw new EditException($"\"{name}\" is to be a number");
    public double? NumberOr(string name) => Has(name) ? Number(name) : null;
    public Coord Mm(string name) => Coord.FromMm(Number(name));
    public Coord? MmOr(string name) => Has(name) ? Mm(name) : null;
    public bool Flag(string name, bool otherwise) => !Has(name) ? otherwise : Get(name).ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw new EditException($"\"{name}\" is to be true or false") };

    // The sides of a via that solder mask covers: true, false, or the one side; null when it is not said.
    public (bool Top, bool Bottom)? Cover(string name)
    {
        if (!Has(name)) return null;
        var v = Get(name);
        return v.ValueKind switch
        {
            JsonValueKind.True => (true, true), JsonValueKind.False => (false, false),
            JsonValueKind.String when string.Equals(v.GetString(), "top", StringComparison.OrdinalIgnoreCase) => (true, false),
            JsonValueKind.String when string.Equals(v.GetString(), "bottom", StringComparison.OrdinalIgnoreCase) => (false, true),
            _ => throw new EditException($"\"{name}\" is to be true, false, \"top\" or \"bottom\""),
        };
    }

    public T Choice<T>(string name, T otherwise) where T : struct, Enum =>
        !Has(name) ? otherwise : Enum.TryParse<T>(Text(name), true, out var v) && Enum.IsDefined(v) ? v : throw new EditException($"\"{name}\" is to be one of {string.Join(", ", Enum.GetNames<T>()).ToLowerInvariant()}");

    // Least, usual and most: three numbers, or one for all.
    public PcbValueRange Range(string name)
    {
        var v = Get(name);
        if (v.ValueKind == JsonValueKind.Number) return new PcbValueRange(Coord.FromMm(v.GetDouble()), Coord.FromMm(v.GetDouble()), Coord.FromMm(v.GetDouble()));
        var three = Numbers(v, name, 3);
        return new PcbValueRange(Coord.FromMm(three[0]), Coord.FromMm(three[1]), Coord.FromMm(three[2]));
    }

    public double[] Numbers(string name, int count) => Numbers(Get(name), name, count);
    private static double[] Numbers(JsonElement v, string name, int count) => v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == count
        ? v.EnumerateArray().Select(x => Number(x, name)).ToArray() : throw new EditException($"\"{name}\" is to be {count} numbers");

    public (Coord X, Coord Y) Vector(string name) => Numbers(name, 2) is var v ? (Coord.FromMm(v[0]), Coord.FromMm(v[1])) : default;

    // A place: two numbers from the board's origin, or a pad's name for its centre.
    public (CoordPoint At, IPcbPad? Pad) Place(string name) => Place(Get(name), name);
    private (CoordPoint At, IPcbPad? Pad) Place(JsonElement v, string name)
    {
        if (v.ValueKind == JsonValueKind.String) return Pad(v.GetString()!) is var pad ? (pad.Location, pad) : default;
        var two = Numbers(v, name, 2);
        return (new CoordPoint(_origin.X + Coord.FromMm(two[0]), _origin.Y + Coord.FromMm(two[1])), null);
    }

    public IReadOnlyList<(CoordPoint At, IPcbPad? Pad)> Places(string name, int least)
    {
        var v = Get(name);
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() < least) throw new EditException($"\"{name}\" is to be a list of {least} places or more, each [x, y] or a pad such as \"U1.3\"");
        return v.EnumerateArray().Select(p => Place(p, name)).ToList();
    }

    // An area: [x1, y1, x2, y2], or its corners.
    public IReadOnlyList<CoordPoint> Area(string name)
    {
        var v = Get(name);
        if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 4 && v.EnumerateArray().All(x => x.ValueKind == JsonValueKind.Number))
        {
            var n = Numbers(v, name, 4);
            CoordPoint At(double x, double y) => new(_origin.X + Coord.FromMm(x), _origin.Y + Coord.FromMm(y));
            var (x0, x1, y0, y1) = (Math.Min(n[0], n[2]), Math.Max(n[0], n[2]), Math.Min(n[1], n[3]), Math.Max(n[1], n[3]));
            return [At(x0, y0), At(x1, y0), At(x1, y1), At(x0, y1)];
        }
        return Places(name, 3).Select(p => p.At).ToList();
    }

    public IReadOnlyList<string> Names(string name)
    {
        var v = Get(name);
        if (v.ValueKind == JsonValueKind.String) return [v.GetString()!];
        return v.ValueKind == JsonValueKind.Array && v.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String) ? v.EnumerateArray().Select(x => x.GetString()!).ToList()
            : throw new EditException($"\"{name}\" is to be a name or a list of names");
    }

    public IPcbComponent Part(string name) => PartNamed(Text(name));

    public IPcbComponent PartNamed(string designator) =>
        board.Components.FirstOrDefault(c => string.Equals(c.Designator, designator, StringComparison.OrdinalIgnoreCase)) ?? throw new EditException($"the board has no part {designator}{Near(designator, board.Components.Select(c => c.Designator))}");

    // Parts by name, by pattern (C1*), or all those of a channel (channel:DRV1).
    public IReadOnlyList<IPcbComponent> Parts(string name)
    {
        var result = new List<IPcbComponent>();
        foreach (var n in Names(name))
            if (n.StartsWith("channel:", StringComparison.OrdinalIgnoreCase)) result.AddRange(Channel(n[8..]).Channel.Parts.Values);
            else if (n.Contains('*'))
            {
                var some = board.Components.Where(c => c.Designator is { } d && Like(d, n)).ToList();
                if (some.Count == 0) throw new EditException($"no part is named like {n}");
                result.AddRange(some);
            }
            else result.Add(PartNamed(n));
        return result.Distinct<IPcbComponent>(ReferenceEqualityComparer.Instance).ToList();
    }

    public (ChannelSet Set, BoardChannel Channel) Channel(string name) =>
        BoardChannels.Named(_channels ??= BoardChannels.Find(board), name) ?? throw new EditException($"the board has no channel {name}; it has {(_channels.Count == 0 ? "none" : string.Join("; ", _channels.Select(s => string.Join(", ", s.Channels.Select(c => c.Name)))))}");
    private IReadOnlyList<ChannelSet>? _channels;

    public IPcbPad Pad(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot <= 0) throw new EditException($"{name} is not a pad: write a part and a pad, such as U1.3");
        var part = PartNamed(name[..dot]);
        return part.Pads.FirstOrDefault(p => string.Equals(p.Designator, name[(dot + 1)..], StringComparison.OrdinalIgnoreCase)) ?? throw new EditException($"{part.Designator} has no pad {name[(dot + 1)..]}");
    }

    public string Net(string name) => NetNamed(Text(name));

    public string NetNamed(string name)
    {
        _nets ??= board.Nets.Select(n => n.Name).ToList();
        return _nets.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) ?? throw new EditException($"the board has no net {name}{Near(name, _nets)}");
    }
    private List<string>? _nets;

    // Nets by name, by pattern (DDR_*), or all those of a class (class:DDR).
    public IReadOnlyList<string> Nets(string name)
    {
        var result = new List<string>();
        foreach (var n in Names(name))
            if (n.StartsWith("class:", StringComparison.OrdinalIgnoreCase))
                result.AddRange(board.Classes.FirstOrDefault(c => c.Kind == PcbClassKind.Net && string.Equals(c.Name, n[6..], StringComparison.OrdinalIgnoreCase))?.Members ?? throw new EditException($"the board has no net class {n[6..]}"));
            else if (n.Contains('*'))
            {
                var some = board.Nets.Select(x => x.Name).Where(x => Like(x, n)).ToList();
                if (some.Count == 0) throw new EditException($"no net is named like {n}");
                result.AddRange(some);
            }
            else result.Add(NetNamed(n));
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public int Layer(string name) => LayerOf(Get(name), name);

    private int LayerOf(JsonElement v, string name)
    {
        var copper = board.Layers.Where(l => l.IsCopper).ToList();
        var found = v.ValueKind switch
        {
            JsonValueKind.Number => copper.FirstOrDefault(l => l.Id == v.GetInt32()),
            JsonValueKind.String when v.GetString() is { } s => copper.FirstOrDefault(l => string.Equals(l.Name, s, StringComparison.OrdinalIgnoreCase))
                ?? (s.Equals("top", StringComparison.OrdinalIgnoreCase) ? copper.FirstOrDefault() : s.Equals("bottom", StringComparison.OrdinalIgnoreCase) ? copper.LastOrDefault() : null),
            _ => null,
        };
        return found?.Id ?? throw new EditException($"\"{name}\": there is no copper layer {v}; there are {string.Join(", ", copper.Select(l => $"{l.Name} ({l.Id})"))}");
    }

    // An object of layers and what each is for, such as {"L2": "ground", "L3": "power"}.
    public IReadOnlyDictionary<int, LayerUse> LayerUses(string name)
    {
        var inner = Inner(name);
        var uses = new Dictionary<int, LayerUse>();
        foreach (var field in inner.FieldNames) uses[LayerOf(JsonSerializer.SerializeToElement<object>(int.TryParse(field, out var id) ? id : field), name)] = inner.Choice(field, LayerUse.Signal);
        return uses;
    }

    public IReadOnlyList<int> Layers(string name) => Get(name) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray().Select(l => LayerOf(l, name)).Distinct().ToList() : [Layer(name)];

    public static bool Like(string text, string pattern)
    {
        var pieces = pattern.Split('*');
        if (pieces.Length == 1) return string.Equals(text, pattern, StringComparison.OrdinalIgnoreCase);
        if (!text.StartsWith(pieces[0], StringComparison.OrdinalIgnoreCase)) return false;
        var at = pieces[0].Length;
        for (var i = 1; i < pieces.Length - 1; i++)
        {
            var next = text.IndexOf(pieces[i], at, StringComparison.OrdinalIgnoreCase);
            if (next < 0) return false;
            at = next + pieces[i].Length;
        }
        return text.Length - at >= pieces[^1].Length && text.EndsWith(pieces[^1], StringComparison.OrdinalIgnoreCase);
    }

    // Names that may be what was meant.
    private static string Near(string name, IEnumerable<string?> names)
    {
        var some = names.OfType<string>().Where(n => n.Length > 0 && (n.Contains(name, StringComparison.OrdinalIgnoreCase) || name.Contains(n, StringComparison.OrdinalIgnoreCase))).OrderBy(n => Math.Abs(n.Length - name.Length)).Take(4).ToList();
        return some.Count == 0 ? "" : $"; there is {string.Join(", ", some)}";
    }
}
