using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Accessibility;

// Read-only, isolated accessibility probe. Never uses accDoDefaultAction, accSelect,
// input synthesis, browser debugging, native-host credentials or application files.
internal sealed class VisibleBrowserPage {
    public string Url {get;set;}
    public int X {get;set;} public int Y {get;set;}
    public int Width {get;set;} public int Height {get;set;}
    public Rectangle Rectangle {get{return new Rectangle(X,Y,Width,Height);}}
}
internal sealed class BrowserSurface {
    public int X {get;set;} public int Y {get;set;}
    public int Width {get;set;} public int Height {get;set;}
    public Rectangle Rectangle {get{return new Rectangle(X,Y,Width,Height);}}
}
internal sealed class BrowserProbeResult {
    public string State {get;set;}
    public string Provider {get;set;}
    public string Client {get;set;}
    public long Window {get;set;}
    public int Pid {get;set;}
    public long DurationMs {get;set;}
    public int OwnerX {get;set;} public int OwnerY {get;set;}
    public int OwnerWidth {get;set;} public int OwnerHeight {get;set;}
    public int DocumentsExamined {get;set;}
    public int EmptyDocumentValues {get;set;} public int NonWebDocumentValues {get;set;}
    public int HiddenDocuments {get;set;} public int RejectedBounds {get;set;}
    public int DocumentReadErrors {get;set;} public int CandidateWindows {get;set;}
    public bool Truncated {get;set;}
    public bool ShellComplete {get;set;}
    public bool BrowserTabsPresent {get;set;}
    public int BrowserTabsBottom {get;set;}
    public int ApplicationShells {get;set;}
    public BrowserSurface ChatToolbar {get;set;}
    public BrowserSurface BrowserLauncher {get;set;}
    public bool BrowserHideControlPresent {get;set;}
    public int BrowserTabCount {get;set;}
    public int SelectedTabIndex {get;set;}
    public BrowserSurface BrowserTabStrip {get;set;}
    public bool ExplicitCollapsedControl {get;set;}
    public int DiscardedDocuments {get;set;}
    public long LayoutDurationMs {get;set;}
    public bool LayoutTimedOut {get;set;}
    public List<BrowserSurface> Surfaces {get;set;}
    public List<BrowserSurface> BrowserViewports {get;set;}
    public List<VisibleBrowserPage> Pages {get;set;}
    public BrowserProbeResult(){Pages=new List<VisibleBrowserPage>();Surfaces=new List<BrowserSurface>();BrowserViewports=new List<BrowserSurface>();SelectedTabIndex=-1;}
}
internal static class ManualBrowserProbe {
    [StructLayout(LayoutKind.Sequential)] internal struct Rect {public int Left,Top,Right,Bottom;public Rectangle Box {get{return Rectangle.FromLTRB(Left,Top,Right,Bottom);}}}
    internal delegate bool EnumProc(IntPtr window,IntPtr state);
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr window,uint flags);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr window,out Rect rect);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] internal static extern bool EnumChildWindows(IntPtr parent,EnumProc callback,IntPtr state);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr window,out uint pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window,StringBuilder name,int capacity);
    [DllImport("kernel32.dll",SetLastError=true)] static extern IntPtr OpenProcess(uint access,bool inherit,uint pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,EntryPoint="QueryFullProcessImageNameW")] static extern bool QueryImage(IntPtr process,uint flags,StringBuilder name,ref uint length);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("oleacc.dll")] static extern int AccessibleObjectFromWindow(IntPtr window,uint id,ref Guid iid,[MarshalAs(UnmanagedType.Interface)] out IAccessible accessible);
    [DllImport("oleacc.dll")] static extern int AccessibleChildren(IAccessible parent,int start,int count,[Out,MarshalAs(UnmanagedType.LPArray,SizeParamIndex=2)] object[] children,out int obtained);
    internal static string ProcessImage(uint pid){IntPtr p=OpenProcess(0x1000,false,pid);if(p==IntPtr.Zero)return null;try{uint length=32768;var name=new StringBuilder((int)length);return QueryImage(p,0,name,ref length)?name.ToString():null;}finally{CloseHandle(p);}}
    internal static bool KnownClient(string path){
        if(String.IsNullOrEmpty(path)||!Path.GetFileName(path).Equals("ChatGPT.exe",StringComparison.OrdinalIgnoreCase))return false;
        string parent=Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"WindowsApps"))+Path.DirectorySeparatorChar;
        return path.StartsWith(parent+"OpenAI.Codex_",StringComparison.OrdinalIgnoreCase)||path.StartsWith(parent+"OpenAI.ChatGPT_",StringComparison.OrdinalIgnoreCase);
    }
    internal static string WebUrl(string value){Uri u;if(String.IsNullOrWhiteSpace(value)||value.Length>8192||!Uri.TryCreate(value,UriKind.Absolute,out u)||!(u.Scheme=="https"||u.Scheme=="http")||u.UserInfo.Length!=0)return null;return u.AbsoluteUri;}
    internal static bool Target(string url,string domain){Uri u;if(WebUrl(url)==null||!Uri.TryCreate(url,UriKind.Absolute,out u))return false;return u.IdnHost.Equals(domain,StringComparison.OrdinalIgnoreCase)||u.IdnHost.EndsWith("."+domain,StringComparison.OrdinalIgnoreCase);}
    internal static string Domain(string input){Uri u;string s=input.Trim();if(!Uri.TryCreate("https://"+s,UriKind.Absolute,out u)||u.UserInfo.Length!=0||(u.HostNameType!=UriHostNameType.Dns&&u.Host!="127.0.0.1")||u.AbsolutePath!="/"||u.Query.Length!=0||u.Fragment.Length!=0||!u.IsDefaultPort||s.IndexOfAny(new[]{'/','\\',':','@','?'})>=0)throw new ArgumentException("请只填写域名，例如 bilibili.com。");return u.IdnHost.ToLowerInvariant();}
    internal static bool CollapsedLayout(BrowserProbeResult r){
        if(r.ApplicationShells==0||r.LayoutTimedOut&&!r.ExplicitCollapsedControl||r.ChatToolbar==null||r.BrowserLauncher==null||r.BrowserHideControlPresent||r.BrowserTabCount>0)return false;
        var toolbar=r.ChatToolbar.Rectangle;var button=r.BrowserLauncher.Rectangle;
        int overlap=Math.Min(toolbar.Bottom,button.Bottom)-Math.Max(toolbar.Top,button.Top),gap=button.Left-toolbar.Right;
        // In the collapsed layout the launcher sits immediately after the expanded
        // chat toolbar. An open browser's tab-strip button is separated from it.
        return toolbar.Width>=300&&button.Width>0&&button.Height>0&&gap>=-2&&gap<=Math.Max(80,button.Width*2)&&overlap>=Math.Min(toolbar.Height,button.Height)/2;
    }
    internal static bool BrowserShellOpen(BrowserProbeResult r){return r.ApplicationShells>0&&!CollapsedLayout(r)&&(r.BrowserViewports.Count>0||r.BrowserHideControlPresent||r.BrowserTabCount>0&&r.BrowserTabStrip!=null);}
    internal static bool InBrowserViewport(BrowserProbeResult r,Rectangle box){
        if(!BrowserShellOpen(r)||box.Width<160||box.Height<100)return false;
        var owner=new Rectangle(r.OwnerX,r.OwnerY,r.OwnerWidth,r.OwnerHeight);
        if(!owner.Contains(box)||box.Top<r.BrowserTabsBottom)return false;
        if(r.BrowserViewports.Count>0)return r.BrowserViewports.Any(view=>view.Rectangle==box);
        // Bind document geometry to the actual tab strip, or the boundary between
        // the chat toolbar and the browser pane. Window-contained is not enough:
        // background AI renderers report plausible rectangles at the window origin.
        int left;
        if(r.BrowserTabStrip!=null)left=r.BrowserTabStrip.X;
        else if(r.ChatToolbar!=null&&r.ChatToolbar.Rectangle.Right<owner.Right-160)left=r.ChatToolbar.Rectangle.Right;
        else return false;
        return box.Left>=left-32;
    }
    internal static void ValidateDocuments(BrowserProbeResult r,IEnumerable<Rectangle> documents){
        var accepted=r.Pages.Where(p=>InBrowserViewport(r,p.Rectangle)).GroupBy(p=>p.Url+"|"+p.Rectangle.ToString()).Select(g=>g.First()).ToList();
        r.DiscardedDocuments=r.Pages.Count-accepted.Count;r.Pages=accepted;r.Surfaces.Clear();
        foreach(var box in documents.Where(b=>InBrowserViewport(r,b))){
            var existing=r.Surfaces.FirstOrDefault(s=>{var i=Rectangle.Intersect(s.Rectangle,box);return (long)i.Width*i.Height*100>=(long)Math.Min((long)s.Width*s.Height,(long)box.Width*box.Height)*95;});
            if(existing==null){if(r.Surfaces.Count<8)r.Surfaces.Add(new BrowserSurface{X=box.X,Y=box.Y,Width=box.Width,Height=box.Height});}
            else{var union=Rectangle.Union(existing.Rectangle,box);existing.X=union.X;existing.Y=union.Y;existing.Width=union.Width;existing.Height=union.Height;}
        }
    }
    internal static BrowserProbeResult ReadForeground(){
        var r=new BrowserProbeResult();IntPtr window=GetAncestor(GetForegroundWindow(),2);uint pid;GetWindowThreadProcessId(window,out pid);r.Pid=(int)pid;r.Window=window.ToInt64();
        if(!KnownClient(ProcessImage(pid))){r.State="other_application_foreground";return r;}
        return ReadWindow(window,false);
    }
    internal static IReadOnlyList<IntPtr> RendererWindows(IntPtr owner,bool fixture=false){
        var windows=new List<IntPtr>();
        EnumProc callback=(w,s)=>{var name=new StringBuilder(160);GetClassName(w,name,name.Capacity);if(IsWindowVisible(w)&&(name.ToString()=="Chrome_RenderWidgetHostHWND"||fixture))windows.Add(w);return windows.Count<127;};
        EnumChildWindows(owner,callback,IntPtr.Zero);GC.KeepAlive(callback);return windows;
    }
    internal static BrowserProbeResult ReadWindow(IntPtr window,bool fixture,bool rootOnly=false){
        var watch=Stopwatch.StartNew();var r=new BrowserProbeResult{Window=window.ToInt64(),Provider="msaa"};uint pid;GetWindowThreadProcessId(window,out pid);r.Pid=(int)pid;
        if(!fixture&&!KnownClient(ProcessImage(pid))){r.State="unrecognized_client";return r;}
        Rect rect;if(!IsWindowVisible(window)||IsIconic(window)||!GetWindowRect(window,out rect)){r.State="client_not_visible";return r;}
        r.OwnerX=rect.Left;r.OwnerY=rect.Top;r.OwnerWidth=rect.Right-rect.Left;r.OwnerHeight=rect.Bottom-rect.Top;
        // The owner tree includes embedded documents and the browser tab controls.
        // Read it first, instead of exhausting the same application shell twice.
        var windows=new List<IntPtr>{window};
        if(!rootOnly)windows.AddRange(RendererWindows(window,fixture));r.CandidateWindows=windows.Distinct().Count();
        int visited=0;
        var documents=new List<Rectangle>();
        foreach(IntPtr w in windows.Distinct()){
            IAccessible root=null;var iid=new Guid("618736e0-3c3d-11cf-810c-00aa00389b71");
            try{
                if(AccessibleObjectFromWindow(w,0xfffffffc,ref iid,out root)<0||root==null)continue;
                if(w==window){
                    // Inspect shallow shell controls before entering a long chat.
                    // The ordinary document walk still shares the overall deadline.
                    WalkLayout(root,rect.Box,r,watch,documents);r.LayoutDurationMs=watch.ElapsedMilliseconds;
                    if(CollapsedLayout(r)){r.State="browser_pane_collapsed";r.Surfaces.Clear();r.DurationMs=watch.ElapsedMilliseconds;return r;}
                }
                Walk(root,rect.Box,r,ref visited,watch,documents);
            }catch(COMException){r.DocumentReadErrors++;}catch(InvalidCastException){r.DocumentReadErrors++;}finally{if(root!=null&&Marshal.IsComObject(root))Marshal.ReleaseComObject(root);}
            if(visited>=1200||watch.ElapsedMilliseconds>1150){r.Truncated=true;break;}
            if(w==window&&r.ApplicationShells>0&&!r.Truncated&&r.DocumentReadErrors==0)break;
        }
        FinishObservation(r,documents);
        r.DurationMs=watch.ElapsedMilliseconds;return r;
    }
    internal static void FinishObservation(BrowserProbeResult r,IEnumerable<Rectangle> documents){
        if(CollapsedLayout(r)){r.DiscardedDocuments=r.Pages.Count;r.Pages.Clear();r.Surfaces.Clear();r.State="browser_pane_collapsed";return;}
        ValidateDocuments(r,documents);
        // Do not guess which nested or stale document is the visible browser pane.
        bool overlap=r.Pages.Any(a=>r.Pages.Any(b=>!Object.ReferenceEquals(a,b)&&a.Rectangle.IntersectsWith(b.Rectangle)));
        r.ShellComplete=r.ShellComplete||r.ApplicationShells>0&&!r.Truncated&&r.DocumentReadErrors==0;
        // Surface geometry remains available while a tab is reloading about:blank.
        // A tab control alone never supplies a URL and is never charged as usage.
        r.State=overlap?"ambiguous_browser_rectangles":r.Pages.Count>0?(r.Truncated||r.DocumentReadErrors>0?"partial_document_urls_observed":"committed_document_urls_observed"):r.Truncated?"probe_budget_exceeded":"committed_document_url_unavailable";
    }
    sealed class Node {internal IAccessible Accessible;internal object Child;internal int Depth;internal bool Shell,Owned;}
    static void Release(Node node){if(node.Owned&&Marshal.IsComObject(node.Accessible))Marshal.ReleaseComObject(node.Accessible);}
    static void WalkLayout(IAccessible root,Rectangle owner,BrowserProbeResult r,Stopwatch watch,List<Rectangle> documents){
        var stack=new Stack<Node>();stack.Push(new Node{Accessible=root,Child=0});int visited=0;
        try{while(stack.Count>0){
            if(watch.ElapsedMilliseconds>650||visited>=500){r.LayoutTimedOut=true;break;}
            var node=stack.Pop();var children=new Queue<Node>();
            try{if(node.Depth<=20)Visit(node.Accessible,node.Child,node.Depth,owner,r,ref visited,watch,documents,node.Shell,children,true);}
            finally{Release(node);var ordered=children.ToArray();for(int i=ordered.Length-1;i>=0;i--)stack.Push(ordered[i]);}
            if(r.ExplicitCollapsedControl&&CollapsedLayout(r))break;
        }}finally{while(stack.Count>0)Release(stack.Pop());}
    }
    static void Walk(IAccessible root,Rectangle owner,BrowserProbeResult r,ref int visited,Stopwatch watch,List<Rectangle> documents){
        var queue=new Queue<Node>();queue.Enqueue(new Node{Accessible=root,Child=0});
        try{while(queue.Count>0){
            // Known ChatGPT shell tab controls are within this structural frontier.
            // A long chat below it must not prevent detecting a closed browser pane.
            // This is a shell-control observation, not proof that every document was read.
            if(queue.Peek().Depth>24&&r.ApplicationShells>0&&!r.Truncated&&r.DocumentReadErrors==0)r.ShellComplete=true;
            if(visited>=1200||watch.ElapsedMilliseconds>1100){r.Truncated=true;break;}
            var node=queue.Dequeue();try{Visit(node.Accessible,node.Child,node.Depth,owner,r,ref visited,watch,documents,node.Shell,queue);}finally{Release(node);}
        }}
        finally{while(queue.Count>0)Release(queue.Dequeue());}
    }
    static void Visit(IAccessible a,object child,int depth,Rectangle owner,BrowserProbeResult r,ref int visited,Stopwatch watch,List<Rectangle> documents,bool shell,Queue<Node> queue,bool layout=false){
        if(++visited>1200||depth>32||watch.ElapsedMilliseconds>1100){r.Truncated=true;return;}
        int role;try{role=Convert.ToInt32(a.get_accRole(child));}catch{r.DocumentReadErrors++;return;}
        if(layout&&shell&&role!=22){
            // Header-only pass: never traverse messages or the web page body to
            // determine whether the browser panel is expanded or collapsed.
            try{
                int x,y,width,height;a.accLocation(out x,out y,out width,out height,child);
                uint dpi=GetDpiForWindow(new IntPtr(r.Window));int headerBottom=r.ChatToolbar!=null?r.ChatToolbar.Rectangle.Bottom:owner.Top+(int)(200*Math.Max(96U,dpi)/96);
                if(width>0&&height>0&&(y>=headerBottom||x+width<=owner.Left+owner.Width/4))return;
            }catch(COMException){r.DocumentReadErrors++;return;}
        }
        if(layout&&shell&&role==22){
            try{string name=a.get_accName(child);if(name=="聊天工具栏"||name=="Chat toolbar"){
                if((Convert.ToInt32(a.get_accState(child))&0x18000)!=0)return;
                int x,y,width,height;a.accLocation(out x,out y,out width,out height,child);
                if(width>0&&height>0&&owner.Contains(new Rectangle(x,y,width,height)))r.ChatToolbar=new BrowserSurface{X=x,Y=y,Width=width,Height=height};
            }}catch(COMException){r.DocumentReadErrors++;}
        }
        if(layout&&shell&&role==37){
            try{int state=Convert.ToInt32(a.get_accState(child));int x,y,width,height;a.accLocation(out x,out y,out width,out height,child);if((state&0x18000)==0&&width>=100&&height>=20&&owner.Contains(new Rectangle(x,y,width,height))){
                if((state&2)!=0)r.SelectedTabIndex=r.BrowserTabCount;
                r.BrowserTabCount++;var box=new Rectangle(x,y,width,height);if(r.BrowserTabStrip!=null)box=Rectangle.Union(box,r.BrowserTabStrip.Rectangle);r.BrowserTabStrip=new BrowserSurface{X=box.X,Y=box.Y,Width=box.Width,Height=box.Height};r.BrowserTabsBottom=r.BrowserTabsPresent?Math.Max(r.BrowserTabsBottom,y+height):y+height;r.BrowserTabsPresent=true;
            }}catch(COMException){r.DocumentReadErrors++;}
        }
        if(layout&&shell&&role==43){
            try{string name=a.get_accName(child);bool show=name=="显示标签页"||name=="Show tabs";bool collapsed=show||name=="新建标签页";bool newTab=show||name=="新标签页"||name=="新建标签页"||name=="New tab"||name=="New Tab"||name=="Create new tab";bool hide=name=="隐藏标签页"||name=="Hide tabs";if(newTab||hide){
                int state=Convert.ToInt32(a.get_accState(child));int x,y,width,height;a.accLocation(out x,out y,out width,out height,child);
                if((state&0x18000)==0&&width>0&&height>0&&owner.Contains(new Rectangle(x,y,width,height))){
                    if(newTab)r.BrowserLauncher=new BrowserSurface{X=x,Y=y,Width=width,Height=height};
                    if(show||name=="新建标签页")r.ExplicitCollapsedControl=true;
                    if(hide)r.BrowserHideControlPresent=true;
                    if(hide||!collapsed){r.BrowserTabsBottom=r.BrowserTabsPresent?Math.Max(r.BrowserTabsBottom,y+height):y+height;r.BrowserTabsPresent=true;}
                }
            }}catch(COMException){r.DocumentReadErrors++;}
            return;
        }
        if(role==15){
            r.DocumentsExamined++;
            try{int state=Convert.ToInt32(a.get_accState(child));if((state&0x18000)!=0){r.HiddenDocuments++;return;}
                // The document's committed URL is used. Address-field text is never trusted.
                string value=a.get_accValue(child),url=WebUrl(value);
                bool application=!String.IsNullOrEmpty(value)&&value.StartsWith("app://",StringComparison.OrdinalIgnoreCase);
                if(application){shell=true;r.ApplicationShells++;}
                // Layout discovery must never ingest or descend into background
                // web documents, even when their provider reports State=visible.
                if(layout&&!application)return;
                if(!application){int dx,dy,dw,dh;a.accLocation(out dx,out dy,out dw,out dh,child);var doc=new Rectangle(dx,dy,dw,dh);if(dw>=160&&dh>=100&&owner.Contains(doc))documents.Add(doc);}
                if(url==null){if(String.IsNullOrEmpty(value))r.EmptyDocumentValues++;else r.NonWebDocumentValues++;}
                else{
                    int x,y,width,height;a.accLocation(out x,out y,out width,out height,child);var box=new Rectangle(x,y,width,height);var clipped=Rectangle.Intersect(box,owner);
                    if(width<160||height<100||clipped.Width!=width||clipped.Height!=height||r.Pages.Count>=8){r.RejectedBounds++;return;}
                    r.Pages.Add(new VisibleBrowserPage{Url=url,X=x,Y=y,Width=width,Height=height});return;
                }
            }catch(COMException){r.DocumentReadErrors++;}catch(ArgumentException){r.DocumentReadErrors++;}
            // Electron's application shell can itself be a document (empty or app://).
            // Continue through structural containers to find an embedded web document.
        }
        if(role!=9&&role!=10&&role!=14&&role!=15&&role!=16&&role!=18&&role!=20&&role!=22&&role!=24&&role!=27&&role!=28&&role!=33&&role!=35&&role!=37&&role!=38&&role!=60)return;
        if(!Object.Equals(child,0))return;
        int total,count;try{total=a.accChildCount;count=Math.Min(total,128);}catch{r.DocumentReadErrors++;return;}if(count<=0)return;
        var nodes=new object[count];int got;if(AccessibleChildren(a,0,count,nodes,out got)<0){r.DocumentReadErrors++;return;}
        if(total>128)r.Truncated=true;
        for(int i=0;i<got;i++){
            var item=nodes[i] as IAccessible;
            if(item!=null)queue.Enqueue(new Node{Accessible=item,Child=0,Depth=depth+1,Shell=shell,Owned=true});
            else if(nodes[i] is int)Visit(a,nodes[i],depth+1,owner,r,ref visited,watch,documents,shell,queue,layout);
        }
    }
}
