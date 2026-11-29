using System.Text.Json;
using Aict.Core;

namespace Aict.Beta;

public sealed record BilibiliStudyMetadata(string[] Titles,string[] Tags);
public sealed record StudyReviewMetadata(string Key,string Baseline,string[] Titles,string[] Tags);

public static class BilibiliStudyEvidence {
    static readonly HttpClient Client = new(new HttpClientHandler {UseCookies=false,AllowAutoRedirect=false}) {
        Timeout=TimeSpan.FromSeconds(3),MaxResponseContentBufferSize=256*1024
    };
    static readonly HashSet<string> StudyTags = new(StringComparer.OrdinalIgnoreCase) {
        "科普","知识科普","科研","学术","论文","公开课","课程","网课","教学","教程","软件教程","编程","技术分享","Tutorial"
    };
    static readonly string[] StudyTitle = ["科普","科研","研究","研发","实验","论文","公开课","课程","教学","教程",
        "讲解","讲义","实操","入门","原理","推导","习题","复习","搭建","设计","实现","配置","tutorial","lecture","research"];
    static readonly string[] Entertainment = ["搞笑","鬼畜","整活","名场面","游戏实况","直播切片","番剧","娱乐剪辑","动漫混剪",
        "吃瓜","八卦","跑路","沙雕","反转","挑战赛","恶搞","reaction","prank"];
    static readonly HashSet<string> EngineeringTopics = new(StringComparer.OrdinalIgnoreCase) {
        "机器人","仿生机器人","软体机器人","机械设计","控制系统","嵌入式","单片机","电路设计","传感器"
    };
    static readonly string[] ApplicationCues = ["用于","用来","应用场景","应用于"];
    static readonly string[] DesignCues = ["结构","驱动","控制","原理","传感","电路","算法","材料","性能","实测","精度"];

    static bool ContainsAny(string text,IEnumerable<string> words) =>
        words.Any(word=>text.Contains(word,StringComparison.OrdinalIgnoreCase));

    public static bool IsStudy(IReadOnlyList<string> titles,IReadOnlyList<string> tags) {
        if(titles.Count is <1 or >48 || tags.Count is <1 or >64 || tags.Any(tag=>ContainsAny(tag,Entertainment)))return false;
        bool hasStudyTag=tags.Any(StudyTags.Contains);
        string[] technicalTopics=tags.Where(EngineeringTopics.Contains).ToArray();
        return titles.All(title=>title.Length is >=4 and <=300 && !ContainsAny(title,Entertainment)
            && (hasStudyTag && ContainsAny(title,StudyTitle)
                || ContainsAny(title,technicalTopics) && ContainsAny(title,ApplicationCues) && ContainsAny(title,DesignCues)));
    }

    public static string Classify(BilibiliStudyMetadata metadata) => IsStudy(metadata.Titles,metadata.Tags)
        ? "Study" : metadata.Titles.Concat(metadata.Tags).Any(text=>ContainsAny(text,Entertainment))
        ? "Entertainment" : "Unknown";

    public static async Task<BilibiliStudyMetadata?> ReadMetadata(string key,CancellationToken stop=default) {
        if(BilibiliPlayback.StudyVideoKey("https://www.bilibili.com/video/"+key)!=key)return null;
        try {
            // Public metadata only. No cookies, browsing credentials, tracking
            // query parameters or URLs taken from the response are used.
            var parts=Read("x/player/pagelist",key,"part",49,stop);
            var tags=Read("x/tag/archive/tags",key,"tag_name",65,stop);
            await Task.WhenAll(parts,tags);
            return new(await parts,await tags);
        } catch(Exception error) when(error is HttpRequestException or OperationCanceledException
            or IOException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException) {
            return null;
        }
    }

    static async Task<string[]> Read(string path,string key,string field,int limit,CancellationToken stop) {
        using var request = new HttpRequestMessage(HttpMethod.Get,$"https://api.bilibili.com/{path}?bvid={key}");
        request.Headers.Referrer=new("https://www.bilibili.com/");
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        using var response=await Client.SendAsync(request,stop);
        response.EnsureSuccessStatusCode();
        await using var stream=await response.Content.ReadAsStreamAsync(stop);
        using var json=await JsonDocument.ParseAsync(stream,new() {MaxDepth=24},stop);
        var root=json.RootElement;
        if(root.GetProperty("code").GetInt32()!=0)throw new InvalidDataException("Public video metadata was unavailable.");
        return root.GetProperty("data").EnumerateArray().Take(limit).Select(item=>item.GetProperty(field).GetString()??"").ToArray();
    }
}

internal sealed class BilibiliStudyCatalog(Func<string,CancellationToken,Task<BilibiliStudyMetadata?>> lookup,CancellationToken stop) {
    const long LifetimeMs=60*60*1000, RetryMs=30*1000;
    sealed record Entry(long Started,Task<BilibiliStudyMetadata?> Result);
    readonly Dictionary<string,Entry> entries = new(StringComparer.Ordinal);
    long lastStart = -1000;

    static bool Fresh(Entry entry,long now) => now-entry.Started<
        (entry.Result.IsCompletedSuccessfully && entry.Result.Result is not null ? LifetimeMs : RetryMs);

    public string? Observe(string? address,long now) {
        if(BilibiliPlayback.StudyVideoKey(address) is not {} key)return null;
        if(entries.TryGetValue(key,out var entry) && Fresh(entry,now))
            return !entry.Result.IsCompleted ? key : null;
        if(now-lastStart<750 || entries.Values.Count(item=>!item.Result.IsCompleted)>=2)return key;
        if(entries.Count>=96) {
            string oldest=entries.Where(pair=>pair.Value.Result.IsCompleted).MinBy(pair=>pair.Value.Started).Key;
            entries.Remove(oldest);
        }
        lastStart=now;
        var result=lookup(key,stop);
        entries[key]=new(now,result);
        return result.IsCompleted ? null : key;
    }

    BilibiliStudyMetadata? Metadata(Entry entry,long now)=>entry.Result.IsCompletedSuccessfully && Fresh(entry,now) ? entry.Result.Result : null;
    public string[] Approved(long now)=>entries.Where(pair=>Metadata(pair.Value,now) is {} m && BilibiliStudyEvidence.IsStudy(m.Titles,m.Tags))
        .Select(pair=>pair.Key).Order(StringComparer.Ordinal).ToArray();
    public StudyReviewMetadata? Review(string? address,long now){
        if(BilibiliPlayback.StudyVideoKey(address) is not {} key || !entries.TryGetValue(key,out var entry))return null;
        var metadata=Metadata(entry,now);
        return metadata is null ? null : new(key,BilibiliStudyEvidence.Classify(metadata),
            metadata.Titles.Take(8).Select(title=>title[..Math.Min(250,title.Length)]).ToArray(),
            metadata.Tags.Take(20).Select(tag=>tag[..Math.Min(60,tag.Length)]).ToArray());
    }
}
