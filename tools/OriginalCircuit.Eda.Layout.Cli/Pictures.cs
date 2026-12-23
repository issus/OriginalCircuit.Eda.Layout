using System.IO.Enumeration;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering.Raster;
using SkiaSharp;

namespace OriginalCircuit.Eda.Layout.Cli;

// Pictures of a board, to see whether what the numbers call good is.
internal static class Pictures
{
    private const double Side = 2000;       // how long a picture's longer side is to be, in pixels, when no scale is asked for
    private const double MostScale = 60;    // and pixels to a millimetre at most then
    private const double Most = 1e8;        // pixels in all

    public static async Task<int> Draw(Arguments a)
    {
        a.Allow(1, "out", "layers", "area", "scale", "net", "problems", "force");
        var to = Path.GetFullPath(a.Value("out") ?? throw new UsageException("draw needs --out, a .png file or a folder for a picture of each layer"));
        var one = Path.GetExtension(to).Equals(".png", StringComparison.OrdinalIgnoreCase);
        if (File.Exists(to) && !one) throw new UsageException($"{to} is a file: --out takes a .png file or a folder");
        var file = await BoardFile.Open(a.Files[0]);
        foreach (var p in file.Problems) Console.Error.WriteLine(p);
        var board = file.Board;
        var copper = board.Layers.Where(l => l.IsCopper).ToList();
        var layers = a.Value("layers") is { } named ? named.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(Layer).ToList() : copper;

        var options = new BoardViewOptions
        {
            Origin = board.Origin,
            Area = a.Has("area") ? AreaOf(a.Numbers("area", 4), board.Origin) : null,
            Highlight = a.Value("net") is { } nets ? NetsOf(board, nets) : null,
            Marks = a.Has("problems") ? BoardReport.Of(board).Problems.Where(p => p.At is not null).Select(p => new ViewMark(p.At!.Value, p.Kind.ToString())).ToList() : [],
        };
        options = options with { Scale = a.Has("scale") ? a.Numbers("scale", 1)[0] : ScaleFor(board, options) };
        if (!(options.Scale > 0)) throw new UsageException("--scale is how many pixels there are to a millimetre: it has to be more than nothing");

        // Each layer by itself shows its pours; over each other they would hide what is under them.
        var pictures = new List<(string Path, BoardViewOptions Options)>();
        if (one) pictures.Add((to, options with { Layers = layers.Select(l => l.Id).ToList(), ShowZones = layers.Count == 1 }));
        else
        {
            pictures.Add((Path.Combine(to, "all.png"), options with { Layers = layers.Select(l => l.Id).ToList(), ShowZones = false }));
            pictures.AddRange(layers.Select(l => (Path.Combine(to, $"{(copper.IndexOf(l) + 1).ToString($"D{copper.Count.ToString().Length}")}-{Plain(l.Name)}.png"), options with { Layers = [l.Id], ShowParts = false })));
        }
        if (!a.Has("force") && pictures.Select(p => p.Path).FirstOrDefault(File.Exists) is { } there) throw new UsageException($"{there} is there already: --force writes over it");
        Directory.CreateDirectory(one ? Path.GetDirectoryName(to)! : to);
        foreach (var (path, how) in pictures)
        {
            var view = new BoardView(board, how);
            if ((double)view.Width * view.Height > Most) throw new UsageException($"A picture of {view.Width} by {view.Height} pixels is too large: take a smaller --scale or --area");
            Save(view, path);
            Console.WriteLine($"{path}  {view.Width} x {view.Height}, {how.Scale:0.#} to a millimetre");
        }
        var poured = board.GetCopper().Select(c => c.Zone).OfType<IPcbZone>().ToHashSet<object>(ReferenceEqualityComparer.Instance);
        if (board.Zones.Count(z => !poured.Contains(z)) is > 0 and var bare) Console.WriteLine($"{bare} of {board.Zones.Count} zones are not poured, so their copper is not shown");
        return 0;

        PcbLayerInfo Layer(string name) => copper.FirstOrDefault(l => name.Equals(l.Name, StringComparison.OrdinalIgnoreCase) || name == l.Id.ToString())
            ?? (name.Equals("top", StringComparison.OrdinalIgnoreCase) ? copper[0] : name.Equals("bottom", StringComparison.OrdinalIgnoreCase) ? copper[^1]
                : throw new UsageException($"there is no copper layer {name}; there are {string.Join(", ", copper.Select(l => l.Name))}"));
    }

    private static CoordRect AreaOf(double[] n, CoordPoint origin)
    {
        CoordPoint At(double x, double y) => new(origin.X + Coord.FromMm(x), origin.Y + Coord.FromMm(y));
        if (n[0] == n[2] || n[1] == n[3]) throw new UsageException("--area needs two corners apart from each other, x1,y1,x2,y2");
        return new CoordRect(At(Math.Min(n[0], n[2]), Math.Min(n[1], n[3])), At(Math.Max(n[0], n[2]), Math.Max(n[1], n[3])));
    }

    private static List<string> NetsOf(IPcbDocument board, string names)
    {
        var all = board.Pads.Select(p => p.NetName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).SelectMany(n =>
            all.Where(net => FileSystemName.MatchesSimpleExpression(n, net)).ToList() is { Count: > 0 } found ? found : throw new UsageException($"the board has no net {n}")).ToList();
    }

    private static double ScaleFor(IPcbDocument board, BoardViewOptions options)
    {
        var size = new BoardView(board, options with { Scale = 1, ShowCoordinates = false });
        return Math.Min(MostScale, Side / Math.Max(size.Width, size.Height));
    }

    private static string Plain(string name) => string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-')).Trim('-');

    private static void Save(BoardView view, string path)
    {
        using var bitmap = new SKBitmap(view.Width, view.Height);
        using (var canvas = new SKCanvas(bitmap))
        using (var context = new SkiaRenderContext(canvas)) view.Draw(context);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 90);
        using var to = File.Create(path);
        data.SaveTo(to);
    }
}
