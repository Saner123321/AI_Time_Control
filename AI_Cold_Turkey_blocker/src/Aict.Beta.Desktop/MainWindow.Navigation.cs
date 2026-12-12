using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Aict.Beta.Desktop;

public partial class MainWindow
{
    void ConnectTrend(object sender, EventArgs e) =>
        ((DailyTrendChart)sender).HoverDayChanged += HighlightTrends;

    void HighlightTrends(DateTimeOffset? day)
    {
        var reward = RewardTrend.HighlightDay(day);
        var focus = FocusTrend.HighlightDay(day);
        RewardTrendPeriod.Visibility = day is null ? Visibility.Visible : Visibility.Collapsed;
        TrendReadout.Visibility = day is null ? Visibility.Collapsed : Visibility.Visible;
        TrendReadout.Text = day is null ? "" : $"{day:M月d日}    奖励 {reward}    ·    专注 {focus}";
    }

    void JumpToSection(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: FrameworkElement target })
            EditorScroll.ScrollToVerticalOffset(target.TranslatePoint(new Point(), EditorContent).Y);
    }

    void TrackSection(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource != EditorScroll || SectionLinks is null) return;
        var links = SectionLinks.Children.OfType<Button>();
        var active = links.LastOrDefault(link => link.Tag is FrameworkElement target &&
            target.TranslatePoint(new Point(), EditorContent).Y <= e.VerticalOffset + 1);
        if (EditorScroll.ScrollableHeight > 0 && e.VerticalOffset >= EditorScroll.ScrollableHeight - 1)
            active = links.Last();
        foreach (var link in links) Selector.SetIsSelected(link, link == active);
    }
}
