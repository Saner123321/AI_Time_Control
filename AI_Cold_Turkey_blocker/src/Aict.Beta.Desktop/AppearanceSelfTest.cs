using System.IO;
using System.Text.Json;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Aict.Core;

namespace Aict.Beta.Desktop;

internal static class AppearanceSelfTest
{
    static readonly AppearanceSettings Expected = new()
    {
        Theme = ColorMode.Dark, Material = WindowMaterial.Acrylic, Fit = WallpaperFit.Fit,
        Scope = WallpaperScope.Workspace, Opacity = 67, Blur = 14
    };

    public static async Task Run(MainWindow main, BetaConnection connection, string output)
    {
        var appearance = AppearanceController.Instance!;
        await appearance.Ready;
        string path = Path.Combine(output, "wallpaper-fixture.png");
        CreateFixture(path);
        string invalidPicture = Path.Combine(output, "invalid-wallpaper.png");
        File.WriteAllText(invalidPicture, "invalid image");
        string invalidSettings = Path.Combine(output, "invalid-appearance.json");
        File.WriteAllText(invalidSettings, "{");
        Require(new AppearanceStore(invalidSettings).Load() == new AppearanceSettings(), "损坏的外观配置未恢复默认");

        var systemInk = ((SolidColorBrush)main.Foreground).Color;
        TestNativeFrame(main, appearance);
        var initial = appearance.Current;
        var editor = Find<ScrollViewer>(main, "EditorScroll");
        var links = Find<StackPanel>(main, "SectionLinks").Children.OfType<Button>().ToArray();
        double width = main.Width, height = main.Height;
        main.Width = main.MinWidth;
        main.Height = main.MinHeight;
        await Idle(main);
        foreach (var link in links.Reverse())
        {
            link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle(main);
            var target = (FrameworkElement)link.Tag;
            var offset = target.TranslatePoint(new Point(), Find<StackPanel>(main, "EditorContent")).Y;
            Require(Math.Abs(editor.VerticalOffset - Math.Min(editor.ScrollableHeight, offset)) < 2,
                $"分区跳转偏移错误 · {link.Content}");
            Require(System.Windows.Controls.Primitives.Selector.GetIsSelected(link), $"分区没有高亮 · {link.Content}");
        }
        await Render(main, Path.Combine(output, "compact.png"));
        var reward = Find<DailyTrendChart>(main, "RewardTrend");
        var focus = Find<DailyTrendChart>(main, "FocusTrend");
        var sample = DateTimeOffset.FromUnixTimeMilliseconds(1797004800000);
        Require(reward.HighlightDay(sample) == "暂无记录" && focus.HighlightDay(sample) == "暂无记录",
            "缺失的趋势记录应保留为空");
        Require(reward.HighlightDay(sample.AddDays(1)) == "15 分钟" && focus.HighlightDay(sample.AddDays(1)) == "58 分钟",
            "联动趋势未按同一天显示");
        reward.HighlightDay(null);
        focus.HighlightDay(null);
        main.Width = width;
        main.Height = height;
        editor.ScrollToHome();

        var dialog = new AppearanceWindow(appearance) { Owner = main };
        await ShowDialog(dialog, async () =>
        {
            Find<ComboBox>(dialog, "ThemeChoice").SelectedIndex = (int)ColorMode.Light;
            Find<ComboBox>(dialog, "MaterialChoice").SelectedIndex = (int)WindowMaterial.Solid;
            var lightInk = ((SolidColorBrush)main.Foreground).Color;
            await Render(main, Path.Combine(output, "light.png"));
            await dialog.SelectWallpaperAsync(path);
            Require(appearance.Image is { PixelWidth: 2560, IsFrozen: true }, "壁纸未按尺寸上限解码");
            await dialog.SelectWallpaperAsync(invalidPicture);
            Require(appearance.Current.WallpaperPath == path && Find<TextBlock>(dialog, "Status").IsVisible, "无效图片没有保留预览");

            var scopes = new[] { "WholeWallpaper", "WorkspaceWallpaper", "SidebarWallpaper" };
            var previews = new[] { "WholePreview", "WorkspacePreview", "SidebarPreview" };
            for (int scope = 0; scope < scopes.Length; scope++)
            {
                Find<ComboBox>(dialog, "ScopeChoice").SelectedIndex = scope;
                for (int layer = 0; layer < scopes.Length; layer++)
                {
                    var expected = scope == layer && !appearance.HighContrast ? Visibility.Visible : Visibility.Collapsed;
                    Require(Find<WallpaperLayer>(main, scopes[layer]).Visibility == expected, "主窗口壁纸范围错误");
                    Require(Find<WallpaperLayer>(dialog, previews[layer]).Visibility == expected, "预览壁纸范围错误");
                }
            }

            Find<ComboBox>(dialog, "ScopeChoice").SelectedIndex = (int)Expected.Scope;
            var backdrop = Find<WallpaperLayer>(main, "WorkspaceWallpaper");
            var imageVisual = (Border)backdrop.Children[0];
            Stretch[] expectedStretch = [Stretch.UniformToFill, Stretch.Uniform, Stretch.Fill, Stretch.None];
            for (int i = 0; i < expectedStretch.Length; i++)
            {
                Find<ComboBox>(dialog, "FitChoice").SelectedIndex = i;
                if (!appearance.HighContrast)
                    Require(((ImageBrush)imageVisual.Background).Stretch == expectedStretch[i], "壁纸显示模式错误");
            }

            Find<Slider>(dialog, "ImageOpacity").Value = 0;
            Require(backdrop.Visibility == Visibility.Collapsed, "零不透明度未隐藏壁纸");
            Find<Slider>(dialog, "ImageOpacity").Value = Expected.Opacity;
            Find<Slider>(dialog, "ImageBlur").Value = Expected.Blur;
            if (!appearance.HighContrast)
                Require(backdrop.Opacity == .67 && imageVisual.Effect is BlurEffect { Radius: 14 }, "壁纸模糊或不透明度错误");

            Find<ComboBox>(dialog, "ThemeChoice").SelectedIndex = (int)ColorMode.Dark;
            if (!appearance.HighContrast)
                Require(lightInk != ((SolidColorBrush)main.Foreground).Color, "深色主题未刷新主窗口");
            Find<ComboBox>(dialog, "ThemeChoice").SelectedIndex = (int)ColorMode.System;
            Require(initial.Theme != ColorMode.System || systemInk == ((SolidColorBrush)main.Foreground).Color, "跟随系统未恢复系统配色");
        });
        Require(appearance.Current == initial, "关闭外观设置未撤回预览");

        dialog = new AppearanceWindow(appearance) { Owner = main };
        await ShowDialog(dialog, async () =>
        {
            await dialog.SelectWallpaperAsync(path);
            Find<ComboBox>(dialog, "ThemeChoice").SelectedIndex = (int)Expected.Theme;
            Find<ComboBox>(dialog, "MaterialChoice").SelectedIndex = (int)Expected.Material;
            Find<ComboBox>(dialog, "FitChoice").SelectedIndex = (int)Expected.Fit;
            Find<ComboBox>(dialog, "ScopeChoice").SelectedIndex = (int)Expected.Scope;
            Find<Slider>(dialog, "ImageOpacity").Value = Expected.Opacity;
            Find<Slider>(dialog, "ImageBlur").Value = Expected.Blur;
            await Render(dialog, Path.Combine(output, "appearance.png"));
            var save = Find<Button>(dialog, "SaveButton");
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, save));
        });
        Require(appearance.Current == Expected with { WallpaperPath = path }, "保存外观后配置不一致");
        await Render(main, Path.Combine(output, "wallpaper.png"));

        using var rewards = new RewardClient(output, output);
        foreach (var (window, file) in new (Window, string)[]
        {
            (new RewardWindow(connection, rewards), "rewards.png"),
            (new FocusWindow(connection), "focus.png"),
            (new StatisticsWindow(connection), "statistics.png"),
            (new SettingsWindow(connection), "settings.png"),
            (new BrowserWindow(connection), "browser.png"),
            (new DiagnosticsWindow(connection), "diagnostics.png")
        })
        {
            window.Owner = main;
            await ShowDialog(window, async () =>
            {
                await Idle(window);
                if (window is StatisticsWindow statistics)
                {
                    statistics.Width = statistics.MinWidth;
                    statistics.Height = statistics.MinHeight;
                    statistics.ShowActivities(Enumerable.Range(1, 1600).Select(i =>
                        new ActivityCounter("2026-12-11", "Asia/Shanghai", "site", "", $"site{i}.example.org", i * TimeSpan.TicksPerSecond, 0)), "界面自测");
                    await Idle(statistics);
                    Require(statistics.Table.Items.Count == 1600 && statistics.Table.ItemContainerGenerator.ContainerFromIndex(1599) is null,
                        "统计长列表没有虚拟化");
                    Require(statistics.Table.Columns.All(c => c.ActualWidth >= 80), "小窗口统计列过窄");
                    await Render(statistics, Path.Combine(output, "statistics-compact.png"));
                    statistics.Width = 990;
                    statistics.Height = 700;
                    statistics.ShowActivities([
                        new("2026-12-10", "上海", "app", "", "文档编辑器", TimeSpan.FromMinutes(35).Ticks, 0),
                        new("2026-12-10", "上海", "site", "", "docs.example.org", TimeSpan.FromMinutes(16).Ticks, 0),
                        new("2026-12-10", "上海", "app", "", "音乐播放器", TimeSpan.FromMinutes(8).Ticks, 0),
                        new("2026-12-11", "上海", "gap", "", "观察缺口", 0, TimeSpan.FromMinutes(3).Ticks),
                        new("2026-12-11", "上海", "site", "", "learn.example.org", TimeSpan.FromMinutes(24).Ticks, 0)
                    ], "界面自测 · 示例数据");
                    statistics.Sites.IsChecked = true;
                    statistics.Query.Text = "DOCS";
                    await Idle(window);
                    Require(statistics.Table.Items.Count == 1 && FindVisual<ProgressBar>(statistics.Table).Maximum == 35,
                        "筛选后统计数量或时长比例异常");
                    statistics.Query.Text = "不存在";
                    Require(statistics.Table.Items.Count == 0, "统计空结果异常");
                    statistics.Clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    statistics.Gaps.IsChecked = true;
                    Require(statistics.Table.Items.Count == 1, "缺口筛选异常");
                    statistics.All.IsChecked = true;
                    Require(statistics.Table.Items.Count == 5, "统计未恢复完整列表");
                    var theme = appearance.Current;
                    appearance.Preview(theme with { Theme = ColorMode.Light }, appearance.Image);
                    await Render(statistics, Path.Combine(output, "statistics-light.png"));
                    appearance.Preview(theme, appearance.Image);
                }
                if (window is RewardWindow reward)
                {
                    using var sample = JsonDocument.Parse("""
                        {"balance":85,"earned_today":35,"focus_seconds":4380,"regular_today":35,"cap":60,
                         "daily_rule":{"level":2,"reason":"full","focus_minutes":25,"cards_per_minute":3,"card_cap":20,"full_bonus":10},
                         "windows":{"supported":true,"group_id":"example","ends":1797004800000,"eligible":true},
                         "sync":{"Anki":"已同步","Todoist":"已同步"},"tasks":[],
                         "audit":[{"at":1797004800000,"kind":"earned","minutes":10,"detail":"focus_block"},
                                  {"at":1797003000000,"kind":"redeemed","minutes":10,"detail":"windows"},
                                  {"at":1797002400000,"kind":"earned","minutes":1,"detail":"anki_card_created"},
                                  {"at":1797001000000,"kind":"earned","minutes":5,"detail":"first_10m"}]}
                        """);
                    reward.rules.ItemsSource = new[] { new RuleGroup { Id = Guid.NewGuid(), Name = "休闲时间" } };
                    reward.rules.SelectedIndex = 0;
                    reward.PresentAccount(sample.RootElement);
                    Require(reward.redeem.IsEnabled && reward.redeemAll.IsEnabled && !reward.minutes.IsReadOnly && reward.audit.Items.Count == 4
                        && reward.FocusValue.Text == "73 分 0 秒" && reward.RegularProgress.Value == 35, "奖励摘要或兑换显示异常");
                    var theme = appearance.Current;
                    appearance.Preview(theme with { Theme = ColorMode.Light }, appearance.Image);
                    await Render(reward, Path.Combine(output, "rewards-light.png"));
                    appearance.Preview(theme, appearance.Image);
                    using var exact = JsonDocument.Parse(sample.RootElement.GetRawText().Replace("\"balance\":85", "\"balance\":60"));
                    reward.PresentAccount(exact.RootElement);
                    Require(reward.redeemAll.IsEnabled && !reward.minutes.IsReadOnly, "余额满 60 分钟时未开放自选和全部兑换");
                    reward.minutes.Text = "48";
                    using var below = JsonDocument.Parse(sample.RootElement.GetRawText().Replace("\"balance\":85", "\"balance\":59"));
                    reward.PresentAccount(below.RootElement);
                    Require(reward.redeem.IsEnabled && !reward.redeemAll.IsEnabled && reward.minutes.IsReadOnly
                        && reward.minutes.Text == "10", "余额不足 60 分钟时未恢复固定兑换");
                    using var waiting = JsonDocument.Parse("""
                        {"balance":null,"windows":{"supported":false,"group_id":null},"sync":{},"tasks":[],"audit":[]}
                        """);
                    reward.PresentAccount(waiting.RootElement);
                    Require(!reward.redeem.IsEnabled && !reward.redeemAll.IsEnabled && reward.minutes.IsReadOnly && reward.BalanceValue.Text == "—"
                        && reward.RegularProgress.Visibility == Visibility.Collapsed, "等待同步时显示了过期奖励");
                    reward.Width = reward.MinWidth;
                    reward.Height = reward.MinHeight;
                    await Render(reward, Path.Combine(output, "rewards-compact.png"));
                    reward.Width = 926;
                    reward.Height = 785;
                    reward.PresentAccount(sample.RootElement);
                }
                await Render(window, Path.Combine(output, file));
            });
        }
    }

    public static async Task CheckRestart(AppearanceController appearance)
    {
        await appearance.Ready;
        string output = Path.Combine(Platform.Package, "ui-self-test");
        Require(appearance.Current == Expected with { WallpaperPath = Path.Combine(output, "wallpaper-fixture.png") }, "新进程未恢复保存的外观");
        Require(appearance.Image is { PixelWidth: 2560 }, "新进程未恢复壁纸");
        File.WriteAllText(Path.Combine(output, "appearance-restart.json"),
            PolicyJson.Serialize(new { passed = true, appearance.Current, wallpaperLoaded = true }));
    }

    public static async Task Render(Window window, string path)
    {
        await Idle(window);
        var content = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
        var size = new Rect(0, 0, content.ActualWidth, content.ActualHeight);
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle((Brush)window.FindResource("Canvas"), null, size);
            var brush = new VisualBrush(content)
            {
                ViewboxUnits = BrushMappingMode.Absolute, Viewbox = size,
                Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top
            };
            context.DrawRectangle(brush, null, size);
        }
        SaveBitmap(drawing, (int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height), path);
    }

    public static Task Idle(Window window) => window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle).Task;

    static async Task ShowDialog(Window dialog, Func<Task> exercise)
    {
        Exception? failure = null;
        dialog.ShowActivated = false;
        dialog.ShowInTaskbar = false;
        dialog.Loaded += async (_, _) =>
        {
            try { await exercise(); }
            catch (Exception error) { failure = error; }
            finally { if (dialog.IsVisible) dialog.Close(); }
        };
        await dialog.Dispatcher.InvokeAsync(() => dialog.ShowDialog());
        if (failure is not null) ExceptionDispatchInfo.Throw(failure);
    }

    static T Find<T>(FrameworkElement window, string name) where T : FrameworkElement => (T)window.FindName(name);
    static T FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        var pending = new Queue<DependencyObject>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var node))
        {
            if (node is T result) return result;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                pending.Enqueue(VisualTreeHelper.GetChild(node, i));
        }
        throw new InvalidOperationException($"界面没有呈现 {typeof(T).Name}");
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static void TestNativeFrame(Window window, AppearanceController appearance)
    {
        if (!DesktopBackdrop.IsSupported || appearance.HighContrast) return;
        if (PresentationSource.FromVisual(window) is not HwndSource source)
            throw new InvalidOperationException("主窗口没有可验证的 HWND。");
        bool dark = ((SolidColorBrush)window.Foreground).Color.R > 128;
        try
        {
            foreach (var (material, value) in new[] { (WindowMaterial.Mica, 2), (WindowMaterial.Acrylic, 3), (WindowMaterial.Solid, 1) })
            {
                DesktopBackdrop.Apply(window, source, material, dark, false);
                Require(DwmGetWindowAttribute(source.Handle, 38, out int actual, sizeof(int)) >= 0 && actual == value,
                    $"无法确认 Windows 窗口材质 {material}。");
            }
        }
        finally { DesktopBackdrop.Apply(window, source, appearance.EffectiveMaterial, dark, false); }
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    static void CreateFixture(string path)
    {
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            var wash = new LinearGradientBrush(Color.FromRgb(12, 62, 103), Color.FromRgb(126, 237, 205), 27);
            context.DrawRectangle(wash, null, new Rect(0, 0, 2600, 1460));
            context.DrawEllipse(Brushes.White, null, new Point(1920, 430), 240, 240);
            context.DrawEllipse(new SolidColorBrush(Color.FromRgb(62, 56, 128)), null, new Point(800, 1850), 1290, 1190);
        }
        SaveBitmap(drawing, 2600, 1460, path);
    }

    static void SaveBitmap(Visual visual, int width, int height, string path)
    {
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        encoder.Save(output);
    }
}
