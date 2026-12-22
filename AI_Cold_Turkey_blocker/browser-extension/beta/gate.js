// Requested URLs stay in tab fragments and session rules, never in local storage.
import {renderReasons} from './reasons.js';
const QUICK_RELEASE_MS=5000;
let checking=false,blockedSince=null,continuing=false,pauseUntilUtc=null;
let reviewKey,reviewTitle,reviewSource,updateTimer;
let slow=setTimeout(()=>{document.documentElement.dataset.state='waiting';},180);
function show(state){clearTimeout(slow);document.documentElement.dataset.state=state;}
const choices={Study:'学习',Entertainment:'娱乐',Mixed:'都有',Unknown:'说不准'};
function setVideoTitle(title){
  const label=document.getElementById('video-title');
  label.textContent=title;
  label.hidden=!title;
  document.title=title?'专注计划 · '+title:'专注计划 · 确认网址';
}
function renderReview(key,review){
  const section=document.getElementById('video-review');
  section.hidden=false;
  const title=review.metadata?.title;
  const source=review.metadata?.source;
  if(reviewKey===key && reviewTitle===title && reviewSource===source)return;
  const sameVideo=reviewKey===key;
  reviewKey=key;reviewSource=source;
  reviewTitle=title;
  const scores=document.getElementById('review-scores');
  scores.replaceChildren();
  for(const [model,name] of [['rules','现有规则'],['similar','本机模型 v2']]){
    const row=document.createElement('tr');
    const score=review.metrics[model];
    const result=score.decided
      ? Math.round(score.correct*100/score.decided)+'%（'+score.correct+'/'+score.decided+'）'
      : '暂无可比较预测';
    const label=review.predictions[model];
    let prediction=choices[label]??choices.Unknown;
    if(model==='rules' && label==='Unknown')prediction='未命中';
    if(model==='similar' && review.predictions.tentative)prediction='倾向'+prediction;
    for(const value of [name,prediction,
      result+' · 已判断 '+score.decided+'/'+score.total]){
      const cell=document.createElement('td');cell.textContent=value;row.append(cell);
    }
    scores.append(row);
  }
  const hints=review.metrics.tentative;
  const extra=hints?.decided ? '倾向建议历史一致 '+hints.correct+'/'+hints.decided+'。' : '';
  document.getElementById('review-note').textContent=(review.reason?review.reason+'。':'')+
    '模型明确判为学习时会自动进入，之后可点插件纠正。'+extra;
  if(sameVideo)return; // Keep the buttons stable while the title arrives.
  const buttons=document.getElementById('review-choices'),notice=document.getElementById('review-notice');
  buttons.replaceChildren();notice.textContent='';
  for(const [label,name] of Object.entries(choices)){
    const button=document.createElement('button');
    button.type='button';button.textContent=name;
    button.addEventListener('click',async event=>{
      if(!event.isTrusted || key!==reviewKey)return;
      for(const old of buttons.children)old.disabled=true;
      const address=location.hash;
      try{
        const result=await chrome.runtime.sendMessage({type:'aict-video-label',key,label});
        if(address!==location.hash)return;
        if(result?.saved){notice.textContent='已记下你的判断，正在确认是否可以进入。';void check();return;}
      }catch{}
      notice.textContent='没有保存成功，请再点一次。';
      for(const old of buttons.children)old.disabled=false;
    });
    buttons.append(button);
  }
}
async function check(){if(checking)return;checking=true;try{
  const requested=location.hash,u=new URL(requested.slice(1));if(!['http:','https:'].includes(u.protocol)||u.username||u.password)throw Error('仅支持 HTTP(S) 网址');
  document.getElementById('target').textContent=u.hostname+u.pathname;
  const s=await chrome.runtime.sendMessage({type:'gate',url:u.href,preview:true});
  if(location.hash!==requested)return;
  if(typeof s?.videoTitle==='string'&&s.videoTitle)setVideoTitle(s.videoTitle);
  pauseUntilUtc=s?.known && s.blocked ? s.pauseUntilUtc??null : null;
  const continueButton=document.getElementById('continue-focus');
  continueButton.hidden=!pauseUntilUtc;continueButton.disabled=continuing;
  const review=document.getElementById('video-review');
  if(!s?.reviewRequired)review.hidden=true;
  const back=document.getElementById('return-task');
  if(back){back.hidden=!s?.returnUrl || !s.blocked;if(!back.hidden)back.href=s.returnUrl;}
  if(s?.reviewRequired){
    // Use the existing first-paint grace period for a single early metadata
    // retry. Slow lookups never hold the controls beyond that first retry.
    if(s.updating && !s.review.metadata?.title && reviewKey!==s.key &&
        document.documentElement.dataset.state==='checking' && !updateTimer){
      updateTimer=setTimeout(()=>{if(location.hash===requested)void check();},100);
      return;
    }
    document.getElementById('retry').hidden=true;
    renderReasons(document.getElementById('reasons'),[]);
    const live=s.key.startsWith('live:');
    document.getElementById('heading').textContent=live?'这个直播间属于哪一类？':'这条视频属于哪一类？';
    document.getElementById('state').textContent=live?'按房间号 '+s.key.slice(5)+' 记住分类，之后可点插件修改。':s.updating?'可以直接选择，视频资料正在后台补齐。':'选择后按现有规则进入。';
    clearTimeout(updateTimer);
    if(s.updating)updateTimer=setTimeout(()=>{if(location.hash===requested && !review.hidden)void check();},250);
    renderReview(s.key,s.review);show('review');return;
  }
  if(s?.reviewPending){
    document.getElementById('retry').hidden=true;
    document.getElementById('heading').textContent='正在判断这条视频…';
    document.getElementById('state').textContent='正在读取视频的公开资料。';
    renderReasons(document.getElementById('reasons'),[]);show('waiting');return;
  }
  if(!s?.known){renderReasons(document.getElementById('reasons'),[]);document.getElementById('state').textContent='组件尚未确认规则，暂不访问目标网站；请在软件中检查连接状态。';show('waiting');return;}
  if(s.checkingStudy){
    document.getElementById('retry').hidden=true;
    renderReasons(document.getElementById('reasons'),[]);
    document.getElementById('heading').textContent='正在核对视频内容…';
    document.getElementById('state').textContent='正在读取视频的公开资料。';
    show('waiting');return;
  }
  renderReasons(document.getElementById('reasons'),s.blocked?s.reasons:[]);
  if(s.blocked){
    blockedSince??=performance.now();
    document.getElementById('heading').textContent=pauseUntilUtc?'要继续观看吗？':'当前页面受到专注计划保护';
    document.getElementById('state').textContent=pauseUntilUtc?'刚才的观看可能偏离了当前任务。继续观看会照常使用剩余额度。':'下列任一条件仍要求封锁时，页面都会继续受限。例外只影响所属规则。';
    show('blocked');return;
  }
  const retry=document.getElementById('retry');retry.href=s.url;retry.hidden=false;
  if(blockedSince===null||performance.now()-blockedSince<=QUICK_RELEASE_MS||s.preview||s.studyApproved||s.searchedMixedApproved){show('checking');location.replace(s.url);return;}
  document.getElementById('heading').textContent='当前页面已允许访问';document.getElementById('state').textContent='当前规则允许访问。';show('released');
}catch{document.getElementById('state').textContent='无法确认网址。请在专注计划中查看浏览器组件状态。';show('waiting');}finally{checking=false;}}
document.getElementById('continue-focus').onclick=async event=>{
  if(!event.isTrusted || !pauseUntilUtc || continuing)return;
  const button=event.currentTarget,original=location.hash;
  continuing=true;button.disabled=true;
  try{
    const response=await chrome.runtime.sendMessage({type:'aict-continue-focus',pauseUntilUtc});
    if(location.hash===original && response?.accepted)blockedSince=null;
  }catch{}
  finally{continuing=false;button.disabled=false;void check();}
};
addEventListener('hashchange',()=>{blockedSince=null;pauseUntilUtc=null;reviewKey=null;clearTimeout(updateTimer);updateTimer=null;setVideoTitle('');document.documentElement.dataset.state='checking';document.getElementById('retry').hidden=true;document.getElementById('video-review').hidden=true;document.getElementById('continue-focus').hidden=true;clearTimeout(slow);slow=setTimeout(()=>show('waiting'),180);void check();});
void check();setInterval(check,1500);
