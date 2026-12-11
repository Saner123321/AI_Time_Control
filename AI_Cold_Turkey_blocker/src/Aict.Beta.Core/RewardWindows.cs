using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aict.Core;

namespace Aict.Beta;

public sealed record RewardBridgeConfiguration(Guid GroupId, string LeasePath, string PublicKeyPem, string? RuleFingerprint = null);
public sealed record RewardQuotaStatus(Guid? SlotId, string PeriodKey, long Ends, long UsedTicks,
    long BaseTicks, long AddedTicks, int PurchasedMinutes, string? ReceiptId, bool CanRedeem)
{
    public long RemainingTicks => Math.Max(0, BaseTicks + AddedTicks - UsedTicks);
}
public sealed record RewardBridgeStatus(Guid GroupId, string LeasePath, string PublicKeyPem, RewardQuotaStatus? Quota)
{
    public long BonusFor(Guid group) => group == GroupId ? Quota?.AddedTicks ?? 0 : 0;
}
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

    (string Id, long Baseline, int Minutes)? Verify(string periodKey)
    {
        try
        {
            var json = read();
            if (json is null || json.Length is 0 or > 2048) return null;
            var lease = PolicyJson.Parse<SignedRewardWindow>(json);
            if (lease.Payload is null || lease.Signature is null || lease.Payload.Length > 180) return null;
            string[] fields = lease.Payload.Split('|');
            if (fields.Length != 6 || fields[0] != "v2" || fields[1] != configuration.GroupId.ToString("N")
                || fields[2] != periodKey || !Guid.TryParseExact(fields[3], "N", out _)
                || !long.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out long baseline)
                || !int.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out int minutes)
                || minutes is < 1 or > 8 * 1440) return null;
            using var key = RSA.Create();
            key.ImportFromPem(configuration.PublicKeyPem);
            return key.VerifyData(Encoding.ASCII.GetBytes(lease.Payload), Convert.FromBase64String(lease.Signature),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pss) ? (fields[3], baseline, minutes) : null;
        }
        catch (Exception error) when (error is ArgumentException or FormatException or IOException
            or UnauthorizedAccessException or CryptographicException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public RewardBridgeStatus Status(EngineSnapshot snapshot, bool healthy, bool allowExistingGrant = true)
    {
        var group = snapshot.Policy.Groups.FirstOrDefault(rule => rule.Id == configuration.GroupId);
        return new(configuration.GroupId, configuration.LeasePath, configuration.PublicKeyPem,
            group is null ? null : Quota(snapshot, group, healthy, allowExistingGrant));
    }

    RewardQuotaStatus? Quota(EngineSnapshot snapshot, RuleGroup group, bool healthy, bool allowExistingGrant)
    {
        var fingerprint = Fingerprint(group);
        if (!snapshot.Clock.Trusted || !SupportsRule(group)
            || configuration.RuleFingerprint is { } pinned && pinned != fingerprint) return null;
        var now = snapshot.Clock.EffectiveUtc;
        foreach (var spec in QuotaSchedules.Specs(group))
        {
            var period = QuotaPeriods.At(snapshot.Policy, spec, now);
            if (!period.Contains(now)) continue;
            var account = snapshot.Usage.GetCombined(group.Id, period.Day, spec.Id);
            string periodKey = PolicyJson.Sha256(PolicyJson.Serialize(new { fingerprint, spec.Id, period.StartUtc, period.EndUtc }));
            var grant = Verify(periodKey);
            long baseTicks = spec.Limit.Ticks;
            long bonus = allowExistingGrant && !account.UnresolvedGap && grant is {} value
                ? checked(Math.Max(0, Math.Min(value.Baseline, account.ChargedTicks) - baseTicks)
                    + value.Minutes * TimeSpan.TicksPerMinute) : 0;
            var reasons = RuleEngine.ActivationReasons(snapshot.Policy, group, snapshot.Usage, snapshot.Clock.Reading,
                telemetryHealthy: healthy, quotaBonusTicks: bonus);
            bool canRedeem = healthy && !reasons.IsEmpty && reasons.All(reason => reason == BlockReason.QuotaExhausted);
            return new(spec.Id, periodKey, period.EndUtc.ToUnixTimeMilliseconds(), account.ChargedTicks,
                baseTicks, bonus, grant?.Minutes ?? 0, grant?.Id, canRedeem);
        }
        return null;
    }
}
