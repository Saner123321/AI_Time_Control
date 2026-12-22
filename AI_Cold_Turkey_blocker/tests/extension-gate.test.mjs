import {test} from 'node:test';
import assert from 'node:assert/strict';
test('permitted fallback navigation leaves immediately without painting a permission card',async()=>{
  const keys=['document','location','chrome','addEventListener','setInterval','setTimeout','clearTimeout'];const saved=Object.fromEntries(keys.map(k=>[k,globalThis[k]]));
  const nodes=new Map();const node=()=>({hidden:true,textContent:'',href:'',replaceChildren(){},append(){}});
  const root={dataset:{state:'checking'}},target='https://example.com/lesson';let replaced='',cancelled=0,timer;
  globalThis.document={documentElement:root,getElementById:id=>{if(!nodes.has(id))nodes.set(id,node());return nodes.get(id);},createElement:node};
  globalThis.location={hash:'#'+target,replace:url=>replaced=url};
  globalThis.chrome={runtime:{sendMessage:async()=>({known:true,blocked:false,url:target})}};
  globalThis.setTimeout=f=>{timer=f;return 9;};globalThis.clearTimeout=id=>{if(id===9)cancelled++;};globalThis.setInterval=()=>1;globalThis.addEventListener=()=>{};
  try{
    await import('../browser-extension/beta/gate.js?paint-test');await new Promise(r=>setImmediate(r));
    assert.equal(replaced,target);assert.equal(root.dataset.state,'checking');assert.ok(cancelled);assert.equal(nodes.get('state')?.textContent||'','');assert.equal(typeof timer,'function');
  }finally{for(const k of keys){if(saved[k]===undefined)delete globalThis[k];else globalThis[k]=saved[k];}}
});

test('an early automatic study decision navigates without displaying the choices',async()=>{
  const saved={};
  const root={dataset:{state:'checking'}},target='https://www.youtube.com/watch?v=M7lc1UVf-VE';
  const nodes=new Map();
  let retry,replaced,calls=0;
  const mocks={
    document:{documentElement:root,getElementById:id=>{
      if(!nodes.has(id))nodes.set(id,{hidden:true,replaceChildren(){}});
      return nodes.get(id);
    }},
    location:{hash:'#'+target,replace:url=>replaced=url},
    chrome:{runtime:{sendMessage:async()=>++calls===1
      ?{known:true,reviewRequired:true,key:'yt:M7lc1UVf-VE',updating:true,review:{}}
      :{known:true,blocked:false,studyApproved:true,url:target}}},
    setTimeout:(f,ms)=>{if(ms===100)retry=f;return 1;},setInterval:()=>1,clearTimeout:()=>{},addEventListener:()=>{}
  };
  for(const [k,v] of Object.entries(mocks)){saved[k]=globalThis[k];globalThis[k]=v;}
  try{
    await import('../browser-extension/beta/gate.js?auto-study');
    await new Promise(r=>setImmediate(r));
    assert.equal(root.dataset.state,'checking');
    retry();
    await new Promise(r=>setImmediate(r));
    assert.equal(replaced,target);
    assert.equal(nodes.has('review-choices'),false);
  }finally{for(const [k,v] of Object.entries(saved)){if(v===undefined)delete globalThis[k];else globalThis[k]=v;}}
});

test('a short-lived block returns automatically while a sustained block leaves an explicit open link',async()=>{
  const keys=['document','location','chrome','addEventListener','setInterval','setTimeout','clearTimeout','performance'];
  const saved=Object.fromEntries(keys.map(key=>[key,globalThis[key]]));
  const nodes=new Map(),root={dataset:{}},target='https://example.com/stream';
  let blocked=true,now=1000,poll,replaced,hashChanged;
  globalThis.document={documentElement:root,getElementById:id=>{
    if(!nodes.has(id))nodes.set(id,{hidden:true,replaceChildren(){},textContent:''});return nodes.get(id);
  }};
  globalThis.location={hash:'#'+target,replace:url=>{replaced=url;}};
  globalThis.chrome={runtime:{sendMessage:async()=>({known:true,blocked,url:target,reasons:[]})}};
  globalThis.performance={now:()=>now};
  globalThis.setInterval=fn=>{poll=fn;return 1;};
  globalThis.setTimeout=()=>1;
  globalThis.clearTimeout=()=>{};
  globalThis.addEventListener=(name,fn)=>{if(name==='hashchange')hashChanged=fn;};
  const flush=()=>new Promise(resolve=>setImmediate(resolve));
  try{
    await import('../browser-extension/beta/gate.js?quick-release');await flush();
    assert.equal(root.dataset.state,'blocked');assert.equal(replaced,undefined);
    now=2499;blocked=false;await poll();assert.equal(replaced,target);
    assert.equal(root.dataset.state,'checking');
    replaced=undefined;blocked=true;hashChanged();await flush();
    now=8000;blocked=false;await poll();
    assert.equal(replaced,undefined);assert.equal(root.dataset.state,'released');
    assert.equal(nodes.get('retry').href,target);
  }finally{for(const key of keys){if(saved[key]===undefined)delete globalThis[key];else globalThis[key]=saved[key];}}
});

test('video confirmation shows both predictions before accepting one click and then continues',async()=>{
  const keys=['document','location','chrome','addEventListener','setInterval','setTimeout','clearTimeout'];
  const saved=Object.fromEntries(keys.map(k=>[k,globalThis[k]]));
  const nodes=new Map();
  const node=()=>({hidden:true,textContent:'',children:[],replaceChildren(){this.children=[];},
    append(child){this.children.push(child);},addEventListener(type,fn){this[type]=fn;}});
  const root={dataset:{state:'checking'}};
  const key='BV12o8nzfEHF',url='https://www.bilibili.com/video/'+key;
  let marked=false,replaced=null;
  const messages=[];
  const labelReport={known:true,reviewRequired:true,key,videoTitle:'机器人演示',review:{
    metadata:{titles:['机器人演示']},predictions:{rules:'Study',similar:'Unknown'},
    metrics:{rules:{correct:2,decided:3,total:4},similar:{correct:0,decided:0,total:4}}
  }};
  globalThis.document={documentElement:root,getElementById:id=>{if(!nodes.has(id))nodes.set(id,node());return nodes.get(id);},createElement:node};
  globalThis.location={hash:'#'+url,replace:next=>replaced=next};
  globalThis.chrome={runtime:{sendMessage:async message=>{
    messages.push(message);
    if(message.type==='aict-video-label'){marked=true;return {saved:true};}
    return marked?{known:true,blocked:false,url}:labelReport;
  }}};
  globalThis.setInterval=globalThis.setTimeout=()=>1;
  globalThis.clearTimeout=globalThis.addEventListener=()=>{};
  try{
    await import('../browser-extension/beta/gate.js?review-click');
    await new Promise(resolve=>setImmediate(resolve));
    assert.equal(replaced,null);
    assert.equal(root.dataset.state,'review');
    assert.equal(nodes.get('video-title').textContent,'机器人演示');
    assert.equal(nodes.get('video-title').hidden,false);
    const rows=nodes.get('review-scores').children;
    assert.equal(rows.length,2);
    assert.match(rows[0].children[2].textContent,/67%（2\/3）/);
    assert.match(rows[1].children[2].textContent,/暂无可比较预测/);
    await nodes.get('review-choices').children[0].click({isTrusted:true});
    await new Promise(resolve=>setImmediate(resolve));
    assert.deepEqual(messages.map(message=>message.type),['gate','aict-video-label','gate']);
    assert.equal(messages[1].label,'Study');
    assert.equal(replaced,url);
  }finally{for(const name of keys){if(saved[name]===undefined)delete globalThis[name];else globalThis[name]=saved[name];}}
});

test('blocking page shows a late title and clears it when the target changes',async()=>{
  const keys=['document','location','chrome','addEventListener','setInterval','setTimeout','clearTimeout'];
  const saved=Object.fromEntries(keys.map(key=>[key,globalThis[key]]));
  const nodes=new Map(),first='https://www.bilibili.com/video/BV0000000001';
  const second='https://www.bilibili.com/video/BV0000000002';
  let nextReply,onHash,poll,finish;
  const blocked={known:true,blocked:true,reasons:[]};
  globalThis.document={documentElement:{dataset:{}},getElementById:id=>{
    if(!nodes.has(id))nodes.set(id,{hidden:true,replaceChildren(){},textContent:''});
    return nodes.get(id);
  }};
  globalThis.location={hash:'#'+first};
  globalThis.chrome={runtime:{sendMessage:()=>nextReply}};
  globalThis.addEventListener=(type,handler)=>{if(type==='hashchange')onHash=handler;};
  globalThis.setInterval=handler=>{poll=handler;return 1;};
  globalThis.setTimeout=()=>1;
  globalThis.clearTimeout=()=>{};
  try{
    nextReply=Promise.resolve(blocked);
    await import('../browser-extension/beta/gate.js?blocked-title');
    await new Promise(resolve=>setImmediate(resolve));
    const title=globalThis.document.getElementById('video-title');
    assert.equal(title.hidden,true);
    nextReply=Promise.resolve({...blocked,videoTitle:'<两分钟讲解>'});
    await poll();
    assert.equal(title.textContent,'<两分钟讲解>');
    assert.equal(title.hidden,false);
    assert.equal(globalThis.document.title,'专注计划 · <两分钟讲解>');
    assert.equal(nodes.get('video-review').hidden,true);
    nextReply=new Promise(resolve=>{finish=resolve;});
    const old=poll();
    globalThis.location.hash='#'+second;onHash();
    assert.equal(title.textContent,'');
    assert.equal(title.hidden,true);
    finish({...blocked,videoTitle:'上一条'});await old;
    assert.equal(title.hidden,true);
    nextReply=Promise.resolve({...blocked,videoTitle:'下一条'});
    await poll();
    assert.equal(title.textContent,'下一条');
  }finally{for(const key of keys){if(saved[key]===undefined)delete globalThis[key];else globalThis[key]=saved[key];}}
});

test('quota-eligible choice opens the video only after the backend accepts',async()=>{
  const keys=['document','location','chrome','addEventListener','setInterval','setTimeout','clearTimeout'];
  const saved=Object.fromEntries(keys.map(key=>[key,globalThis[key]]));
  const nodes=new Map(),url='https://www.bilibili.com/video/BV0000000001';
  const pauseUntilUtc='2026-11-27T10:22:00+08:00';
  let accepted=false,replaced;
  globalThis.document={documentElement:{dataset:{}},getElementById:id=>{
    if(!nodes.has(id))nodes.set(id,{hidden:true,replaceChildren(){},textContent:''});return nodes.get(id);
  }};
  globalThis.location={hash:'#'+url,replace:value=>replaced=value};
  globalThis.chrome={runtime:{sendMessage:async message=>{
    if(message.type==='aict-continue-focus'){
      assert.equal(message.pauseUntilUtc,pauseUntilUtc);accepted=true;return {accepted:true};
    }
    return accepted?{known:true,blocked:false,url}:{known:true,blocked:true,pauseUntilUtc,reasons:[]};
  }}};
  globalThis.setInterval=globalThis.setTimeout=()=>1;
  globalThis.clearTimeout=globalThis.addEventListener=()=>{};
  try{
    await import('../browser-extension/beta/gate.js?continue-click');
    await new Promise(resolve=>setImmediate(resolve));
    const button=nodes.get('continue-focus');
    assert.equal(button.hidden,false);
    assert.equal(replaced,undefined);
    assert.match(nodes.get('heading').textContent,/继续观看/);
    await button.onclick({isTrusted:true,currentTarget:button});
    await new Promise(resolve=>setImmediate(resolve));
    assert.equal(replaced,url);
  }finally{for(const key of keys){if(saved[key]===undefined)delete globalThis[key];else globalThis[key]=saved[key];}}
});
