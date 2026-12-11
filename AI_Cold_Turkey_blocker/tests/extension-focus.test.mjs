import {test} from 'node:test';
import assert from 'node:assert/strict';
import vm from 'node:vm';
import {readFileSync} from 'node:fs';
import {navigationRules, FAST_ALLOW_ID} from '../browser-extension/beta/navigation.js';
import {denies} from '../browser-extension/beta/rules.js';

const code=readFileSync(new URL('../browser-extension/beta/focus-observer.js',import.meta.url),'utf8');
const first='https://www.bilibili.com/video/BV0000000001';
const second='https://www.bilibili.com/video/BV0000000002';

test('metadata reader binds playback to current visible video and suppresses listing previews only while authorized',()=>{
  const listener={};
  class Video {
    paused=false; readyState=4; ended=false; seeking=false;
    getBoundingClientRect(){return {width:500,height:300,right:500,bottom:300,left:0,top:0};}
    pause(){this.paused=true;}
  }
  const player=new Video();
  const doc={
    visibilityState:'visible', title:'Excel 函数教程_哔哩哔哩_bilibili',
    querySelector(selector){
      if(selector.includes('og:url'))return {content:first};
      if(selector.includes('og:title'))return {content:doc.title};
      if(selector.includes('og:description'))return {content:'与第一条有关的描述'};
    },
    querySelectorAll(selector){return selector==='video'?[player]:[{textContent:'Excel'}];}
  };
  const context={document:doc,location:new URL(first+'?from=search'),URL,Date,innerWidth:800,innerHeight:600,
    HTMLVideoElement:Video,addEventListener:(name,f)=>{listener[name]=f;},
    chrome:{runtime:{id:'own',onMessage:{addListener:f=>{listener.message=f;}}}}};
  vm.runInNewContext(code,context);
  const get=(sender='own',suppressPreview=false)=>{
    let result;
    listener.message({type:'aict-focus-snapshot',suppressPreview,endsUtc:new Date(Date.now()+50000).toISOString()},{id:sender},data=>{result=data;});
    return result;
  };
  assert.equal(get('external'),undefined);
  assert.equal(get().key,'BV0000000001');
  assert.equal(get().playing,true);
  assert.equal(get().title,'Excel 函数教程');
  assert.equal(get().tags,'Excel');
  const studyPlaying=(url)=>{
    let result;
    listener.message({type:'aict-study-playback',url},{id:'own'},data=>{result=data;});
    return result;
  };
  assert.equal(studyPlaying(first+'?from=search'),true);
  assert.equal(studyPlaying(second),false);
  player.paused=true;
  assert.equal(studyPlaying(first+'?from=search'),false);
  player.paused=false;
  player.seeking=true;
  assert.equal(studyPlaying(first+'?from=search'),false);
  player.seeking=false;
  context.location=new URL(second);
  assert.equal(get().description,'','old description must not attach to a changed video');
  assert.equal(get().title,'','old title must not attach to a changed video');
  assert.equal(get().tags,'');
  assert.equal(get().playing,true);
  doc.visibilityState='hidden';
  assert.equal(get(),null);
  assert.equal(studyPlaying(second),false);
  doc.visibilityState='visible';
  context.location=new URL('https://search.bilibili.com/all?keyword=fixture');
  assert.equal(get(),null);
  assert.equal(player.paused,false);
  assert.equal(get('own',true),null);
  assert.equal(player.paused,true);
  player.paused=false;listener.play({target:player});assert.equal(player.paused,true);
  get();player.paused=false;listener.play({target:player});assert.equal(player.paused,false);
});

test('a broad list exception cannot shortcut a focus denial, while a study page and lists remain allowed',()=>{
  const basis={mode:'BlockSelected',domains:['*bilibili*'],exceptions:['*search*','*favlist*','www.bilibili.com/video/BV0000000001']};
  const focus={mode:'BlockSelected',domains:['*://www.bilibili.com/video/*','*://player.bilibili.com/*'],exceptions:['www.bilibili.com/video/BV0000000001']};
  const plan={groups:[basis,focus]};
  const rules=navigationRules(plan,'chrome-extension://fixture/gate.html');
  const url=second+'?from_source=search&from=favlist';
  assert.ok(denies(plan,url));
  assert.ok(rules.some(rule=>rule.action.type==='redirect'&&new RegExp(rule.condition.regexFilter,'i').test(url)));
  assert.ok(!rules.some(rule=>rule.id>=FAST_ALLOW_ID&&new RegExp(rule.condition.regexFilter,'i').test(url)));
  assert.equal(denies(plan,first),false);
  assert.equal(denies(plan,'https://search.bilibili.com/all?keyword=fixture'),false);
  assert.equal(denies(plan,'https://space.bilibili.com/42/favlist'),false);
});
