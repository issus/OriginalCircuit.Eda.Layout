using System.Globalization;
using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Models.Pcb;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;

namespace OriginalCircuit.Eda.Layout;

/// <summary>A place to point out in a view.</summary>
/// <param name="At">The place.</param>
/// <param name="Label">What to write beside it; null for nothing.</param>
public sealed record ViewMark(CoordPoint At, string? Label = null);

/// <summary>What to show of a board, and how.</summary>
public sealed record BoardViewOptions
{
    /// <summary>The part of the board to show; null for all of it.</summary>
    public CoordRect? Area { get; init; }

    /// <summary>How many pixels to a millimetre.</summary>
    public double Scale { get; init; } = 20;

    /// <summary>The copper layers to show, by id, the first on top; null for all, the top one on top.</summary>
    public IReadOnlyList<int>? Layers { get; init; }

    /// <summary>The nets to show bright, with all others dimmed; null to show all alike.</summary>
    public IReadOnlyCollection<string>? Highlight { get; init; }

    /// <summary>Whether to show poured copper.</summary>
    public bool ShowZones { get; init; } = true;

    /// <summary>Whether to draw a line for each connection still to be made: of the highlighted nets, or of all when none is.</summary>
    public bool ShowRatsnest { get; init; }

    /// <summary>Whether to draw the parts' courtyards and designators.</summary>
    public bool ShowParts { get; init; } = true;

    /// <summary>Whether to write nets' names on the pads and tracks that have room for them.</summary>
    public bool ShowNetNames { get; init; }

    /// <summary>Whether to write board coordinates, in millimetres, along the edges.</summary>
    public bool ShowCoordinates { get; init; } = true;

    /// <summary>Where the coordinates count from, such as the origin a program shows; null for the format's own.</summary>
    public CoordPoint? Origin { get; init; }

    /// <summary>Whether to look at the board from below, left and right changed over.</summary>
    public bool FromBottom { get; init; }

    /// <summary>Places to point out.</summary>
    public IReadOnlyList<ViewMark> Marks { get; init; } = [];

    /// <summary>The colour of a copper layer, as ARGB; null for a set of its own.</summary>
    public Func<int, uint>? ColorOf { get; init; }
}

/// <summary>
/// Draws part of a board, and nothing outside it, on any <see cref="IRenderContext"/>: chosen layers, some nets bright and the
/// rest dimmed, what is still to be routed, and coordinates along the edges.
/// </summary>
public sealed class BoardView
{
    private const uint Background = 0xFF0B0D10, Board = 0xFF171B20, Edge = 0xFFE8E2A0, Ink = 0xFFD8DEE6, Hole = 0xFF050607;
    private static readonly uint[] Inner = [0xFFC9A227, 0xFF3FB56B, 0xFFB07CE8, 0xFF2FC4C4, 0xFFE07B39, 0xFF8FBF3A, 0xFFE05C9A, 0xFF6C8FE8, 0xFFB8A58A, 0xFF4FA98B, 0xFFD6C65A, 0xFF9A86C9];

    private readonly LayoutBoard _board;
    private readonly BoardViewOptions _options;
    private readonly Pt _corner;            // the area's lower left
    private readonly double _scale;         // pixels to a raw unit
    private readonly double _wide, _high;   // of the area, in pixels
    private readonly double _margin;
    private readonly HashSet<string>? _bright;

    /// <summary>Reads a board.</summary>
    /// <param name="board">The board.</param>
    /// <param name="options">What to show; null for the defaults.</param>
    public BoardView(IPcbDocument board, BoardViewOptions? options = null)
    {
        _options = options ?? new BoardViewOptions();
        _board = new LayoutBoard(board, new BoardRules(board));
        double x0, y0, x1, y1;
        if (_options.Area is { } area) (x0, y0, x1, y1) = (area.Min.X.ToRaw(), area.Min.Y.ToRaw(), area.Max.X.ToRaw(), area.Max.Y.ToRaw());
        else
        {
            var points = _board.Edge?.Outer ?? _board.Shapes.SelectMany(s => new[] { new Pt(s.MinX, s.MinY), new Pt(s.MaxX, s.MaxY) }).DefaultIfEmpty().ToArray();
            var room = LayoutBoard.Millimetre;
            (x0, y0, x1, y1) = (points.Min(p => p.X) - room, points.Min(p => p.Y) - room, points.Max(p => p.X) + room, points.Max(p => p.Y) + room);
        }
        if (x1 <= x0 || y1 <= y0) throw new ArgumentException("There is nothing in the area to show.", nameof(options));
        if (!(_options.Scale > 0)) throw new ArgumentException("The scale has to be more than nothing.", nameof(options));
        _corner = new Pt(x0, y0);
        _scale = _options.Scale / LayoutBoard.Millimetre;
        (_wide, _high) = ((x1 - x0) * _scale, (y1 - y0) * _scale);
        _margin = _options.ShowCoordinates ? 34 : 0;
        _bright = _options.Highlight?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        (Width, Height) = ((int)Math.Ceiling(_wide + _margin - 0.01), (int)Math.Ceiling(_high + _margin - 0.01));
    }

    /// <summary>How wide the picture is, in pixels.</summary>
    public int Width { get; }

    /// <summary>How high the picture is, in pixels.</summary>
    public int Height { get; }

    private double X(double x) => _margin + (_options.FromBottom ? _wide - (x - _corner.X) * _scale : (x - _corner.X) * _scale);
    private double Y(double y) => _high - (y - _corner.Y) * _scale;

    private uint ColorOf(int layer)
    {
        if (_options.ColorOf is { } own) return own(layer);
        var i = _board.Copper.FindIndex(c => c.Id == layer);
        return i <= 0 ? 0xFFE5484D : i == _board.Copper.Count - 1 ? 0xFF4C7DF0 : Inner[(i - 1) % Inner.Length];
    }

    private static uint Fade(uint color, double alpha) => color & 0xFFFFFF | (uint)Math.Round((color >> 24) * alpha) << 24;

    private static uint Mix(uint color, uint with, double share)
    {
        uint Part(int shift) => (uint)Math.Round((color >> shift & 0xFF) * share + (with >> shift & 0xFF) * (1 - share)) << shift;
        return 0xFF000000 | Part(16) | Part(8) | Part(0);
    }

    private bool IsBright(string? net) => _bright is null || net is not null && _bright.Contains(net);

    /// <summary>Draws the view, <see cref="Width"/> by <see cref="Height"/> pixels from the top left.</summary>
    /// <param name="context">What to draw on.</param>
    public void Draw(IRenderContext context)
    {
        context.Clear(Background);
        context.SaveState();
        context.SetClipRect(_margin, 0, _wide, _high);
        if (_board.Edge is { } edge)
        {
            context.FillContours([Ring(edge.Outer), .. _board.Cutouts.Select(c => Ring(c.Outer))], Board);
            foreach (var ring in _board.Cutouts.Prepend(edge)) Outline(context, ring.Outer, Edge, 1.5);
        }
        if (_options.ShowCoordinates) foreach (var (across, at, _) in Ticks())
        {
            if (across) context.DrawLine(at, 0, at, _high, 0x14FFFFFF, 1);
            else context.DrawLine(_margin, at, _margin + _wide, at, 0x14FFFFFF, 1);
        }

        double reach = 2 / _scale, x0 = _corner.X - reach, y0 = _corner.Y - reach, x1 = _corner.X + _wide / _scale + reach, y1 = _corner.Y + _high / _scale + reach;
        var layers = _options.Layers?.Where(l => _board.Copper.Any(c => c.Id == l)).ToList() ?? (_options.FromBottom ? _board.Copper.Select(c => c.Id).Reverse() : _board.Copper.Select(c => c.Id)).ToList();
        foreach (var bright in _bright is null ? new[] { true } : [false, true])
            foreach (var layer in Enumerable.Reverse(layers))
                foreach (var s in _board.Index.Near(layer, x0, y0, x1, y1).Where(s => !s.IsBareHole && IsBright(s.Net) == bright).OrderBy(s => s.Kind != PcbScopeTest.Zone && s.Zone is null).ThenBy(s => s.Source is IPcbPad or IPcbVia).ToList())
                {
                    var poured = s.Zone is not null || s.Kind == PcbScopeTest.Zone;
                    if (poured && !_options.ShowZones) continue;
                    // Pours let what is under them through; the rest is solid, dimmed by mixing it with the board's colour.
                    Fill(context, s, poured ? Fade(ColorOf(layer), bright ? 0.35 : 0.1) : bright ? ColorOf(layer) : Mix(ColorOf(layer), Board, 0.3));
                }

        foreach (var h in _board.Holes)
        {
            Pt a = Pt.Of(h.Start), b = Pt.Of(h.End);
            var r = h.Diameter.ToRaw() / 2.0;
            if (Math.Max(a.X, b.X) + r < x0 || Math.Min(a.X, b.X) - r > x1 || Math.Max(a.Y, b.Y) + r < y0 || Math.Min(a.Y, b.Y) - r > y1) continue;
            context.DrawLine(X(a.X), Y(a.Y), X(b.X) + 0.01, Y(b.Y), Hole, 2 * r * _scale);
        }
        if (_options.ShowParts) DrawParts(context, layers);
        if (_options.ShowNetNames) DrawNames(context, layers, x0, y0, x1, y1);
        if (_options.ShowRatsnest)
            foreach (var m in Ratsnest.Find(_board).Where(m => IsBright(m.NetName)))
                context.DrawLine(X(m.From.X.ToRaw()), Y(m.From.Y.ToRaw()), X(m.To.X.ToRaw()), Y(m.To.Y.ToRaw()), 0xE0FFFFFF, 1.2, LineStyle.Dash);
        foreach (var mark in _options.Marks)
        {
            double x = X(mark.At.X.ToRaw()), y = Y(mark.At.Y.ToRaw());
            context.DrawEllipse(x, y, 11, 11, 0xFFFFE14D, 2.5);
            if (mark.Label is { } label) Write(context, label, x + 15, y, 13, 0xFFFFE14D, TextHAlign.Left);
        }
        context.RestoreState();
        if (_options.ShowCoordinates)
        {
            context.DrawRectangle(_margin, 0, _wide, _high, 0x80FFFFFF, 1);
            foreach (var (across, at, text) in Ticks())
            {
                context.DrawLine(across ? at : _margin - 4, across ? _high : at, across ? at : _margin, across ? _high + 4 : at, Ink, 1);
                if (across) context.DrawText(text, at, _high + 7, 11, Ink, new TextRenderOptions { HorizontalAlignment = TextHAlign.Center, VerticalAlignment = TextVAlign.Top });
                else context.DrawText(text, _margin - 6, at, 11, Ink, new TextRenderOptions { HorizontalAlignment = TextHAlign.Right, VerticalAlignment = TextVAlign.Middle });
            }
        }
    }

    // Round numbers along both edges, some 60 pixels apart or more.
    private List<(bool Across, double At, string Text)> Ticks()
    {
        var ticks = new List<(bool, double, string)>();
        var step = new[] { 0.1, 0.2, 0.5, 1, 2, 5, 10, 20, 50, 100 }.FirstOrDefault(s => s * _options.Scale >= 60, 200);
        var origin = _options.Origin is { } o ? Pt.Of(o) : default;
        void Along(bool across, double from, double length)
        {
            for (var k = (long)Math.Ceiling(from / LayoutBoard.Millimetre / step); k * step * LayoutBoard.Millimetre <= from + length; k++)
            {
                var place = k * step * LayoutBoard.Millimetre;
                ticks.Add((across, across ? X(place + origin.X) : Y(place + origin.Y), (k * step).ToString("0.##", CultureInfo.InvariantCulture)));
            }
        }
        Along(true, _corner.X - origin.X, _wide / _scale);
        Along(false, _corner.Y - origin.Y, _high / _scale);
        return ticks;
    }

    private (double[] X, double[] Y) Ring(IReadOnlyList<Pt> ring) => (ring.Select(p => X(p.X)).ToArray(), ring.Select(p => Y(p.Y)).ToArray());

    private void Outline(IRenderContext context, IReadOnlyList<Pt> ring, uint color, double width)
    {
        for (var i = 0; i < ring.Count; i++)
        {
            Pt a = ring[i], b = ring[(i + 1) % ring.Count];
            context.DrawLine(X(a.X), Y(a.Y), X(b.X), Y(b.Y), color, width);
        }
    }

    private void Fill(IRenderContext context, CopperShape s, uint color)
    {
        // Lines in one go, so that a see-through colour does not add up where they meet.
        if (s.Lines.Length == 1 || s.Lines.Length > 1 && Enumerable.Range(1, s.Lines.Length - 1).Any(i => NetGraph.Length(s.Lines[i - 1].B, s.Lines[i].A) > 1))
            foreach (var (a, b) in s.Lines) context.DrawLine(X(a.X), Y(a.Y), X(b.X) + (NetGraph.Length(a, b) < 1 ? 0.01 : 0), Y(b.Y), color, Math.Max(1, 2 * s.Radius * _scale));
        else if (s.Lines.Length > 1)
        {
            var (x, y) = Ring([s.Lines[0].A, .. s.Lines.Select(l => l.B)]);
            context.DrawPolyline(x, y, color, Math.Max(1, 2 * s.Radius * _scale));
        }
        foreach (var area in s.Areas)
        {
            context.FillContours([Ring(area.Outer), .. area.Holes.Select(Ring)], color);
            if (s.Radius * _scale > 0.5) Outline(context, area.Outer, color, 2 * s.Radius * _scale);
        }
    }

    private static void Write(IRenderContext context, string text, double x, double y, double size, uint color, TextHAlign align = TextHAlign.Center)
    {
        var how = new TextRenderOptions { HorizontalAlignment = align, VerticalAlignment = TextVAlign.Middle, Bold = true };
        foreach (var (dx, dy) in new[] { (-1, 0), (1, 0), (0, -1), (0, 1) }) context.DrawText(text, x + dx, y + dy, size, 0xC0000000, how);
        context.DrawText(text, x, y, size, color, how);
    }

    private void DrawParts(IRenderContext context, List<int> layers)
    {
        foreach (var part in _board.Board.Components)
        {
            var pads = part.Pads;
            var onTop = pads.FirstOrDefault(p => p.HoleSize == Coord.Zero) is { } pad ? pad.Layer == _board.Copper[0].Id : part.Layer == _board.Copper[0].Id;
            // Only where the side it is on is shown.
            if (!layers.Contains(onTop ? _board.Copper[0].Id : _board.Copper[^1].Id)) continue;
            var color = onTop ? 0x90F2D16Bu : 0x9088B8FFu;
            var corners = new List<Pt>();
            foreach (var loop in part.Courtyard)
            {
                var ring = loop.Select(Pt.Of).ToArray();
                corners.AddRange(ring);
                Outline(context, ring, color, 1);
            }
            if (corners.Count == 0) corners.AddRange(pads.Select(p => Pt.Of(p.Location)));
            if (corners.Count == 0 || part.Designator is not { Length: > 0 } name) continue;
            double x = X((corners.Min(p => p.X) + corners.Max(p => p.X)) / 2), y = Y((corners.Min(p => p.Y) + corners.Max(p => p.Y)) / 2);
            double wide = (corners.Max(p => p.X) - corners.Min(p => p.X)) * _scale, high = (corners.Max(p => p.Y) - corners.Min(p => p.Y)) * _scale;
            var size = Math.Clamp(Math.Min(high * 0.7, wide / name.Length * 1.5), 0, 22);
            if (size < 6 || x < _margin || x > _margin + _wide || y < 0 || y > _high) continue;
            Write(context, name, x, y, size, color | 0xFF000000);
        }
    }

    private void DrawNames(IRenderContext context, List<int> layers, double x0, double y0, double x1, double y1)
    {
        // Of the layer on top only: those under it are hidden, or would be written over.
        foreach (var layer in layers.Take(1))
            foreach (var s in _board.Index.Near(layer, x0, y0, x1, y1).Where(s => s.Net is not null && s.Zone is null && IsBright(s.Net) && s.Source is IPcbPad or IPcbTrack).ToList())
            {
                var track = s.Source is IPcbTrack;
                double wide = track ? NetGraph.Length(s.Lines[0].A, s.Lines[0].B) * _scale : (s.MaxX - s.MinX) * _scale, high = track ? 2 * s.Radius * _scale : (s.MaxY - s.MinY) * _scale;
                var size = Math.Min(Math.Min(high * 0.75, 14), wide / s.Net!.Length * 1.6);
                if (size < 6) continue;
                context.SaveState();
                context.Translate(X((s.MinX + s.MaxX) / 2), Y((s.MinY + s.MaxY) / 2));
                if (track)
                {
                    var (a, b) = s.Lines[0];
                    var angle = Math.Atan2(Y(b.Y) - Y(a.Y), X(b.X) - X(a.X)) * 180 / Math.PI;
                    context.Rotate(angle > 90 ? angle - 180 : angle <= -90 ? angle + 180 : angle);
                }
                context.DrawText(s.Net, 0, 0, size, 0xFFFFFFFF, new TextRenderOptions { HorizontalAlignment = TextHAlign.Center, VerticalAlignment = TextVAlign.Middle });
                context.RestoreState();
            }
    }
}
