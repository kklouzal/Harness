// Production App integration with isolated HTTP fixtures; never contacts a live service.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { attentionPage } from './attention-test-fixture.mjs'
import { installSessionRoutes } from './session-test-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { build, preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const output = await fs.mkdtemp(path.join(os.tmpdir(), 'harness-wiki-web-search-'))
let server, browser
const checks = [], failures = []
try {
  await build({ configFile: false, root: root + '/web', logLevel: 'error', build: { outDir: output, emptyOutDir: false } })
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const page = await browser.newPage({ viewport: { width: 1300, height: 900 } })
  page.setDefaultTimeout(15000)
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const errors = []
  page.on('pageerror', error => errors.push(error.message))
  const settings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000, goalLedgerMaxTokens: 16384, goalLedgerMode: 'shadow', goalLedgerEnableThinking: false, compactionEnableThinking: false, revision: 7 }
  const agentId='11111111-1111-4111-8111-111111111111', pageA='22222222-2222-4222-8222-222222222222', pageB='33333333-3333-4333-8333-333333333333'
  const wikiBase='/api/agents/'+agentId+'/memory-wiki', stamp='2026-09-14T00:00:00Z'
  const wikiPages=[{id:pageA,path:'systems/database',title:'Database',createdAt:stamp,updatedAt:stamp},{id:pageB,path:'systems/operations',title:'Operations',createdAt:stamp,updatedAt:stamp}]
  const wikiRequests=[], searchWrites=[]
  let repeatCursor=false, failSearchTest=false, searchRevision=1
  let search={settings:{revision:'10000000-0000-0000-0000-000000000001',enabled:false,keyConfigured:false,safeSearch:'moderate',country:'US',language:'en',countries:['US','GB'],languages:['en','de']},availability:{state:'disabled',checkedAt:null,detail:null,retryAt:null}}
  await page.route('**/*', async route => {
    const request = route.request(), url = new URL(request.url()), pathname = url.pathname
    if (url.origin !== origin) { errors.push('Unexpected external request: ' + url.origin); return route.abort() }
    if (!pathname.startsWith('/api/')) return route.continue()
    if (pathname==='/api/agents') return route.fulfill({json:[{id:agentId,ownerUserId:'fixture-user',name:'Fixture agent',systemPrompt:''}]})
    if (pathname==='/api/agents/'+agentId+'/conversations') return route.fulfill({json:[]})
    if (pathname==='/api/agents/'+agentId+'/memory-index') return route.fulfill({json:{pending:0,running:0,retrying:0,quarantined:0,maxAttempts:8,failures:[]}})
    if (pathname.startsWith(wikiBase)) {
      wikiRequests.push(url)
      if(pathname.endsWith('/maintenance'))return route.fulfill({status:503,json:{error:'Maintenance unavailable in fixture'}})
      if(pathname.endsWith('/directory'))return route.fulfill({json:{pages:[wikiPages[url.searchParams.has('after')?1:0]],hasMore:!url.searchParams.has('after')||repeatCursor,nextCursor:!url.searchParams.has('after')||repeatCursor?'next':null}})
      if(pathname.endsWith('/links'))return route.fulfill({json:{backlinks:[],missingTargets:[],lint:[],incomplete:false,updatedAt:stamp}})
      const selected=pathname.endsWith('/'+pageA)?wikiPages[0]:wikiPages[1]
      return route.fulfill({json:{...selected,markdown:'[Related page](wiki:systems/operations) and [External docs](https://example.invalid/docs)'}})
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
    if (pathname === '/api/goal-ledger/status') return route.fulfill({ json: { mode: settings.goalLedgerMode, observes: true, activeForAll: false, canaryConversationCount: 0, canaryOwnerCount: 0, providerConfigured: true, providerEligible: true, providerId: 'observer', providerName: 'Observer', providerModel: 'Fixture model' } })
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
  await page.getByRole('button', {name:'Next topics',exact:true}).click()
  await page.locator('#wiki-page-title').filter({hasText:'Operations'}).waitFor()
  assert.equal(await page.getByRole('button',{name:'Previous topics',exact:true}).isEnabled(),true)
  await page.getByRole('navigation',{name:'Wiki topic path'}).getByRole('button',{name:'systems',exact:true}).click()
  await page.locator('#wiki-page-title').filter({hasText:'Database'}).waitFor()
  assert.equal(await page.getByRole('button',{name:'Previous topics',exact:true}).isDisabled(),true)
  assert.equal(await page.getByRole('button',{name:'Next topics',exact:true}).isEnabled(),true)
  checks.push('Real App topic breadcrumb resets same-query pagination without stale Previous cursors or a stuck spinner')
  await page.getByRole('button',{name:'Related page',exact:true}).click()
  await page.locator('#wiki-page-title').filter({hasText:'Operations'}).waitFor()
  assert.ok(wikiRequests.some(url=>url.pathname.endsWith('/page')&&url.searchParams.get('path')==='systems/operations'))
  assert.equal(await page.getByRole('link',{name:'External docs',exact:true}).getAttribute('target'),'_blank')
  checks.push('Internal Wiki Markdown references use owned path requests while external links remain separate')
  repeatCursor=true
  await page.getByRole('button',{name:'Next topics',exact:true}).click()
  await page.getByRole('alert').filter({hasText:'pagination did not advance'}).waitFor()
  assert.equal(await page.getByRole('button',{name:'Next topics',exact:true}).isDisabled(),true)
  repeatCursor=false
  await page.getByRole('button',{name:'Refresh pages',exact:true}).click()
  await page.locator('#wiki-page-title').filter({hasText:'Operations'}).waitFor()
  checks.push('Nonadvancing Wiki response is a recoverable error and Refresh restarts the bounded request')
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
  failSearchTest=true
  await page.getByRole('button',{name:'Test saved connection',exact:true}).click()
  await page.getByRole('alert').filter({hasText:'Controlled credential rejection'}).waitFor()
  await page.getByText('test unconfirmed',{exact:true}).waitFor()
  assert.equal(await page.getByRole('status').filter({hasText:'successfully'}).count(),0)
  checks.push('Failed explicit search test removes previous success presentation')
  await page.getByLabel('Default result country').selectOption('GB')
  await page.getByRole('button',{name:'Remove key',exact:true}).click()
  await page.getByRole('status').filter({hasText:'disable Web Search for all your agents'}).waitFor()
  await page.getByRole('button',{name:'Confirm removal',exact:true}).click()
  await page.getByRole('status').filter({hasText:'API key removed; Web Search disabled.'}).waitFor()
  assert.equal(searchWrites.at(-1).country,'US')
  assert.equal(searchWrites.at(-1).keyAction,'remove')
  assert.equal(await page.getByLabel('Enable web_search for all agents').isChecked(),false)
  assert.equal(await page.getByLabel('Default result country').inputValue(),'US')
  assert.equal(await key.inputValue(),'')
  checks.push('Confirmed key removal disables search using saved defaults, excluding unrelated unsaved changes')
  assert.deepEqual(errors, [])
  console.log(JSON.stringify({environment:{node:process.version,chromium:browser.version(),productionBuild:true,mockedHttp:true},checks},null,2))
} catch (error) { failures.push(error) }
finally {
  try { await browser?.close() } catch (error) { failures.push(error) }
  try { if (server) await new Promise((resolve, reject) => server.httpServer.close(error => error ? reject(error) : resolve())) } catch (error) { failures.push(error) }
  try { await fs.rm(output, { recursive: true, force: true }) } catch (error) { failures.push(error) }
}
if (failures.length) throw new AggregateError(failures, 'Wiki and Web Search browser verification failed')
