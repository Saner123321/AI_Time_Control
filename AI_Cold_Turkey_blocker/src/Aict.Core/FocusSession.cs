using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Aict.Core;

public enum FocusMode { Observe, Intervene }
public enum FocusFeedback { Useful, Distracting }

// EndsUtc and Mode also accept snapshots written by the v25 pilot.
public sealed record FocusSession(Guid Id, string Task, string? ReturnUrl, FocusMode Mode,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? EndsUtc,
    int LockMinutes, DateTimeOffset? LockedUntilUtc = null,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] ImmutableArray<string> StudyPages = default);

public sealed record FocusLabel(string TaskKey, string VideoKey, string Page, FocusFeedback Feedback);

public static class YouTubePlayback {
    const string origin="https://www.youtube.com";
    static readonly string[] scopeExamples=[
        origin+"/", origin+"/watch?v=M7lc1UVf-VE", origin+"/shorts/M7lc1UVf-VE",
        origin+"/live/M7lc1UVf-VE", origin+"/embed/M7lc1UVf-VE",
        "https://m.youtube.com/", "https://youtube.com/", "https://youtu.be/M7lc1UVf-VE",
        "https://www.youtube-nocookie.com/embed/M7lc1UVf-VE"
    ];

    public static bool HasSiteScope(RuleGroup group)=>group.Enabled&&group.WebsiteMode==TargetMode.BlockSelected
        && group.WebsiteDomains.Any(pattern=>scopeExamples.Any(url=>WebsitePattern.Matches(pattern,url)));

    public static string? Key(string? address){
        if(!Uri.TryCreate(address,UriKind.Absolute,out var uri) || uri.Scheme is not ("https" or "http"))return null;
        if(!uri.IsDefaultPort || uri.UserInfo.Length!=0)return null;
        var raw=uri.AbsolutePath[1..];
        var path=(raw.EndsWith('/')?raw[..^1]:raw).Split('/');
        var host=uri.IdnHost.TrimEnd('.');
        string? id=null;
        if(host=="youtu.be" && path is [var shortId])id=shortId;
        if(host is "youtube.com" or "www.youtube.com" or "m.youtube.com"){
            if(path is ["watch"])id=uri.Query.TrimStart('?').Split('&')
                .FirstOrDefault(pair=>pair.StartsWith("v=",StringComparison.Ordinal))?[2..];
            else if(path is ["shorts" or "live" or "embed", var videoId])id=videoId;
        }
        if((host is "youtube-nocookie.com" or "www.youtube-nocookie.com") && path is ["embed",var embedId])id=embedId;
        if(id is null)return null;
        id=Uri.UnescapeDataString(id);
        return id.Length==11 && id.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_') ? "yt:"+id : null;
    }
}

public static partial class BilibiliPlayback {
    static readonly string[] Hosts = ["www.bilibili.com", "bilibili.com", "m.bilibili.com"];
    static readonly string[] Paths = ["/video/", "/bangumi/play/", "/list/", "/medialist/play/", "/festival/"];
    public static ImmutableArray<string> Patterns { get; } = [.. Hosts.SelectMany(host => Paths.Select(path => "*://" + host + path + "*")), "player.bilibili.com"];
    static readonly HashSet<string> BrowseWildcards = new(StringComparer.OrdinalIgnoreCase) {
        "*search*", "*favlist*", "*space*", "*history*", "*message*"
    };

    public static bool IsPlayback(string address) => Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && (uri.Scheme is "http" or "https") && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && (uri.IdnHost == "player.bilibili.com" || Hosts.Contains(uri.IdnHost)
            && Paths.Any(path => uri.AbsolutePath.StartsWith(path, StringComparison.OrdinalIgnoreCase)));

    // Expand only exact room exceptions at evaluation time. Keep stored policy and globs unchanged.
    public static IEnumerable<string> ExceptionPages(string pattern) {
        string page=WebsitePattern.Normalize(pattern);
        yield return page;
        const string host="live.bilibili.com";
        if(!page.StartsWith(host+"/",StringComparison.Ordinal) || !LiveRoomPath().IsMatch(page[host.Length..])) yield break;
        string room=page[(page.LastIndexOf('/')+1)..];
        yield return host+(page.StartsWith(host+"/blanc/",StringComparison.Ordinal)?"/":"/blanc/")+room;
    }

    public static bool IsLiveRoom(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && uri.Scheme=="https" && uri.IsDefaultPort && uri.UserInfo.Length==0
        && uri.IdnHost=="live.bilibili.com" && LiveRoomPath().IsMatch(uri.AbsolutePath);

    public static string? StudyLabelKey(string? address) => IsLiveRoom(address)
        ? "live:" + new Uri(address!).Segments.Last().TrimEnd('/') : StudyVideoKey(address);

    public static bool HasSiteScope(RuleGroup group) => group.Enabled && group.WebsiteMode == TargetMode.BlockSelected
        && group.WebsiteDomains.Any(pattern => pattern.Equals("bilibili.com", StringComparison.OrdinalIgnoreCase)
                                             || pattern.Equals("*bilibili*", StringComparison.OrdinalIgnoreCase));

    public static bool IsBrowseWildcard(string pattern) => BrowseWildcards.Contains(pattern);

    public static string? StudyVideoKey(string? address) =>
        TryIdentify(address, out string key, out string page) && key.StartsWith("BV", StringComparison.Ordinal)
        && page.Contains("/video/", StringComparison.Ordinal) ? key : null;

    public static bool HasSearchSource(string? address) =>
        Uri.TryCreate(address,UriKind.Absolute,out var uri) && uri.Query.TrimStart('?').Split('&')
            .Any(parameter=>parameter.StartsWith("spm_id_from=333.337.search-card.",StringComparison.Ordinal));

    public static bool TryIdentify(string? address, out string key, out string page) {
        key = page = "";
        if (address is null || !IsPlayback(address) || !Uri.TryCreate(address, UriKind.Absolute, out var uri)) return false;
        var match = CandidatePath().Match(uri.AbsolutePath);
        if (!match.Success) return false;
        // Preserve BVID case. Tracking/query parameters do not create a new video.
        key = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        page = uri.IdnHost + uri.AbsolutePath.TrimEnd('/');
        return true;
    }

    [GeneratedRegex(@"^/(?:video/((?:BV[A-Za-z0-9]{10}|av[0-9]{1,18}))|bangumi/play/((?:ep|ss)[0-9]{1,18}))/?$", RegexOptions.CultureInvariant)]
    private static partial Regex CandidatePath();

    [GeneratedRegex(@"^/(?:blanc/)?[0-9]{1,18}/?$", RegexOptions.CultureInvariant)]
    private static partial Regex LiveRoomPath();

}
