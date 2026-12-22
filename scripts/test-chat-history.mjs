// Isolated Chromium checks and repeated production-renderer comparisons. No API/provider traffic.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import { createRequire } from 'node:module'
import { createHash, randomUUID } from 'node:crypto'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { build, preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const name = `.chat-history-check-${randomUUID()}.html`
const htmlPath = root + '/web/' + name
const output = await fs.mkdtemp(path.join(os.tmpdir(), 'harness-chat-history-'))
const html = `<!doctype html><html><head><link rel="stylesheet" href="/src/styles.css"><style>
html,body{height:100%;overflow:hidden}#root{width:900px;margin:auto}.messages{height:520px;flex:none;overflow-anchor:none}.controls{height:40px}
</style></head><body><div id="root"></div><script type="module">
import {createElement as h} from 'react';import{createRoot}from'react-dom/client';import{flushSync}from'react-dom';
import{useChatHistory}from'/src/useChatHistory.ts';import{prepareTranscript,renderTranscript}from'/src/transcriptView.ts';import{MessageBody,KeyboardScrollable}from'/src/messageBody.ts';import{UserQuestionCard}from'/src/AppPrimitives.tsx';
let root=createRoot(document.getElementById('root')), props, api, requestMode='success', requests=0,aborts=0;
const paragraph='The transcript records **validated results** with enough detail to compare the proposed change. Here is a realistic paragraph that wraps when the window narrows.';
const markdown=[paragraph,paragraph+'\\n\\n- Completed verification\\n- Preserved durable history\\n\\n> A retained observation.',paragraph+'\\n\\n|Check|Result|\\n|---|---|\\n|Build|Passed|\\n|Boundary|Verified|',paragraph+'\\n\\n~~~js\\nconst summary = messages.map(message => message.id);\\n~~~'];
function fixture(count){const messages=[],tools=[],reasoning=[],compactions=[];for(let i=0;i<count;i++){const at=new Date(Date.UTC(2026,0,1,0,0,i)).toISOString(), common={id:'row-'+i,runId:'run-'+i,runSequence:0,createdAt:at};if(i%5===0)reasoning.push({...common,content:paragraph});else if(i%5===1)tools.push({...common,requestedAt:at,providerTurnId:'turn-'+i,content:'Tool result '+i+'\\n'+paragraph});else messages.push({...common,content:markdown[i%markdown.length],role:i%3===0?'user':'assistant'});if(i%20===19&&i<count-20)compactions.push({id:'summary-'+i,cutoffKind:'ordinary_turn',cutoffSourceId:common.id,createdAt:at,active:false});}return{messages,tools,reasoning,compactions};}
const questionTool={id:'question-tool',question:{id:'question-1',prompt:'Choose a release strategy',allowMultiple:false,allowCustomResponse:true,choices:[{id:'staged',label:'Staged rollout'},{id:'immediate',label:'Immediate rollout'}]}};
const renderMessage=m=>props.questionEnabled&&m.id==='row-2'?h(UserQuestionCard,{tool:questionTool,interaction:'active',onAnswer:()=>true}):h('article',null,h('div',{className:'message-header'},m.role+' '+m.id),h(MessageBody,{content:m.content,kind:m.role==='user'?'plain':'assistant'}));
const renderRows=rows=>renderTranscript(rows,renderMessage,tools=>h('article',{className:'tool-bubble'},h('details',{open:Boolean(props.expand)},h('summary',null,'Tools'),h('pre',null,tools.map(t=>t.content).join('\\n')))),r=>h('article',{className:'reasoning-bubble'},h('details',{open:Boolean(props.expand)},h('summary',null,'Reasoning'),h(MessageBody,{content:r.content,kind:'plain'}))),r=>h('article',null,r.error),c=>h('article',{className:'compaction-bubble'},'Conversation summarized '+c.id));
function View(p){const history=useChatHistory(p.rows,p.conversation,p.hasEarlier,async signal=>{requests++;if(requestMode==='fail')throw new Error('Controlled metadata failure');if(requestMode==='pending')return new Promise((resolve,reject)=>signal.addEventListener('abort',()=>{aborts++;reject(new DOMException('Aborted','AbortError'))},{once:true}));await Promise.resolve();if(signal.aborted)return;props={...props,rows:prepareTranscript(p.data.messages,p.data.tools,p.data.reasoning,[],p.data.compactions),hasEarlier:false};root.render(h(View,props));},p.retainedKey);api=history;return h('div',null,h('div',{className:'controls'},h('span',{className:'parent-status'},p.status||''),h('button',{id:'bottom',onClick:history.forceBottom},'Latest'),history.olderError&&h('span',{role:'alert'},history.olderError)),h('div',{className:'messages',ref:history.scrollerRef},h('div',{ref:history.contentRef},history.hasOlder&&h('div',{className:'history-loader'},h('button',{id:'older',disabled:history.loadingOlder,onClick:history.loadOlder},'Load older history')),renderRows(p.all?p.rows:history.rows),h('article',{className:'partial-assistant'},h(MessageBody,{kind:'assistant',content:p.partial||'Streaming response'})))));}
const frames=()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve)));
window.harness={async setPartial(text){props={...props,partial:text};flushSync(()=>root.render(h(View,props)));await frames();await frames()},async layoutScenario(kind,n=5){const start=performance.now();for(let i=0;i<n;i++){props=kind==='burst'?{...props,partial:'Streaming response '+i+' '+markdown[i%markdown.length]}:kind==='unrelated'?{...props,status:'Parent update '+i+' '+performance.now()}:{...props,expand:!props.expand};flushSync(()=>root.render(h(View,props)))}const commit=performance.now()-start;await frames();const box=document.querySelector('.messages');return{commit,bottomGap:box.scrollHeight-box.clientHeight-box.scrollTop}},async mount(count=200,all=false,metadata=false,conversation='a'){flushSync(()=>root.unmount());root=createRoot(document.getElementById('root'));const start=performance.now(),data=fixture(count);props={data,rows:prepareTranscript(data.messages,data.tools,data.reasoning,[],metadata?data.compactions.slice(-1):data.compactions),conversation,hasEarlier:metadata,all,partial:'Streaming response'};flushSync(()=>root.render(h(View,props)));document.querySelector('.messages').scrollHeight;const commit=performance.now()-start;await frames();return{commit,settled:performance.now()-start,dom:document.querySelectorAll('#root *').length,rows:document.querySelectorAll('[data-transcript-key]').length}},async stream(index){const start=performance.now();props={...props,partial:'Streaming response '+index+' '+markdown[index%markdown.length]};flushSync(()=>root.render(h(View,props)));document.querySelector('.messages').scrollHeight;const commit=performance.now()-start;await frames();return{commit,settled:performance.now()-start,dom:document.querySelectorAll('#root *').length}},async switch(conversation=props.conversation+'b'){props={...props,conversation};flushSync(()=>root.render(h(View,props)));await frames()},async summarize(){const data=fixture(props.data.messages.length+props.data.tools.length+props.data.reasoning.length+20);props={...props,data,rows:prepareTranscript(data.messages,data.tools,data.reasoning,[],data.compactions)};flushSync(()=>root.render(h(View,props)));await frames()},async collapsed(n){flushSync(()=>root.unmount());root=createRoot(document.getElementById('root'));const wide='wide '.repeat(300);flushSync(()=>root.render(h('div',{className:'messages'},Array.from({length:n},(_,i)=>h('article',{key:i,className:'tool-bubble'},h('details',null,h('summary',null,'Tool '+i),h(KeyboardScrollable,{as:'pre',label:'stdout',contentKey:i},wide+i)))))));await frames();await frames();return document.querySelectorAll('pre[tabindex="0"]').length},async openCollapsed(){document.querySelectorAll('.tool-bubble details').forEach(d=>{d.open=true});for(let i=0;i<4;i++)await frames();return document.querySelectorAll('pre[role="region"][tabindex="0"][aria-label="stdout"]').length},async retainQuestion(enabled=true){props={...props,questionEnabled:true,retainedKey:enabled?'message:row-2':null};flushSync(()=>root.render(h(View,props)));await frames()},load(){api.loadOlder()},mode(value){requestMode=value},stats(){return{requests,aborts,loading:api.loadingOlder,error:api.olderError,first:api.rows[0]?.key,rows:api.rows.length}},frames};window.ready=true;
</script></body></html>`
let server, browser, ownsHtml = false
const failures = [], checks = [], samples = [], layoutSamples = []
try {
  await fs.writeFile(htmlPath, html, { flag: 'wx' }); ownsHtml = true
  await build({ configFile:false, root:root+'/web', logLevel:'error', build:{outDir:output,emptyOutDir:false,rollupOptions:{input:htmlPath}} })
  server = await preview({configFile:false,root:root+'/web',build:{outDir:output},preview:{host:'127.0.0.1',port:0},logLevel:'error'})
  browser = await chromium.launch({headless:true,executablePath:process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE||undefined})
  const page = await browser.newPage({viewport:{width:1100,height:760}});page.setDefaultTimeout(15000)
  const origin='http://127.0.0.1:'+server.httpServer.address().port, errors=[]
  page.on('pageerror',error=>errors.push(error.message))
  await page.route('**/*',route=>new URL(route.request().url()).origin===origin?route.continue():(errors.push('Unexpected external request'),route.abort()))
  await page.goto(origin+'/'+name);await page.waitForFunction(()=>window.ready)
  const mount=(...args)=>page.evaluate(args=>window.harness.mount(...args),args)
  const frames=()=>page.evaluate(()=>window.harness.frames())
  const first=()=>page.locator('[data-transcript-key]').first().getAttribute('data-transcript-key')
  const anchor=()=>page.evaluate(()=>{const box=document.querySelector('.messages'),top=box.getBoundingClientRect().top,row=[...box.querySelectorAll('[data-transcript-key]')].find(row=>row.getBoundingClientRect().bottom>top);return{key:row.dataset.transcriptKey,offset:row.getBoundingClientRect().top-top}})
  const stable=async (before,label)=>{const offset=await page.evaluate(key=>document.querySelector('[data-transcript-key="'+CSS.escape(key)+'"]').getBoundingClientRect().top-document.querySelector('.messages').getBoundingClientRect().top,before.key);assert.ok(Math.abs(offset-before.offset)<=2,label+': '+(offset-before.offset)+'px')}
  await mount(0);assert.equal((await page.evaluate(()=>window.harness.stats())).rows,0);assert.equal(await page.locator('#older').count(),0);checks.push('empty transcript has no historical rows or loader')
  await mount(19);assert.equal((await page.evaluate(()=>window.harness.stats())).rows,19);assert.equal(await page.locator('#older').count(),0);checks.push('history without summaries renders all rows with no loader')
  await mount(1);assert.equal((await page.evaluate(()=>window.harness.stats())).rows,1);checks.push('short history renders all rows')
  await page.locator('.messages').dispatchEvent('wheel',{deltaY:-100});await frames()
  for(let i=0;i<4;i++)await page.evaluate(()=>window.harness.summarize())
  assert.equal(await first(),'compaction:summary-59');checks.push('upward wheel in short unscrollable chat retains live summary trimming')
  await mount();const wheelStart=await page.locator('.messages').evaluate(el=>el.scrollTop);await page.locator('.messages').hover();await page.mouse.wheel(0,-300);await page.waitForFunction(start=>document.querySelector('.messages').scrollTop<start,wheelStart);await frames();const wheelAnchor=await anchor();await page.evaluate(()=>window.harness.stream(1));await stable(wheelAnchor,'native wheel then streaming');checks.push('native wheel preserves reading position through stream')

  await mount();assert.equal(await first(),'compaction:summary-179');checks.push('initial newest summary')
  await page.locator('.messages').evaluate(el=>{el.scrollTop=100;el.dispatchEvent(new Event('scroll',{bubbles:true}))});await frames();const before=await anchor()
  await page.locator('#older').dispatchEvent('click');await frames();assert.equal(await first(),'compaction:summary-159');await stable(before,'button prepend anchor');checks.push('one-chunk button and stable anchor')
  await page.evaluate(()=>window.harness.stream(1));await stable(before,'streaming while browsing');checks.push('streaming preserves reading position')
  await page.locator('.messages').evaluate(el=>{el.style.width='680px'});await frames();await stable(before,'resize anchor');checks.push('resize preserves anchor')
  const topAnchor=await page.locator('.messages').evaluate(el=>{el.scrollTop=0;const row=el.querySelector('[data-transcript-key]'),before={key:row.dataset.transcriptKey,offset:row.getBoundingClientRect().top-el.getBoundingClientRect().top};el.dispatchEvent(new Event('scroll',{bubbles:true}));return before});await frames();assert.equal(await first(),'compaction:summary-139');await stable(topAnchor,'top prepend anchor');checks.push('top scroll reveals one chunk with stable anchor')
  await page.locator('.messages').evaluate(el=>{el.scrollTop=el.scrollHeight;el.dispatchEvent(new Event('scroll',{bubbles:true}))});await frames();assert.equal(await first(),'compaction:summary-179');checks.push('return bottom releases expanded rows')
  await page.evaluate(()=>window.harness.summarize());assert.equal(await first(),'compaction:summary-199');checks.push('new summary trims at bottom')
  await page.locator('#older').focus();await page.keyboard.press('Enter');await frames();const summarizedAnchor=await anchor(),browsingFirst=await first();await page.evaluate(()=>window.harness.summarize());assert.equal(await first(),browsingFirst);await stable(summarizedAnchor,'summary while browsing');checks.push('keyboard load and new summary preserve browsed window')
  await page.locator('.messages').evaluate(el=>{el.querySelector('[data-transcript-key]').style.paddingBottom='240px'});await frames();await stable(summarizedAnchor,'delayed content growth');checks.push('delayed content growth above viewport preserves reading anchor')
  await page.evaluate(()=>window.harness.switch());assert.equal(await first(),'compaction:summary-219');checks.push('conversation switch resets window')
  await mount(200,false,true);await page.evaluate(()=>window.harness.mode('fail'));await page.locator('#older').click();await page.getByRole('alert').waitFor();assert.equal(await first(),'compaction:summary-179')
  await page.evaluate(()=>window.harness.mode('success'));await page.locator('#older').click();await page.waitForFunction(()=>!window.harness.stats().loading);assert.equal(await first(),'compaction:summary-159');checks.push('metadata failure and retry')
  await mount(200,false,true);await page.evaluate(()=>window.harness.mode('pending'));await page.locator('#older').click();await page.waitForFunction(()=>window.harness.stats().loading);const pendingRequests=(await page.evaluate(()=>window.harness.stats())).requests;await page.evaluate(()=>{for(let i=0;i<20;i++)window.harness.load()});await page.evaluate(()=>window.harness.stream(2));assert.equal((await page.evaluate(()=>window.harness.stats())).requests,pendingRequests);checks.push('rapid repeated load and streaming keep one metadata request');await page.evaluate(()=>window.harness.switch());assert.equal((await page.evaluate(()=>window.harness.stats())).aborts,1);const cancelled=await page.evaluate(()=>window.harness.stats());await page.evaluate(()=>window.harness.switch('a'));const returned=await page.evaluate(()=>window.harness.stats());assert.equal(returned.loading,false);assert.equal(returned.error,null);assert.equal(returned.requests,cancelled.requests);assert.equal(await first(),'compaction:summary-179');checks.push('navigation cancels metadata request and returning does not resurrect it')
  await mount(200,false,true);const beforeCancel=await page.evaluate(()=>window.harness.stats());await page.locator('#older').click();await page.waitForFunction(()=>window.harness.stats().loading);await page.locator('#bottom').click();await frames();const afterCancel=await page.evaluate(()=>window.harness.stats());assert.equal(afterCancel.aborts,beforeCancel.aborts+1);assert.equal(afterCancel.loading,false);assert.equal(afterCancel.first,'compaction:summary-179');checks.push('returning to latest cancels pending older metadata')
  await page.evaluate(()=>window.harness.mode('success'))
  await mount();await page.locator('.messages').evaluate(el=>{el.tabIndex=0;el.focus()});await page.keyboard.press('Home');await page.waitForFunction(()=>window.harness.stats().first==='compaction:summary-159').catch(async error=>{console.error('Home state',await page.evaluate(()=>({...window.harness.stats(),top:document.querySelector('.messages').scrollTop,focused:document.activeElement?.className})));throw error});checks.push('native keyboard Home reveals one older section')
  await mount();await page.locator('.messages').evaluate(el=>{el.scrollTop=100;el.dispatchEvent(new Event('scroll',{bubbles:true}))});await frames();await page.evaluate(async()=>{const el=document.querySelector('.messages');el.dispatchEvent(new Event('touchmove',{bubbles:true}));el.scrollTop=0;await window.harness.stream(1);el.dispatchEvent(new Event('scroll',{bubbles:true}))});await frames();assert.equal(await first(),'compaction:summary-159');checks.push('touch-marked top arrival preceding a streamed commit still loads history')
  await mount(30);await page.evaluate(()=>window.harness.retainQuestion());const response=page.getByPlaceholder('Type your response…');await response.fill('Keep this unsent release plan')
  // fill scrolls the card into view, a user scroll that keeps the browsed window (no unloading) once its
  // event is handled, which raced the summaries below. Summaries unload history only while following
  // the latest rows, so return there explicitly and wait until the transcript is at its bottom.
  await page.locator('#bottom').click();await page.waitForFunction(()=>{const box=document.querySelector('.messages');return box.scrollHeight-box.clientHeight-box.scrollTop<=1});await frames()
  for(let i=0;i<4;i++)await page.evaluate(()=>window.harness.summarize());assert.equal(await response.inputValue(),'Keep this unsent release plan');const pruned=await page.evaluate(()=>window.harness.stats());assert.ok(pruned.rows<70,JSON.stringify(pruned));assert.equal(await page.locator('[data-transcript-key="message:row-3"]').count(),0);checks.push('pending question retains unsent draft while summaries unload surrounding old history')
  await page.locator('#older').dispatchEvent('click');await frames();await page.locator('#bottom').click();await frames();assert.equal(await response.inputValue(),'Keep this unsent release plan');await page.getByRole('radio',{name:'Staged rollout'}).check();await page.evaluate(()=>window.harness.summarize());await page.locator('#bottom').click();await frames();assert.equal(await page.getByRole('radio',{name:'Staged rollout'}).isChecked(),true);checks.push('pending question custom text and choice survive older reveal and pruning')
  await page.evaluate(()=>window.harness.retainQuestion(false));assert.equal(await page.getByRole('article',{name:'Assistant question'}).count(),0);assert.equal(await page.locator('[data-transcript-key="message:row-2"]').count(),0);checks.push('resolved question releases retained historical component')
  // Size changes outside the transcript rows (streamed partials, expanded details, parent-only
  // renders) are followed through ResizeObserver, not a forced layout on every parent commit.
  const scenario=(kind,n=5)=>page.evaluate(([kind,n])=>window.harness.layoutScenario(kind,n),[kind,n])
  await mount(200);for(const kind of ['burst','toggle','unrelated']){const result=await scenario(kind);assert.ok(Math.abs(result.bottomGap)<=1,kind+' bottom follow gap '+result.bottomGap)}checks.push('followed bottom survives streamed bursts, expanded details and parent-only renders')
  await mount();await page.locator('.messages').evaluate(el=>{el.scrollTop=100;el.dispatchEvent(new Event('scroll',{bubbles:true}))});await frames();const browsed=await anchor()
  for(const kind of ['toggle','unrelated','burst','toggle'])await scenario(kind,kind==='toggle'?1:5)
  await stable(browsed,'detail toggles and parent renders while browsing');checks.push('reading anchor survives detail toggles, parent-only renders and streaming')
  // Overflowing Markdown code/table blocks become named keyboard-focusable regions; fitting ones add no tab stop.
  await mount(20);const region=()=>page.locator('.partial-assistant .assistant-message-body .code-block > pre, .partial-assistant .assistant-message-table-scroll').evaluateAll(els=>els.map(el=>({tag:el.tagName,tabIndex:el.getAttribute('tabindex'),role:el.getAttribute('role'),label:el.getAttribute('aria-label'),overflow:el.scrollWidth>el.clientWidth})))
  await page.evaluate(()=>window.harness.setPartial('~~~\nshort\n~~~'));assert.deepEqual(await region(),[{tag:'PRE',tabIndex:null,role:null,label:null,overflow:false}])
  await page.evaluate(()=>window.harness.setPartial('~~~\n'+'wide '.repeat(400)+'\n~~~'));assert.deepEqual(await region(),[{tag:'PRE',tabIndex:'0',role:'region',label:'Code block',overflow:true}])
  await page.locator('.partial-assistant pre').focus();assert.equal(await page.evaluate(()=>document.activeElement?.tagName),'PRE')
  await page.evaluate(() => window.harness.setPartial('|Time|Activity|Location|\n|---|---|---|\n|9:00|Check-in and coffee|Courtyard|'))
  const wide = page.viewportSize()
  await page.setViewportSize({ width: 320, height: 700 })
  await page.locator('#root').evaluate(root => { root.style.width = '100%' })
  await frames()
  assert.deepEqual(await region(), [{ tag:'DIV', tabIndex:null, role:null, label:null, overflow:false }])
  await page.locator('#root').evaluate(root => { root.style.removeProperty('width') })
  await page.setViewportSize(wide)
  await frames()
  checks.push('a simple three-column reply fits a small phone without a horizontal table scroll')
  await page.evaluate(()=>window.harness.setPartial('|'+Array.from({length:30},(_,i)=>'Column '+i).join('|')+'|\n|'+'---|'.repeat(30)+'\n|'+'value|'.repeat(30)))
  assert.deepEqual(await region(),[{tag:'DIV',tabIndex:'0',role:'region',label:'Table',overflow:true}]);checks.push('overflowing code and table blocks are named keyboard-focusable regions; fitting blocks add no tab stop')
  const cdp=await page.context().newCDPSession(page);await cdp.send('Performance.enable')
  const metrics=async()=>Object.fromEntries((await cdp.send('Performance.getMetrics')).metrics.map(m=>[m.name,m.value]))
  // Output blocks inside closed <details> are not rendered: reading their overflow would force a
  // style and layout pass per block (older history mounts hundreds of collapsed tool rows at once).
  {const before=await metrics();const focusable=await page.evaluate(()=>window.harness.collapsed(300));const after=await metrics()
    assert.equal(focusable,0);assert.ok(after.LayoutCount-before.LayoutCount<20,'layouts while mounting 300 collapsed blocks: '+(after.LayoutCount-before.LayoutCount))
    assert.equal(await page.evaluate(()=>window.harness.openCollapsed()),300);checks.push('collapsed overflowing blocks force no per-block layout and become keyboard regions once opened')}
  for(let repetition=0;repetition<6;repetition++)for(const all of repetition%2?[false,true]:[true,false]){
    await mount(2000,all)
    for(const kind of ['burst','unrelated','toggle']){const before=await metrics();const result=await scenario(kind,kind==='toggle'?1:5);const after=await metrics()
      layoutSamples.push({count:2000,mode:all?'all':'window',kind,repetition,commit:result.commit,layouts:after.LayoutCount-before.LayoutCount,layoutMs:(after.LayoutDuration-before.LayoutDuration)*1000,styleRecalcs:after.RecalcStyleCount-before.RecalcStyleCount})}
  }
  for(const count of [200,2000]){
    for(const all of [true,false]){await mount(count,all);await page.evaluate(()=>window.harness.stream(0))}
    for(let repetition=0;repetition<6;repetition++)for(const all of repetition%2?[false,true]:[true,false]){
      const initial=await mount(count,all);samples.push({count,mode:all?'all':'window',phase:'mount',repetition,...initial})
      for(let update=0;update<3;update++)samples.push({count,mode:all?'all':'window',phase:'stream',repetition,update,...await page.evaluate(i=>window.harness.stream(i),update)})
    }
  }
  assert.deepEqual(errors,[])
  const percentile=(values,p)=>[...values].sort((a,b)=>a-b)[Math.ceil(values.length*p)-1]
  const summaries=[]
  for(const count of [200,2000])for(const mode of ['all','window'])for(const phase of ['mount','stream']){const group=samples.filter(s=>s.count===count&&s.mode===mode&&s.phase===phase);summaries.push({count,mode,phase,n:group.length,commitMedianMs:percentile(group.map(s=>s.commit),.5),commitP95Ms:percentile(group.map(s=>s.commit),.95),settledMedianMs:percentile(group.map(s=>s.settled),.5),settledP95Ms:percentile(group.map(s=>s.settled),.95),domMedian:percentile(group.map(s=>s.dom),.5)})}
  const layoutSummaries=[]
  for(const mode of ['all','window'])for(const kind of ['burst','unrelated','toggle']){const group=layoutSamples.filter(s=>s.mode===mode&&s.kind===kind);layoutSummaries.push({count:2000,mode,kind,n:group.length,commitMedianMs:percentile(group.map(s=>s.commit),.5),layoutsMedian:percentile(group.map(s=>s.layouts),.5),layoutMsMedian:percentile(group.map(s=>s.layoutMs),.5),layoutMsP95:percentile(group.map(s=>s.layoutMs),.95)})}
  const sources=Object.fromEntries(await Promise.all(['web/src/useChatHistory.ts','web/src/transcriptWindow.ts','web/src/transcriptView.ts','web/src/messageBody.ts','web/src/styles.css','web/src/AppPrimitives.tsx','scripts/test-chat-history.mjs'].map(async source=>[source,createHash('sha256').update(await fs.readFile(root+'/'+source)).digest('hex')])))
  const report={sources,environment:{react:require(root+'/web/node_modules/react/package.json').version,vite:require(root+'/web/node_modules/vite/package.json').version,reactMarkdown:require(root+'/web/node_modules/react-markdown/package.json').version,node:process.version,chromium:browser.version(),platform:process.platform,architecture:process.arch,cpu:os.cpus()[0]?.model,productionBuild:true,viewport:{width:1100,height:760},method:'One warmup per size/mode, six alternating paired fresh mounts, three cached-transcript streaming commits per mount. Same real React/MessageBody/styles for both. Commit includes synchronous React work and forced layout; settled includes two animation frames. Synthetic deterministic mixed transcript, 20 items per summary. No network or performance pass threshold. Warm browser/module cache; fresh React roots. GC and background load are uncontrolled and retained in raw variability. Six mount samples mean reported p95 is the sample maximum, not a population tail guarantee. Layout scenarios (2000 rows, six alternating fresh mounts per mode): five consecutive commits (streamed partial burst, parent-only update) or one (detail toggle) per sample; Chrome DevTools Performance LayoutCount/LayoutDuration deltas include the two settle frames.'},checks,summaries,layoutSummaries,samples,layoutSamples}
  if(process.env.HARNESS_HISTORY_REPORT)await fs.writeFile(process.env.HARNESS_HISTORY_REPORT,JSON.stringify(report,null,2)+'\n')
  console.log(JSON.stringify(report,null,2))
}catch(error){failures.push(error)}finally{
  const cleanup=await Promise.allSettled([browser?.close(),server?new Promise((resolve,reject)=>server.httpServer.close(error=>error?reject(error):resolve())):undefined,ownsHtml?fs.unlink(htmlPath):undefined,fs.rm(output,{recursive:true,force:true})])
  for(const result of cleanup)if(result.status==='rejected')failures.push(result.reason)
}
if(failures.length)throw new AggregateError(failures,'Chat history checks failed.')
