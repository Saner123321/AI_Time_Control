import {studyKey,liveKey,youtubeVideoKey} from './rules.js';

const names={Study:'学习',Entertainment:'娱乐',Mixed:'都有',Unknown:'说不准'};
const el=id=>document.getElementById(id);
const site=row=>row.key.startsWith('live:')?'B 站直播':row.key.startsWith('yt:')?'YouTube':'B 站';
const title=row=>row.metadata?.title || row.metadata?.titles?.[0] || row.key;
let rows=[],current,selected,busy=false,limit=40;

function tabKey(url=''){
  const gate=chrome.runtime.getURL('gate.html')+'#';
  const blocked=chrome.runtime.getURL('blocked.html')+'#';
  if(url.startsWith(gate))url=url.slice(gate.length);
  if(url.startsWith(blocked)){
    try{url=decodeURIComponent(url.slice(blocked.length));}catch{return null;}
  }
  return studyKey(url)??liveKey(url)??youtubeVideoKey(url);
}

function show(row,notice){
  selected=row;
  el('back').hidden=!current || row===current;
  el('which').textContent=row?(row===current?'当前视频':'历史视频')+' · '+site(row)+' · '+row.key:'当前标签页';
  el('title').textContent=row?title(row):'请从下方选择已分类的视频';
  el('choices').replaceChildren();
  if(row)for(const [value,name] of Object.entries(names)){
    const button=document.createElement('button');
    button.textContent=name;
    button.setAttribute('aria-pressed',String(value===row.label));
    button.disabled=value===row.label;
    button.onclick=()=>save(row,value);
    el('choices').append(button);
  }
  el('status').textContent=notice??(row?(row.automatic?'模型已自动标为「学习」，点击其他分类即可纠正。':'点击新分类即保存。已结算的奖励不变。'):'此处可修改本浏览器保存的 B 站和 YouTube 分类。');
  renderList();
}

async function save(row,label){
  if(busy)return;
  busy=true;
  el('status').textContent='正在保存…';
  try{
    const result=await chrome.runtime.sendMessage({type:'aict-change-label',key:row.key,previous:row.label,label});
    if(result?.stale){await load(row.key,'记录已更新，请重新选择。');return;}
    if(!result?.saved)throw Error();
    row.label=label;
    delete row.automatic;
    show(row,'已改为「'+names[label]+'」。'+(result.pending?'正在重新核对规则。':'已结算的奖励不变。'));
  }catch{el('status').textContent='未能确认保存结果，请重新打开插件查看。';}
  finally{busy=false;}
}

function renderList(){
  const term=el('search').value.trim().toLowerCase();
  const matches=rows.filter(row=>[title(row),row.key,names[row.label],site(row)].join(' ').toLowerCase().includes(term));
  el('count').textContent=matches.length+' 条';
  el('empty').hidden=matches.length!==0;
  const list=el('list');
  list.replaceChildren();
  for(const row of matches.slice(0,limit)){
    const li=document.createElement('li'),button=document.createElement('button');
    const text=document.createElement('span'),badge=document.createElement('b');
    text.textContent=title(row);
    badge.textContent=(row.automatic?'自动 · ':'')+names[row.label];
    button.title=site(row)+' · '+row.key+' · '+title(row);
    button.setAttribute('aria-current',String(selected===row));
    button.append(text,badge);
    button.onclick=()=>{if(!busy)show(row);};
    li.append(button);list.append(li);
  }
  if(matches.length>limit){
    const li=document.createElement('li'),more=document.createElement('button');
    more.textContent='显示更多';
    more.onclick=()=>{limit+=40;renderList();};
    li.append(more);list.append(li);
  }
}

async function load(key,notice){
  const [[tab],saved]=await Promise.all([chrome.tabs.query({active:true,currentWindow:true}),
    chrome.storage.local.get('aictVideoReviews')]);
  rows=(saved.aictVideoReviews??[]).filter(row=>row?.key && Object.hasOwn(names,row.label))
    .sort((a,b)=>String(b.editedUtc??b.atUtc).localeCompare(String(a.editedUtc??a.atUtc)));
  const active=tabKey(tab?.url);
  current=rows.find(row=>row.key===active);
  show(rows.find(row=>row.key===key)??current,notice);
}
el('search').oninput=()=>{limit=40;el('list').scrollTop=0;renderList();};
el('back').onclick=()=>{if(!busy)show(current);};
load().catch(()=>{el('which').textContent='读取失败，请重新打开插件。';});
