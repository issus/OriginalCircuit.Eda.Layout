using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Nets;
using OriginalCircuit.Eda.Primitives;

namespace OriginalCircuit.Eda.Layout.Tests;

// A netlist in memory, of no format. Pins are given as "IC1.VIN", their names being what their designators are, or as "IC1.7:VIN".
internal sealed class TestNetlist : INetlist
{
    private sealed class Pin(string designator, string pin, string name, int sheet) : INetPin
    {
        public string Designator => designator;
        public string PinDesignator => pin;
        public string? PinName => name;
        public PinElectricalType ElectricalType => PinElectricalType.Passive;
        public IReadOnlyList<string> SchematicPath => [designator];
        public int Sheet => sheet;
        public CoordPoint Location { get; set; }
        public int WireGroup { get; set; }
        public bool IsHidden => false;
        public bool IsMarkedNoConnect => false;
    }

    private sealed class Net(string name, bool power) : INet
    {
        public List<INetPin> Own { get; } = [];
        public string Name => name;
        public string SchematicName => name;
        public NetNaming Naming => power ? NetNaming.PowerSymbol : NetNaming.Label;
        public bool HasPowerSymbol => power;
        public IReadOnlyList<INetPin> Pins => Own;
        public IReadOnlyList<int> Sheets => Own.Select(p => p.Sheet).Distinct().ToList();
        public List<INetDirective> Told { get; } = [];
        public IReadOnlyList<INetDirective> Directives => Told;
    }

    private sealed record Directive(string Name, string Value) : INetDirective
    {
        public NetDirectiveKind Kind => NetDirectiveKind.Voltage;
        public double? Impedance => null;
        public double? Frequency => null;
        public double? Voltage { get; init; }
        public Coord? Length => null;
        public double? Delay => null;
        public (string Positive, string Negative)? Pair => null;
        public string? NetClass => null;
    }

    private sealed class Part(string designator, string? comment, int sheet) : INetlistPart
    {
        public List<INetPin> Own { get; } = [];
        public int Sheet => sheet;
        public string Designator => designator;
        public IReadOnlyList<string> SchematicPath => [designator];
        public string? Comment => comment;
        public string? Description => null;
        public IReadOnlyList<INetPin> Pins => Own;
        public Dictionary<string, string> Said { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyList<string> ParameterNames => Said.Keys.ToList();
        public string? Parameter(string name) => Said.GetValueOrDefault(name);
    }

    private sealed record SheetOf(int Index, string Path) : INetlistSheet
    {
        public string FileName => Path;
        public int? Parent => Index == 0 ? null : 0;
        public IReadOnlyList<string> SchematicPath => [Path];
        public string? ChannelName => null;
    }

    private readonly List<Net> _nets = [];
    private readonly List<Part> _parts = [];
    private readonly List<SheetOf> _sheets = [];
    private int _groups;

    // What is added from here on is on a sheet of this name.
    public TestNetlist OnSheet(string path)
    {
        _sheets.Add(new SheetOf(_sheets.Count, path));
        return this;
    }

    public TestNetlist With(string designators, string? comment = null)
    {
        if (_sheets.Count == 0) OnSheet("Main");
        foreach (var d in designators.Split(' ')) _parts.Add(new Part(d, comment, _sheets.Count - 1));
        return this;
    }

    // One piece of a net as it is drawn: its pins are joined by wires. More pieces of the same name join by name.
    public TestNetlist Wire(string net, string pins)
    {
        var to = _nets.FirstOrDefault(n => n.Name == net.TrimStart('*'));
        if (to is null) _nets.Add(to = new Net(net.TrimStart('*'), net[0] == '*'));
        _groups++;
        foreach (var name in pins.Split(' '))
        {
            var dot = name.IndexOf('.');
            var part = _parts.First(p => p.Designator == name[..dot]);
            var (of, colon) = (name[(dot + 1)..], name.IndexOf(':'));
            var pin = colon < 0 ? new Pin(part.Designator, of, of, part.Sheet) { WireGroup = _groups } : new Pin(part.Designator, name[(dot + 1)..colon], name[(colon + 1)..], part.Sheet) { WireGroup = _groups };
            part.Own.Add(pin);
            to.Own.Add(pin);
        }
        return this;
    }

    // A net's voltage, as a directive on it gives it.
    public TestNetlist Volts(string net, double volts)
    {
        _nets.First(n => n.Name == net).Told.Add(new Directive("Voltage", $"{volts} V") { Voltage = volts });
        return this;
    }

    // Parameters of a part, as "Name=value".
    public TestNetlist Say(string designator, params string[] parameters)
    {
        foreach (var p in parameters) _parts.First(x => x.Designator == designator).Said[p[..p.IndexOf('=')]] = p[(p.IndexOf('=') + 1)..];
        return this;
    }

    public IReadOnlyList<INet> Nets => _nets;
    public IReadOnlyList<INetPin> UnconnectedPins => [];
    public IReadOnlyList<INetlistPart> Parts => _parts;
    public IReadOnlyList<INetlistSheet> Sheets => _sheets;
    public INet? NetOf(string designator, string pin) => _nets.FirstOrDefault(n => n.Pins.Any(p => p.Designator == designator && p.PinDesignator == pin));
}
