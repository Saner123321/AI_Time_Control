import {test} from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {runInNewContext} from 'node:vm';
import {buildRules} from '../browser-extension/beta/rules.js';
test('the live-room observer reports visible fullscreen playback only while playing',()=>{
  const player={paused:false,readyState:4,getBoundingClientRect:()=>({width:1000,height:600,right:1000,bottom:600,left:0,top:0})};
  const document={fullscreenElement:{contains:node=>node===player},visibilityState:'visible',querySelectorAll:()=>[player]};
  const location=new URL('https://live.bilibili.com/123456?live_from=test');
  const manifest=JSON.parse(readFileSync(new URL('../browser-extension/beta/manifest.json',import.meta.url),'utf8'));
  assert.ok(manifest.content_scripts.some(script=>script.matches.includes('https://live.bilibili.com/*')&&script.js.includes('focus-observer.js')));
  let handle;
  runInNewContext(readFileSync(new URL('../browser-extension/beta/focus-observer.js',import.meta.url),'utf8'),{
    document,location,innerWidth:1000,innerHeight:600,addEventListener:()=>{},
    chrome:{runtime:{id:'test',onMessage:{addListener:listener=>handle=listener}}}
  });
  const observe=()=>{let result;handle({type:'aict-live-playback'},{id:'test'},value=>result=value);return result;};
  assert.equal(observe(),'123456');
  player.paused=true;assert.equal(observe(),null);
  player.paused=false;document.visibilityState='hidden';assert.equal(observe(),null);
  document.visibilityState='visible';document.fullscreenElement=null;assert.equal(observe(),'123456');
  location.pathname='/p/eden/area-tags';assert.equal(observe(),null);
});
test('actual worker clears previous blocks, confirms readback, and never acknowledges a failed update',async()=>{
  const saved={chrome:globalThis.chrome,setInterval:globalThis.setInterval,setTimeout:globalThis.setTimeout};
  let listener,pulse,statusListener,fail=false,session=[],writes=0,supported=()=>true;const messages=[];let scans=0,checks=0,scanWait;
  let activeUrl='https://example.com/';
  let installed=buildRules({groups:[{mode:'BlockSelected',domains:['example.com'],exceptions:[]}]});
  const port={onMessage:{addListener:f=>listener=async r=>{await f(r);await new Promise(resolve=>setImmediate(resolve));}},onDisconnect:{addListener:()=>{}},postMessage:m=>messages.push(m)};
  globalThis.setInterval=f=>{pulse=f;return 1;};globalThis.setTimeout=()=>1;
  globalThis.chrome={storage:{local:{get:async()=>({profileId:'1'.repeat(32)}),set:async()=>{}}},runtime:{connectNative:()=>port,getURL:p=>'chrome-extension://test/'+p,onMessage:{addListener:f=>statusListener=f}},windows:{getLastFocused:async()=>({focused:true})},tabs:{query:async options=>{if(!options?.active){scans++;await scanWait;}return [{id:1,url:activeUrl}];},update:async()=>{},onUpdated:{addListener:()=>{}},create:async()=>{}},idle:{queryState:async()=>'active'},declarativeNetRequest:{isRegexSupported:async({regex})=>{checks++;return {isSupported:supported(regex)};},getSessionRules:async()=>structuredClone(session),updateSessionRules:async({addRules=[],removeRuleIds=[]})=>{session=[...session.filter(r=>!removeRuleIds.includes(r.id)),...structuredClone(addRules)];},getDynamicRules:async()=>structuredClone(installed),updateDynamicRules:async({addRules=[],removeRuleIds=[]})=>{writes++;if(fail)throw Error('simulated browser update failure');assert.ok(addRules.every(r=>r.condition.requestDomains===undefined || r.condition.requestDomains.length>0));installed=[...installed.filter(r=>!removeRuleIds.includes(r.id)),...structuredClone(addRules)];}},action:{setBadgeText:async()=>{},onClicked:{addListener:()=>{}}},alarms:{create:()=>{},onAlarm:{addListener:()=>{}}}};
  try{
    await import('../browser-extension/beta/worker.js?release-test');await new Promise(resolve=>setImmediate(resolve));
    await listener({ok:true,browserPlan:{fingerprint:'empty',required:false,groups:[{mode:'BlockSelected',domains:[],exceptions:[]}]}});
    assert.deepEqual(installed,[]);await pulse();assert.equal(messages.at(-1).appliedPlan,'empty');
    activeUrl='https://live.bilibili.com/123456?live_from=test';
    chrome.idle.queryState=async()=>'idle';
    chrome.tabs.sendMessage=async(_tab,message,{frameId})=>{
      assert.equal(message.type,'aict-live-playback');assert.equal(frameId,0);
      return '123456';
    };
    await listener({ok:true,browserPlan:{fingerprint:'empty',required:false,groups:[]}});await pulse();
    assert.equal(messages.at(-1).idle,true);
    assert.equal(messages.at(-1).livePlaying,true);
    chrome.tabs.sendMessage=async()=> '123';
    await listener({ok:true,browserPlan:{fingerprint:'empty',required:false,groups:[]}});await pulse();
    assert.equal(messages.at(-1).livePlaying,undefined);
    activeUrl='https://example.com/';
    chrome.idle.queryState=async()=>'active';
    let status;statusListener({type:'block-status',domain:'example.com'},{url:'chrome-extension://test/blocked.html'},r=>status=r);assert.deepEqual(status,{known:true,blocked:false,reasons:[]});
    await listener({ok:true,browserPlan:{fingerprint:'all',required:true,groups:[{mode:'AllowSelected',domains:[],exceptions:[]}]}});
    assert.equal(installed.length,2);await pulse();assert.equal(messages.at(-1).appliedPlan,'all');
    await listener({ok:true,browserPlan:{fingerprint:'pages',required:true,groups:[{mode:'BlockSelected',domains:['*example*'],exceptions:['example.com/allowed']}]}});
    assert.equal(installed[0].action.type,'redirect');
    const gate=(url,tab=1)=>new Promise(resolve=>assert.equal(statusListener({type:'gate',url},{url:'chrome-extension://test/gate.html#'+url,tab:{id:tab}},resolve),true));
    assert.equal((await gate('https://example.com/blocked')).blocked,true);
    assert.equal(session.length,0);
    assert.equal((await gate('https://example.com/allowed?tracking=1')).blocked,false);
    assert.equal(session.length,1);assert.deepEqual(session[0].condition.tabIds,[1]);
    assert.equal(new RegExp(session[0].condition.regexFilter).test('https://example.com/allowed?tracking=1'),true);
    assert.equal(new RegExp(session[0].condition.regexFilter).test('https://example.com/blocked'),false);
    const key='BV12o8nzfEHF',study='https://www.bilibili.com/video/'+key;
    const bili={mode:'BlockSelected',domains:['*bilibili*'],exceptions:[]};
    activeUrl='chrome-extension://test/gate.html#'+study+'?spm_id_from=favlist';
    await listener({ok:true,focus:{mode:'Intervene'},studyCheckKey:key,browserPlan:{fingerprint:'study-pending',required:true,groups:[bili]}});
    await pulse();assert.equal(messages.at(-1).studyNavigation,study);
    assert.equal(messages.at(-1).url,null,'the gate page is not counted as a video visit');
    assert.equal((await gate(study)).checkingStudy,true);
    await listener({ok:true,focus:{mode:'Intervene'},browserPlan:{fingerprint:'study-confirmed',required:true,groups:[{...bili,studyVideos:[key]}]}});
    assert.equal((await gate(study)).studyApproved,true);
    assert.equal((await gate(study.replace('o8n','O8n'))).blocked,true);
    chrome.runtime.id='test';
    let savedRecords;
    chrome.storage.local.set=async entry=>{savedRecords=entry.aictVideoReviews;};
    await listener({ok:true,focus:{mode:'Intervene',videoKey:key,videoTitle:'旧前台标题'},studyReview:{key,baseline:'Study',title:'科研演示',titles:['剪辑文件.mp4','第二部分'],tags:['科研']},
      browserPlan:{fingerprint:'review-while-blocked',reviewBilibili:true,required:true,groups:[bili]}});
    const awaiting=await gate(study);
    assert.equal(awaiting.reviewRequired,true);
    assert.equal(awaiting.videoTitle,'科研演示');
    assert.equal(awaiting.review.predictions.rules,'Study');
    const sender={id:'test',frameId:0,url:'chrome-extension://test/gate.html#'+study,tab:{id:1}};
    const record=()=>new Promise(resolve=>assert.equal(statusListener({type:'aict-video-label',key,label:'Mixed'},sender,resolve),true));
    assert.deepEqual(await record(),{saved:true});
    assert.equal(savedRecords.length,1);
    assert.deepEqual(savedRecords[0].predictions,awaiting.review.predictions);
    assert.equal((await gate(study)).blocked,true,'the user label does not override the quota');
    assert.equal((await gate(study+'?p=2')).videoTitle,'科研演示','all parts display the verified submission title');
    assert.equal((await gate(study.replace('o8n','O8n'))).videoTitle,undefined,'a different video cannot inherit the title');
    const searchVisit=study+'/?spm_id_from=333.337.search-card.all.click';
    const recommendation=study+'/?spm_id_from=333.788.player.player_end_recommend';
    const quota={...bili,allowSearchedMixed:true,reasons:['QuotaExhausted']};
    await listener({ok:true,focus:{mode:'Intervene'},browserPlan:{fingerprint:'mixed-search',reviewBilibili:true,required:true,groups:[quota]}});
    assert.equal((await gate(searchVisit)).searchedMixedApproved,true);
    assert.equal((await gate(recommendation)).blocked,true);
    assert.equal((await gate(study+'/?other=333.337.search-card.all.click')).blocked,true);
    assert.ok(session.some(r=>new RegExp(r.condition.regexFilter).test(searchVisit)&&!new RegExp(r.condition.regexFilter).test(recommendation)));
    await listener({ok:true,focus:{mode:'Intervene'},browserPlan:{fingerprint:'mixed-search-overlap',reviewBilibili:true,required:true,groups:[quota,{...bili,reasons:['WeeklySchedule']}]}});
    const hard=(await gate(searchVisit));
    assert.equal(hard.blocked,true);
    assert.equal(hard.reasons.length,1);
    assert.match(hard.reasons[0].details[0],/硬封锁/);
    await listener({ok:true,focus:{mode:'Intervene'},browserPlan:{fingerprint:'review-allowed',reviewBilibili:true,required:true,groups:[]}});
    assert.equal((await gate(study)).blocked,false);
    assert.equal(session[0].priority,2000);
    chrome.tabs.sendMessage=async()=>({key,title:'混合内容',description:'',tags:'',playing:true});
    activeUrl=study+'/?spm_id_from=333.337.search-card.all.click';
    await listener({ok:true,focus:{mode:'Intervene'},browserPlan:{fingerprint:'review-allowed',reviewBilibili:true,required:true,groups:[]}});
    await pulse();
    assert.equal(messages.at(-1).video.markedMixed,true);
    assert.equal(messages.at(-1).focusVersion,8);
    activeUrl=activeUrl.replace('o8n','O8n');
    await listener({ok:true,focus:{mode:'Intervene'},browserPlan:{fingerprint:'review-allowed',reviewBilibili:true,required:true,groups:[]}});
    await pulse();
    assert.equal(messages.at(-1).video.markedMixed,undefined,'a stale tab snapshot cannot supply a label for the new video');
    const pauseUntilUtc='2026-11-27T03:00:00+00:00';
    const checkpoint={fingerprint:'pause',reviewBilibili:true,required:true,groups:[{...bili,continuePauseUntilUtc:pauseUntilUtc}]};
    activeUrl=sender.url;
    const waitingReply={ok:true,focus:{mode:'Intervene'},browserPlan:checkpoint};
    await listener(waitingReply);
    assert.equal((await gate(study)).pauseUntilUtc,pauseUntilUtc);
    const continued=new Promise(resolve=>assert.equal(statusListener({type:'aict-continue-focus',pauseUntilUtc},sender,resolve),true));
    await listener(waitingReply);
    assert.deepEqual(messages.at(-1).continueFocus,{url:study,pauseUntilUtc});
    await listener({ok:true,focusContinued:{pauseUntilUtc,accepted:true},browserPlan:{fingerprint:'continued',required:true,groups:[]}});
    assert.deepEqual(await continued,{accepted:true});
    await listener({ok:true,browserPlan:{...checkpoint,fingerprint:'overlap-hard',groups:[...checkpoint.groups,bili]}});
    assert.equal((await gate(study)).pauseUntilUtc,null,'another denying rule hides the continue button');
    const youtubeKey='yt:M7lc1UVf-VE';
    const youtube='https://www.youtube.com/watch?v=M7lc1UVf-VE&list=fixture';
    const ytPlan={fingerprint:'youtube',reviewYouTube:true,groups:[{mode:'BlockSelected',domains:['youtube.com'],exceptions:[],reasons:['QuotaExhausted']}]};
    activeUrl='chrome-extension://test/gate.html#'+youtube;
    await listener({ok:true,browserPlan:ytPlan});
    await pulse();
    assert.equal(messages.at(-1).studyNavigation,'https://www.youtube.com/watch?v=M7lc1UVf-VE');
    assert.equal((await gate(youtube)).reviewPending,true);
    await listener({ok:true,browserPlan:ytPlan,studyReview:{key:youtubeKey,title:'Excel tutorial',baseline:'Study'}});
    const youtubeReview=await gate(youtube);
    assert.equal(youtubeReview.reviewRequired,true);
    assert.equal(youtubeReview.videoTitle,'Excel tutorial');
    assert.equal(youtubeReview.review.metrics.rules.total,0,'Bilibili feedback is not counted in YouTube accuracy');
    const labelYouTube=new Promise(resolve=>assert.equal(statusListener({type:'aict-video-label',key:youtubeKey,label:'Study'},
      {id:'test',frameId:0,url:activeUrl,tab:{id:1}},resolve),true));
    assert.deepEqual(await labelYouTube,{saved:true});
    assert.equal(savedRecords.length,2);
    assert.equal((await gate(youtube)).blocked,true,'categorizing a YouTube video cannot bypass quota');
    await listener({ok:true,browserPlan:{...ytPlan,fingerprint:'youtube-allowed',groups:[]}});
    assert.equal((await gate('https://youtu.be/M7lc1UVf-VE')).blocked,false);
    supported=regex=>!regex.includes('youtube')&&!regex.includes('youtu');
    await listener({ok:true,browserPlan:{...ytPlan,fingerprint:'optional-review-regex',groups:[{mode:'BlockSelected',domains:['example.com'],exceptions:[]}]}});
    await pulse();
    assert.equal(messages.at(-1).appliedPlan,'optional-review-regex','unsupported review shortcut cannot force network quarantine');
    assert.equal((await gate('https://example.com/private')).blocked,true,'the underlying website rule still applies');
    assert.ok(installed.every(rule=>rule.id<901||rule.id>904));
    supported=()=>true;
    activeUrl='https://example.com/';
    await listener({ok:true,browserPlan:{fingerprint:'overlap',required:true,groups:[{mode:'BlockSelected',domains:['*example*'],exceptions:['example.com/allowed']},{mode:'BlockSelected',domains:['example.com/allowed'],exceptions:[]}]}});
    assert.deepEqual(session,[]);assert.equal((await gate('https://example.com/allowed')).blocked,true);
    assert.equal(statusListener({type:'gate',url:'https://example.com/'},{url:'https://evil.test/',tab:{id:1}},()=>{}),false);
    const writesBefore=writes,scansBefore=scans,checksBefore=checks,now=Date.now;try{Date.now=()=>now()+6000;await listener({ok:true,browserPlan:{fingerprint:'overlap',required:true,groups:[{mode:'BlockSelected',domains:['*example*'],exceptions:['example.com/allowed']},{mode:'BlockSelected',domains:['example.com/allowed'],exceptions:[]}]}});}finally{Date.now=now;}
    assert.equal(writes,writesBefore,'periodic readback must not reinstall unchanged rules');assert.equal(scans,scansBefore,'periodic readback must not sweep every tab');assert.equal(checks,checksBefore,'unchanged rule compilation must be cached');
    supported=regex=>regex==='(^https?://.*$)';
    await listener({ok:true,browserPlan:{fingerprint:'fallback',required:true,groups:[{mode:'BlockSelected',domains:['*example*'],exceptions:['example.com/allowed']}]}});
    assert.equal(installed.length,1);assert.equal(installed[0].condition.regexFilter,'(^https?://.*$)');
    await pulse();assert.equal(messages.at(-1).appliedPlan,'fallback');
    supported=()=>false;const quietError=console.error;console.error=()=>{};try{await listener({ok:true,browserPlan:{fingerprint:'unsupported',required:true,groups:[{mode:'BlockSelected',domains:['example.com'],exceptions:[]}]}});}finally{console.error=quietError;}
    await pulse();assert.equal(messages.at(-1).appliedPlan,'','unsupported mandatory guard must not be acknowledged');assert.equal(installed.length,1);
    supported=()=>true;await listener({ok:true,browserPlan:{fingerprint:'restore-overlap',required:true,groups:[{mode:'BlockSelected',domains:['*example*'],exceptions:[]},{mode:'BlockSelected',domains:['example.com/allowed'],exceptions:[]}]}});
    fail=true;const originalError=console.error;console.error=()=>{};try{await listener({ok:true,browserPlan:{fingerprint:'failed',required:false,groups:[]}});}finally{console.error=originalError;}
    await pulse();assert.equal(messages.at(-1).appliedPlan,'');assert.equal(installed.length,2);
    statusListener({type:'block-status',domain:'example.com'},{url:'chrome-extension://test/blocked.html'},r=>status=r);assert.equal(status.known,false);
    fail=false;let finishScan;scanWait=new Promise(resolve=>finishScan=resolve);
    const beforeAck=messages.length;await listener({ok:true,browserPlan:{fingerprint:'fast-ack',required:false,groups:[]}});
    assert.equal(messages.length,beforeAck+1,'rule acknowledgement must not wait for a slow all-tab scan');assert.equal(messages.at(-1).appliedPlan,'fast-ack');finishScan();
  }finally{globalThis.chrome=saved.chrome;globalThis.setInterval=saved.setInterval;globalThis.setTimeout=saved.setTimeout;}
});


test('worker reconnects a hung native bridge and sends focus changes without waiting for the timer',async()=>{
  const saved={chrome:globalThis.chrome,setInterval:globalThis.setInterval,setTimeout:globalThis.setTimeout,performance:globalThis.performance};
  let pulse,focus,now=0;const timers=[],ports=[];
  const event=()=>({addListener:f=>{event.last=f;}});
  const newPort=()=>{const p={messages:[],disconnected:false,onMessage:{addListener:f=>p.reply=f},onDisconnect:{addListener:f=>p.closed=f},postMessage:m=>p.messages.push(m),disconnect:()=>{p.disconnected=true;p.closed();}};ports.push(p);return p;};
  globalThis.performance={now:()=>now};globalThis.setInterval=f=>{pulse=f;return 1;};globalThis.setTimeout=(f,ms)=>{timers.push({f,ms});return timers.length;};
  globalThis.chrome={storage:{local:{get:async()=>({profileId:'2'.repeat(32)}),set:async()=>{}}},runtime:{connectNative:newPort,getURL:p=>'chrome-extension://test/'+p,onMessage:event()},windows:{getLastFocused:async()=>({focused:true}),onFocusChanged:{addListener:f=>focus=f}},tabs:{query:async()=>[],onUpdated:event(),onActivated:event(),onRemoved:event()},idle:{queryState:async()=>'active'},declarativeNetRequest:{getDynamicRules:async()=>[],getSessionRules:async()=>[],updateSessionRules:async()=>{}},action:{setBadgeText:async()=>{},onClicked:event()},alarms:{create:()=>{},onAlarm:event()}};
  const flush=()=>new Promise(resolve=>setImmediate(resolve));
  try{
    await import('../browser-extension/beta/worker.js?native-watchdog-test');await flush();
    assert.equal(ports[0].messages.length,1);now=6001;await pulse();assert.equal(ports[0].disconnected,true);
    const reconnect=timers.find(t=>t.ms===0);assert.ok(reconnect);reconnect.f();await flush();assert.equal(ports.length,2);assert.equal(ports[1].messages.length,1);
    await ports[0].reply({ok:true,browserPlan:{fingerprint:'stale',required:false,groups:[]}});await pulse();assert.equal(ports[1].messages.length,1,'stale reply must not release the current request');
    const empty={fingerprint:'empty',required:false,groups:[]};
    // Same-plan reply after the initial rule readback avoids needing a native browser.
    globalThis.chrome.declarativeNetRequest.isRegexSupported=async()=>({isSupported:true});
    await ports[1].reply({ok:true,browserPlan:empty});focus();await flush();assert.equal(ports[1].messages.length,2);assert.equal(ports[1].messages.at(-1).appliedPlan,'empty');
    focus();await ports[1].reply({ok:true,browserPlan:empty});await flush();assert.equal(ports[1].messages.length,3,'a focus event during a pending reply must not get lost');
    await ports[1].reply({ok:true,browserPlan:empty});await flush();
    await ports[1].reply({ok:true,code:'PULSE_REQUIRED'});await flush();assert.equal(ports[1].messages.length,4);assert.equal(ports[1].messages.at(-1).transportVersion,1);assert.equal(ports[1].messages.at(-1).appliedPlan,'empty');
  }finally{Object.assign(globalThis,saved);}
});
