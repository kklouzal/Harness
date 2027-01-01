// Active memory in the web UI (docs/design/active-memory.md sections 2 and 10), in Chromium (development React,
// StrictMode): the agent editor's Active memory section and the binding editor's two controls. Isolated loopback
// fixtures only; any other origin is refused and reported. Run: npm --prefix web run test:active-memory.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { randomUUID } from 'node:crypto'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { bindingToolCatalog, companionFixtureBody } from './companion-test-fixture.mjs'
import { fixtureRoutes } from './session-test-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const htmlName = `.active-memory-check-${randomUUID()}.html`
const htmlPath = root + '/web/' + htmlName

const stamp = '2026-11-08T12:00:00Z'
const agentId = '11111111-1111-4111-8111-111111111111'
const providerId = '22222222-2222-4222-8222-222222222222'
const accountId = '33333333-3333-4333-8333-333333333333'
const bindingId = '66666666-6666-4666-8666-666666666666'
const agents = [{ id: agentId, ownerUserId: 'fixture-user', name: 'Alpha agent', systemPrompt: 'Alpha instructions.', stepLimit: null, backgroundAfterSeconds: null, subagentNumber: -1, gender: null }]

const html = `<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="/src/styles.css"></head><body>
<main id="root"></main><script type="module">
import { sessionTransport } from '/src/sessionTransport.ts'
sessionTransport.bind({ sessionContext: 'fixture-context', userId: 'fixture-user' })
import { createElement as h, StrictMode, useMemo, useRef, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { api } from '/src/appApi.ts'
import { AgentsWorkspace } from '/src/AgentsWorkspace.tsx'
import { ChannelSettings } from '/src/ChannelsView.tsx'
const fixture = window.viewFixture
function Agents() {
  const [agents, setAgents] = useState(fixture.agents)
  const [agentMutations, setAgentMutations] = useState(new Set())
  const agentMutationsRef = useRef(new Set())
  const controls = useMemo(() => ({
    selectedAgentIdRef: { current: fixture.agents[0].id }, directory: { held: () => [], remove() {} },
    composerSessionRef: { current: { drafts: {}, queues: {}, conversations: {} } }, agentMutationsRef, setAgents,
    setSelectedConversationId() {}, setComposerDrafts() {}, setQueuedTurnsByConversation() {},
    setEditingQueuedTurn() {}, setEditingTurn() {},
    setComposerConversations() {}, setComposerSkills() {}, resetConversationState() {}, setPendingAttachmentWork() {}, acknowledgeContextControlChange() {},
    tryAcquireAgentMutation(id) {
      if (agentMutationsRef.current.has(id)) return false
      agentMutationsRef.current = new Set([...agentMutationsRef.current, id]); setAgentMutations(agentMutationsRef.current); return true
    },
    releaseAgentMutation(id) {
      agentMutationsRef.current = new Set([...agentMutationsRef.current].filter(value => value !== id)); setAgentMutations(agentMutationsRef.current)
    },
  }), [])
  return h('div', { className: 'app-shell' }, h(AgentsWorkspace, { active: true, controls, agents, loadingAgents: false, agentMutations,
    conversations: [], composerSession: { drafts: {}, queues: {}, conversations: {} }, pendingAttachmentWork: null,
    providers: [], providerPlugins: [] }))
}
function Channels() {
  return h(ChannelSettings, { active: true, bindingsActive: true, agents: fixture.agents, providers: fixture.providers, providerPlugins: fixture.providerPlugins,
    request: api, onSelectAccount(proceed) { proceed() }, onOpenConversation() {} }, (view) => h('div', null,
      h('aside', { 'aria-label': 'Channel bindings' }, view.rail), h('div', null, view.actions), h('section', { 'aria-label': 'Channel detail' }, view.detail)))
}
createRoot(document.getElementById('root')).render(h(StrictMode, null, fixture.view === 'agents' ? h(Agents) : h(Channels)))
window.ready = true
</script></body></html>`

const thresholds = (strictScore) => ({ strict: { minScore: strictScore, minMargin: 0.3, semanticBypass: 0.8 },
  summarize: { minScore: 0.6, minMargin: 0.15, semanticBypass: 0.75 } })

/** The server's active memory model for one agent: settings, a threshold history and its view. */
function activeMemoryServer() {
  const state = { enabled: false, summarize: true, pastConversations: false, failNext: null, previews: [], calibrationRequestedAt: null, calibrateRequests: 0, extraCalibrations: [],
    history: [
      { version: 2, source: 'calibration', pinned: false, thresholds: thresholds(0.9), createdAt: '2026-11-08T03:00:00Z' },
      { version: 1, source: 'override', pinned: true, thresholds: thresholds(0.85), createdAt: '2026-11-01T03:00:00Z' },
    ] }
  const view = () => {
    const current = state.history[0]
    return { enabled: state.enabled, summarize: state.summarize, pastConversations: state.pastConversations,
      bindingsEnabled: 2, nextCalibrationAt: '2099-11-15T03:00:00Z', calibrationRequestedAt: state.calibrationRequestedAt,
      profile: { key: 'embedding:embeddinggemma2#0a1b2c3d4e5f|reranker:qwen3-reranker', calibrated: true, source: current.source,
        version: current.version, pinned: current.pinned, thresholds: current.thresholds, history: state.history },
      usage: { since: '2026-11-01T12:00:00Z', evaluated: 40, injected: 10, outcomes: { injected: 10, gated: 25, no_candidates: 5 } },
      calibrations: [...state.extraCalibrations,
        { id: 'c2', status: 'applied', startedAt: '2026-11-08T03:00:00Z', completedAt: '2026-11-08T03:12:00Z',
          report: { sampleSize: 100, judged: 98, positives: 31, estimatedPrecision: { strict: 0.93, summarize: 0.81 },
            firedRate: { strict: 0.12, summarize: 0.3 }, changes: [{ mode: 'strict', field: 'minScore', from: 0.85, to: 0.9 }] } },
        // The weekly job's insufficient report: its reason code reads as a sentence.
        { id: 'c1', status: 'insufficient', startedAt: '2026-11-01T03:00:00Z', completedAt: '2026-11-01T03:01:00Z',
          report: { sampleSize: 12, judged: 60, positives: 3, reason: 'too_few_samples', minimumMessages: 40, minimumPositives: 8 } },
        // A report without any of the expected fields still renders.
        { id: 'c0', status: 'failed', startedAt: '2026-10-25T03:00:00Z', completedAt: null, report: {} },
      ] }
  }
  const append = (source, pinned, value) => state.history.unshift({ version: state.history[0].version + 1, source, pinned, thresholds: value, createdAt: stamp })
  const handle = (method, tail, body) => {
    if (state.failNext) { const failure = state.failNext; state.failNext = null; return failure }
    if (tail === '' && method === 'GET') return { json: view() }
    if (tail === '' && method === 'PUT') {
      assert.deepEqual(Object.keys(body).sort(), ['enabled', 'pastConversations', 'summarize'])
      for (const value of Object.values(body)) assert.equal(typeof value, 'boolean')
      Object.assign(state, body)
      return { json: view() }
    }
    if (tail === '/calibrate' && method === 'POST') {
      assert.equal(body, null)
      state.calibrateRequests++
      state.calibrationRequestedAt = stamp
      return { status: 202, json: view() }
    }
    if (tail === '/calibrate' && method === 'DELETE') {
      state.calibrateWithdrawals = (state.calibrateWithdrawals ?? 0) + 1
      state.calibrationRequestedAt = null
      return { json: view() }
    }
    if (tail === '/preview' && method === 'POST') {
      assert.deepEqual(Object.keys(body), ['message'])
      state.previews.push(body.message)
      return { json: body.message.includes('Neo')
        ? { outcome: 'injected', note: 'Pets › Neo: Neo the beagle was born on 2019-04-02.', mode: state.summarize ? 'summarize' : 'strict', reranked: true,
          reason: 'passed', stage: null, topScore: 0.97, background: 0.1, margin: 0.87, thresholds: thresholds(0.9).strict, milliseconds: 212,
          candidates: [{ source: 'Pets › Neo', wiki: true, score: 0.97, sharesWord: true, passed: true },
            { source: 'Conversation "Vet visit" on 2026-10-02', wiki: false, score: 0.31, sharesWord: false, passed: false }] }
        : { outcome: 'gated', note: null, mode: 'strict', reranked: true, reason: 'score', stage: null, topScore: 0.42, background: 0.3, margin: 0.12,
          thresholds: thresholds(0.9).strict, milliseconds: 190, candidates: [{ source: 'Pets › Neo', wiki: true, score: 0.42, sharesWord: false, passed: false }] } }
    }
    if (tail === '/revert' && method === 'POST') {
      const target = state.history.find((entry) => entry.version === body.version)
      if (!target) return { status: 404, json: { error: 'That threshold version does not exist for the current profile.' } }
      append('revert', target.pinned, target.thresholds)
      return { json: view() }
    }
    if (tail === '/override' && method === 'PUT') { append('override', true, body.thresholds); return { json: view() } }
    if (tail === '/override' && method === 'DELETE') {
      append('reset', false, state.history.find((entry) => entry.source === 'calibration').thresholds)
      return { json: view() }
    }
    return null
  }
  return { state, handle }
}

const channelPlugin = { type: 'fixture-chat', displayName: 'Fixture Chat', capabilityNames: ['authentication', 'inboundText', 'inboundGroupMessages'],
  configurationFields: [],
  bindingPresentation: { helpText: 'Fixture routing.', displayName: { label: 'Display name', helpText: 'Name.', placeholder: null, required: true },
    allowedUsers: { label: 'Allowed users', helpText: 'Users.', placeholder: null, required: true }, direct: null,
    group: { label: 'Channel', helpText: 'Fixture channel.', conversationId: { label: 'Channel ID', helpText: 'ID.', placeholder: null, required: true },
      scopeId: { label: 'Server ID', helpText: 'Server.', placeholder: null, required: true }, threadId: null, subconversations: null },
    discoverTopology: false } }
const provider = { id: providerId, name: 'Fixture provider', type: 'fixture', baseUrl: null, model: 'fixture-model', requestTimeoutSeconds: 60,
  enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: {}, useFor: null, isDefaultChat: true, isDefaultCompaction: false,
  isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false, isDefaultTextToSpeech: false,
  isDefaultImageGeneration: false, isDefaultSkillLearning: false }
const providerPlugin = { type: 'fixture', displayName: 'Fixture', capabilities: 0, capabilityNames: ['chat'], supportedPurposes: ['chat'], configurationFields: [] }
const catalog = { providerId, providerType: 'fixture', availability: 'available', error: null, models: [{ id: 'fixture-model', name: null,
  displayName: 'Fixture model', description: null, contextMaximum: 8192, supportedReasoningEfforts: null, defaultReasoningEffort: null,
  inputModalities: null, isDefault: true }] }
const account = { id: accountId, name: 'Primary', type: 'fixture-chat', configuration: {}, authenticationState: 'authenticated',
  authenticationDisplayName: null, voiceFollowTargetUserId: null, enabled: true, revision: 3, createdAt: stamp, updatedAt: stamp, bindingCount: 1 }
// The fixture tools plus memory_search, which active memory needs.
const toolCatalog = { tools: [...bindingToolCatalog.tools, { name: 'memory_search', group: 'Memory', label: 'Search memory' }] }
const groupBinding = { id: bindingId, accountId, accountName: 'Primary', channelType: 'fixture-chat', agentId, agentName: 'Alpha agent',
  conversationId: 'conversation-1', providerId, providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null,
  displayName: 'Team room', conversationKind: 'group', nativeScopeId: 'server-1', nativeConversationId: 'text-1', nativeThreadId: null,
  routingMode: 'single', channelMode: 'text', requireAgentName: false, multiUser: false, voiceCoalescing: false, voiceStopPhrases: [], nodeRestricted: true,
  projectId: null, projectName: null, attachDiff: false, showThinking: true, showTokenUsage: true, enabled: true, nativeAvailable: true,
  nativeAvailabilityReason: null, nativeObservedAt: null, revision: 1, createdAt: stamp, updatedAt: stamp,
  allowedUsers: [{ id: 'allowed-0', nativeUserId: 'member', displayName: null, enabled: true, createdAt: stamp, updatedAt: stamp }],
  disabledTools: [], activeMemory: false, activeMemorySummarize: 'agent', allowMemoryLookups: false, sidechatEnabled: false }

let server, browser, ownsHtml = false
const results = []

async function scenario(name, view, routes, body) {
  const page = await browser.newPage({ viewport: { width: 1400, height: 1000 } })
  page.setDefaultTimeout(10_000)
  const problems = [], requests = []
  page.on('pageerror', (error) => problems.push('page error: ' + error.message))
  page.on('console', (message) => {
    if (message.type() === 'error' && !/Failed to load resource/.test(message.text())) problems.push('console error: ' + message.text())
  })
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  await page.route(fixtureRoutes(origin), async (route) => {
    const request = route.request(), url = new URL(request.url())
    if (url.origin !== origin) { problems.push('external request: ' + url.origin); return route.abort() }
    const entry = { method: request.method(), path: url.pathname, body: request.postData() ? request.postDataJSON() : null }
    requests.push(entry)
    let response
    try { response = routes(entry) } catch (error) { problems.push(`fixture rejected ${entry.method} ${entry.path}: ${error.message}`); response = { status: 400, json: { error: 'Fixture rejected the request.' } } }
    if (response) return route.fulfill(response).catch(() => {})
    const shared = companionFixtureBody(entry.path, entry.method)
    if (shared) return route.fulfill({ json: shared }).catch(() => {})
    problems.push('unexpected API request: ' + entry.method + ' ' + entry.path)
    return route.fulfill({ status: 404, json: { error: 'Unexpected fixture route' } }).catch(() => {})
  })
  await page.addInitScript((value) => { window.viewFixture = value }, { view, agents, providers: [provider], providerPlugins: [providerPlugin] })
  await page.goto(origin + '/' + htmlName)
  await page.waitForFunction(() => window.ready)
  const check = async (label, fn) => {
    try { await fn(); results.push({ check: `${name}: ${label}`, passed: true }) }
    catch (error) { results.push({ check: `${name}: ${label}`, passed: false, error: error.message.split('\n').slice(0, 8).join(' | ') }) }
  }
  try { await body({ page, requests, check }) }
  finally {
    await check('no page errors, React errors, or unexpected requests', () => assert.deepEqual(problems, []))
    await page.close()
  }
}

try {
  await fs.writeFile(htmlPath, html, { flag: 'wx' }); ownsHtml = true
  server = await createServer({ root: root + '/web', server: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  await server.listen()
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })

  const memory = activeMemoryServer()
  const agentWrites = []
  await scenario('Agent editor', 'agents', (request) => {
    const match = /^\/api\/agents\/([^/]+)\/active-memory(\/revert|\/override|\/preview|\/calibrate)?$/.exec(request.path)
    if (match) { assert.equal(match[1], agentId); return memory.handle(request.method, match[2] ?? '', request.body) }
    if (request.path === `/api/agents/${agentId}` && request.method === 'PUT') { agentWrites.push(request.body); return { json: { ...agents[0], ...request.body } } }
    return null
  }, async ({ page, requests, check }) => {
    const section = page.locator('section.agent-active-memory')
    const box = (name) => section.getByRole('checkbox', { name, exact: true })
    const memoryWrites = () => requests.filter((request) => request.method !== 'GET' && request.path.includes('/active-memory'))
    const settingWrites = () => memoryWrites().filter((request) => !request.path.endsWith('/preview') && !request.path.endsWith('/calibrate'))
    const settled = () => page.waitForFunction(() => !document.querySelector('section.agent-active-memory input:disabled'))
    await check('the section loads the agent settings with their defaults and the help text', async () => {
      await section.getByRole('heading', { name: 'Active memory', exact: true }).waitFor()
      await box('Active memory').waitFor()
      assert.deepEqual([await box('Active memory').isChecked(), await box('Summarize with model').isChecked(), await box('Include past conversations').isChecked()],
        [false, true, false])
      const text = await section.innerText()
      assert.match(text, /one short hidden note/)
      assert.match(text, /Show Injections/)
      assert.match(text, /Wiki/)
      assert.match(text, /past conversations only when included/)
      // A multi-user binding can have it when it allows memory lookups (docs/memory.md): the text must not say "never".
      assert.match(text, /In a multi-user channel, only when its binding allows memory lookups/)
      assert.doesNotMatch(text, /Never in multi-user channels/)
      assert.equal(requests.filter((request) => request.path === `/api/agents/${agentId}/active-memory` && request.method === 'GET').length >= 1, true)
    })
    await check('the report shows usage, outcomes, thresholds, calibrations and the version history', async () => {
      const text = await section.innerText()
      assert.match(text, /40 messages evaluated · 10 notes added · fired 25%/)
      assert.deepEqual(await section.getByRole('list', { name: 'Outcomes' }).getByRole('listitem').allInnerTexts(),
        ['Below threshold\n25', 'Note added\n10', 'Nothing retrieved\n5'])
      assert.match(text, /Weekly calibration · version 2/)
      const current = section.locator('table.active-memory-thresholds')
      assert.deepEqual(await current.locator('tbody tr').allInnerTexts(), ['Without summary\t0.90\t0.30\t0.80', 'With summary\t0.60\t0.15\t0.75'])
      const calibrations = await section.getByRole('list', { name: 'Calibrations' }).getByRole('listitem').allInnerTexts()
      assert.equal(calibrations.length, 3)
      assert.match(calibrations[0], /^Applied/)
      assert.match(calibrations[0], /100 messages sampled · 98 judged · 31 relevant/)
      assert.match(calibrations[0], /Estimated precision: without summary 93% · with summary 81%/)
      assert.match(calibrations[0], /Would fire: without summary 12% · with summary 30%/)
      // The change reads in the page's own words, not as the report's field names.
      assert.match(calibrations[0], /Changes: Without summary: minimum score 0\.85 → 0\.90/)
      assert.doesNotMatch(calibrations[0], /minScore/)
      assert.match(text, /Next calibration: .+, when the compaction model is idle\./)
      assert.match(text, /Also on in 2 channel bindings of this agent\./)
      assert.match(calibrations[1], /^Too few samples/)
      assert.match(calibrations[1], /12 messages sampled · 60 judged · 3 relevant/)
      assert.match(calibrations[1], /Too few recent messages or relevant matches to refit the thresholds\./)
      assert.doesNotMatch(calibrations[1], /too_few_samples/)
      assert.match(calibrations[2], /^Failed/)
      const history = section.locator('table.active-memory-history tbody tr')
      assert.equal(await history.count(), 2)
      assert.match(await history.nth(0).innerText(), /Current/)
      assert.equal(await section.getByRole('button', { name: 'Revert to version 2' }).count(), 0)
      assert.equal(await section.getByRole('button', { name: 'Revert to version 1' }).isEnabled(), true)
      assert.equal(await section.getByRole('button', { name: 'Remove override', exact: true }).isDisabled(), true)
    })
    await check('Try a message shows the note and its matches, or why nothing would be added, and saves nothing', async () => {
      const tryGroup = section.getByRole('group', { name: 'Try a message' })
      const input = tryGroup.getByRole('textbox', { name: 'Message to try' })
      assert.equal(await tryGroup.getByRole('button', { name: 'Try', exact: true }).isDisabled(), true)
      await input.fill('When was Neo born?')
      // Enter tries the message; it never submits the agent form around the section.
      await input.press('Enter')
      await tryGroup.getByText('A note would be added.', { exact: true }).waitFor()
      await tryGroup.getByText('Pets › Neo: Neo the beagle was born on 2019-04-02.', { exact: true }).waitFor()
      assert.deepEqual(await tryGroup.locator('table tbody tr').allInnerTexts(),
        ['Pets › Neo\t0.97\tYes\tYes', 'Conversation "Vet visit" on 2026-10-02\t0.31\tNo\tNo'])
      assert.match(await tryGroup.innerText(), /With summary · thresholds 0\.90 \/ 0\.30 \/ 0\.80 · other matches at 0\.10 · 212 ms/)
      await input.fill('How do I configure the ingress?')
      await tryGroup.getByRole('button', { name: 'Try', exact: true }).click()
      await tryGroup.getByText('No note: the best match scores 0.42, below the minimum score of 0.90.', { exact: true }).waitFor()
      assert.equal(await tryGroup.locator('pre').count(), 0)
      assert.deepEqual(memory.state.previews, ['When was Neo born?', 'How do I configure the ingress?'])
      assert.deepEqual(memoryWrites().map((request) => request.path.split('/').at(-1)), ['preview', 'preview'])
      assert.deepEqual(agentWrites, [])
    })
    await check('Calibrate now requests one run, says it is on its way, and shows the result where the weekly one is', async () => {
      const calibrate = section.getByRole('button', { name: 'Calibrate now', exact: true })
      assert.equal(await calibrate.isEnabled(), true)
      await calibrate.click()
      await section.getByRole('status').filter({ hasText: 'Calibration requested. It starts as soon as the compaction model is idle' }).waitFor()
      assert.equal(await calibrate.isDisabled(), true)
      assert.equal(memory.state.calibrateRequests, 1)
      // A waiting request can be withdrawn; Calibrate now is offered again, and asking again is one new request.
      const withdraw = section.getByRole('button', { name: 'Withdraw request', exact: true })
      // Calibrate now disabled itself: focus is on the control that takes the request back, and returns after it.
      await page.waitForFunction(() => document.activeElement?.textContent === 'Withdraw request')
      await withdraw.click()
      await withdraw.waitFor({ state: 'detached' })
      await page.waitForFunction(() => document.activeElement?.textContent === 'Calibrate now')
      assert.equal(memory.state.calibrateWithdrawals, 1)
      assert.equal(await section.getByRole('status').filter({ hasText: 'Calibration requested. It starts' }).count(), 0)
      assert.equal(await calibrate.isEnabled(), true)
      await calibrate.click()
      await section.getByRole('status').filter({ hasText: 'Calibration requested. It starts as soon as the compaction model is idle' }).waitFor()
      memory.state.calibrateRequests = 1
      // The worker ran it: the section re-reads itself and the result heads the calibrations, with no second request.
      memory.state.calibrationRequestedAt = null
      memory.state.extraCalibrations = [{ id: 'c3', status: 'failed', startedAt: stamp, completedAt: stamp, report: { reason: 'unavailable' } }]
      await section.getByText(/No usable compaction or embedding provider, so nothing could be judged/).waitFor({ timeout: 25_000 })
      const calibrations = await section.getByRole('list', { name: 'Calibrations' }).getByRole('listitem').allInnerTexts()
      assert.match(calibrations[0], /^Failed/)
      assert.equal(await calibrate.isEnabled(), true)
      assert.equal(memory.state.calibrateRequests, 1)
      assert.deepEqual(agentWrites, [])
      memory.state.extraCalibrations = []
    })
    await check('each toggle saves all three settings through the active memory PUT, not the agent PUT', async () => {
      const score = section.getByRole('spinbutton', { name: 'Without summary: minimum score', exact: true })
      await score.fill('0.92')
      await box('Active memory').check()
      await settled()
      assert.equal(await score.inputValue(), '0.92', 'an unrelated toggle preserves an override draft')
      await section.getByRole('button', { name: 'Reset to saved thresholds' }).click()
      assert.equal(await score.inputValue(), '0.9')
      assert.deepEqual(memoryWrites().at(-1), { method: 'PUT', path: `/api/agents/${agentId}/active-memory`, body: { enabled: true, summarize: true, pastConversations: false } })
      await box('Include past conversations').check()
      await settled()
      assert.deepEqual(memoryWrites().at(-1).body, { enabled: true, summarize: true, pastConversations: true })
      await box('Summarize with model').uncheck()
      await settled()
      assert.deepEqual(memoryWrites().at(-1).body, { enabled: true, summarize: false, pastConversations: true })
      assert.deepEqual([await box('Active memory').isChecked(), await box('Summarize with model').isChecked(), await box('Include past conversations').isChecked()],
        [true, false, true])
      assert.equal(settingWrites().length, 3)
      assert.deepEqual(agentWrites, [])
      // The agent form's own state is untouched.
      assert.equal(await page.getByText('Up to date', { exact: true }).count(), 1)
    })
    await check('a refused save is shown and the toggle keeps the server value', async () => {
      memory.state.failNext = { status: 409, json: { error: 'Controlled active memory refusal.' } }
      // click, not uncheck: the refusal may already have put the value back when Playwright would re-read it.
      await box('Active memory').click()
      await section.getByRole('alert').filter({ hasText: 'Controlled active memory refusal.' }).waitFor()
      await settled()
      assert.equal(await box('Active memory').isChecked(), true)
      assert.equal(memoryWrites().at(-1).body.enabled, false)
    })
    await check('Revert posts the version and the history shows the new current version', async () => {
      await section.getByRole('button', { name: 'Revert to version 1' }).click()
      await section.getByText('Reverted · version 3').waitFor()
      assert.deepEqual(memoryWrites().at(-1), { method: 'POST', path: `/api/agents/${agentId}/active-memory/revert`, body: { version: 1 } })
      assert.equal(await section.locator('table.active-memory-history tbody tr').count(), 3)
      assert.equal(await section.locator('.active-memory-profile .status-chip').innerText(), 'Pinned')
      assert.equal(await section.getByRole('button', { name: 'Remove override', exact: true }).isEnabled(), true)
    })
    await check('Remove override deletes it and returns to the calibrated thresholds', async () => {
      await section.getByRole('button', { name: 'Remove override', exact: true }).click()
      await section.getByText('Override removed · version 4').waitFor()
      assert.deepEqual(memoryWrites().at(-1), { method: 'DELETE', path: `/api/agents/${agentId}/active-memory/override`, body: null })
      assert.equal(await section.getByRole('button', { name: 'Remove override', exact: true }).isDisabled(), true)
    })
    await check('the override editor validates six numbers and saves them, Enter included, without saving the agent', async () => {
      const field = (name) => section.getByRole('spinbutton', { name, exact: true })
      assert.equal(await field('Without summary: minimum score').inputValue(), '0.9')
      assert.equal(await section.getByRole('spinbutton').count(), 6)
      await field('Without summary: minimum margin').fill('3')
      await section.getByRole('alert').filter({ hasText: 'minimum margin from 0 to 2' }).waitFor()
      assert.equal(await section.getByRole('button', { name: 'Save override', exact: true }).isDisabled(), true)
      await field('Without summary: minimum margin').fill('0.25')
      await field('With summary: semantic bypass').fill('0.7')
      // An unsaved agent edit must not be submitted by Enter in an override field.
      await page.locator('#edit-agent-name').fill('Renamed alpha')
      await field('Without summary: minimum score').fill('0.95')
      await field('Without summary: minimum score').press('Enter')
      await section.getByText('Manual override · version 5').waitFor()
      assert.deepEqual(memoryWrites().at(-1), { method: 'PUT', path: `/api/agents/${agentId}/active-memory/override`,
        body: { thresholds: { strict: { minScore: 0.95, minMargin: 0.25, semanticBypass: 0.8 }, summarize: { minScore: 0.6, minMargin: 0.15, semanticBypass: 0.7 } } } })
      assert.deepEqual(agentWrites, [])
      assert.equal(await page.getByText('Unsaved changes', { exact: true }).count(), 1)
      assert.deepEqual(await section.locator('table.active-memory-thresholds tbody tr').allInnerTexts(), ['Without summary\t0.95\t0.25\t0.80', 'With summary\t0.60\t0.15\t0.70'])
    })
  })

  const bindings = [structuredClone(groupBinding)]
  const bindingSaves = []
  await scenario('Binding editor', 'channels', (request) => {
    if (request.path === '/api/channel-plugins') return { json: [channelPlugin] }
    if (request.path === '/api/projects' && request.method === 'GET') return { json: [] }
    if (request.path === '/api/channel-accounts') return { json: [account] }
    if (request.path === '/api/channel-bindings/tools') return { json: toolCatalog }
    if (request.path === '/api/channel-bindings' && request.method === 'GET') return { json: bindings }
    // Opening the binding reads its channel name; this fixture's adapter has no directory.
    if (request.path === `/api/channel-bindings/${bindingId}/channel-name`) return { json: { name: null, observedAt: null, state: 'none' } }
    if (request.path === `/api/providers/${providerId}/models`) return { json: catalog }
    if (request.path.endsWith('/runtime')) return { json: { accountId, status: 'ready', botId: null, botDisplayName: 'Fixture bot', lastError: null,
      connectedAt: null, updatedAt: null, pendingInbound: 0, failedInbound: 0, queuedOutbound: 0, failedOutbound: 0,
      indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 } }
    if (request.path.endsWith('/authentication')) return { json: { accountId, authenticated: true, state: 'authenticated', displayName: null, enabled: true, revision: 3 } }
    if (request.path === `/api/channel-bindings/${bindingId}` && request.method === 'PUT') {
      const body = request.body
      bindingSaves.push(body)
      // As the server: active memory is refused on a multi-user binding that does not allow memory lookups, or without memory_search.
      if (body.activeMemory === true && (body.multiUser === true && body.allowMemoryLookups !== true || (body.disabledTools ?? []).includes('memory_search')))
        return { status: 400, json: { error: 'Active memory is unavailable on this binding.' } }
      const saved = { ...bindings[0], ...body, id: bindingId, selectedModel: body.model, revision: body.expectedRevision + 1,
        allowedUsers: body.allowedUsers.map((user, index) => ({ ...user, id: `allowed-${index}`, createdAt: stamp, updatedAt: stamp })) }
      delete saved.model; delete saved.expectedRevision
      bindings[0] = saved
      return { json: saved }
    }
    return null
  }, async ({ page, check }) => {
    const enabled = page.getByRole('combobox', { name: 'Active memory', exact: true })
    const summarize = page.getByRole('combobox', { name: 'Summarize with model', exact: true })
    const field = page.locator('.channel-binding-active-memory')
    const multiUser = page.getByRole('checkbox', { name: 'Multi-user channel', exact: true })
    const lookups = page.getByRole('checkbox', { name: 'Allow memory lookups', exact: true })
    const memorySearch = page.locator('.channel-binding-tools').getByRole('checkbox', { name: /Search memory/ })
    const edit = async () => {
      await page.getByRole('complementary', { name: 'Channel bindings', exact: true }).getByRole('button', { name: /^Team room/ }).click()
      await page.getByRole('button', { name: 'Edit Team room', exact: true }).click()
      await memorySearch.waitFor()
    }
    const save = async () => {
      const count = bindingSaves.length
      await page.getByRole('button', { name: 'Save binding', exact: true }).click()
      await page.locator('#channel-binding-panel').waitFor({ state: 'hidden' })
      assert.equal(bindingSaves.length, count + 1)
      return bindingSaves.at(-1)
    }
    const state = async () => [await enabled.isEnabled(), await enabled.inputValue(), await summarize.isEnabled(), await summarize.inputValue()]
    await check('a normal group binding offers both controls, Off and the agent’s setting by default, and saves them', async () => {
      await page.getByRole('complementary', { name: 'Channel bindings', exact: true }).getByRole('button', { name: /^Team room/ }).click()
      await page.locator('.channel-binding dd', { hasText: /^off$/ }).first().waitFor()
      await edit()
      assert.deepEqual(await state(), [true, 'off', true, 'agent'])
      assert.deepEqual(await enabled.locator('option').allTextContents(), ['Off', 'On'])
      assert.deepEqual(await summarize.locator('option').allTextContents(), ['Use agent’s setting', 'On', 'Off'])
      await enabled.selectOption('on')
      await summarize.selectOption('on')
      const body = await save()
      assert.deepEqual([body.activeMemory, body.activeMemorySummarize, body.multiUser], [true, 'on', false])
      await page.locator('.channel-binding dd', { hasText: 'on · summarize on' }).waitFor()
    })
    await check('turning multi-user on greys both controls as Off with the reason, and saves active memory off', async () => {
      await edit()
      assert.deepEqual(await state(), [true, 'on', true, 'on'])
      await multiUser.check()
      assert.deepEqual(await state(), [false, 'off', false, 'off'])
      assert.match(await field.innerText(), /Unavailable in a multi-user channel/)
      const body = await save()
      assert.deepEqual([body.multiUser, body.activeMemory], [true, false])
      await page.locator('.channel-binding dd', { hasText: 'off · unavailable on this binding' }).waitFor()
    })
    await check('allowing memory lookups makes active memory available on the multi-user binding; disallowing clears it', async () => {
      await edit()
      assert.deepEqual(await state(), [false, 'off', false, 'off'])
      await lookups.check()
      assert.deepEqual(await state(), [true, 'off', true, 'on'])
      await enabled.selectOption('on')
      let body = await save()
      assert.deepEqual([body.multiUser, body.allowMemoryLookups, body.activeMemory], [true, true, true])
      await page.locator('.channel-binding dd', { hasText: 'on · summarize on' }).waitFor()
      await edit()
      assert.deepEqual(await state(), [true, 'on', true, 'on'])
      await lookups.uncheck()
      assert.deepEqual(await state(), [false, 'off', false, 'off'])
      await lookups.check()
      assert.equal(await enabled.inputValue(), 'off')
      await lookups.uncheck()
      body = await save()
      assert.deepEqual([body.multiUser, body.allowMemoryLookups, body.activeMemory], [true, false, false])
      await page.locator('.channel-binding dd', { hasText: 'off · unavailable on this binding' }).waitFor()
    })
    await check('turning multi-user off again leaves active memory cleared to Off, and the controls usable', async () => {
      await edit()
      assert.deepEqual(await state(), [false, 'off', false, 'off'])
      await multiUser.uncheck()
      assert.equal(await enabled.isEnabled(), true)
      assert.equal(await enabled.inputValue(), 'off')
      assert.equal(await field.getByText(/Unavailable/).count(), 0)
    })
    await check('switching memory_search off greys both controls as Off with the reason, and saves active memory off', async () => {
      await enabled.selectOption('on')
      await memorySearch.uncheck()
      assert.deepEqual(await state(), [false, 'off', false, 'off'])
      assert.match(await field.innerText(), /memory_search tool is switched off/)
      const body = await save()
      assert.deepEqual([body.multiUser, body.activeMemory], [false, false])
      assert.deepEqual(body.disabledTools, ['memory_search'])
    })
    await check('switching memory_search back on makes the controls usable again', async () => {
      await edit()
      assert.deepEqual(await state(), [false, 'off', false, 'off'])
      await memorySearch.check()
      assert.equal(await enabled.isEnabled(), true)
      assert.equal(await summarize.isEnabled(), true)
      assert.equal(await enabled.inputValue(), 'off')
    })
  })
} finally {
  await browser?.close()
  await server?.close()
  if (ownsHtml) await fs.unlink(htmlPath)
}
console.log(JSON.stringify({ chromium: browser?.version(), results, passed: results.filter((result) => result.passed).length,
  failed: results.filter((result) => !result.passed).length }, null, 2))
if (results.length === 0 || results.some((result) => !result.passed)) process.exitCode = 1
