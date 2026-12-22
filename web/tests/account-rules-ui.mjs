// Account → Rules for a User-role account, in the production App against a localhost fixture of the routes it calls:
// the Global rules are read-only, the account's own agent and project rules are managed, and the fixture refuses a
// Global write exactly as the server does. An Administrator has no Account → Rules: Settings → Rules is its one place.
// HARNESS_ACCOUNT_RULES_SCREENSHOTS=<dir> keeps a picture of each state at both widths.
import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { attentionPage } from '../../scripts/attention-test-fixture.mjs'
import { authState, fixtureUserId, installSessionRoutes } from '../../scripts/session-test-fixture.mjs'
import { webAppBuild } from '../../scripts/web-build-fixture.mjs'

const root = fileURLToPath(new URL('../../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')

const id = (n) => `11111111-0000-4000-8000-${String(n).padStart(12, '0')}`
const agentId = id(1), projectId = id(2)
const stamp = '2026-11-10T10:00:00Z'
const rule = (n, scope, extra = {}) => ({ id: id(n), scope, projectId: scope === 'project' ? projectId : null, agentId: scope === 'agent' ? agentId : null,
  kind: 'shell', effect: 'deny', access: null, pattern: 'git push *', note: '', enabled: true, position: 1, defaultKey: null, source: 'settings', revision: 1,
  createdAt: stamp, updatedAt: stamp, validationError: null, ...extra })
const globalRefusal = { error: 'Global rules apply to every account, so only an Administrator can add, change or delete them. You can add rules for your own agents and projects.',
  code: 'administrator_required' }
const shots = process.env.HARNESS_ACCOUNT_RULES_SCREENSHOTS

const app = await webAppBuild('harness-account-rules-')
let server, browser
const checks = [], failures = []
try {
  await app.build()
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: app.output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port

  /** One isolated page with its own fixture state. */
  async function open({ viewport = { width: 1440, height: 900 }, role = 'User', prepare = () => {} } = {}) {
    const context = await browser.newContext({ viewport })
    const page = await context.newPage()
    page.setDefaultTimeout(15000)
    const state = {
      errors: [], writes: [], failRules: false, holdRules: null,
      agents: [{ id: agentId, ownerUserId: fixtureUserId, name: 'Coder', systemPrompt: 'Code.', stepLimit: null, gender: null }],
      rules: [
        rule(11, 'global', { pattern: 'git * push * {--force*,-f*} *', note: 'Force-pushing rewrites published history.', defaultKey: 'force-push' }),
        rule(12, 'global', { kind: 'path', access: 'write', pattern: '.git', note: 'Change repository internals only through git commands.', defaultKey: 'git-internals-write', position: 2 }),
        rule(13, 'agent', { pattern: 'npm publish *', note: 'Ask me before publishing.' }),
      ],
    }
    prepare(state)
    page.on('pageerror', (error) => state.errors.push(error.message))
    await page.route('**/*', async (route) => {
      const request = route.request(), url = new URL(request.url()), path = url.pathname, method = request.method()
      if (url.origin !== origin) { state.errors.push('External request: ' + url.origin); return route.abort() }
      if (!path.startsWith('/api/')) return route.continue()
      const json = (value, status = 200) => route.fulfill({ status, json: value })
      if (method !== 'GET') state.writes.push({ method, path, body: request.postData() ? request.postDataJSON() : null })
      if (path === '/api/rules' && method === 'GET') {
        if (state.holdRules) await state.holdRules
        if (state.failRules) return json({ error: 'The database is not reachable.' }, 503)
        return json({ rules: state.rules, canEditGlobal: role === 'Administrator', parser: { available: true, error: null }, knownTools: ['exec', 'web_fetch'] })
      }
      if (path === '/api/rules' && method === 'POST') {
        const body = request.postDataJSON()
        if (body.scope === 'global' && role !== 'Administrator') return json(globalRefusal, 403)
        const created = rule(20 + state.rules.length, body.scope, { ...body, position: body.position ?? 9 })
        state.rules.push(created)
        return json(created, 201)
      }
      const single = /^\/api\/rules\/([0-9a-f-]{36})$/.exec(path)
      if (single) {
        const stored = state.rules.find((item) => item.id === single[1])
        if (!stored) return json({ error: 'This rule no longer exists. Reload the rules.' }, 404)
        if (stored.scope === 'global' && role !== 'Administrator') return json(globalRefusal, 403)
        if (method === 'DELETE') { state.rules = state.rules.filter((item) => item !== stored); return route.fulfill({ status: 204 }) }
        const { expectedRevision, ...body } = request.postDataJSON()
        if (expectedRevision !== stored.revision) return json({ error: 'The rule changed since it was loaded. Refresh and try again.' }, 409)
        Object.assign(stored, body, { revision: expectedRevision + 1 })
        return json(stored)
      }
      if (path === '/api/rules/evaluate') {
        const forcePush = state.rules[0]
        return json({ allowed: false, analysed: true,
          denials: [{ subjectKind: 'command', subject: 'git push -f', construct: 'command', reason: 'Matches the global shell deny rule.', suggestion: 'Push normally, or ask the user to do it.',
            uncertain: false, scope: 'global', rule: forcePush }],
          matches: [{ subjectKind: 'command', subject: 'git push -f', scope: 'global', match: 'definite', rule: forcePush }],
          commands: [{ argv: ['git', 'push', '-f'], dynamic: [false, false, false], origin: 'command' }], paths: [], opaque: [], parser: { available: true, error: null } })
      }
      if (path === '/api/agents') return json(state.agents)
      if (path === '/api/projects') return json([{ id: projectId, name: 'Harness repo', state: 'ready' }])
      if (path === '/api/providers') return json([])
      if (path === '/api/provider-plugins') return json([])
      if (path === '/api/provider/status') return json({ provider: 'Main chat', model: 'qwen', status: 'reachable', contextMaximum: 131072, contextCapabilityStatus: 'available',
        compatibilityStatus: 'compatible', reservedCompletionTokens: 4096, exactPromptCountingStatus: 'not_probed' })
      if (path === '/api/provider-outages') return json([])
      if (path === '/api/health/live') return json({ status: 'live' })
      if (path === '/api/health/ready') return json({ status: 'ready', database: 'ready' })
      if (path === '/api/me') return json({ id: fixtureUserId, displayName: 'Fixture user', recoveryEmail: null })
      if (path === `/api/agents/${agentId}/conversations` || path === '/api/conversations') return json([])
      if (path === '/api/push/configuration') return json({ available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true })
      if (path === '/api/notifications/state/v2') return json(attentionPage(url))
      if (path === '/api/notifications/events/v2') return route.fulfill({ contentType: 'text/event-stream', body: ': isolated fixture\n\n' })
      if (path === '/api/storage') return json({ error: 'Storage is outside this fixture.' }, 503)
      if (path === '/api/skills/settings') return json({ mode: 'shadow' })
      state.errors.push('Unexpected API request: ' + method + ' ' + path)
      return json({ error: 'Unexpected fixture route' }, 404)
    })
    await installSessionRoutes(page, { auth: () => authState({ user: { id: fixtureUserId, username: 'fixture', displayName: 'Fixture user', role } }) })
    await page.goto(origin)
    currentPage = page
    return { context, page, state }
  }
  let currentPage = null
  const check = async (name, run) => {
    try { await run(); checks.push(name) } catch (error) {
      failures.push(`${name}: ${error.message}`)
      if (shots && currentPage) await currentPage.screenshot({ path: `${shots}/failed-${failures.length}.png`, fullPage: true }).catch(() => {})
    }
  }
  const shot = async (page, name) => { if (shots) await page.screenshot({ path: `${shots}/${name}.png` }) }
  const openAccount = async (page) => {
    const wide = page.viewportSize().width > 800
    if (wide) await page.getByRole('banner').getByRole('button', { name: 'Account', exact: true }).click()
    else {
      await page.locator('header button', { hasText: 'Chat' }).first().click()
      await page.getByRole('menuitem', { name: 'Account' }).or(page.getByRole('button', { name: 'Account', exact: true })).last().click()
    }
    await page.getByRole('heading', { name: 'Profile and security' }).waitFor()
  }
  const openRules = async (page) => {
    await openAccount(page)
    if (page.viewportSize().width <= 800) await page.getByRole('button', { name: 'Account', exact: true }).last().click()
    await page.getByRole('button', { name: 'Rules Guardrails for your agents', exact: true }).click()
  }
  /** The keyboard focus is on the button with this text, once the request that disabled it is over. */
  const focusedOn = (page, text) => page.waitForFunction((expected) => document.activeElement?.textContent === expected, text)
  const group = (page, title) => page.locator('.deny-rule-group', { has: page.getByRole('heading', { name: title }) })

  {
    const { context, page, state } = await open()
    await openRules(page)
    await check('a User reads the Global rules without controls and is told who manages them', async () => {
      const global = group(page, /^Global/)
      await global.getByText('git * push * {--force*,-f*} *', { exact: true }).waitFor()
      assert.equal(await global.locator('.deny-rule').count(), 2)
      assert.equal(await global.getByRole('button').count(), 0)
      await global.getByText('An Administrator manages the Global rules.', { exact: false }).waitFor()
      await page.getByText('A Global rule applies to every account on this Harness, yours included', { exact: false }).waitFor()
      assert.equal(await page.getByText('adds rules for its own agents and projects under Account', { exact: false }).count(), 0)
    })
    await check('its own agent rule has Edit, Disable and Delete, and disabling it is saved', async () => {
      const own = group(page, /^Agent: Coder/)
      assert.deepEqual(await own.getByRole('button').allTextContents(), ['Edit', 'Disable', 'Delete'])
      await own.getByRole('button', { name: 'Disable', exact: true }).click()
      await own.getByRole('button', { name: 'Enable', exact: true }).waitFor()
      const write = state.writes.at(-1)
      assert.equal(write.method + ' ' + write.path, `PUT /api/rules/${id(13)}`)
      assert.equal(write.body.enabled, false)
      assert.equal(write.body.scope, 'agent')
      await focusedOn(page, 'Enable')
    })
    await shot(page, 'user-list-1440')
    await check('the editor offers only the account’s own agents and projects, starting on an agent', async () => {
      await page.getByRole('button', { name: 'Add rule', exact: true }).click()
      const scope = page.getByRole('combobox', { name: 'Scope', exact: true })
      assert.deepEqual(await scope.locator('option').allTextContents(), ['Agent: one of your agents', 'Project: one of your projects'])
      assert.equal(await scope.inputValue(), 'agent')
      // Saving without choosing the agent is caught before any request.
      await page.getByLabel('Pattern').fill('rm -rf *')
      assert.equal(await group(page, /^Agent: Coder/).getByRole('button', { name: 'Edit' }).isDisabled(), true)
      await page.getByRole('button', { name: 'Add rule', exact: true }).last().click()
      await page.getByRole('alert').filter({ hasText: 'Choose the agent this rule applies to.' }).waitFor()
      assert.equal(state.writes.some((write) => write.method === 'POST'), false)
      await shot(page, 'user-editor-1440')
    })
    await check('a project rule is added with the keyboard alone and appears under the project’s name', async () => {
      const scope = page.getByRole('combobox', { name: 'Scope', exact: true })
      await scope.focus()
      await scope.selectOption('project')
      await page.keyboard.press('Tab')
      assert.equal(await page.evaluate(() => document.activeElement?.closest('label')?.textContent?.startsWith('Project')), true)
      await page.getByRole('combobox', { name: 'Project', exact: true }).selectOption(projectId)
      await page.getByLabel('Pattern').focus()
      await page.keyboard.press('Enter')
      await page.getByRole('status').filter({ hasText: "Rule 'rm -rf *' added." }).waitFor()
      const write = state.writes.findLast((item) => item.method === 'POST')
      assert.deepEqual({ scope: write.body.scope, projectId: write.body.projectId, agentId: write.body.agentId, pattern: write.body.pattern },
        { scope: 'project', projectId, agentId: null, pattern: 'rm -rf *' })
      await group(page, /^Project: Harness repo/).getByText('rm -rf *', { exact: true }).waitFor()
      await focusedOn(page, 'Add rule')
    })
    await check('Test runs against the rules that bind the account', async () => {
      await page.getByRole('textbox', { name: 'Command', exact: true }).fill('git push -f')
      assert.deepEqual(await page.getByRole('combobox', { name: 'As agent', exact: true }).locator('option').allTextContents(), ['No agent (global rules only)', 'Coder'])
      await page.getByRole('combobox', { name: 'As agent', exact: true }).selectOption(agentId)
      await page.getByRole('button', { name: 'Test against rules', exact: true }).click()
      await page.locator('.rule-evaluation').getByText('refused', { exact: true }).waitFor()
      assert.deepEqual(state.writes.at(-1), { method: 'POST', path: '/api/rules/evaluate', body: { agentId, command: 'git push -f' } })
      await focusedOn(page, 'Test against rules')
      const subject = page.getByRole('combobox', { name: 'Check', exact: true })
      await subject.selectOption('tool')
      assert.equal(await page.locator('.rule-evaluation').count(), 0)
      assert.equal(await page.locator('.rule-test select').last().inputValue(), '')
      await subject.selectOption('command')
      assert.equal(await page.getByRole('textbox', { name: 'Command', exact: true }).inputValue(), 'git push -f')
    })
    await check('a rule changed elsewhere keeps the typed edits, and saves after Reload rules', async () => {
      const own = group(page, /^Agent: Coder/)
      await own.getByRole('button', { name: 'Edit', exact: true }).click()
      await page.getByLabel('Note').fill('Typed here.')
      state.rules.find((item) => item.id === id(13)).revision += 1
      const save = page.getByRole('button', { name: 'Save rule', exact: true })
      await save.click()
      await page.getByRole('alert').filter({ hasText: 'The rule changed since it was loaded.' }).waitFor()
      await page.getByRole('button', { name: 'Reload rules', exact: true }).click()
      await focusedOn(page, 'Reload rules')
      assert.equal(await page.getByLabel('Note').inputValue(), 'Typed here.')
      await save.click()
      await page.getByRole('status').filter({ hasText: "Rule 'npm publish *' saved." }).waitFor()
      assert.equal(state.writes.at(-1).body.note, 'Typed here.')
      await focusedOn(page, 'Edit')
    })
    await check('deleting an own rule asks first and then removes it', async () => {
      const own = group(page, /^Agent: Coder/)
      await own.getByRole('button', { name: 'Delete', exact: true }).click()
      await own.getByRole('button', { name: 'Confirm deletion', exact: true }).click()
      await page.getByRole('status').filter({ hasText: "Rule 'npm publish *' deleted." }).waitFor()
      // The notice is set before the list re-renders without the group: wait for the heading to go, then check.
      await page.getByRole('heading', { name: /^Agent: Coder/ }).waitFor({ state: 'detached' })
      assert.equal(state.writes.at(-1).path, `/api/rules/${id(13)}`)
    })
    assert.deepEqual(state.errors, [])
    await context.close()
  }

  {
    // No rule, agent-less account: the page says what to do instead of showing an empty list.
    const { context, page, state } = await open({ prepare: (state) => { state.rules = state.rules.slice(0, 2); state.agents = [] } })
    await openRules(page)
    await check('an account with no rules of its own is told how to add one, and one with no agents what to do first', async () => {
      await page.getByText('You have no rules of your own yet.', { exact: false }).waitFor()
      await page.getByRole('button', { name: 'Add rule', exact: true }).click()
      await page.getByText('You have no agents yet. Create one under Agents, then add its rule here.', { exact: true }).waitFor()
    })
    assert.deepEqual(state.errors, [])
    await context.close()
  }

  {
    let release
    const { context, page, state } = await open({ prepare: (state) => { state.holdRules = new Promise((resolve) => { release = resolve }) } })
    await openRules(page)
    await check('loading is announced, a failed load says why and Reload recovers', async () => {
      await page.getByRole('status').filter({ hasText: 'Loading rules…' }).waitFor()
      assert.equal(await page.getByRole('button', { name: 'Add rule', exact: true }).count(), 0)
      state.failRules = true
      release()
      await page.getByRole('alert').filter({ hasText: 'The database is not reachable.' }).waitFor()
      await shot(page, 'user-error-1440')
      state.failRules = false
      state.holdRules = null
      await page.getByRole('button', { name: 'Reload rules', exact: true }).click()
      await group(page, /^Agent: Coder/).waitFor()
      assert.equal(await page.getByRole('alert').count(), 0)
    })
    assert.deepEqual(state.errors, [])
    await context.close()
  }

  {
    const { context, page, state } = await open({ viewport: { width: 390, height: 844 } })
    await check('Account → Rules fits a phone-width viewport, list and editor', async () => {
      await openRules(page)
      await group(page, /^Agent: Coder/).waitFor()
      const fits = () => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)
      assert.equal(await fits(), true)
      await shot(page, 'user-list-390')
      await group(page, /^Agent: Coder/).getByRole('button', { name: 'Edit', exact: true }).click()
      await page.getByRole('group', { name: 'Edit rule' }).waitFor()
      // The editor opens above the list: it is brought into view with the keyboard in its first field.
      const scope = page.getByRole('combobox', { name: 'Scope', exact: true })
      assert.equal(await scope.inputValue(), 'agent')
      assert.equal(await scope.evaluate((element) => element === document.activeElement), true)
      const box = await scope.boundingBox()
      assert.ok(box.y >= 0 && box.y + box.height <= 844, JSON.stringify(box))
      assert.equal(await fits(), true)
      await shot(page, 'user-editor-390')
    })
    assert.deepEqual(state.errors, [])
    await context.close()
  }

  {
    const { context, page, state } = await open({ role: 'Administrator' })
    await check('an Administrator has no Account → Rules: Settings → Rules is its one place', async () => {
      await openAccount(page)
      await page.getByRole('button', { name: /^Providers/ }).waitFor()
      assert.equal(await page.getByRole('button', { name: 'Rules Guardrails for your agents', exact: true }).count(), 0)
    })
    assert.deepEqual(state.errors.filter((error) => !/\/api\/(https|settings|admin|command-templates|channel|mcp|language-packs|goal-ledger|runtime|web-search)/.test(error)), [])
    await context.close()
  }
} catch (error) {
  failures.push(error.stack ?? String(error))
} finally {
  await browser?.close()
  await server?.close()
  await app.dispose()
}
for (const name of checks) console.log('ok - ' + name)
for (const failure of failures) console.error('not ok - ' + failure)
console.log(`${checks.length} passed, ${failures.length} failed`)
if (failures.length > 0) process.exitCode = 1
