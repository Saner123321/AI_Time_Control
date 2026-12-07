using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Aict.Beta;
using Aict.Core;

// Display continuity is deliberately independent of the short usage-proof lease.
// Missing accessibility data never becomes permission to expose a blocked pane.
internal sealed class ManualViewContinuity {
    internal sealed record Target(Rectangle Bounds,string Key,string Text,bool Held,FocusContinuation? Continuation=null);
    sealed class WindowState {
        internal int Pid;
        internal Rectangle Owner;
        internal List<Rectangle> Surfaces=new();
        internal List<VisibleBrowserPage> Pages=new();
        internal readonly Dictionary<string,long> ProofAt=new();
        internal HashSet<string> CurrentPages=new();
        internal int SelectedTab=-1;
    }
    readonly Dictionary<long,WindowState> windows=new();
    internal void Observe(BrowserProbeResult sample,long at){
        if(sample.Window==0||sample.OwnerWidth<=0||sample.OwnerHeight<=0)return;
        // Positive shell controls are sufficient even when a long chat prevented
        // the full scan from completing. Missing tabs alone are never sufficient.
        if(sample.State=="browser_pane_collapsed"||ManualBrowserProbe.CollapsedLayout(sample)){windows.Remove(sample.Window);return;}
        if(!windows.TryGetValue(sample.Window,out var state)||state.Pid!=sample.Pid){
            if(windows.Count>=8)windows.Clear();
            windows[sample.Window]=state=new(){Pid=sample.Pid};
        }
        var owner=new Rectangle(sample.OwnerX,sample.OwnerY,sample.OwnerWidth,sample.OwnerHeight);
        // A positively observed tab switch must not transfer another tab's held
        // denial. An unavailable tab observation does not invalidate a reload.
        if(sample.SelectedTabIndex>=0){
            if(state.SelectedTab>=0&&state.SelectedTab!=sample.SelectedTabIndex){state.Pages.Clear();state.ProofAt.Clear();state.CurrentPages.Clear();}
            state.SelectedTab=sample.SelectedTabIndex;
        }
        // A completed shell observation positively confirms that the pane closed.
        if(sample.ShellComplete&&!sample.BrowserTabsPresent&&sample.Pages.Count==0&&sample.ChatToolbar is {} toolbar&&
            state.Surfaces.Count>0&&state.Surfaces.All(s=>toolbar.Rectangle.Left<=s.Left+s.Width/2&&toolbar.Rectangle.Right>=s.Left+s.Width/2&&toolbar.Rectangle.Bottom<=s.Top)){
            windows.Remove(sample.Window);return;
        }
        var surfaces=sample.Surfaces.Select(s=>s.Rectangle).Where(b=>Valid(b,owner)&&ManualBrowserProbe.InBrowserViewport(sample,b)).ToList();
        bool confirmed=sample.State=="committed_document_urls_observed"&&!sample.Truncated;
        bool partial=sample.State=="partial_document_urls_observed";
        var pages=(confirmed||partial?sample.Pages:[]).Where(p=>ManualBrowserProbe.WebUrl(p.Url)!=null&&Valid(p.Rectangle,owner)&&ManualBrowserProbe.InBrowserViewport(sample,p.Rectangle)).ToList();
        // A URL alone cannot create a display surface. Only chrome-bound browser
        // geometry may seed or replace the continuity cache.
        if(surfaces.Count>0){
            if(!confirmed&&state.Owner==owner){foreach(var surface in surfaces){state.Surfaces.RemoveAll(s=>Overlaps(s,surface));state.Surfaces.Add(surface);}}
            else state.Surfaces=surfaces;
            state.Owner=owner;
        }
        else if(state.Owner.Size==owner.Size){
            var offset=new Size(owner.X-state.Owner.X,owner.Y-state.Owner.Y);
            state.Surfaces=state.Surfaces.Select(b=>new Rectangle(b.Location+offset,b.Size)).ToList();
            state.Pages=state.Pages.Select(p=>new VisibleBrowserPage{Url=p.Url,X=p.X+offset.Width,Y=p.Y+offset.Height,Width=p.Width,Height=p.Height}).ToList();
            state.Owner=owner;
        }
        if(confirmed&&surfaces.Count>0){state.Pages=pages;state.ProofAt.Clear();}
        else if(partial){
            foreach(var page in pages){state.Pages.RemoveAll(p=>Overlaps(p.Rectangle,page.Rectangle));state.Pages.Add(page);}
        }
        // Even a partial probe can positively identify the particular document it read.
        // Unseen surfaces remain protected below; they are never inferred to be allowed.
        state.CurrentPages=pages.Select(p=>ManualViewingRules.Key(p.Url)).ToHashSet();
        foreach(string key in state.CurrentPages)state.ProofAt[key]=at;
        foreach(string key in state.ProofAt.Keys.Where(k=>!state.Pages.Any(p=>ManualViewingRules.Key(p.Url)==k)).ToArray())state.ProofAt.Remove(key);
    }
    static bool Valid(Rectangle box,Rectangle owner)=>box.Width>=160&&box.Height>=100&&owner.Contains(box);
    static bool Overlaps(Rectangle a,Rectangle b){var i=Rectangle.Intersect(a,b);return (long)i.Width*i.Height*100>=(long)Math.Min((long)a.Width*a.Height,(long)b.Width*b.Height)*80;}
    internal List<Target> Select(long now,long window,int pid,Rectangle owner,ManualViewingPlan plan,bool serviceFresh){
        var targets=new List<Target>();
        if(plan==null||!windows.TryGetValue(window,out var state)||state.Pid!=pid||state.Owner!=owner)return targets;
        var scope=serviceFresh?plan.ActiveScope??plan.FailureScope:plan.FailureScope;
        // No current rules means a scheduled unblock or accepted edit takes effect
        // during a reload too. A fresh empty page list is NOT an allow decision.
        if(scope==null||scope.Groups.IsEmpty)return targets;
        foreach(var box in state.Surfaces){
            var page=state.Pages.FirstOrDefault(p=>Overlaps(box,p.Rectangle));
            var denied=page==null?[]:scope.Groups.Where(g=>Plans.Denies(g,page.Url)).ToArray();
            string key=page==null?null:ManualViewingRules.Key(page.Url);
            bool recent=key!=null&&state.ProofAt.TryGetValue(key,out long proof)&&now>=proof&&now-proof<=ManualViewConfirmation.LeaseMs;
            if(denied.Length>0){
                string text=string.Join("\n",denied.Select(g=>g.Name+"："+string.Join("；",g.Details??[])));
                bool held=!recent||!state.CurrentPages.Contains(key);
                var continuation=serviceFresh&&!held?Plans.ContinuationFor(scope,page.Url):null;
                targets.Add(new(box,key,serviceFresh?text:"后台连接暂未恢复，当前规则范围继续保护。",held,continuation));
            }
            // Uncertainty alone is never a deny decision. A previously allowed
            // page, or a new unidentified page, must not become a waiting cover.
        }
        return targets;
    }
}
