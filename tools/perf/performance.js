(async () => {
  const delay = ms => new Promise(r=>setTimeout(r,ms));
  const frame = () => new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r)));
  const until = async (check, timeout=5000) => { const end=performance.now()+timeout; while(!check()){if(performance.now()>end) throw new Error('UI timeout'); await delay(10);} await frame(); };
  const button = label => [...document.querySelectorAll('button')].find(b=>b.textContent===label);
  const quantile = samples => [...samples].sort((a,b)=>a-b)[Math.ceil(samples.length*.95)-1];
  const team = (await reviewCall('teams.list'))[0];
  button('Конструктор').click();
  await until(()=>document.querySelectorAll('[role=treeitem]').length===100 && document.querySelectorAll('.react-flow__node').length>0);
  const canvas=[];
  for(let i=0;i<35;i++){
    const node=document.querySelectorAll('[role=treeitem]')[i%100];
    const name=node.querySelector('.grow > span').textContent;
    const start=performance.now(); node.click();
    await until(()=>[...document.querySelectorAll('input.field')].some(e=>e.value===name));
    if(i>=5)canvas.push(performance.now()-start);
  }
  button('Работа').click();
  await until(()=>document.querySelector('.feed-row .summary')?.textContent?.includes('Review seed'));
  const filtering=[];
  for(let i=0;i<35;i++){
    const errors=i%2===0;
    const start=performance.now(); button(errors?'Ошибки':'Вся работа').click();
    await until(()=>{
      const rows=[...document.querySelectorAll('.feed-row')];
      return rows.length>0 && (errors ? rows.every(r=>r.querySelector('.type.warn')) : rows.some(r=>!r.querySelector('.type.warn')));
    });
    if(i>=5)filtering.push(performance.now()-start);
  }
  button('Вся работа').click();
  await delay(200);
  const pending=new Map(),displayed=new Set(),latencies=[];
  const observer=new MutationObserver(()=>{
    for(const row of document.querySelectorAll('.feed-row .summary')){
      const match=row.textContent.match(/review-push-(\d+)/);
      if(!match)continue;
      const id=Number(match[1]);
      if(pending.has(id)&&!displayed.has(id)){
        displayed.add(id);latencies.push(performance.now()-pending.get(id));
      }
    }
  });
  observer.observe(document.body,{subtree:true,childList:true,characterData:true});
  const start=performance.now();
  for(let i=0;i<6000;i++){
    await delay(Math.max(0,start+i*50-performance.now()));
    pending.set(i,performance.now());
    await reviewCall('teams.rename',{teamId:team.id,name:`review-push-${i}`});
  }
  await delay(1000); observer.disconnect();
  const result={canvasNodes:100,canvasSamples:canvas.length,canvasP95Ms:quantile(canvas),filterSamples:filtering.length,filterP95Ms:quantile(filtering),pushSent:6000,pushDisplayed:displayed.size,pushDurationMs:performance.now()-start,pushRequestToDisplayP95Ms:quantile(latencies),virtualRows:document.querySelectorAll('.feed-row').length};
  await reviewCall('teams.rename',{teamId:team.id,name:team.name});
  return result;
})()
