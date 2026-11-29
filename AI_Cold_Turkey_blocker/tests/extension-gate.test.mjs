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
  const labelReport={known:true,reviewRequired:true,key,review:{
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
