using System.Diagnostics;

namespace Aict.Beta;

public static class EmbeddedBrowserClient {
    public const string ChatGpt="ChatGPTIab", Harness="DeepSeekHarnessIab", OpenCode="OpenCodeIab";

    public static bool IsEmbedded(string? client)=>client is ChatGpt or Harness or OpenCode;

    public static string? Identify(string? path){
        if(string.IsNullOrEmpty(path))return null;
        string file=Path.GetFileName(path);
        if(file.Equals("ChatGPT.exe",StringComparison.OrdinalIgnoreCase)){
            string packages=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"WindowsApps")+Path.DirectorySeparatorChar;
            return path.StartsWith(packages+"OpenAI.Codex_",StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(packages+"OpenAI.ChatGPT_",StringComparison.OrdinalIgnoreCase)?ChatGpt:null;
        }
        bool openCode=file.Equals("opencode-desktop.exe",StringComparison.OrdinalIgnoreCase);
        if(!openCode&&!file.Equals("DeepSeek Harness.exe",StringComparison.OrdinalIgnoreCase))return null;
        try{
            var version=FileVersionInfo.GetVersionInfo(path);
            if(openCode)return version.ProductName=="OpenCode" && version.CompanyName=="OpenCode" ? OpenCode:null;
            return version.ProductName=="DeepSeek Harness" &&
                version.CompanyName=="Hangzhou DeepSeek Artificial Intelligence Co., Ltd."?Harness:null;
        }catch(IOException){return null;}
        catch(UnauthorizedAccessException){return null;}
        catch(System.ComponentModel.Win32Exception){return null;}
    }
}
