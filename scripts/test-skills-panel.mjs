import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { createRequire } from 'node:module'
import { randomUUID } from 'node:crypto'
import { fileURLToPath } from 'node:url'
import { fixtureRoutes } from './session-test-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const htmlName = `.skill-library-check-${randomUUID()}.html`
const htmlPath = root + '/web/' + htmlName
const agentA = '11111111-1111-4111-8111-111111111111'
const agentB = '22222222-2222-4222-8222-222222222222'
const skillA = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const skillB = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'
const html = `<!doctype html><html><head><link rel="stylesheet" href="/src/styles.css"></head><body>
<button id="library">Skill Library</button><button id="away">Leave library</button><main id="root"></main>
<script type="module">
import { sessionTransport } from '/src/sessionTransport.ts'
sessionTransport.bind({ sessionContext: 'fixture-context', userId: 'fixture-user' })
import{createElement,StrictMode}from'react';import{createRoot}from'react-dom/client';import{SkillLibraryView}from'/src/SkillLibraryView.tsx';
const root=createRoot(document.getElementById('root'));function show(open){root.render(createElement(StrictMode,null,open?createElement(SkillLibraryView):createElement('p',null,'Another workspace')));}
document.getElementById('library').onclick=()=>show(true);document.getElementById('away').onclick=()=>show(false);show(false);window.ready=true;
</script></body></html>`
let server, browser, ownsHtml = false, releaseSlow
let slowPromise = Promise.resolve()
const failures = []
try {
  await fs.writeFile(htmlPath, html, { flag: 'wx' }); ownsHtml = true
  server = await createServer({ root: root + '/web', server: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  await server.listen()
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const page = await browser.newPage(); page.setDefaultTimeout(15000)
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const requests = [], errors = []
  let mode = 'disabled', status = 'shadow', deleted = false, failDetail = false, failActivation = false, slowDetail = false
  const mining = { pending: 0, completed: 2, failed: 1, stale: 2, calls: 4, promptTokens: 120, completionTokens: 30, unknownUsageCalls: 1, lastFailure: 'Controlled capacity hold' }
  page.on('pageerror', error => errors.push(error.message))
  await page.route(fixtureRoutes(origin), async route => {
    const request = route.request(), url = new URL(request.url())
    if (url.origin !== origin) { errors.push(`Unexpected external request: ${url.origin}`); return route.abort() }
    const method = request.method(), path = url.pathname
    requests.push({ method, path, body: request.postData(), search: url.search })
    if (path === '/api/skills/settings') {
      if (method === 'PUT') mode = request.postDataJSON().mode
      return route.fulfill({ json: { mode } })
    }
    const base = '/api/skills'
    if (path === `${base}/mining`) {
      if (deleted) return route.fulfill({ status: 503, json: { error: 'Controlled refresh failure after deletion' } })
      return route.fulfill({ json: mining })
    }
    if (path === `${base}/mine`) { mining.pending += 2; return route.fulfill({ json: 2 }) }
    if (path === `${base}/mining/retry`) { mining.pending++; mining.failed = 0; mining.lastFailure = null; return route.fulfill({ json: 1 }) }
    if (path === base && method === 'GET') {
      const summary = url.searchParams.has('after')
        ? { id: skillB, title: 'Second page procedure', status: 'retired', revision: 1, retirementReason: 'operator', originAgentId: agentB, originAgentName: 'Agent B' }
        : { id: skillA, title: 'Archive procedure', status, revision: 1, retirementReason: null, originAgentId: agentA, originAgentName: 'Agent A' }
      return route.fulfill({ json: { skills: deleted ? [] : [summary], hasMore: !deleted && !url.searchParams.has('after'), nextCursor: !deleted && !url.searchParams.has('after') ? skillA : null } })
    }
    if (path === `${base}/${skillA}` && method === 'GET') {
      if (slowDetail) await slowPromise
      if (failDetail) return route.fulfill({ status: 409, json: { error: 'Controlled read conflict' } })
      return route.fulfill({ json: { id: skillA, revision: 2, status, body: 'ARCHIVE_PROCEDURE_BODY', validation: 'evidence_reviewed', originAgentId: agentA, originAgentName: 'Agent A' } })
    }
    if (path === `${base}/${skillA}/activate`) {
      assert.deepEqual(request.postDataJSON(), { expectedRevision: 2 })
      if (failActivation) return route.fulfill({ status: 409, json: { error: 'Reviewed revision changed; reload it.' } })
      status = 'active'; return route.fulfill({ status: 204 })
    }
    if (path === `${base}/${skillA}/retire`) { status = 'retired'; return route.fulfill({ status: 204 }) }
    if (path === `${base}/${skillA}` && method === 'DELETE') { deleted = true; return route.fulfill({ status: 204 }) }
    errors.push(`Unexpected API request: ${method} ${path}`)
    return route.fulfill({ status: 404, json: { error: 'Unexpected test request' } })
  })
  await page.goto(origin + '/' + htmlName)
  await page.waitForFunction(() => window.ready)
  assert.equal(requests.length, 0)
  await page.locator('#library').click()
  await page.getByText('Archive procedure', { exact: true }).waitFor()
  assert.equal(await page.getByRole('button', { name: 'Mine past conversations', exact: true }).isDisabled(), true)
  assert.equal(requests.some(request => request.path.endsWith(skillA)), false)
  await page.getByLabel('Skill use across all agents').selectOption('shadow')
  await page.waitForFunction(() => !document.querySelector('select').disabled)
  await page.getByRole('button', { name: 'Mine past conversations', exact: true }).click()
  await page.getByRole('status').filter({ hasText: 'all your agents' }).waitFor()
  assert.equal(requests.some(request => request.path.endsWith('/mine')), false)
  await page.getByRole('button', { name: 'Confirm mining', exact: true }).click()
  await page.getByText('2 conversation scopes queued for mining.', { exact: false }).waitFor()
  await page.getByText('2 invalidated/superseded.', { exact: false }).waitFor()
  await page.getByRole('button', { name: 'Retry held mining', exact: true }).click()
  await page.getByText('1 held mining packet queued for another attempt.', { exact: true }).waitFor()
  await page.getByText('0 failed · 2 invalidated/superseded.', { exact: false }).waitFor()
  assert.equal(await page.getByRole('button', { name: 'Retry held mining', exact: true }).count(), 0)
  assert.equal(await page.getByText('Last mining failure:', { exact: false }).count(), 0)
  await page.getByRole('button', { name: 'Read skill', exact: true }).click()
  await page.getByText('ARCHIVE_PROCEDURE_BODY', { exact: true }).waitFor()
  assert.equal(await page.getByRole('button', { name: 'Activate reviewed skill', exact: true }).count(), 0)
  await page.getByLabel('Skill use across all agents').selectOption('active')
  await page.getByRole('button', { name: 'Activate reviewed skill', exact: true }).waitFor()
  failActivation = true
  await page.getByRole('button', { name: 'Activate reviewed skill', exact: true }).click()
  await page.getByRole('alert').filter({ hasText: 'Reviewed revision changed' }).waitFor()
  failActivation = false
  await page.getByRole('button', { name: 'Activate reviewed skill', exact: true }).click()
  await page.getByText('Reviewed skill activated for use across all your agents.', { exact: true }).waitFor()
  await page.getByRole('button', { name: 'Next page', exact: true }).click()
  await page.getByText('Second page procedure', { exact: true }).waitFor()
  await page.getByRole('button', { name: 'First page', exact: true }).click()
  await page.getByText('Archive procedure', { exact: true }).waitFor()
  failDetail = true
  await page.getByRole('button', { name: 'Read skill', exact: true }).click()
  await page.getByRole('alert').filter({ hasText: 'Controlled read conflict' }).waitFor()
  failDetail = false; slowDetail = true
  slowPromise = new Promise(resolve => { releaseSlow = resolve })
  const [pending] = await Promise.all([
    page.waitForRequest(request => new URL(request.url()).pathname === `/api/skills/${skillA}`),
    page.getByRole('button', { name: 'Read skill', exact: true }).click(),
  ])
  await Promise.all([
    page.waitForEvent('requestfailed', { predicate: request => request === pending }),
    page.locator('#away').click().then(() => { releaseSlow() }),
  ])
  await page.getByText('Another workspace', { exact: true }).waitFor()
  assert.equal(await page.getByText('ARCHIVE_PROCEDURE_BODY', { exact: true }).count(), 0)
  slowDetail = false
  await page.locator('#library').click()
  await page.getByText('Archive procedure', { exact: true }).waitFor()
  await page.getByRole('button', { name: 'Retire Archive procedure', exact: true }).click()
  await page.getByRole('status').filter({ hasText: 'cannot be reactivated here' }).waitFor()
  assert.equal(requests.some(request => request.path.endsWith('/retire')), false)
  await page.getByRole('button', { name: 'Confirm retire', exact: true }).click()
  await page.waitForFunction(() => ![...document.querySelectorAll('button')].some(button => button.textContent === 'Retire'))
  await page.getByRole('button', { name: 'Read skill', exact: true }).click()
  await page.getByText('ARCHIVE_PROCEDURE_BODY', { exact: true }).waitFor()
  await page.getByRole('button', { name: 'Delete Archive procedure', exact: true }).click()
  await page.getByRole('button', { name: 'Cancel', exact: true }).click()
  assert.equal(await page.getByRole('button', { name: 'Delete Archive procedure', exact: true }).evaluate(button => button === document.activeElement), true)
  assert.equal(requests.filter(request => request.method === 'DELETE').length, 0)
  await page.getByRole('button', { name: 'Delete Archive procedure', exact: true }).click()
  await page.getByRole('status').filter({ hasText: 'Active runs using it will stop' }).waitFor()
  await page.getByRole('button', { name: 'Confirm delete', exact: true }).click()
  await page.getByText('No skills are shown. Refresh the library to verify the remaining entries.', { exact: true }).waitFor()
  await page.getByRole('alert').filter({ hasText: 'Controlled refresh failure after deletion' }).waitFor()
  assert.equal(await page.getByText('ARCHIVE_PROCEDURE_BODY', { exact: true }).count(), 0)
  await page.getByText('Skill deleted and its guidance withdrawn across all your agents.', { exact: true }).waitFor()
  assert.equal(requests.filter(request => request.method === 'DELETE').length, 1)
  assert.equal(requests.some(request => request.path.startsWith('/api/agents/')), false)
  assert.deepEqual(errors, [])
  console.log('Chromium Skill Library smoke passed: lazy top-level entry, shared routes and origin display, modes, all-agent mining/retry, reviewed revision activation, paging/detail, errors, navigation cancellation, retirement and confirmed deletion.')
} catch (error) { failures.push(error) }
finally {
  releaseSlow?.()
  const cleanup = await Promise.allSettled([browser?.close(), server?.close(), ownsHtml ? fs.unlink(htmlPath) : undefined])
  for (const result of cleanup) if (result.status === 'rejected') failures.push(result.reason)
}
if (failures.length) throw new AggregateError(failures, 'Skill Library regression check failed.')
