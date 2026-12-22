import {readFileSync} from 'node:fs';
import {reviewReport,labels} from '../browser-extension/beta/review-models.js';

// Read chronological feedback from stdin. Only aggregate counts leave this process.
const input=JSON.parse(readFileSync(0,'utf8').replace(/^\uFEFF/,''));
const rows=(Array.isArray(input)?input:input.aictVideoReviews).filter(row=>!row.automatic)
  .map(row=>row.wasAutomatic?{...row,atUtc:row.editedUtc}:row);
const start=Number(process.argv[2]??0);
if(!Number.isInteger(start)||start<0)throw Error('Invalid warm-up size');
const platform=key=>key.startsWith('yt:')?'youtube':key.startsWith('live:')?'live':'bilibili';
for(const site of ['bilibili','youtube','live']){
  const history=[],seen=new Set(),times=[];
  const table=()=>Array.from({length:3},()=>[0,0,0,0]);
  const stats={historical:table(),rules:table(),firm:table(),includingHints:table()};
  let missing=0;
  for(const row of rows.filter(r=>platform(r.key)===site)
        .sort((a,b)=>String(a.atUtc).localeCompare(String(b.atUtc)))){
    if(seen.has(row.key))continue;
    seen.add(row.key);
    const actual=labels.indexOf(row.label);
    if(!row.wasAutomatic && history.length>=start && actual>=0 && actual<3){
      const before=performance.now();
      const transfer=site==='youtube' && row.atUtc ? rows.filter(r=>platform(r.key)==='bilibili' && r.atUtc<row.atUtc) : [];
      const {predictions:p}=reviewReport(row.metadata,history,transfer);
      times.push(performance.now()-before);
      if(!row.metadata)missing++;
      const outcomes={historical:row.predictions?.similar,rules:row.predictions?.rules,
        firm:p.tentative?'Unknown':p.similar,includingHints:p.similar};
      for(const [name,label] of Object.entries(outcomes))
        stats[name][actual][labels.includes(label)?labels.indexOf(label):3]++;
    }
    history.push(row);
  }
  if(times.length){
    times.sort((a,b)=>a-b);
    console.log(JSON.stringify({site,count:times.length,missing,p95ms:times[Math.floor(times.length*.95)],labels,stats}));
  }
}
