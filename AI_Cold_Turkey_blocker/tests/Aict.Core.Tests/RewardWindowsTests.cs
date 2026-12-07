using System.Security.Cryptography;
using System.Text;
using Aict.Beta;
using Aict.Core;
using Aict.Storage;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Aict.Core.Tests;

[TestClass]
public sealed class RewardWindowsTests
{
    sealed class Clock : IClock
    {
        public string BootId => "reward-fixture";
        public long Uptime { get; set; }
        public long AwakeMilliseconds => Uptime;
        public DateTimeOffset UtcNow => new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero).AddMilliseconds(Uptime);
    }

    static RuleGroup Rule(string domain) => new()
    {
        Id = Guid.NewGuid(), Name = "奖励验证", WebsiteMode = TargetMode.BlockSelected,
        WebsiteDomains = [domain], DailyQuota = TimeSpan.FromMinutes(20)
    };

    static EngineSnapshot Exhausted(Clock clock, RuleGroup reward, params RuleGroup[] others)
    {
        var policy = new PolicyConfiguration { Groups = [reward, .. others] };
        return Authority.Initial(clock) with
        {
            Policy = policy,
            Usage = new UsageLedger().Put(reward.Id, RuleEngine.Day(policy, clock.UtcNow), new(TimeSpan.FromMinutes(20).Ticks))
        };
    }

    static SignedRewardWindow Sign(RSA key, Guid group, DateTimeOffset now, int seconds = 600)
    {
        string payload = FormattableString.Invariant($"v1|{group:N}|{Guid.NewGuid():N}|{now.ToUnixTimeMilliseconds()}|{now.AddSeconds(seconds).ToUnixTimeMilliseconds()}");
        string signature = Convert.ToBase64String(key.SignData(Encoding.ASCII.GetBytes(payload), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
        return new(payload, signature);
    }

    static async Task Pulse(Authority authority)
    {
        var reply = await authority.Handle(new() { Command = Command.AgentPulse, Agent = new(null, false, 0) }, true);
        Assert.IsTrue(reply.Ok, reply.Message);
    }

    [TestMethod]
    public async Task ValidLeaseRemovesOnlyTheConfiguredQuotaBlockAndThenRelocks()
    {
        var clock = new Clock();
        var reward = Rule("reward.example");
        var hard = Rule("hard.example") with { AlwaysBlock = true };
        var state = Exhausted(clock, reward, hard);
        using var key = RSA.Create(2048);
        string? lease = null;
        var bridge = new RewardWindows(new(reward.Id, "windows-lease.json", key.ExportSubjectPublicKeyInfoPem()), () => lease);
        string path = Path.Combine(Environment.GetEnvironmentVariable("AICT_TEST_ROOT") ?? Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            using var authority = new Authority(StateRepository.CreateNew(Path.Combine(path, "engine.sqlite"), state), clock, [], rewardWindows: bridge);
            await Pulse(authority);
            Assert.HasCount(2, (await authority.Desired()).Web.Groups);
            lease = PolicyJson.Serialize(Sign(key, reward.Id, clock.UtcNow));
            var applied = await authority.Desired();
            Assert.HasCount(1, applied.Web.Groups);
            Assert.AreEqual(hard.Id, applied.Web.Groups[0].Id);
            Assert.IsTrue(applied.Web.Required);
            var status = await authority.Handle(new() { Command = Command.RewardStatus });
            Assert.IsNotNull(status.Reward?.ActiveId);
            clock.Uptime += 600_000;
            await Pulse(authority);
            Assert.HasCount(2, (await authority.Desired()).Web.Groups);
            Assert.IsNull((await authority.Handle(new() { Command = Command.RewardStatus })).Reward?.ActiveId);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(path, true); }
    }

    [TestMethod]
    public void RejectsForgedOrOutOfScopeLeasesHardRestrictionsAndMissingTelemetry()
    {
        var clock = new Clock();
        var rule = Rule("reward.example");
        var state = Exhausted(clock, rule);
        using var key = RSA.Create(2048);
        var signed = Sign(key, rule.Id, clock.UtcNow);
        string json = PolicyJson.Serialize(signed);
        var bridge = new RewardWindows(new(rule.Id, "windows-lease.json", key.ExportSubjectPublicKeyInfoPem()), () => json);
        Assert.IsNotNull(bridge.Status(state, true).ActiveId);
        Assert.IsNull(bridge.Status(state, false).ActiveId);
        Assert.IsNull(bridge.Status(state with { Clock = new(clock.UtcNow, false) }, true).ActiveId);
        Assert.IsNull(bridge.Status(Exhausted(clock, rule with { AlwaysBlock = true }), true).ActiveId);
        Assert.IsNull(bridge.Status(Exhausted(clock, rule with { WebsiteMode = TargetMode.AllowSelected }), true).ActiveId);
        Assert.IsNull(bridge.Status(state with { Usage = new() }, true).ActiveId);
        var pinned = new RewardWindows(new(rule.Id, "windows-lease.json", key.ExportSubjectPublicKeyInfoPem(), RewardWindows.Fingerprint(rule)), () => json);
        Assert.IsNotNull(pinned.Status(state, true).ActiveId);
        Assert.IsNull(pinned.Status(Exhausted(clock, rule with { WebsiteDomains = ["another.example"] }), true).ActiveId);
        json = PolicyJson.Serialize(Sign(key, Guid.NewGuid(), clock.UtcNow));
        Assert.IsNull(bridge.Status(state, true).ActiveId);
        json = PolicyJson.Serialize(signed with { Payload = signed.Payload + "0" });
        Assert.IsNull(bridge.Status(state, true).ActiveId);
        json = PolicyJson.Serialize(Sign(key, rule.Id, clock.UtcNow.AddMinutes(1)));
        Assert.IsNull(bridge.Status(state, true).ActiveId);
    }
}
