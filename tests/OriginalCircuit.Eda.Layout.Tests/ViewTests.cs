using OriginalCircuit.Eda.Enums;
using OriginalCircuit.Eda.Primitives;
using OriginalCircuit.Eda.Rendering;
using Xunit;
using static OriginalCircuit.Eda.Layout.Tests.TestBoard;

namespace OriginalCircuit.Eda.Layout.Tests;

public class ViewTests
{
    // Notes what is drawn.
    private sealed class Notes : IRenderContext
    {
        public List<(double X1, double Y1, double X2, double Y2, uint Color, double Width, LineStyle Style)> Lines { get; } = [];
        public List<(string Text, double X, double Y)> Texts { get; } = [];
        public List<uint> Fills { get; } = [];
        public (double X, double Y, double W, double H)? Clip { get; private set; }
        public void Clear(uint argbColor) { }
        public void DrawLine(double x1, double y1, double x2, double y2, uint color, double width, LineStyle style = LineStyle.Solid) => Lines.Add((x1, y1, x2, y2, color, width, style));
        public void DrawArc(double cx, double cy, double rx, double ry, double startAngle, double sweepAngle, uint color, double width) { }
        public void DrawRectangle(double x, double y, double width, double height, uint color, double lineWidth) { }
        public void FillRectangle(double x, double y, double width, double height, uint color) { }
        public void DrawRoundedRectangle(double x, double y, double width, double height, double cornerRadiusX, double cornerRadiusY, uint color, double lineWidth) { }
        public void FillRoundedRectangle(double x, double y, double width, double height, double cornerRadius, uint color) { }
        public void DrawEllipse(double cx, double cy, double rx, double ry, uint color, double width) { }
        public void FillEllipse(double cx, double cy, double rx, double ry, uint color) { }
        public void DrawPolygon(ReadOnlySpan<double> xPoints, ReadOnlySpan<double> yPoints, uint color, double width) { }
        public void FillPolygon(ReadOnlySpan<double> xPoints, ReadOnlySpan<double> yPoints, uint color) { }
        public void FillContours(IReadOnlyList<(double[] X, double[] Y)> contours, uint color) => Fills.Add(color);
        public void DrawPolyline(ReadOnlySpan<double> xPoints, ReadOnlySpan<double> yPoints, uint color, double width, LineStyle style = LineStyle.Solid) { }
        public void DrawBezier(double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3, uint color, double width) { }
        public void FillPie(double cx, double cy, double rx, double ry, double startAngle, double sweepAngle, uint color) { }
        public void DrawPie(double cx, double cy, double rx, double ry, double startAngle, double sweepAngle, uint color, double lineWidth) { }
        public void DrawText(string text, double x, double y, double fontSize, uint color, string fontFamily = "Arial") => Texts.Add((text, x, y));
        public void DrawText(string text, double x, double y, double fontSize, uint color, TextRenderOptions options) => Texts.Add((text, x, y));
        public TextMetrics MeasureText(string text, double fontSize, TextRenderOptions? options = null) => default!;
        public void DrawImage(ReadOnlySpan<byte> imageData, double x, double y, double width, double height) { }
        public void SetClipRect(double x, double y, double w, double h) => Clip = (x, y, w, h);
        public void SetClipPath(IReadOnlyList<(double[] X, double[] Y)> contours) { }
        public void ResetClip() { }
        public void SaveState() { }
        public void RestoreState() { }
        public void BeginGroup(string id) { }
        public void EndGroup() { }
        public void Translate(double dx, double dy) { }
        public void Rotate(double angleDegrees) { }
        public void Scale(double sx, double sy) { }
    }

    private static TestBoard Board()
    {
        var b = new TestBoard(40, 30);
        b.AddPad("A", 5, 5);
        b.AddPad("A", 15, 5);
        b.AddPad("A", 15, 12);
        b.CreateTrack(P(5, 5), P(15, 5), Mm(0.5), 1, "A");
        b.CreateTrack(P(2, 8), P(20, 8), Mm(0.3), 2, "B");
        b.CreateTrack(P(30, 25), P(35, 25), Mm(0.7), 1, "A");
        return b;
    }

    [Fact]
    public void A_view_shows_its_area_at_its_scale_and_nothing_else()
    {
        var view = new BoardView(Board(), new BoardViewOptions { Area = new CoordRect(P(0, 0), P(20, 10)), Scale = 10, ShowCoordinates = false });
        Assert.Equal((200, 100), (view.Width, view.Height));
        var notes = new Notes();
        view.Draw(notes);
        var clip = notes.Clip!.Value;
        Assert.Equal((0.0, 0.0, 200.0, 100.0), (clip.X, clip.Y, Math.Round(clip.W, 3), Math.Round(clip.H, 3)));
        var track = Assert.Single(notes.Lines, l => Math.Abs(l.Width - 5) < 0.01);
        Assert.Equal((50.0, 50.0, 150.0, 50.0), (Math.Round(track.X1, 2), Math.Round(track.Y1, 2), Math.Round(track.X2, 2), Math.Round(track.Y2, 2)));
        Assert.DoesNotContain(notes.Lines, l => Math.Abs(l.Width - 7) < 0.01);
        // From below, left and right change over.
        var below = new Notes();
        new BoardView(Board(), new BoardViewOptions { Area = new CoordRect(P(0, 0), P(20, 10)), Scale = 10, ShowCoordinates = false, FromBottom = true }).Draw(below);
        Assert.Contains(below.Lines, l => Math.Abs(l.Width - 5) < 0.01 && Math.Abs(l.X1 - 150) < 0.01 && Math.Abs(l.X2 - 50) < 0.01);
    }

    [Fact]
    public void Layers_are_chosen_and_other_nets_dimmed()
    {
        var notes = new Notes();
        new BoardView(Board(), new BoardViewOptions { Scale = 10, Layers = [1], ShowCoordinates = false }).Draw(notes);
        Assert.DoesNotContain(notes.Lines, l => Math.Abs(l.Width - 3) < 0.01);
        var bright = new Notes();
        new BoardView(Board(), new BoardViewOptions { Scale = 10, Highlight = ["A"], ShowCoordinates = false, ColorOf = _ => 0xFFFFFFFF }).Draw(bright);
        Assert.Equal(0xFFFFFFFF, bright.Lines.First(l => Math.Abs(l.Width - 5) < 0.01).Color);
        Assert.True((bright.Lines.Single(l => Math.Abs(l.Width - 3) < 0.01).Color & 0xFF) < 0x80);
    }

    [Fact]
    public void Coordinates_count_from_the_origin_and_missing_connections_are_drawn()
    {
        var b = Board();
        var missing = Assert.Single(Ratsnest.Find(b));
        Assert.Equal(("A", 7.0), (missing.NetName, Math.Round(missing.Length.ToMm(), 3)));
        var notes = new Notes();
        new BoardView(b, new BoardViewOptions { Area = new CoordRect(P(0, 0), P(20, 20)), Scale = 30, ShowRatsnest = true, Origin = P(10, 10) }).Draw(notes);
        Assert.Single(notes.Lines, l => l.Style == LineStyle.Dash);
        Assert.Equal(2, notes.Texts.Count(t => t.Text == "-10"));
        var zero = notes.Texts.Where(t => t.Text == "0").OrderByDescending(t => t.Y).First();
        Assert.Equal(34 + 10 * 30, zero.X, 1);
    }
}
