using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Aict.Core;
using Aict.Storage;

namespace Aict.Beta.Service;

internal sealed class RewardConfiguration
{
    static string ConfigurationPath => Path.Combine(Env.Root, "reward-bridge.json");
    DateTime lastWrite = DateTime.MinValue;
    long nextCheck;
    RewardWindows? current;

    public RewardWindows? Current()
    {
        long now = Environment.TickCount64;
        if (now < nextCheck) return current;
        nextCheck = now + 1000;
        var file = new FileInfo(ConfigurationPath);
        DateTime changed = file.LastWriteTimeUtc;
        if (changed != lastWrite)
        {
            current = Read(file);
            lastWrite = changed;
        }
        return current;
    }

    public static void Configure(string group, string encodedKey)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User?.Value != Env.Config.ProbeSid)
            throw new UnauthorizedAccessException("请由当前专注计划账户确认管理员授权。");
        if (!Guid.TryParseExact(group, "N", out Guid id) || encodedKey.Length > 1024)
            throw new ArgumentException("无效的奖励绑定。");
        var policy = StateRepository.OpenExisting(Path.Combine(Env.Root, "state", "engine.sqlite")).Read().Snapshot.Policy;
        var rule = policy.Groups.FirstOrDefault(value => value.Id == id);
        if (rule is null || !RewardWindows.SupportsRule(rule))
            throw new InvalidDataException("该规则没有支持奖励兑换的额度。");
        string pem = Encoding.ASCII.GetString(Convert.FromBase64String(encodedKey));
        if (!pem.StartsWith("-----BEGIN PUBLIC KEY-----", StringComparison.Ordinal))
            throw new ArgumentException("奖励绑定需要公开签名密钥。");
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string lease = Path.Combine(local, "RewardTime", "windows-lease.json");
        var config = new RewardBridgeConfiguration(id, lease, pem, RewardWindows.Fingerprint(rule));
        _ = new RewardWindows(config, () => null);

        string temporary = Path.Combine(Env.Root, "reward-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, PolicyJson.Serialize(config));
            var file = new FileInfo(temporary);
            var acl = new FileInfo(Path.Combine(Env.Root, "config.json")).GetAccessControl();
            acl.SetOwner(new SecurityIdentifier("S-1-5-32-544"));
            file.SetAccessControl(acl);
            Env.CheckAcl(file.GetAccessControl());
            File.Move(temporary, ConfigurationPath, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    static RewardWindows? Read(FileInfo file)
    {
        try
        {
            if (!file.Exists) return null;
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > 8192)
                throw new InvalidDataException("Invalid reward bridge configuration");
            Env.CheckAcl(file.GetAccessControl());
            var config = PolicyJson.Parse<RewardBridgeConfiguration>(File.ReadAllText(file.FullName));
            string leasePath = Path.GetFullPath(config.LeasePath);
            if (!Path.IsPathFullyQualified(config.LeasePath) || leasePath.Length <= 3 || leasePath[1] != ':'
                || Path.GetFileName(leasePath) != "windows-lease.json")
                throw new InvalidDataException("A local reward lease file is required");
            return new(config, () => ReadLease(leasePath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
        {
            Env.Log("RewardBridgeDisabled", new { type=error.GetType().Name });
            return null;
        }
    }

    static string? ReadLease(string path)
    {
        // Keep service file I/O local, and avoid following links planted in the sidecar directory.
        for (string? item = path; item is not null; item = Path.GetDirectoryName(item))
            if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length is 0 or > 2048) return null;
        byte[] buffer = new byte[(int)stream.Length];
        stream.ReadExactly(buffer);
        return Encoding.UTF8.GetString(buffer);
    }
}
