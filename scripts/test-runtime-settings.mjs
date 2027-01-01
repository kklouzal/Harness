// Production App integration with isolated HTTP fixtures; never contacts a live service.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { createRequire } from 'node:module'
import { createHash } from 'node:crypto'
import { fileURLToPath } from 'node:url'
import { attentionPage } from './attention-test-fixture.mjs'
import { installSessionRoutes } from './session-test-fixture.mjs'
import { webAppBuild } from './web-build-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const app = await webAppBuild('harness-runtime-settings-'), { output } = app
let server, browser
const checks = [], failures = []
const assertEventually = async (predicate, timeout = 10_000) => {
  const deadline = Date.now() + timeout
  while (!predicate()) { if (Date.now() > deadline) throw new Error('Condition was not reached.'); await new Promise(resolve => setTimeout(resolve, 20)) }
}
try {
  await app.build()
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const page = await browser.newPage({ viewport: { width: 1300, height: 900 } })
  page.setDefaultTimeout(15000)
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const errors = [], puts = []
  page.on('pageerror', error => errors.push(error.message))
  let settings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000, compactionEnableThinking: false, taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 }
  let saveFailure = 0, failStatus = false
  const https = {
    supported: true, configured: true, state: 'ready', hostname: 'harness.example.test', httpsUrl: 'https://harness.example.test',
    message: null, externalAddress: null, notBefore: null, notAfter: null, renewAt: null, caNotAfter: null,
    caCertificateAvailable: false, certificateDurationDays: 825, certificateRenewBeforeDays: 95,
    companion: { hostname: 'devices.example.test', previousHostname: null, state: 'ready', url: null, message: null,
      externalAddress: null, notAfter: null, deviceCaNotAfter: null, deviceCaReady: true, proxyCertificateStale: false },
  }
  let skillMode = 'shadow', skillGets = 0, holdSkillPut = false, releaseSkillPut = null
  const skillPuts = [], failedRequests = []
  let subagentSettings = { activeChildrenPerAgent: 4, creationsPerRun: 32, activationMinutes: 60, retirementMinutes: 60, waitTimeoutMinutes: 60,
    maxDepth: 1, activeMembersPerTeam: 8, messagesPerTurn: 200, messagesPerActivation: 20, teamTokenBudget: 0, revision: 3 }
  const subagentPuts = []
  page.on('requestfailed', request => failedRequests.push(request.method() + ' ' + new URL(request.url()).pathname))
  await page.route('**/*', async route => {
    const request = route.request(), url = new URL(request.url()), pathname = url.pathname
    if (url.origin !== origin) { errors.push('Unexpected external request: ' + url.origin); return route.abort() }
    if (!pathname.startsWith('/api/')) return route.continue()
    if (pathname === '/api/settings') {
      if (request.method() === 'PUT') {
        const body = request.postDataJSON(); puts.push(body)
        if (saveFailure) return route.fulfill({ status: saveFailure, json: { error: saveFailure === 409 ? 'Runtime settings changed; reload before saving.' : 'Controlled settings service failure.' } })
        assert.equal(body.expectedRevision, settings.revision)
        const { expectedRevision, ...values } = body
        settings = { ...values, revision: expectedRevision + 1 }
      }
      return route.fulfill({ json: settings })
    }
    // Settings → Runtime → Subagents (SubagentSettings.cs): the limits with their own revision.
    if (pathname === '/api/settings/subagents') {
      if (request.method() === 'PUT') {
        const body = request.postDataJSON(); subagentPuts.push(body)
        if (body.revision !== subagentSettings.revision) return route.fulfill({ status: 409, json: { error: 'Settings changed since they were loaded. Refresh and try again.' } })
        subagentSettings = { ...body, revision: body.revision + 1 }
      }
      return route.fulfill({ json: subagentSettings })
    }
    if (pathname === '/api/provider/status' && failStatus) return route.fulfill({ status: 503, json: { error: 'Controlled status refresh failure' } })
    if (pathname === '/api/provider/status') return route.fulfill({ json: { provider: 'Fixture', model: 'Fixture model', status: 'reachable', contextMaximum: 131072, contextCapabilityStatus: 'available', compatibilityStatus: 'compatible', reservedCompletionTokens: settings.reservedCompletionTokens, exactPromptCountingStatus: 'not_probed' } })
    if (pathname === '/api/health/live') return route.fulfill({ json: { status: 'live' } })
    if (pathname === '/api/health/ready') return route.fulfill({ json: { status: 'ready', database: 'ready' } })
    if (pathname === '/api/me') return route.fulfill({ json: { id: 'fixture-user', displayName: 'Fixture user' } })
    if (pathname === '/api/admin/providers') return route.fulfill({ json: { providers: [], unavailableDefaultRoles: [] } })
    if (['/api/agents', '/api/providers', '/api/provider-plugins', '/api/channel-plugins', '/api/channel-accounts', '/api/channel-bindings', '/api/projects'].includes(pathname)) return route.fulfill({ json: [] })
    if (pathname === '/api/conversations') return route.fulfill({ json: { conversations: [], nextCursor: null } })
    if (pathname === '/api/push/configuration') return route.fulfill({ json: { available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true } })
    if (pathname === '/api/notifications/state/v2') return route.fulfill({ json: attentionPage(url) })
    if (pathname === '/api/notifications/events/v2') return route.fulfill({ contentType: 'text/event-stream', body: ': isolated fixture\n\n' })
    if (pathname === '/api/https' && request.method() === 'GET') return route.fulfill({ json: https })
    if (pathname === '/api/storage') return route.fulfill({ status: 503, json: { error: 'Storage is outside this isolated fixture.' } })
    if (pathname === '/api/skills/settings') {
      if (request.method() === 'PUT') {
        skillPuts.push(request.postDataJSON())
        if (holdSkillPut) { holdSkillPut = false; await new Promise(resolve => { releaseSkillPut = resolve }) }
        skillMode = request.postDataJSON().mode
      } else skillGets++
      return route.fulfill({ json: { mode: skillMode } }).catch(() => {})
    }
    errors.push('Unexpected API request: ' + request.method() + ' ' + pathname)
    return route.fulfill({ status: 404, json: { error: 'Unexpected fixture route' } })
  })
  await installSessionRoutes(page)
  await page.goto(origin)
  await page.getByRole('button', { name: 'Settings', exact: true }).click()
  const managed = page.getByRole('form', { name: 'Managed HTTPS' })
  const hostname = managed.getByLabel('Hostname', { exact: true })
  const companion = managed.getByLabel('Companion hostname', { exact: true })
  const refresh = managed.getByRole('button', { name: 'Refresh status' })
  await hostname.fill('draft.example.test')
  await companion.fill('draft-devices.example.test')
  Object.assign(https, { configured: false, state: 'disabled', hostname: null, httpsUrl: null, companion: null })
  await refresh.click()
  await managed.getByText('HTTPS disabled', { exact: true }).waitFor()
  assert.equal(await hostname.inputValue(), 'draft.example.test')
  assert.equal(await companion.inputValue(), 'draft-devices.example.test')
  await managed.getByRole('button', { name: 'Discard hostname changes' }).click()
  assert.equal(await hostname.inputValue(), '')
  assert.equal(await companion.inputValue(), '')
  Object.assign(https, { configured: true, state: 'ready', hostname: 'new.example.test', httpsUrl: 'https://new.example.test' })
  await refresh.click()
  await managed.getByText('HTTPS ready', { exact: true }).waitFor()
  assert.equal(await hostname.inputValue(), 'new.example.test')
  Object.assign(https, { configured: false, state: 'disabled', hostname: null, httpsUrl: null })
  await refresh.click()
  await managed.getByText('HTTPS disabled', { exact: true }).waitFor()
  assert.equal(await hostname.inputValue(), '')
  checks.push('HTTPS status refresh preserves edits, discard uses the latest values and a removed hostname clears when pristine')
  await page.getByRole('button', { name: 'Runtime Context and command limits', exact: true }).click()
  const tokens = page.locator('#settings-reserve-tokens')
  const compactionThinking = page.getByRole('checkbox', { name: 'Request thinking for summarization and compaction', exact: true })
  const save = page.getByRole('button', { name: 'Save runtime settings', exact: true })
  await tokens.waitFor()
  assert.equal(await tokens.inputValue(), '4096')
  assert.equal(await compactionThinking.isChecked(), false)
  checks.push('Actual App initializes the runtime controls from the saved settings')
  await compactionThinking.check(); await save.click()
  await page.getByRole('status').filter({ hasText: 'Saved. New provider calls' }).waitFor()
  assert.deepEqual(puts[0], { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000, compactionEnableThinking: true, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50, expectedRevision: 7 })
  checks.push('Save sends the changed flag with the existing settings and the revision they were read at')
  const reopen = async () => { await page.reload(); await page.getByRole('button', { name: 'Settings', exact: true }).click(); await page.getByRole('button', { name: 'Runtime Context and command limits', exact: true }).click(); await tokens.waitFor() }
  await reopen()
  assert.equal(await compactionThinking.isChecked(), true)
  checks.push('Persisted values survive complete App reload and Settings reopening')
  saveFailure = 409; await tokens.fill('4500'); await save.click()
  await page.getByRole('alert').filter({ hasText: 'Runtime settings changed' }).waitFor()
  assert.equal(puts.at(-1).expectedRevision, 8)
  assert.equal(await page.getByRole('status').filter({ hasText: /saved/i }).count(), 0)
  assert.equal(settings.reservedCompletionTokens, 4096)
  checks.push('Revision conflict remains an error and never reports successful save')
  saveFailure = 503; await compactionThinking.uncheck(); await save.click()
  await page.getByRole('alert').filter({ hasText: 'Controlled settings service failure' }).waitFor()
  assert.equal(await page.getByRole('status').filter({ hasText: /saved/i }).count(), 0)
  assert.equal(await tokens.inputValue(), '4500'); assert.equal(await compactionThinking.isChecked(), false)
  checks.push('Service failure preserves unsaved controls and never reports saved')
  saveFailure = 0; failStatus = true; await save.click()
  await page.getByRole('status').filter({ hasText: 'Settings saved. Live provider status could not be refreshed' }).waitFor()
  assert.equal(settings.reservedCompletionTokens, 4500); assert.equal(settings.compactionEnableThinking, false)
  assert.equal(await page.getByRole('alert').count(), 0)
  failStatus = false
  checks.push('Successful persistence followed by status failure remains saved with accurate refresh notice')
  const ledger = page.getByRole('group', { name: 'Task Ledger' }), keeps = ledger.getByRole('checkbox', { name: 'Task Ledger', exact: true })
  const times = ledger.getByLabel('Let the agent go on by itself, times in a row', { exact: true })
  assert.deepEqual([await keeps.isChecked(), await times.inputValue()], [true, '3'])
  const described = await times.getAttribute('aria-describedby').then(id => page.locator(`#${id}`).textContent())
  assert.match(described, /uses tokens without a new message from you\. 0 never does it/)
  const refused = puts.length
  for (const value of ['21', '-1', '1.5', '']) {
    await times.fill(value); await save.click()
    await ledger.locator('#settings-task-ledger-continuations-error').waitFor()
    await page.waitForFunction(() => document.activeElement?.id === 'settings-task-ledger-continuations')
  }
  assert.equal(puts.length, refused, 'an invalid number is not sent')
  await times.fill('0'); await keeps.uncheck(); await save.click()
  await page.getByRole('status').filter({ hasText: 'Saved. New provider calls' }).waitFor()
  assert.deepEqual([puts.at(-1).taskLedgerEnabled, puts.at(-1).taskLedgerMaximumContinuations], [false, 0])
  await reopen()
  assert.deepEqual([await keeps.isChecked(), await times.inputValue()], [false, '0'])
  await keeps.check(); await times.fill('5'); await save.click()
  await page.getByRole('status').filter({ hasText: 'Saved. New provider calls' }).waitFor()
  assert.deepEqual([settings.taskLedgerEnabled, settings.taskLedgerMaximumContinuations], [true, 5])
  checks.push('The task ledger switch and its number load, refuse anything but 0 to 20, save and survive a reload')
  const goals = page.getByRole('group', { name: 'Goals' }).getByLabel('Send the agent on, times for one goal', { exact: true })
  assert.equal(await goals.inputValue(), '50')
  const goalPuts = puts.length
  await goals.fill('0'); await save.click()
  await page.locator('#settings-goal-follow-ups-error').waitFor()
  assert.equal(puts.length, goalPuts)
  await goals.fill('120'); await save.click()
  await page.getByRole('status').filter({ hasText: 'Saved. New provider calls' }).waitFor()
  assert.equal(puts.at(-1).goalMaximumFollowUps, 120)
  await reopen()
  assert.equal(await goals.inputValue(), '120')
  checks.push('The number of follow-ups for a goal loads, refuses 0, saves and survives a reload')
  const savesBefore = puts.length
  await tokens.fill('5000')
  await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
  await page.getByRole('banner').getByRole('button', { name: 'Settings', exact: true }).click()
  await page.getByRole('button', { name: 'Runtime Context and command limits', exact: true }).click()
  await tokens.waitFor()
  assert.equal(await tokens.inputValue(), '5000')
  assert.equal(puts.length, savesBefore)
  await save.click()
  await page.getByRole('status').filter({ hasText: 'Saved. New provider calls' }).waitFor()
  assert.equal(puts.at(-1).reservedCompletionTokens, 5000)
  checks.push('Unsaved runtime edits survive leaving and reopening Settings while their revision is current, and then save')
  const subagents = page.locator('form', { has: page.getByRole('heading', { name: 'Subagents' }) })
  const activeChildren = subagents.getByLabel('Active subagents per agent', { exact: true })
  const saveSubagents = subagents.getByRole('button', { name: 'Save subagent limits', exact: true })
  await activeChildren.waitFor()
  assert.equal(await activeChildren.inputValue(), '4')
  assert.equal(await subagents.getByLabel('Retire after inactivity', { exact: true }).inputValue(), '60')
  await activeChildren.fill('65')
  await subagents.getByRole('alert').filter({ hasText: 'Active subagents per agent must be a whole number 0 (automatic) or from 1 to 64.' }).waitFor()
  assert.equal(await saveSubagents.isDisabled(), true)
  assert.equal(subagentPuts.length, 0)
  await activeChildren.fill('6'); await saveSubagents.click()
  await subagents.getByRole('status').filter({ hasText: 'Saved.' }).waitFor()
  assert.deepEqual(subagentPuts.at(-1), { activeChildrenPerAgent: 6, creationsPerRun: 32, activationMinutes: 60, retirementMinutes: 60, waitTimeoutMinutes: 60,
    maxDepth: 1, activeMembersPerTeam: 8, messagesPerTurn: 200, messagesPerActivation: 20, teamTokenBudget: 0, revision: 3 })
  assert.equal(subagentSettings.revision, 4)
  // The team limits follow the delegation ones, in order; the token budget is 0 (unlimited) or from 50,000 to 50,000,000.
  assert.deepEqual(await subagents.locator('label').allTextContents(), ['Active subagents per agent', 'Subagents created per parent run',
    'Activation time limit', 'Retire after inactivity', 'Longest wait', 'Maximum nesting depth', 'Active subagents per team',
    'Team messages per user turn', 'Messages per subagent run', 'Team token budget per turn'])
  const budget = subagents.getByLabel('Team token budget per turn', { exact: true })
  assert.equal(await budget.inputValue(), '0')
  assert.match(await budget.getAttribute('aria-describedby').then(id => subagents.locator(`#${id}`).textContent()), /0 means unlimited/)
  const budgetError = subagents.getByRole('alert').filter({ hasText: 'Team token budget per turn must be a whole number 0 (unlimited) or from 50,000 to 50,000,000.' })
  for (const value of ['49999', '50000001']) {
    await budget.fill(value)
    await budgetError.waitFor()
    assert.equal(await saveSubagents.isDisabled(), true, value)
  }
  await subagents.getByLabel('Maximum nesting depth', { exact: true }).fill('5')
  await budget.fill('50000')
  await subagents.getByRole('alert').filter({ hasText: 'Maximum nesting depth must be a whole number from 1 to 4.' }).waitFor()
  await subagents.getByLabel('Maximum nesting depth', { exact: true }).fill('3')
  await subagents.getByLabel('Messages per subagent run', { exact: true }).fill('40')
  await saveSubagents.click()
  await subagents.getByRole('status').filter({ hasText: 'Saved.' }).waitFor()
  assert.deepEqual(subagentPuts.at(-1), { activeChildrenPerAgent: 6, creationsPerRun: 32, activationMinutes: 60, retirementMinutes: 60, waitTimeoutMinutes: 60,
    maxDepth: 3, activeMembersPerTeam: 8, messagesPerTurn: 200, messagesPerActivation: 40, teamTokenBudget: 50_000, revision: 4 })
  await budget.fill('0'); await saveSubagents.click()
  await subagents.getByRole('status').filter({ hasText: 'Saved.' }).waitFor()
  assert.equal(subagentPuts.at(-1).teamTokenBudget, 0)
  assert.equal(subagentSettings.revision, 6)
  subagentSettings = { ...subagentSettings, revision: 9 }
  await activeChildren.fill('5'); await saveSubagents.click()
  await subagents.getByRole('alert').filter({ hasText: 'Settings changed since they were loaded' }).waitFor()
  assert.equal(subagentSettings.activeChildrenPerAgent, 6)
  // Another Administrator saved meanwhile: the refusal offers to read the saved limits again, without a page reload.
  subagentSettings = { ...subagentSettings, creationsPerRun: 48 }
  assert.equal(await activeChildren.inputValue(), '5')
  await subagents.getByRole('button', { name: 'Reload saved limits', exact: true }).click()
  await page.waitForFunction(() => document.querySelector('#subagent-creationsPerRun')?.value === '48')
  assert.equal(await activeChildren.inputValue(), '6')
  assert.equal(await subagents.getByRole('alert').count(), 0)
  assert.equal(await subagents.getByRole('button', { name: 'Reload saved limits', exact: true }).count(), 0)
  await activeChildren.fill('5'); await saveSubagents.click()
  await subagents.getByRole('status').filter({ hasText: 'Saved.' }).waitFor()
  assert.deepEqual([subagentSettings.activeChildrenPerAgent, subagentSettings.creationsPerRun, subagentSettings.revision], [5, 48, 10])
  checks.push('Subagent limits load, refuse an out-of-range value before saving, save with their own revision, and report a conflict')
  checks.push('A save refused as stale offers Reload saved limits, which shows the saved values and lets the next save succeed')
  checks.push('Team limits load in order; the token budget accepts 0 or 50,000 to 50,000,000 and refuses the gap and above; nesting depth is bounded')
  const skillSelect = page.getByLabel('Skill use across all agents', { exact: true })
  await skillSelect.waitFor()
  for (let tries = 0; await skillSelect.isDisabled(); tries++) { assert.ok(tries < 500, 'skill mode loads'); await page.waitForTimeout(20) }
  assert.equal(await skillSelect.inputValue(), 'shadow')
  holdSkillPut = true
  await skillSelect.selectOption('active')
  await assertEventually(() => releaseSkillPut !== null)
  const getsBeforeReopen = skillGets
  await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
  await page.getByRole('banner').getByRole('button', { name: 'Settings', exact: true }).click()
  await page.getByRole('button', { name: 'Runtime Context and command limits', exact: true }).click()
  await page.getByText('Saving skill mode…', { exact: true }).waitFor()
  assert.equal(await skillSelect.inputValue(), 'active')
  releaseSkillPut()
  await page.getByText('Skill mode saved.', { exact: true }).waitFor()
  assert.equal(await skillSelect.inputValue(), 'active')
  assert.equal(skillMode, 'active')
  assert.deepEqual(skillPuts, [{ mode: 'active' }])
  assert.equal(skillGets, getsBeforeReopen, 'the reopened form does not read over the pending save')
  // Chat ends its own reads when it is left; the save must go through.
  assert.deepEqual(failedRequests.filter(request => request.includes('/api/skills/')), [])
  checks.push('Reopening Settings neither aborts a pending skill-mode save nor reads over it')
  assert.deepEqual(errors, [])
  const sources = Object.fromEntries(await Promise.all(['web/src/App.tsx', 'web/src/SettingsWorkspace.tsx', 'web/src/SettingsPanel.tsx', 'web/src/settingsActions.ts', 'web/src/appTypes.ts', 'web/src/SkillModeSettings.tsx', 'scripts/test-runtime-settings.mjs'].map(async source => [source, createHash('sha256').update(await fs.readFile(root + '/' + source)).digest('hex')])))
  const report = { environment: { node: process.version, chromium: browser.version(), productionBuild: true, mockedHttp: true }, checks, sources }
  if (process.env.HARNESS_RUNTIME_SETTINGS_REPORT) await fs.writeFile(process.env.HARNESS_RUNTIME_SETTINGS_REPORT, JSON.stringify(report, null, 2) + '\n')
  console.log(JSON.stringify(report, null, 2))
} catch (error) { failures.push(error) }
finally {
  try { await browser?.close() } catch (error) { failures.push(error) }
  try { if (server) await new Promise((resolve, reject) => server.httpServer.close(error => error ? reject(error) : resolve())) } catch (error) { failures.push(error) }
  try { await app.dispose() } catch (error) { failures.push(error) }
}
if (failures.length) throw new AggregateError(failures, 'Runtime Settings browser verification failed')
