using System.Security.AccessControl;
using System.Text;
using Aict.Core;

namespace Aict.Beta.Service;

internal static class RewardConfiguration
{
    public static RewardWindows? Read()
    {
        try
        {
            var file = new FileInfo(Path.Combine(Env.Root,"reward-bridge.json"));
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
