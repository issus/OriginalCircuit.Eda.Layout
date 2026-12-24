using OriginalCircuit.Eda.Models.Pcb;

namespace OriginalCircuit.Eda.Layout;

// A board's signal paths, with the pads and nets they go by.
internal sealed class SignalWays
{
    // Of a path that names a pad the board lacks, or one on no net, there is nothing to tell but its name.
    public sealed record Way(string Name, IReadOnlyList<IPcbPad> Pads, IReadOnlyList<string> Parts, IReadOnlyList<string> Nets)
    {
        public bool IsWhole => Pads.Count > 1;
    }

    private readonly Dictionary<string, Way> _named = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _partner = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<Way> All { get; }

    public ILookup<string, Way> ByNet { get; }

    public SignalWays(IPcbDocument board)
    {
        var paths = board.SignalPaths;
        All = [];
        if (paths.Count > 0)
        {
            var pads = new Dictionary<string, (IPcbPad Pad, string Part)>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in board.Components)
                foreach (var pad in part.Pads) pads.TryAdd($"{part.Designator}-{pad.Designator}", (pad, part.Designator ?? ""));
            All = paths.Select(path =>
            {
                var on = path.Pads.Select(p => pads.GetValueOrDefault(p)).ToList();
                return on.Count < 2 || on.Any(p => p.Pad?.NetName is null) ? new Way(path.Name, [], [], [])
                    : new Way(path.Name, on.Select(p => p.Pad).ToList(), on.Select(p => p.Part).ToList(), on.Select(p => p.Pad.NetName!).Aggregate(new List<string>(), (nets, n) =>
                    {
                        if (nets.Count == 0 || !Same(nets[^1], n)) nets.Add(n);
                        return nets;
                    }));
            }).ToList();
        }
        foreach (var way in All) _named.TryAdd(way.Name, way);
        ByNet = All.SelectMany(w => w.Nets.Distinct(StringComparer.OrdinalIgnoreCase).Select(n => (Net: n, Way: w))).ToLookup(e => e.Net, e => e.Way, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in board.DifferentialPairs)
        {
            _partner[pair.PositiveNetName] = pair.NegativeNetName;
            _partner[pair.NegativeNetName] = pair.PositiveNetName;
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public Way? Named(string name) => _named.GetValueOrDefault(name);

    // The path of the other half of a pair: between the same two parts, and where one is on a net of a pair the other is on its partner.
    public Way? PartnerOf(Way way)
    {
        if (!way.IsWhole || way.Nets.FirstOrDefault(_partner.ContainsKey) is not { } paired) return null;
        return ByNet[_partner[paired]].FirstOrDefault(o => o.Nets.Count == way.Nets.Count && Same(o.Parts[0], way.Parts[0]) && Same(o.Parts[^1], way.Parts[^1])
            && way.Nets.Zip(o.Nets).All(n => !_partner.TryGetValue(n.First, out var other) || Same(other, n.Second)));
    }
}
