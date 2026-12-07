using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Aict.Beta;
using Aict.Core;

internal static class RefreshSelfTest {
    internal static Form CreateFixture()=>new ReloadFixture();
    static void Check(bool value,string name){if(!value)throw new InvalidOperationException(name);}
    internal static void Run(List<string> cases,ManualViewingPlan plan){
        var owner=new Rectangle(0,0,1200,800);var box=new Rectangle(600,150,580,630);
        BrowserProbeResult Sample(string url,string state="committed_document_urls_observed")=>new(){State=state,Window=42,Pid=1,OwnerWidth=1200,OwnerHeight=800,ShellComplete=true,ApplicationShells=1,BrowserHideControlPresent=true,BrowserTabsPresent=true,BrowserTabsBottom=100,ChatToolbar=new(){X=0,Y=40,Width=590,Height=60},Surfaces=[new(){X=box.X,Y=box.Y,Width=box.Width,Height=box.Height}],Pages=url==null?[]:[new(){Url=url,X=box.X,Y=box.Y,Width=box.Width,Height=box.Height}]};
        var c=new ManualViewContinuity();var blocked=Sample("https://example.invalid/watch");c.Observe(blocked,0);
        List<ManualViewContinuity.Target> Read(long now,ManualViewingPlan p=null,bool fresh=true)=>c.Select(now,42,1,owner,p??plan,fresh);
        Check(Read(0).Count==1,"initial block");cases.Add("refresh_initial_confirmed_deny");
        // The backend's confirmed-URL proof expires; its empty page list must not allow.
        var emptyPlan=plan with{Pages=[]};
        foreach(string fault in new[]{"committed_document_url_unavailable","probe_timeout","probe_failed","probe_budget_exceeded","ambiguous_browser_rectangles"}){
            c.Observe(Sample(null,fault),3000);Check(Read(360000,emptyPlan).Count==1&&Read(360000,emptyPlan)[0].Held,"refresh continuity "+fault);
        }
        cases.Add("six_minute_unknown_and_five_failure_kinds_do_not_unmask");
        Check(c.Select(360000,43,1,owner,plan,true).Count==0&&c.Select(360000,42,2,owner,plan,true).Count==0,"foreign window/process");cases.Add("refresh_window_and_process_identity_scope");
        Check(Read(360001,emptyPlan).Count==1,"alt tab return");cases.Add("refresh_return_to_client_keeps_deny");
        c.Observe(Sample("https://example.invalid/lesson"),360100);Check(Read(360100,emptyPlan).Count==0,"allowed tab immediate");cases.Add("allowed_tab_releases_without_waiting_for_page_plan");
        c.Observe(Sample("https://example.invalid/watch"),360200);Check(Read(360200,emptyPlan).Count==1,"blocked tab immediate");cases.Add("blocked_tab_uses_active_rules_without_roundtrip_flash");
        var expired=plan with{ActiveScope=new([],true),Pages=[]};Check(Read(400000,expired).Count==0,"schedule end during reload");cases.Add("scheduled_unblock_during_unknown_url");
        Check(Read(400000,expired,false).Count==1,"lost service must retain configured scope");cases.Add("service_loss_uses_failure_scope");
        c.Observe(Sample("https://example.invalid/lesson"),400100);c.Observe(Sample(null,"committed_document_url_unavailable"),400200);
        Check(Read(400300).Count==0&&Read(760000).Count==0,"allowed page became a waiting cover after proof expired");cases.Add("allowed_page_stays_unmasked_after_long_observation_gap");
        var partial=Sample("https://example.invalid/lesson","partial_document_urls_observed");partial.Truncated=true;c.Observe(partial,404000);Check(Read(404100).Count==0,"positively observed exception in partial scan");cases.Add("partial_scan_keeps_positive_allowed_document");
        c.Observe(blocked,405000);var second=new Rectangle(900,150,280,630);blocked.Surfaces[0].Width=280;blocked.Pages[0].Width=280;blocked.Surfaces.Add(new(){X=second.X,Y=second.Y,Width=second.Width,Height=second.Height});blocked.Pages.Add(new(){Url="https://example.invalid/watch2",X=second.X,Y=second.Y,Width=second.Width,Height=second.Height});c.Observe(blocked,406000);
        partial.Surfaces[0].Width=280;partial.Pages[0].Width=280;c.Observe(partial,410000);Check(Read(410001).Count==1&&Read(410001)[0].Bounds==second,"partial scan lost a second protected pane");cases.Add("partial_scan_does_not_drop_unseen_second_pane");
        var incompleteClose=Sample(null,"committed_document_url_unavailable");incompleteClose.BrowserTabsPresent=false;incompleteClose.BrowserHideControlPresent=false;incompleteClose.ShellComplete=false;incompleteClose.Surfaces.Clear();c.Observe(incompleteClose,411000);Check(Read(420000).Count==1,"incomplete shell must preserve only the confirmed denied page");cases.Add("missing_tabs_in_incomplete_scan_cannot_release");
        incompleteClose.ShellComplete=true;incompleteClose.ChatToolbar=new(){X=0,Y=40,Width=1200,Height=60};c.Observe(incompleteClose,421000);Check(Read(421001).Count==0,"closed pane masks chat");cases.Add("closed_browser_and_expanded_chat_clear_old_masks");
        var unknown=new ManualViewContinuity();unknown.Observe(Sample(null,"committed_document_url_unavailable"),0);Check(unknown.Select(1,42,1,owner,plan,true).Count==0,"unidentified page became a deny without a matching URL");cases.Add("unidentified_browser_surface_does_not_invent_denial");
        Check(unknown.Select(1,42,1,new Rectangle(0,0,1100,800),plan,true).Count==0,"stale geometry must not cover chat");cases.Add("unverified_resized_owner_does_not_reuse_stale_rectangle");
        var collapse=Sample(null,"probe_budget_exceeded");collapse.ShellComplete=false;collapse.Truncated=true;collapse.ApplicationShells=1;collapse.BrowserTabsPresent=false;collapse.BrowserHideControlPresent=false;collapse.Surfaces.Clear();collapse.ChatToolbar=new(){X=0,Y=40,Width=1100,Height=60};collapse.BrowserLauncher=new(){X=1110,Y=50,Width=40,Height=40};
        c.Observe(blocked,430000);collapse.LayoutTimedOut=true;c.Observe(collapse,431000);Check(Read(431100).Count==2,"header timeout cannot prove collapse");cases.Add("header_timeout_does_not_remove_refresh_protection");
        collapse.LayoutTimedOut=false;collapse.BrowserHideControlPresent=true;c.Observe(collapse,432000);Check(Read(432100).Count==2,"visible hide control contradicts collapse");cases.Add("visible_browser_hide_control_prevents_false_collapse");
        collapse.BrowserHideControlPresent=false;collapse.BrowserTabCount=1;c.Observe(collapse,433000);Check(Read(433100).Count==2,"visible tab contradicts collapse");cases.Add("visible_browser_tab_prevents_false_collapse");
        collapse.BrowserTabCount=0;collapse.BrowserLauncher.X=500;c.Observe(collapse,434000);Check(Read(434100).Count==2,"nonadjacent toolbar cannot prove collapse");cases.Add("launcher_requires_expanded_chat_toolbar_geometry");
        collapse.BrowserLauncher.X=1110;c.Observe(collapse,435000);Check(Read(435100).Count==0,"positive collapse cannot depend on reading chat body");cases.Add("positive_collapsed_header_releases_despite_incomplete_body");
        c.Observe(blocked,436000);Check(Read(436100).Count==2,"reopening browser must reacquire protection");cases.Add("reopening_after_collapse_reacquires_mask");
        var ghost=Sample("https://example.invalid/watch");ghost.ApplicationShells=0;ghost.BrowserHideControlPresent=false;ghost.BrowserTabsPresent=false;ghost.ChatToolbar=null;ghost.Surfaces.Clear();ghost.Pages[0].X=0;ghost.Pages[0].Y=0;ghost.Pages[0].Width=1200;ghost.Pages[0].Height=700;
        var clean=new ManualViewContinuity();clean.Observe(ghost,0);Check(clean.Select(1,42,1,owner,plan,true).Count==0,"URL-only background document seeded a mask");cases.Add("background_url_without_browser_chrome_cannot_seed_mask");
        ghost.Surfaces.Add(new(){X=0,Y=0,Width=1200,Height=700});clean.Observe(ghost,100);Check(clean.Select(101,42,1,owner,plan,true).Count==0,"unanchored document geometry seeded a mask");cases.Add("unanchored_background_surface_cannot_seed_mask");
        ghost.ApplicationShells=1;ghost.BrowserHideControlPresent=true;ghost.BrowserTabsPresent=true;ghost.BrowserTabsBottom=100;ghost.ChatToolbar=new(){X=0,Y=40,Width=590,Height=60};ManualBrowserProbe.ValidateDocuments(ghost,ghost.Surfaces.Select(s=>s.Rectangle).ToArray());Check(ghost.Pages.Count==0&&ghost.Surfaces.Count==0,"window-origin ghost passed viewport validation");cases.Add("open_browser_still_rejects_window_origin_background_documents");
        var visible=Sample("https://example.invalid/watch");visible.Pages.Add(new(){Url="https://example.invalid/ai",X=0,Y=0,Width=1200,Height=700});ManualBrowserProbe.ValidateDocuments(visible,visible.Surfaces.Select(s=>s.Rectangle).Concat([new Rectangle(0,0,1200,700)]).ToArray());Check(visible.Pages.Count==1&&visible.Surfaces.Count==1,"visible page confused with background document");cases.Add("valid_browser_document_survives_background_document_filter");
        collapse.ExplicitCollapsedControl=true;collapse.LayoutTimedOut=true;collapse.Pages.Add(new(){Url="https://example.invalid/background",X=0,Y=0,Width=1200,Height=700});c.Observe(collapse,437000);Check(Read(437001).Count==0,"background URL overrode explicit collapsed header");cases.Add("explicit_collapsed_header_beats_background_urls_and_body_timeout");
        var tabs=new ManualViewContinuity();var tabDeny=Sample("https://example.invalid/watch");tabDeny.SelectedTabIndex=0;tabs.Observe(tabDeny,0);var tabGap=Sample(null,"probe_timeout");tabGap.SelectedTabIndex=0;tabs.Observe(tabGap,3000);Check(tabs.Select(360000,42,1,owner,plan,true).Count==1,"same-tab refresh lost held denial");cases.Add("same_selected_tab_retains_confirmed_deny_during_reload");
        tabGap.SelectedTabIndex=-1;tabs.Observe(tabGap,361000);Check(tabs.Select(361001,42,1,owner,plan,true).Count==1,"unknown tab state cleared held denial");cases.Add("missing_selected_tab_signal_does_not_clear_reload_protection");
        tabGap.SelectedTabIndex=1;tabs.Observe(tabGap,362000);Check(tabs.Select(362001,42,1,owner,plan,true).Count==0,"new tab inherited another tab's denied URL");cases.Add("new_selected_tab_does_not_inherit_previous_denial");
        tabDeny.SelectedTabIndex=1;tabs.Observe(tabDeny,363000);Check(tabs.Select(363001,42,1,owner,plan,true).Count==1,"new tab's confirmed denial was ignored");cases.Add("new_tab_still_blocks_when_its_own_url_is_denied");
        var allowed=new ManualViewContinuity();allowed.Observe(Sample("https://auth.campus.allowed.invalid/auth/login?service=https%3A%2F%2Fportal.campus.allowed.invalid%2Fsso%3Fa%3D1"),0);foreach(string failure in new[]{"probe_timeout","probe_budget_exceeded","ambiguous_browser_rectangles"}){allowed.Observe(Sample(null,failure),3000);Check(allowed.Select(360000,42,1,owner,plan,true).Count==0,"unrelated authentication page blocked on "+failure);}cases.Add("unrelated_authentication_url_stays_allowed_across_three_probe_failures");
        using(var fixture=new ReloadFixture()){
            fixture.Show();Application.DoEvents();var probe=ManualBrowserProbe.ReadWindow(fixture.Handle,true,true);
            Check(probe.State=="committed_document_urls_observed"&&probe.BrowserTabsPresent&&probe.Surfaces.Count==1,"native browser surface detection: "+PolicyJson.Serialize(probe));cases.Add("native_shell_controls_and_document_surface");
            using(var ghosts=fixture.BackgroundDocs()){
                var mixed=ManualBrowserProbe.ReadWindow(fixture.Handle,true,true);
                Check(mixed.Pages.Count==1&&mixed.Surfaces.Count==1&&mixed.DiscardedDocuments>=2&&mixed.Pages[0].Rectangle==probe.Pages[0].Rectangle,"native background documents poisoned real browser geometry");cases.Add("native_open_browser_filters_visible_state_origin_ghosts");
                fixture.RemoveChat(ghosts);
            }
            using(var longChat=fixture.DeepChat()){
                var partialProbe=ManualBrowserProbe.ReadWindow(fixture.Handle,true,true);
                Check(partialProbe.State=="partial_document_urls_observed"&&partialProbe.Truncated&&partialProbe.Pages.Count==1,"deep chat discarded the visible page");cases.Add("native_deep_chat_partial_scan_retains_visible_document");
                fixture.RemoveChat(longChat);
            }
            var live=new ManualViewContinuity();live.Observe(probe,0);var own=new Rectangle(probe.OwnerX,probe.OwnerY,probe.OwnerWidth,probe.OwnerHeight);
            Check(probe.SelectedTabIndex==0,"native selected tab not observed");cases.Add("native_selected_tab_index_observed_without_title_collection");
            using var mask=new ViewMask();mask.Message("刷新夹具","");mask.Place(live.Select(0,probe.Window,probe.Pid,own,plan,true).Single().Bounds);
            fixture.Page.Url="about:blank";Application.DoEvents();var reloading=ManualBrowserProbe.ReadWindow(fixture.Handle,true,true);
            Check(reloading.Pages.Count==0&&reloading.BrowserTabsPresent&&reloading.Surfaces.Count==1,"native blank reload surface");
            live.Observe(reloading,3000);Check(live.Select(360000,probe.Window,probe.Pid,own,emptyPlan,true).Count==1,"native reload leaked");cases.Add("native_about_blank_reload_keeps_mask_for_minutes");
            for(int i=0;i<100;i++)mask.Place(live.Select(360000+i,probe.Window,probe.Pid,own,emptyPlan,true).Single().Bounds);
            Check(mask.ShowTransitions==1&&mask.HideTransitions==0&&mask.ConfigurationWrites==1&&mask.PresentedAt(probe.Pages[0].Rectangle),"refresh must not hide/recreate the native cover");cases.Add("native_refresh_reuses_visible_mask_without_hide_or_reconfigure");
            using(var longChat=fixture.DeepChat()){
                fixture.ClosePane();Application.DoEvents();var closed=ManualBrowserProbe.ReadWindow(fixture.Handle,true,true);live.Observe(closed,360100);
                Check(closed.State=="browser_pane_collapsed"&&!closed.BrowserTabsPresent&&live.Select(360101,probe.Window,probe.Pid,own,plan,true).Count==0,"native pane close not detected");cases.Add("native_pane_close_restores_ordinary_chat");
                Check(!closed.LayoutTimedOut&&closed.DocumentsExamined==1&&closed.Pages.Count==0,"collapsed probe traversed chat or hidden page");cases.Add("native_collapsed_header_skips_long_chat_and_retained_hidden_document");
                mask.Hide();Check(!ManualBrowserProbe.IsWindowVisible(mask.Handle),"native cover remains visible after hide");cases.Add("native_collapsed_cover_is_really_hidden");
                fixture.ReopenPane();Application.DoEvents();var reopened=ManualBrowserProbe.ReadWindow(fixture.Handle,true,true);live.Observe(reopened,360200);
                Check(reopened.State!="browser_pane_collapsed"&&live.Select(360201,probe.Window,probe.Pid,own,plan,true).Count==1,"reopened pane lost protection");cases.Add("native_reopen_after_hide_reacquires_protection");
                fixture.Page.Url="https://auth.campus.allowed.invalid/auth/login?service=https%3A%2F%2Fportal.campus.allowed.invalid%2Fsso";Application.DoEvents();var login=ManualBrowserProbe.ReadWindow(fixture.Handle,true,true);live.Observe(login,360300);Check(login.Pages.Count==1&&live.Select(720000,probe.Window,probe.Pid,own,plan,true).Count==0,"native login page inherited the blocked site or expired into a cover");cases.Add("native_allowed_login_navigation_releases_and_stays_unmasked");
                fixture.RemoveChat(longChat);
            }
            fixture.Hide();
        }
        using(var chat=new BackgroundChatFixture()){
            chat.Show();Application.DoEvents();var observed=ManualBrowserProbe.ReadWindow(chat.Handle,true,true);var guard=new ManualViewContinuity();guard.Observe(observed,0);
            Check(observed.Pages.Count==0&&observed.Surfaces.Count==0&&observed.DiscardedDocuments>=2,"native ordinary chat accepted ghost web documents");cases.Add("native_ordinary_chat_rejects_background_http_documents");
            Check(guard.Select(360000,observed.Window,observed.Pid,new(observed.OwnerX,observed.OwnerY,observed.OwnerWidth,observed.OwnerHeight),plan,true).Count==0,"ordinary chat acquired a cover");cases.Add("native_ordinary_chat_never_acquires_background_url_cover");chat.Hide();
        }
    }
    sealed class ReloadFixture:Form {
        internal readonly Document Page=new("https://example.invalid/watch");
        readonly Document shell=new("app://fixture");readonly ShellButton tab=new();readonly ShellButton hide=new(){Caption="隐藏标签页"};readonly Toolbar toolbar=new();readonly PageTab selected=new();
        protected override bool ShowWithoutActivation=>true;
        internal ReloadFixture(){StartPosition=FormStartPosition.Manual;Bounds=new(-30000,-30000,900,700);ShowInTaskbar=false;shell.Bounds=new(0,0,880,650);toolbar.Bounds=new(10,20,350,40);selected.Bounds=new(410,20,350,40);tab.Bounds=new(780,20,80,40);hide.Bounds=new(860,20,20,40);Page.Bounds=new(400,100,470,540);Controls.Add(shell);shell.Controls.Add(toolbar);shell.Controls.Add(selected);shell.Controls.Add(tab);shell.Controls.Add(hide);shell.Controls.Add(Page);}
        internal void ClosePane(){Page.Hidden=true;Page.Visible=false;hide.Visible=false;selected.Visible=false;tab.Caption="显示标签页";toolbar.Width=760;}
        internal void ReopenPane(){Page.Url="https://example.invalid/watch";Page.Hidden=false;Page.Visible=true;hide.Visible=true;selected.Visible=true;tab.Caption="新标签页";toolbar.Width=350;}
        internal Panel DeepChat(){var first=new Panel{Bounds=new(10,100,300,500)};shell.Controls.Add(first);Panel current=first;for(int i=0;i<40;i++){var next=new Panel{Dock=DockStyle.Fill};current.Controls.Add(next);current=next;}Application.DoEvents();return first;}
        internal void RemoveChat(Panel chat){shell.Controls.Remove(chat);Application.DoEvents();}
        internal Panel BackgroundDocs(){var panel=new Panel{Bounds=new(0,0,880,650)};for(int i=0;i<2;i++)panel.Controls.Add(new Document("https://example.invalid/background-"+i){Bounds=new(0,0,100,100),GhostBounds=Bounds});Controls.Add(panel);panel.SendToBack();Application.DoEvents();return panel;}
    }
    sealed class BackgroundChatFixture:Form {protected override bool ShowWithoutActivation=>true;internal BackgroundChatFixture(){StartPosition=FormStartPosition.Manual;Bounds=new(-30000,-30000,900,700);ShowInTaskbar=false;var shell=new Document("app://ordinary-chat"){Bounds=new(0,0,880,650)};Controls.Add(shell);for(int i=0;i<2;i++)shell.Controls.Add(new Document("https://example.invalid/background-"+i){Bounds=new(0,0,100,100),GhostBounds=Bounds});}}
    sealed class Document:Panel {internal string Url;internal bool Hidden;internal Rectangle? GhostBounds;internal Document(string url){Url=url;}protected override AccessibleObject CreateAccessibilityInstance()=>new Accessible(this);sealed class Accessible:ControlAccessibleObject{internal Accessible(Document owner):base(owner){}public override AccessibleRole Role=>AccessibleRole.Document;public override Rectangle Bounds=>((Document)Owner).GhostBounds??base.Bounds;public override AccessibleStates State=>((Document)Owner).Hidden?AccessibleStates.Invisible|AccessibleStates.Offscreen:AccessibleStates.None;public override string Value{get=>((Document)Owner).Url;set{}}}}
    sealed class ShellButton:Button {internal string Caption="新标签页";protected override AccessibleObject CreateAccessibilityInstance()=>new Accessible(this);sealed class Accessible:ControlAccessibleObject{internal Accessible(Control owner):base(owner){}public override AccessibleRole Role=>AccessibleRole.PushButton;public override AccessibleStates State=>Owner.Visible?AccessibleStates.None:AccessibleStates.Invisible|AccessibleStates.Offscreen;public override string Name{get=>((ShellButton)Owner).Caption;set{}}}}
    sealed class Toolbar:Panel {protected override AccessibleObject CreateAccessibilityInstance()=>new Accessible(this);sealed class Accessible:ControlAccessibleObject{internal Accessible(Control owner):base(owner){}public override AccessibleRole Role=>AccessibleRole.ToolBar;public override AccessibleStates State=>AccessibleStates.None;public override string Name{get=>"聊天工具栏";set{}}}}
    sealed class PageTab:Panel {protected override AccessibleObject CreateAccessibilityInstance()=>new Accessible(this);sealed class Accessible:ControlAccessibleObject{internal Accessible(Control owner):base(owner){}public override AccessibleRole Role=>AccessibleRole.PageTab;public override AccessibleStates State=>Owner.Visible?AccessibleStates.Selected:AccessibleStates.Invisible|AccessibleStates.Offscreen;}}
}
