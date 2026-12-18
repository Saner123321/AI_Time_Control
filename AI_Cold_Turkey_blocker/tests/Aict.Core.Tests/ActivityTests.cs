using Aict.Core;
using Aict.Beta;
using Aict.Storage;
using Microsoft.VisualStudio.TestTools.UnitTesting;
namespace Aict.Core.Tests;
[TestClass]public sealed class ActivityTests {
    sealed class Clock:IClock {
        readonly DateTimeOffset start=DateTimeOffset.UtcNow;
        public string BootId=>"study-test";
        public long Uptime{get;set;}
        public long AwakeMilliseconds=>Uptime;
        public DateTimeOffset UtcNow=>start.AddMilliseconds(Uptime);
    }

    [TestMethod]public async Task StudyViewingRequiresForegroundPlaybackAndPersistsOnlyTime(){
        string dir=Path.Combine(Environment.GetEnvironmentVariable("AICT_TEST_ROOT")??Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file=Path.Combine(dir,"engine.sqlite");
        var clock=new Clock();
        var state=StateRepository.CreateNew(file,Authority.Initial(clock));
        var frames=new List<ActivityFrame>();
        using var authority=new Authority(state,clock,[],recordActivity:frames.Add);
        var browser=new BrowserSample("Edge",Guid.NewGuid().ToString("N"),"",true,true,"www.bilibili.com"){
            Url="https://www.bilibili.com/video/BV0000000001",ActiveTabId=1,StudyViewing=true};
        async Task Observe(BrowserSample sample,string foreground="Edge",bool locked=false,double idle=90){
            await authority.Handle(new(){Command=Command.AgentPulse,Agent=new(null,locked,idle,foreground)},true);
            var response=await authority.Handle(new(){Command=Command.BrowserPulse,Browser=sample},true);
            Assert.IsTrue(response.StudyViewingEnabled);
            clock.Uptime+=1000;
            await authority.Handle(new());
        }
        await Observe(browser);
        await Observe(browser with {StudyViewing=false});
        await Observe(browser with {Domain="www.youtube.com",Url="https://www.youtube.com/watch?v=M7lc1UVf-VE&t=6"});
        await Observe(browser,"Chrome");
        await Observe(browser,locked:true);
        var fileTab=browser with {Url=null,Domain=null,StudyViewing=false,MaterialIdleMinutes=5};
        await Observe(fileTab,idle:299);
        await Observe(fileTab,idle:300);
        await Observe(fileTab,locked:true,idle:1);
        await Observe(fileTab,"Chrome",idle:1);
        await Observe(fileTab,idle:1);
        Assert.ThrowsExactly<ArgumentException>(()=>new Request{Command=Command.BrowserPulse,
            Browser=browser with {Focused=false}}.Validate());
        var live=browser with {Domain="live.bilibili.com",Url="https://live.bilibili.com/123",
            LivePlaying=true,StudyLabelKey="live:123"};
        void ValidateLive(BrowserSample sample)=>new Request{Command=Command.BrowserPulse,Browser=sample}.Validate();
        ValidateLive(live);
        Assert.ThrowsExactly<ArgumentException>(()=>ValidateLive(live with {StudyLabelKey="live:456"}));
        Assert.ThrowsExactly<ArgumentException>(()=>ValidateLive(live with {LivePlaying=false}));
        Assert.ThrowsExactly<ArgumentException>(()=>ValidateLive(live with {StudyLabelKey=null}));
        await Observe(live);
        await Observe(live with {StudyViewing=false,StudyLabelKey=null});
        await Observe(live,locked:true);
        var store=new ActivityRepository(file);
        store.AddStudyViewing(frames);
        store.AddStudyViewing(frames);
        var intervals=store.ReadStudyViewing(0);
        Assert.HasCount(4,intervals); // Adjacent material and live study frames coalesce.
        Assert.AreEqual(5000L,intervals.Sum(row=>row.EndMs-row.StartMs));
        Assert.AreEqual(intervals[^1],store.ReadStudyViewing(intervals[^2].EndMs).Single());
    }
    [TestMethod]public void NonQuotaActivitySplitsMidnightAndSeparatesApplicationFromWebsite(){var start=new DateTimeOffset(2026,11,3,15,59,59,TimeSpan.Zero);var rows=ActivityAccounting.Expand(new("Asia/Shanghai",new(start,TimeSpan.FromSeconds(2),new("app-id","example.com")),"Browser.exe"));Assert.AreEqual(4,rows.Length);Assert.AreEqual(2,rows.Count(r=>r.Kind=="app"));Assert.IsTrue(rows.All(r=>r.KnownTicks==TimeSpan.TicksPerSecond));}
    [TestMethod]public void IdleLockedSleepAndMissingObservationsHaveDistinctMeaning(){var start=new DateTimeOffset(2026,11,3,6,0,0,TimeSpan.Zero);var slice=new UsageSlice(start,TimeSpan.FromSeconds(5),new("app"));Assert.AreEqual(0,ActivityAccounting.Expand(new("UTC",slice with{SessionLocked=true},"App.exe")).Length);Assert.AreEqual(0,ActivityAccounting.Expand(new("UTC",slice with{IdleAtStart=TimeSpan.FromSeconds(60)},"App.exe")).Length);var gap=ActivityAccounting.Expand(new("UTC",slice with{ObservationKnown=false},"App.exe")).Single();Assert.AreEqual(0L,gap.KnownTicks);Assert.AreEqual(TimeSpan.FromSeconds(5).Ticks,gap.UnknownTicks);}
    [TestMethod]public void IncrementalActivityStorageDoesNotChangeRulesAndEscapesSpreadsheetFormulas(){string dir=Path.Combine(Environment.GetEnvironmentVariable("AICT_TEST_ROOT")!,Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var now=new DateTimeOffset(2026,11,3,6,0,0,TimeSpan.Zero);var snapshot=new EngineSnapshot{Clock=new(now,true)};string file=Path.Combine(dir,"engine.sqlite");var state=StateRepository.CreateNew(file,snapshot);var activity=new ActivityRepository(file);var frame=new ActivityFrame("UTC",new(now,TimeSpan.FromSeconds(2),new("application")),"=UNTRUSTED.exe");activity.Add([frame]);activity.Add([frame]);Assert.AreEqual(TimeSpan.FromSeconds(4).Ticks,activity.Read().Single().KnownTicks);Assert.AreEqual(0L,state.Read().Revision);StringAssert.Contains(ActivityRepository.ToCsv(activity.Read()),"'=UNTRUSTED.exe");}
}
