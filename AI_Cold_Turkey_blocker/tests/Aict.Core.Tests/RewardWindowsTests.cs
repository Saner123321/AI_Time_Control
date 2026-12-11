using System.Collections.Immutable;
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
        var quota = QuotaSchedules.Specs(reward).Single();
        return Authority.Initial(clock) with
        {
            Policy = policy,
            Usage = new UsageLedger().Put(reward.Id, QuotaPeriods.At(policy, quota, clock.UtcNow).Day,
                new(TimeSpan.FromMinutes(20).Ticks), quota.Id)
        };
    }

    static SignedRewardWindow Sign(RSA key, Guid group, RewardQuotaStatus quota, int minutes = 10)
    {
        return SignPayload(key, FormattableString.Invariant($"v2|{group:N}|{quota.PeriodKey}|{Guid.NewGuid():N}|{quota.UsedTicks}|{minutes}"));
    }

    static SignedRewardWindow SignPayload(RSA key, string payload)
    {
        string signature = Convert.ToBase64String(key.SignData(Encoding.ASCII.GetBytes(payload), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
        return new(payload, signature);
    }

    static async Task Pulse(Authority authority)
    {
        var reply = await authority.Handle(new() { Command = Command.AgentPulse, Agent = new(null, false, 0) }, true);
        Assert.IsTrue(reply.Ok, reply.Message);
    }

    [TestMethod]
    public async Task RedemptionRaisesTheDisplayedAndEnforcedLimitWithoutChangingTheRule()
    {
        var clock = new Clock();
        var app = new ApplicationTarget(ApplicationTarget.Prefix + new string('A',64), "Fixture", "fixture.exe", 3072);
        var reward = Rule("reward.example") with { ApplicationMode = TargetMode.BlockSelected, ApplicationIds = [app.Id] };
        var hard = Rule("hard.example") with { AlwaysBlock = true };
        var state = Exhausted(clock, reward, hard) with { Applications = [app] };
        using var key = RSA.Create(2048);
        string? lease = null;
        var bridge = new RewardWindows(new(reward.Id, "windows-lease.json", key.ExportSubjectPublicKeyInfoPem()), () => lease);
        string path = Path.Combine(Environment.GetEnvironmentVariable("AICT_TEST_ROOT") ?? Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            using var authority = new Authority(StateRepository.CreateNew(Path.Combine(path, "engine.sqlite"), state), clock, [], rewardWindows: bridge);
            await Pulse(authority);
            var basePlan = await authority.Desired();
            Assert.HasCount(2, basePlan.Web.Groups);
            Assert.HasCount(1, basePlan.Apps.Denied);
            var before = (await authority.Handle(new() { Command = Command.RewardStatus })).Reward!.Quota!;
            Assert.IsTrue(before.CanRedeem);
            lease = PolicyJson.Serialize(Sign(key, reward.Id, before));
            var applied = await authority.Desired();
            Assert.HasCount(1, applied.Web.Groups);
            Assert.AreEqual(hard.Id, applied.Web.Groups[0].Id);
            Assert.IsTrue(applied.Web.Required);
            Assert.HasCount(0, applied.Apps.Denied);
            var status = (await authority.Handle(new())).Status!;
            Assert.AreEqual(TimeSpan.FromMinutes(30).Ticks, status.Usage.Single(u => u.GroupId == reward.Id).LimitTicks);
            Assert.AreEqual(TimeSpan.FromMinutes(20), status.Policy.Groups[0].DailyQuota);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(path, true); }
    }

    [TestMethod]
    public void ExtraQuotaUsesNormalForegroundIdleAndSharedUsageAccounting()
    {
        var clock = new Clock();
        var rule = Rule("reward.example");
        var state = Exhausted(clock, rule);
        var day = RuleEngine.Day(state.Policy, clock.UtcNow);
        // Usage may already slightly exceed the base quota by the time the user redeems.
        state = state with { Usage = state.Usage.Put(rule.Id, day, new(TimeSpan.FromMinutes(22).Ticks)) };
        using var key = RSA.Create(2048);
        string? grant = null;
        var bridge = new RewardWindows(new(rule.Id, "windows-lease.json", key.ExportSubjectPublicKeyInfoPem()), () => grant);
        grant = PolicyJson.Serialize(Sign(key, rule.Id, bridge.Status(state, true).Quota!));
        var start = clock.UtcNow;
        var context = new ActivityContext(null, "reward.example");
        var usage = RuleEngine.Account(state.Policy, state.Usage, new(start, TimeSpan.FromMinutes(30), context, Foreground:false));
        state = state with { Clock = new(start.AddMinutes(30), true), Usage = usage };
        Assert.AreEqual(TimeSpan.FromMinutes(10).Ticks, bridge.Status(state, true).Quota!.RemainingTicks);
        // Seven one-minute foreground slices, with an idle slice that charges nothing.
        for (int minute = 30; minute < 38; minute++)
            usage = RuleEngine.Account(state.Policy, usage,
                new(start.AddMinutes(minute), TimeSpan.FromMinutes(1), context, IdleAtStart: minute == 30 ? TimeSpan.FromMinutes(1) : default));
        state = state with { Usage = usage, Clock = new(start.AddMinutes(38), true) };
        Assert.AreEqual(TimeSpan.FromMinutes(3).Ticks, bridge.Status(state, true).Quota!.RemainingTicks);
        var peer = new UsageLedger().Put(rule.Id, day, new(TimeSpan.FromMinutes(3).Ticks));
        state = state with { Usage = usage with { PeerAccounts = new[] { KeyValuePair.Create(Guid.NewGuid(), peer.Accounts) }.ToImmutableDictionary() } };
        var reward = bridge.Status(state, true);
        Assert.AreEqual(0L, reward.Quota!.RemainingTicks);
        Assert.IsTrue(reward.Quota.CanRedeem);
        CollectionAssert.Contains(Plans.Web(state, true, reward).Groups.Single().Reasons.ToArray(), BlockReason.QuotaExhausted);
    }

    [TestMethod]
    public void RejectsOldForgedOrOutOfPeriodGrantsAndKeepsHardRestrictions()
    {
        var clock = new Clock();
        var rule = Rule("reward.example");
        var state = Exhausted(clock, rule);
        using var key = RSA.Create(2048);
        string? json = null;
        var pinned = new RewardWindows(new(rule.Id, "windows-lease.json", key.ExportSubjectPublicKeyInfoPem(), RewardWindows.Fingerprint(rule)), () => json);
        var bridge = new RewardWindows(new(rule.Id, "windows-lease.json", key.ExportSubjectPublicKeyInfoPem()), () => json);
        var quota = bridge.Status(state, true).Quota!;
        var signed = Sign(key, rule.Id, quota);
        json = PolicyJson.Serialize(signed);
        Assert.AreEqual(TimeSpan.FromMinutes(10).Ticks, bridge.Status(state, true).BonusFor(rule.Id));
        var agentMissing = bridge.Status(state, false);
        Assert.AreEqual(TimeSpan.FromMinutes(10).Ticks, agentMissing.BonusFor(rule.Id));
        Assert.IsFalse(agentMissing.Quota!.CanRedeem);
        Assert.AreEqual(0L, bridge.Status(state, false, allowExistingGrant:false).BonusFor(rule.Id));
        Assert.IsNull(bridge.Status(state with { Clock = new(clock.UtcNow, false) }, true).Quota);
        Assert.AreEqual(0L, bridge.Status(state with { Clock = new(clock.UtcNow.AddDays(1), true) }, true).BonusFor(rule.Id));
        Assert.IsNull(pinned.Status(Exhausted(clock, rule with { WebsiteDomains = ["another.example"] }), true).Quota);
        var hard = Exhausted(clock, rule with { AlwaysBlock = true });
        json = PolicyJson.Serialize(Sign(key, rule.Id, bridge.Status(hard, true).Quota!));
        Assert.IsFalse(bridge.Status(hard, true).Quota!.CanRedeem);
        CollectionAssert.Contains(Plans.Web(hard, true, bridge.Status(hard, true)).Groups.Single().Reasons.ToArray(), BlockReason.Always);
        json = PolicyJson.Serialize(Sign(key, Guid.NewGuid(), quota));
        Assert.AreEqual(0L, bridge.Status(state, true).BonusFor(rule.Id));
        json = PolicyJson.Serialize(signed with { Payload = signed.Payload + "0" });
        Assert.AreEqual(0L, bridge.Status(state, true).BonusFor(rule.Id));
        var now = clock.UtcNow.ToUnixTimeMilliseconds();
        json = PolicyJson.Serialize(SignPayload(key, $"v1|{rule.Id:N}|{Guid.NewGuid():N}|{now}|{now + 600_000}"));
        Assert.AreEqual(0L, bridge.Status(state, true).BonusFor(rule.Id));
    }
}
