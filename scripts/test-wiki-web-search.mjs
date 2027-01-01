// Production App integration with isolated HTTP fixtures; never contacts a live service.
import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { attentionPage } from './attention-test-fixture.mjs'
import { installSessionRoutes } from './session-test-fixture.mjs'
import { webAppBuild } from './web-build-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const app = await webAppBuild('harness-wiki-web-search-'), { output } = app
let server, browser
const checks = [], failures = []
try {
  await app.build()
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const page = await browser.newPage({ viewport: { width: 1300, height: 900 } })
  page.setDefaultTimeout(15000)
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const errors = []
  page.on('pageerror', error => errors.push(error.message))
  const settings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000, compactionEnableThinking: false, revision: 7 }
  const agentId='11111111-1111-4111-8111-111111111111', pageA='22222222-2222-4222-8222-222222222222', pageB='33333333-3333-4333-8333-333333333333'
  const wikiBase='/api/agents/'+agentId+'/memory-wiki', stamp='2026-09-14T00:00:00Z'
  const wikiPages=[{id:pageA,path:'systems/database',title:'Database',createdAt:stamp,updatedAt:stamp},{id:pageB,path:'systems/operations',title:'Operations',createdAt:stamp,updatedAt:stamp}]
  const relatedPage={id:'88888888-8888-4888-8888-888888888888',path:'home/cellar',title:'Cellar',createdAt:stamp,updatedAt:stamp}
  let relatedGate=null, failRelated=false
  const wikiRequests=[], searchWrites=[], editWrites=[]
  // Memory status: unavailable until a check supplies one (the first checks cover the Wiki without it).
  let maintenanceStatus=null
  const conversationId='44444444-4444-4444-8444-444444444444', editId='55555555-5555-4555-8555-555555555555'
  const hours=(count)=>new Date(Date.now()+count*3600000).toISOString()
  const routine=(extra)=>({status:'succeeded',cutoffAt:hours(-10),conversationId:null,providerCalls:7,callLimit:null,processedCount:12,skippedCount:0,targetRevision:null,targetPageCount:0,databasePages:0,databasePageLimit:null,candidateCount:0,ambiguousCount:0,chunkCount:0,consolidationComplete:true,embeddingUnavailable:false,attempts:0,lastError:null,completedAt:hours(-9),lastSucceededAt:hours(-9),nextDueAt:hours(14),...extra})
  const transcript=(title,extra)=>({conversationId:conversationId.replace(/4$/,String(title.length%10)),title,backlogMessages:12,openPages:0,stageOnePages:0,stageTwoPages:0,nextEligibleAt:null,lastDreamedAt:null,activeStatus:null,newMessages:0,newMessagesEligibleAt:null,lastRunStatus:null,lastRunError:null,lastRunAt:null,nextRunState:'none',nextRunAt:null,...extra})
  const richMaintenance=()=>({
    curation:{readyExplicit:1,readyDream:3,delayed:0,processing:0,failed:0,oldestReadyAt:null,nextRetryAt:null,state:'ready',completed:5,applied:4,alreadyRepresented:1,notRetained:0,headLastError:null,failedErrors:[]},
    pageCount:2,dreamBacklog:112,pendingDreamPages:1,delayedDreamPages:1,stageOnePages:0,stageTwoPages:1,activeDreamTranscripts:0,unprocessableDreamMessages:0,idleHours:8,maintenanceTimeZone:'America/Chicago',
    nextCycleAt:hours(14),dreamHeldForCuration:false,dreamCandidateHoldLimit:100,quarantinedIndexSources:0,transcriptsTruncated:false,
    consolidationAssuranceDays:30,consolidationTargetCatchUpDays:7,consolidationHardCallLimit:24,consolidationProgress:null,
    transcripts:[
      transcript('Fresh talk',{newMessages:12,newMessagesEligibleAt:hours(-2),nextRunState:'next_midnight',nextRunAt:hours(14)}),
      transcript('Long project',{backlogMessages:100,openPages:1,stageTwoPages:1,nextEligibleAt:hours(14),lastDreamedAt:hours(-9),lastRunStatus:'succeeded',lastRunAt:hours(-9),nextRunState:'next_stage',nextRunAt:hours(14)}),
      transcript('Broken',{lastRunStatus:'failed',lastRunError:'provider_timeout',lastRunAt:hours(-9),nextRunState:'after_failure',nextRunAt:hours(14)})],
    dream:routine({conversationId}),consolidation:routine({callLimit:6,providerCalls:2,databasePageLimit:2048})})
  let edits=[]
  // Page history: one curator change of the Database page, restorable once its revision is sent back.
  const historyId='66666666-6666-4666-8666-666666666666', historyWrites=[]
  let historyEntries=[{id:historyId,pageId:pageA,change:'updated',path:'systems/database',title:'Database',revision:4,changedAt:hours(-1),cause:'curation',
    requestIds:[editId],maintenanceRunId:null,restoredFrom:null,withdrawnAt:null,keptUntil:hours(719),bytes:30}]
  let repeatCursor=false, failSearchTest=false, searchRevision=1, noAgents=false
  let search={settings:{revision:'10000000-0000-0000-0000-000000000001',enabled:false,keyConfigured:false,safeSearch:'moderate',country:'US',language:'en',countries:['US','GB'],languages:['en','de']},availability:{state:'disabled',checkedAt:null,detail:null,retryAt:null}}
  await page.route('**/*', async route => {
    const request = route.request(), url = new URL(request.url()), pathname = url.pathname
    if (url.origin !== origin) { errors.push('Unexpected external request: ' + url.origin); return route.abort() }
    if (!pathname.startsWith('/api/')) return route.continue()
    if (pathname==='/api/agents') return route.fulfill({json:noAgents?[]:[{id:agentId,ownerUserId:'fixture-user',name:'Fixture agent',systemPrompt:''}]})
    if (pathname==='/api/projects') return route.fulfill({json:[]})
    if (pathname==='/api/conversations') return route.fulfill({json:{conversations:[],nextCursor:null}})
    if (pathname==='/api/agents/'+agentId+'/memory-index') return route.fulfill({json:{pending:0,running:0,retrying:0,quarantined:0,maxAttempts:8,failures:[]}})
    if (pathname.startsWith(wikiBase)) {
      wikiRequests.push(url)
      if(pathname.endsWith('/maintenance'))return maintenanceStatus?route.fulfill({json:maintenanceStatus}):route.fulfill({status:503,json:{error:'Maintenance unavailable in fixture'}})
      if(pathname.endsWith('/edits')){
        if(request.method()==='GET')return route.fulfill({json:{edits}})
        const body=request.postDataJSON();editWrites.push(body)
        edits=[{id:editId,action:body.action,snippet:body.content.slice(0,240),truncated:body.content.length>240,status:'pending',outcome:null,pagePaths:[],error:null,createdAt:hours(0),updatedAt:hours(0)},...edits]
        return route.fulfill({status:202,json:{id:editId,action:body.action,curationStatus:'pending',searchableNow:body.action==='remember'}})
      }
      if(pathname===wikiBase+'/history'||pathname===wikiBase+'/pages/'+pageA+'/history')return route.fulfill({json:{entries:historyEntries,nextCursor:null,retentionDays:30,withdrawnRetentionDays:7}})
      if(pathname===wikiBase+'/history/'+historyId)return route.fulfill({json:{entry:historyEntries.find(entry=>entry.id===historyId),
        markdown:'Primary on host A.\nBackups nightly.',after:'page',afterTitle:'Database',afterMarkdown:'Primary on host B.\nBackups nightly.',currentRevision:9}})
      if(pathname===wikiBase+'/history/'+historyId+'/restore'){
        historyWrites.push(request.postDataJSON())
        historyEntries=[{...historyEntries[0],id:'77777777-7777-4777-8777-777777777777',cause:'restore',restoredFrom:historyId,revision:9,changedAt:hours(0)},...historyEntries]
        return route.fulfill({json:{restored:true,page:{id:pageA,path:'systems/database',title:'Database',revision:10,updatedAt:hours(0)}}})
      }
      if(pathname.endsWith('/related')){
        await relatedGate
        return failRelated?route.fulfill({status:503,json:{error:'Controlled related failure'}}):route.fulfill({json:{pages:/nothing/.test(url.searchParams.get('query'))?[]:[relatedPage]}})
      }
      if(pathname.endsWith('/directory')&&/room|nothing/.test(url.searchParams.get('query')))return route.fulfill({json:{pages:[],hasMore:false,nextCursor:null}})
      if(pathname.endsWith('/directory'))return route.fulfill({json:{pages:[wikiPages[url.searchParams.has('after')?1:0]],hasMore:!url.searchParams.has('after')||repeatCursor,nextCursor:!url.searchParams.has('after')||repeatCursor?'next':null}})
      if(pathname.endsWith('/links'))return route.fulfill({json:{backlinks:[],missingTargets:[],lint:[],incomplete:false,updatedAt:stamp}})
      const selected=pathname.endsWith('/'+pageA)?wikiPages[0]:pathname.endsWith('/'+relatedPage.id)?relatedPage:wikiPages[1]
      return route.fulfill({json:{...selected,markdown:'[Related page](wiki:systems/operations) and [External docs](https://example.invalid/docs), with a note[^é].\n\n[^é]: The note itself.'}})
    }
    if(pathname==='/api/web-search/settings'||pathname==='/api/web-search/test'){
      if(request.method()==='PUT'){
        const body=request.postDataJSON();searchWrites.push(body);assert.equal(body.expectedRevision,search.settings.revision)
        search={settings:{...search.settings,revision:'10000000-0000-0000-0000-'+String(++searchRevision).padStart(12,'0'),enabled:body.enabled,safeSearch:body.safeSearch,country:body.country,language:body.language,keyConfigured:body.keyAction==='remove'?false:body.keyAction==='replace'?true:search.settings.keyConfigured},availability:{state:'configured',checkedAt:null,detail:null,retryAt:null}}
      }
      if(pathname.endsWith('/test')){
        assert.deepEqual(request.postDataJSON(),{expectedRevision:search.settings.revision})
        if(failSearchTest)return route.fulfill({status:401,json:{error:'Controlled credential rejection'}})
        search={...search,availability:{state:'available',checkedAt:stamp,detail:null,retryAt:null}}
      }
      return route.fulfill({json:search})
    }
    if (pathname === '/api/settings') return route.fulfill({ json: settings })
    if (pathname === '/api/provider/status') return route.fulfill({ json: { provider: 'Fixture', model: 'Fixture model', status: 'reachable', contextMaximum: 131072, contextCapabilityStatus: 'available', compatibilityStatus: 'compatible', reservedCompletionTokens: settings.reservedCompletionTokens, exactPromptCountingStatus: 'not_probed' } })
    if (pathname === '/api/health/live') return route.fulfill({ json: { status: 'live' } })
    if (pathname === '/api/health/ready') return route.fulfill({ json: { status: 'ready', database: 'ready' } })
    if (pathname === '/api/me') return route.fulfill({ json: { id: 'fixture-user', displayName: 'Fixture user' } })
    if (pathname === '/api/admin/providers') return route.fulfill({ json: { providers: [], unavailableDefaultRoles: [] } })
    if (['/api/providers', '/api/provider-plugins', '/api/channel-plugins', '/api/channel-accounts', '/api/channel-bindings'].includes(pathname)) return route.fulfill({ json: [] })
    if (pathname === '/api/push/configuration') return route.fulfill({ json: { available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true } })
    if (pathname === '/api/notifications/state/v2') return route.fulfill({ json: attentionPage(url) })
    if (pathname === '/api/notifications/events/v2') return route.fulfill({ contentType: 'text/event-stream', body: ': isolated fixture\n\n' })
    if (pathname === '/api/https') return route.fulfill({ json: { supported: false, configured: false, state: 'unavailable', hostname: null } })
    if (pathname === '/api/storage') return route.fulfill({ status: 503, json: { error: 'Storage is outside this isolated fixture.' } })
    if (pathname === '/api/skills/settings') return route.fulfill({ json: { mode: 'shadow' } })
    errors.push('Unexpected API request: ' + request.method() + ' ' + pathname)
    return route.fulfill({ status: 404, json: { error: 'Unexpected fixture route' } })
  })
  await installSessionRoutes(page)
  await page.goto(origin)
  await page.getByRole('button', { name: 'Memory Wiki', exact: true }).click()
  await page.locator('#wiki-page-title').filter({hasText:'Database'}).waitFor()
  await page.getByLabel('Search pages').fill('systems')
  await page.getByRole('button', {name:'Search',exact:true}).click()
  await page.getByRole('navigation', { name: 'Wiki topics' }).getByRole('button', { name: /Database.*systems\/database/ }).waitFor()
  checks.push('Search shows the full path of a matching page without requiring folder navigation')
  const focused=(selector)=>page.waitForFunction(value=>document.activeElement?.matches(value),selector)
  await page.getByRole('button', {name:'Next topics',exact:true}).click()
  await page.locator('#wiki-page-title').filter({hasText:'Operations'}).waitFor()
  await focused('.wiki-topic-navigator') // The last page has no further topics: its button stays disabled.
  assert.equal(await page.getByRole('button',{name:'Previous topics',exact:true}).isEnabled(),true)
  await page.getByRole('navigation',{name:'Wiki topic path'}).getByRole('button',{name:'systems',exact:true}).click()
  await page.locator('#wiki-page-title').filter({hasText:'Database'}).waitFor()
  assert.equal(await page.getByRole('button',{name:'Previous topics',exact:true}).isDisabled(),true)
  assert.equal(await page.getByRole('button',{name:'Next topics',exact:true}).isEnabled(),true)
  checks.push('Real App topic breadcrumb resets same-query pagination without stale Previous cursors or a stuck spinner')
  await page.getByRole('button',{name:'Related page',exact:true}).click()
  await page.locator('#wiki-page-title').filter({hasText:'Operations'}).waitFor()
  assert.ok(wikiRequests.some(url=>url.pathname.endsWith('/page')&&url.searchParams.get('path')==='systems/operations'))
  await focused('.memory-wiki-content') // The link went with the page that held it.
  assert.equal(await page.getByRole('link',{name:'External docs',exact:true}).getAttribute('target'),'_blank')
  checks.push('Internal Wiki Markdown references use owned path requests while external links remain separate')
  const route=await page.evaluate(()=>location.hash),tabs=page.context().pages().length
  await page.getByRole('link',{name:'1',exact:true}).click()
  assert.match(await page.evaluate(()=>document.activeElement.textContent),/^\s*The note itself\./)
  await page.keyboard.press('Tab')
  await page.keyboard.press('Enter')
  assert.equal(await page.evaluate(()=>document.activeElement.id),'user-content-fnref-%C3%A9')
  assert.deepEqual([await page.evaluate(()=>location.hash),page.context().pages().length],[route,tabs])
  checks.push('A footnote link moves focus to its note and back without leaving the page or its route')
  repeatCursor=true
  await page.getByRole('button',{name:'Next topics',exact:true}).click()
  await page.getByRole('alert').filter({hasText:'pagination did not advance'}).waitFor()
  assert.equal(await page.getByRole('button',{name:'Next topics',exact:true}).isDisabled(),true)
  repeatCursor=false
  await page.getByRole('button',{name:'Refresh pages',exact:true}).click()
  await page.locator('#wiki-page-title').filter({hasText:'Operations'}).waitFor()
  checks.push('Nonadvancing Wiki response is a recoverable error and Refresh restarts the bounded request')
  // Search can be left again without retyping.
  await page.getByRole('button',{name:'Show all pages',exact:true}).click()
  await page.locator('#wiki-page-title').filter({hasText:'Database'}).waitFor()
  assert.equal(await page.getByLabel('Search pages').inputValue(),'')
  assert.equal(await page.getByRole('button',{name:'Show all pages',exact:true}).count(),0)
  checks.push('Show all pages leaves a search and returns to the first directory page')

  // Related pages: only for a search that was sent, below its results, and never in their way.
  const relatedAsked=()=>wikiRequests.filter(url=>url.pathname.endsWith('/related')).map(url=>url.searchParams.get('query'))
  const relatedPages=page.getByRole('region',{name:'Related pages'})
  const before=relatedAsked().length
  assert.equal(await relatedPages.count(),0)
  let openRelated
  relatedGate=new Promise(resolve=>{openRelated=resolve})
  await page.getByLabel('Search pages').fill('warm room')
  assert.equal(relatedAsked().length,before)
  await page.getByLabel('Search pages').press('Enter')
  await page.getByText('No page matches this search.',{exact:true}).waitFor()
  await relatedPages.getByRole('status').filter({hasText:'Looking'}).waitFor()
  openRelated();relatedGate=null
  await relatedPages.getByRole('button',{name:/Cellar.*home\/cellar/}).click()
  await page.locator('#wiki-page-title').filter({hasText:'Cellar'}).waitFor()
  assert.equal(await relatedPages.getByRole('button',{name:/Cellar/}).getAttribute('aria-current'),'true')
  // They outlive a look at another view, without being asked for again.
  await page.getByRole('button',{name:'Account',exact:true}).first().click()
  await page.getByRole('button',{name:'Memory Wiki',exact:true}).click()
  await relatedPages.getByRole('button',{name:/Cellar/}).waitFor()
  await page.locator('#wiki-page-title').filter({hasText:'Cellar'}).waitFor()
  assert.deepEqual(relatedAsked().slice(before),['warm room'])
  await page.getByLabel('Search pages').fill('nothing')
  await page.getByRole('button',{name:'Search',exact:true}).click()
  await relatedPages.getByRole('status').filter({hasText:'None found'}).waitFor()
  failRelated=true
  await page.getByLabel('Search pages').fill('room')
  await page.getByRole('button',{name:'Search',exact:true}).click()
  await relatedPages.getByRole('alert').filter({hasText:'Controlled related failure'}).waitFor()
  failRelated=false
  await relatedPages.getByRole('button',{name:'Try again',exact:true}).press('Enter')
  await relatedPages.getByRole('button',{name:/Cellar/}).waitFor()
  await page.waitForFunction(()=>document.activeElement?.classList.contains('wiki-related'))
  await page.getByRole('button',{name:'Show all pages',exact:true}).click()
  await page.locator('#wiki-page-title').filter({hasText:'Database'}).waitFor()
  assert.equal(await relatedPages.count(),0)
  checks.push('A sent Wiki search lists related pages below its results; typing, a second look and Show all pages ask for none')

  // Memory status: unavailable is said as such; then the page explains each conversation's wait.
  const statusRow=page.getByRole('button',{name:/^Memory status/})
  assert.match(await statusRow.textContent(),/Unavailable/)
  maintenanceStatus=richMaintenance()
  await statusRow.click()
  const status=page.getByRole('region',{name:'Memory status'})
  await status.getByRole('heading',{name:'Memory status is unavailable'}).waitFor()
  await status.getByRole('button',{name:'Refresh',exact:true}).first().click()
  const dreaming=status.getByRole('region',{name:'Dreaming'})
  await dreaming.waitFor()
  assert.match(await dreaming.innerText(),/NEXT RUN\s+.+\(in 14 hours\), midnight America\/Chicago time/i)
  const rows=await dreaming.getByRole('table',{name:'Conversations waiting for Dreaming'}).locator('tbody tr').allInnerTexts()
  assert.equal(rows.length,3)
  // Listed by what happens first: the failed one, then the soonest review, then by title.
  assert.match(rows[1],/^Fresh talk\nNever reviewed\s+12 messages · none reviewed yet\t.+\(in 14 hours\)\tNew messages are reviewed at the next midnight: full batches always, the rest once the conversation has been quiet for 8 hours\.$/)
  assert.match(rows[2],/^Long project\nLast reviewed 9 hours ago\s+100 messages\t.+\(in 14 hours\)\tA batch continues its review at the next midnight \(a skill review can wait a night for skill learning to finish with the conversation\)\.$/)
  assert.match(rows[0],/^Broken\n[\s\S]+\tThe last review failed \(provider timed out\); it is tried again at the next midnight\.$/)
  assert.doesNotMatch(await status.innerText(),/provider_timeout|next_midnight|next_stage|ordered_head|of 3/)
  assert.match(await statusRow.textContent(),/2 pages · Dreaming in 14 hours/)
  checks.push('Memory status says when Dreaming runs next and, per conversation, when it is reviewed and why not sooner')

  // A request from the status page enters the queue once and appears under Recent requests.
  const requests=status.getByRole('region',{name:'Memory requests'})
  await requests.getByText('No requests yet.',{exact:false}).waitFor()
  await requests.getByRole('radio',{name:'Forget'}).check()
  await requests.getByRole('textbox',{name:'Forget'}).fill('  the old VPN hint  ')
  await requests.getByRole('button',{name:'Forget this',exact:true}).click()
  await requests.getByRole('status').filter({hasText:'Queued.'}).waitFor()
  assert.deepEqual(editWrites,[{action:'forget',content:'the old VPN hint'}])
  // "Queued." shows when the request is accepted; the list is read again after that (MemoryRequestList's revision), so
  // wait for its first row before reading it.
  const recent=requests.getByRole('list',{name:'Recent requests'}).getByRole('listitem')
  await recent.first().waitFor()
  assert.match((await recent.allInnerTexts())[0],/^Waiting for the curator\s*Forget\s*now\s*the old VPN hint$/)
  assert.equal(await requests.getByRole('textbox',{name:'Forget'}).inputValue(),'')
  await focused('.memory-request-form textarea')
  checks.push('A memory request from Memory status is queued once, trimmed, and listed with its state')

  // Recent Wiki changes: a change opens as a line diff, and Restore asks first, then sends the revision it showed.
  const changes=status.getByRole('region',{name:'Recent Wiki changes'})
  const change=changes.getByRole('list',{name:'Recent Wiki changes'}).getByRole('listitem').first()
  await change.waitFor()
  assert.match(await change.innerText(),/^Changed\s*systems\/database\s*by the curator\s*1 hour ago/)
  await change.getByRole('button',{name:'View change',exact:true}).click()
  const diff=change.getByLabel('Line changes')
  await diff.waitFor()
  assert.equal((await diff.innerText()).trimEnd(),'− Primary on host A.\n+ Primary on host B.\n  Backups nightly.')
  await change.getByRole('button',{name:'Restore this version',exact:true}).click()
  assert.deepEqual(historyWrites,[])
  await change.getByRole('button',{name:'Confirm restoring systems/database',exact:true}).click()
  await changes.getByRole('list',{name:'Recent Wiki changes'}).getByRole('listitem').filter({hasText:'by a restore'}).waitFor()
  assert.deepEqual(historyWrites,[{expectedRevision:9,confirmWithdrawn:false}])
  await focused('.wiki-history-list > li') // The opened change closed with its Restore button.
  checks.push('Recent Wiki changes shows a change as a line diff and restores the earlier version only after confirmation, with the shown revision')

  // A request about one page names the page; choosing a page leaves the status page.
  await page.getByRole('navigation',{name:'Wiki topics'}).getByRole('button',{name:/Database/}).click()
  await page.locator('#wiki-page-title').filter({hasText:'Database'}).waitFor()
  assert.equal(await statusRow.getAttribute('aria-current'),null)
  const pageRequest=page.locator('details.wiki-page-request')
  await pageRequest.locator('summary').click()
  assert.equal(await pageRequest.getByRole('radio',{name:'Correct'}).isChecked(),true)
  assert.equal(await pageRequest.getByRole('button',{name:'Send correction',exact:true}).isDisabled(),true)
  await pageRequest.getByRole('textbox',{name:'Correct'}).fill('The primary moved to host B.')
  const pageHistory=page.locator('details.wiki-page-history')
  const pageReads=()=>wikiRequests.filter(url=>url.pathname===wikiBase+'/pages/'+pageA+'/history').length
  assert.equal(pageReads(),0)
  await pageHistory.locator('summary').click()
  await pageHistory.getByRole('button',{name:'View change',exact:true}).first().waitFor()
  assert.equal(pageReads(),1)
  checks.push('Page history opens on demand for the selected page without losing the correction draft')
  await statusRow.click()
  await page.getByRole('button',{name:'Keep editing',exact:true}).click()
  assert.equal(await pageRequest.getByRole('textbox',{name:'Correct'}).inputValue(),'The primary moved to host B.')
  await pageRequest.getByRole('button',{name:'Send correction',exact:true}).click()
  await pageRequest.getByRole('status').filter({hasText:'Queued.'}).waitFor()
  assert.deepEqual(editWrites.at(-1),{action:'revise',content:'On the Wiki page "Database" (systems/database): The primary moved to host B.'})
  assert.equal(editWrites.length,2)
  checks.push('A correction sent from a Wiki page names that page for the curator')

  await page.getByRole('button',{name:'Settings',exact:true}).click()
  await page.getByRole('button',{name:'Web Search Brave API key and search defaults',exact:true}).click()
  await page.getByRole('heading',{name:'Brave Web Search',exact:true}).waitFor()
  const key=page.locator('#web-search-key'), saveSearch=page.getByRole('button',{name:'Save Web Search settings',exact:true})
  await key.waitFor()
  assert.equal(await key.inputValue(),'')
  await key.fill('FIXTURE_PRIVATE_KEY')
  await page.getByLabel('Enable web_search for all agents').check()
  assert.equal(await page.getByRole('button',{name:'Test saved connection',exact:true}).isDisabled(),true)
  await saveSearch.click()
  await page.getByRole('status').filter({hasText:'Web Search settings saved.'}).waitFor()
  assert.equal(await key.inputValue(),'')
  assert.deepEqual(searchWrites[0],{expectedRevision:'10000000-0000-0000-0000-000000000001',enabled:true,safeSearch:'moderate',country:'US',language:'en',keyAction:'replace',apiKey:'FIXTURE_PRIVATE_KEY'})
  checks.push('Actual Web Search form saves exact owner configuration and clears submitted secret without echo')
  await page.getByRole('button',{name:'Test saved connection',exact:true}).click()
  await page.getByRole('status').filter({hasText:'completed one test request successfully'}).waitFor()
  await page.waitForFunction(()=>document.activeElement?.textContent==='Test saved connection')
  checks.push('A request that disables the Web Search form gives focus back to the button that sent it')
  failSearchTest=true
  await page.getByRole('button',{name:'Test saved connection',exact:true}).click()
  await page.getByRole('alert').filter({hasText:'Controlled credential rejection'}).waitFor()
  await page.getByText('test unconfirmed',{exact:true}).waitFor()
  assert.equal(await page.getByRole('status').filter({hasText:'successfully'}).count(),0)
  checks.push('Failed explicit search test removes previous success presentation')
  await page.getByLabel('Default result country').selectOption('GB')
  await page.getByRole('button',{name:'Remove key',exact:true}).click()
  await page.getByRole('status').filter({hasText:'disable Web Search for all agents'}).waitFor()
  await page.getByRole('button',{name:'Confirm removal',exact:true}).click()
  await page.getByRole('status').filter({hasText:'API key removed; Web Search disabled.'}).waitFor()
  assert.equal(searchWrites.at(-1).country,'US')
  assert.equal(searchWrites.at(-1).keyAction,'remove')
  assert.equal(await page.getByLabel('Enable web_search for all agents').isChecked(),false)
  assert.equal(await page.getByLabel('Default result country').inputValue(),'US')
  assert.equal(await key.inputValue(),'')
  checks.push('Confirmed key removal disables search using saved defaults, excluding unrelated unsaved changes')
  // Without any agent the Wiki says one thing: there are no agents (not "select an agent", not "choose a page").
  noAgents=true
  await page.reload({waitUntil:'domcontentloaded'})
  await page.getByRole('button', { name: 'Memory Wiki', exact: true }).click()
  await page.getByRole('heading',{name:'No agents yet',exact:true}).waitFor()
  await page.getByText('Each agent has its own Wiki. Create an agent in Agents first.',{exact:true}).waitFor()
  await page.getByRole('navigation',{name:'Wiki topics'}).getByText('No agents yet.',{exact:true}).waitFor()
  const emptyText=await page.locator('[data-view="memory-wiki"]').innerText()
  assert.doesNotMatch(emptyText,/Select an agent|Choose a page|No Wiki page selected/)
  assert.equal(await page.getByRole('button',{name:/^Memory status/}).count(),0)
  checks.push('With no agents the Wiki rail and content agree: there are no agents yet')
  assert.deepEqual(errors, [])
  console.log(JSON.stringify({environment:{node:process.version,chromium:browser.version(),productionBuild:true,mockedHttp:true},checks},null,2))
} catch (error) { failures.push(error) }
finally {
  try { await browser?.close() } catch (error) { failures.push(error) }
  try { if (server) await new Promise((resolve, reject) => server.httpServer.close(error => error ? reject(error) : resolve())) } catch (error) { failures.push(error) }
  try { await app.dispose() } catch (error) { failures.push(error) }
}
if (failures.length) throw new AggregateError(failures, 'Wiki and Web Search browser verification failed')
