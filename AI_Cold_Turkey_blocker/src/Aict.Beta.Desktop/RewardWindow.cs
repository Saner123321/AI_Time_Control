using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Aict.Core;
using Microsoft.Win32;

namespace Aict.Beta.Desktop;

internal sealed partial class RewardWindow : Window
{
    readonly BetaConnection connection;
    readonly RewardClient client;
    readonly ComboBox tasks = new() { DisplayMemberPath = nameof(RewardTask.Label), MinWidth = 210 };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
    RuleGroup[] options = [];
    int? availableMinutes;
    bool busy;

    sealed record RewardTask(string Label, string? Event);

    public RewardWindow(BetaConnection connection, RewardClient client)
    {
        this.connection = connection;
        this.client = client;
        InitializeComponent();
        Ui.Frame(this);
        bind.Click += async (_, _) => await Run(Bind);
        redeem.Click += async (_, _) => await Run(() => Redeem(ReadMinutes(minutes)));
        redeemAll.Click += async (_, _) => await Run(() => Redeem(availableMinutes
            ?? throw new InvalidOperationException("请刷新可用余额。"), all: true));
        refresh.Click += async (_, _) => await Run(Refresh);
        pairPhone.Click += async (_, _) => await Run(PairPhone);
        Ui.Section(other, "导入专注记录");
        var pattern = new TextBox { ToolTip = "自定义日志表达式，留空使用标准 JSONL", MinWidth = 320 };
        Ui.Text(other, "MacroDroid 日志表达式（标准 JSONL 留空）");
        other.Children.Add(pattern);
        Action(other, "导入专注日志…", async () =>
        {
            var picker = new OpenFileDialog { Filter = "日志|*.txt;*.jsonl;*.log|所有文件|*.*" };
            if (picker.ShowDialog(this) != true) return;
            if (new FileInfo(picker.FileName).Length > 1_000_000) throw new IOException("日志过大，请选取较小的文件。");
            string text = await File.ReadAllTextAsync(picker.FileName);
            var result = await client.Call("macro.import", new { text, pattern = pattern.Text });
            message.Text = $"导入 {result.GetProperty("inserted").GetInt32()} 条，获得 {result.GetProperty("earned").GetInt32()} 分钟。";
            await Refresh();
        });
        Ui.Section(other, "重要任务");
        var taskId = new TextBox { Width = 170, MaxLength = 120, ToolTip = "Todoist 任务 ID" };
        var taskReward = new TextBox { Text = "10", Width = 55, ToolTip = "预设奖励分钟数" };
        var plan = new WrapPanel();
        other.Children.Add(plan);
        Ui.Text(plan, "Todoist 任务 ID");
        plan.Children.Add(taskId);
        Ui.Text(plan, "分钟");
        plan.Children.Add(taskReward);
        Action(plan, "预设任务", async () =>
        {
            await client.Call("tasks.plan", new { task = taskId.Text, minutes = ReadMinutes(taskReward) });
            await Refresh();
        });
        other.Children.Add(tasks);
        Action(other, "核验实际完成", async () =>
        {
            if (tasks.SelectedItem is not RewardTask { Event: { } id }) throw new IOException("请选择一个待核验任务。");
            if (MessageBox.Show(this, "确认你已核对任务的实际成果？", "核验任务", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            await client.Call("tasks.verify", new { @event = id });
            await Refresh();
        });
        if (connection.Simulated) return; // The UI fixture supplies an account without a live reward worker.
        Loaded += async (_, _) => { await Run(Load); if (IsLoaded) timer.Start(); };
        Closed += (_, _) => timer.Stop();
        timer.Tick += async (_, _) => await Run(Refresh);
    }

    Button Action(Panel panel, string label, Func<Task> action)
    {
        var button = new Button { Content = label, Margin = new Thickness(6, 4, 6, 4) };
        button.Click += async (_, _) => await Run(action);
        panel.Children.Add(button);
        return button;
    }

    async Task Run(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        try { await action(); }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException
            or JsonException or System.ComponentModel.Win32Exception or OperationCanceledException)
        { message.Text = error.Message; }
        finally { busy = false; }
    }

    async Task Load()
    {
        var response = await connection.CallAsync(new());
        options = response.Status?.Policy.Groups.Where(RewardWindows.SupportsRule).ToArray() ?? [];
        rules.ItemsSource = options;
        if (options.Length != 0) rules.SelectedIndex = 0;
        await Refresh();
    }

    async Task Refresh()
    {
        var state = await client.Call("account");
        PresentAccount(state);
    }

    internal void PresentAccount(JsonElement state)
    {
        var windows = state.GetProperty("windows");
        int? balance = state.GetProperty("balance") is { ValueKind: JsonValueKind.Number } amount ? amount.GetInt32() : null;
        BalanceValue.Text = balance is null ? "—" : $"{balance} 分钟";
        EarnedValue.Text = FocusValue.Text = "—";
        if (balance is null) summary.Text = "奖励余额暂不可用，等待主设备同步。";
        else if (state.GetProperty("focus_seconds") is { ValueKind: JsonValueKind.Number } focused
                 && state.GetProperty("earned_today") is { ValueKind: JsonValueKind.Number } earned)
        {
            int focus = focused.GetInt32();
            EarnedValue.Text = $"{earned.GetInt32()} 分钟";
            FocusValue.Text = $"{focus / 60} 分 {focus % 60} 秒";
            summary.Text = "";
        }
        else summary.Text = "等待同步今日进度";
        summary.Visibility = summary.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowDailyRule(state);
        sync.Text = string.Join("　", state.GetProperty("sync").EnumerateObject().Select(source => $"{source.Name} · {source.Value.GetString()}"));
        bool pending = windows.TryGetProperty("pending", out var pendingField) && pendingField.GetBoolean();
        long remaining = windows.TryGetProperty("reward_remaining_ticks", out var ticks) ? ticks.GetInt64() : 0;
        bool supported = windows.GetProperty("supported").GetBoolean();
        bool ready = windows.TryGetProperty("ends", out var ends) && ends.ValueKind == JsonValueKind.Number
            && windows.GetProperty("eligible").GetBoolean();
        string? mode = windows.TryGetProperty("mode", out var syncMode) ? syncMode.GetString() : null;
        pairPhone.Visibility = mode == "primary" ? Visibility.Visible : Visibility.Collapsed;
        bool remoteReady = windows.TryGetProperty("remote_ready", out var remote) && remote.GetBoolean();
        if (windows.TryGetProperty("remote_message", out var remoteMessage) && remoteMessage.GetString() is { } receiptMessage)
            sync.Text += $"\n平板兑换 · {receiptMessage}";
        SyncPanel.Visibility = string.IsNullOrWhiteSpace(sync.Text) ? Visibility.Collapsed : Visibility.Visible;
        var id = windows.GetProperty("group_id").GetString();
        string? group = options.FirstOrDefault(rule => string.Equals(rule.Id.ToString(), id, StringComparison.OrdinalIgnoreCase))?.Name;
        availability.Text = mode == "unavailable" ? "奖励同步暂不可用，兑换已暂停。"
            : pending ? (mode == "secondary" ? "正在等待主设备确认扣款并同步本机额度。" : "兑换已记录，正在等待专注计划更新额度。")
            : remaining > 0 ? $"{group ?? "已绑定规则"}的奖励额度剩余 {Duration(remaining)}，本时段至 {ChinaTime(ends.GetInt64())}。"
            : !supported ? "专注计划后台需要更新，学习奖励继续入账。"
            : id is null ? "先绑定一条已有的额度规则，再在其基础额度用完后兑换。"
            : mode == "secondary" && !remoteReady ? "等候主设备同步支持平板兑换的版本。"
            : ready ? $"{group ?? "已绑定规则"}的额度已用完，可以兑换。" : $"{group ?? "已绑定规则"}当前没有可兑换的额度封锁。";
        bind.IsEnabled = supported && mode != "unavailable" && options.Length != 0 && !pending && remaining == 0;
        redeem.IsEnabled = ready && !pending && balance is >= 10;
        availableMinutes = balance;
        minutes.IsReadOnly = balance is null or < 60;
        redeemAll.IsEnabled = redeem.IsEnabled && !minutes.IsReadOnly;
        if (minutes.IsReadOnly) minutes.Text = "10";
        audit.ItemsSource = state.GetProperty("audit").EnumerateArray().Select(FormatAudit).ToArray();
        string? selected = (tasks.SelectedItem as RewardTask)?.Event;
        var choices = state.GetProperty("tasks").EnumerateArray().Select(item =>
        {
            string kind = item.GetProperty("kind").GetString() ?? "";
            bool verified = item.GetProperty("verified").GetInt32() != 0;
            string label = kind == "reopened" ? "已重开" : verified ? "已核验" : kind == "completed" ? "待核验" : "待完成";
            return new RewardTask($"{item.GetProperty("id").GetString()![..8]} · {item.GetProperty("minutes").GetInt32()} 分钟 · {label}",
                !verified && kind == "completed" ? item.GetProperty("event_id").GetString() : null);
        }).ToArray();
        tasks.ItemsSource = choices;
        if (selected is not null) tasks.SelectedItem = choices.FirstOrDefault(choice => choice.Event == selected);
    }

    async Task PairPhone()
    {
        var result = await client.Call("mobile.pair");
        var picker = new SaveFileDialog { Filter = "奖励时间手机配对文件|*.aictpair", FileName = "奖励时间手机配对" };
        if (picker.ShowDialog(this) != true) return;
        await File.WriteAllTextAsync(picker.FileName, result.GetProperty("code").GetString() ?? "");
        message.Text = "在手机的奖励时间中导入配对文件。文件含配对密钥，请通过私下方式传输。";
    }

    void ShowDailyRule(JsonElement state)
    {
        if (!state.TryGetProperty("daily_rule", out var rule) || rule.ValueKind != JsonValueKind.Object)
        {
            RegularProgress.Visibility = Visibility.Collapsed;
            dailyRule.Text = "等待同步今日奖励规则";
            return;
        }
        int level = rule.GetProperty("level").GetInt32();
        string reason = rule.GetProperty("reason").GetString() switch
        {
            "early_full" => "昨天提前满额",
            "full" => "昨天达到上限",
            "under_cap" => "根据昨天的进度调整",
            "no_observation" => "沿用上一档",
            _ => "基础规则"
        };
        int regular = state.GetProperty("regular_today").GetInt32();
        int cap = state.GetProperty("cap").GetInt32();
        RegularProgress.Maximum = Math.Max(1, cap);
        RegularProgress.Value = regular;
        RegularProgress.Visibility = Visibility.Visible;
        dailyRule.Text = $"今日难度 {level} · {reason}\n首次专注 10 分钟奖 5 分钟，每满 {rule.GetProperty("focus_minutes").GetInt32()} 分钟再奖 10 分钟。"
            + $"\n每新增 {rule.GetProperty("cards_per_minute").GetInt32()} 张卡奖 1 分钟，制卡每日最多 {rule.GetProperty("card_cap").GetInt32()} 分钟。"
            + $"\n常规奖励 {regular} / {cap} 分钟，满额另奖 {rule.GetProperty("full_bonus").GetInt32()} 分钟。";
    }

    async Task Bind()
    {
        if (rules.SelectedItem is not RuleGroup rule) throw new IOException("请先选择一条额度规则。");
        if (MessageBox.Show(this, $"允许在「{rule.Name}」的基础额度用完后兑换奖励？硬封锁和其他规则仍会执行。",
            "绑定专注计划额度规则", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        var key = await client.Call("windows.prepare", new { group = rule.Id });
        var start = new ProcessStartInfo(Path.Combine(connection.Root!, "Service", "Aict.Beta.Service.exe"))
        { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        foreach (string arg in new[] { "--configure-rewards", rule.Id.ToString("N"),
            Convert.ToBase64String(Encoding.ASCII.GetBytes(key.GetProperty("public_key").GetString()!)) }) start.ArgumentList.Add(arg);
        using var setup = Process.Start(start) ?? throw new IOException("无法启动管理员授权。");
        await setup.WaitForExitAsync();
        if (setup.ExitCode != 0) throw new IOException("未能绑定额度规则，请确认使用当前专注计划账户授权。");
        message.Text = $"已绑定「{rule.Name}」。";
        await Refresh();
    }

    async Task Redeem(int amount, bool all = false)
    {
        if (amount > availableMinutes) throw new ArgumentException("奖励余额不足。");
        string question = all ? $"将全部 {amount} 分钟奖励换入当前额度时段？" : $"为当前额度时段增加 {amount} 分钟？";
        if (MessageBox.Show(this, question + "按原规则记录的使用时间扣除，剩余额度随本时段结束重置。", "兑换奖励", MessageBoxButton.OKCancel)
            != MessageBoxResult.OK) return;
        var result = await client.Call("windows.redeem", new { request = Guid.NewGuid().ToString("N"), minutes = amount });
        message.Text = result.TryGetProperty("pending", out var queued) && queued.GetBoolean()
            ? "已提交兑换，主设备确认后额度自动到账。" : "兑换已记录，正在读取更新后的可用额度。";
        await Refresh();
    }

    static int ReadMinutes(TextBox field) => int.TryParse(field.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int result) && result > 0
        ? result : throw new ArgumentException("请输入正整数分钟数。");

    static string ChinaTime(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(TimeSpan.FromHours(8)).ToString("MM-dd HH:mm:ss");

    static string Duration(long ticks)
    {
        long seconds = (ticks + TimeSpan.TicksPerSecond - 1) / TimeSpan.TicksPerSecond;
        return $"{seconds / 60} 分 {seconds % 60} 秒";
    }

    sealed record AuditRow(string Time, string Kind, string Amount, string Detail)
    {
        public override string ToString() => $"{Time} · {Kind} {Amount} {Detail}";
    }

    static AuditRow FormatAudit(JsonElement item)
    {
        string kind = item.GetProperty("kind").GetString() switch
        { "earned" => "获得", "redeemed" => "兑换", "expired" => "过期", "task_planned" => "预设任务", _ => "达到上限" };
        string detail = item.GetProperty("detail").GetString() switch
        { "first_10m" => "首次专注 10 分钟", "focus_25m" => "专注满 25 分钟", "focus_block" => "达到当日专注时长",
          "daily_full_bonus" => "当日满额奖励", "anki_card_created" => "Anki 新增卡片",
          "manually_verified" => "任务核验", "windows" => "Windows", "curbox" => "Curbox", _ => "" };
        return new(ChinaTime(item.GetProperty("at").GetInt64()), kind,
            $"{item.GetProperty("minutes").GetInt32()} 分钟", detail);
    }
}
