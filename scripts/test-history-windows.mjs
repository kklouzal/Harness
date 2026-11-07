// History windows (docs/api.md): the production App and a standalone subagent transcript against isolated HTTP and
// event-stream fixtures that implement the server's window semantics. No production data or providers.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import { createRequire } from 'node:module'
import { randomUUID } from 'node:crypto'
import { fileURLToPath } from 'node:url'
import { installSessionRoutes, installFetchEventStreams } from './session-test-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { build, preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const name = `.history-windows-check-${randomUUID()}.html`
const htmlPath = root + '/web/' + name
const output = await fs.mkdtemp(path.join(os.tmpdir(), 'harness-history-windows-'))
// A child conversation's transcript, mounted alone as ChatWorkspace mounts it for a shown subagent.
const html = `<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="/src/styles.css">
<style>html,body{height:100%}#root{height:900px;display:flex;flex-direction:column}</style></head><body><div id="root"></div>
<script type="module">
import { sessionTransport } from '/src/sessionTransport.ts'
sessionTransport.bind({ sessionContext: 'fixture-context', userId: 'fixture-user' })
import { createElement as h } from 'react'
import { createRoot } from 'react-dom/client'
import { SubagentTranscript } from '/src/SubagentViews.tsx'
const conversationId = new URLSearchParams(location.search).get('child')
createRoot(document.getElementById('root')).render(h(SubagentTranscript, { conversationId, coding: false, back() {}, assistantName: 'Fixture agent',
  details: { title: 'Child', status: null, error: null }, expandReasoningBlocks: false, showInjections: false, active: true }))
window.ready = true
</script></body></html>`

const owner = 'fixture-user', agentId = '11111111-1111-4111-8111-111111111111'
const ITEMS = 200 // HISTORY_WINDOW_ITEMS
const id = (prefix, n) => `${prefix}-0000-4000-8000-${String(n).padStart(12, '0')}`
const at = (n, seconds) => new Date(Date.UTC(2026, 9, 1) + n * 60_000 + seconds * 1000).toISOString()

// One conversation's durable rows: per run a user message, three tool rows of one provider turn and the reply (5 items).
function history(conversationId, prefix, runCount, { failed = [] } = {}) {
  const runs = [], messages = [], tools = []
  for (let n = 1; n <= runCount; n++) {
    const runId = id(prefix + '1', n), status = failed.includes(n) ? 'failed' : 'succeeded'
    runs.push({ id: runId, ownerUserId: owner, conversationId, status, createdAt: at(n, 0), startedAt: at(n, 0), completedAt: at(n, 30),
      error: status === 'failed' ? `Old failure ${n}` : null, goalLedgerError: null, promptTokens: null, completionTokens: null, totalTokens: null,
      cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null, providerId: 'provider-a', providerName: 'Fixture provider',
      providerModel: 'fixture-model', providerReasoningEffort: null })
    messages.push({ id: id(prefix + '2', 2 * n), conversationId, runId, runSequence: 0, role: 'user', content: `Question ${n}`, createdAt: at(n, 1) })
    for (let k = 1; k <= 3; k++) tools.push({ id: id(prefix + '3', 3 * n + k), ownerUserId: owner, agentId, conversationId, runId, sequence: k,
      runSequence: k, providerCallId: `call-${n}-${k}`, providerTurnId: `turn-${n}`, providerToolName: 'exec', providerArgumentsJson: '{"command":"ls"}',
      command: 'ls', status: 'succeeded', stdout: `listing ${n}.${k}`, stderr: '', error: null, exitCode: 0, requestedAt: at(n, 1 + k),
      startedAt: at(n, 1 + k), completedAt: at(n, 1 + k), question: null })
    messages.push({ id: id(prefix + '2', 2 * n + 1), conversationId, runId, runSequence: 4, role: 'assistant', content: `Reply ${n}`, createdAt: at(n, 20) })
  }
  return { conversationId, runs, messages, tools }
}

// The server's history-window semantics over one fixture conversation (FeatureEndpoints.HistoryWindow).
function historyRoute(data, tail, url) {
  const index = new Map(data.runs.map((run, i) => [run.id, i]))
  const from = url.searchParams.get('fromRunId'), before = url.searchParams.get('beforeRunId')
  if ([from, before].some((cursor) => cursor !== null && !index.has(cursor))) return { status: 404, json: { error: 'Not found.' } }
  const low = from === null ? 0 : index.get(from), high = before === null ? data.runs.length : index.get(before)
  const inWindow = (runId) => index.get(runId) >= low && index.get(runId) < high
  if (tail === 'history-window') {
    const limit = Number(url.searchParams.get('limit'))
    assert.ok(limit >= 1 && limit <= 500)
    let items = 0, start = null
    for (let i = high - 1; i >= 0; i--) {
      items += [...data.messages, ...data.tools].filter((row) => row.runId === data.runs[i].id).length
      if (start !== null && items > limit) return { json: { fromRunId: data.runs[start].id } }
      start = i
    }
    return { json: { fromRunId: null } }
  }
  if (tail === 'messages') return { json: data.messages.filter((row) => inWindow(row.runId)) }
  if (tail === 'runs') return { json: data.runs.filter((run) => inWindow(run.id)
    || before === null && (run.status === 'queued' || run.status === 'running')) }
  if (tail === 'tool-executions') return { json: data.tools.filter((row) => inWindow(row.runId))
    .map(({ stdout, stderr, ...row }) => ({ ...row, stdoutBytes: Buffer.byteLength(stdout), stderrBytes: Buffer.byteLength(stderr) })) }
  if (tail === 'reasoning-messages') return { json: [] }
  return null
}

// A bounded live window of the conversation, as the server's liveWindow snapshot (newest 50 messages, 100 runs/tools).
const liveWindow = (data) => ({ conversationId: data.conversationId, agentId, messages: data.messages.slice(-50), runs: data.runs.slice(-100),
  reasoningMessages: [], toolExecutions: data.tools.slice(-100).map(({ stdout, stderr, ...row }) => ({ ...row, stdoutBytes: stdout.length, stderrBytes: 0 })),
  execJobs: [], interactiveSessions: [], compactions: [], goalLedger: null,
  coverage: { messagesComplete: false, reasoningComplete: true, runsComplete: false, toolsComplete: false, compactionsComplete: true, historyComplete: false } })
// The same snapshot of a conversation it lists whole (at most 25 runs of 5 items).
const completeWindow = (data) => {
  assert.ok(data.messages.length <= 50 && data.tools.length <= 100 && data.runs.length <= 100)
  return { ...liveWindow(data), coverage: { messagesComplete: true, reasoningComplete: true, runsComplete: true, toolsComplete: true,
    compactionsComplete: true, historyComplete: true } }
}
// More runs of the same conversation, as it grows while a view holds it.
const grow = (data, prefix, runCount) => Object.assign(data, history(data.conversationId, prefix, runCount))

const settings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600,
  interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000,
  goalLedgerMaxTokens: 16384, goalLedgerMode: 'disabled', goalLedgerEnableThinking: false, compactionEnableThinking: false,
  goalLedgerPromptCaching: true, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 }
const provider = { id: 'provider-a', name: 'Fixture provider', type: 'tensorfold', baseUrl: 'http://fixture/v1', model: 'fixture-model',
  requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: { baseUrl: 'http://fixture/v1' },
  isDefaultChat: true, isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false,
  isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultGoalLedger: false, isDefaultSkillLearning: false }

const failures = [], checks = []
let browser, server, ownsHtml = false
const check = async (label, run) => {
  try { await run(); checks.push(label) } catch (error) { failures.push(new Error(`${label}: ${error.message}`)) }
}

// Fetch-based event streams become fake sources the script drives; pending() counts unsettled fetches.
const fakeStreams = () => {
  const sources = []
  let pending = 0
  const nativeFetch = window.fetch.bind(window)
  window.fetch = (...args) => { pending++; return nativeFetch(...args).finally(() => { pending-- }) }
  window.EventSource = class extends EventTarget {
    static CONNECTING = 0; static OPEN = 1; static CLOSED = 2
    constructor(url) { super(); this.url = url; this.readyState = 1; sources.push(this); queueMicrotask(() => this.onopen?.(new Event('open'))) }
    close() { this.readyState = 2 }
  }
  window.__streams = {
    emit(type, value) {
      let delivered = 0
      for (const source of sources) if (source.readyState === 1 && source.url.includes(`/conversations/${value.conversationId}/`)) {
        source.dispatchEvent(new MessageEvent(type, { data: JSON.stringify(value) })); delivered++
      }
      return delivered
    },
    pending: () => pending,
  }
}

async function openPage(routes) {
  const page = await browser.newPage({ viewport: { width: 1400, height: 1000 } })
  page.setDefaultTimeout(15_000)
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const state = { errors: [], reads: [] }
  page.on('pageerror', (error) => state.errors.push(error.message))
  await page.addInitScript(installFetchEventStreams)
  await page.addInitScript(fakeStreams)
  await page.route('**/*', async (route) => {
    const url = new URL(route.request().url())
    if (url.origin !== origin) { state.errors.push('Unexpected external request'); return route.abort() }
    if (!url.pathname.startsWith('/api/')) return route.continue()
    const response = await routes(url, route)
    if (response === 'held') return
    return route.fulfill(response ?? { json: [] })
  })
  await installSessionRoutes(page)
  const emit = async (type, value) => assert.ok(await page.evaluate(([type, value]) => window.__streams.emit(type, value), [type, value]) > 0)
  const idle = async () => {
    await page.waitForFunction(() => window.__streams.pending() === 0)
    await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => requestAnimationFrame(resolve))))
    await page.waitForFunction(() => window.__streams.pending() === 0)
  }
  return { page, origin, state, emit, idle }
}
// The history reads after `start`: list name and its window cursors.
const historyReads = (state, conversationId, start = 0) => state.reads.slice(start)
  .filter((read) => read.conversationId === conversationId)
  .map((read) => ({ tail: read.tail, from: read.search.get('fromRunId'), before: read.search.get('beforeRunId'), limit: read.search.get('limit') }))
const lists = ['messages', 'reasoning-messages', 'runs', 'tool-executions']

try {
  await fs.writeFile(htmlPath, html, { flag: 'wx' }); ownsHtml = true
  await build({ configFile: false, root: root + '/web', logLevel: 'error',
    build: { outDir: output, emptyOutDir: false, rollupOptions: { input: { main: root + '/web/index.html', subagent: htmlPath } } } })
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })

  // The production App on one conversation; `failWindowStarts` window-start reads fail before the server answers again.
  async function openApp(data, title, { failWindowStarts = 0 } = {}) {
    const conversationId = data.conversationId
    const conversation = { id: conversationId, ownerUserId: owner, agentId, title, providerId: 'provider-a',
      providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, projectId: null, parentConversationId: null }
    const app = await openPage(async (url) => {
      const p = url.pathname, prefix = `/api/conversations/${conversationId}/`
      if (p === '/api/agents') return { json: [{ id: agentId, ownerUserId: owner, name: 'Fixture agent', systemPrompt: '' }] }
      if (p === `/api/agents/${agentId}/conversations`) return { json: [conversation] }
      if (p.startsWith(prefix)) {
        const tail = p.slice(prefix.length)
        if (['history-window', ...lists].includes(tail)) app.state.reads.push({ conversationId, tail, search: url.searchParams })
        if (tail === 'history-window' && failWindowStarts > 0) {
          failWindowStarts--
          return { status: 503, json: { error: 'Fixture history outage.' } }
        }
        const window = historyRoute(data, tail, url)
        if (window) return window
        if (tail === 'execution-scopes') return { json: { selectionRequired: false, scopes: [] } }
        if (tail === 'context-estimate') return { status: 503, json: { error: 'No estimate' } }
        return { json: [] }
      }
      if (p === '/api/providers') return { json: [{ ...provider, scope: 'instance' }] }
      if (p === '/api/admin/providers') return { json: { providers: [provider], unavailableDefaultRoles: [] } }
      if (p === '/api/provider-plugins') return { json: [{ type: 'tensorfold', displayName: 'TensorFold', capabilities: 1, capabilityNames: ['health'],
        supportedPurposes: ['chat'], configurationFields: [] }] }
      if (p === '/api/runtime-settings') return { json: settings }
      if (p === '/api/me') return { json: { id: owner, displayName: 'Fixture user' } }
      if (p === '/api/providers/provider-a/models') return { json: { providerId: 'provider-a', providerType: 'tensorfold', availability: 'available',
        error: null, models: [{ id: 'fixture-model', name: null, displayName: null, description: null, contextMaximum: 8192,
          supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault: true }] } }
      return null
    })
    return app
  }

  // A 60-run conversation (300 items): its newest window is 40 runs, the next older one the rest.
  const conversationId = '22222222-2222-4222-8222-222222222222'
  const data = history(conversationId, 'aaaaaaa', 60, { failed: [3] })
  const app = await openApp(data, 'Long conversation')
  const { page } = app
  const transcript = page.locator('.messages')
  const shown = (text) => transcript.getByText(text, { exact: true })
  await page.goto(app.origin)
  await shown('Reply 60').waitFor()
  await app.idle()
  const floor = data.runs[20].id // run 21

  await check('a long conversation opens on its newest window of at most 200 items', async () => {
    const reads = historyReads(app.state, conversationId)
    assert.deepEqual(reads.filter((read) => read.tail === 'history-window'), [{ tail: 'history-window', from: null, before: null, limit: String(ITEMS) }])
    for (const list of lists) assert.deepEqual(reads.filter((read) => read.tail === list).map(({ from, before }) => [from, before]), [[floor, null]], list)
    assert.equal(await shown('Reply 21').count(), 1)
    assert.equal(await shown('Reply 20').count(), 0)
    assert.equal(await page.getByRole('button', { name: 'Load older history', exact: true }).count(), 1)
  })

  await check('a live window reaching past the held one adds none of its older rows', async () => {
    // The live window lists all 60 runs, among them run 3's failure, which belongs to the older window.
    await app.emit('conversation-state', liveWindow(data))
    await app.idle()
    assert.equal(await transcript.getByText('Old failure 3').count(), 0)
  })

  await check('a repair reads exactly the held window and removes a row deleted inside it', async () => {
    const start = app.state.reads.length
    data.messages = data.messages.filter((row) => row.content !== 'Reply 45')
    await app.emit('conversation-state', liveWindow(data))
    await app.emit('conversation-history-invalidated', { conversationId })
    await shown('Reply 45').waitFor({ state: 'detached' })
    await app.idle()
    const reads = historyReads(app.state, conversationId, start)
    assert.deepEqual(reads.map((read) => read.tail).sort(), [...lists].sort(), 'one read of each list, no new window start')
    assert.ok(reads.every((read) => read.from === floor && read.before === null))
    assert.equal(await shown('Reply 44').count(), 1)
  })

  await check('Load older history reads the next older window beneath the held one', async () => {
    const start = app.state.reads.length
    await page.getByRole('button', { name: 'Load older history', exact: true }).click()
    await shown('Reply 1').waitFor()
    await app.idle()
    const reads = historyReads(app.state, conversationId, start)
    assert.deepEqual(reads.filter((read) => read.tail === 'history-window').map(({ before, limit }) => [before, limit]), [[floor, String(ITEMS)]])
    for (const list of lists) assert.deepEqual(reads.filter((read) => read.tail === list).map(({ from, before }) => [from, before]), [[null, floor]], list)
    await transcript.getByText('Old failure 3').waitFor()
    assert.equal(await page.getByRole('button', { name: 'Load older history', exact: true }).count(), 0, 'the whole history is held')
    assert.equal(await shown('Reply 21').count(), 1)
  })

  await check('once the whole history is held, a repair reads it whole and removes an old deleted row', async () => {
    const start = app.state.reads.length
    data.messages = data.messages.filter((row) => row.content !== 'Reply 2')
    await app.emit('conversation-history-invalidated', { conversationId })
    await shown('Reply 2').waitFor({ state: 'detached' })
    await app.idle()
    const reads = historyReads(app.state, conversationId, start)
    assert.deepEqual(reads.map((read) => read.tail).sort(), [...lists].sort())
    assert.ok(reads.every((read) => read.from === null && read.before === null))
  })
  assert.deepEqual(app.state.errors, [])
  await page.close()

  await check('after a failed first read, a complete live snapshot is the held window: a later repair removes none of its rows', async () => {
    const small = history('33333333-3333-4333-8333-333333333333', 'ddddddd', 25)
    const view = await openApp(small, 'Short conversation', { failWindowStarts: 1 })
    const shownHere = (text) => view.page.locator('.messages').getByText(text, { exact: true })
    await view.page.goto(view.origin)
    await view.page.getByText(/Full conversation history could not be loaded/).waitFor()
    await view.emit('conversation-state', completeWindow(small))
    await shownHere('Reply 1').waitFor()
    // The conversation grows past one window before the next read.
    grow(small, 'ddddddd', 45)
    const start = view.state.reads.length
    await view.emit('conversation-history-invalidated', { conversationId: small.conversationId })
    await shownHere('Reply 45').waitFor()
    await view.idle()
    assert.equal(await shownHere('Reply 1').count(), 1, 'a row the server did not delete stays')
    const reads = historyReads(view.state, small.conversationId, start)
    assert.deepEqual(reads.map((read) => read.tail).sort(), [...lists].sort(), 'the whole held history, no window start')
    assert.ok(reads.every((read) => read.from === null && read.before === null))
    assert.equal(await view.page.getByRole('button', { name: 'Load older history', exact: true }).count(), 0)
    assert.deepEqual(view.state.errors, [])
    await view.page.close()
  })

  // A subagent's transcript holds a window too, and its coalesced repair runs after the read before it has committed.
  async function child(prefix, runs, snapshot = liveWindow) {
    const childId = id(prefix, 0)
    const childData = history(childId, prefix, runs)
    const held = []
    const control = { hold: 0 }
    const view = await openPage(async (url, route) => {
      const p = url.pathname, base = `/api/conversations/${childId}/`
      if (!p.startsWith(base)) return null
      const tail = p.slice(base.length)
      if (['history-window', ...lists].includes(tail)) view.state.reads.push({ conversationId: childId, tail, search: url.searchParams })
      if (tail === 'messages' && control.hold > 0) {
        control.hold--
        held.push({ route, response: historyRoute(childData, tail, url) })
        return 'held'
      }
      return historyRoute(childData, tail, url)
    })
    await view.page.goto(`${view.origin}/${name}?child=${childId}`)
    await view.page.waitForFunction(() => window.ready)
    await view.emit('conversation-state', snapshot(childData))
    return { ...view, childId, childData, held, control, region: view.page.getByRole('region', { name: 'Subagent transcript' }) }
  }

  await check('a long subagent transcript opens on its newest window and reads older ones on request', async () => {
    const view = await child('bbbbbbb', 60)
    const shownIn = (text) => view.region.getByText(text, { exact: true })
    await shownIn('Reply 60').waitFor()
    await view.idle()
    // Its first snapshot sets the window: from run 36, where its newest 50 messages start (its tools reach run 27).
    const floorRun = view.childData.runs[35].id
    const opened = historyReads(view.state, view.childId)
    for (const list of lists) assert.deepEqual(opened.filter((read) => read.tail === list).map(({ from }) => from), [floorRun], list)
    assert.equal(await shownIn('Reply 36').count(), 1)
    assert.equal(await shownIn('Reply 35').count(), 0)
    await view.region.getByRole('button', { name: 'Load older history', exact: true }).click()
    await shownIn('Reply 1').waitFor()
    assert.equal(await view.region.getByRole('button', { name: 'Load older history', exact: true }).count(), 0)
    assert.deepEqual(view.state.errors, [])
    await view.page.close()
  })

  await check('a subagent repair requested during a read removes a row that read still returned', async () => {
    const view = await child('ccccccc', 2)
    const shownIn = (text) => view.region.getByText(text, { exact: true })
    await shownIn('Reply 2').waitFor()
    await view.idle()
    // A read is out when the row is deleted and the server invalidates again: the read returns the row, and the one
    // repair it was promised must remove it.
    view.control.hold = 1
    await view.emit('conversation-history-invalidated', { conversationId: view.childId })
    await view.page.waitForFunction(() => window.__streams.pending() > 0)
    for (let i = 0; i < 100 && view.held.length === 0; i++) await new Promise((resolve) => setTimeout(resolve, 20))
    assert.equal(view.held.length, 1)
    const start = view.state.reads.filter((read) => read.tail === 'messages').length
    view.childData.messages = view.childData.messages.filter((row) => row.content !== 'Reply 2')
    await view.emit('conversation-history-invalidated', { conversationId: view.childId })
    const { route, response } = view.held.pop()
    await route.fulfill(response)
    await shownIn('Reply 2').waitFor({ state: 'detached' })
    await view.idle()
    assert.equal(view.state.reads.filter((read) => read.tail === 'messages').length, start + 1, 'exactly one follow-up read')
    assert.deepEqual(view.state.errors, [])
    await view.page.close()
  })
  await check('a subagent opened on a complete snapshot keeps every row through a repair after it outgrew one window', async () => {
    const view = await child('eeeeeee', 25, completeWindow)
    const shownIn = (text) => view.region.getByText(text, { exact: true })
    await shownIn('Reply 1').waitFor()
    await view.idle()
    assert.deepEqual(historyReads(view.state, view.childId), [], 'a complete snapshot needs no read')
    grow(view.childData, 'eeeeeee', 45)
    await view.emit('conversation-history-invalidated', { conversationId: view.childId })
    await shownIn('Reply 45').waitFor()
    await view.idle()
    assert.equal(await shownIn('Reply 1').count(), 1, 'a row the server did not delete stays')
    assert.ok(historyReads(view.state, view.childId).every((read) => read.tail !== 'history-window' && read.from === null))
    assert.equal(await view.region.getByRole('button', { name: 'Load older history', exact: true }).count(), 0)
    assert.deepEqual(view.state.errors, [])
    await view.page.close()
  })
  // A view that follows the newest rows lets go of older windows once it holds more than two (400 items), so a repair
  // reads about one window however long the conversation grows; the released rows load again as older windows.
  const RELEASE_ITEMS = 2 * ITEMS
  const loadOlderIn = (scope) => scope.getByRole('button', { name: 'Load older history', exact: true })
  await check('a subagent following its growing transcript releases older windows: a repair reads the newest one, and older ones load again', async () => {
    const view = await child('fffffff', 25, completeWindow)
    const shownIn = (text) => view.region.getByText(text, { exact: true })
    await shownIn('Reply 1').waitFor()
    await view.idle()
    // 100 runs of 5 items: more than two windows. The repair reads the whole held history once, then the view
    // holds only the newest window: runs 61 to 100 (200 items).
    grow(view.childData, 'fffffff', 100)
    assert.ok(view.childData.messages.length + view.childData.tools.length > RELEASE_ITEMS)
    await view.emit('conversation-history-invalidated', { conversationId: view.childId })
    await shownIn('Reply 100').waitFor()
    await shownIn('Reply 60').waitFor({ state: 'detached' })
    await view.idle()
    assert.equal(await shownIn('Reply 61').count(), 1)
    const floorRun = view.childData.runs[60].id
    grow(view.childData, 'fffffff', 105)
    const start = view.state.reads.length
    await view.emit('conversation-history-invalidated', { conversationId: view.childId })
    await shownIn('Reply 105').waitFor()
    await view.idle()
    const reads = historyReads(view.state, view.childId, start)
    assert.deepEqual(reads.map((read) => read.tail).sort(), [...lists].sort(), 'one read of each list, no window start')
    assert.ok(reads.every((read) => read.from === floorRun && read.before === null), 'the repair reads from the released window\'s first run')
    assert.equal(await shownIn('Reply 61').count(), 1, 'a row of the held window stays')
    // Every released row is still there, one older window at a time.
    await loadOlderIn(view.region).click()
    await shownIn('Reply 21').waitFor()
    await loadOlderIn(view.region).click()
    await shownIn('Reply 1').waitFor()
    await view.idle()
    for (const n of [1, 30, 60]) assert.equal(await shownIn(`Reply ${n}`).count(), 1, `Reply ${n}`)
    assert.equal(await loadOlderIn(view.region).count(), 0)
    assert.deepEqual(view.state.errors, [])
    await view.page.close()
  })

  await check('a subagent view scrolled away from the newest rows keeps every row, and releases them on return to the bottom', async () => {
    const view = await child('ggggggg', 25, completeWindow)
    const shownIn = (text) => view.region.getByText(text, { exact: true })
    await shownIn('Reply 1').waitFor()
    await view.idle()
    const scroller = view.region
    await scroller.evaluate((element) => { element.scrollTop = 0 })
    await view.idle()
    grow(view.childData, 'ggggggg', 100)
    const start = view.state.reads.length
    await view.emit('conversation-history-invalidated', { conversationId: view.childId })
    await shownIn('Reply 100').waitFor({ state: 'attached' })
    await view.idle()
    assert.equal(await shownIn('Reply 1').count(), 1, 'a reader looking at older rows keeps them')
    assert.ok(historyReads(view.state, view.childId, start).every((read) => read.from === null))
    await scroller.evaluate((element) => { element.scrollTop = element.scrollHeight })
    await shownIn('Reply 60').waitFor({ state: 'detached' })
    await view.idle()
    assert.equal(await shownIn('Reply 61').count(), 1)
    assert.equal(await loadOlderIn(view.region).count(), 1)
    assert.deepEqual(view.state.errors, [])
    await view.page.close()
  })

  await check('the App following a growing conversation releases older windows: a repair reads the newest one', async () => {
    const growing = history('44444444-4444-4444-8444-444444444444', 'hhhhhhh', 60)
    const view = await openApp(growing, 'Growing conversation')
    const shownHere = (text) => view.page.locator('.messages').getByText(text, { exact: true })
    await view.page.goto(view.origin)
    await shownHere('Reply 60').waitFor()
    await view.idle()
    // The newest window starts at run 21; at 120 runs the held runs 21 to 120 are 500 items.
    grow(growing, 'hhhhhhh', 120)
    await view.emit('conversation-state', liveWindow(growing))
    await view.emit('conversation-history-invalidated', { conversationId: growing.conversationId })
    await shownHere('Reply 120').waitFor()
    await shownHere('Reply 80').waitFor({ state: 'detached' })
    await view.idle()
    const floorRun = growing.runs[80].id
    grow(growing, 'hhhhhhh', 125)
    const start = view.state.reads.length
    await view.emit('conversation-state', liveWindow(growing))
    await view.emit('conversation-history-invalidated', { conversationId: growing.conversationId })
    await shownHere('Reply 125').waitFor()
    await view.idle()
    const reads = historyReads(view.state, growing.conversationId, start)
    assert.deepEqual(reads.map((read) => read.tail).sort(), [...lists].sort())
    assert.ok(reads.every((read) => read.from === floorRun && read.before === null), 'the repair reads from the released window\'s first run')
    assert.equal(await shownHere('Reply 81').count(), 1)
    assert.equal(await loadOlderIn(view.page).count(), 1)
    await loadOlderIn(view.page).click()
    await shownHere('Reply 41').waitFor()
    assert.deepEqual(view.state.errors, [])
    await view.page.close()
  })
  console.log(JSON.stringify({ checks, browser: browser.version(), productionBuild: true }, null, 2))
} catch (error) { failures.push(error) } finally {
  const cleanup = await Promise.allSettled([browser?.close(), server ? new Promise((resolve, reject) => server.httpServer.close((error) => error ? reject(error) : resolve())) : undefined,
    ownsHtml ? fs.unlink(htmlPath) : undefined, fs.rm(output, { recursive: true, force: true })])
  for (const result of cleanup) if (result.status === 'rejected') failures.push(result.reason)
}
if (failures.length) throw new AggregateError(failures, 'History window checks failed.')
