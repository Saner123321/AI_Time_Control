import {test} from 'node:test';
import assert from 'node:assert/strict';
import {reviewReport} from '../browser-extension/beta/review-models.js';
import {navigationRules} from '../browser-extension/beta/navigation.js';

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
  assert.deepEqual(first.metrics.similar,{correct:0,decided:0,total:4});
  assert.deepEqual(first.metrics.rules,{correct:2,decided:3,total:4});
  const next=reviewReport(target,[...samples,item('Study',target.title,first.predictions)]);
  assert.deepEqual(next.metrics.similar,{correct:1,decided:1,total:5});
  assert.equal(reviewReport({title:'世界地理考点'},samples).predictions.similar,'Unknown');
  assert.equal(reviewReport({titles:[target.title]},samples).predictions.similar,'Unknown');
  const oldExamples=samples.map(row=>({...row,metadata:{titles:[row.metadata.title]}}));
  assert.equal(reviewReport(target,oldExamples).predictions.similar,'Unknown');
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
