using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace Aict.Beta.Desktop;

internal sealed class StudyMaterialsWindow : Window {
    sealed record Entry(string Path, bool Folder) {
        public override string ToString() => (Folder ? "文件夹    " : "文件        ") + Path;
    }

    readonly string runId;
    readonly bool receiving;
    readonly ListBox paths = new() { Height = 118 };
    readonly TextBox websites = new() {
        AcceptsReturn = true, Height = 104, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        TextWrapping = TextWrapping.Wrap
    };
    readonly TextBox idle = new() { Width = 62, MaxLength = 2, VerticalContentAlignment = VerticalAlignment.Center };
    readonly TextBlock status;

    public StudyMaterialsWindow(string root) {
        runId = Path.GetFileName(root)[10..];
        var rules = StudyMaterials.ReadEffective(runId, out receiving);
        Title = "专注计划 · 学习资料";
        var panel = Ui.Layout(this, "学习资料");
        Height = Math.Min(810, SystemParameters.WorkArea.Height * 0.92);
        Ui.Section(panel, "这台电脑上的文件和文件夹");
        Ui.Text(panel, "在 Edge 或 Chrome 前台打开时计入专注。文件夹包含所有子文件夹，本地路径仅保存在这台电脑上。");
        panel.Children.Add(paths);
        foreach (var folder in rules.Folders) AddEntry(folder, true);
        foreach (var file in rules.Files) AddEntry(file, false);
        var actions = new WrapPanel { Margin = new(0, 8, 0, 8) };
        panel.Children.Add(actions);
        Ui.Button(actions, "添加文件夹…", PickFolder).MinWidth = 130;
        Ui.Button(actions, "添加文件…", PickFiles).MinWidth = 120;
        Ui.Button(actions, "移除选中项", () => {
            if (paths.SelectedIndex >= 0) paths.Items.RemoveAt(paths.SelectedIndex);
        }).MinWidth = 110;

        Ui.Section(panel, receiving ? "学习网站 · 由主设备同步" : "学习网站 · 同步到已配对设备");
        Ui.Text(panel, receiving ? "在主设备上添加或移除网站。重新打开此窗口可查看最新规则。"
            : "每行填写一个域名或页面网址。域名包含子域名，页面忽略查询参数和锚点。");
        websites.Text = string.Join(Environment.NewLine, rules.Sites);
        websites.IsReadOnly = receiving;
        panel.Children.Add(websites);
        Ui.Text(panel, "B 站和 YouTube 视频仍按「学习」分类和播放状态计时。");

        var pause = new WrapPanel { Margin = new(0, 4, 0, 12) };
        panel.Children.Add(pause);
        Ui.Text(pause, "在本机连续 ");
        idle.Text = rules.IdleMinutes.ToString();
        pause.Children.Add(idle);
        Ui.Text(pause, " 分钟无操作后暂停计时（1 至 60 分钟）");
        Ui.Button(panel, "保存学习资料", Save).SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        status = Ui.Text(panel, "");
    }

    void AddEntry(string path, bool folder) {
        var existing = paths.Items.Cast<Entry>().FirstOrDefault(item =>
            item.Folder == folder && string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
        var selected = existing ?? new Entry(path, folder);
        if (existing is null) paths.Items.Add(selected);
        paths.SelectedItem = selected;
        paths.ScrollIntoView(selected);
    }

    void PickFolder() {
        var dialog = new OpenFolderDialog { Title = "选择本机学习资料文件夹" };
        if (dialog.ShowDialog(this) == true) AddEntry(dialog.FolderName, true);
    }

    void PickFiles() {
        var dialog = new OpenFileDialog { Title = "选择在浏览器中打开的学习文件", Multiselect = true };
        if (dialog.ShowDialog(this) == true)
            foreach (var file in dialog.FileNames) AddEntry(file, false);
    }

    void Save() {
        StudyMaterials.ReadEffective(runId, out bool nowReceiving);
        if (nowReceiving != receiving) throw new InvalidOperationException("设备角色已变化，请重新打开学习资料。");
        if (!int.TryParse(idle.Text, out int minutes)) throw new ArgumentException("请输入自动暂停的分钟数。");
        var entries = paths.Items.Cast<Entry>().ToArray();
        var local = StudyMaterials.ReadLocal(runId);
        var next = new StudyMaterials {
            Folders = [.. entries.Where(item => item.Folder).Select(item => item.Path)],
            Files = [.. entries.Where(item => !item.Folder).Select(item => item.Path)],
            IdleMinutes = minutes,
            Sites = receiving ? local.Sites : [.. websites.Text.Split('\n',
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(StudyMaterials.NormalizeSite).Distinct(StringComparer.OrdinalIgnoreCase)]
        };
        next.Validate();
        string path = StudyMaterials.SettingsPath(runId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicJsonFile.Save(path, next);
        if (!receiving) websites.Text = string.Join(Environment.NewLine, next.Sites);
        status.Text = "已保存。前台计时会在几秒内应用新规则。";
    }
}
