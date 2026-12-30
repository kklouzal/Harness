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
// The Library opens on the tab last used: the learned skills first here, then Mine.
localStorage.setItem('harness.skill-library.tab', 'learned')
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
  let failOwnPage = false
  let mode = 'disabled', status = 'shadow', verdict = null, deleted = false, failDetail = false, failActivation = false, slowDetail = false, goneDetail = false
  const skillMine = 'cccccccc-cccc-4ccc-8ccc-cccccccccccc'
  let own = [], ownDocument = null, kept = 0
  let modeSave = Promise.resolve(), releaseModeSave
  const mining = { pending: 0, completed: 2, failed: 1, stale: 2, calls: 4, promptTokens: 120, completionTokens: 30, unknownUsageCalls: 1, lastFailure: 'Controlled capacity hold', learningProviderReady: false, waiting: 3 }
  const day = 86_400_000
  const skillDocument = { title: 'Archive procedure', summary: 'Checks an archive before unpacking it.', useWhen: 'An archive arrives from outside.',
    requires: [], procedure: ['Run `tar -tf archive.tar` first.', 'Compare the *.sha256 files.'], avoid: ['Unpacking as root.'], verify: ['List the output directory.'], capabilityRequirements: [] }
  page.on('pageerror', error => errors.push(error.message))
  await page.route(fixtureRoutes(origin), async route => {
    const request = route.request(), url = new URL(request.url())
    if (url.origin !== origin) { errors.push(`Unexpected external request: ${url.origin}`); return route.abort() }
    const method = request.method(), path = url.pathname
    // `search` leaves out the tab (origin), which `origin` records.
    const tab = url.searchParams.get('origin'); url.searchParams.delete('origin')
    requests.push({ method, path, body: request.postData(), search: url.search, origin: tab })
    if (path === '/api/skills' && method === 'GET' && tab === 'user') {
      if (failOwnPage) return route.fulfill({ status: 503, json: { error: 'Mine unavailable' } })
      const listed = own.filter(skill => (!url.searchParams.get('status') || skill.status === url.searchParams.get('status')))
      return route.fulfill({ json: { skills: listed, hasMore: false, nextCursor: null, counts: { active: own.filter(s => s.status === 'active').length, shadow: 0,
        retired: own.filter(s => s.status === 'retired').length }, originCounts: { user: own.length, learned: 2 } } })
    }
    if (path === '/api/skills' && method === 'POST') {
      const created = { id: skillMine, title: request.postDataJSON().document.title, status: 'active', revision: 1, retirementReason: null,
        originAgentId: null, originAgentName: null, summary: request.postDataJSON().document.summary, lastUsedAt: null,
        revisedAt: new Date().toISOString(), expiresAt: null, origin: 'user' }
      ownDocument = request.postDataJSON().document; own = [created]
      return route.fulfill({ status: 201, json: { id: skillMine, revision: 1 } })
    }
    if (path === `/api/skills/${skillMine}` && method === 'GET')
      return route.fulfill({ json: { id: skillMine, revision: own[0].revision, status: own[0].status, body: 'OWN_BODY', validation: 'user_authored',
        originAgentId: null, originAgentName: null, document: ownDocument, origin: 'user' } })
    if (path === `/api/skills/${skillMine}` && method === 'PUT') {
      if (request.postDataJSON().expectedRevision !== own[0].revision) return route.fulfill({ status: 409,
        json: { error: 'This skill changed since you opened it.', code: 'skill_revision_conflict', revision: own[0].revision } })
      ownDocument = request.postDataJSON().document; own = [{ ...own[0], title: ownDocument.title, revision: own[0].revision + 1 }]
      return route.fulfill({ json: { id: skillMine, revision: own[0].revision, changed: true } })
    }
    if (path === `/api/skills/${skillMine}/retire`) { own = [{ ...own[0], status: 'retired', retirementReason: 'operator' }]; return route.fulfill({ status: 204 }) }
    if (path === `/api/skills/${skillMine}/restore`) { own = [{ ...own[0], status: 'active', retirementReason: null }]; return route.fulfill({ status: 204 }) }
    if (path === `/api/skills/${skillA}/keep`) { kept++; return route.fulfill({ status: kept === 1 ? 201 : 200, json: { id: skillMine, created: kept === 1 } }) }
    if (path === '/api/skills/settings') {
      if (method === 'PUT') { await modeSave; mode = request.postDataJSON().mode }
      return route.fulfill({ json: { mode } })
    }
    const base = '/api/skills'
    if (path === `${base}/mining`) {
      if (deleted) return route.fulfill({ status: 503, json: { error: 'Controlled refresh failure after deletion' } })
      // As the server: nothing waits to be read while the mode is Disabled.
      return route.fulfill({ json: { ...mining, waiting: mode === 'disabled' ? 0 : mining.waiting } })
    }
    if (path === `${base}/outcomes`) return route.fulfill({ json: {
      skills: [{ id: skillA, verdict, uses: 3, clean: 2, learnable: 0, ignored: 1, corrected: 1, missed: 1, recurrences: 1, pendingRecurrences: 0,
        pitfallHits: 0, benefit: { with: { runs: 2, toolCalls: 5, errors: 0 }, without: { runs: 3, toolCalls: 9, errors: 1.3 } } }],
      report: { days: 30, missesByCause: { vocabulary: 1 }, usesByTrigger: { task: 2, just_in_time: 1 }, usesByTriage: { clean: 2, ignored: 1 },
        lifecycle: { promoted: 1 }, recurrences: { deterministic: 1 }, usageReviews: {}, providerCallsAdded: 0 } } })
    if (path === `${base}/${skillA}/verdict` && method === 'PUT') {
      assert.deepEqual(request.postDataJSON(), { verdict: 'not_helpful' })
      verdict = 'not_helpful'; status = 'shadow'
      return route.fulfill({ json: { id: skillA, verdict, status } })
    }
    // Enrolling queues past conversations; nothing is in progress until the worker freezes their first window.
    if (path === `${base}/mine`) { mining.waiting = 2; return route.fulfill({ json: 2 }) }
    if (path === `${base}/mining/retry`) { mining.pending++; mining.failed = 0; mining.lastFailure = null; return route.fulfill({ json: 1 }) }
    if (path === base && method === 'GET') {
      const second = { id: skillB, title: 'Second page procedure', status: 'retired', revision: 1, retirementReason: 'operator', originAgentId: agentB, originAgentName: 'Agent B', origin: 'learned',
        summary: 'An older way.', lastUsedAt: new Date(Date.now() - 115 * day).toISOString(), revisedAt: new Date(Date.now() - 200 * day).toISOString(), expiresAt: new Date(Date.now() + 5 * day).toISOString() }
      const first = { id: skillA, title: 'Archive procedure', status, revision: 1, retirementReason: null, originAgentId: agentA, originAgentName: 'Agent A', origin: 'learned',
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
      if (goneDetail) return route.fulfill({ status: 404, json: { error: 'Skill not found.' } })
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
  const idle = () => page.waitForFunction(() => document.querySelector('[aria-busy]')?.getAttribute('aria-busy') === 'false')
  // The focused control, by its accessible name (a field by its id).
  const focused = () => page.evaluate(() => { const element = document.activeElement; return element === document.body ? 'body' : element.getAttribute('aria-label') ?? (element.tagName === 'INPUT' ? element.id : element.textContent) })
  await page.locator('#library').click()
  await page.getByText('Archive procedure', { exact: true }).waitFor()
  assert.equal(await page.getByRole('button', { name: 'Mine past conversations', exact: true }).isDisabled(), true)
  assert.equal(requests.some(request => request.path.endsWith(skillA)), false)
  // Each row says what the skill is, its state in words, and when it would be removed.
  await page.getByText('Checks an archive before unpacking it.', { exact: true }).waitFor()
  assert.equal(await page.locator('.skill-library-title .tone-badge').innerText(), 'Learning')
  assert.match(await page.locator('.skill-library-list > li').innerText(), /Learned by Agent A · revision 1 · updated .+\n+Removed automatically after .+ unless you activate it first\./)
  assert.equal(await page.locator('.skill-library-expiring').count(), 0)
  await page.getByText('2 learned skills · 1 waiting for activation', { exact: true }).waitFor()
  assert.equal(await page.getByRole('tab', { name: 'Learned', exact: false }).getAttribute('aria-selected'), 'true')
  assert.equal(requests.find(request => request.path === '/api/skills').origin, 'learned')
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
  assert.equal(await page.getByText('still to read', { exact: false }).count(), 0)
  await page.getByLabel('Skill use across all agents').selectOption('shadow')
  await page.waitForFunction(() => !document.querySelector('select').disabled)
  await page.getByText('Skill mode saved.', { exact: true }).waitFor()
  // What waits to be read depends on the mode, so a mode change reads the mining status again.
  await page.getByText('3 conversations still to read; waiting for a skill-learning provider.', { exact: true }).waitFor()
  assert.deepEqual(requests.slice(-2).map(request => `${request.method} ${request.path}`), ['PUT /api/skills/settings', 'GET /api/skills/mining'])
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
  // The notice is set before the status reload finishes; the button leaves with the reloaded zero-failed status.
  await page.getByRole('button', { name: 'Retry failed', exact: true }).waitFor({ state: 'detached' })
  assert.match(await progressText(), /In progress 2 Finished 3 Failed 0 Out of date 2/i)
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
  // Keep copies a learned skill into Mine; keeping it again says it is there already.
  await page.getByRole('button', { name: 'Keep Archive procedure', exact: true }).click()
  await page.getByText('Kept: a copy of “Archive procedure” is now in Mine, where it is never removed automatically.', { exact: true }).waitFor()
  await idle()
  assert.equal(await focused(), 'Keep Archive procedure')
  await page.getByRole('button', { name: 'Keep Archive procedure', exact: true }).click()
  await page.getByText('“Archive procedure” is already in Mine.', { exact: true }).waitFor()
  await idle()
  await page.getByRole('button', { name: 'Next page', exact: true }).click()
  await page.getByText('Second page procedure', { exact: true }).waitFor()
  await page.getByText('Page 2', { exact: true }).waitFor()
  assert.equal(await page.getByRole('button', { name: 'Next page', exact: true }).isDisabled(), true)
  await page.getByRole('button', { name: 'Previous page', exact: true }).click()
  await page.getByText('Archive procedure', { exact: true }).waitFor()
  assert.equal(await page.getByRole('button', { name: 'Previous page', exact: true }).isDisabled(), true)
  assert.equal(await page.locator('.skill-library-title .tone-badge').innerText(), 'Active')
  // Its measured outcomes, the library report, and Not helpful (back to Learning).
  await page.getByText('used 3 times: followed 2, corrected after 1 · missed 1 time · recurred 1 time · with it 5 calls and 0 errors per use, without it 9 and 1.3.', { exact: true }).waitFor()
  await page.getByText('Model calls added by this tracking: 0.', { exact: true }).waitFor()
  await page.getByRole('button', { name: 'Not helpful: Archive procedure', exact: true }).waitFor()
  // Keyboard only. A control is disabled while its read runs, which drops the focus; the focus returns to it when
  // the read ends, so the next key press acts again, and moves to its neighbour when it ended up unavailable.
  await page.getByRole('button', { name: 'Next page', exact: true }).focus()
  await page.keyboard.press('Enter')
  await page.getByText('Page 2', { exact: true }).waitFor(); await idle()
  assert.equal(await focused(), 'Previous page')
  await page.keyboard.press('Enter')
  await page.getByText('Archive procedure', { exact: true }).waitFor(); await idle()
  assert.equal(await focused(), 'Next page')
  await page.getByRole('button', { name: 'Read Archive procedure', exact: true }).focus()
  await page.keyboard.press('Enter')
  await opened.waitFor(); await idle()
  assert.equal(await focused(), 'Hide Archive procedure')
  await page.keyboard.press('Space')
  await opened.waitFor({ state: 'detached' })
  assert.equal(await focused(), 'Read Archive procedure')
  await page.getByRole('button', { name: 'Active 1', exact: true }).focus()
  await page.keyboard.press('Space')
  await page.waitForFunction(() => document.activeElement?.getAttribute('aria-pressed') === 'true' && document.activeElement.textContent.startsWith('Active'))
  await idle()
  assert.equal(await page.evaluate(() => document.activeElement.textContent), 'Active1')
  await page.getByRole('button', { name: 'All 2', exact: true }).focus()
  await page.keyboard.press('Enter')
  await page.waitForFunction(() => document.activeElement?.getAttribute('aria-pressed') === 'true' && document.activeElement.textContent.startsWith('All'))
  await idle()
  // An active skill is supplied only in Active mode; the list says so instead of implying use.
  await page.getByLabel('Skill use across all agents').selectOption('shadow')
  await page.getByRole('status').filter({ hasText: 'Skill use is Shadow, so agents receive no skills by themselves, including the active ones below.' }).waitFor()
  await page.getByLabel('Skill use across all agents').selectOption('active')
  await page.waitForFunction(() => !document.querySelector('select').disabled)
  assert.equal(await page.getByText('agents receive no skills', { exact: false }).count(), 0)
  // The mode field keeps the focus across its own save, so the arrow keys keep working.
  await page.getByLabel('Skill use across all agents').focus()
  await page.keyboard.press('ArrowUp')
  await page.getByRole('status').filter({ hasText: 'Skill use is Shadow, so agents receive no skills' }).waitFor(); await idle()
  assert.equal(await page.evaluate(() => document.activeElement.tagName), 'SELECT')
  await page.keyboard.press('ArrowDown')
  await page.waitForFunction(() => !document.querySelector('select').disabled && document.querySelector('select').value === 'active')
  await idle()
  assert.equal(await page.evaluate(() => document.activeElement.tagName), 'SELECT')
  // Enter in the search box while a mode change is being saved waits for the save instead of abandoning it.
  modeSave = new Promise(resolve => { releaseModeSave = resolve })
  await Promise.all([
    page.waitForRequest(request => request.method() === 'PUT'),
    page.getByLabel('Skill use across all agents').selectOption('shadow'),
  ])
  await page.getByLabel('Search skills').fill('ARCHI')
  await page.getByLabel('Search skills').press('Enter')
  await page.waitForTimeout(500)
  assert.equal(requests.some(request => request.search === '?query=ARCHI'), false)
  releaseModeSave(); modeSave = Promise.resolve()
  await page.getByText('Skill mode saved.', { exact: true }).waitFor()
  await assertEventually(() => requests.some(request => request.search === '?query=ARCHI'))
  await idle()
  assert.equal(await page.getByLabel('Skill use across all agents').inputValue(), 'shadow')
  await page.getByLabel('Search skills').fill('')
  await assertEventually(() => requests.slice(-3).every(request => request.search === ''))
  await idle()
  await page.getByLabel('Skill use across all agents').selectOption('active')
  await page.waitForFunction(() => !document.querySelector('select').disabled && document.querySelector('select').value === 'active')
  await idle()
  failDetail = true
  await page.getByRole('button', { name: 'Read Archive procedure', exact: true }).click()
  await page.getByRole('alert').filter({ hasText: 'Controlled read conflict' }).waitFor()
  // A skill deleted elsewhere (another tab, the retention sweep) is not an error to puzzle over: the list is read again.
  failDetail = false; goneDetail = true
  const listReads = () => requests.filter(request => request.method === 'GET' && request.path === '/api/skills').length
  const readsBeforeGone = listReads()
  await page.getByRole('button', { name: 'Read Archive procedure', exact: true }).click()
  await page.getByRole('status').filter({ hasText: 'That skill is no longer in the library; the list has been read again.' }).waitFor()
  assert.equal(listReads(), readsBeforeGone + 1)
  assert.equal(await page.getByRole('alert').count(), 0)
  goneDetail = false; slowDetail = true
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
  // The Retire control is gone with the skill's retirement; the focus moves to the same skill's Read control.
  await idle()
  assert.equal(await focused(), 'Read Archive procedure')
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
  // Nothing is left of the deleted row, and no other row is shown: the focus moves to the search field, not to the page top.
  assert.equal(await focused(), 'skill-library-search')
  assert.equal(requests.filter(request => request.method === 'DELETE').length, 1)
  assert.equal(requests.some(request => request.path.startsWith('/api/agents/')), false)
  assert.deepEqual(errors, [])
  // Mine: skills written by hand, part by part, never removed automatically.
  deleted = false
  const mineTab = page.getByRole('tab', { name: /^Mine/ }), learnedTab = page.getByRole('tab', { name: /^Learned/ })
  failOwnPage = true
  await mineTab.click()
  await page.getByRole('alert').filter({ hasText: 'Mine unavailable' }).waitFor()
  assert.equal(await learnedTab.getAttribute('aria-selected'), 'true')
  failOwnPage = false
  await mineTab.click()
  await page.getByText('You have not written any skills yet.', { exact: true }).waitFor()
  assert.equal(await page.getByLabel('Search skills').count(), 0, 'a confirmed empty tab has nothing to search')
  assert.equal(await page.locator('.skill-library-statuses').count(), 0)
  assert.equal(await page.getByRole('button', { name: 'New skill', exact: true }).isVisible(), true)
  assert.equal(requests.filter(request => request.path === '/api/skills' && request.method === 'GET').at(-1).origin, 'user')
  assert.equal(await page.getByLabel('Skill use across all agents').count(), 0)
  assert.equal(await page.getByRole('button', { name: 'Mine past conversations', exact: true }).count(), 0)
  // The tabs answer the arrow keys.
  await mineTab.focus(); await page.keyboard.press('ArrowRight')
  await page.waitForFunction(() => document.activeElement?.getAttribute('aria-selected') === 'true' && document.activeElement.textContent.startsWith('Learned'))
  await idle()
  assert.equal(requests.filter(request => request.path === '/api/skills' && request.method === 'GET').at(-1).origin, 'learned')
  await page.keyboard.press('ArrowLeft')
  await page.waitForFunction(() => document.activeElement?.getAttribute('aria-selected') === 'true' && document.activeElement.textContent.startsWith('Mine'))
  await idle()
  await page.getByRole('button', { name: 'New skill', exact: true }).click()
  const form = page.locator('form.skill-editor')
  await form.waitFor()
  assert.deepEqual(await form.locator('label').allInnerTexts(), ['Title', 'One-line summary', 'When to use it', 'Prerequisites (optional)', 'Procedure',
    'What to avoid (optional)', 'Verification', 'Capability requirements (optional)'])
  await form.getByText('The steps, in order. One step per line; put commands between backticks.', { exact: true }).waitFor()
  const size = () => form.locator('.skill-editor-size').innerText()
  assert.match(await size(), /^\d+ of 65,536 bytes$/)
  await page.getByRole('button', { name: 'Save skill', exact: true }).click()
  await form.getByText('Title is required.', { exact: true }).waitFor()
  await form.getByText('Procedure needs at least one line.', { exact: true }).waitFor()
  await page.waitForFunction(() => document.activeElement?.id === 'skill-form-title')
  assert.equal(requests.some(request => request.method === 'POST' && request.path === '/api/skills'), false)
  await page.getByLabel('Title', { exact: true }).fill('Rotate the build logs')
  await mineTab.click()
  assert.equal(await form.isVisible(), true)
  await page.keyboard.press('ArrowRight')
  await page.getByRole('button', { name: 'Keep editing', exact: true }).click()
  assert.equal(await page.getByLabel('Title', { exact: true }).inputValue(), 'Rotate the build logs')
  await page.getByLabel('One-line summary', { exact: true }).fill('Keeps the build disk from filling.')
  await page.getByLabel('When to use it', { exact: true }).fill('The build disk passes 80 percent.')
  await page.getByLabel('Procedure', { exact: true }).fill('Run `logrotate -f /etc/logrotate.conf`.\n\n  Check `df -h`.  ')
  const before = await size()
  await page.getByLabel('Verification', { exact: true }).fill('Disk use is below 70 percent.')
  assert.notEqual(await size(), before)
  // A long skill: its size against the limit follows the typing, and the form says how agents get it.
  const procedure = page.getByLabel('Procedure', { exact: true })
  const steps = await procedure.inputValue()
  const cardNote = form.getByText('A skill over 8 KiB is not sent to agents by itself.')
  assert.equal(await cardNote.count(), 0)
  const kilobyte = 'ä'.repeat(512)
  await procedure.fill(Array.from({ length: 63 }, () => kilobyte).join('\n'))
  await cardNote.waitFor()
  const bytes = async () => Number((await size()).split(' of ')[0].replaceAll(',', ''))
  const longBytes = await bytes()
  assert.ok(longBytes > 63 * 1024 && longBytes <= 65_536, String(longBytes))
  await procedure.press('Control+End'); await procedure.pressSequentially('More.')
  assert.equal(await bytes(), longBytes + 5)
  await procedure.fill(Array.from({ length: 65 }, () => kilobyte).join('\n'))
  assert.match(await size(), /of 65,536 bytes: shorten it to save\.$/)
  await procedure.fill(steps)
  assert.equal(await cardNote.count(), 0)
  await page.getByRole('button', { name: 'Save skill', exact: true }).click()
  await page.getByText('Skill “Rotate the build logs” saved in Mine.', { exact: true }).waitFor()
  assert.deepEqual(JSON.parse(requests.findLast(request => request.method === 'POST' && request.path === '/api/skills').body), { document: {
    title: 'Rotate the build logs', summary: 'Keeps the build disk from filling.', useWhen: 'The build disk passes 80 percent.', requires: [],
    procedure: ['Run `logrotate -f /etc/logrotate.conf`.', 'Check `df -h`.'], avoid: [], verify: ['Disk use is below 70 percent.'], capabilityRequirements: [] } })
  assert.match(await page.locator('.skill-library-list > li').innerText(), /Written by you · revision 1[\s\S]*Never removed automatically\./)
  await idle()
  assert.equal(await focused(), 'Read Rotate the build logs')
  // Editing saves a new revision from the one opened.
  await page.getByRole('button', { name: 'Edit Rotate the build logs', exact: true }).click()
  await form.waitFor()
  assert.equal(await page.getByLabel('Procedure', { exact: true }).inputValue(), 'Run `logrotate -f /etc/logrotate.conf`.\nCheck `df -h`.')
  await page.getByLabel('Title', { exact: true }).fill('Rotate and compress the build logs')
  await page.getByRole('button', { name: 'Save skill', exact: true }).click()
  await page.getByText('Skill “Rotate and compress the build logs” saved as a new revision.', { exact: true }).waitFor()
  assert.equal(JSON.parse(requests.findLast(request => request.method === 'PUT').body).expectedRevision, 1)
  await page.getByRole('button', { name: 'Read Rotate and compress the build logs', exact: true }).click()
  await page.getByText('Revision 2. Written by you.', { exact: true }).waitFor()
  // A skill changed elsewhere refuses the first save, keeps the text, and is replaced only by saving again.
  await page.getByRole('button', { name: 'Edit Rotate and compress the build logs', exact: true }).click()
  await form.waitFor()
  own = [{ ...own[0], revision: 3 }]
  await page.getByLabel('Title', { exact: true }).fill('Rotate, compress and prune the build logs')
  await page.getByRole('button', { name: 'Save skill', exact: true }).click()
  await page.getByRole('alert').filter({ hasText: 'changed elsewhere after you opened it. Your text is kept here: save again to replace revision 3' }).waitFor()
  assert.equal(await page.getByLabel('Title', { exact: true }).inputValue(), 'Rotate, compress and prune the build logs')
  assert.equal(own[0].revision, 3)
  await page.getByRole('button', { name: 'Save skill', exact: true }).click()
  await page.getByText('Skill “Rotate, compress and prune the build logs” saved as a new revision.', { exact: true }).waitFor()
  assert.equal(JSON.parse(requests.findLast(request => request.method === 'PUT').body).expectedRevision, 3)
  // Retire and Restore.
  await page.getByRole('button', { name: 'Retire Rotate, compress and prune the build logs', exact: true }).click()
  await page.getByRole('status').filter({ hasText: 'Restore brings it back' }).waitFor()
  await page.getByRole('button', { name: 'Confirm retire', exact: true }).click()
  await page.getByRole('button', { name: 'Restore Rotate, compress and prune the build logs', exact: true }).click()
  await page.getByText('“Rotate, compress and prune the build logs” is active again.', { exact: true }).waitFor()
  assert.deepEqual(errors, [])
  console.log('Chromium Skill Library smoke passed: lazy top-level entry, shared routes and origin display, row summaries and removal dates, status filter and search, modes and their feedback, the missing-provider warning, all-agent mining/retry, the procedure shown by its parts, reviewed revision activation, Keep, paging both ways, errors, navigation cancellation, retirement and confirmed deletion; Mine and Learned tabs by pointer and keys; the skill form with its parts, help, size and errors; saving, editing, retiring and restoring an own skill.')
} catch (error) { failures.push(error) }
finally {
  releaseSlow?.()
  const cleanup = await Promise.allSettled([browser?.close(), server?.close(), ownsHtml ? fs.unlink(htmlPath) : undefined])
  for (const result of cleanup) if (result.status === 'rejected') failures.push(result.reason)
}
if (failures.length) throw new AggregateError(failures, 'Skill Library regression check failed.')
