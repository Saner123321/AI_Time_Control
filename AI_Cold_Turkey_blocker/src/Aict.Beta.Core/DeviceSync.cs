using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aict.Core;

namespace Aict.Beta;

public sealed record DeviceSyncFrame(Guid DeviceId,long Revision,string TimeZoneId,
    ImmutableDictionary<string,DailyUsage> Accounts,ImmutableArray<RuleGroup>? WebsiteRules) {
    public void Validate() {
        if(DeviceId==Guid.Empty||Revision<0||Accounts is null||Accounts.Count>2048)
            throw new ArgumentException("同步记录的格式或大小不受支持。");
        PolicyValidation.Validate(new(){TimeZoneId=TimeZoneId,Groups=WebsiteRules??[]});
        if(WebsiteRules is {} rules && rules.Any(g=>g.WebsiteMode==TargetMode.None||g.ApplicationMode!=TargetMode.None
            ||!g.ApplicationIds.IsEmpty||!g.ApplicationExceptions.IsEmpty))
            throw new ArgumentException("同步方案只能包含网站规则。");
        foreach(var account in Accounts) {
            var parts=account.Key.Split('/');
            var use=account.Value;
            if(parts.Length is not (2 or 3)||!Guid.TryParseExact(parts[0],"N",out var group)||group==Guid.Empty
                ||parts[1].Length!=10||AccountDay(account.Key) is null
                ||parts.Length==3&&(!Guid.TryParseExact(parts[2],"N",out var slot)||slot==Guid.Empty)
                ||use is null||use.KnownTicks<0||use.KnownTicks>TimeSpan.TicksPerDay*8
                ||use.GapChargedTicks<0||use.GapChargedTicks>TimeSpan.TicksPerDay*8
                ||account.Key!=account.Key.ToLowerInvariant())
                throw new ArgumentException("同步用量记录无效。");
        }
    }

    internal static DateOnly? AccountDay(string key) =>
        key.Length>=43 && DateOnly.TryParseExact(key.AsSpan(33,10),"yyyy-MM-dd",CultureInfo.InvariantCulture,
            DateTimeStyles.None,out var date)?date:null;
}

public sealed record DeviceSyncRequest(Guid DeviceId,bool PublishRules,DeviceSyncFrame? Incoming=null) {
    public void Validate() {
        if(DeviceId==Guid.Empty||Incoming?.DeviceId==DeviceId)throw new ArgumentException("同步设备标识无效。");
        Incoming?.Validate();
    }
}

public static class DeviceSync {
    public static DeviceSyncFrame Export(EngineSnapshot state,Guid deviceId,bool publish,long revision) {
        var groups=state.Policy.Groups.Where(g=>g.WebsiteMode!=TargetMode.None).ToArray();
        var ids=groups.Select(g=>g.Id.ToString("N")).ToHashSet(StringComparer.Ordinal);
        var today=RuleEngine.Day(state.Policy,state.Clock.EffectiveUtc);
        var accounts=state.Usage.Accounts.Where(p=>p.Value.KnownTicks>0&&ids.Contains(p.Key[..32])&&Recent(p.Key,today))
            .ToImmutableDictionary(p=>p.Key,p=>new DailyUsage(p.Value.KnownTicks));
        return new(deviceId,revision,state.Policy.TimeZoneId,accounts,publish
            ? groups.Select(g=>g with{ApplicationMode=TargetMode.None,ApplicationIds=[],ApplicationExceptions=[]}).ToImmutableArray()
            : null);
    }

    public static (EngineSnapshot Snapshot,string Code) Merge(EngineSnapshot state,DeviceSyncRequest request,bool agentHealthy) {
        if(request.Incoming is not {} incoming)return (state,"SYNC_READY");
        if((incoming.TimeZoneId=="UTC")!=(state.Policy.TimeZoneId=="UTC"))return (state,"SYNC_TIME_ZONE");

        var today=RuleEngine.Day(state.Policy,state.Clock.EffectiveUtc);
        var peers=state.Usage.PeerAccounts??ImmutableDictionary<Guid,ImmutableDictionary<string,DailyUsage>>.Empty;
        var recent=peers.GetValueOrDefault(incoming.DeviceId)??ImmutableDictionary<string,DailyUsage>.Empty;
        recent=recent.RemoveRange(recent.Keys.Where(key=>!Recent(key,today)));
        if(!peers.ContainsKey(incoming.DeviceId)&&peers.Count>=8)return (state,"SYNC_DEVICE_LIMIT");

        foreach(var pair in incoming.Accounts.Where(p=>Recent(p.Key,today))) {
            var old=recent.GetValueOrDefault(pair.Key);
            var next=pair.Value;
            if(old is not null) {
                next=next with {
                    KnownTicks=Math.Max(old.KnownTicks,next.KnownTicks),
                    GapChargedTicks=Math.Max(old.GapChargedTicks,next.GapChargedTicks),
                    HasGap=old.HasGap||next.HasGap,
                    GapEstimated=old.GapEstimated||next.GapEstimated,
                    GapChargeComplete=pair.Value.GapChargedTicks>=old.GapChargedTicks&&pair.Value.HasGap
                        ? next.GapChargeComplete : old.GapChargeComplete
                };
            }
            recent=recent.SetItem(pair.Key,next);
        }
        if(recent.Count>4096)return (state,"SYNC_USAGE_LIMIT");
        var nextPeers=peers.SetItem(incoming.DeviceId,recent);
        if(nextPeers!=peers)state=state with{Usage=state.Usage with{PeerAccounts=nextPeers}};

        if(request.PublishRules)
            return (state,incoming.WebsiteRules is not null?"SYNC_TWO_PRIMARY":"SYNC_MERGED");
        if(incoming.WebsiteRules is not {} rules)return (state,"SYNC_NO_PRIMARY");

        var previous=state.SyncedRules;
        if(previous is not null&&previous.DeviceId!=incoming.DeviceId)return (state,"SYNC_PRIMARY_CHANGED");
        if(previous is not null&&incoming.Revision<=previous.Revision)return (state,"SYNC_MERGED");
        var oldIds=previous is null?new HashSet<Guid>():previous.GroupIds.ToHashSet();
        var remoteIds=rules.Select(g=>g.Id).ToHashSet();
        if(state.Policy.Groups.Any(g=>(oldIds.Contains(g.Id)||remoteIds.Contains(g.Id))&&g.ApplicationMode!=TargetMode.None))
            return (state,"SYNC_LOCAL_CONFLICT");
        var target=state.Policy with{Groups=state.Policy.Groups.Where(g=>!oldIds.Contains(g.Id)&&!remoteIds.Contains(g.Id))
            .Concat(rules).ToImmutableArray()};
        bool changed=PolicyJson.Fingerprint(target)!=PolicyJson.Fingerprint(state.Policy);
        if(changed&&state.Pending is not null)return (state,"SYNC_WAITING_LOCAL_EDIT");
        if(changed&&!state.Clock.Trusted)return (state,"SYNC_CLOCK");
        PolicyValidation.Validate(target);
        state=state with{SyncedRules=new(incoming.DeviceId,incoming.Revision,rules.Select(g=>g.Id).ToImmutableArray())};
        if(!changed)return (state,"SYNC_MERGED");
        if(PolicyStrength.IsAtLeastAsRestrictive(state.Policy,target,state.Clock.EffectiveUtc))
            return (state with{Policy=target,Usage=QuotaPeriods.CarryForward(state.Policy,target,state.Usage,state.Clock.EffectiveUtc)},"SYNC_RULES_APPLIED");
        var queued=ChangeQueue.Submit(state,target,state.Clock.Reading);
        queued=queued with{Pending=queued.Pending! with{ApplyAtDeadline=true}};
        var applied=ChangeQueue.TryApply(queued,state.Clock.Reading,agentHealthy);
        return (applied.Snapshot,applied.Status==ApplyStatus.Applied?"SYNC_RULES_APPLIED":"SYNC_RULES_QUEUED");
    }

    static bool Recent(string key,DateOnly today) =>
        DeviceSyncFrame.AccountDay(key) is {} day && day.DayNumber>=today.DayNumber-2&&day.DayNumber<=today.DayNumber+1;

    internal static UsageLedger PrunePeers(UsageLedger usage,DateOnly today) {
        if(usage.PeerAccounts is not {} peers)return usage;
        var remaining=peers;
        foreach(var (id,accounts) in peers) {
            var recent=accounts.RemoveRange(accounts.Keys.Where(key=>!Recent(key,today)));
            remaining=recent.IsEmpty?remaining.Remove(id):remaining.SetItem(id,recent);
        }
        return remaining==peers?usage:usage with{PeerAccounts=remaining.IsEmpty?null:remaining};
    }

    public static string Message(string code)=>code switch {
        "SYNC_RULES_APPLIED"=>"本机已应用收到的网站规则，并合并收到的用量。",
        "SYNC_RULES_QUEUED"=>"网站规则已进入待生效，旧规则继续执行。额度已合并。",
        "SYNC_WAITING_LOCAL_EDIT"=>"额度已合并，网站规则在本机待生效修改处理后继续同步。",
        "SYNC_TIME_ZONE"=>"两台设备须使用相同的规则时区。",
        "SYNC_CLOCK"=>"额度已合并。时间恢复正常后继续同步网站规则。",
        "SYNC_DEVICE_LIMIT"=>"已达到同步设备上限。",
        "SYNC_USAGE_LIMIT"=>"同步用量记录超过上限。",
        "SYNC_PRIMARY_CHANGED"=>"主设备与先前配对的设备不同。旧规则继续执行。",
        "SYNC_LOCAL_CONFLICT"=>"遇到同名编号的本地应用规则，保留现有规则。额度已合并。",
        "SYNC_TWO_PRIMARY"=>"两台设备都设为主设备。额度已合并，请将其中一台设为平板端。",
        "SYNC_NO_PRIMARY"=>"额度已合并，尚未收到主设备的网站规则。",
        "SYNC_READY"=>"本机用量已准备同步，等待另一台设备。",
        _=>"本机已合并收到的其他设备用量。"
    };
}

public sealed record DeviceSyncSettings(string Folder,string PairingKey,bool PublishRules) {
    public byte[] Key() {
        byte[] key=Convert.FromBase64String(PairingKey.Trim());
        if(key.Length!=32)throw new ArgumentException("配对密钥无效，请复制主设备生成的密钥。");
        return key;
    }
    public static string NewKey()=>Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    public static string SettingsPath(string runId)=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AICT","device-sync-"+runId+".json");
    public static string StatusPath(string runId)=>Path.ChangeExtension(SettingsPath(runId),".status.json");
}

public sealed record DeviceSyncStatus(DateTimeOffset CheckedUtc,string Message,DateTimeOffset? LastMergeUtc);

public static class DeviceSyncEncryption {
    const int NonceSize=12,TagSize=16;
    public const int MaxFrameBytes=240*1024;
    static readonly byte[] Context="AICT device sync v1"u8.ToArray();
    static readonly byte[] StudyContext="AICT study websites v1"u8.ToArray();
    public static string FilePrefix(byte[] key)=>"aict-"+Convert.ToHexStringLower(SHA256.HashData(key))[..24]+"-";
    public static byte[] Seal(DeviceSyncFrame frame,byte[] key) => Encrypt(PolicyJson.Serialize(frame),key,Context);
    public static byte[] SealSites(StudySites frame,byte[] key) {
        StudyMaterials.ValidateSites(frame.Sites);
        return Encrypt(PolicyJson.Serialize(frame),key,StudyContext);
    }
    static byte[] Encrypt(string json,byte[] key,byte[] context) {
        var plain=Encoding.UTF8.GetBytes(json);
        if(plain.Length>MaxFrameBytes)throw new InvalidDataException("同步数据超过单次传输上限。");
        byte[] data=new byte[NonceSize+TagSize+plain.Length];
        RandomNumberGenerator.Fill(data.AsSpan(0,NonceSize));
        using var aes=new AesGcm(key,TagSize);
        aes.Encrypt(data.AsSpan(0,NonceSize),plain,data.AsSpan(NonceSize+TagSize),data.AsSpan(NonceSize,TagSize),context);
        return data;
    }
    static string Decrypt(byte[] data,byte[] key,byte[] context) {
        if(data.Length is <=NonceSize+TagSize or >NonceSize+TagSize+MaxFrameBytes)throw new InvalidDataException("同步文件大小无效。");
        var plain=new byte[data.Length-NonceSize-TagSize];
        using var aes=new AesGcm(key,TagSize);
        aes.Decrypt(data.AsSpan(0,NonceSize),data.AsSpan(NonceSize+TagSize),data.AsSpan(NonceSize,TagSize),plain,context);
        return Encoding.UTF8.GetString(plain);
    }
    public static StudySites OpenSites(byte[] data,byte[] key,Guid primary) {
        var frame=PolicyJson.Parse<StudySites>(Decrypt(data,key,StudyContext));
        if(frame.DeviceId!=primary)throw new InvalidDataException("学习网站的来源与主设备不一致。");
        StudyMaterials.ValidateSites(frame.Sites);
        return frame;
    }
    public static DeviceSyncFrame Open(byte[] data,byte[] key) {
        var frame=PolicyJson.Parse<DeviceSyncFrame>(Decrypt(data,key,Context));
        frame.Validate();
        return frame;
    }
}
