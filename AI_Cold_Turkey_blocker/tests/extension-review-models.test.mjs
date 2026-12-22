import {test} from 'node:test';
import assert from 'node:assert/strict';
import {reviewReport} from '../browser-extension/beta/review-models.js';
import {navigationRules} from '../browser-extension/beta/navigation.js';
import {youtubeVideoKey,liveKey} from '../browser-extension/beta/rules.js';

test('automatic decisions do not train the model or count as user confirmations',()=>{
  const metadata={key:'new',title:'木星轨道与光谱'};
  const rows=Array.from({length:8},(_,i)=>({key:String(i),automatic:true,label:'Study',
    metadata:{title:metadata.title},predictions:{version:2,similar:'Study'}}));
  assert.deepEqual(reviewReport(metadata,rows,rows),reviewReport(metadata,[]));
  const corrected=rows.map(row=>({...row,automatic:false,wasAutomatic:true,label:'Mixed'}));
  const report=reviewReport(metadata,corrected);
  assert.equal(report.predictions.similar,'Mixed');
  assert.equal(report.metrics.similar.total,0);
});

test('live review matches only numeric Bilibili rooms and ignores tracking',()=>{
  const rules=navigationRules({reviewBilibili:true,groups:[]},'chrome-extension://fixture/gate.html');
  const matches=url=>rules.some(r=>new RegExp(r.condition.regexFilter,'i').test(url));
  for(const url of ['https://live.bilibili.com/123','https://live.bilibili.com/123/?from=search','https://live.bilibili.com/blanc/123/?from=event']){
    assert.equal(liveKey(url),'live:123');
    assert.ok(matches(url));
  }
  for(const url of ['https://live.bilibili.com/','https://live.bilibili.com/123/test',
      'https://live.bilibili.com.invalid/123','https://live.bilibili.com/p/eden','http://live.bilibili.com/123']){
    assert.equal(liveKey(url),null);
    assert.equal(matches(url),false);
  }
});

test('similar examples grow in coverage and accuracy is calculated only from pre-label outcomes',()=>{
  const item=(label,title,predictions={rules:'Unknown',similar:'Unknown'})=>({label,metadata:{title},predictions});
  const target={baseline:'Unknown',title:'软体机器人结构与管道勘探应用'};
  const samples=[
    item('Study','软体机器人结构解析与管道勘探',{rules:'Study',similar:'Unknown'}),
    item('Study','仿生软体机器人用于管道勘探',{rules:'Unknown',similar:'Unknown'}),
    item('Entertainment','搞笑名场面盘点合集',{rules:'Study',similar:'Unknown'}),
    item('Entertainment','搞笑直播挑战整活合集',{rules:'Entertainment',similar:'Unknown'}),
    item('Unknown','混合内容证据不足',{rules:'Study',similar:'Study'})
  ];
  assert.equal(reviewReport(target,[]).predictions.similar,'Unknown');
  const first=reviewReport(target,samples);
  assert.equal(first.predictions.similar,'Study');
  assert.deepEqual(first.metrics.similar,{correct:0,decided:0,total:0});
  assert.deepEqual(first.metrics.rules,{correct:2,decided:3,total:4});
  const next=reviewReport(target,[...samples,item('Study',target.title,first.predictions)]);
  assert.deepEqual(next.metrics.similar,{correct:1,decided:1,total:1});
  assert.equal(reviewReport({title:'世界地理考点'},samples).predictions.similar,'Study');
  assert.equal(reviewReport({titles:[target.title]},samples).predictions.similar,'Unknown');
  const oldExamples=samples.map(row=>({...row,metadata:{titles:[row.metadata.title]}}));
  assert.equal(reviewReport(target,oldExamples).predictions.similar,'Unknown');
});

test('YouTube watch, Shorts, live, embed and share links use one case-sensitive review key',()=>{
  const id='M7lc1UVf-VE';
  const allowed=[
    'https://www.youtube.com/watch?v='+id,
    'https://m.youtube.com/watch?list=fixture&v='+id+'&t=1',
    'https://www.youtube.com/shorts/'+id,
    'https://youtube.com/live/'+id,
    'https://www.youtube-nocookie.com/embed/'+id,
    'https://youtu.be/'+id+'?si=fixture',
  ];
  const unrelated=[
    'https://www.youtube.com/results?search_query='+id,
    'https://www.youtube.com/playlist?list='+id,
    'https://www.youtube.com.evil.test/watch?v='+id,
    'https://evil.test/?url=https://www.youtube.com/watch?v='+id,
  ];
  const rules=navigationRules({reviewYouTube:true,groups:[]},'chrome-extension://fixture/gate.html');
  const intercepted=address=>rules.some(r=>new RegExp(r.condition.regexFilter,'i').test(address));
  for(const address of allowed){assert.equal(youtubeVideoKey(address),'yt:'+id);assert.equal(intercepted(address),true);}
  for(const address of unrelated){assert.equal(youtubeVideoKey(address),null);assert.equal(intercepted(address),false);}
  assert.equal(youtubeVideoKey('https://www.youtube.com/watch?v='+id+'extra'),null);
  assert.notEqual(youtubeVideoKey(allowed[0].replace(id,id.toLowerCase())),youtubeVideoKey(allowed[0]));
  assert.ok(rules.every(r=>r.condition.resourceTypes.length===1&&r.condition.resourceTypes[0]==='main_frame'));
});

test('classification gate applies to video playback even with no quota block, and leaves other pages alone',()=>{
  const rules=navigationRules({reviewBilibili:true,groups:[]},'chrome-extension://fixture/gate.html');
  assert.equal(rules.length,1);
  const re=new RegExp(rules[0].condition.regexFilter,'i');
  assert.equal(re.test('https://www.bilibili.com/video/BV12o8nzfEHF?from=favlist'),true);
  assert.equal(re.test('https://search.bilibili.com/all?keyword=机器人'),false);
  assert.equal(re.test('https://www.bilibili.com.example/video/BV12o8nzfEHF'),false);
  assert.deepEqual(rules[0].condition.resourceTypes,['main_frame']);
  assert.ok(rules[0].priority>1000);
});

test('v2 separates weak suggestions and unavailable evidence, with no self training',()=>{
  const row=(key,label)=>({key,label,metadata:{title:'松林坡道',key}});
  const records=[row('a','Mixed'),row('b','Mixed'),row('c','Mixed'),row('d','Mixed')];
  assert.equal(reviewReport({title:'松林坡道'},records).predictions.similar,'Mixed');
  const transferred=reviewReport({title:'松林坡道'},[],records);
  assert.equal(transferred.predictions.similar,'Mixed');
  assert.equal(transferred.predictions.tentative,true);
  assert.equal(transferred.metrics.similar.total,0);
  assert.equal(reviewReport({title:'松林坡道',key:'a'},records).predictions.similar,'Unknown');
  assert.equal(reviewReport({title:'外围星云'},records).predictions.similar,'Unknown');
  assert.equal(reviewReport(null,records).predictions.similar,'Unknown');
  assert.equal(reviewReport({titles:['第一集'],tags:['真题讲解']},[]).predictions.similar,'Study');
  assert.equal(reviewReport({title:'搞笑游戏实况'},[]).predictions.similar,'Entertainment');
  assert.equal(reviewReport({title:'游戏编程教程'},[]).predictions.similar,'Mixed');
  const hint={version:2,similar:'Mixed',tentative:true};
  const history=[{label:'Mixed',predictions:hint},{label:'Unknown',predictions:hint}];
  const {metrics}=reviewReport(null,history);
  assert.deepEqual(metrics.tentative,{correct:1,decided:1});
  assert.deepEqual(metrics.similar,{correct:0,decided:0,total:1});
});
