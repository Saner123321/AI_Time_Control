using System.Collections.Immutable;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Aict.Core;

namespace Aict.Beta;

public sealed record FocusTaskUpdate(string Task, string? ReturnUrl) {
    public void Validate() {
        if (Task is null || Task.Length > 100 || Task.Any(char.IsControl)) {
            throw new ArgumentException("任务描述最多 100 个字符，也可以留空。");
        }
        if (ReturnUrl is {} url && (url.Length > 1024 || url.Any(char.IsControl) || BilibiliPlayback.IsPlayback(WebsitePattern.WebUrl(url)))) {
            throw new ArgumentException("任务入口应为普通 HTTP(S) 网页，不能指向 B 站播放页。");
        }
    }
}

public sealed record FocusReview(Guid SessionId, string VideoKey, FocusFeedback Feedback);
public sealed record FocusContinuation(string Url,DateTimeOffset PauseUntilUtc) {
    public void Validate(){
        if(Url is null || Url.Length>8192 || !BilibiliPlayback.IsPlayback(Url) || PauseUntilUtc==default)
            throw new ArgumentException("无效的观看确认。");
    }
}
public sealed record FocusContinuationResult(DateTimeOffset PauseUntilUtc,bool Accepted);
public sealed record FocusVideoSample(int TabId, string Key, string Title, string? Description, string? Tags, bool Playing) {
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool MarkedMixed { get; init; }

    public void Validate() {
        if (TabId < 0 || Key is null || Key.Length is < 3 or > 20 || Key.Any(c => !char.IsAsciiLetterOrDigit(c))
            || Title is null || Title.Length > 250 || (Description?.Length ?? 0) > 500 || (Tags?.Length ?? 0) > 240) {
            throw new ArgumentException("无效的前台视频样本。");
        }
    }
}

public sealed record FocusStatus(Guid Id, string Task, string? ReturnUrl, FocusMode Mode, DateTimeOffset EndsUtc,
    DateTimeOffset? LockedUntilUtc, string Decision, string Explanation, string? VideoKey, string? VideoTitle);

internal sealed partial class AdaptiveFocus {
    static readonly Guid LockGroupId = Guid.Parse("4bf12943-7945-4252-88f0-82242cfcd1ce");
    static readonly string[] Entertainment = ["鬼畜", "搞笑", "名场面", "沙雕", "整活", "高能集锦", "番剧混剪", "娱乐剪辑", "游戏实况", "动漫混剪"];
    static readonly string[] Instruction = ["教程", "教学", "讲解", "案例", "指南", "入门", "演示", "实操", "函数", "tutorial", "how to"];
    static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase) {
        "一个", "如何", "怎么", "什么", "这个", "那个", "一下", "学习", "视频", "教程", "问题", "解决", "了解", "使用", "the", "how", "to", "of", "for", "and"
    };
    enum Content { Unknown, Useful, Instructional, Mixed, Entertainment, LearnedEntertainment }
    sealed record SeenVideo(string Key, string Page, string Stream, string? Title, long At, bool Playing, long Played,
        bool FollowedPlayback, bool SearchResult, bool Counted, int Risk, Content Kind);
    SeenVideo? seen;
    string? continuedVideo;
    long riskAt;
    string decision = "Waiting", explanation = "等你在前台打开视频。";
    readonly Dictionary<string,(string Page,long At)> study = new(StringComparer.Ordinal);

    public static bool Active(EngineSnapshot state, bool trialExpired) => !trialExpired && !state.UninstallReady
        && state.Focus is {} session
        && (state.Policy.Groups.Any(BilibiliPlayback.HasSiteScope) || Locked(session, state.Clock.Reading));

    public static bool Locked(FocusSession session, ClockReading clock) => session.Mode==FocusMode.Intervene && session.LockedUntilUtc is {} until
        && (clock.EffectiveUtc < until || !clock.Trusted);

    public static string TaskKey(string task) => PolicyJson.Sha256(string.Join("|", Tokens(task).Order(StringComparer.Ordinal)) + "|" + task.Trim().ToLowerInvariant());

    public void TaskChanged() {
        study.Clear();
    }

    public void InterventionEnded() {
        if (seen is {} sample) seen = sample with {Playing=false,Played=0,FollowedPlayback=false,Counted=false,Risk=0};
        study.Clear();
        continuedVideo=null;
        riskAt = 0;
        decision = "Monitoring";
        explanation = "此次暂停已结束，继续按你的规则判断。";
    }

    public void Continued(string url){
        InterventionEnded();
        if(BilibiliPlayback.TryIdentify(url,out string key,out _))continuedVideo=key;
        explanation="已确认继续观看，剩余额度照常扣除。";
    }

    public void Away() {
        if (seen is {} previous) seen = previous with {Playing = false};
    }

    public bool Returned() {
        if (decision == "Returned") return false;
        Away();
        if (seen is {} previous) seen = previous with {Played = 0, Risk = 0, FollowedPlayback = false};
        decision = "Returned";
        explanation = "已打开你指定的任务入口。";
        return true;
    }

    public FocusStatus Status(FocusSession session, ClockReading clock) {
        bool locked = Locked(session, clock);
        // The installed 0.7.0 reader uses endsUtc to expire its local preview suppression
        // after losing contact. Refresh this short lease without imposing a session deadline.
        return new(session.Id, session.Task, session.ReturnUrl, session.Mode, clock.EffectiveUtc.AddSeconds(5),
            locked ? session.LockedUntilUtc : null, locked ? "Redirect" : decision,
            locked ? "检测到连续娱乐或你曾标记的刷偏内容。可以先回到原任务。" :
            session.Mode==FocusMode.Observe ? "偏离提醒已关闭，按视频分类和现有规则观看。" : explanation,
            seen?.Key, seen?.Title);
    }

    public FocusLabel Review(FocusSession session, FocusReview review) {
        if (review.SessionId != session.Id || seen is not {} sample || sample.Key != review.VideoKey) {
            throw new InvalidOperationException("最近识别的视频已经变化，请刷新后再标记。");
        }
        if (review.Feedback == FocusFeedback.Distracting) study.Remove(sample.Key);
        return new(TaskKey(session.Task), sample.Key, sample.Page, review.Feedback);
    }

    public FocusSession Observe(FocusSession session, ClockReading clock, long awake, string stream,
        string? url, FocusVideoSample? video, ImmutableArray<FocusLabel> labels, bool verifiedStudy=false,bool labeledStudy=false) {
        if (!BilibiliPlayback.TryIdentify(url, out string key, out string page)) {
            Away();
            return session;
        }
        if(continuedVideo!=key)continuedVideo=null;
        if (video?.Key != key) video = null;
        var previous = seen is {} recent && awake - recent.At is >= 0 and <= 120_000 ? recent : null;
        bool same = previous?.Key == key;
        bool playing = video?.Playing == true;
        long delta = same && previous!.Stream == stream && previous.Playing && playing && awake >= previous.At && awake - previous.At <= 3500
            ? awake - previous.At : 0;
        long played = same ? previous!.Played + delta : 0;
        var content = verifiedStudy || labeledStudy ? Content.Instructional : Classify(session.Task, key, video, labels);
        int risk = previous is null || awake - riskAt > 120_000 ? 0 : previous.Risk;
        bool searchResult = (same && previous!.SearchResult) || BilibiliPlayback.HasSearchSource(url);
        bool afterWatching = !searchResult && (same ? previous!.FollowedPlayback : previous is {Played: >= 8000}
            && previous.Kind != Content.Instructional
            && previous.Stream == stream && awake - previous.At is >= 0 and <= 15_000);
        bool counted = same && previous!.Counted;
        if (content == Content.Useful) {
            risk = 0;
            if (study.Count >= 16 && !study.ContainsKey(key)) study.Remove(study.MinBy(entry=>entry.Value.At).Key);
            study[key] = (page,awake);
        } else if (content is Content.Instructional or Content.Mixed) {
            risk = 0;
        } else if (!counted && content == Content.Entertainment) {
            risk = Math.Min(4, risk + (afterWatching ? 3 : 1));
            riskAt = awake;
            counted = true;
        }
        seen = new(key, page, stream, video?.Title is {Length:>0} title ? title : same ? previous!.Title : null,
            awake, playing, played, afterWatching, searchResult, counted, risk, content);
        if (Locked(session, clock)) return session;
        bool early = content == Content.LearnedEntertainment && (!same || previous!.Kind != Content.LearnedEntertainment);
        bool redirect = session.Mode==FocusMode.Intervene && continuedVideo!=key && (early || (content is Content.Entertainment or Content.LearnedEntertainment)
            && (afterWatching && risk >= 3 || played >= 120_000));
        (decision, explanation) = (redirect,content) switch {
            (true, _) => ("WouldRedirect", content == Content.LearnedEntertainment
                ? "这条视频曾被你标记为刷偏。" : afterWatching && risk >= 3
                ? "上一条已播放，接着打开了明显偏离当前任务的视频。" : "与任务无关的视频已持续播放。"),
            (_, Content.Useful) => ("Related", "视频与当前任务相关，继续按已设规则观看。"),
            (_, Content.Instructional) => ("Instructional", labeledStudy
                ? "你已将这条视频标为「学习」，观看免扣 B 站娱乐额度。"
                : "看起来是教程，继续按已设额度和日程判断。"),
            (_, Content.Mixed) => ("Mixed", "你将这条视频标为「都有」，按原有额度和日程观看。"),
            (_, Content.Entertainment) => ("Watch", "这条看起来与任务无关，先观察接下来的观看。"),
            _ => ("Uncertain", "当前证据还不足，继续按原规则判断。")
        };
        if (!redirect || !clock.Trusted) return session;
        var end = clock.EffectiveUtc.AddMinutes(session.LockMinutes);
        var taskKey = TaskKey(session.Task);
        var allowed = study.Where(entry=>entry.Key != key && awake-entry.Value.At is >= 0 and <= 600_000)
            .OrderByDescending(entry=>entry.Value.At).Select(entry=>entry.Value.Page)
            .Concat(labels.Where(label=>label.TaskKey==taskKey && label.Feedback==FocusFeedback.Useful).Select(label=>label.Page))
            .Distinct(StringComparer.Ordinal).Take(24).ToImmutableArray();
        return session with {LockedUntilUtc=end, StudyPages=allowed};
    }

    static Content Classify(string task, string key, FocusVideoSample? video, ImmutableArray<FocusLabel> labels) {
        var taskKey = TaskKey(task);
        var known = labels.LastOrDefault(label => label.TaskKey == taskKey && label.VideoKey == key);
        if (known is not null) return known.Feedback == FocusFeedback.Useful ? Content.Useful : Content.LearnedEntertainment;
        if (video?.MarkedMixed == true) return Content.Mixed;
        if (video is null || string.IsNullOrWhiteSpace(video.Title)) return Content.Unknown;
        string topic = (video.Title + " " + video.Tags).ToLowerInvariant();
        string details = (topic + " " + video.Description).ToLowerInvariant();
        var matching = Tokens(task).Intersect(Tokens(details), StringComparer.Ordinal).ToArray();
        bool instruction = Instruction.Any(details.Contains);
        bool strongTopic = matching.Any(t=>t.Length>=4 && t.All(char.IsAsciiLetterOrDigit)) || matching.Length >= 2;
        bool entertainment = Entertainment.Any(topic.Contains);
        if (strongTopic && (instruction || !entertainment)) return Content.Useful;
        if (instruction && !entertainment) return Content.Instructional;
        return entertainment && !instruction && !strongTopic ? Content.Entertainment : Content.Unknown;
    }

    static IEnumerable<string> Tokens(string text) {
        foreach (Match word in Words().Matches(text.ToLowerInvariant())) {
            var value = word.Value;
            if (char.IsAscii(value[0])) {
                if (!Common.Contains(value)) yield return value;
            } else {
                for (int i = 0; i + 1 < value.Length; i++) {
                    string pair = value.Substring(i, 2);
                    if (!Common.Contains(pair)) yield return pair;
                }
            }
        }
    }

    [GeneratedRegex(@"[a-z][a-z0-9]{1,}|[\u3400-\u9fff]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    public static ImmutableArray<WebGroup> ExtraGroups(EngineSnapshot state, WebPlan basePlan, bool trialExpired, ImmutableArray<string> approved,bool canContinue=false) {
        if (!Active(state, trialExpired) || state.Focus is not {} session) return [];
        var groups = ImmutableArray.CreateBuilder<WebGroup>();
        foreach (var group in basePlan.Groups) {
            if (!state.Policy.Groups.Any(policy=>policy.Id==group.Id&&BilibiliPlayback.HasSiteScope(policy))
                || !group.Exceptions.Any(BilibiliPlayback.IsBrowseWildcard)) continue;
            groups.Add(group with {
                Domains = BilibiliPlayback.Patterns,
                Exceptions = group.Exceptions.Where(pattern=>!BilibiliPlayback.IsBrowseWildcard(pattern)).ToImmutableArray(),
                Name = group.Name + " · B 站视频"
            });
        }
        if (Locked(session,state.Clock.Reading)) {
            var pages = session.StudyPages.IsDefault ? ImmutableArray<string>.Empty : session.StudyPages;
            groups.Add(new WebGroup(LockGroupId,TargetMode.BlockSelected,BilibiliPlayback.Patterns,pages,[BlockReason.TimedBlock],
                "回到当前任务",["当前观看已偏离这次专注任务。你可以先回到刚才的任务。"]){
                    StudyVideos=approved.IsEmpty?default:approved,AllowLabeledStudy=state.Clock.Trusted,
                    ContinuePauseUntilUtc=canContinue?session.LockedUntilUtc:null
                });
        }
        return groups.ToImmutable();
    }
}
