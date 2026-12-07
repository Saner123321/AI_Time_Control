export const labels=['Study','Entertainment','Mixed','Unknown'];

function features(metadata){
  const tokens=new Set();
  if(!metadata?.title)return tokens;
  for(const value of [metadata.title,...(metadata.tags??[])]){
    for(const word of value.normalize('NFKC').toLowerCase().match(/[\p{L}\p{N}]+/gu)??[]){
      const chars=[...word];
      if(chars.length<=2)tokens.add(word);
      for(let i=1;i<chars.length;i++)tokens.add(chars[i-1]+chars[i]);
    }
  }
  return tokens;
}

export function predictFromFeedback(metadata,records){
  const examples=records.filter(row=>row.label!=='Unknown'&&row.metadata?.title);
  const counts=new Map();
  for(const row of examples)counts.set(row.label,(counts.get(row.label)??0)+1);
  if([...counts.values()].filter(n=>n>=2).length<2)return 'Unknown';
  const query=features(metadata);
  if(query.size<2)return 'Unknown';
  const matches=[];
  for(const row of examples){
    const reference=features(row.metadata);
    if(reference.size===0)continue;
    let overlap=0;
    for(const token of query)if(reference.has(token))overlap++;
    const similarity=overlap/Math.sqrt(query.size*reference.size);
    if(similarity>=.18)matches.push({label:row.label,similarity});
  }
  matches.sort((a,b)=>b.similarity-a.similarity);
  const votes=new Map();
  for(const {label,similarity} of matches.slice(0,5)){
    const previous=votes.get(label)??{weight:0,count:0};
    votes.set(label,{weight:previous.weight+similarity,count:previous.count+1});
  }
  const [first,second]=[...votes].sort((a,b)=>b[1].weight-a[1].weight);
  return first && first[1].count>=2 && first[1].weight-(second?.[1].weight??0)>=.12 ? first[0] : 'Unknown';
}

export function reviewReport(metadata,records){
  const evaluated=records.filter(row=>row.label!=='Unknown');
  const metrics=(model)=>{
    const decided=evaluated.filter(row=>row.predictions?.[model]&&row.predictions[model]!=='Unknown');
    return {correct:decided.filter(row=>row.predictions[model]===row.label).length,decided:decided.length,total:evaluated.length};
  };
  return {
    predictions:{rules:metadata?.baseline??'Unknown',similar:predictFromFeedback(metadata,records)},
    metrics:{rules:metrics('rules'),similar:metrics('similar')}
  };
}
