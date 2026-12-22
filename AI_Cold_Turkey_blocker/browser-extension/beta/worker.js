import {denies, matches, normalized, liveKey, studyKey, isSearchedVideo, youtubeVideoKey} from './rules.js';
import {blockingReasons} from './reasons.js';
import {NetworkRecovery} from './network-recovery.js';
import {navigationRules,FAST_ALLOW_ID} from './navigation.js';
import {labels,reviewReport} from './review-models.js';
import {suggestion,fetchPublicVideo,readRepair,supplement} from './review-metadata.js';
const recovery=new NetworkRecovery();let pendingSince=0,urgent=false,retryTimer=null,retryUntil=0;
let port, pending=false, applied='', plan={groups:[],required:false}, profileId='', attemptedDomain=null, lastReadback=0;
let focusStatus=null,studyCheckKey=null,studyReview=null,reviewRecords=null;
let studyViewingEnabled=false,liveStudyEnabled=false;
let localStudyEnabled=false;
let continuation=null;
function pauseFor(url,visitPlan=plan){
  const blockers=visitPlan.groups.filter(group=>denies({groups:[group]},url));
  return blockers.length===1?blockers[0].continuePauseUntilUtc:null;
}
function finishContinuation(accepted){
  if(!continuation)return;
  const {timer,reply}=continuation;continuation=null;
  clearTimeout(timer);reply({accepted});
}
const reviewTabs=new Map();
// One short, bounded review window per previously unclassified video,
// shared across tabs and tracking-parameter variants.
const REVIEW_WINDOW_MS=5500;
const reviewWindows=new Map(), previewTabs=new Map();
let previewTimer;
const reviewStorageKey='aictVideoReviews';
const hints=new Map(),lookups=new Map();
function remember(info){
  if(!info)return;
  hints.set(info.key,{info,until:Date.now()+60000});
  if(hints.size>100)hints.delete(hints.keys().next().value);
}
function hint(key){
  const item=hints.get(key);
  return item?.until>Date.now()?item.info:null;
}
function fillMissing(updates){
  return serial(async()=>{
    const current=await recordedReviews();
    const next=supplement(current,updates);
    if(next===current)return;
    await chrome.storage.local.set({[reviewStorageKey]:next});
    reviewRecords=next;
  });
}
async function restoreTitles(){
  if(!reviewRecords.some(row=>!row.metadata?.title && !isYouTube(row.key)))return;
  const file=await fetch(chrome.runtime.getURL('review-recovery.bin'));
  if(file.ok)await fillMissing(await readRepair(profileId,new Uint8Array(await file.arrayBuffer())));
}
// Never hold the policy/feedback queue while waiting for the network.
function scheduleLookup(key){
  if(isYouTube(key)||lookups.has(key)||lookups.size>=12)return;
  lookups.set(key,true);
  setTimeout(async()=>{
    try{
      const cached=hint(key);
      if(cached && cached.source!=='link')return;
      const info=await fetchPublicVideo(key);
      if(info && (!hint(key)||hint(key).source==='link')){
        remember(info);
        await fillMissing({[key]:info});
      }
    }catch{}finally{setTimeout(()=>lookups.delete(key),30000);}
  },450);
}
const videoKey=url=>studyKey(url)??liveKey(url)??youtubeVideoKey(url);
const isLive=key=>key?.startsWith('live:')===true;
const bucket=key=>isLive(key)?'live':isYouTube(key)?'youtube':'video';
const isYouTube=key=>key?.startsWith('yt:')===true;
const reviewEnabled=(key,current=plan)=>!!key&&(isYouTube(key)?current.reviewYouTube:current.reviewBilibili);
async function recordedReviews(){
  if(reviewRecords===null){
    const saved=(await chrome.storage.local.get(reviewStorageKey))[reviewStorageKey];
    reviewRecords=Array.isArray(saved)?saved:[];
  }
  return reviewRecords;
}
// A Google challenge is not playback. Only the single HTTPS return video
// may explain a YouTube wildcard match in the challenge query.
function studyChallenge(url,current){
  if(!current.reviewYouTube||!current.useYouTubeStudyLabels||
     !url?.startsWith('https://www.google.com/sorry/index?'))return null;
  try{
    const page=new URL(url);
    const targets=page.searchParams.getAll('continue');
    if(targets.length!==1)return null;
    const target=new URL(targets[0]);
    if(target.protocol!=='https:'||target.searchParams.getAll('v').length>1)return null;
    const key=youtubeVideoKey(target.href);
    if(!key||!reviewRecords?.some(row=>row.key===key&&row.label==='Study'))return null;
    page.searchParams.delete('continue');
    return {key,target:target.href,withoutReturn:page.href};
  }catch{return null;}
}
function planForVisit(url,current){
  const challenge=studyChallenge(url,current);
  if(challenge){
    const groups=current.groups.map(group=>{
      if(!group.allowYouTubeStudy||group.mode!=='BlockSelected')return group;
      // Preserve explicit Google restrictions even in the same group.
      const domains=group.domains.filter(pattern=>!pattern.toLowerCase().includes('youtube')||
        !matches(pattern,challenge.target)||matches(pattern,challenge.withoutReturn));
      return domains.length===group.domains.length?group:{...group,domains};
    });
    return {...current,groups};
  }
  const youtube=current.reviewYouTube&&current.useYouTubeStudyLabels&&youtubeVideoKey(url);
  if(youtube){
    if(!reviewRecords?.some(row=>row.key===youtube&&row.label==='Study'))return current;
    const groups=current.groups.filter(group=>!group.allowYouTubeStudy);
    return groups.length===current.groups.length?current:{...current,groups};
  }
  const key=current.reviewBilibili?(studyKey(url)??(liveStudyEnabled?liveKey(url):null)):null;
  if(!key)return current;
  const label=reviewRecords?.find(row=>row.key===key)?.label;
  const labeledStudy=label==='Study'&&current.useStudyLabels;
  const searchedMixed=!isLive(key)&&label==='Mixed'&&isSearchedVideo(url);
  if(!labeledStudy&&!searchedMixed)return current;
  const groups=current.groups.filter(group=>!(labeledStudy&&group.allowLabeledStudy||searchedMixed&&group.allowSearchedMixed));
  return groups.length===current.groups.length?current:{...current,groups};
}
function reviewRequired(url,current){
  const key=videoKey(url);
  return reviewEnabled(key,current)&&!reviewRecords?.some(row=>row.key===key);
}
function studyLabelsEnabled(key,current){
  return isYouTube(key)?current.useYouTubeStudyLabels:
    current.useStudyLabels&&(!isLive(key)||liveStudyEnabled);
}
function previewPlan(url,current){
  const key=videoKey(url);
  if(!reviewRequired(url,current)||!studyLabelsEnabled(key,current))return null;
  const groups=current.groups.filter(group=>isYouTube(key)?!group.allowYouTubeStudy:!group.allowLabeledStudy);
  const candidate={...current,groups};
  return denies(candidate,url)?null:candidate;
}
function previewActive(url,current){
  const window=reviewWindows.get(videoKey(url));
  return !!window && !window.finished && Date.now()<window.deadline && !!previewPlan(url,current);
}
function beginPreview(url,tabId){
  if(!previewPlan(url,plan))return false;
  const key=videoKey(url);
  if(!reviewWindows.has(key)){
    // Keep completed reviews long enough to avoid a new grace period on
    // repeated visits. Bound the cache without expiring in-flight grants.
    if(reviewWindows.size>=2000){
      const old=[...reviewWindows].find(([oldKey,window])=>window.finished &&
        ![...previewTabs.values()].some(review=>review.key===oldKey));
      if(!old)return false;
      reviewWindows.delete(old[0]);
    }
    reviewWindows.set(key,{deadline:Date.now()+REVIEW_WINDOW_MS,finished:false});
  }
  if(!previewActive(url,plan))return false;
  const id=tabId+'|'+key;
  if(previewTabs.get(id)?.url!==url){
    previewTabs.set(id,{tabId,key,url});
    if(!isYouTube(key)&&!isLive(key))scheduleLookup(key);
    requestPulse();
  }
  schedulePreviewCheck();
  return true;
}
function schedulePreviewCheck(){
  if(previewTimer!==undefined || !previewTabs.size)return;
  previewTimer=setTimeout(async()=>{
    try{await checkPreviews();}catch(error){console.error(error);}
    finally{previewTimer=undefined;schedulePreviewCheck();}
  },250);
}
function currentMetadata(key){
  return studyReview?.key===key&&studyReview.title?studyReview:hint(key);
}
function reportFor(key,metadata,records){
  return reviewReport(metadata,records.filter(row=>bucket(row.key)===bucket(key)),
    isYouTube(key)?records.filter(row=>bucket(row.key)==='video'):[]);
}
async function saveAutomaticStudy(key,metadata,report,records){
  if(report.predictions.similar!=='Study'||report.predictions.tentative)return null;
  const entry={key,atUtc:new Date().toISOString(),label:'Study',automatic:true,
    metadata,predictions:report.predictions,task:null};
  await saveReview(records,entry);
  return entry;
}
async function readPageMetadata(tab,review){
  try{
    const info=await Promise.race([
      chrome.tabs.sendMessage(tab.id,{type:'aict-review-metadata'},{frameId:0}),
      new Promise(resolve=>setTimeout(()=>resolve(null),180))
    ]);
    if(!info||videoKey(info.address)!==review.key||videoKey(info.canonical)!==review.key||
        (info.ogUrl && videoKey(info.ogUrl)!==review.key) ||
        typeof info.title!=='string'||!info.title.trim())return null;
    return {key:review.key,title:info.title.slice(0,250),
      tags:Array.isArray(info.tags)?info.tags.filter(tag=>typeof tag==='string').slice(0,20).map(tag=>tag.slice(0,60)):[],
      source:'page',baseline:'Unknown'};
  }catch{return null;}
}
async function checkPreviews(){
  const samples=await Promise.all([...previewTabs].map(async ([id,review])=>{
    const tab=await chrome.tabs.get(review.tabId).catch(()=>null);
    const expired=Date.now()>=reviewWindows.get(review.key)?.deadline;
    const known=currentMetadata(review.key);
    const metadata=!expired&&tab&&videoKey(tab.url)===review.key&&(!known?.title||known.source==='link')
      ?await readPageMetadata(tab,review):null;
    return {id,review,tab,metadata};
  }));
  await serial(async()=>{
    const affected=[];
    const finished=[];
    for(const {id,review,tab,metadata} of samples){
      if(previewTabs.get(id)!==review)continue;
      if(metadata && (!currentMetadata(review.key)||currentMetadata(review.key).source==='link'))remember(metadata);
      const key=review.key, window=reviewWindows.get(key);
      const records=await recordedReviews();
      const existing=records.find(row=>row.key===key);
      const info=currentMetadata(key);
      const expired=!window || Date.now()>=window.deadline;
      if(window && !window.finished && !existing && port && applied && studyLabelsEnabled(key,plan)){
        // A link title can immediately confirm Study. Other decisions wait
        // for actual page/public metadata or the short review deadline.
        if(tab && videoKey(tab.url)===key && info?.title){
          if(window.metadata!==info || window.records!==records){
            window.metadata=info;window.records=records;
            window.report=reportFor(key,info,records);
          }
          const report=window.report;
          if(await saveAutomaticStudy(key,info,report,records).catch(()=>null))window.finished=true;
          else if(info.source!=='link')window.finished=true;
        }
      }
      if(window && (expired || existing || !previewPlan(review.url,plan)))window.finished=true;
      if(window?.finished||expired){
        if(window){
          delete window.metadata;delete window.records;delete window.report;
        }
        finished.push([id,review]);
        if(tab&&videoKey(tab.url)===key)affected.push(tab);
      }
    }
    if(!finished.length)return;
    await reconcileGrants(plan);
    for(const tab of affected){
      if(reviewRequired(tab.url,plan)||denies(planForVisit(tab.url,plan),tab.url))
        await redirectToGate(tab);
    }
    for(const [id,review] of finished)if(previewTabs.get(id)===review)previewTabs.delete(id);
    requestPulse();
  });
}
function videoTitleFor(metadata){
  const value=metadata?.title;
  const title=typeof value==='string'?value.replace(/[\u0000-\u001f\u007f]/g,' ').trim().slice(0,250):'';
  return title?{videoTitle:title}:{};
}
let operations=Promise.resolve(),nextGrant=1000000,checkedPlan='',cachedRules;const grants=new Map();
async function checkedRules(next){
  const gate=chrome.runtime.getURL('gate.html');
  // Video reviewers also have tab-level coverage. An unsupported review
  // shortcut must not invalidate the independently checked website policy.
  const mandatory=r=>r.id<FAST_ALLOW_ID&&(r.id<900||r.id>=1000);
  const supports=rules=>Promise.all(rules.map(async r=>{
    if(!r.condition.regexFilter)return true;
    const status=await chrome.declarativeNetRequest.isRegexSupported({regex:r.condition.regexFilter,
      isCaseSensitive:r.condition.isUrlFilterCaseSensitive??false,requireCapturing:r.action.type==='redirect'});
    return status.isSupported;
  }));
  let expected=navigationRules(next,gate),supported=await supports(expected);
  if(expected.some((r,i)=>mandatory(r)&&r.action.type==='redirect'&&!supported[i])){
    expected=navigationRules(next,gate,{universal:true});
    supported=await supports(expected);
  }
  return expected.filter((r,i)=>{
    if(!supported[i]&&mandatory(r))throw Error('浏览器不支持当前封锁规则');
    return supported[i];
  });
}
function serial(f){const run=operations.then(f);operations=run.catch(()=>{});return run;}
async function reconcileGrants(next){
  const actual=await chrome.declarativeNetRequest.getSessionRules();
  const retained=new Set();
  for(const [key,grant] of grants){
    const allowed=next && (!denies(planForVisit(grant.url,next),grant.url) && !reviewRequired(grant.url,next)
      || previewActive(grant.url,next));
    if(allowed && actual.some(rule=>rule.id===grant.id))retained.add(grant.id);
    else grants.delete(key);
  }
  const remove=actual.filter(rule=>!retained.has(rule.id)).map(rule=>rule.id);
  if(remove.length)await chrome.declarativeNetRequest.updateSessionRules({removeRuleIds:remove});
}
async function grantVisit(tabId,url,preview=false){
    const key=tabId+'|'+url;if(grants.has(key))return;
    const remove=[];if(grants.size>=256){const [k,grant]=grants.entries().next().value;grants.delete(k);remove.push(grant.id);}
    // Policy checks ignore fragments, but Chromium includes them when matching navigation rules.
    const id=nextGrant++;const rule={id,priority:2000,action:{type:'allow'},condition:{tabIds:[tabId],regexFilter:'^'+url.replace(/[.*+?^${}()|[\]\\]/g,'\\$&')+'(?:#.*)?$',isUrlFilterCaseSensitive:true,resourceTypes:preview?['main_frame']:['main_frame','sub_frame']}};
    await chrome.declarativeNetRequest.updateSessionRules({removeRuleIds:remove,addRules:[rule]});
    const readback=await chrome.declarativeNetRequest.getSessionRules();if(!readback.some(r=>normalized([r])===normalized([rule])))throw Error('页面放行规则读回失败');
    grants.set(key,{id,url});
}
async function init(){
  const saved=await chrome.storage.local.get('profileId');profileId=saved.profileId || crypto.randomUUID().replaceAll('-','');
  await chrome.storage.local.set({profileId});await recordedReviews();connect();
  void restoreTitles().catch(()=>{});
}
function connect(){
  if(port)return;
  localStudyEnabled=false;
  try {
    const connection=chrome.runtime.connectNative('com.aict.beta');port=connection;
    connection.onMessage.addListener(response=>{
      if(port!==connection)return;
      // The native host wakes the worker; the worker must collect a new sample.
      if(response.ok && response.code==='PULSE_REQUIRED'){requestPulse();return;}
      return serial(async()=>{
      if(port!==connection)return;
      try {
        if(response.ok && response.code==='UNINSTALLED'){
          const before=await chrome.declarativeNetRequest.getDynamicRules();await chrome.declarativeNetRequest.updateDynamicRules({removeRuleIds:before.map(r=>r.id)});
          await reconcileGrants(null);plan={groups:[],required:false};applied='';await chrome.management.uninstallSelf({showConfirmDialog:false});return;
        }
        if(!response.ok || !response.browserPlan)throw new Error(response.message || '后台没有返回计划');
        focusStatus=response.focus??null;
        studyCheckKey=response.studyCheckKey??null;
        studyReview=response.studyReview??null;
        if(studyReview?.title)remember(studyReview);
        if(studyReview?.title && !isYouTube(studyReview.key)){
          if(reviewRecords?.some(row=>row.key===studyReview.key &&
              (!row.metadata?.title||row.metadata.source==='link')))
            void fillMissing({[studyReview.key]:studyReview}).catch(()=>{});
        }
        studyViewingEnabled=response.studyViewingEnabled===true;
        liveStudyEnabled=response.liveStudyEnabled===true;
        localStudyEnabled=response.localStudyEnabled===true;
        const next=response.browserPlan;
        const changed=next.fingerprint!==applied;
        if(changed || Date.now()-lastReadback>5000){
          if(checkedPlan!==next.fingerprint || !cachedRules){cachedRules=await checkedRules(next);checkedPlan=next.fingerprint;}
          const expected=cachedRules,before=await chrome.declarativeNetRequest.getDynamicRules();if(port!==connection)return;
          if(changed)await reconcileGrants(next);
          if(normalized(before)!==normalized(expected))await chrome.declarativeNetRequest.updateDynamicRules({removeRuleIds:before.map(r=>r.id),addRules:expected});
          const actual=await chrome.declarativeNetRequest.getDynamicRules();
          if(normalized(actual)!==normalized(expected))throw new Error('声明式封锁规则读回不一致');
          if(port!==connection)return;
          plan=next;applied=next.fingerprint;lastReadback=Date.now();
          if(changed){urgent=true;retryUntil=performance.now()+2000;scheduleTabCheck();}
        }
        await chrome.action.setBadgeText({text:next.required?'保护':''});
        await recovery.recover(response.browserNetwork,plan,applied,chrome.tabs);
        if(continuation && response.focusContinued?.pauseUntilUtc===continuation.request.pauseUntilUtc)
          finishContinuation(response.focusContinued.accepted===true);
        if(response.browserNetwork?.restricted && performance.now()<retryUntil && !retryTimer){retryTimer=setTimeout(()=>{retryTimer=null;requestPulse();},150);}
      }catch(e){if(applied)urgent=true;applied='';await chrome.action.setBadgeText({text:'!'});console.error(e);}
      finally{if(port===connection){pending=false;if(urgent)queueMicrotask(()=>void pulse());}}
    });});
    connection.onDisconnect.addListener(()=>{void chrome.runtime.lastError;if(port!==connection)return;port=null;pending=false;focusStatus=null;studyCheckKey=null;studyReview=null;studyViewingEnabled=false;liveStudyEnabled=false;setTimeout(connect,1000);});
    pulse();
  }catch(e){port=null;pending=false;setTimeout(connect,1000);}
}
async function pulse(){
  if(!port){connect();return;}
  if(pending&&performance.now()-pendingSince>6000){const old=port;port=null;pending=false;try{old.disconnect();}catch{}setTimeout(connect,0);return;}
  if(pending || !profileId)return;urgent=false;const connection=port;pending=true;pendingSince=performance.now();
  try {
    const window=await chrome.windows.getLastFocused();
    const tabs=await chrome.tabs.query({active:true,lastFocusedWindow:true});
    const idle=await chrome.idle.queryState(60);
    let domain=null,url=null,studyNavigation=null,liveRoom=null,localStudyUrl=null;
    try {
      const u=new URL(tabs[0]?.url || '');
      if(['http:','https:'].includes(u.protocol) && !u.username && !u.password && u.href.length<=8192){
        domain=u.hostname;u.hash='';url=u.href;
        // Keep the verification token and return link out of activity records.
        if(studyChallenge(url,plan))url=u.origin+u.pathname;
        if(u.origin==='https://live.bilibili.com')liveRoom=/^\/(?:blanc\/)?(\d{1,18})\/?$/.exec(u.pathname)?.[1];
      }
      else if(localStudyEnabled && window.focused && u.protocol==='file:' && !u.host &&
              u.href.length<=8192 && tabs[0]?.status==='complete' && !tabs[0].pendingUrl){
        u.hash='';u.search='';
        localStudyUrl=u.href;
      }
      else if(u.href.split('#')[0]===chrome.runtime.getURL('gate.html')){
        const target=new URL(u.hash.slice(1));
        const youtube=youtubeVideoKey(target.href);
        if(plan.reviewYouTube&&youtube)studyNavigation='https://www.youtube.com/watch?v='+youtube.slice(3);
        else if(focusStatus&&studyKey(target.href))studyNavigation=target.origin+target.pathname;
      }
    }catch{}
    if(url && reviewRequired(url,plan)){
      const key=videoKey(url);
      if(isYouTube(key))studyNavigation='https://www.youtube.com/watch?v='+key.slice(3);
      else if(studyKey(url))studyNavigation=new URL(url).origin+new URL(url).pathname;
    }
    const activeTabId=Number.isInteger(tabs[0]?.id)?tabs[0].id:null;
    const activeStudyKey=(plan.reviewYouTube&&plan.useYouTubeStudyLabels&&url&&youtubeVideoKey(url))
      ||(plan.useStudyLabels&&url?(studyKey(url)??(liveStudyEnabled?liveKey(url):null)):null);
    const studyLabelKey=activeStudyKey&&activeTabId!==null&&window.focused
      && reviewRecords?.some(row=>row.key===activeStudyKey&&row.label==='Study')?activeStudyKey:null;
    let video=null,livePlaying=false;
    if(liveRoom && activeTabId!==null){
      try{
        const room=await chrome.tabs.sendMessage(activeTabId,{type:'aict-live-playback'},{frameId:0});
        livePlaying=room===liveRoom;
      }catch{}
    }else if(focusStatus && window.focused && activeTabId!==null && (domain==='bilibili.com' || domain?.endsWith('.bilibili.com'))){
      try{
        const snapshot=await chrome.tabs.sendMessage(activeTabId,{type:'aict-focus-snapshot',
          suppressPreview:focusStatus.mode==='Intervene',endsUtc:focusStatus.endsUtc},{frameId:0});
        if(snapshot?.key){
          video={tabId:activeTabId,key:snapshot.key,title:snapshot.title,description:snapshot.description,tags:snapshot.tags,playing:snapshot.playing===true};
          if(snapshot.key===studyKey(url) && (await recordedReviews()).some(row=>row.key===snapshot.key && row.label==='Mixed'))
            video.markedMixed=true;
        }
      }catch{}
    }
    let studyViewing=false;
    const viewingKey=studyViewingEnabled && window.focused && activeTabId!==null && url ? videoKey(url) : null;
    if(isLive(viewingKey)){
      studyViewing=livePlaying && liveStudyEnabled && studyLabelKey===viewingKey;
    }else if(viewingKey && reviewRecords?.some(row=>row.key===viewingKey && row.label==='Study')){
      try{
        const playing=await chrome.tabs.sendMessage(activeTabId,{type:'aict-study-playback',url},{frameId:0});
        studyViewing=playing===true && reviewRecords.some(row=>row.key===viewingKey && row.label==='Study');
      }catch{}
    }
    if(port!==connection)return;
    const expectedGate=continuation&&chrome.runtime.getURL('gate.html')+'#'+continuation.request.url;
    const resume=continuation?.tabId===activeTabId && window.focused && tabs[0]?.url===expectedGate?continuation.request:null;
    connection.postMessage({browser:'Edge',profileId,appliedPlan:applied,focused:!!window.focused,idle:idle!=='active',
      domain,url,activeTabId,video,focusVersion:8,patternVersion:1,transportVersion:1,blockedDomain:attemptedDomain,
      ...(livePlaying?{livePlaying:true}:{}),
      ...(studyLabelKey?{studyLabelKey}:{}),
      ...(studyViewing?{studyViewing:true}:{}),
      ...(localStudyUrl && activeTabId!==null?{localStudyUrl}:{}),
      ...(resume?{continueFocus:resume}:{}),
      ...(studyNavigation?{studyNavigation}:{})});
    attemptedDomain=null;
  }catch(e){if(port===connection)pending=false;}
}
const redirecting=new Map();
async function protect(tab){
  try {const u=new URL(tab.url || '');if(!['http:','https:'].includes(u.protocol)||!Number.isInteger(tab.id))return;
    if(!port||!applied||!denies(planForVisit(u.href,plan),u.href)&&!reviewRequired(u.href,plan))return;
    const latest=await chrome.tabs.get(tab.id);
    if(!port||!applied||latest.url!==tab.url||latest.pendingUrl&&latest.pendingUrl!==latest.url)return;
    if(beginPreview(u.href,tab.id))return;
    const visitPlan=planForVisit(u.href,plan);
    const denied=denies(visitPlan,u.href);
    if(!denied&&!reviewRequired(u.href,plan))return;
    if(denied)attemptedDomain=u.hostname;
    await redirectToGate(tab);
  }catch{}
}
async function redirectToGate(tab){
  const latest=await chrome.tabs.get(tab.id).catch(()=>null);
  if(!latest||latest.url!==tab.url||latest.pendingUrl&&latest.pendingUrl!==latest.url)return;
  if(redirecting.get(tab.id)===tab.url)return;
  redirecting.set(tab.id,tab.url);
  try{await chrome.tabs.update(tab.id,{url:chrome.runtime.getURL('gate.html#'+tab.url)});}
  finally{if(redirecting.get(tab.id)===tab.url)redirecting.delete(tab.id);}
}
async function blockExistingTabs(){for(const tab of await chrome.tabs.query({}))await protect(tab);}
let tabCheck;
function scheduleTabCheck(){
  if(tabCheck!==undefined)return;
  // Give a superseded plan a chance to arrive before interrupting an already
  // open page. Declarative rules are installed before this deferred sweep.
  tabCheck=setTimeout(()=>{tabCheck=undefined;void blockExistingTabs().catch(console.error);},600);
}
chrome.tabs.onUpdated.addListener((id,change,tab)=>{if(change.url){recovery.navigated(id,change.url);void protect({...tab,url:change.url});if((focusStatus||plan.reviewYouTube)&&tab.active)requestPulse();}});
chrome.tabs.onRemoved?.addListener(id=>{recovery.forget(id);reviewTabs.delete(id);});
function requestPulse(){urgent=true;void pulse();}
chrome.windows.onFocusChanged?.addListener(requestPulse);
chrome.tabs.onActivated?.addListener(requestPulse);
chrome.webNavigation?.onErrorOccurred.addListener(e=>{recovery.error(e);requestPulse();});
chrome.webNavigation?.onCompleted.addListener(e=>{if(e.frameId===0)recovery.forget(e.tabId);});
chrome.webNavigation?.onHistoryStateUpdated?.addListener(e=>{
  if(e.frameId!==0||!reviewEnabled(videoKey(e.url)))return;
  void chrome.tabs.get(e.tabId).then(tab=>{if(tab.url===e.url)return protect(tab);}).catch(()=>{});
});
// Called inside the serialized review queue. Keep automatic decisions from
// evicting the manual examples used by the local model.
async function saveReview(records,entry){
  const samePool=row=>bucket(row.key)===bucket(entry.key)&&!!row.automatic===!!entry.automatic;
  const others=records.filter(row=>row.key!==entry.key);
  const next=[...others.filter(row=>!samePool(row)),
    ...[...others.filter(samePool),entry].slice(entry.automatic?-200:-500)];
  await chrome.storage.local.set({[reviewStorageKey]:next});
  reviewRecords=next;
}
async function changeLabel({key,previous,label}){
  const records=await recordedReviews();
  const index=records.findIndex(row=>row.key===key);
  if(index<0 || records[index].label!==previous)return {saved:false,stale:true};
  if(previous===label)return {saved:true};
  const row=records[index];
  const updated={...row,label,initialLabel:row.initialLabel??previous,editedUtc:new Date().toISOString()};
  if(row.automatic){
    delete updated.automatic;
    updated.wasAutomatic=true;
  }
  await saveReview(records,updated);
  requestPulse();
  // Old Study grants can outlive a label change even when the policy hasn't changed.
  try{
    await reconcileGrants(plan);
    const tabs=await chrome.tabs.query({});
    for(const tab of tabs)if(videoKey(tab.url)===key||
      tab.url?.startsWith('https://www.google.com/sorry/index?'))await protect(tab);
    return {saved:true};
  }catch{
    applied='';checkedPlan='';requestPulse();
    return {saved:true,pending:true};
  }
}
function focusReturn(url){
  const guard=plan.groups.find(g=>g.id==='4bf12943-7945-4252-88f0-82242cfcd1ce');
  if(!focusStatus?.returnUrl || !guard || !denies({groups:[guard]},url))return {};
  try{
    const task=new URL(focusStatus.returnUrl);
    if(['https:','http:'].includes(task.protocol) && !task.username && !task.password)return {returnUrl:task.href};
  }catch{}
  return {};
}
chrome.runtime.onMessage.addListener((message,sender,reply)=>{
  if(message?.type==='aict-change-label'){
    if(sender.id!==chrome.runtime.id || sender.url!==chrome.runtime.getURL('reviews.html') ||
       !labels.includes(message.label) || !labels.includes(message.previous) ||
       typeof message.key!=='string'){reply({saved:false});return false;}
    serial(()=>changeLabel(message)).then(reply,()=>reply({saved:false}));
    return true;
  }
  if(message?.type==='aict-card-title'){
    if(sender.id===chrome.runtime.id && sender.frameId===0 && plan.reviewBilibili &&
        /^https:\/\/(?:[a-z0-9-]+\.)*bilibili\.com\//i.test(sender.url??'') &&
        typeof message.key==='string' && !hint(message.key))
      remember(/^live:[0-9]{1,18}$/.test(message.key)&&typeof message.title==='string'
        ?{key:message.key,title:message.title.slice(0,250),tags:[],baseline:'Unknown',source:'link'}
        :suggestion(message.key,message.title));
    return false;
  }
  if(message?.type==='aict-continue-focus'){
    const prefix=chrome.runtime.getURL('gate.html')+'#';
    const address=sender.url??'';
    const url=address.startsWith(prefix)?address.slice(prefix.length):'';
    if(continuation || !port || !applied || sender.id!==chrome.runtime.id || sender.frameId!==0
        || !Number.isInteger(sender.tab?.id) || !/^https?:\/\//i.test(url)
        || typeof message.pauseUntilUtc!=='string' || pauseFor(url)!==message.pauseUntilUtc){
      reply({accepted:false});return false;
    }
    continuation={tabId:sender.tab.id,request:{url,pauseUntilUtc:message.pauseUntilUtc},reply,
      timer:setTimeout(()=>finishContinuation(false),7000)};
    requestPulse();
    return true;
  }
  if(message?.type==='aict-video-label'){
    const address=sender.url??'';
    if(sender.id!==chrome.runtime.id || sender.frameId!==0 || !labels.includes(message.label)
        || address.split('#')[0]!==chrome.runtime.getURL('gate.html')){reply({saved:false});return false;}
    const key=videoKey(address.slice(address.indexOf('#')+1));
    serial(async()=>{
      if(key!==message.key || !reviewEnabled(key))return {saved:false};
      const shown=reviewTabs.get(sender.tab?.id);
      if(shown?.key!==key || !shown.report)return {saved:false};
      const records=await recordedReviews();
      const existing=records.find(row=>row.key===key);
      if(existing?.automatic && message.label!==existing.label)
        return changeLabel({key,previous:existing.label,label:message.label});
      if(existing)return {saved:true};
      const entry={key,atUtc:new Date().toISOString(),label:message.label,metadata:hint(key)??shown.metadata,
        predictions:shown.report.predictions,task:isYouTube(key)?null:focusStatus?.task||null};
      await saveReview(records,entry);
      return {saved:true};
    }).then(reply,()=>reply({saved:false}));
    return true;
  }
  if(message?.type==='block-status' && typeof message.domain==='string' && sender.url?.split('#')[0]===chrome.runtime.getURL('blocked.html')){const known=!!port && !!applied;reply({known,blocked:denies(plan,message.domain),reasons:known?blockingReasons(plan,message.domain):[],...(known?focusReturn(message.domain):{})});return false;}
  if(message?.type!=='gate' || typeof message.url!=='string' || sender.url?.split('#')[0]!==chrome.runtime.getURL('gate.html') || !Number.isInteger(sender.tab?.id))return false;
  serial(async()=>{
    const u=new URL(message.url);if(!['http:','https:'].includes(u.protocol)||u.username||u.password||u.href.length>8192)throw Error('网址格式无效');
    const target=u.href;u.hash='';
    if(!port||!applied)return {known:false};
    if(message.preview===true && beginPreview(target,sender.tab.id)){
      await grantVisit(sender.tab.id,u.href,true);
      return {known:true,blocked:false,url:target,preview:true};
    }
    const video=videoKey(u.href);
    const metadata=currentMetadata(video);
    const records=reviewEnabled(video)?await recordedReviews():[];
    const recordIndex=records.findIndex(row=>row.key===video);
    let previous=records[recordIndex];
    if(metadata?.title && previous && metadata.source!=='link' &&
       (previous.metadata?.title!==metadata.title || previous.metadata?.source==='link')){
      const next=records.slice();
      next[recordIndex]={...previous,metadata};
      try{
        await chrome.storage.local.set({[reviewStorageKey]:next});
        reviewRecords=next;
      }catch{}
    }
    const title=videoTitleFor(metadata?.title?metadata:previous?.metadata);
    if(reviewEnabled(video)){
      if(!previous){
        let shown=reviewTabs.get(sender.tab.id);
        if(shown?.key!==video){
          shown={key:video,started:Date.now()};
          reviewTabs.set(sender.tab.id,shown);
        }
        if(!shown.report){
          requestPulse();
          if(!isLive(video) && (!metadata || metadata.source==='link'))scheduleLookup(video);
        }
        if(!shown.report || (metadata?.title && (!shown.metadata?.title || shown.metadata.source && !metadata.source ||
            shown.metadata.source==='link' && metadata.source!=='link'))){
          shown.metadata=metadata;
          shown.report=reportFor(video,metadata,records);
        }
        if(studyLabelsEnabled(video,plan))
          previous=await saveAutomaticStudy(video,shown.metadata,shown.report,records).catch(()=>null);
        if(!previous)return {known:true,reviewRequired:true,key:video,review:{...shown.report,metadata:shown.metadata},
          updating:!isLive(video) && Date.now()-shown.started<5500 && (!shown.metadata?.title || shown.metadata.source==='link'),...title};
        // Continue through the normal gate, including overlapping restrictions.
      }
    }
    const visitPlan=planForVisit(u.href,plan);
    if(denies(visitPlan,u.href)){
      attemptedDomain=u.hostname;
      if(video && video===studyCheckKey)return {known:true,checkingStudy:true,blocked:true,...title};
      return {known:true,blocked:true,reasons:blockingReasons(visitPlan,u.href),pauseUntilUtc:pauseFor(u.href,visitPlan),...focusReturn(u.href),...title};
    }
    const labeledException=visitPlan!==plan&&denies(plan,u.href);
    const searchedMixedApproved=labeledException&&previous?.label==='Mixed';
    const studyApproved=!!video&&(plan.groups.some(g=>g.studyVideos?.includes(video))||labeledException&&previous?.label==='Study');
    await grantVisit(sender.tab.id,u.href);
    return {known:true,blocked:false,url:target,studyApproved,searchedMixedApproved};
  }).then(reply,e=>{applied='';console.error(e);reply({known:false});});return true;
});
chrome.alarms.create('bridge-retry',{periodInMinutes:0.5});chrome.alarms.onAlarm.addListener(()=>{connect();void pulse();});
setInterval(pulse,1000);void init();
