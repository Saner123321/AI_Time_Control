export const labels=['Study','Entertainment','Mixed','Unknown'];
const categories=labels.slice(0,3);
const topics=[
  /考研|真题|备考|习题|试卷|考点|背诵|复习|四六级|考试|刷题|押题/,
  /课程|教学|公开课|讲义|课时|讲解|解题|推导|tutorial|lecture|lesson/,
  /机器人|仿生|单片机|传感器|机械设计|电路|控制系统|嵌入式|robotics/,
  /编程|代码|算法|软件教程|实操|开发环境|python|coding/,
  /学生|大学|校园|研究生|导师|老师|高校|博士|学长|本科|留学/,
  /人工智能|大模型|智能体|chatgpt|\bai\b|机器学习|深度学习/,
  /财经|金融|投资|经济|股市|股票|基金|交易|理财/,
  /知识|科普|科学|纪录片|历史|地理|天文|物理|生物/,
  /生活记录|日常|vlog|生活分享|生活方式/,
  /整活|吐槽|搞笑|名场面|鬼畜|沙雕|恶搞|吃瓜|乐子|搞怪|段子|reaction|comedy/,
  /影视|电影|动漫|动画|剧集|电视剧|番剧|短剧|混剪|剪辑|预告|综艺|anime/,
  /游戏|电竞|主播|直播|实况|手游|赛事|娱乐|gaming|gameplay/,
  /翻唱|演唱|音乐|舞蹈|歌曲|music|dance/
];
const vectors=new WeakMap();
function vector(metadata){
  if(!metadata)return null;
  if(vectors.has(metadata))return vectors.get(metadata);
  const tags=metadata.tags??[];
  // Older entries kept part names instead of the canonical title. Require tags to corroborate them.
  const title=metadata.title || (tags.length ? metadata.titles?.slice(0,3).join(' ') : '');
  if(!title)return null;
  const v=new Map();
  const add=(k,w)=>v.set(k,Math.max(w,v.get(k)??0));
  const clean=text=>text.normalize('NFKC').toLowerCase().trim();
  const texts=[title,...tags].map(clean);
  for(const [i,text] of texts.entries()){
    if(i&&text)add('tag:'+text,1.3);
    for(const token of text.match(/[\p{Script=Han}]+|[\p{L}\p{N}]+/gu)??[]){
      if(!/^\p{Script=Han}/u.test(token)){
        if(!/^\d+$/.test(token))add('w:'+token,1.1);
        continue;
      }
      const chars=[...token];
      for(let j=0;j<chars.length;j++){
        add('c:'+chars[j],.38);
        if(j)add('b:'+chars[j-1]+chars[j],1);
      }
    }
  }
  if(!v.size)return null;
  const text=texts.join(' ');
  const hits=topics.map(pattern=>pattern.test(text));
  hits.forEach((hit,i)=>{if(hit)add('topic:'+i,2.1);});
  const result={v,hits,text};
  vectors.set(metadata,result);
  return result;
}

function classify(metadata,records){
  const query=vector(metadata);
  if(!query)return {label:'Unknown',reason:'缺少可用标题或标签'};
  const examples=[],counts=[0,0,0],df=new Map();
  for(const row of records){
    const c=categories.indexOf(row.label);
    if(c<0 || (metadata.key && (row.key===metadata.key || row.metadata?.key===metadata.key)))continue;
    const ref=vector(row.metadata);
    if(!ref)continue;
    examples.push({c,ref});counts[c]++;
    for(const k of ref.v.keys())df.set(k,(df.get(k)??0)+1);
  }
  const n=examples.length;
  const idf=k=>1+.25*Math.log((n+1)/(1+(df.get(k)??0)));
  const norm=v=>{
    let sq=0;
    for(const [k,w] of v)sq+=(w*idf(k))**2;
    return Math.sqrt(sq);
  };
  const size=norm(query.v);
  let best=0;
  for(const {ref} of examples){
    let dot=0;
    for(const [k,w] of ref.v)if(query.v.has(k))dot+=w*query.v.get(k)*idf(k)**2;
    if(dot===0)continue;
    const sim=dot/(size*norm(ref.v));
    best=Math.max(best,sim);
  }
  const h=query.hits;
  const fun=h.slice(9).some(Boolean);
  const lesson=h[0]||h[1]||/教程|实操|例题|课堂|course\b/.test(query.text);
  const rule=metadata.baseline;
  const cue=fun&&lesson?'Mixed':fun||rule==='Entertainment'?'Entertainment':
    lesson||rule==='Study'?'Study':null;
  if(!cue && (n<4 || best<.08))return {label:'Unknown',reason:'相似案例不足'};
  // Three one-vs-rest ridge regressions. The dual update divides by the
  // squared length of a normalized document (1) plus regularization.
  const lambda=.4;
  const weights=new Map();
  for(const e of examples){
    const len=norm(e.ref.v);
    e.x=Array.from(e.ref.v,([k,w])=>{
      if(!weights.has(k))weights.set(k,[0,0,0]);
      return [weights.get(k),w*idf(k)/len];
    });
    e.dual=[0,0,0];
  }
  for(let epoch=0;epoch<5;epoch++)for(const e of examples){
    const residual=e.dual.map((d,c)=>(c===e.c?1:0)-d*lambda);
    for(const [w,x] of e.x)for(let c=0;c<3;c++)residual[c]-=w[c]*x;
    for(let c=0;c<3;c++)e.dual[c]+=residual[c]/(1+lambda);
    for(const [w,x] of e.x)for(let c=0;c<3;c++)w[c]+=x*residual[c]/(1+lambda);
  }
  const ridge=[0,0,0];
  for(const [k,v] of query.v)if(weights.has(k))for(let c=0;c<3;c++)ridge[c]+=weights.get(k)[c]*v*idf(k)/size;
  // Temper the majority class without turning a single rare match into certainty.
  const scores=ridge.map((score,c)=>Math.max(0,score)*(35/(counts[c]+8))**.25+
    (cue===categories[c] ? .27 : 0));
  const [a,b]=[0,1,2].sort((i,j)=>scores[j]-scores[i]);
  if(scores[a]-scores[b]<=.065)return {label:'Unknown',reason:'类别证据接近'};
  // A score margin is not a calibrated probability.
  return {label:categories[a],tentative:scores[a]-scores[b]<.25,
    reason:categories[a]===cue?'标题与标签线索':'本机标注模型'};
}

export function predictFromFeedback(metadata,records){
  return classify(metadata,records.filter(row=>!row.automatic)).label;
}

export function reviewReport(metadata,records,transferRecords=[]){
  // Predictions are not ground truth. Corrections rejoin training, but their
  // selective feedback must not skew the displayed historical accuracy.
  records=records.filter(row=>!row.automatic);
  transferRecords=transferRecords.filter(row=>!row.automatic);
  let result=classify(metadata,records);
  // Only suggest cross-site matches for sparse histories. Never merge evaluation cohorts.
  if(result.label==='Unknown' && metadata?.title && transferRecords.length && records.length<50){
    const fallback=classify(metadata,[...transferRecords,...records]);
    if(fallback.label!=='Unknown')result={...fallback,tentative:true,reason:'参考其他站点的本机标注'};
  }
  records=records.filter(row=>!row.wasAutomatic);
  const metrics=model=>{
    const evaluated=records.filter(row=>categories.includes(row.label) &&
      (model==='rules'||row.predictions?.version===2));
    const decided=evaluated.filter(row=>categories.includes(row.predictions?.[model]) &&
      (model!=='similar'||!row.predictions.tentative));
    return {correct:decided.filter(row=>row.predictions[model]===row.label).length,decided:decided.length,total:evaluated.length};
  };
  const hints=records.filter(row=>categories.includes(row.label) &&
    row.predictions?.version===2 && row.predictions.tentative);
  return {
    predictions:{rules:metadata?.baseline??'Unknown',similar:result.label,version:2,tentative:!!result.tentative},
    reason:result.reason,
    metrics:{rules:metrics('rules'),similar:metrics('similar'),
      tentative:{correct:hints.filter(row=>row.label===row.predictions.similar).length,decided:hints.length}}
  };
}
