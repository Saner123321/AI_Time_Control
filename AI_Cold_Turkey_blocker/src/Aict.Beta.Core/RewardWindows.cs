using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aict.Core;

namespace Aict.Beta;

public sealed record RewardBridgeConfiguration(Guid GroupId, string LeasePath, string PublicKeyPem, string? RuleFingerprint = null);
public sealed record RewardBridgeStatus(Guid GroupId, bool Eligible, string? ActiveId, string LeasePath, string PublicKeyPem);
public sealed record SignedRewardWindow(string Payload, string Signature);

public sealed class RewardWindows
{
    readonly RewardBridgeConfiguration configuration;
    readonly Func<string?> read;

    public RewardWindows(RewardBridgeConfiguration configuration, Func<string?> read)
    {
        if (configuration.GroupId == Guid.Empty) throw new ArgumentException("奖励规则编号无效");
        using var key = RSA.Create();
        key.ImportFromPem(configuration.PublicKeyPem);
        if (key.KeySize != 2048) throw new ArgumentException("奖励签名公钥格式无效");
        this.configuration = configuration;
        this.read = read;
    }

    public static bool SupportsRule(RuleGroup group) => RuleEngine.HasScopedQuota(group)
        && group.ApplicationMode != TargetMode.AllowSelected && group.WebsiteMode != TargetMode.AllowSelected;

    public static string Fingerprint(RuleGroup group) => PolicyJson.Sha256(PolicyJson.Serialize(group));

    bool Eligible(EngineSnapshot snapshot, RuleGroup group, bool healthy)
    {
        if (!healthy || !snapshot.Clock.Trusted || !SupportsRule(group)
            || configuration.RuleFingerprint is { } fingerprint && fingerprint != Fingerprint(group))
            return false;
        var reasons = RuleEngine.ActivationReasons(snapshot.Policy, group, snapshot.Usage, snapshot.Clock.Reading);
        return !reasons.IsEmpty && reasons.All(reason => reason == BlockReason.QuotaExhausted);
    }

    string? Verify(DateTimeOffset now)
    {
        try
        {
            var json = read();
            if (json is null || json.Length is 0 or > 2048) return null;
            var lease = PolicyJson.Parse<SignedRewardWindow>(json);
            if (lease.Payload is null || lease.Signature is null || lease.Payload.Length > 150) return null;
            string[] fields = lease.Payload.Split('|');
            if (fields.Length != 5 || fields[0] != "v1" || fields[1] != configuration.GroupId.ToString("N")
                || !Guid.TryParseExact(fields[2], "N", out _)
                || !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out long issued)
                || !long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out long expires)) return null;
            long timestamp = now.ToUnixTimeMilliseconds();
            // Max theoretical balance with the supported 8 earning days and daily cap.
            if (issued > timestamp || expires <= timestamp || expires - issued > 8L * 1440 * 60000) return null;
            using var key = RSA.Create();
            key.ImportFromPem(configuration.PublicKeyPem);
            return key.VerifyData(Encoding.ASCII.GetBytes(lease.Payload), Convert.FromBase64String(lease.Signature),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pss) ? fields[2] : null;
        }
        catch (Exception error) when (error is ArgumentException or FormatException or IOException
            or UnauthorizedAccessException or CryptographicException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public RewardBridgeStatus Status(EngineSnapshot snapshot, bool healthy)
    {
        var group = snapshot.Policy.Groups.FirstOrDefault(rule => rule.Id == configuration.GroupId);
        bool eligible = group is not null && Eligible(snapshot, group, healthy);
        return new(configuration.GroupId, eligible, eligible ? Verify(snapshot.Clock.EffectiveUtc) : null,
            configuration.LeasePath, configuration.PublicKeyPem);
    }
}
