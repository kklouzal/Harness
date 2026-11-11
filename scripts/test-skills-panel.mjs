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
  const mining = { pending: 0, completed: 2, failed: 1, stale: 2, calls: 4, promptTokens: 120, completionTokens: 30, unknownUsageCalls: 1, lastFailure: 'Controlled capacity hold', learningProviderReady: false }
  const day = 86_400_000
  const skillDocument = { title: 'Archive procedure', summary: 'Checks an archive before unpacking it.', useWhen: 'An archive arrives from outside.',
    requires: [], procedure: ['Run `tar -tf archive.tar` first.', 'Compare the *.sha256 files.'], avoid: ['Unpacking as root.'], verify: ['List the output directory.'], capabilityRequirements: [] }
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
    // Enrolling queues past conversations; nothing is in progress until the worker freezes their first window.
    if (path === `${base}/mine`) { mining.waiting = 2; return route.fulfill({ json: 2 }) }
    if (path === `${base}/mining/retry`) { mining.pending++; mining.failed = 0; mining.lastFailure = null; return route.fulfill({ json: 1 }) }
    if (path === base && method === 'GET') {
      const second = { id: skillB, title: 'Second page procedure', status: 'retired', revision: 1, retirementReason: 'operator', originAgentId: agentB, originAgentName: 'Agent B',
        summary: 'An older way.', lastUsedAt: new Date(Date.now() - 115 * day).toISOString(), revisedAt: new Date(Date.now() - 200 * day).toISOString(), expiresAt: new Date(Date.now() + 5 * day).toISOString() }
      const first = { id: skillA, title: 'Archive procedure', status, revision: 1, retirementReason: null, originAgentId: agentA, originAgentName: 'Agent A',
        summary: skillDocument.summary, lastUsedAt: null, revisedAt: new Date(Date.now() - day).toISOString(), expiresAt: new Date(Date.now() + 119 * day).toISOString() }
      const counts = deleted ? { active: 0, shadow: 0, retired: 1 } : { active: 0, shadow: 0, retired: 1, [status]: status === 'retired' ? 2 : 1 }
      const wanted = url.searchParams.get('status'), text = url.searchParams.get('query')
      if (wanted || text) {
        // A filtered listing is one page: the skills of that status whose title contains the text.
        const matches = [first, second].filter(skill => !(deleted && skill === first) && (!wanted || skill.status === wanted) && (!text || skill.title.toLowerCase().includes(text.toLowerCase())))
        return route.fulfill({ json: { skills: matches, hasMore: false, nextCursor: null, counts } })
      }
      const summary = url.searchParams.has('after') ? second : first
      return route.fulfill({ json: { skills: deleted ? [] : [summary], hasMore: !deleted && !url.searchParams.has('after'), nextCursor: !deleted && !url.searchParams.has('after') ? skillA : null, counts } })
    }
    if (path === `${base}/${skillA}` && method === 'GET') {
      if (slowDetail) await slowPromise
      if (failDetail) return route.fulfill({ status: 409, json: { error: 'Controlled read conflict' } })
      return route.fulfill({ json: { id: skillA, revision: 2, status, body: 'ARCHIVE_PROCEDURE_BODY', validation: 'evidence_reviewed', originAgentId: agentA, originAgentName: 'Agent A', document: skillDocument } })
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
  const assertEventually = async (check) => {
    for (let attempt = 0; attempt < 100; attempt++) { if (check()) return; await page.waitForTimeout(50) }
    assert.fail('Condition was not reached.')
  }
  await page.locator('#library').click()
  await page.getByText('Archive procedure', { exact: true }).waitFor()
  assert.equal(await page.getByRole('button', { name: 'Mine past conversations', exact: true }).isDisabled(), true)
  assert.equal(requests.some(request => request.path.endsWith(skillA)), false)
  // Each row says what the skill is, its state in words, and when it would be removed.
  await page.getByText('Checks an archive before unpacking it.', { exact: true }).waitFor()
  assert.equal(await page.locator('.skill-library-title .tone-badge').innerText(), 'Shadow')
  assert.match(await page.locator('.skill-library-list > li').innerText(), /Learned by Agent A · revision 1 · updated .+\n+Removed automatically after .+ unless you activate it first\./)
  assert.equal(await page.locator('.skill-library-expiring').count(), 0)
  await page.getByText('2 skills · 1 waiting for activation', { exact: true }).waitFor()
  await page.getByText('Skill use is Disabled. Choose Shadow or Active above to learn from conversations.', { exact: true }).waitFor()
  // Filter by status, then search; neither needs the rail, and both restart at the first page.
  await page.getByRole('button', { name: 'Retired 1', exact: true }).click()
  await page.getByText('Second page procedure', { exact: true }).waitFor()
  assert.equal(await page.getByText('Archive procedure', { exact: true }).count(), 0)
  assert.equal(requests.at(-2).search + requests.at(-1).search + requests.at(-3).search, '?status=retired')
  assert.equal(await page.getByRole('button', { name: 'Retired 1', exact: true }).getAttribute('aria-pressed'), 'true')
  assert.match(await page.locator('.skill-library-list > li').innerText(), /last used .+\n+Retired by you\.\n+Removed automatically after .+\./)
  assert.equal(await page.locator('.skill-library-expiring').count(), 1)
  await page.getByLabel('Search skills').fill('archive')
  await page.getByText('No skills match this search or filter.', { exact: true }).waitFor()
  assert.equal(requests.some(request => request.search === '?status=retired&query=archive'), true)
  await page.getByRole('button', { name: 'Clear search and filter', exact: true }).click()
  await page.getByText('Archive procedure', { exact: true }).waitFor()
  assert.equal(await page.getByLabel('Search skills').inputValue(), '')
  assert.equal(await page.getByRole('button', { name: 'All 2', exact: true }).getAttribute('aria-pressed'), 'true')
  await page.getByLabel('Search skills').fill('ARCH')
  await page.getByLabel('Search skills').press('Enter')
  await assertEventually(() => requests.some(request => request.search === '?query=ARCH'))
  await page.getByText('Archive procedure', { exact: true }).waitFor()
  await page.getByLabel('Search skills').fill('')
  await assertEventually(() => requests.at(-1).search === '' && requests.at(-2).search === '' && requests.at(-3).search === '')
  await page.waitForFunction(() => !document.querySelector('select').disabled)
  await page.getByLabel('Skill use across all agents').selectOption('shadow')
  await page.waitForFunction(() => !document.querySelector('select').disabled)
  await page.getByText('Skill mode saved.', { exact: true }).waitFor()
  await page.getByRole('status').filter({ hasText: 'No usable skill-learning provider is selected, so nothing can be learned.' }).waitFor()
  mining.learningProviderReady = true
  await page.getByRole('button', { name: 'Mine past conversations', exact: true }).click()
  await page.getByRole('status').filter({ hasText: 'all your agents' }).waitFor()
  assert.equal(requests.some(request => request.path.endsWith('/mine')), false)
  // Timers created from here on (the mining poll) run on a clock the test can advance.
  await page.clock.install()
  await page.getByRole('button', { name: 'Confirm mining', exact: true }).click()
  await page.getByText('2 past conversations queued for mining.', { exact: false }).waitFor()
  const progressText = async () => (await page.locator('.skill-library-progress').innerText()).replace(/\s+/g, ' ')
  assert.match(await progressText(), /In progress 0 Finished 2 Failed 1 Out of date 2/i)
  // The queue is shown, and followed although nothing is in progress yet.
  await page.getByText('2 conversations still to read.', { exact: true }).waitFor()
  Object.assign(mining, { pending: 1, completed: 3, waiting: 1 })
  const miningReads = () => requests.filter(request => request.path === '/api/skills/mining').length
  const readsBeforePoll = miningReads()
  await page.clock.fastForward(21_000)
  await page.getByText('1 conversation still to read.', { exact: true }).waitFor()
  assert.equal(miningReads(), readsBeforePoll + 1)
  assert.match(await progressText(), /In progress 1 Finished 3 Failed 1 Out of date 2/i)
  await page.getByText('Mining finished more conversations. Refresh to see any new skills.', { exact: true }).waitFor()
  await page.getByText('Last failure: Controlled capacity hold', { exact: true }).waitFor()
  await page.getByText('4 provider calls · 120 input tokens · 30 output tokens · usage not reported for 1 call', { exact: true }).waitFor()
  await page.getByRole('button', { name: 'Retry failed', exact: true }).click()
  await page.getByText('1 of 1 failed queued for another attempt.', { exact: true }).waitFor()
  assert.match(await progressText(), /In progress 2 Finished 3 Failed 0 Out of date 2/i)
  assert.equal(await page.getByRole('button', { name: 'Retry failed', exact: true }).count(), 0)
  assert.equal(await page.getByText('Last failure:', { exact: false }).count(), 0)
  assert.equal(await page.getByText('No usable skill-learning provider', { exact: false }).count(), 0)
  await page.getByRole('button', { name: 'Read Archive procedure', exact: true }).click()
  // The procedure is shown by its parts: code spans as code, everything else literally, the exact text on request.
  const opened = page.locator('.skill-library-document')
  await opened.waitFor()
  assert.deepEqual(await opened.locator('h4').allInnerTexts().then(titles => titles.map(title => title.toLowerCase())), ['use when', 'procedure', 'avoid', 'verification'])
  assert.deepEqual(await opened.locator('ol > li').allInnerTexts(), ['Run tar -tf archive.tar first.', 'Compare the *.sha256 files.'])
  assert.deepEqual(await opened.locator('code').allInnerTexts(), ['tar -tf archive.tar'])
  assert.equal(await page.getByText('ARCHIVE_PROCEDURE_BODY', { exact: true }).isVisible(), false)
  await opened.getByText('Exact text agents receive', { exact: true }).click()
  await page.getByText('ARCHIVE_PROCEDURE_BODY', { exact: true }).waitFor()
  await page.getByText('Revision 2. Checked against the conversations it was learned from; it has not been re-run as a test.', { exact: true }).waitFor()
  assert.equal(await page.getByRole('button', { name: 'Activate reviewed skill', exact: true }).count(), 0)
  await page.getByText('Agents do not receive this skill yet. Set skill use to Active in the library controls, then activate it here.', { exact: true }).waitFor()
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
  await page.getByText('Page 2', { exact: true }).waitFor()
  assert.equal(await page.getByRole('button', { name: 'Next page', exact: true }).isDisabled(), true)
  await page.getByRole('button', { name: 'Previous page', exact: true }).click()
  await page.getByText('Archive procedure', { exact: true }).waitFor()
  assert.equal(await page.getByRole('button', { name: 'Previous page', exact: true }).isDisabled(), true)
  assert.equal(await page.locator('.skill-library-title .tone-badge').innerText(), 'Active')
  // An active skill is supplied only in Active mode; the list says so instead of implying use.
  await page.getByLabel('Skill use across all agents').selectOption('shadow')
  await page.getByRole('status').filter({ hasText: 'Skill use is Shadow, so agents receive no skills, including the active ones below.' }).waitFor()
  await page.getByLabel('Skill use across all agents').selectOption('active')
  await page.waitForFunction(() => !document.querySelector('select').disabled)
  assert.equal(await page.getByText('agents receive no skills', { exact: false }).count(), 0)
  failDetail = true
  await page.getByRole('button', { name: 'Read Archive procedure', exact: true }).click()
  await page.getByRole('alert').filter({ hasText: 'Controlled read conflict' }).waitFor()
  failDetail = false; slowDetail = true
  slowPromise = new Promise(resolve => { releaseSlow = resolve })
  const [pending] = await Promise.all([
    page.waitForRequest(request => new URL(request.url()).pathname === `/api/skills/${skillA}`),
    page.getByRole('button', { name: 'Read Archive procedure', exact: true }).click(),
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
  await page.getByRole('button', { name: 'Read Archive procedure', exact: true }).click()
  await opened.waitFor()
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
  console.log('Chromium Skill Library smoke passed: lazy top-level entry, shared routes and origin display, row summaries and removal dates, status filter and search, modes and their feedback, the missing-provider warning, all-agent mining/retry, the procedure shown by its parts, reviewed revision activation, paging both ways, errors, navigation cancellation, retirement and confirmed deletion.')
} catch (error) { failures.push(error) }
finally {
  releaseSlow?.()
  const cleanup = await Promise.allSettled([browser?.close(), server?.close(), ownsHtml ? fs.unlink(htmlPath) : undefined])
  for (const result of cleanup) if (result.status === 'rejected') failures.push(result.reason)
}
if (failures.length) throw new AggregateError(failures, 'Skill Library regression check failed.')
