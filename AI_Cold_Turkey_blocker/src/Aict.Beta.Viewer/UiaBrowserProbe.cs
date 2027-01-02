using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Aict.Beta;

// Observe the already-rendered browser pane. Do not read chat text, address
// inputs or background tabs. The isolated probe worker bounds hung providers.
internal static class UiaBrowserProbe {
    const int BudgetMs=850,MaxNodes=1200,MaxChildren=128,MaxDepth=48;
    readonly record struct Node(AutomationElement Element,int Depth,bool InShell,bool InDocument);
    internal readonly record struct Tab(Rectangle Bounds,bool Selected);

    internal static BrowserProbeResult ReadForeground(){
        var window=ManualBrowserProbe.GetAncestor(ManualBrowserProbe.GetForegroundWindow(),2);
        ManualBrowserProbe.GetWindowThreadProcessId(window,out uint pid);
        var client=EmbeddedBrowserClient.Identify(ManualBrowserProbe.ProcessImage(pid));
        if(client==null)return new(){State="other_application_foreground",Window=window.ToInt64(),Pid=(int)pid};
        if(!ManualBrowserProbe.IsWindowVisible(window)||ManualBrowserProbe.IsIconic(window)||!ManualBrowserProbe.GetWindowRect(window,out var bounds))return new(){State="client_not_visible",Window=window.ToInt64(),Pid=(int)pid,Client=client};
        var watch=Stopwatch.StartNew();
        var sample=Read(window,(int)pid,bounds.Box,watch,client);
        if(client==EmbeddedBrowserClient.ChatGpt&&sample.ApplicationShells==0&&watch.ElapsedMilliseconds<420){
            sample=ManualBrowserProbe.ReadWindow(window,false);
            sample.Client=client;
        }
        sample.DurationMs=watch.ElapsedMilliseconds;
        if(window!=ManualBrowserProbe.GetAncestor(ManualBrowserProbe.GetForegroundWindow(),2)||
            !ManualBrowserProbe.GetWindowRect(window,out var finalBounds)||finalBounds.Box!=bounds.Box){
            return new(){State="foreground_changed",DurationMs=sample.DurationMs};
        }
        return sample;
    }

    static BrowserProbeResult Read(IntPtr window,int pid,Rectangle owner,Stopwatch watch,string client){
        var result=new BrowserProbeResult{Provider="uia",Client=client,Window=window.ToInt64(),Pid=pid,OwnerX=owner.X,OwnerY=owner.Y,OwnerWidth=owner.Width,OwnerHeight=owner.Height};
        if(client==EmbeddedBrowserClient.OpenCode){
            try{ReadOpenCode(AutomationElement.FromHandle(window),owner,result,watch);}
            catch(Exception ex)when(IsProviderError(ex)){result.DocumentReadErrors++;result.State="committed_document_url_unavailable";}
            return result;
        }
        var handles=client==EmbeddedBrowserClient.Harness?[]:ManualBrowserProbe.RendererWindows(window).Take(4).ToArray();
        var roots=handles.Length==0?new[]{window}:handles;
        result.CandidateWindows=roots.Length;
        var documents=new List<Rectangle>();
        var tabs=new List<Tab>();
        var restoreSplit=Rectangle.Empty;
        int visited=0;
        foreach(var handle in roots){
            try{Scan(AutomationElement.FromHandle(handle),owner,result,documents,tabs,watch,ref visited,ref restoreSplit);}
            catch(Exception ex)when(IsProviderError(ex)){result.DocumentReadErrors++;}
            if(result.ApplicationShells>0||result.Truncated)break;
        }
        ApplyTabs(tabs,result,restoreSplit);
        ManualBrowserProbe.FinishObservation(result,documents);
        if(client==EmbeddedBrowserClient.Harness&&result.ShellComplete&&result.BrowserViewports.Count==0)
            result.State="browser_pane_collapsed";
        return result;
    }

    // Rune renders the remote page as an image. Only use the display button
    // in the same panel as that image, never a draft editor or chat contents.
    static void ReadOpenCode(AutomationElement root,Rectangle owner,BrowserProbeResult result,Stopwatch watch){
        result.Provider="uia-opencode";
        result.State="committed_document_url_unavailable";
        var walker=TreeWalker.RawViewWalker;
        IEnumerable<AutomationElement> Children(AutomationElement parent){
            int count=0;
            for(var child=walker.GetFirstChild(parent);child!=null;child=walker.GetNextSibling(child)){
                if(watch.ElapsedMilliseconds>=BudgetMs||++count>MaxChildren){result.Truncated=true;yield break;}
                if(!child.Current.IsOffscreen)yield return child;
            }
        }
        if(root.Current.FrameworkId!="Rune"||root.Current.ClassName!="RuneWindow")return;
        var panel=root;
        foreach(string id in new[]{"rune-frame","zoom","zoomed","window-column","side-region","side-panel","side-body","pane-side","pane-panel-side"}){
            panel=Children(panel).FirstOrDefault(e=>e.Current.AutomationId==id);
            if(panel==null){
                if(result.ApplicationShells>0&&!result.Truncated){result.ShellComplete=true;result.State="browser_pane_collapsed";}
                return;
            }
            if(id=="window-column")result.ApplicationShells++;
        }
        var children=Children(panel).ToArray();
        if(result.Truncated)return;
        var surface=children.SingleOrDefault(e=>e.Current.AutomationId=="browser-surface"&&e.Current.ControlType==ControlType.Image);
        if(surface==null){result.ShellComplete=true;result.State="browser_pane_collapsed";return;}
        var box=ScreenBounds(surface.Current.BoundingRectangle,owner);
        if(box.Width<160||box.Height<100){result.State="browser_pane_collapsed";return;}
        result.BrowserViewports.Add(Surface(box));
        var address=children.SingleOrDefault(e=>e.Current.AutomationId=="browser-address"&&e.Current.ControlType==ControlType.Button);
        if(address!=null){
            var bar=ScreenBounds(address.Current.BoundingRectangle,owner);
            var parts=Children(address).Where(e=>e.Current.ControlType==ControlType.Text).Select(e=>e.Current.Name).ToArray();
            if(!result.Truncated&&OpenCodePage(bar,box,parts) is {} url){
                result.Pages.Add(new(){Url=url,X=box.X,Y=box.Y,Width=box.Width,Height=box.Height});
                result.DocumentsExamined++;
            }
        }
        ManualBrowserProbe.FinishObservation(result,new[]{box});
    }

    internal static string OpenCodePage(Rectangle bar,Rectangle box,string[] parts){
        if(bar.IsEmpty||bar.Bottom>box.Top||bar.Left<box.Left||bar.Right>box.Right||
           parts.Length<2||parts[0] is not ("http://" or "https://")||string.IsNullOrWhiteSpace(parts[1]))return null;
        var text=string.Concat(parts);
        if(text.Contains('…')||text.Any(char.IsControl))return null;
        return ManualBrowserProbe.WebUrl(text);
    }

    static void Scan(AutomationElement root,Rectangle owner,BrowserProbeResult result,List<Rectangle> documents,List<Tab> tabs,Stopwatch watch,ref int visited,ref Rectangle restoreSplit){
        var queue=new Queue<Node>();
        if(root!=null)queue.Enqueue(new(root,0,false,false));
        var walker=TreeWalker.RawViewWalker;
        bool harness=result.Client==EmbeddedBrowserClient.Harness;
        int headerBottom=owner.Top+(int)(200*Math.Max(96U,ManualBrowserProbe.GetDpiForWindow(new IntPtr(result.Window)))/96);
        while(queue.TryDequeue(out var node)){
            if(watch.ElapsedMilliseconds>=BudgetMs||++visited>MaxNodes){result.Truncated=true;break;}
            bool inShell=node.InShell,inDocument=node.InDocument;
            try{
                var current=node.Element.Current;
                if(current.IsOffscreen)continue;
                var type=current.ControlType;
                var box=ScreenBounds(current.BoundingRectangle,owner);
                if(harness&&inShell&&type==ControlType.Group&&current.ClassName.EndsWith("_viewport",StringComparison.Ordinal)){
                    if(box.Width>=160&&box.Height>=100)ReadHarnessViewport(node.Element,box,owner,result,documents,walker,watch);
                    continue;
                }
                // A subtree wholly below the chat toolbar and on its side of the
                // split cannot contribute either a browser control or viewport.
                if(inShell&&!box.IsEmpty&&result.ChatToolbar is {} toolbar&&
                    box.Top>=toolbar.Rectangle.Bottom&&box.Right<=toolbar.Rectangle.Right)continue;
                if(type==ControlType.Document){
                    result.DocumentsExamined++;
                    string value=ReadValue(node.Element);
                    var shellPrefix=harness?"dsh-app://app/":"app://";
                    if(!inShell&&value?.StartsWith(shellPrefix,StringComparison.OrdinalIgnoreCase)==true&&box.Width>=owner.Width*0.8&&box.Height>=owner.Height*0.8){
                        inShell=true;
                        result.ApplicationShells++;
                    }else if(harness&&inShell){
                        // Only the browser slot in the application shell can establish a guest.
                        continue;
                    }else if(inShell&&box.Width>=160&&box.Height>=100){
                        inDocument=true;
                        documents.Add(box);
                        var url=ManualBrowserProbe.WebUrl(value);
                        if(url!=null){
                            if(result.Pages.Count<8)result.Pages.Add(new(){Url=url,X=box.X,Y=box.Y,Width=box.Width,Height=box.Height});
                            else result.Truncated=true;
                            // A committed top-level document is enough. Its contents
                            // and any iframe controls cannot establish browser chrome.
                            continue;
                        }
                    }else if(ManualBrowserProbe.WebUrl(value)!=null){
                        continue;
                    }
                }
                if(!harness&&inShell&&!inDocument&&!box.IsEmpty&&box.Top<headerBottom){
                    if(type==ControlType.ToolBar&&(current.Name is "聊天工具栏" or "Chat toolbar"))result.ChatToolbar=Surface(box);
                    if(type==ControlType.Button){
                        string name=current.Name;
                        if(name is "恢复分屏视图" or "Restore split view")restoreSplit=box;
                        else ReadHeaderButton(name,box,result);
                    }
                    if(type==ControlType.TabItem&&box.Width>=40&&box.Height>=20){
                        bool selected=node.Element.TryGetCurrentPattern(SelectionItemPattern.Pattern,out var pattern)&&((SelectionItemPattern)pattern).Current.IsSelected;
                        tabs.Add(new(box,selected));
                    }
                }
                if(type==ControlType.Button||type==ControlType.Edit||type==ControlType.Text||type==ControlType.Hyperlink||type==ControlType.Image)continue;
                if(node.Depth>=MaxDepth){result.Truncated=true;continue;}
                int count=0;
                for(var child=walker.GetFirstChild(node.Element);child!=null;child=walker.GetNextSibling(child)){
                    if(watch.ElapsedMilliseconds>=BudgetMs||count++>=MaxChildren||queue.Count>=MaxNodes){result.Truncated=true;break;}
                    queue.Enqueue(new(child,node.Depth+1,inShell,inDocument));
                }
            }catch(Exception ex)when(IsProviderError(ex)){result.DocumentReadErrors++;}
        }
    }

    static void ReadHarnessViewport(AutomationElement viewport,Rectangle box,Rectangle owner,BrowserProbeResult result,
        List<Rectangle> documents,TreeWalker walker,Stopwatch watch){
        // Harness mounts its visible Electron guest immediately inside the sidebar
        // browser viewport. The address editor contains a draft, so read the
        // committed root document's URL instead.
        for(var guest=walker.GetFirstChild(viewport);guest!=null;guest=walker.GetNextSibling(guest)){
            if(watch.ElapsedMilliseconds>=BudgetMs||result.BrowserViewports.Count>=8){result.Truncated=true;return;}
            var info=guest.Current;
            if(info.IsOffscreen||info.ControlType!=ControlType.Group||!info.ClassName.EndsWith("_webview",StringComparison.Ordinal)
                ||ScreenBounds(info.BoundingRectangle,owner)!=box)continue;
            result.BrowserViewports.Add(Surface(box));
            documents.Add(box);
            var document=walker.GetFirstChild(guest);
            for(int depth=0;document!=null&&depth<4;depth++,document=walker.GetFirstChild(document)){
                if(watch.ElapsedMilliseconds>=BudgetMs){result.Truncated=true;return;}
                var current=document.Current;
                if(current.IsOffscreen||current.ControlType!=ControlType.Document)break;
                if(current.AutomationId!="RootWebArea")continue;
                if(ScreenBounds(current.BoundingRectangle,owner)==box&&ManualBrowserProbe.WebUrl(ReadValue(document)) is {} url)
                    result.Pages.Add(new(){Url=url,X=box.X,Y=box.Y,Width=box.Width,Height=box.Height});
                break;
            }
            return;
        }
    }

    static bool IsProviderError(Exception ex)=>ex is ElementNotAvailableException or COMException or InvalidOperationException or ArgumentException;
    static string ReadValue(AutomationElement element)=>element.TryGetCurrentPattern(ValuePattern.Pattern,out var pattern)?((ValuePattern)pattern).Current.Value:null;

    internal static Rectangle ScreenBounds(System.Windows.Rect rect,Rectangle owner){
        if(rect.IsEmpty||!double.IsFinite(rect.X)||!double.IsFinite(rect.Y)||!double.IsFinite(rect.Right)||!double.IsFinite(rect.Bottom))return Rectangle.Empty;
        // A Chromium document can extend one or two physical pixels over a
        // maximized window edge. Reject meaningful overflow or origin ghosts.
        var tolerance=Rectangle.Inflate(owner,3,3);
        if(rect.Left<tolerance.Left||rect.Top<tolerance.Top||rect.Right>tolerance.Right||rect.Bottom>tolerance.Bottom)return Rectangle.Empty;
        return Rectangle.Intersect(owner,Rectangle.FromLTRB((int)Math.Floor(rect.Left),(int)Math.Floor(rect.Top),(int)Math.Ceiling(rect.Right),(int)Math.Ceiling(rect.Bottom)));
    }

    static BrowserSurface Surface(Rectangle box)=>new(){X=box.X,Y=box.Y,Width=box.Width,Height=box.Height};
    static void ReadHeaderButton(string name,Rectangle box,BrowserProbeResult result){
        if(name is "隐藏标签页" or "Hide tabs"){
            result.BrowserHideControlPresent=true;
            result.BrowserTabsPresent=true;
            result.BrowserTabsBottom=Math.Max(result.BrowserTabsBottom,box.Bottom);
        }else if(name is "显示标签页" or "Show tabs" or "新建标签页" or "新标签页" or "New tab" or "New Tab" or "Create new tab"){
            result.BrowserLauncher=Surface(box);
            result.ExplicitCollapsedControl=name is "显示标签页" or "Show tabs" or "新建标签页";
        }
    }

    internal static void ApplyTabs(List<Tab> tabs,BrowserProbeResult result,Rectangle restoreSplit){
        var header=restoreSplit.IsEmpty ? result.ChatToolbar?.Rectangle ?? Rectangle.Empty : restoreSplit;
        if(header.IsEmpty)return;
        var row=tabs.Where(t=>t.Bounds.Top<header.Bottom&&t.Bounds.Bottom>header.Top)
            .DistinctBy(t=>t.Bounds).OrderBy(t=>t.Bounds.Left).ToArray();
        var leftEdge=Rectangle.Empty;
        int browserTabsLeft=header.Right-32;
        if(!restoreSplit.IsEmpty){
            // Full browser view replaces the chat toolbar with a chat tab and
            // the restore control. The webpage begins under the whole row.
            var chatTab=row.LastOrDefault(t=>t.Bounds.Right>=header.Left-32&&t.Bounds.Right<=header.Left+4);
            if(chatTab.Bounds.IsEmpty||chatTab.Selected)return;
            leftEdge=chatTab.Bounds;
            browserTabsLeft=header.Right;
        }
        var candidates=row.Where(t=>t.Bounds.Left>=browserTabsLeft).ToArray();
        if(!restoreSplit.IsEmpty&&!candidates.Any(t=>t.Selected))return;
        foreach(var tab in candidates){
            if(tab.Selected)result.SelectedTabIndex=result.BrowserTabCount;
            result.BrowserTabCount++;
            result.BrowserTabsPresent=true;
            result.BrowserTabsBottom=Math.Max(result.BrowserTabsBottom,tab.Bounds.Bottom);
            leftEdge=leftEdge.IsEmpty?tab.Bounds:Rectangle.Union(leftEdge,tab.Bounds);
        }
        if(candidates.Length>0)result.BrowserTabStrip=Surface(leftEdge);
    }
}
