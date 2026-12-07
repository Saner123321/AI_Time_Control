using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Aict.Core;

namespace Aict.Beta.Desktop;

public partial class FocusWindow : Window {
    readonly BetaConnection connection;
    readonly DispatcherTimer refresh = new() {Interval = TimeSpan.FromSeconds(1.5)};
    FocusStatus? active;
    bool busy,loadedTask;

    public FocusWindow(BetaConnection connection) {
        this.connection = connection;
        InitializeComponent();
        AppearanceController.Instance?.Attach(this);
        SaveButton.IsEnabled = false;
        refresh.Tick += async (_, _) => await ReadStatus();
        Loaded += async (_, _) => {refresh.Start(); await ReadStatus();};
        Closed += (_, _) => refresh.Stop();
    }

    async Task ReadStatus() {
        if (busy) return;
        busy = true;
        try {
            var response = await connection.CallAsync(new());
            if (response.Status is {} status) Show(status.Focus);
            else SessionText.Text = response.Message;
        } catch {
            SessionText.Text = "暂时连不上专注计划后台。";
            SaveButton.IsEnabled = false;
        } finally {busy = false;}
    }

    void Show(FocusStatus? focus) {
        active = focus;
        TaskFields.IsEnabled = focus is not null;
        SaveButton.IsEnabled = focus is not null;
        UsefulButton.IsEnabled = DistractingButton.IsEnabled = focus?.VideoKey is not null;
        ReturnButton.IsEnabled = focus?.ReturnUrl is not null;
        if (focus is null) {
            SessionText.Text = "未运行 · 请先启用 B 站限制规则";
            DecisionText.Text = VideoText.Text = "";
            return;
        }
        if (!loadedTask) {
            TaskText.Text = focus.Task;
            ReturnUrl.Text = focus.ReturnUrl ?? "";
            loadedTask = true;
        }
        SessionText.Text = focus.Task.Length == 0 ? "常态运行" : "常态运行 · " + focus.Task;
        string until = focus.LockedUntilUtc is {} end ? $"本次暂停到 {end.ToLocalTime():HH:mm:ss}。" : "";
        DecisionText.Text = until + focus.Explanation;
        VideoText.Text = focus.VideoKey is null ? "" : "最近识别：" + (focus.VideoTitle ?? focus.VideoKey);
    }

    async void SaveClick(object sender, RoutedEventArgs e) {
        string url = ReturnUrl.Text.Trim();
        var task = new FocusTaskUpdate(TaskText.Text.Trim(), url.Length == 0 ? null : url);
        try {task.Validate();}
        catch (ArgumentException error) {FeedbackText.Text = error.Message;return;}
        await Send(new() {Command = Command.UpdateFocusTask, FocusTask = task});
    }

    async Task Send(Request request) {
        if (busy) return;
        busy = true;
        try {
            var response = await connection.CallAsync(request);
            FeedbackText.Text = response.Message;
            if (response.Status is {} status) Show(status.Focus);
        } catch {FeedbackText.Text = "连接失败，操作尚未确认。";}
        finally {busy = false;}
    }

    void ReturnClick(object sender, RoutedEventArgs e) {
        if (active?.ReturnUrl is not {} url) return;
        try {
            var safe = WebsitePattern.WebUrl(url);
            Process.Start(new ProcessStartInfo(safe) {UseShellExecute = true})?.Dispose();
        } catch {FeedbackText.Text = "任务链接未能打开。";}
    }

    async void UsefulClick(object sender, RoutedEventArgs e) => await Review(FocusFeedback.Useful);
    async void DistractingClick(object sender, RoutedEventArgs e) => await Review(FocusFeedback.Distracting);

    Task Review(FocusFeedback feedback) => active is {VideoKey: {} key} focus
        ? Send(new() {Command = Command.ReviewFocus, FocusReview = new(focus.Id, key, feedback)})
        : Task.CompletedTask;
}
