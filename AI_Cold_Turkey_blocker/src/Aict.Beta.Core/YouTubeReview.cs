using System.Text.Json;
using System.Text.RegularExpressions;
using Aict.Core;

namespace Aict.Beta;

public static partial class YouTubeReview {
    const string prefix="yt:", origin="https://www.youtube.com";
    static readonly string[] scopeExamples=[
        origin+"/", origin+"/watch?v=M7lc1UVf-VE", origin+"/shorts/M7lc1UVf-VE",
        origin+"/live/M7lc1UVf-VE", origin+"/embed/M7lc1UVf-VE",
        "https://m.youtube.com/", "https://youtube.com/", "https://youtu.be/M7lc1UVf-VE",
        "https://www.youtube-nocookie.com/embed/M7lc1UVf-VE"
    ];

    public static bool HasSiteScope(RuleGroup group)=>group.Enabled&&group.WebsiteMode==TargetMode.BlockSelected
        && group.WebsiteDomains.Any(pattern=>scopeExamples.Any(url=>WebsitePattern.Matches(pattern,url)));

    // The worker sends only the canonical watch address. Reject alternate hosts,
    // user info and tracking parameters before any metadata request.
    public static string? NavigationKey(string? address)=>address is {} value&&Navigation().Match(value) is {Success:true} match
        ? prefix+match.Groups[1].Value : null;

    public static bool IsPlayback(string? address){
        if(!Uri.TryCreate(address,UriKind.Absolute,out var uri) || uri.Scheme is not ("https" or "http"))return false;
        var path=uri.AbsolutePath.Trim('/').Split('/');
        var host=uri.IdnHost;
        string? id=null;
        if(host=="youtu.be" && path is [var shortId])id=shortId;
        if(host is "youtube.com" or "www.youtube.com" or "m.youtube.com"){
            if(path is ["watch"])id=uri.Query.TrimStart('?').Split('&')
                .FirstOrDefault(pair=>pair.StartsWith("v=",StringComparison.Ordinal))?[2..];
            else if(path is ["shorts" or "live" or "embed", var videoId])id=videoId;
        }
        if((host is "youtube-nocookie.com" or "www.youtube-nocookie.com") && path is ["embed",var embedId])id=embedId;
        return id is not null && Key().IsMatch(prefix+Uri.UnescapeDataString(id));
    }

    public static async Task<VideoStudyMetadata?> ReadMetadata(string key,CancellationToken stop=default){
        if(!Key().IsMatch(key))return null;
        var watch=origin+"/watch?v="+key[prefix.Length..];
        try{
            using var response=await BilibiliStudyEvidence.MetadataClient.GetAsync(
                origin+"/oembed?format=json&url="+Uri.EscapeDataString(watch),stop);
            if(!response.IsSuccessStatusCode)return null;
            using var body=JsonDocument.Parse(await response.Content.ReadAsStreamAsync(stop));
            var root=body.RootElement;
            if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("title",out var value)||value.ValueKind!=JsonValueKind.String)return null;
            var title=new string(value.GetString()!.Take(250).Select(ch=>char.IsControl(ch)?' ':ch).ToArray()).Trim();
            return title.Length==0?null:new([title],[]){Title=title};
        }catch(Exception error) when(error is HttpRequestException or IOException or OperationCanceledException or JsonException){
            return null;
        }
    }

    public static string Classify(VideoStudyMetadata metadata){
        if(metadata.Title is not {} title)return "Unknown";
        bool learning=Learning().IsMatch(title), entertainment=Entertainment().IsMatch(title);
        return (learning,entertainment) switch{(true,true)=>"Mixed",(true,false)=>"Study",(false,true)=>"Entertainment",_=>"Unknown"};
    }

    [GeneratedRegex(@"\Ahttps://www\.youtube\.com/watch\?v=([A-Za-z0-9_-]{11})\z",RegexOptions.CultureInvariant)]
    private static partial Regex Navigation();
    [GeneratedRegex(@"\Ayt:[A-Za-z0-9_-]{11}\z",RegexOptions.CultureInvariant)]
    private static partial Regex Key();
    [GeneratedRegex(@"\b(tutorials?|lessons?|lectures?|course|walkthrough|documentation|how to|explained)\b|教程|教學|教学|讲义|講義|公开课|公开課|课程|課程",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)]
    private static partial Regex Learning();
    [GeneratedRegex(@"\b(prank|reaction|funny moments|meme compilation|movie trailer|music video|comedy sketch)\b|搞笑|恶搞|惡搞|鬼畜|娱乐剪辑|娛樂剪輯",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)]
    private static partial Regex Entertainment();
}
