using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace Aict.Beta.Desktop;

internal static class UpdateControls {
    const string Repository="https://github.com/Saner123321/AI_Time_Control";
    static readonly HttpClient GitHub=new(){Timeout=TimeSpan.FromSeconds(20)};

    static async Task<JsonDocument?> LatestRelease() {
        using var request=new HttpRequestMessage(HttpMethod.Get,"https://api.github.com/repos/Saner123321/AI_Time_Control/releases/latest");
        request.Headers.UserAgent.ParseAdd("AICT/"+ComponentVersion.Release);
        using var response=await GitHub.SendAsync(request);
        if(response.IsSuccessStatusCode)return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        if((int)response.StatusCode is not (403 or 404 or 429))response.EnsureSuccessStatusCode();
        using var index=await GitHub.GetAsync(Repository+"/releases/latest/download/AICT-release.json");
        if((int)index.StatusCode==404&&(int)response.StatusCode==404)return null;
        index.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await index.Content.ReadAsStringAsync());
    }

    public static void Add(Panel panel,Window owner,string root) {
        var result=Ui.Text(panel,"当前版本 "+ComponentVersion.Release);
        var button=Ui.Button(panel,"检查更新",()=>{});
        button.Click+=async(_,_)=>{
            if(!button.IsEnabled)return;
            button.IsEnabled=false;
            result.Text="正在检查 GitHub Releases…";
            try {
                string architecture=RuntimeInformation.ProcessArchitecture switch {
                    Architecture.X64=>"x64",Architecture.Arm64=>"arm64",_=>throw new NotSupportedException("当前处理器架构不受支持。")
                };
                using var release=await LatestRelease();
                if(release is null){result.Text="当前版本 "+ComponentVersion.Release+" · 暂无较新的正式版。";return;}
                var data=release.RootElement;
                string tag=data.GetProperty("tag_name").GetString()??"";
                if(!Regex.IsMatch(tag,@"^v[0-9]+\.[0-9]+\.[0-9]+$")
                    ||!Version.TryParse(tag.TrimStart('v'),out var version)||version<=Version.Parse(ComponentVersion.Release)) {
                    result.Text="当前版本 "+ComponentVersion.Release+" · 暂无较新的正式版。";return;
                }
                string asset="AICT-full-win-"+architecture+".zip";
                if(!data.GetProperty("assets").EnumerateArray().Any(a=>
                    a.GetProperty("name").GetString()==asset
                    && a.GetProperty("browser_download_url").GetString()==Repository+"/releases/download/"+tag+"/"+asset
                    && a.TryGetProperty("digest",out var digest) && digest.GetString() is {Length:71} hash
                    && hash.StartsWith("sha256:",StringComparison.Ordinal)&&hash[7..].All(char.IsAsciiHexDigit))) {
                    result.Text="GitHub 尚未提供带校验信息的 "+architecture+" 安装包。";return;
                }
                result.Text="发现新版 "+tag;
                if(!owner.IsLoaded||MessageBox.Show(owner,"安装 "+tag+"？更新会验证下载文件并短暂重启后台服务。Windows 会弹出管理员确认。", "专注计划 · 更新",MessageBoxButton.YesNo,MessageBoxImage.Question)!=MessageBoxResult.Yes)return;

                string script=Path.Combine(root,@"scripts\Update-Release.ps1");
                if(!File.Exists(script))throw new FileNotFoundException("未找到已安装的更新组件。");
                var start=new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),@"System32\WindowsPowerShell\v1.0\powershell.exe")){
                    UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=root
                };
                foreach(string arg in new[]{"-NoProfile","-ExecutionPolicy","Bypass","-File",script,"-Tag",tag})start.ArgumentList.Add(arg);
                using var watcher=Process.Start(start)??throw new IOException("无法启动更新程序。");
                Application.Current.Shutdown();
            } catch(Exception e)when(e is IOException or HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException
                or KeyNotFoundException or System.ComponentModel.Win32Exception or NotSupportedException) {
                result.Text="检查更新未完成。"+e.Message;
            } finally {button.IsEnabled=true;}
        };
    }
}
