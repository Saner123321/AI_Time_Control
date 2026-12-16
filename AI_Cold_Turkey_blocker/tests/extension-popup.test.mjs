import {test} from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';

test('toolbar opens a private popup, selects the gated video and lets users edit another record',async t=>{
  const base=new URL('../browser-extension/beta/',import.meta.url);
  const manifest=JSON.parse(readFileSync(new URL('manifest.json',base)));
  assert.equal(manifest.action.default_popup,'reviews.html');
  assert.ok(!manifest.web_accessible_resources.some(x=>x.resources.includes('reviews.html')));
  const html=readFileSync(new URL('reviews.html',base),'utf8');
  const element=()=>({children:[],append(...children){this.children.push(...children);},
    setAttribute(k,v){this[k]=v;},replaceChildren(){this.children=[];},value:''});
  const nodes=Object.fromEntries([...html.matchAll(/id="([^"]+)"/g)].map(m=>[m[1],element()]));
  const root='chrome-extension://test/';
  const rows=[{key:'BV0000000003',label:'Study',metadata:{title:'课程案例'}},
    {key:'yt:M7lc1UVf-VE',label:'Mixed',metadata:{title:'技术演示'}}];
  const changes=[];
  const before={chrome:globalThis.chrome,document:globalThis.document};
  t.after(()=>Object.assign(globalThis,before));
  globalThis.document={getElementById:id=>nodes[id],createElement:element};
  globalThis.chrome={
    tabs:{query:async()=>[{url:root+'gate.html#https://www.bilibili.com/video/BV0000000003/?p=3'}]},
    storage:{local:{get:async()=>({aictVideoReviews:structuredClone(rows)})}},
    runtime:{getURL:path=>root+path,sendMessage:async message=>{changes.push(message);return {saved:true};}}
  };
  await import('../browser-extension/beta/reviews.js');
  await new Promise(resolve=>setImmediate(resolve));
  assert.equal(nodes.title.textContent,'课程案例');
  assert.equal(nodes.choices.children[0].disabled,true);
  nodes.search.value='技术';
  nodes.search.oninput();
  assert.equal(nodes.list.children.length,1);
  nodes.list.children[0].children[0].onclick();
  assert.equal(nodes.title.textContent,'技术演示');
  await nodes.choices.children[1].onclick();
  assert.deepEqual(changes,[{type:'aict-change-label',key:rows[1].key,previous:'Mixed',label:'Entertainment'}]);
  assert.equal(nodes.choices.children[1].disabled,true);
  nodes.back.onclick();
  assert.equal(nodes.title.textContent,'课程案例');
});
