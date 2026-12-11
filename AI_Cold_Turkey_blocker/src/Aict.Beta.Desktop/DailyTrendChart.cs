using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Aict.Beta.Desktop;

internal sealed record TrendPoint(DateTimeOffset Day, double? Minutes);

public sealed class DailyTrendChart : FrameworkElement
{
    const double Left = 48, Right = 10, Top = 10, Bottom = 23;
    public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(nameof(LineBrush),
        typeof(Brush), typeof(DailyTrendChart), new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush LineBrush
    {
        get => (Brush)GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    TrendPoint[] points = [];

    internal void SetPoints(TrendPoint[] values)
    {
        if (points.SequenceEqual(values)) return;
        points = values;
        InvalidateVisual();
    }

    double PlotWidth => Math.Max(0, ActualWidth - Left - Right);
    double Position(int index) => Left + (points.Length == 1 ? PlotWidth / 2 : PlotWidth * index / (points.Length - 1));

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var muted = TryFindResource("Muted") as Brush ?? SystemColors.GrayTextBrush;
        var outline = TryFindResource("Outline") as Brush ?? muted;
        if (PlotWidth <= 0 || ActualHeight <= Top + Bottom) return;
        if (points.Max(point => point.Minutes) is not double peak)
        {
            Label(dc, "暂无记录", ActualWidth / 2, ActualHeight / 2 - 8, muted, 0.5);
            return;
        }
        double ceiling = Math.Max(10, Math.Ceiling(peak / 10) * 10);
        double baseline = ActualHeight - Bottom;
        var grid = new Pen(outline, 1);
        dc.DrawLine(grid, new Point(Left, Top), new Point(Left + PlotWidth, Top));
        dc.DrawLine(grid, new Point(Left, baseline), new Point(Left + PlotWidth, baseline));
        Label(dc, $"{ceiling:0} 分", Left - 6, Top - 6, muted, 1);
        Label(dc, "0", Left - 6, baseline - 7, muted, 1);
        var line = new Pen(LineBrush, 2.2);
        Point? previous = null;
        for (int index = 0; index < points.Length; index++)
        {
            if (points[index].Minutes is not double value)
            {
                previous = null;
                continue;
            }
            var point = new Point(Position(index), baseline - value / ceiling * (baseline - Top));
            if (previous is { } from) dc.DrawLine(line, from, point);
            dc.DrawEllipse(LineBrush, null, point, 2.8, 2.8);
            previous = point;
        }
        foreach (int index in new[] { 0, points.Length / 2, points.Length - 1 }.Distinct())
        {
            double align = index == 0 ? 0 : index == points.Length - 1 ? 1 : 0.5;
            Label(dc, points[index].Day.ToString("M/d", CultureInfo.InvariantCulture), Position(index), baseline + 5, muted, align);
        }
    }

    void Label(DrawingContext dc, string label, double x, double y, Brush brush, double align)
    {
        var text = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 11, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(text, new Point(x - text.Width * align, y));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (points.Length == 0 || PlotWidth <= 0) return;
        double fraction = Math.Clamp((e.GetPosition(this).X - Left) / PlotWidth, 0, 1);
        var point = points[(int)Math.Round(fraction * (points.Length - 1))];
        string label = point.Minutes is double value ? $"{value:0.#} 分钟" : "暂无记录";
        ToolTip = $"{point.Day:M月d日} · {label}";
    }
}
