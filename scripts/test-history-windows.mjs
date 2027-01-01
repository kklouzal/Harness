// History windows (docs/api.md): the production App and a standalone subagent transcript against isolated HTTP and
// event-stream fixtures that implement the server's window semantics. No production data or providers.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import { createRequire } from 'node:module'
import { randomUUID } from 'node:crypto'
import { fileURLToPath } from 'node:url'
import { conversationList } from './conversation-list-fixture.mjs'
import { fixtureStorageKey, installSessionRoutes, installFetchEventStreams } from './session-test-fixture.mjs'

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
import { AccountSessionContext } from '/src/AccountSessionContext.ts'
import { SubagentTranscript } from '/src/SubagentViews.tsx'
const session = { session: { scope: { instanceId: 'fixture', userId: 'fixture-user' }, user: { id: 'fixture-user', role: 'Administrator' } }, controller: {} }
const conversationId = new URLSearchParams(location.search).get('child')
createRoot(document.getElementById('root')).render(h(AccountSessionContext, { value: session }, h(SubagentTranscript, { conversationId, coding: false, back() {}, assistantName: 'Fixture agent',
  details: { title: 'Child', status: null, error: null }, expandReasoningBlocks: false, showInjections: false, active: true })))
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
      error: status === 'failed' ? `Old failure ${n}` : null, promptTokens: null, completionTokens: null, totalTokens: null,
      cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null, providerId: 'provider-a', providerName: 'Fixture provider',
      providerModel: 'fixture-model', providerReasoningEffort: null })
    messages.push({ id: id(prefix + '2', 2 * n), conversationId, runId, runSequence: 0, role: 'user', content: `Question ${n}`, createdAt: at(n, 1) })
    for (let k = 1; k <= 3; k++) tools.push({ id: id(prefix + '3', 3 * n + k), ownerUserId: owner, agentId, conversationId, runId, sequence: k,
      runSequence: k, providerCallId: `call-${n}-${k}`, providerTurnId: `turn-${n}`, providerToolName: 'exec', providerArgumentsJson: '{"command":"ls"}',
      command: 'ls', status: 'succeeded', stdout: `listing ${n}.${k}`, stderr: '', error: null, exitCode: 0, requestedAt: at(n, 1 + k),
      startedAt: at(n, 1 + k), completedAt: at(n, 1 + k) })
    messages.push({ id: id(prefix + '2', 2 * n + 1), conversationId, runId, runSequence: 4, role: 'assistant', content: `Reply ${n}`, createdAt: at(n, 20) })
  }
  return { conversationId, runs, messages, tools }
}

// One conversation whose whole history is one run, still running: its user message, then per turn a reply and two tool
// calls of one provider turn (3 items).
function longRun(conversationId, prefix, turns) {
  const runId = id(prefix + '1', 1)
  const data = { conversationId, runs: [{ id: runId, ownerUserId: owner, conversationId, status: 'running', createdAt: at(1, 0),
    startedAt: at(1, 0), completedAt: null, error: null, promptTokens: null, completionTokens: null, totalTokens: null,
    cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null, providerId: 'provider-a', providerName: 'Fixture provider',
    providerModel: 'fixture-model', providerReasoningEffort: null }],
  messages: [{ id: id(prefix + '2', 0), conversationId, runId, runSequence: 0, role: 'user', content: 'Long task', createdAt: at(1, 0) }],
  tools: [] }
  data.turns = 0
  data.grow = (count) => {
    for (; data.turns < count; data.turns++) {
      const t = data.turns + 1, sequence = 3 * t - 2
      data.messages.push({ id: id(prefix + '2', t), conversationId, runId, runSequence: sequence, role: 'assistant', content: `Step ${t}`,
        createdAt: new Date(Date.parse(at(1, 0)) + sequence).toISOString() })
      for (let k = 1; k <= 2; k++) data.tools.push({ id: id(prefix + '3', 2 * t + k), ownerUserId: owner, agentId, conversationId, runId,
        sequence: 2 * t + k, runSequence: sequence + k, providerCallId: `call-${t}-${k}`, providerTurnId: `turn-${t}`, providerToolName: 'exec',
        providerArgumentsJson: '{"command":"ls"}', command: 'ls', status: 'succeeded', stdout: `listing ${t}.${k}`, stderr: '', error: null,
        exitCode: 0, requestedAt: new Date(Date.parse(at(1, 0)) + sequence + k).toISOString(),
        startedAt: at(1, 0), completedAt: at(1, 0) })
    }
    return data
  }
  return data.grow(turns)
}
// The first sequence of turn t in longRun.
const stepSequence = (t) => 3 * t - 2

// Where the server's history-window starts a window inside one run (FeatureEndpoints.HistoryWindowCutAsync): the oldest
// provider turn from which the rows fit, else the newest turn; null is the run's start. Rows: { runSequence, kind, turn }
// with kind 0 user, 1 reply, 2 tool call, 3 reasoning.
function windowCut(rows, budget) {
  const rank = (row) => row.kind <= 1 ? 0 : row.kind - 1
  const linked = (previous, row) => previous.kind === 3 || previous.kind === 1 && row.kind === 2
    || previous.kind === 2 && row.kind === 2 && row.turn !== null && row.turn === previous.turn
  const sorted = [...rows].sort((a, b) => b.runSequence - a.runSequence || rank(b) - rank(a))
  let cut = null, items = 0
  for (let i = 0; i < sorted.length; i++) {
    if (sorted[i].kind !== 3) items++
    const previous = sorted[i + 1]
    if (previous && (previous.runSequence === sorted[i].runSequence || linked(previous, sorted[i]))) continue
    const start = previous ? sorted[i].runSequence : null
    if (items > budget) return cut ?? start
    cut = start
  }
  return cut
}

// The server's history-window semantics over one fixture conversation (FeatureEndpoints.HistoryWindow): positions are a
// run and a run sequence; a run sits at its end.
function historyRoute(data, tail, url) {
  const index = new Map(data.runs.map((run, i) => [run.id, i]))
  const cursor = (prefix) => {
    const runId = url.searchParams.get(`${prefix}RunId`), sequence = url.searchParams.get(`${prefix}RunSequence`)
    return runId === null ? null : { run: runId, at: [index.get(runId), sequence === null ? -1 : Number(sequence)] }
  }
  const from = cursor('from'), before = cursor('before')
  if ([from, before].some((value) => value !== null && value.at[0] === undefined)) return { status: 404, json: { error: 'Not found.' } }
  const compare = (a, b) => a[0] - b[0] || a[1] - b[1]
  const inWindow = (position) => (from === null || compare(position, from.at) >= 0) && (before === null || compare(position, before.at) < 0)
  // A message without a run sits at its time.
  const inTime = (createdAt) => (from === null || createdAt >= data.runs[from.at[0]].createdAt) && (before === null || createdAt < data.runs[before.at[0]].createdAt)
  const ofWindow = (row) => row.runId === null ? inTime(row.createdAt) : inWindow([index.get(row.runId), row.runSequence])
  if (tail === 'history-window') {
    const limit = Number(url.searchParams.get('limit'))
    assert.ok(limit >= 1 && limit <= 500)
    const below = (row) => before === null || compare([index.get(row.runId), row.runSequence], before.at) < 0
    const counted = [...data.messages, ...data.tools].filter(below)
    let items = 0, start = null
    for (let i = before === null ? data.runs.length - 1 : before.at[1] >= 0 ? before.at[0] : before.at[0] - 1; i >= 0; i--) {
      const runId = data.runs[i].id
      items += counted.filter((row) => row.runId === runId).length
      if (items <= limit) { start = i; continue }
      if (start !== null) return { json: { fromRunId: data.runs[start].id, fromRunSequence: null } }
      const cut = windowCut([...data.messages.filter(below).filter((row) => row.runId === runId)
        .map((row) => ({ runSequence: row.runSequence, kind: row.role === 'user' ? 0 : 1, turn: null })),
      ...data.tools.filter(below).filter((row) => row.runId === runId)
        .map((row) => ({ runSequence: row.runSequence, kind: 2, turn: row.providerTurnId }))], limit)
      return { json: cut === null && i === 0 ? { fromRunId: null, fromRunSequence: null } : { fromRunId: runId, fromRunSequence: cut } }
    }
    return { json: { fromRunId: null, fromRunSequence: null } }
  }
  if (tail === 'messages') return { json: data.messages.filter(ofWindow) }
  if (tail === 'runs') return { json: data.runs.filter((run) => inWindow([index.get(run.id), Infinity])
    || before === null && (run.status === 'queued' || run.status === 'running')) }
  if (tail === 'tool-executions') return { json: data.tools.filter(ofWindow)
    .map(({ stdout, stderr, ...row }) => ({ ...row, stdoutBytes: Buffer.byteLength(stdout), stderrBytes: Buffer.byteLength(stderr) })) }
  if (tail === 'reasoning-messages') return { json: [] }
  return null
}

// A bounded live window of the conversation, as the server's liveWindow snapshot (newest 50 messages, 100 runs/tools).
const liveWindow = (data) => ({ conversationId: data.conversationId, agentId, messages: data.messages.slice(-50), runs: data.runs.slice(-100),
  reasoningMessages: [], toolExecutions: data.tools.slice(-100).map(({ stdout, stderr, ...row }) => ({ ...row, stdoutBytes: stdout.length, stderrBytes: 0 })),
  execJobs: [], interactiveSessions: [], compactions: [], taskLedger: null,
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
  compactionEnableThinking: false,
  taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 }
const provider = { id: 'provider-a', name: 'Fixture provider', type: 'tensorfold', baseUrl: 'http://fixture/v1', model: 'fixture-model',
  requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: { baseUrl: 'http://fixture/v1' },
  isDefaultChat: true, isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false,
  isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultSkillLearning: false, credential: { configured: false, kind: 'none', username: null } }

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
    // The per-user stream (/api/notifications/events/v2): channel-chatter and the other user events.
    emitUser(type, value) {
      let delivered = 0
      for (const source of sources) if (source.readyState === 1 && source.url.includes('/notifications/events')) {
        source.dispatchEvent(new MessageEvent(type, { data: JSON.stringify(value) })); delivered++
      }
      return delivered
    },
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
  const emitUser = async (type, value) => assert.ok(await page.evaluate(([type, value]) => window.__streams.emitUser(type, value), [type, value]) > 0)
  return { page, origin, state, emit, emitUser, idle }
}
// The history reads after `start`: list name and its window cursors.
const historyReads = (state, conversationId, start = 0) => state.reads.slice(start)
  .filter((read) => read.conversationId === conversationId)
  .map((read) => ({ tail: read.tail, from: read.search.get('fromRunId'), before: read.search.get('beforeRunId'), limit: read.search.get('limit') }))
// The same with the run sequences inside the cursor runs (null at a run's start).
const sequenceReads = (state, conversationId, start = 0) => state.reads.slice(start)
  .filter((read) => read.conversationId === conversationId)
  .map((read) => ({ tail: read.tail, fromSequence: read.search.get('fromRunSequence'), beforeSequence: read.search.get('beforeRunSequence') }))
const lists = ['messages', 'reasoning-messages', 'runs', 'tool-executions']

try {
  await fs.writeFile(htmlPath, html, { flag: 'wx' }); ownsHtml = true
  await build({ configFile: false, root: root + '/web', logLevel: 'error',
    build: { outDir: output, emptyOutDir: false, rollupOptions: { input: { main: root + '/web/index.html', subagent: htmlPath } } } })
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })

  // The production App on one conversation; `failWindowStarts` window-start reads fail before the server answers again.
  async function openApp(data, title, { failWindowStarts = 0, failOlderLists = 0, messageHits = null, chatter = null } = {}) {
    const conversationId = data.conversationId
    const conversation = { id: conversationId, ownerUserId: owner, agentId, title, providerId: 'provider-a',
      providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, projectId: null, parentConversationId: null,
      ...(chatter ? { channelChatter: true } : {}) }
    const app = await openPage(async (url) => {
      const p = url.pathname, prefix = `/api/conversations/${conversationId}/`
      if (p === '/api/agents') return { json: [{ id: agentId, ownerUserId: owner, name: 'Fixture agent', systemPrompt: '' }] }
      if (p === '/api/projects') return { json: [] }
      if (p === '/api/conversations') return { json: conversationList(url, [conversation]) }
      if (p.startsWith(prefix)) {
        const tail = p.slice(prefix.length)
        if (['history-window', ...lists, 'channel-chatter'].includes(tail)) app.state.reads.push({ conversationId, tail, search: url.searchParams })
        if (tail === 'history-window' && failWindowStarts > 0) {
          failWindowStarts--
          return { status: 503, json: { error: 'Fixture history outage.' } }
        }
        if (lists.includes(tail) && url.searchParams.has('beforeRunId') && failOlderLists > 0) {
          failOlderLists--
          return { status: 503, json: { error: 'Fixture history outage.' } }
        }
        const window = historyRoute(data, tail, url)
        if (window) return window
        if (tail === 'execution-scopes') return { json: { selectionRequired: false, scopes: [] } }
        if (tail === 'channel-chatter') return chatter ? chatter(url) : { status: 404, json: { error: 'Not a channel conversation.' } }
        if (tail === 'context-estimate') return { status: 503, json: { error: 'No estimate' } }
        return { json: [] }
      }
      // The rail's search box: no title hit, and the message hits the check supplies for the typed text.
      if (p === '/api/conversations/message-search' && messageHits) return { json: messageHits(url.searchParams.get('q')) }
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
    // The newest rows show first, the others some frames later.
    await shown('Reply 21').waitFor({ state: 'attached' })
    assert.equal(await shown('Reply 20').count(), 0)
    assert.equal(await page.getByRole('button', { name: 'Load older history', exact: true }).count(), 1)
    // Not a multi-user channel conversation: no chatter toggle, no chatter read.
    assert.equal(await page.getByLabel('Show channel chatter').count(), 0)
    assert.equal(app.state.reads.some((read) => read.tail === 'channel-chatter'), false)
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
    const view = await openApp(small, 'Short conversation', { failWindowStarts: 2 })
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
  async function child(prefix, runs, snapshot = liveWindow, make = history) {
    const childId = id(prefix, 0)
    const childData = make(childId, prefix, runs)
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
  // One run longer than a window (a task with hundreds of tool calls) is split into windows at provider turns: positions
  // inside the run carry its run sequence, and a rewind earlier in the run is seen by the repair of a later window.
  const windowOf = (reads, list) => reads.filter((read) => read.tail === list).map((read) => [read.fromSequence, read.beforeSequence])
  await check('a conversation that is one long run opens on its newest window inside the run, sees a rewind made earlier in it, and loads older turns', async () => {
    const long = longRun('55555555-5555-4555-8555-555555555555', 'iiiiiii', 233)
    const view = await openApp(long, 'One long run')
    const shownHere = (text) => view.page.locator('.messages').getByText(text, { exact: true })
    await view.page.goto(view.origin)
    await shownHere('Step 233').waitFor()
    await view.idle()
    // 66 turns of 3 items fit in 200: the window starts at turn 168.
    const floor = String(stepSequence(168))
    const opened = sequenceReads(view.state, long.conversationId)
    for (const list of lists) assert.deepEqual(windowOf(opened, list), [[floor, null]], list)
    await shownHere('Step 168').waitFor({ state: 'attached' })
    assert.equal(await shownHere('Step 167').count(), 0)
    // A repair reads the same window, and removes a row deleted inside it.
    let start = view.state.reads.length
    long.messages = long.messages.filter((row) => row.content !== 'Step 200')
    await view.emit('conversation-history-invalidated', { conversationId: long.conversationId })
    await shownHere('Step 200').waitFor({ state: 'detached' })
    await view.idle()
    let reads = sequenceReads(view.state, long.conversationId, start)
    assert.deepEqual(reads.map((read) => read.tail).sort(), [...lists].sort(), 'one read of each list, no window start')
    for (const list of lists) assert.deepEqual(windowOf(reads, list), [[floor, null]], list)
    // A rewind to turn 30 (Edit and resend, or a checkpoint rewind) hides every later row, the held ones among them: the
    // repair of the held window shows them rewound.
    for (const row of [...long.messages, ...long.tools]) if (row.runSequence > stepSequence(31) - 1) row.rewound = true
    start = view.state.reads.length
    await view.emit('conversation-history-invalidated', { conversationId: long.conversationId })
    await view.page.locator('.messages details.rewound-history').getByText('Step 233', { exact: true }).waitFor({ state: 'attached' })
    await view.idle()
    assert.equal(await view.page.locator('.messages details.rewound-history').getByText('Step 168', { exact: true }).count(), 1)
    reads = sequenceReads(view.state, long.conversationId, start)
    for (const list of lists) assert.deepEqual(windowOf(reads, list), [[floor, null]], list)
    // Older windows, one at a time: turns 102 to 167, then 36 to 101, then the rest from the start of the history.
    for (const [first, next] of [[102, 168], [36, 102], [1, 36]]) {
      start = view.state.reads.length
      await loadOlderIn(view.page).click()
      await shownHere(`Step ${first}`).waitFor({ state: 'attached' })
      await view.idle()
      reads = sequenceReads(view.state, long.conversationId, start)
      for (const list of lists)
        assert.deepEqual(windowOf(reads, list), [[first === 1 ? null : String(stepSequence(first)), String(stepSequence(next))]], list)
    }
    assert.equal(await loadOlderIn(view.page).count(), 0, 'the whole history is held')
    assert.equal(await shownHere('Long task').count(), 1)
    assert.deepEqual(view.state.errors, [])
    await view.page.close()
  })

  await check('a subagent opened on a partial snapshot of one long run holds the snapshot\'s turns, reads from inside the run, and loads older turns', async () => {
    const view = await child('kkkkkkk', 233, liveWindow, longRun)
    const shownIn = (text) => view.region.getByText(text, { exact: true })
    await shownIn('Step 233').waitFor()
    await view.idle()
    // Its newest 50 replies start at turn 184 and its newest 100 calls inside that turn: the window starts at turn 185.
    const opened = sequenceReads(view.state, view.childId)
    assert.equal(opened.filter((read) => read.tail === 'history-window').length, 0)
    for (const list of lists) assert.deepEqual(windowOf(opened, list), [[String(stepSequence(185)), null]], list)
    assert.equal(await shownIn('Step 185').count(), 1)
    assert.equal(await shownIn('Step 184').count(), 0)
    const start = view.state.reads.length
    await loadOlderIn(view.region).click()
    await shownIn('Step 119').waitFor()
    await view.idle()
    for (const list of lists)
      assert.deepEqual(windowOf(sequenceReads(view.state, view.childId, start), list), [[String(stepSequence(119)), String(stepSequence(185))]], list)
    assert.equal(await shownIn('Step 118').count(), 0)
    assert.deepEqual(view.state.errors, [])
    await view.page.close()
  })

  // A snapshot whose tool list stops inside a provider turn (its byte budget was spent) and shows no later turn start in
  // that run: the window starts at a turn boundary all the same, never at the oldest call it holds.
  const toolsFrom = (snapshot, runId, runSequence) => (data) => {
    const window = snapshot(data)
    const first = window.toolExecutions.findIndex((row) => row.runId === runId(data) && row.runSequence === runSequence)
    assert.ok(first > 0)
    return { ...window, toolExecutions: window.toolExecutions.slice(first) }
  }
  await check('a subagent snapshot holding the tail of an older run\'s last turn starts the window at the next run', async () => {
    // Run 40 stopped after its three tool calls, without a reply; the snapshot's calls start at its second.
    const stopped = (childId, prefix, runs) => {
      const data = history(childId, prefix, runs, { failed: [40] })
      data.messages = data.messages.filter((row) => row.content !== 'Reply 40')
      return data
    }
    const view = await child('mmmmmmm', 60, toolsFrom(liveWindow, (data) => data.runs[39].id, 2), stopped)
    const shownIn = (text) => view.region.getByText(text, { exact: true })
    await shownIn('Reply 60').waitFor()
    await view.idle()
    const opened = historyReads(view.state, view.childId)
    for (const list of lists)
      assert.deepEqual(opened.filter((read) => read.tail === list).map(({ from }) => from), [view.childData.runs[40].id], list)
    for (const list of lists) assert.deepEqual(windowOf(sequenceReads(view.state, view.childId), list), [[null, null]], list)
    assert.equal(await shownIn('Question 41').count(), 1)
    assert.equal(await view.region.getByText('Old failure 40').count(), 0, 'no part of run 40 is held')
    // Load older reads the runs before 41, run 40 whole.
    const start = view.state.reads.length
    await loadOlderIn(view.region).click()
    await shownIn('Question 40').waitFor()
    await view.idle()
    const older = historyReads(view.state, view.childId, start).filter((read) => read.tail === 'messages')
    assert.deepEqual(older.map(({ before }) => before), [view.childData.runs[40].id])
    assert.deepEqual(view.state.errors, [])
    await view.page.close()
  })

  await check('a subagent snapshot holding only the tail of the newest turn of one long run holds that run from its start, then releases to its newest window', async () => {
    // The snapshot's one call is the second of turn 233, the newest; its replies reach back to turn 184.
    const view = await child('nnnnnnn', 233, toolsFrom(liveWindow, (data) => data.runs[0].id, stepSequence(233) + 2), longRun)
    const shownIn = (text) => view.region.getByText(text, { exact: true })
    await shownIn('Step 233').waitFor()
    await view.idle()
    // The run's turn start before that call is not in the snapshot: the read covers the run from its start, as
    // history-window does when it cannot see a turn start, and the view, following the newest rows, keeps its newest
    // window: from turn 168, as the App opens the same run.
    const opened = sequenceReads(view.state, view.childId)
    assert.equal(opened.filter((read) => read.tail === 'history-window').length, 0)
    for (const list of lists) assert.deepEqual(windowOf(opened, list), [[null, null]], list)
    await shownIn('Step 167').waitFor({ state: 'detached' })
    assert.equal(await shownIn('Step 168').count(), 1)
    const start = view.state.reads.length
    await view.emit('conversation-history-invalidated', { conversationId: view.childId })
    await view.idle()
    for (const list of lists)
      assert.deepEqual(windowOf(sequenceReads(view.state, view.childId, start), list), [[String(stepSequence(168)), null]], list)
    await loadOlderIn(view.region).click()
    await shownIn('Step 167').waitFor()
    assert.deepEqual(view.state.errors, [])
    await view.page.close()
  })

  await check('a subagent following one growing run releases its older turns: a repair reads from inside the run', async () => {
    const view = await child('lllllll', 20, completeWindow, longRun)
    const shownIn = (text) => view.region.getByText(text, { exact: true })
    await shownIn('Step 20').waitFor()
    await view.idle()
    // 150 turns (451 items) are more than two windows: the view keeps the newest 66 turns, from turn 85.
    view.childData.grow(150)
    await view.emit('conversation-history-invalidated', { conversationId: view.childId })
    await shownIn('Step 150').waitFor()
    await shownIn('Step 84').waitFor({ state: 'detached' })
    await view.idle()
    view.childData.grow(160)
    const start = view.state.reads.length
    await view.emit('conversation-history-invalidated', { conversationId: view.childId })
    await shownIn('Step 160').waitFor()
    await view.idle()
    const reads = sequenceReads(view.state, view.childId, start)
    assert.deepEqual(reads.map((read) => read.tail).sort(), [...lists].sort(), 'one read of each list, no window start')
    for (const list of lists) assert.deepEqual(windowOf(reads, list), [[String(stepSequence(85)), null]], list)
    assert.equal(await shownIn('Step 85').count(), 1, 'a row of the held window stays')
    await loadOlderIn(view.region).click()
    await shownIn('Step 84').waitFor()
    assert.deepEqual(view.state.errors, [])
    await view.page.close()
  })
  // A message-search hit opens its conversation at that message (docs/api.md message-search `runId`).
  {
    const foundId = '55555555-5555-4555-8555-555555555555'
    const found = history(foundId, 'eeeeeee', 120)
    const messageOf = (content) => found.messages.find((row) => row.content === content)
    const hit = (content, overrides = {}) => { const message = messageOf(content); return { conversationId: foundId, agentId, agentName: 'Fixture agent',
      title: 'Searched conversation', projectId: null, messageId: message.id, runId: message.runId, role: message.role, createdAt: message.createdAt,
      snippet: content, ...overrides } }
    const hits = { old: [hit('Question 7')], held: [hit('Reply 110')], gone: [hit('Question 100', { messageId: 'eeeeeee2-0000-4000-8000-999999999999', snippet: 'Deleted since' })] }
    const view = await openApp(found, 'Searched conversation', { messageHits: (query) => hits[query] ?? [] })
    const messages = view.page.locator('.messages')
    const row = (content) => messages.locator('[data-transcript-key]').filter({ has: view.page.getByText(content, { exact: true }) })
    const search = view.page.getByRole('searchbox', { name: /Search titles, agents and messages/ })
    const openHit = async (query) => {
      await search.fill(query)
      await view.page.locator('.conversation-search-message').first().click()
    }
    const inView = (content) => row(content).evaluate((element) => {
      const scroller = element.closest('.messages').getBoundingClientRect(), box = element.getBoundingClientRect()
      return box.top >= scroller.top - 1 && box.top < scroller.bottom
    })
    const fromBottom = () => messages.evaluate((element) => Math.round(element.scrollHeight - element.clientHeight - element.scrollTop))
    await view.page.goto(view.origin)
    await messages.getByText('Reply 120', { exact: true }).waitFor()
    await view.idle()
    const heldFloor = found.runs[80].id // run 81: the newest 40 runs are held

    await check('a search hit older than the held window reads the history from its run and shows the message', async () => {
      assert.equal(await messages.getByText('Question 80', { exact: true }).count(), 0)
      const start = view.state.reads.length
      await openHit('old')
      await row('Question 7').waitFor()
      await view.idle()
      const reads = historyReads(view.state, foundId, start)
      // One read of each list, from the hit's run up to the held window: no window-start read, no walk through windows.
      assert.deepEqual(reads.map((read) => read.tail).sort(), [...lists].sort())
      for (const read of reads) assert.deepEqual([read.from, read.before], [found.runs[6].id, heldFloor], read.tail)
      assert.equal(await inView('Question 7'), true, 'the message is in view')
      assert.ok(await fromBottom() > 1000, 'the view left the newest messages')
      assert.equal(await row('Question 7').getAttribute('data-found'), '', 'the message is marked')
      assert.equal(await row('Question 7').evaluate((element) => element === document.activeElement), true, 'focus is on the message')
      assert.equal(await messages.getByText('Reply 6', { exact: true }).count(), 0, 'nothing older than the hit was read')
      assert.equal(await view.page.getByRole('button', { name: 'Load older history', exact: true }).count(), 1)
      assert.equal(await view.page.getByRole('button', { name: 'Jump to latest', exact: true }).count(), 1)
      assert.equal(await search.inputValue(), '')
    })

    await check('the shown message keeps its place through live updates, its mark ends, and Jump to latest follows again', async () => {
      const top = () => row('Question 7').evaluate((element) => Math.round(element.getBoundingClientRect().top))
      const before = await top()
      await view.emit('conversation-state', liveWindow(found))
      await view.emit('conversation-history-invalidated', { conversationId: foundId })
      await view.idle()
      assert.equal(await top(), before, 'a repair of the held window does not move the reader')
      assert.equal(await messages.getByText('Reply 8', { exact: true }).count(), 1, 'the history read back for the hit is still held')
      await view.page.waitForFunction(() => document.querySelector('.messages [data-found]') === null, null, { timeout: 6000 })
      await view.page.getByRole('button', { name: 'Jump to latest', exact: true }).click()
      await view.page.waitForFunction(() => { const element = document.querySelector('.messages'); return element.scrollHeight - element.clientHeight - element.scrollTop < 2 })
      assert.equal(await view.page.getByRole('button', { name: 'Jump to latest', exact: true }).count(), 0)
      assert.equal(await messages.evaluate(element => element === document.activeElement), true, 'jumping returns keyboard focus to the transcript')
    })

    await check('a hit inside the held history is shown without a read', async () => {
      const start = view.state.reads.length
      await openHit('held')
      await view.page.waitForFunction(() => document.querySelector('.messages [data-found]') !== null)
      await view.idle()
      assert.deepEqual(historyReads(view.state, foundId, start), [])
      assert.equal(await row('Reply 110').getAttribute('data-found'), '')
      assert.equal(await inView('Reply 110'), true)
    })

    await check('a hit whose message is gone says so and leaves the transcript where it was', async () => {
      const place = await fromBottom()
      await openHit('gone')
      await messages.getByText('The message found is no longer in this conversation.').waitFor()
      await view.idle()
      assert.equal(await fromBottom(), place)
      await messages.getByRole('button', { name: 'Dismiss', exact: true }).click()
      assert.equal(await messages.getByText('The message found is no longer in this conversation.').count(), 0)
      assert.deepEqual(view.state.errors, [])
    })
    await view.page.close()

    // A message without a run (POST …/messages) names no position: the older windows are read until one holds it.
    const note = { id: 'eeeeeee2-0000-4000-8000-888888888888', conversationId: foundId, runId: null, runSequence: null, role: 'user',
      content: 'Posted note', createdAt: at(30, 45) }
    found.messages.splice(found.messages.findIndex((message) => message.content === 'Question 31'), 0, note)
    const again = await openApp(found, 'Searched conversation', { failOlderLists: 1, messageHits: (query) => ({ note: [hit('Posted note')], old: hits.old })[query] ?? [] })
    const shownAgain = (content) => again.page.locator('.messages').getByText(content, { exact: true })
    const openAgain = async (query) => {
      await again.page.getByRole('searchbox', { name: /Search titles, agents and messages/ }).fill(query)
      await again.page.locator('.conversation-search-message').first().click()
    }
    await again.page.goto(again.origin)
    await shownAgain('Reply 120').waitFor()
    await again.idle()

    await check('a hit whose history could not be read says why, not that the message is gone, and can be opened again', async () => {
      await openAgain('old')
      await again.page.locator('.found-message-notice').waitFor()
      assert.match(await again.page.locator('.found-message-notice').innerText(), /^The message found could not be loaded\. Fixture history outage\./)
      await openAgain('old')
      await shownAgain('Question 7').waitFor()
      assert.equal(await again.page.locator('.found-message-notice').count(), 0)
      await again.idle()
    })

    await check('a hit without a run is found by reading the older windows', async () => {
      await again.page.reload()
      await shownAgain('Reply 120').waitFor()
      await again.idle()
      const start = again.state.reads.length
      await openAgain('note')
      await shownAgain('Posted note').waitFor()
      await again.idle()
      assert.equal(historyReads(again.state, foundId, start).filter((read) => read.tail === 'history-window').length, 2, 'two older windows were read')
      assert.equal(await again.page.locator('.found-message-notice').count(), 0)
      assert.deepEqual(again.state.errors, [])
    })

    // The Task Ledger names its messages by ID alone.
    await check('an entry of the Task Ledger leads back to its message however old it is, and says so when it is gone', async () => {
      const entry = (entryId, title, message) => ({ id: entryId, title, doneWhen: null, after: [], note: null, state: 'open', agents: [], messages: [message] })
      await again.page.reload()
      await shownAgain('Reply 120').waitFor()
      await again.idle()
      await again.emit('conversation-state', { ...liveWindow(found), ledger: { revision: 1, kind: 'chat', goal: null, updatedAt: at(120, 0), continuations: 0,
        maximumContinuations: 3, earlier: 0, earlierDone: 0, parts: [entry('first', 'The first request', messageOf('Question 1').id),
          entry('gone', 'A request whose message is gone', 'eeeeeee2-0000-4000-8000-999999999999')] } })
      await again.page.locator('.task-ledger-toggle').click()
      assert.equal(await shownAgain('Question 1').count(), 0)
      await again.page.getByRole('button', { name: 'Show message: The first request', exact: true }).click()
      const row = again.page.locator('[data-found]').filter({ has: again.page.getByText('Question 1', { exact: true }) })
      await row.waitFor()
      await again.idle()
      assert.equal(await row.evaluate((element) => element === document.activeElement), true)
      assert.equal(await again.page.locator('.found-message-notice').count(), 0)
      await again.page.getByRole('button', { name: 'Jump to latest', exact: true }).click()
      await again.page.getByRole('button', { name: 'Show message: A request whose message is gone', exact: true }).click()
      const notice = again.page.locator('.found-message-notice', { hasText: 'The message found is no longer in this conversation.' })
      await notice.waitFor()
      assert.equal(await notice.evaluate((element) => { const own = element.getBoundingClientRect(), list = element.closest('.messages').getBoundingClientRect()
        return own.top >= list.top - 1 && own.bottom <= list.bottom }), true, 'it is said where the reader is')
      assert.deepEqual(again.state.errors, [])
    })
    await again.page.close()
  }
  // Channel chatter (web/src/channelChatter.ts) in a multi-user conversation bound to a Cloak channel: the server's
  // GET channel-chatter semantics (the newest `limit` items strictly between `after` and `before`, here sent newest
  // first), the channel-chatter user event, and the transcript's history windows as the range.
  const screenshots = process.env.HARNESS_HISTORY_SCREENSHOTS || null
  const chatterScore = (overrides = {}) => ({ modelRevision: 'fixture-model-revision', outcome: 'scored', probability: 0.04,
    inferenceMs: 12.3, ...overrides })
  const chatterItem = (n, occurredAt, overrides = {}) => ({ eventId: id('fffffff1', n), occurredAt, channelMode: 'voice', speaker: 'Bob',
    text: `Chatter ${n}`, state: 'dormant', messageId: null, decision: { live: 'ignore', reason: 'none' }, score: chatterScore(), ...overrides })
  const chatterRoute = (items, reads) => (url) => {
    const after = url.searchParams.get('after'), before = url.searchParams.get('before'), limit = Number(url.searchParams.get('limit'))
    const beforeEventId = url.searchParams.get('beforeEventId')
    reads.push({ after, before, limit, ...(beforeEventId === null ? {} : { beforeEventId }) })
    assert.ok(Number.isInteger(limit) && limit >= 1 && limit <= 500)
    assert.ok(beforeEventId === null || before !== null, 'beforeEventId pairs with before')
    const range = items.filter((item) => (after === null || Date.parse(item.occurredAt) > Date.parse(after))
      && (before === null || Date.parse(item.occurredAt) < Date.parse(before)
        || Date.parse(item.occurredAt) === Date.parse(before) && beforeEventId !== null && item.eventId < beforeEventId))
    return { json: { items: range.slice(-limit).reverse(), hasMoreBefore: range.length > limit } }
  }
  const historyKeys = (page) => page.evaluate(() => [...document.querySelector('[data-transcript-history]').children].map((element) => element.dataset.transcriptKey))
  {
    const chatId = '44444444-4444-4444-8444-444444444444'
    const chat = history(chatId, 'eeeeeee', 3)
    const userMessage = (n) => chat.messages.find((message) => message.content === `Question ${n}`)
    const reply = (n) => chat.messages.find((message) => message.content === `Reply ${n}`)
    const items = [
      chatterItem(1, at(1, 10), { text: 'Is anyone up for pizza?' }),
      chatterItem(2, at(2, 30), { state: 'carried', channelMode: 'text', speaker: 'Carol', text: 'The build is red again' }),
      chatterItem(3, at(3, 1), { state: 'admitted', messageId: userMessage(3).id, speaker: 'Alice', text: 'Question 3',
        decision: { live: 'respond', reason: 'model' }, score: null }),
      chatterItem(4, at(3, 40), { text: 'Fixture agent would know this',
        decision: { live: 'ignore', reason: 'mention' }, score: chatterScore({ probability: 0.9995 }) }),
      chatterItem(5, at(3, 45), { text: null, score: null }),
    ]
    const reads = []
    const view = await openApp(chat, 'Voice room', { chatter: chatterRoute(items, reads) })
    const { page } = view
    const transcript = page.locator('.messages')
    const toggle = page.getByLabel('Show channel chatter')
    await page.goto(view.origin)
    await transcript.getByText('Reply 3', { exact: true }).waitFor()
    await transcript.getByText('Is anyone up for pizza?').waitFor()
    await view.idle()

    await check('chatter: a multi-user channel conversation offers Show channel chatter, on by default, and reads its whole loaded range', async () => {
      assert.equal(await toggle.isChecked(), true)
      assert.deepEqual(reads, [{ after: null, before: null, limit: 200 }])
    })

    await check('chatter: dormant and carried messages are gray bubbles at their time; an admitted one gets its reply decision under its own bubble', async () => {
      const keys = await historyKeys(page)
      const at = (key) => keys.indexOf(key)
      const run1Tools = keys.find((key) => key.startsWith('tool-group:') && key.includes(chat.runs[0].id))
      assert.ok(at(run1Tools) < at(`chatter:${items[0].eventId}`) && at(`chatter:${items[0].eventId}`) < at(`message:${reply(1).id}`), keys.join(' '))
      assert.equal(at(`chatter:${items[1].eventId}`), at(`message:${userMessage(3).id}`) - 1)
      assert.equal(at(`chatter:${items[2].eventId}`), at(`message:${userMessage(3).id}`) + 1)
      assert.deepEqual(keys.slice(-2), [`chatter:${items[3].eventId}`, `chatter:${items[4].eventId}`])
      assert.equal(await transcript.getByText('Question 3', { exact: true }).count(), 1, 'the admitted message is not shown twice')
      const dormant = transcript.locator('article.chatter-bubble').filter({ hasText: 'Is anyone up for pizza?' })
      assert.equal(await dormant.getAttribute('data-state'), 'dormant')
      assert.match(await dormant.innerText(), /Bob[\s\S]*Not sent to the agent[\s\S]*voice/)
      assert.equal(await dormant.getByRole('time').count(), 1)
      const carried = transcript.locator('article.chatter-bubble[data-state="carried"]')
      assert.match(await carried.innerText(), /Carol[\s\S]*Carried into the next addressed turn[\s\S]*text/)
      const pruned = transcript.locator('article.chatter-bubble').filter({ hasText: 'Text no longer kept' })
      assert.match(await pruned.locator('.chatter-score').innerText(), /Live: ignore\s+not addressed/)
      const attached = page.getByRole('group', { name: 'Reply decision for Alice' })
      assert.match(await attached.innerText(), /Live: respond\s+model decision/)
      assert.equal(await attached.locator('details').count(), 0)
    })

    await check('chatter: the live reason stays visible and Sidechat details open by keyboard', async () => {
      const line = transcript.locator('article.chatter-bubble').filter({ hasText: 'Fixture agent would know this' }).locator('details.chatter-score')
      const summary = line.locator('summary')
      assert.match(await summary.innerText(), /Live: ignore\s+name only mentioned/)
      await summary.focus()
      await page.keyboard.press('Enter')
      assert.equal(await line.evaluate((element) => element.open), true)
      const details = await line.locator('.chatter-score-details').innerText()
      for (const expected of [/Sidechat outcome\s+scored/, /Reply probability\s+99\.9%/,
        /Inference time\s+12\.3 ms/, /Model revision\s+fixture-model-revision/]) assert.match(details, expected)
      assert.equal(await line.getByRole('table').count(), 0)
      if (screenshots) await page.screenshot({ path: `${screenshots}/chatter-desktop-dark.png` })
    })

    await check('chatter: a channel-chatter event reads after the newest item and adds its bubble without rendering the others again', async () => {
      await transcript.locator(`[data-transcript-key="chatter:${items[0].eventId}"]`).evaluate((element) => { element.__kept = true })
      items.push(chatterItem(6, at(3, 50), { text: 'Late arrival' }))
      const start = reads.length
      await view.emitUser('channel-chatter', { conversationId: chatId, eventId: items[5].eventId })
      await transcript.getByText('Late arrival').waitFor()
      await view.idle()
      assert.deepEqual(reads.slice(start), [{ after: new Date(Date.parse(at(3, 45)) - 1).toISOString(), before: null, limit: 200 }])
      assert.equal(await transcript.locator(`[data-transcript-key="chatter:${items[0].eventId}"]`).evaluate((element) => element.__kept), true)
      // Another conversation's event reads nothing.
      await view.emitUser('channel-chatter', { conversationId: '55555555-5555-4555-8555-555555555555', eventId: 'other' })
      await view.idle()
      assert.equal(reads.length, start + 1)
    })

    await check('chatter: phone width keeps the bubbles and score lines inside the transcript in both themes', async () => {
      await page.setViewportSize({ width: 390, height: 844 })
      await view.idle()
      for (const theme of ['dark', 'light']) {
        await page.evaluate((value) => { document.documentElement.dataset.theme = value }, theme)
        const bubble = transcript.locator('article.chatter-bubble').filter({ hasText: 'Fixture agent would know this' })
        await bubble.scrollIntoViewIfNeeded()
        const layout = await page.evaluate(() => {
          const messages = document.querySelector('.messages')
          const boxes = [...messages.querySelectorAll('.chatter-bubble, .chatter-attached')].map((element) => element.getBoundingClientRect())
          return { overflow: messages.scrollWidth - messages.clientWidth, right: Math.max(...boxes.map((box) => box.right)), width: window.innerWidth,
            background: getComputedStyle(messages.querySelector('.chatter-bubble')).backgroundColor }
        })
        assert.ok(layout.overflow <= 0, `${theme}: horizontal overflow ${layout.overflow}`)
        assert.ok(layout.right <= layout.width, `${theme}: a bubble reaches ${layout.right} of ${layout.width}`)
        assert.equal(layout.background, theme === 'dark' ? 'rgb(20, 23, 24)' : 'rgb(236, 238, 239)')
        if (screenshots) await page.screenshot({ path: `${screenshots}/chatter-phone-${theme}.png` })
      }
      await page.evaluate(() => { delete document.documentElement.dataset.theme })
      await page.setViewportSize({ width: 1400, height: 1000 })
    })

    await check('chatter: turning Show channel chatter off hides it, stops reading, and is remembered for this account', async () => {
      await toggle.uncheck()
      await transcript.getByText('Is anyone up for pizza?').waitFor({ state: 'detached' })
      assert.equal(await transcript.locator('.chatter-attached').count(), 0)
      const start = reads.length
      await view.emitUser('channel-chatter', { conversationId: chatId, eventId: items[5].eventId })
      await view.idle()
      assert.equal(reads.length, start)
      assert.equal(await page.evaluate((key) => localStorage.getItem(key), fixtureStorageKey('chat.show-channel-chatter.v1')), 'false')
      await page.reload()
      await transcript.getByText('Reply 3', { exact: true }).waitFor()
      await view.idle()
      assert.equal(await toggle.isChecked(), false)
      assert.equal(reads.length, start, 'nothing is read while it is off')
      await toggle.check()
      await transcript.getByText('Late arrival').waitFor()
      assert.deepEqual(view.state.errors, [])
    })
    await page.close()
  }

  {
    // A long channel conversation: chatter follows the held history window, and more than a page of it in that range
    // is read on request.
    const chatId = '66666666-6666-4666-8666-666666666666'
    const chat = history(chatId, '1234567', 60)
    const items = []
    for (let n = 1; n <= 60; n++) for (let k = 0; k < 6; k++) items.push(chatterItem(n * 10 + k, at(n, 40 + k), { text: `Chatter ${n}.${k}` }))
    const reads = []
    const view = await openApp(chat, 'Busy voice room', { chatter: chatterRoute(items, reads) })
    const { page } = view
    const transcript = page.locator('.messages')
    const shownText = (text) => transcript.getByText(text, { exact: true })
    await page.goto(view.origin)
    await shownText('Chatter 60.5').waitFor()
    await view.idle()
    const floorTime = chat.messages.find((message) => message.content === 'Question 21').createdAt

    await check('chatter: a long conversation reads the newest page after its held window\'s first row', async () => {
      assert.deepEqual(reads, [{ after: floorTime, before: null, limit: 200 }])
      await shownText('Chatter 27.4').waitFor({ state: 'attached' })
      assert.equal(await shownText('Chatter 27.3').count(), 0)
      const keys = await historyKeys(page)
      assert.ok(keys.indexOf('chatter:earlier') === keys.indexOf(`chatter:${id('fffffff1', 274)}`) - 1, 'Load earlier sits before the oldest bubble')
    })

    await check('chatter: Load earlier channel chatter reads the page before the oldest item, down to the window', async () => {
      await page.getByRole('button', { name: 'Load earlier channel chatter' }).click()
      await shownText('Chatter 21.0').waitFor()
      await view.idle()
      assert.deepEqual(reads.at(-1), { after: floorTime, before: at(27, 44), limit: 200, beforeEventId: id('fffffff1', 274) })
      assert.equal(await shownText('Chatter 20.5').count(), 0)
      assert.equal(await page.getByRole('button', { name: 'Load earlier channel chatter' }).count(), 0)
    })

    await check('chatter: Load older history reads the chatter of the newly loaded window', async () => {
      await page.getByRole('button', { name: 'Load older history', exact: true }).click()
      await shownText('Chatter 1.0').waitFor()
      await view.idle()
      assert.deepEqual(reads.at(-1), { after: null, before: at(21, 40), limit: 200, beforeEventId: id('fffffff1', 210) })
      const keys = await historyKeys(page)
      assert.equal(keys.indexOf(`chatter:${id('fffffff1', 10)}`), keys.indexOf(`message:${chat.messages.find((message) => message.content === 'Reply 1').id}`) + 1)
      assert.deepEqual(view.state.errors, [])
    })
    await page.close()
  }
  console.log(JSON.stringify({ checks, browser: browser.version(), productionBuild: true }, null, 2))
} catch (error) { failures.push(error) } finally {
  const cleanup = await Promise.allSettled([browser?.close(), server ? new Promise((resolve, reject) => server.httpServer.close((error) => error ? reject(error) : resolve())) : undefined,
    ownsHtml ? fs.unlink(htmlPath) : undefined, fs.rm(output, { recursive: true, force: true })])
  for (const result of cleanup) if (result.status === 'rejected') failures.push(result.reason)
}
if (failures.length) throw new AggregateError(failures, 'History window checks failed.')
