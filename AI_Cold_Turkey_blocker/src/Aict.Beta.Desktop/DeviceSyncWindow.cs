using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Aict.Core;
using Microsoft.Win32;

namespace Aict.Beta.Desktop;

internal sealed class DeviceSyncWindow : Window {
    readonly TextBox folder=new(){MinWidth=350,Margin=new(0,4,0,8)};
    readonly PasswordBox key=new(){MinWidth=350,Margin=new(0,4,0,8)};
    readonly ComboBox role=new(){ItemsSource=new[]{"主设备（发布网站规则）","平板端（接收网站规则）"},SelectedIndex=0,Margin=new(0,4,0,8)};
    readonly TextBlock status;
    readonly string settingsPath,statusPath;
    readonly DispatcherTimer refresh=new(){Interval=TimeSpan.FromSeconds(3)};

    public DeviceSyncWindow(string root) {
        string id=Path.GetFileName(root)[10..];
        settingsPath=DeviceSyncSettings.SettingsPath(id);
        statusPath=DeviceSyncSettings.StatusPath(id);
        Title="专注计划 · 跨设备同步";
        var p=Ui.Layout(this,"跨设备同步");
        Height=680;
        Ui.Text(p,"两台设备选择同一个私有同步文件夹，例如 OneDrive 中的专注计划文件夹。在主设备生成配对密钥，复制到平板。");
        Ui.Text(p,"同步网站规则及对应额度，并将两台的用量相加。离线时继续本机计时，重新连接后合并。应用规则各自在对应设备设置。");
        Ui.Section(p,"同步文件夹");p.Children.Add(folder);
        Ui.Button(p,"选择文件夹…",()=>{
            var picker=new OpenFolderDialog{Title="选择两台设备共用的同步文件夹"};
            if(Directory.Exists(folder.Text))picker.InitialDirectory=folder.Text;
            if(picker.ShowDialog(this)==true)folder.Text=picker.FolderName;
        });
        Ui.Section(p,"这台设备的角色");p.Children.Add(role);
        Ui.Section(p,"配对密钥");p.Children.Add(key);
        var actions=new WrapPanel();p.Children.Add(actions);
        Ui.Button(actions,"生成密钥",()=>{if(string.IsNullOrWhiteSpace(key.Password))key.Password=DeviceSyncSettings.NewKey();});
        Ui.Button(actions,"复制密钥",()=>{if(key.Password.Length!=0)Clipboard.SetText(key.Password);});
        Ui.Button(p,"保存并同步",Save).SetResourceReference(FrameworkElement.StyleProperty,"PrimaryButton");
        status=Ui.Text(p,"");
        if(File.Exists(settingsPath))
            try {
                var settings=PolicyJson.Parse<DeviceSyncSettings>(File.ReadAllText(settingsPath));
                (folder.Text,key.Password,role.SelectedIndex)=(settings.Folder,settings.PairingKey,settings.PublishRules?0:1);
            } catch(Exception e){status.Text=e.Message;}
        refresh.Tick+=(_,_)=>ReadStatus();
        Loaded+=(_,_)=>{ReadStatus();refresh.Start();};
        Closed+=(_,_)=>refresh.Stop();
    }

    void Save() {
        try {
            if(!Path.IsPathFullyQualified(folder.Text.Trim())||!Directory.Exists(folder.Text.Trim()))
                throw new ArgumentException("请选择已可访问的同步文件夹。");
            var settings=new DeviceSyncSettings(Path.GetFullPath(folder.Text.Trim()),key.Password.Trim(),role.SelectedIndex==0);
            _=settings.Key();
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            AtomicJsonFile.Save(settingsPath,settings);
            status.Text="已保存。后台将开始同步。";
        }catch(Exception e)when(e is ArgumentException or FormatException or IOException or UnauthorizedAccessException){status.Text=e.Message;}
    }

    void ReadStatus() {
        try{
            if(!File.Exists(settingsPath)){status.Text="还未连接另一台设备。";return;}
            if(!File.Exists(statusPath)||File.GetLastWriteTimeUtc(settingsPath)>File.GetLastWriteTimeUtc(statusPath))return;
            var sync=PolicyJson.Parse<DeviceSyncStatus>(File.ReadAllText(statusPath));
            status.Text=DateTimeOffset.UtcNow-sync.CheckedUtc>TimeSpan.FromMinutes(1)
                ?"采集组件暂未报告同步状态，本机规则继续运行。"
                :sync.Message+(sync.LastMergeUtc is {} last?$"\n最近读取另一台设备的用量 {last.ToLocalTime():MM-dd HH:mm}":"");
        }catch(Exception e)when(e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException){}
    }
}
