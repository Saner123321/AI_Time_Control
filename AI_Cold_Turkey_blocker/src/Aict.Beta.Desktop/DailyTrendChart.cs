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
    int hover = -1;
    internal event Action<DateTimeOffset?>? HoverDayChanged;

    internal string HighlightDay(DateTimeOffset? day)
    {
        hover = day is null ? -1 : Array.FindIndex(points, point => point.Day == day);
        InvalidateVisual();
        return hover >= 0 && points[hover].Minutes is double minutes ? $"{minutes:0.#} 分钟" : "暂无记录";
    }

    internal void SetPoints(TrendPoint[] values)
    {
        if (points.SequenceEqual(values)) return;
        points = values;
        HoverDayChanged?.Invoke(null);
        hover = -1;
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
        if (!SystemParameters.HighContrast && LineBrush is SolidColorBrush solid)
        {
            var fill = new LinearGradientBrush(solid.Color, Color.FromArgb(0, solid.Color.R, solid.Color.G, solid.Color.B), new Point(0, Top), new Point(0, baseline))
            {
                MappingMode = BrushMappingMode.Absolute, Opacity = 0.22
            };
            fill.Freeze();
            // Stop the fill at missing days, just like the line.
            var area = new StreamGeometry();
            using (var path = area.Open())
            {
                for (int i = 0; i < points.Length; i++)
                {
                    if (points[i].Minutes is not double minutes) continue;
                    if (i == 0 || points[i - 1].Minutes is null)
                        path.BeginFigure(new Point(Position(i), baseline), true, true);
                    path.LineTo(Plot(i, minutes), false, false);
                    if (i == points.Length - 1 || points[i + 1].Minutes is null)
                        path.LineTo(new Point(Position(i), baseline), false, false);
                }
            }
            area.Freeze();
            dc.DrawGeometry(fill, null, area);
        }
        if (hover >= 0)
            dc.DrawLine(new Pen(muted, 1) { DashStyle = DashStyles.Dot },
                new Point(Position(hover), Top), new Point(Position(hover), baseline));
        var line = new Pen(LineBrush, 2.2);
        Point Plot(int i, double minutes) => new(Position(i), baseline - minutes / ceiling * (baseline - Top));
        for (int i = 0; i < points.Length; i++)
        {
            if (points[i].Minutes is not double minutes) continue;
            var point = Plot(i, minutes);
            if (i > 0 && points[i - 1].Minutes is double previous)
                dc.DrawLine(line, Plot(i - 1, previous), point);
        }
        var center = TryFindResource("Field") as Brush ?? SystemColors.WindowBrush;
        for (int i = 0; i < points.Length; i++)
        {
            if (points[i].Minutes is not double minutes) continue;
            double radius = i == hover ? 4.5 : 2.6;
            dc.DrawEllipse(center,
                line, Plot(i, minutes), radius, radius);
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
        int index = (int)Math.Round(fraction * (points.Length - 1));
        if (hover != index) HoverDayChanged?.Invoke(points[index].Day);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        HoverDayChanged?.Invoke(null);
    }
}
