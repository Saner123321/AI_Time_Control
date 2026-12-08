using Aict.Beta;
using Microsoft.VisualStudio.TestTools.UnitTesting;
namespace Aict.Core.Tests;
[TestClass] public class BrowserReadinessTests {
    static BrowserProof P(long tick,bool focus=true,string hash="plan")=>new("profile",hash,focus,tick);
    [TestMethod] public void DownloadsFlyoutKeepsAdmissionWithFreshProofOfTheSameWindow(){
        var window=new BrowserWindowProof();
        var tracker=new BrowserReadinessTracker();
        Assert.IsTrue(window.Observe("profile",1,true));
        tracker.Evaluate("Edge",true,"plan",[P(0)],0,true,"Edge");
        for(long now=1000;now<=60000;now+=1000){
            var decision=tracker.Evaluate("Edge",true,"plan",[P(now,window.Observe("profile",1,false))],now,true,"Edge");
            Assert.IsTrue(decision.Ready);
            Assert.IsFalse(decision.InGrace);
        }
        var failed=P(61000,window.Observe("profile",1,false),"");
        Assert.IsFalse(tracker.Evaluate("Edge",true,"plan",[failed],61000,true,"Edge").Ready);
    }
    [TestMethod] public void WindowProofDoesNotTransferToAnotherWindowOrProfile(){
        var window=new BrowserWindowProof();
        Assert.IsFalse(window.Observe("profile",1,false));
        Assert.IsTrue(window.Observe("profile",1,true));
        Assert.IsFalse(window.Observe("profile",2,false));
        Assert.IsFalse(window.Observe("profile",1,false));
        Assert.IsTrue(window.Observe("profile",1,true));
        Assert.IsFalse(window.Observe("other",1,false));
        Assert.IsTrue(window.Observe("profile",1,true));
        Assert.IsFalse(window.Observe("profile",0,true));
        Assert.IsFalse(window.Observe("profile",1,false));
    }
    [TestMethod] public void FocusTransitionDoesNotImmediatelyDisconnectAConfirmedBrowser(){
        var t=new BrowserReadinessTracker();Assert.IsTrue(t.Evaluate("Edge",true,"plan",[P(0)],0,true,"Edge").Ready);
        Assert.IsTrue(t.Evaluate("Edge",true,"plan",[P(1000,false)],1000,true,"Edge").Ready);
        Assert.IsTrue(t.Evaluate("Edge",true,"plan",[P(1500,false)],1500,true,"Edge").InGrace);
        var duringDownload=t.Evaluate("Edge",true,"plan",[P(15000,false)],15000,true,"Edge");
        Assert.IsTrue(duringDownload.Ready);
        Assert.AreEqual("same_profile_focus_grace",duringDownload.Reason);
        Assert.IsTrue(t.Evaluate("Edge",true,"plan",[P(15500)],15500,true,"Edge").Ready);
    }
    [TestMethod] public void FreshBackgroundPulsesCannotIndefinitelyExtendUnmanagedForegroundGrace(){
        var t=new BrowserReadinessTracker();t.Evaluate("Edge",true,"plan",[P(0)],0,true,"Edge");
        for(long now=1000;now<=20000;now+=1000)Assert.IsTrue(t.Evaluate("Edge",true,"plan",[P(now,false)],now,true,"Edge").Ready);
        for(long now=21000;now<=31000;now+=1000)Assert.IsFalse(t.Evaluate("Edge",true,"plan",[P(now,false)],now,true,"Edge").Ready);
    }
    [TestMethod] public void ACompetingProfileOrExpiredHeartbeatCannotUseTheDownloadGrace(){
        var t=new BrowserReadinessTracker();
        t.Evaluate("Edge",true,"plan",[P(0)],0,true,"Edge");
        t.Evaluate("Edge",true,"plan",[P(1000,false)],1000,true,"Edge");
        var other=new BrowserProof("other","plan",false,5000);
        Assert.IsFalse(t.Evaluate("Edge",true,"plan",[P(5000,false),other],5000,true,"Edge").Ready);
        Assert.IsFalse(t.Evaluate("Edge",true,"plan",[P(5000,false)],9500,true,"Edge").Ready);
        Assert.IsFalse(t.Evaluate("Edge",true,"plan",[other with {AwakeTick=10000}],10000,true,"Edge").Ready);
    }
    [TestMethod] public void HeartbeatLeaseIsBoundedAndDoesNotRenewItselfOnPolling(){
        var t=new BrowserReadinessTracker();t.Evaluate("Edge",true,"plan",[P(0)],0,true,"Edge");
        Assert.IsTrue(t.Evaluate("Edge",true,"plan",[P(0)],4000,false,null).Ready);Assert.IsFalse(t.Evaluate("Edge",true,"plan",[P(0)],BrowserReadinessTracker.LeaseMs+1,false,null).Ready);
    }
    [TestMethod] public void NewPlanOrExplicitFailedAcknowledgementNeverReusesOldLease(){
        var t=new BrowserReadinessTracker();t.Evaluate("Edge",true,"plan",[P(0)],0,true,"Edge");Assert.IsFalse(t.Evaluate("Edge",true,"new-plan",[P(0)],100,true,"Edge").Ready);
        t.Evaluate("Edge",true,"plan",[P(200)],200,true,"Edge");Assert.IsFalse(t.Evaluate("Edge",true,"plan",[P(300,true,"")],300,true,"Edge").Ready);
    }
    [TestMethod] public void SleepDoesNotConsumeAwakeLeaseAndNewWakeScheduleStillRequiresAck(){
        var t=new BrowserReadinessTracker();t.Evaluate("Edge",true,"plan",[P(100)],100,true,"Edge");Assert.IsTrue(t.Evaluate("Edge",true,"plan",[P(100)],200,false,null).Ready);Assert.IsFalse(t.Evaluate("Edge",true,"wake-plan",[P(100)],200,false,null).Ready);
    }
    [TestMethod] public void NoProtectionRequiredReleasesGateButDoesNotCreateAnAcknowledgement(){
        var t=new BrowserReadinessTracker();Assert.IsTrue(t.Evaluate("Edge",false,"plan",[],100,true,null).Ready);Assert.IsFalse(t.Evaluate("Edge",true,"plan",[],101,true,"Edge").Ready);
    }
    [TestMethod] public void BackgroundManagedBrowserCanDownloadWithoutClaimingForegroundUsage(){
        var t=new BrowserReadinessTracker();Assert.IsTrue(t.Evaluate("Edge",true,"plan",[P(100,false)],100,true,null).Ready);Assert.IsFalse(t.Evaluate("Chrome",true,"plan",[],100,true,null).Ready);
    }
    [TestMethod] public void ExplicitFailureRevokesLeaseEvenAfterTheFailedSampleBecomesStale(){
        var t=new BrowserReadinessTracker();t.Evaluate("Edge",true,"plan",[P(0)],0,true,"Edge");Assert.IsFalse(t.Evaluate("Edge",true,"plan",[P(100,true,"")],100,true,"Edge").Ready);Assert.IsFalse(t.Evaluate("Edge",true,"plan",[P(100,true,"")],4000,false,null).Ready);
    }
    [TestMethod] public void AFailedFocusedProfileCannotBorrowAnotherProfilesAcknowledgement(){
        var t=new BrowserReadinessTracker();t.Evaluate("Edge",true,"plan",[P(0)],0,true,"Edge");var other=new BrowserProof("other","",true,100);Assert.IsFalse(t.Evaluate("Edge",true,"plan",[P(0,false),other],100,true,"Edge").Ready);
    }
    [TestMethod] public void BriefNativeReconnectKeepsVerifiedRulesButTheGraceHasAHardLimit(){
        var t=new BrowserReadinessTracker();t.Evaluate("Edge",true,"plan",[P(0)],0,true,"Edge");
        Assert.IsTrue(t.Evaluate("Edge",true,"plan",[],15000,true,"Edge").Ready);
        Assert.IsFalse(t.Evaluate("Edge",true,"plan",[],20001,true,"Edge").Ready);
        Assert.IsFalse(t.Evaluate("Edge",true,"plan",[],30000,true,"Edge").Ready);
        Assert.IsTrue(t.Evaluate("Edge",true,"plan",[P(30001)],30001,true,"Edge").Ready);
    }
}
