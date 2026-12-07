using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Aict.Beta.Desktop;

internal sealed class RewardClient(string bundleRoot, string installation) : IDisposable
{
    readonly SemaphoreSlim requests = new(1, 1);
    Process? worker;
    bool closed;

    Process GetWorker()
    {
        ObjectDisposedException.ThrowIf(closed, this);
        if (worker is { HasExited: false }) return worker;
        worker?.Dispose();
        string exe = Path.Combine(bundleRoot, "App", "Rewards", "Aict.RewardHost.exe");
        if (!File.Exists(exe)) throw new IOException("找不到奖励组件，请使用包含奖励功能的完整构建。");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in new[] { "--desktop", "--anki-auto", "--run-id", Path.GetFileName(installation)[10..] })
            start.ArgumentList.Add(argument);
        worker = Process.Start(start) ?? throw new IOException("奖励组件未能启动。");
        worker.BeginErrorReadLine();
        return worker;
    }

    public async Task WarmUp()
    {
        try { await Call("account"); }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException
            or JsonException or System.ComponentModel.Win32Exception) { }
    }

    public async Task<JsonElement> Call(string command, object? data = null)
    {
        await requests.WaitAsync();
        try
        {
            var process = GetWorker();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            JsonElement reply;
            try
            {
                string request = JsonSerializer.Serialize(new { command, data });
                await process.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token);
                await process.StandardInput.FlushAsync(timeout.Token);
                string line = await process.StandardOutput.ReadLineAsync(timeout.Token)
                    ?? throw new IOException("奖励组件已退出。");
                using var document = JsonDocument.Parse(line);
                reply = document.RootElement.Clone();
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or InvalidOperationException or JsonException)
            {
                StopWorker();
                throw new IOException("奖励组件暂未响应，可刷新重试。", error);
            }
            if (reply.TryGetProperty("error", out var message)) throw new IOException(message.GetString());
            return reply.GetProperty("result");
        }
        finally { requests.Release(); }
    }

    void StopWorker()
    {
        if (worker is null) return;
        try { if (!worker.HasExited) worker.Kill(); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        finally { worker.Dispose(); worker = null; }
    }

    public void Dispose()
    {
        closed = true;
        try { if (worker is { HasExited: false }) worker.StandardInput.Close(); }
        catch (IOException) { }
        finally { worker?.Dispose(); worker = null; }
    }
}
