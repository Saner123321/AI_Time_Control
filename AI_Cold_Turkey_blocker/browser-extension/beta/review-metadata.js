import {studyKey} from './rules.js';

const bv=/^BV[A-Za-z0-9]{10}$/;
function clean(value,limit=250){
  return typeof value==='string'?value.replace(/[\u0000-\u001f\u007f]/g,' ').trim().slice(0,limit):'';
}
function decode(value){
  return value.replace(/&(amp|lt|gt|quot|apos|#39|#x27);/gi,(_,code)=>
    ({amp:'&',lt:'<',gt:'>',quot:'"',apos:"'",'#39':"'",'#x27':"'"})[code.toLowerCase()]);
}
export function suggestion(key,title,tags=[],source='link'){
  title=clean(title);
  if(!bv.test(key)||!title||!Array.isArray(tags))return null;
  return {key,title,titles:[title],tags:[...new Set(tags.slice(0,20).map(t=>clean(t,60)).filter(Boolean))],
    source,baseline:'Unknown'};
}

// Parse only bounded public head metadata, without executing page markup or following links.
export function publicVideo(key,html){
  const tags=[];
  let title='',address='',canonical='';
  for(const [element] of html.slice(0,131072).matchAll(/<(?:meta|link)\s[^>]{1,4096}>/gi)){
    const a=Object.create(null);
    for(const [,name,,value] of element.matchAll(/\s([\w:-]+)\s*=\s*(["'])(.*?)\2/gs))
      a[name.toLowerCase()]=decode(value);
    if(a.rel==='canonical')canonical=a.href;
    if(a.property==='og:url')address=a.content;
    if(a.property==='og:title')title=a.content;
    if(a.property==='video:tag')tags.push(a.content);
  }
  const matches=url=>url && studyKey(url.startsWith('//')?'https:'+url:url)===key;
  if(!matches(address)||!matches(canonical))return null;
  return suggestion(key,title?.replace(/[_\-\s]*哔哩哔哩(?:_bilibili)?$/i,''),tags,'public-page');
}

let cooldown=0;
export async function fetchPublicVideo(key){
  if(!bv.test(key)||Date.now()<cooldown)return null;
  const response=await fetch('https://www.bilibili.com/video/'+key+'/',{
    credentials:'omit',redirect:'error',referrerPolicy:'no-referrer',signal:AbortSignal.timeout(4500)
  });
  if([403,412,429].includes(response.status))cooldown=Date.now()+60000;
  if(!response.ok||!response.body)return null;
  const reader=response.body.getReader(),decoder=new TextDecoder();
  let html='';
  try{
    while(html.length<131072){
      const {done,value}=await reader.read();
      if(done)break;
      html+=decoder.decode(value,{stream:true});
      if(/<\/head\s*>/i.test(html))break;
    }
    return publicVideo(key,html);
  }finally{await reader.cancel().catch(()=>{});}
}

// Import only matching entries from an optional, profile-bound local repair file.
// Never import labels, predictions, tasks, new records or authorization decisions.
export async function readRepair(profileId,bytes){
  if(!/^[a-f0-9]{32}$/.test(profileId)||bytes.length>1024*1024)return {};
  const digest=await crypto.subtle.digest('SHA-256',new TextEncoder().encode('aict-title-repair-v1:'+profileId));
  const key=await crypto.subtle.importKey('raw',digest,'AES-GCM',false,['decrypt']);
  const data=await crypto.subtle.decrypt({name:'AES-GCM',iv:bytes.slice(0,12)},key,bytes.slice(12));
  return JSON.parse(new TextDecoder().decode(data));
}
export function supplement(records,updates){
  let changed=false;
  const next=records.map(row=>{
    const info=updates[row.key];
    if(!info || info.key!==row.key || !bv.test(row.key))return row;
    if(row.metadata?.title && row.metadata.source!=='link')return row;
    const metadata=suggestion(row.key,info.title,info.tags,info.source);
    if(!metadata || metadata.source==='link' && row.metadata?.title)return row;
    changed=true;
    return {...row,metadata};
  });
  return changed?next:records;
}
