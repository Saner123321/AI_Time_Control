using System.Windows;
using System.Windows.Data;
using Aict.Core;

namespace Aict.Beta.Desktop;

internal partial class StatisticsWindow : Window
{
    sealed record Entry(string 日期, string 时区, string 类别, string 名称, double 已知分钟, double 未知分钟);
    Entry[] rows = [];

    public StatisticsWindow(BetaConnection connection)
    {
        InitializeComponent();
        Ui.Frame(this);
        foreach (var choice in new[] { All, Apps, Sites, Gaps })
            choice.Checked += (_, _) => Filter();
        Query.TextChanged += (_, _) => Filter();
        Clear.Click += (_, _) => { Query.Clear(); Query.Focus(); };

        async Task Load()
        {
            try
            {
                var reply = await connection.CallAsync(new() { Command = Command.GetActivities });
                if (!reply.Ok) { Status.Text = reply.Message; return; }
                ShowActivities(reply.Activities ?? [], reply.Message);
            }
            catch (Exception e) { Status.Text = "统计未能读取：" + e.Message; }
        }
        RefreshButton.Click += async (_, _) => await Load();
        Loaded += async (_, _) => await Load();
    }

    internal void ShowActivities(IEnumerable<ActivityCounter> activities, string message)
    {
        rows = activities.Select(r => new Entry(r.Day, r.Zone,
            r.Kind switch { "app" => "应用", "site" => "网站", _ => "缺口" },
            r.Name, Math.Round(TimeSpan.FromTicks(r.KnownTicks).TotalMinutes, 2),
            Math.Round(TimeSpan.FromTicks(r.UnknownTicks).TotalMinutes, 2))).ToArray();
        // Keep the scale fixed when narrowing the view.
        Table.Tag = Math.Max(1, rows.Select(r => r.已知分钟).DefaultIfEmpty().Max());
        Table.ItemsSource = rows;
        All.Content = $"全部  {rows.Length}";
        Apps.Content = $"应用  {rows.Count(r => r.类别 == "应用")}";
        Sites.Content = $"网站  {rows.Count(r => r.类别 == "网站")}";
        Gaps.Content = $"缺口  {rows.Count(r => r.类别 == "缺口")}";
        Status.Text = message;
        Filter();
    }

    void Filter()
    {
        string? kind = Apps.IsChecked == true ? "应用" : Sites.IsChecked == true ? "网站" : Gaps.IsChecked == true ? "缺口" : null;
        string query = Query.Text.Trim();
        Placeholder.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Clear.Visibility = Query.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var view = CollectionViewSource.GetDefaultView(rows);
        view.Filter = item => item is Entry row && (kind is null || row.类别 == kind)
            && (query.Length == 0 || row.名称.Contains(query, StringComparison.OrdinalIgnoreCase) || row.日期.Contains(query));
        Count.Text = $"显示 {Table.Items.Count} / {rows.Length} 条";
        Empty.Text = rows.Length == 0 ? "暂无使用记录" : Table.Items.Count == 0 ? "没有匹配的记录" : "";
    }
}
