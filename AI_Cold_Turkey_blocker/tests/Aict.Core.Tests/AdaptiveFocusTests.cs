using Aict.Beta;
using Aict.Core;
using Aict.Storage;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Aict.Core.Tests;

[TestClass] public sealed class AdaptiveFocusTests {
    const string First = "BV0000000001", Second = "BV0000000002", Profile = "22222222222222222222222222222222";
    const string Search = "https://search.bilibili.com/all?keyword=XLOOKUP";
    const string Favorite = "https://space.bilibili.com/42/favlist";
    static string Url(string key) => $"https://www.bilibili.com/video/{key}";

    sealed class Clock : IClock {
        public string BootId => "focus-fixture";
        public long Uptime {get;set;}
        public long AwakeMilliseconds => Uptime;
        public DateTimeOffset UtcNow => DateTimeOffset.Parse("2026-11-25T04:00:00Z").AddMilliseconds(Uptime);
    }

    static RuleGroup SiteRule(bool always=false) => new() {Id=Guid.NewGuid(),Name="现有视频规则",AlwaysBlock=always,DailyQuota=TimeSpan.FromMinutes(60),
        WebsiteMode=TargetMode.BlockSelected,WebsiteDomains=["*bilibili*","*youtube*"],WebsiteExceptions=["*search*","*favlist*","*space*", "www.bilibili.com/video/"+First]};

    static (Authority Server,string Database) Open(Clock clock,RuleGroup rule,FocusSession? legacy=null,
        Func<string,CancellationToken,Task<VideoStudyMetadata?>>? studyLookup=null,
        Func<string,CancellationToken,Task<VideoStudyMetadata?>>? youtubeLookup=null,bool taskDeviationPromptsEnabled=false) {
        string dir = Path.Combine(Environment.GetEnvironmentVariable("AICT_TEST_ROOT") ?? Path.GetTempPath(),"focus-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir,"engine.sqlite");
        var state = Authority.Initial(clock) with {Policy=new() {Groups=[rule],ChangeDelay=TimeSpan.Zero},Focus=legacy};
        return (new(StateRepository.CreateNew(file,state),clock,[],studyLookup:studyLookup,youtubeLookup:youtubeLookup,taskDeviationPromptsEnabled:taskDeviationPromptsEnabled),file);
    }

    static async Task<FocusStatus> SetTask(Authority server, string task="查 Excel XLOOKUP") {
        var reply = await server.Handle(new() {Command=Command.UpdateFocusTask,FocusTask=new(task,"https://study.invalid/sheet")});
        Assert.IsTrue(reply.Ok,reply.Message);
        return reply.Status!.Focus!;
    }

    static async Task<Response> Sample(Authority server,string address,string? title,bool playing=true,bool foreground=true,int tab=1,bool markedMixed=false,string? studyLabel=null) {
        await server.Handle(new() {Command=Command.AgentPulse,Agent=new(null,false,0,foreground?"Edge":null)},true);
        var sample = new BrowserSample("Edge",Profile,"",foreground,false,new Uri(address).Host) {Url=address,PatternVersion=1,ActiveTabId=tab,FocusVersion=6,StudyLabelKey=studyLabel};
        if(title is not null && BilibiliPlayback.TryIdentify(address,out var key,out _))sample=sample with {Video=new(tab,key,title,null,null,playing){MarkedMixed=markedMixed}};
        var reply=await server.Handle(new() {Command=Command.BrowserPulse,Browser=sample},true);
        Assert.IsTrue(reply.Ok,reply.Message);
        return reply;
    }

    static bool Denied(WebPlan plan,string url) => plan.Groups.Any(group=>Plans.Denies(group,url));

    static FocusSession Paused(Clock clock)=>new(Guid.NewGuid(),"","https://study.invalid/",FocusMode.Intervene,null,5,clock.UtcNow.AddMinutes(5));

    [TestMethod] public void LiveRoomExceptionCoversOnlySameRoomAndBlancAlias(){
        const string host="live.bilibili.com";
        var rule=SiteRule(always:true) with {WebsiteExceptions=[host+"/123",host+"/blanc/456"]};
        var state=Authority.Initial(new Clock());
        var plan=Plans.Web(state with {Policy=state.Policy with {Groups=[rule]}},true);
        foreach(string path in new[]{"/123","/blanc/123/?from=event","/456","/blanc/456","/blanc/1234","/event/123","/blanc/123/other"}){
            string url="https://"+host+path;
            bool blocked=path is "/blanc/1234" or "/event/123" or "/blanc/123/other";
            Assert.AreEqual(blocked,RuleEngine.Matches(rule,new(null,host){WebsiteUrl=url}),path);
            Assert.AreEqual(blocked,plan.Groups.Any(g=>Plans.Denies(g,url)),path);
        }
        Assert.AreEqual("live:123",BilibiliPlayback.StudyLabelKey("https://live.bilibili.com/blanc/123/?from=event"));
    }

    [TestMethod] public async Task YouTubeStudyUsesExactVideoAndDoesNotRequireBilibili(){
        const string address="https://www.youtube.com/watch?v=M7lc1UVf-VE&list=fixture";
        const string label="yt:M7lc1UVf-VE";
        Assert.AreEqual(label,YouTubePlayback.Key("https://youtu.be/M7lc1UVf-VE"));
        Assert.IsNull(YouTubePlayback.Key("https://youtube.com.evil.test/watch?v=M7lc1UVf-VE"));
        var clock=new Clock();
        using var server=Open(clock,SiteRule() with {WebsiteDomains=["youtube.com"],DailyQuota=TimeSpan.FromSeconds(1)}).Server;
        var response=await Sample(server,address,null,studyLabel:label);
        Assert.IsTrue(response.BrowserPlan!.UseYouTubeStudyLabels);
        clock.Uptime=1000;
        await Sample(server,address,null);
        Assert.AreEqual(0L,(await server.Handle(new())).Status!.Usage.Single().UsedTicks);
        clock.Uptime=2000;
        response=await Sample(server,address,null);
        Assert.AreEqual(TimeSpan.FromSeconds(1).Ticks,(await server.Handle(new())).Status!.Usage.Single().UsedTicks);
        Assert.IsTrue(response.BrowserPlan!.Groups.Any(g=>g.AllowYouTubeStudy));
    }

    [TestMethod] public async Task RoomStudyLabelIsBoundToOneRoomAndExemptsOnlyItsUsage(){
        const string room="https://live.bilibili.com/123/?from=home";
        var clock=new Clock();
        using var server=Open(clock,SiteRule() with {DailyQuota=TimeSpan.FromSeconds(1)}).Server;
        var response=await Sample(server,room,null,studyLabel:"live:123");
        Assert.IsTrue(response.LiveStudyEnabled);
        clock.Uptime=1000;
        await Sample(server,"https://live.bilibili.com/456",null);
        Assert.AreEqual(0L,(await server.Handle(new())).Status!.Usage.Single().UsedTicks);
        clock.Uptime=2000;
        await Sample(server,room,null);
        Assert.AreEqual(TimeSpan.FromSeconds(1).Ticks,(await server.Handle(new())).Status!.Usage.Single().UsedTicks);
    }

    [TestMethod] public async Task ExplicitStudyLabelKeepsBilibiliLearningOutsideTheEntertainmentQuota(){
        var clock=new Clock();
        using var server=Open(clock,SiteRule() with {DailyQuota=TimeSpan.FromSeconds(1)}).Server;
        var labeled=await Sample(server,Url(Second),"搞笑名场面",studyLabel:Second);
        Assert.IsTrue(labeled.BrowserPlan!.UseStudyLabels);
        Assert.AreEqual("Instructional",labeled.Focus!.Decision);
        clock.Uptime=1000;
        await Sample(server,Url(Second),null);
        Assert.AreEqual(0L,(await server.Handle(new())).Status!.Usage.Single().UsedTicks);
        clock.Uptime=2000;
        var exhausted=await Sample(server,Url(Second),null);
        Assert.AreEqual(TimeSpan.FromSeconds(1).Ticks,(await server.Handle(new())).Status!.Usage.Single().UsedTicks);
        Assert.IsTrue(exhausted.BrowserPlan!.Groups.Any(g=>g.Reasons.Contains(BlockReason.QuotaExhausted)&&g.AllowLabeledStudy));
        Assert.IsTrue(exhausted.BrowserPlan!.Groups.Where(g=>Plans.Denies(g,Url(Second))).All(g=>g.AllowLabeledStudy));
        using var hard=Open(clock,SiteRule(true)).Server;
        var blocked=await Sample(hard,Url(Second),null,studyLabel:Second);
        Assert.IsTrue(blocked.BrowserPlan!.Groups.Any(g=>Plans.Denies(g,Url(Second))&&g.AllowLabeledStudy));
        using var paused=Open(clock,SiteRule(),Paused(clock),taskDeviationPromptsEnabled:true).Server;
        var checkpoint=await Sample(paused,Url(Second),null,studyLabel:Second);
        Assert.IsTrue(checkpoint.BrowserPlan!.Groups.Any(g=>g.ContinuePauseUntilUtc is not null&&g.AllowLabeledStudy));
        var stale=await server.Handle(new(){Command=Command.BrowserPulse,
            Browser=new("Edge",Profile,"",true,false,"www.bilibili.com"){Url=Url(Second),ActiveTabId=1,StudyLabelKey=First}},true);
        Assert.AreEqual("REJECTED",stale.Code);
    }

    [TestMethod] public async Task WeeklyBlockAllowsOnlyManuallyLabeledStudyFromFavorites(){
        var clock=new Clock();
        using var server=Open(clock,SiteRule() with {DailyQuota=null,Windows=[new(Weekdays.Wednesday,11*60,13*60)]}).Server;
        var sample=await Sample(server,Url(Second)+"?spm_id_from=333.1387.favlist.content.click",null,studyLabel:Second);
        var plan=sample.BrowserPlan!;
        var matches=plan.Groups.Where(g=>g.Reasons.Contains(BlockReason.WeeklySchedule)&&Plans.Denies(g,Url(Second))).ToArray();
        Assert.IsTrue(plan.UseStudyLabels&&matches.Length>0);
        foreach(var group in matches){
            Assert.IsTrue(group.AllowLabeledStudy);
            Assert.IsFalse(group.AllowSearchedMixed);
            Assert.IsTrue(group.StudyVideos.IsDefaultOrEmpty);
        }
    }

    [TestMethod] public async Task YouTubeReviewWorksWithoutBilibiliAndPreservesExistingBlocks(){
        const string address="https://www.youtube.com/watch?v=M7lc1UVf-VE";
        var clock=new Clock();
        string? key=null;
        using var server=Open(clock,SiteRule(true) with {WebsiteDomains=["youtube.com"]},youtubeLookup:(id,_)=>{
            key=id;
            return Task.FromResult<VideoStudyMetadata?>(new(["Excel tutorials"],[]){Title="Excel tutorials"});
        }).Server;
        await server.Handle(new(){Command=Command.AgentPulse,Agent=new(null,false,0,"Edge")},true);
        var response=await server.Handle(new(){Command=Command.BrowserPulse,
            Browser=new("Edge",Profile,"",true,false,null){PatternVersion=1,FocusVersion=8,StudyNavigation=address}},true);
        Assert.IsTrue(response.Ok,response.Message);
        Assert.IsTrue(response.BrowserPlan!.ReviewYouTube);
        Assert.IsFalse(response.BrowserPlan.ReviewBilibili);
        Assert.AreEqual("yt:M7lc1UVf-VE",key);
        Assert.AreEqual("Excel tutorials",response.StudyReview!.Title);
        Assert.AreEqual("Study",response.StudyReview.Baseline);
        Assert.IsTrue(Denied(response.BrowserPlan,address));
        Assert.IsNull(YouTubeReview.NavigationKey(address+"&list=fixture"));
        Assert.IsNull(YouTubeReview.NavigationKey(address.Replace("youtube.com","youtube.com.evil.test")));
    }

    [TestMethod] public async Task ContinueClearsOnlyTheAdaptivePauseAndPlaybackStillConsumesQuota(){
        var clock=new Clock();
        var (server,_)=Open(clock,SiteRule() with {DailyQuota=TimeSpan.FromSeconds(2)},Paused(clock),taskDeviationPromptsEnabled:true);
        using var owned=server;
        await server.Handle(new(){Command=Command.AgentPulse,Agent=new(null,false,0,"Edge")},true);
        var ticket=Plans.ContinuationFor((await server.Desired()).Web,Url(Second));
        Assert.IsNotNull(ticket);
        var request=new Request{Command=Command.BrowserPulse,Browser=new("Edge",Profile,"",true,false,null){
            PatternVersion=1,FocusVersion=4,ContinueFocus=ticket}};
        var accepted=await server.Handle(request,true);
        Assert.IsTrue(accepted.FocusContinued!.Accepted);
        Assert.IsNull(accepted.Focus!.LockedUntilUtc);
        Assert.IsFalse(Denied(accepted.BrowserPlan!,Url(Second)));
        Assert.IsFalse((await server.Handle(request,true)).FocusContinued!.Accepted);
        await Sample(server,Url(Second),"搞笑名场面");
        clock.Uptime=2000;
        var exhausted=await Sample(server,Url(Second),"搞笑名场面");
        Assert.IsTrue(Denied(exhausted.BrowserPlan!,Url(Second)));
        Assert.IsNull(Plans.ContinuationFor(exhausted.BrowserPlan!,Url(Second)));
        Assert.AreEqual(TimeSpan.FromSeconds(2).Ticks,(await server.Handle(new())).Status!.Usage.Single().KnownTicks);
    }

    [TestMethod] public async Task ConfirmationIsRejectedAfterTheQuotaOrHardBlockChanges(){
        foreach(var limit in new[]{TimeSpan.Zero,TimeSpan.FromMinutes(1)}){
            var clock=new Clock();
            var pause=Paused(clock);
            var rule=SiteRule() with {DailyQuota=limit,AlwaysBlock=limit!=TimeSpan.Zero};
            var (server,_)=Open(clock,rule,pause,taskDeviationPromptsEnabled:true);
            using var owned=server;
            await server.Handle(new(){Command=Command.AgentPulse,Agent=new(null,false,0,"Edge")},true);
            var request=new Request{Command=Command.BrowserPulse,Browser=new("Edge",Profile,"",true,false,null){
                PatternVersion=1,ContinueFocus=new(Url(Second),pause.LockedUntilUtc!.Value)}};
            var reply=await server.Handle(request,true);
            Assert.IsFalse(reply.FocusContinued!.Accepted);
            Assert.IsNull(Plans.ContinuationFor(reply.BrowserPlan!,Url(Second)));
            Assert.IsTrue(Denied(reply.BrowserPlan!,Url(Second)));
        }
    }

    [TestMethod] public async Task OneConfirmationAppliesWhileTheSameVideoContinues(){
        var clock=new Clock();
        var (server,_)=Open(clock,SiteRule(),Paused(clock),taskDeviationPromptsEnabled:true);
        using var owned=server;
        await server.Handle(new(){Command=Command.AgentPulse,Agent=new(null,false,0,"Edge")},true);
        var ticket=Plans.ContinuationFor((await server.Desired()).Web,Url(Second));
        Assert.IsNotNull(ticket);
        var request=new Request{Command=Command.BrowserPulse,Browser=new("Edge",Profile,"",true,false,null){
            PatternVersion=1,ContinueFocus=ticket}};
        Assert.IsTrue((await server.Handle(request,true)).FocusContinued!.Accepted);
        for(int second=0;second<=125;second++){
            clock.Uptime=second*1000;
            var playing=await Sample(server,Url(Second),"搞笑名场面");
            Assert.IsNull(playing.Focus!.LockedUntilUtc);
        }
        clock.Uptime+=1000;
        var next=await Sample(server,Url("BV0000000003"),"另一个搞笑名场面");
        Assert.IsNotNull(next.Focus!.LockedUntilUtc,"a new off-task video can still prompt again");
    }

    [TestMethod] public async Task SearchResultDoesNotCountAsTheNextRecommendation(){
        var clock=new Clock();
        var (server,_)=Open(clock,SiteRule(),taskDeviationPromptsEnabled:true);
        using var owned=server;
        for(int second=0;second<=10;second++){
            clock.Uptime=second*1000;
            await Sample(server,Url(Second),"游戏实况");
        }
        string searchResult=Url("BV0000000003")+"/?spm_id_from=333.337.search-card.all.click";
        for(int second=11;second<=21;second++){
            clock.Uptime=second*1000;
            var result=await Sample(server,searchResult,"游戏实况剪辑");
            Assert.IsNull(result.Focus!.LockedUntilUtc);
        }
        clock.Uptime=22_000;
        string recommendation=Url("BV0000000004")+"?spm_id_from=333.788.player.player_end_recommend";
        var next=await Sample(server,recommendation,"下一条游戏实况");
        Assert.IsNotNull(next.Focus!.LockedUntilUtc);
        Assert.IsNotNull(Plans.ContinuationFor(next.BrowserPlan!,recommendation));
    }

    [TestMethod] public async Task SearchedMixedUsesOnlyTheScopedQuotaException(){
        var clock=new Clock();
        var (server,_)=Open(clock,SiteRule() with{DailyQuota=TimeSpan.FromSeconds(10)});
        using var owned=server;
        for(int second=0;second<=10;second++){
            clock.Uptime=second*1000;
            await Sample(server,Url(Second),"游戏实况");
        }
        string address=Url("BV0000000003")+"/?spm_id_from=333.337.search-card.all.click";
        for(int second=10;second<=15;second++){
            clock.Uptime=second*1000;
            var result=await Sample(server,address,"带讲解的游戏实况",markedMixed:true);
            Assert.AreEqual("Mixed",result.Focus!.Decision);
            Assert.IsNull(result.Focus.LockedUntilUtc);
            Assert.IsTrue(Denied(result.BrowserPlan!,address),"the shared plan still blocks an ordinary visit");
            Assert.IsTrue(result.BrowserPlan!.Groups.All(g=>g.AllowSearchedMixed));
            Assert.IsNull(Plans.ContinuationFor(result.BrowserPlan!,address));
        }
        Assert.AreEqual(TimeSpan.FromSeconds(10).Ticks,(await server.Handle(new())).Status!.Usage.Single().KnownTicks);
        clock.Uptime=16_000;
        await Sample(server,Url("BV0000000003")+"?spm_id_from=333.788.player.player_end_recommend","带讲解的游戏实况",markedMixed:true);
        clock.Uptime=17_000;
        Assert.AreEqual(TimeSpan.FromSeconds(11).Ticks,(await server.Handle(new())).Status!.Usage.Single().KnownTicks);
        var (hard,_)=Open(new Clock(),SiteRule(always:true));
        using var hardOwned=hard;
        var hardResult=await Sample(hard,address,"带讲解的游戏实况",markedMixed:true);
        Assert.IsTrue(Denied(hardResult.BrowserPlan!,address));
        Assert.IsFalse(hardResult.BrowserPlan!.Groups.Any(g=>g.AllowSearchedMixed));
        Assert.IsNull(Plans.ContinuationFor(hardResult.BrowserPlan!,address));
    }

    [TestMethod] public async Task EmbeddedConfirmationRequiresTheCurrentlyVisiblePage(){
        var clock=new Clock();
        var (server,_)=Open(clock,SiteRule(),Paused(clock),taskDeviationPromptsEnabled:true);
        using var owned=server;
        await server.Handle(new(){Command=Command.AgentPulse,Agent=new(null,false,0,"ChatGPTIab")},true);
        var ticket=Plans.ContinuationFor((await server.Desired()).Web,Url(Second));
        Assert.IsNotNull(ticket);
        var sample=new ManualViewingSample(ManualObservation.Confirmed,[Url(First)],0,0,"",[],"fixture"){ContinueFocus=ticket};
        var mismatch=await server.Handle(new(){Command=Command.ManualViewingPulse,ManualViewing=sample},trustedViewer:true);
        Assert.IsFalse(mismatch.FocusContinued!.Accepted);
        await server.Handle(new(){Command=Command.ManualViewingPulse,ManualViewing=sample with{
            VisibleUrls=[Url(Second)],ContinueFocus=null,RenderedKeys=[ManualViewingRules.Key(Url(Second))]
        }},trustedViewer:true);
        clock.Uptime=1000;
        Assert.AreEqual(0L,(await server.Handle(new())).Status!.Usage.Single().KnownTicks,
            "a visible confirmation cover should not consume playback quota");
        var accepted=await server.Handle(new(){Command=Command.ManualViewingPulse,
            ManualViewing=sample with{VisibleUrls=[Url(Second)]}},trustedViewer:true);
        Assert.IsTrue(accepted.FocusContinued!.Accepted);
        Assert.IsFalse(accepted.ManualViewingPlan!.Pages.Single().Denied);
    }

    [TestMethod] public void ResearchTitleAndTagsMustAgreeAndEveryPartMustQualify() {
        const string title="科研团队研发无肢爬行软体机器人";
        Assert.IsTrue(BilibiliStudyEvidence.IsStudy([title],["科研","科普","机械"]));
        Assert.IsFalse(BilibiliStudyEvidence.IsStudy([title],["机器人","分享"]));
        Assert.IsFalse(BilibiliStudyEvidence.IsStudy(["搞笑名场面：教程"],["课程"]));
        Assert.IsFalse(BilibiliStudyEvidence.IsStudy([title,"加更日常"],["科研"]));
    }

    [TestMethod] public void EngineeringDemonstrationRequiresTheSubjectAnApplicationAndTechnicalEvidence() {
        string[] tags=["脑洞","设计","创意","机器人","蚯蚓"];
        Assert.IsTrue(BilibiliStudyEvidence.IsStudy(["仿蚯蚓软体机器人可用于狭窄空间搜救，结构简单"],tags));
        Assert.IsTrue(BilibiliStudyEvidence.IsStudy(["单片机用于温室环境监测，驱动电路实测"],["单片机","制作"]));
        Assert.IsFalse(BilibiliStudyEvidence.IsStudy(["仿蚯蚓软体机器人可用于狭窄空间搜救"],tags));
        Assert.IsFalse(BilibiliStudyEvidence.IsStudy(["带你看机器人内部结构"],tags));
        Assert.IsFalse(BilibiliStudyEvidence.IsStudy(["用于搜救的机器人结构竟是这样的，搞笑名场面"],tags));
        Assert.IsFalse(BilibiliStudyEvidence.IsStudy(["仿蚯蚓软体机器人可用于搜救，结构简单","剧集花絮"],tags));
    }

    [TestMethod] public async Task VerifiedStudyPassesAnExhaustedQuotaButRespectsHardSchedule() {
        var clock=new Clock();
        var approval=new TaskCompletionSource<VideoStudyMetadata?>();
        var rule=SiteRule() with {DailyQuota=TimeSpan.FromSeconds(1),WebsiteExceptions=["*favlist*"]};
        var (server,_)=Open(clock,rule,studyLookup:(key,_)=>key==First?approval.Task:Task.FromResult<VideoStudyMetadata?>(new(["游戏搞笑名场面"],["实况"])));
        using var owned=server;
        await Sample(server,Url(Second),"游戏搞笑名场面");
        clock.Uptime=1000;
        var before=await Sample(server,Url(Second),"游戏搞笑名场面");
        Assert.IsTrue(Denied(before.BrowserPlan!,Url(First)));
        var request=new Request{Command=Command.BrowserPulse,Browser=new("Edge",Profile,"",true,false,null){PatternVersion=1,StudyNavigation=Url(First)}};
        var pending=await server.Handle(request,true);
        Assert.AreEqual(First,pending.StudyCheckKey);
        Assert.IsTrue(Denied(pending.BrowserPlan!,Url(First)));
        approval.SetResult(new(["软体机器人可用于管道勘探，结构简单"],["机器人","设计"]));
        var approved=await server.Handle(request,true);
        Assert.AreEqual("Study",approved.StudyReview?.Baseline);
        Assert.IsFalse(Denied(approved.BrowserPlan!,Url(First)+"?spm_id_from=333.1387.favlist"));
        Assert.IsTrue(Denied(approved.BrowserPlan!,Url(Second)+"?spm_id_from=333.1387.favlist"));
        await Sample(server,Url(First),null);
        clock.Uptime=3500;
        var fromService=(await server.Handle(new())).Status!;
        Assert.AreEqual(TimeSpan.FromSeconds(1).Ticks,fromService.Usage.Single().KnownTicks);
        Assert.IsFalse(fromService.Policy.Groups[0].WebsiteExceptions.Any(e=>e.Contains(First)));
        var hardened=await server.Handle(new(){Command=Command.SubmitPolicy,EditToken=fromService.EditToken,
            Policy=fromService.Policy with {Groups=[rule with {AlwaysBlock=true}]}});
        Assert.IsTrue(hardened.Ok,hardened.Message);
        Assert.IsTrue(Denied((await server.Desired()).Web,Url(First)));
    }

    [TestMethod] public async Task SecondClearlyUnrelatedVideoStopsImmediatelyAfterObservedPlayback() {
        var clock=new Clock();
        var (server,database)=Open(clock,SiteRule(),taskDeviationPromptsEnabled:true);
        using(server){
            await SetTask(server);
            for(int second=0;second<=9;second++){
                clock.Uptime=second*1000;
                var observed=await Sample(server,Url(First),"Excel XLOOKUP 实操教程");
                Assert.AreEqual("Related",observed.Focus!.Decision);
                Assert.IsNull(observed.Focus.LockedUntilUtc);
            }
            clock.Uptime=10000;
            var pending=await Sample(server,Url(Second),null);
            Assert.IsNull(pending.Focus!.LockedUntilUtc,"navigation alone is not enough");
            clock.Uptime=11000;
            var locked=await Sample(server,Url(Second),"游戏名场面：搞笑实况");
            Assert.AreEqual("Redirect",locked.Focus!.Decision);
            Assert.IsTrue(Denied(locked.BrowserPlan!,Url(Second)+"?source=search"));
            Assert.IsFalse(Denied(locked.BrowserPlan!,Url(First)));
            Assert.IsFalse(Denied(locked.BrowserPlan!,Search));
            Assert.IsFalse(Denied(locked.BrowserPlan!,Favorite));
            Assert.IsFalse(Denied(locked.BrowserPlan!,"https://work.invalid/search"));
            var changed=await SetTask(server,"另一项任务");
            Assert.AreEqual(locked.Focus.LockedUntilUtc,changed.LockedUntilUtc);
            var feedback=await server.Handle(new(){Command=Command.ReviewFocus,FocusReview=new(changed.Id,Second,FocusFeedback.Useful)});
            Assert.IsTrue(feedback.Ok);
            Assert.IsTrue(Denied((await server.Desired()).Web,Url(Second)),"feedback cannot end the current lock");
        }
        using var recovered=new Authority(StateRepository.OpenExisting(database),clock,[],taskDeviationPromptsEnabled:true);
        Assert.IsTrue(Denied((await recovered.Desired()).Web,Url(Second)),"lock must persist across restart");
        await recovered.Handle(new() {Command=Command.AgentPulse,Agent=new(null,false,0,"ChatGPTIab")},true);
        var view=await recovered.Handle(new() {Command=Command.ManualViewingPulse,
            ManualViewing=new(ManualObservation.Confirmed,[Url(Second)],0,0,"",[],"fixture")},trustedViewer:true);
        Assert.IsTrue(view.ManualViewingPlan!.Pages.Single().Denied);
        clock.Uptime+=301000;
        Assert.IsFalse(Denied((await recovered.Desired()).Web,Url(Second)),"timed lock expires without relaxing base rules");
    }

    [TestMethod] public async Task WorksWithoutStartingOrNamingATaskAndRemembersFeedback() {
        var clock=new Clock();
        var (server,_)=Open(clock,SiteRule(),taskDeviationPromptsEnabled:true);
        using var owned=server;
        var defaults=(await server.Handle(new())).Status!.Focus!;
        Assert.AreEqual("",defaults.Task);
        for(int second=0;second<=9;second++){
            clock.Uptime=second*1000;
            var sample=await Sample(server,Url(First),"一段背景资料");
            Assert.AreEqual("Uncertain",sample.Focus!.Decision);
        }
        clock.Uptime=10000;
        var background=await Sample(server,Url(Second),"搞笑实况",foreground:false);
        Assert.AreEqual(First,background.Focus!.VideoKey);
        clock.Uptime=11000;
        var stopped=await Sample(server,Url(Second),"搞笑实况");
        Assert.AreEqual("Redirect",stopped.Focus!.Decision);
        Assert.IsTrue(Denied(stopped.BrowserPlan!,Url(Second)));
        Assert.IsTrue((await server.Handle(new(){Command=Command.ReviewFocus,
            FocusReview=new(defaults.Id,Second,FocusFeedback.Distracting)})).Ok);
        clock.Uptime+=301000;
        var learned=await Sample(server,Url(Second),null);
        Assert.AreEqual("Redirect",learned.Focus!.Decision,"new visit detected from saved feedback");
        Assert.AreEqual(defaults.Id,learned.Focus.Id);
        clock.Uptime+=299000;
        await Sample(server,Url(Second),null);
        clock.Uptime+=2000;
        var released=await Sample(server,Url(Second),null);
        Assert.IsNull(released.Focus!.LockedUntilUtc,"the same open page does not immediately renew the pause");
        Assert.IsFalse(Denied(released.BrowserPlan!,Url(Second)));
    }

    [TestMethod] public async Task DefaultObserveModeClearsLegacyPauseAndKeepsVideoClassification(){
        var clock=new Clock();
        var rule=SiteRule() with {DailyQuota=TimeSpan.FromSeconds(5)};
        var (server,database)=Open(clock,rule,Paused(clock));
        using(server){
            var initial=await server.Handle(new());
            Assert.AreEqual(FocusMode.Observe,initial.Status!.Focus!.Mode);
            Assert.IsNull(initial.Status.Focus.LockedUntilUtc);
            Assert.IsFalse(Denied((await server.Desired()).Web,Url(First)));
            for(int second=0;second<=9;second++){
                clock.Uptime=second*1000;
                await Sample(server,Url(First),"搞笑实况");
            }
            clock.Uptime=10000;
            var continued=await Sample(server,Url(Second),"游戏名场面：搞笑实况");
            Assert.IsNull(continued.Focus!.LockedUntilUtc);
            Assert.IsTrue(continued.BrowserPlan!.ReviewBilibili);
            Assert.IsTrue(continued.BrowserPlan.UseStudyLabels);
            Assert.IsFalse(Denied(continued.BrowserPlan,Url(Second)));
            Assert.IsTrue((await server.Handle(new(){Command=Command.ReviewFocus,
                FocusReview=new(continued.Focus.Id,Second,FocusFeedback.Distracting)})).Ok);
            for(int second=11;second<=15;second++){
                clock.Uptime=second*1000;
                await Sample(server,Url(Second),"搞笑实况");
            }
            clock.Uptime=16000;
            var exhausted=await Sample(server,Url(Second),"搞笑实况");
            Assert.IsNull(exhausted.Focus!.LockedUntilUtc);
            Assert.IsTrue(Denied(exhausted.BrowserPlan!,Url(Second)));
            Assert.IsTrue(exhausted.BrowserPlan!.Groups.Any(group=>group.AllowLabeledStudy));
        }
        using var restarted=new Authority(StateRepository.OpenExisting(database),clock,[]);
        Assert.IsNull((await restarted.Handle(new())).Status!.Focus!.LockedUntilUtc);
    }

    [TestMethod] public async Task ContinuesBeyondTheOldTrialAndMigratesTheSavedTask(){
        var clock=new Clock();
        var task=new FocusSession(Guid.NewGuid(),"Excel XLOOKUP","https://study.invalid/sheet",
            FocusMode.Observe,clock.UtcNow.AddMinutes(5),2);
        var (server,database)=Open(clock,SiteRule(),task);
        using(server){
            clock.Uptime=3*60*60*1000;
            var ready=(await server.Handle(new())).Status!.Focus!;
            Assert.AreEqual(task.Task,ready.Task);
            Assert.AreEqual(FocusMode.Observe,ready.Mode);
        }
        using var restarted=new Authority(StateRepository.OpenExisting(database),clock,[]);
        Assert.AreEqual(task.Task,(await restarted.Handle(new())).Status!.Focus!.Task);
    }

    [TestMethod] public async Task DoesNotActivateForAnUnrelatedRule() {
        var clock=new Clock();
        var (server,_)=Open(clock,SiteRule() with {WebsiteDomains=["youtube.com"]});
        using var owned=server;
        Assert.IsNull((await server.Handle(new())).Status!.Focus);
        var response=await Sample(server,Url(Second),"游戏搞笑实况");
        Assert.IsNull(response.Focus);
        Assert.IsFalse(Denied(response.BrowserPlan!,Url(Second)));
    }

    [TestMethod] public async Task RelatedTutorialsAndMereNavigationDoNotLookLikeBingeWatching() {
        var clock=new Clock();
        var (server,_)=Open(clock,SiteRule());
        using var owned=server;
        await SetTask(server);
        for(int i=1;i<=8;i++){
            clock.Uptime=i*1000;
            var other=await Sample(server,Url("BV00000000"+i.ToString("00")),"搞笑实况",playing:false,tab:i);
            Assert.IsNull(other.Focus!.LockedUntilUtc);
        }
        for(int i=9;i<=18;i++){
            clock.Uptime=i*1000;
            await Sample(server,Url(First),"Excel XLOOKUP 函数教程");
        }
        clock.Uptime=19000;
        var studies=await Sample(server,Url(Second),"Excel XLOOKUP 匹配实操案例");
        Assert.AreEqual("Related",studies.Focus!.Decision);
        Assert.IsNull(studies.Focus.LockedUntilUtc);
    }

    [TestMethod] public async Task NarrowingFiltersOnlyPlaybackAndKeepsExplicitVideoExceptionsAndExistingBlocks() {
        var clock=new Clock();
        var rule=SiteRule(always:true);
        var (server,_)=Open(clock,rule);
        using var owned=server;
        var before=(await server.Handle(new())).Status!.Policy;
        var plan=(await server.Desired()).Web;
        Assert.IsTrue(Denied(plan,Url(Second)+"?from=search"));
        Assert.IsTrue(Denied(plan,"https://player.bilibili.com/player.html?from=favlist"));
        Assert.IsFalse(Denied(plan,Search));
        Assert.IsFalse(Denied(plan,Favorite));
        Assert.IsFalse(Denied(plan,Url(First)+"?from=search"));
        Assert.IsFalse(Denied(plan,"https://www.youtube.com/watch?v=fixture&from=search"));
        Assert.IsTrue(Denied(plan,"https://www.youtube.com/watch?v=fixture"));
        Assert.AreEqual(PolicyJson.Fingerprint(before),PolicyJson.Fingerprint((await server.Handle(new())).Status!.Policy));
        var context=new ActivityContext(WebsiteDomain:"www.bilibili.com"){WebsiteUrl=Url(Second)+"?from=search",NarrowBilibiliBrowseExceptions=true};
        Assert.IsTrue(RuleEngine.Matches(rule,context));
        Assert.IsFalse(RuleEngine.Matches(rule,context with {NarrowBilibiliBrowseExceptions=false}));
    }
}
