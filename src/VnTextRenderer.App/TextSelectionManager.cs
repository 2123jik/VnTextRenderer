using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using VnTextRenderer.Core;

namespace VnTextRenderer.App;

public sealed class TextSelectionManager
{
    private List<RenderedGlyph> _selectable = new();

    public bool HasSelection { get; private set; }
    public string SelectedText { get; private set; } = string.Empty;

    public void UpdateGlyphs(IEnumerable<RenderedGlyph> glyphs)
    {
        _selectable = glyphs.Where(g => !g.IsRuby).ToList();
    }

    public void Clear(Canvas selectionCanvas)
    {
        selectionCanvas.Children.Clear();
        HasSelection = false;
        SelectedText = string.Empty;
    }

    public void UpdateSelection(Point p1, Point p2, RenderSettings settings, Canvas canvas)
    {
        canvas.Children.Clear();
        if (_selectable.Count == 0)
        {
            Clear(canvas);
            return;
        }

        int i1 = FindIndex(p1, settings);
        int i2 = FindIndex(p2, settings);
        if (i1 < 0 || i2 < 0)
        {
            Clear(canvas);
            return;
        }

        int start = Math.Min(i1, i2);
        int end = Math.Max(i1, i2);

        var sb = new StringBuilder();
        var brush = new SolidColorBrush(ParseColor(settings.SelectionColorHex, Color.FromArgb(130, 51, 153, 255)));
        double scale = Math.Clamp(settings.FontSizeScale, 0.5, 2.0);
        int prevTop = _selectable[start].Top;

        for (int i = start; i <= end; i++)
        {
            var g = _selectable[i];
            if (Math.Abs(g.Top - prevTop) > 10)
            {
                sb.AppendLine();
                prevTop = g.Top;
            }
            sb.Append(g.Text);

            double s = Math.Max(4, g.FontSize * scale);
            var rect = new Rectangle
            {
                Width = s,
                Height = s,
                Fill = brush
            };
            Canvas.SetLeft(rect, g.Left + settings.OffsetX);
            Canvas.SetTop(rect, g.Top + settings.OffsetY);
            canvas.Children.Add(rect);
        }

        SelectedText = sb.ToString();
        HasSelection = !string.IsNullOrEmpty(SelectedText);
    }

    private int FindIndex(Point p, RenderSettings settings)
    {
        int bestIdx = 0;
        double bestScore = double.MaxValue;
        double scale = Math.Clamp(settings.FontSizeScale, 0.5, 2.0);

        for (int i = 0; i < _selectable.Count; i++)
        {
            var g = _selectable[i];
            double s = g.FontSize * scale;
            double cx = g.Left + settings.OffsetX + s * 0.5;
            double cy = g.Top + settings.OffsetY + s * 0.5;

            double dy = Math.Max(0, Math.Abs(p.Y - cy) - s * 0.5);
            double dx = Math.Abs(p.X - cx);
            double score = dy * 100.0 + dx;

            if (score < bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private static Color ParseColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try { return (Color)ColorConverter.ConvertFromString(hex.Trim()); }
        catch { return fallback; }
    }
}