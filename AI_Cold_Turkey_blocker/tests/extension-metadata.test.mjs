import {test} from 'node:test';
import assert from 'node:assert/strict';
import {publicVideo,fetchPublicVideo,readRepair,supplement,suggestion} from '../browser-extension/beta/review-metadata.js';

const key='BV12o8nzfEHF',url='https://www.bilibili.com/video/'+key+'/';
const head='<link rel="canonical" href="'+url+'"><meta property="og:url" content="'+url+'">'+
  '<meta content="A &amp; B_哔哩哔哩_bilibili" property="og:title"><meta property="video:tag" content="课堂"></head>';
test('public metadata needs matching canonical and Open Graph video identity',()=>{
  assert.equal(publicVideo(key,head).title,'A & B');
  assert.equal(publicVideo(key,head.replace(key,key.toLowerCase())),null);
  assert.equal(publicVideo(key,head.replace('og:url','x')),null);
  assert.equal(publicVideo(key,head.replace('www.bilibili.com','invalid.example')),null);
});
test('bounded anonymous fallback reads a public head and stops on throttling',async t=>{
  const mock=t.mock.method(globalThis,'fetch',async (address,options)=>{
    assert.equal(address,url);
    assert.equal(options.credentials,'omit');
    assert.equal(options.redirect,'error');
    assert.equal(options.referrerPolicy,'no-referrer');
    return new Response(head);
  });
  assert.equal(await fetchPublicVideo('not-a-key'),null);
  assert.deepEqual((await fetchPublicVideo(key)).tags,['课堂']);
  mock.mock.mockImplementation(async()=>new Response(null,{status:412}));
  assert.equal(await fetchPublicVideo(key),null);
  assert.equal(await fetchPublicVideo(key),null);
  assert.equal(mock.mock.callCount(),2);
});
test('late metadata only fills matching missing fields and cannot change the original vote',()=>{
  const rows=[{key,label:'Mixed',predictions:{similar:'Unknown'},task:'t',atUtc:'t'}];
  const hint=suggestion(key,'卡片');
  const preview=supplement(rows,{[key]:hint});
  const repaired=supplement(preview,{[key]:{...publicVideo(key,head),baseline:'Study',label:'Study'}});
  assert.deepEqual(repaired,[{...rows[0],metadata:publicVideo(key,head)}]);
  assert.equal(supplement(repaired,{[key]:hint}),repaired);
  assert.equal(supplement(rows,{[key]:{...hint,key:'another'}}),rows);
});
test('a private repair archive does not open in a different browser profile',async()=>{
  const id='a'.repeat(32),encoder=new TextEncoder(),iv=crypto.getRandomValues(new Uint8Array(12));
  const hash=await crypto.subtle.digest('SHA-256',encoder.encode('aict-title-repair-v1:'+id));
  const secret=await crypto.subtle.importKey('raw',hash,'AES-GCM',false,['encrypt']);
  const data={[key]:suggestion(key,'原理')};
  const sealed=await crypto.subtle.encrypt({name:'AES-GCM',iv},secret,encoder.encode(JSON.stringify(data)));
  const bytes=Buffer.concat([iv,new Uint8Array(sealed)]);
  assert.deepEqual(await readRepair(id,bytes),data);
  await assert.rejects(readRepair('b'.repeat(32),bytes));
});
