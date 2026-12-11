using System.Collections.Immutable;
using System.Security.Cryptography;
using Aict.Beta;
using Aict.Storage;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Aict.Core.Tests;

[TestClass]
public sealed class DeviceSyncTests {
    static readonly DateTimeOffset Now=new(2026,11,29,10,0,0,TimeSpan.Zero);
    static readonly DateOnly Day=new(2026,11,29);
    static readonly Guid Desktop=Guid.NewGuid(),Tablet=Guid.NewGuid();
    static readonly RuleGroup Video=new(){
        Id=Guid.NewGuid(),Name="视频",WebsiteMode=TargetMode.BlockSelected,
        WebsiteDomains=["bilibili.com"],DailyQuota=TimeSpan.FromMinutes(10)
    };
    static EngineSnapshot Baseline()=>new(){Policy=new(){TimeZoneId="UTC",Groups=[Video]},Clock=new(Now,true)};

    [TestMethod]
    public void SharesQuotaWithoutRepeatingOrResendingPeerUsage() {
        var local=Baseline();
        local=local with{Usage=local.Usage.Put(Video.Id,Day,new(TimeSpan.FromMinutes(6).Ticks))};
        var second=Baseline() with{Usage=new UsageLedger().Put(Video.Id,Day,new(TimeSpan.FromMinutes(5).Ticks))};
        var packet=DeviceSync.Export(second,Tablet,false,2);
        var first=DeviceSync.Merge(local,new(Desktop,true,packet),true).Snapshot;
        Assert.AreEqual(TimeSpan.FromMinutes(11).Ticks,first.Usage.GetCombined(Video.Id,Day).ChargedTicks);
        Assert.IsTrue(RuleEngine.Evaluate(first.Policy,first.Usage,new(WebsiteDomain:"bilibili.com"),first.Clock.Reading).Blocked);
        var replay=DeviceSync.Merge(first,new(Desktop,true,packet),true).Snapshot;
        Assert.AreSame(first,replay);
        var rollback=DeviceSync.Merge(replay,new(Desktop,true,DeviceSync.Export(Baseline(),Tablet,false,1)),true).Snapshot;
        Assert.AreEqual(TimeSpan.FromMinutes(11).Ticks,rollback.Usage.GetCombined(Video.Id,Day).ChargedTicks);
        Assert.AreEqual(TimeSpan.FromMinutes(6).Ticks,DeviceSync.Export(rollback,Desktop,true,3).Accounts.Values.Single().KnownTicks);
        Assert.AreEqual(TimeSpan.FromMinutes(11).Ticks,PolicyJson.Parse<EngineSnapshot>(PolicyJson.Serialize(rollback)).Usage.GetCombined(Video.Id,Day).ChargedTicks);
    }

    [TestMethod]
    public void PeerLostConnectionTimeCannotDrainTheLocalQuota() {
        var local=Baseline();
        local=local with{Usage=local.Usage.Put(Video.Id,Day,new(TimeSpan.FromMinutes(2).Ticks,true) {
            GapChargedTicks=TimeSpan.FromSeconds(12).Ticks,GapChargeComplete=true
        })};
        // A peer that never confirms collection reports only unobserved time.
        var peerUsage=new UsageLedger().Put(Video.Id,Day,new(0,true){
            GapChargedTicks=TimeSpan.FromMinutes(40).Ticks,GapChargeComplete=true
        });
        var legacy=new DeviceSyncFrame(Tablet,2,"UTC",peerUsage.Accounts,null);
        var merged=DeviceSync.Merge(local,new(Desktop,true,legacy),true).Snapshot;
        var combined=merged.Usage.GetCombined(Video.Id,Day);
        Assert.AreEqual(TimeSpan.FromMinutes(2).Ticks,combined.KnownTicks);
        Assert.AreEqual(TimeSpan.FromSeconds(12).Ticks,combined.GapChargedTicks);
        Assert.IsTrue(combined.GapChargeComplete);
        Assert.IsFalse(RuleEngine.Evaluate(merged.Policy,merged.Usage,new(WebsiteDomain:"bilibili.com"),merged.Clock.Reading).Blocked);
        var outgoing=DeviceSync.Export(merged,Desktop,true,3);
        Assert.AreEqual(new DailyUsage(TimeSpan.FromMinutes(2).Ticks),outgoing.Accounts.Values.Single());
        Assert.IsEmpty(DeviceSync.Export(Baseline() with{Usage=peerUsage},Tablet,false,3).Accounts);
        var onlyPeer=new UsageLedger{PeerAccounts=new[]{KeyValuePair.Create(Tablet,peerUsage.Accounts)}.ToImmutableDictionary()};
        Assert.AreEqual(0L,onlyPeer.GetCombined(Video.Id,Day).ChargedTicks);
    }

    sealed class Clock : IClock {
        public string BootId=>"peer-prune-test";
        public long Uptime=>0;
        public long AwakeMilliseconds=>0;
        public DateTimeOffset UtcNow=>Now;
    }

    [TestMethod]
    public async Task ExpiresOldPeerRecordsWithoutAnotherSyncAndKeepsLocalHistory() {
        var state=Baseline();
        var yesterday=Day.AddDays(-1);var expired=Day.AddDays(-3);
        var local=state.Usage.Put(Video.Id,expired,new(120));
        var stale=new UsageLedger().Put(Video.Id,expired,new(200));
        var recent=new UsageLedger().Put(Video.Id,yesterday,new(300));
        var other=Guid.NewGuid();
        var usage=local with{PeerAccounts=ImmutableDictionary<Guid,ImmutableDictionary<string,DailyUsage>>.Empty
            .Add(Tablet,stale.Accounts).Add(other,stale.Accounts.AddRange(recent.Accounts))};
        string folder=Path.Combine(Environment.GetEnvironmentVariable("AICT_TEST_ROOT")??Path.GetTempPath(),"peer-prune-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var clock=new Clock();
        var repository=StateRepository.CreateNew(Path.Combine(folder,"state.sqlite"),state with{Usage=usage,ServiceAnchor=Authority.Initial(clock).ServiceAnchor});
        var events=new List<string>();
        using var authority=new Authority(repository,clock,[],(kind,_)=>events.Add(kind));
        await authority.Handle(new());
        var saved=repository.Read().Snapshot.Usage;
        CollectionAssert.AreEquivalent(local.Accounts.ToArray(),saved.Accounts.ToArray());
        Assert.AreEqual(300L,saved.GetCombined(Video.Id,yesterday).ChargedTicks);
        Assert.AreEqual(120L,saved.GetCombined(Video.Id,expired).ChargedTicks);
        Assert.IsFalse(saved.PeerAccounts!.ContainsKey(Tablet));
        Assert.HasCount(1,saved.PeerAccounts[other]);
        CollectionAssert.Contains(events,"ExpiredPeerUsagePruned");
    }

    [TestMethod]
    public void QuotaSlotsRemainIndependentOnSameDay() {
        var first=new QuotaSlot(Guid.NewGuid(),0,720,TimeSpan.FromMinutes(5),"上午");
        var second=new QuotaSlot(Guid.NewGuid(),720,1440,TimeSpan.FromMinutes(7),"下午");
        var state=Baseline();
        state=state with{Policy=state.Policy with{Groups=[Video with{DailyQuota=null,QuotaSlots=[first,second]}]}};
        var peer=state with{Usage=state.Usage.Put(Video.Id,Day,new(TimeSpan.FromMinutes(5).Ticks),first.Id)};
        var merged=DeviceSync.Merge(state,new(Desktop,true,DeviceSync.Export(peer,Tablet,false,2)),true).Snapshot;
        Assert.AreEqual(TimeSpan.FromMinutes(5).Ticks,merged.Usage.GetCombined(Video.Id,Day,first.Id).ChargedTicks);
        Assert.AreEqual(0L,merged.Usage.GetCombined(Video.Id,Day,second.Id).ChargedTicks);
    }

    [TestMethod]
    public void ReceivingWeakerRuleUsesLocalDelayAndKeepsAppRules() {
        var local=Baseline();
        var app=Video with{Id=Guid.NewGuid(),ApplicationMode=TargetMode.BlockSelected,ApplicationIds=["example"],WebsiteMode=TargetMode.None,WebsiteDomains=[]};
        local=local with{Policy=local.Policy with{Groups=[Video,app]}};
        var primary=Baseline();
        primary=primary with{Policy=primary.Policy with{Groups=[Video with{DailyQuota=TimeSpan.FromMinutes(20)}]}};
        var received=DeviceSync.Merge(local,new(Tablet,false,DeviceSync.Export(primary,Desktop,true,5)),true);
        Assert.AreEqual("SYNC_RULES_QUEUED",received.Code);
        Assert.IsNotNull(received.Snapshot.Pending);
        Assert.AreEqual(Now.AddHours(24),received.Snapshot.Pending.NotBeforeUtc);
        Assert.AreEqual(TimeSpan.FromMinutes(10),received.Snapshot.Policy.Groups.Single(g=>g.Id==Video.Id).DailyQuota);
        var queued=PolicyJson.Parse<PolicyConfiguration>(received.Snapshot.Pending.TargetJson);
        Assert.IsTrue(queued.Groups.Any(g=>g.Id==app.Id && g.ApplicationIds.SequenceEqual(app.ApplicationIds)));
        var stale=DeviceSync.Merge(received.Snapshot,new(Tablet,false,DeviceSync.Export(Baseline(),Desktop,true,4)),true).Snapshot;
        Assert.AreEqual(received.Snapshot.Pending,stale.Pending);
    }

    [TestMethod]
    public void AuthenticatedFileRejectsWrongKeyAndTampering() {
        var frame=DeviceSync.Export(Baseline(),Desktop,true,4);
        byte[] key=Convert.FromBase64String(DeviceSyncSettings.NewKey());
        byte[] file=DeviceSyncEncryption.Seal(frame,key);
        Assert.AreEqual(PolicyJson.Serialize(frame),PolicyJson.Serialize(DeviceSyncEncryption.Open(file,key)));
        Assert.Throws<CryptographicException>(()=>DeviceSyncEncryption.Open(file,new byte[32]));
        file[^1]^=1;
        Assert.Throws<CryptographicException>(()=>DeviceSyncEncryption.Open(file,key));
    }
}
