// A stand-in Harness server with production-like sizes for scripts/test-latency.mjs: the built app over HTTPS and HTTP/2
// with the web image's caching headers and compression (deploy/nginx.conf), and the App's API over invented data:
// `CHATS` chats in the list, one of them with `LONG_ITEMS` messages and tool calls, and answers streamed in pieces.
// Every request is recorded, so a check can count requests and bytes. No production data, provider or database.
import { spawnSync } from 'node:child_process'
import { randomUUID } from 'node:crypto'
import fs from 'node:fs/promises'
import http2 from 'node:http2'
import os from 'node:os'
import path from 'node:path'
import { gzipSync } from 'node:zlib'
import { authState, clientBootstrap } from './session-test-fixture.mjs'
import { attentionPage } from './attention-test-fixture.mjs'
import { conversationList } from './conversation-list-fixture.mjs'

export const CHATS = 300
export const LONG_ITEMS = 5_000
const owner = authState().user.id
export const agentId = '11111111-1111-4111-8111-111111111111'
const uuid = (kind, chat, n) => `${kind}${String(chat).padStart(7, '0')}-0000-4000-8000-${String(n).padStart(12, '0')}`
export const chatId = (n) => uuid('c', n, 0)
const START = Date.UTC(2026, 9, 1)
const stamp = (chat, run, ms) => new Date(START + chat * 1_000 + run * 240_000 + ms).toISOString()

const words = 'the build passes when each worker reads its own queue and the result is written once so that a retry cannot store it twice while the page keeps showing what was there before'.split(' ')
const sentence = (seed, length) => {
  let text = ''
  for (let i = 0; text.length < length; i++) text += (i ? ' ' : '') + words[(seed * 7 + i * 5 + (i >> 3)) % words.length]
  return text[0].toUpperCase() + text.slice(1) + '.'
}
const code = (seed, lines) => Array.from({ length: lines }, (_, i) => i % 6 === 0 ? `export async function step${seed}_${i}(input: Input): Promise<Result> {`
  : i % 6 === 5 ? '}' : `  const value${i} = await read(input.items[${i}], { signal, limit: ${i * 10} }) // ${words[(seed + i) % words.length]}`).join('\n')

/** An answer as a model writes one: paragraphs, a heading, a list, a table and code, about `length` characters. */
export function answer(seed, length) {
  const parts = []
  for (let i = 0, size = 0; size < length; i++) {
    const at = seed + i
    const part = [
      () => sentence(at, 420) + ' See `src/worker.ts` and **the queue**.',
      () => `## Part ${i}\n\n${sentence(at, 260)}`,
      () => Array.from({ length: 6 }, (_, k) => `- ${sentence(at + k, 90)}`).join('\n'),
      () => '```ts\n' + code(at, 18) + '\n```',
      () => '| Name | Value | Note |\n|---|---|---|\n' + Array.from({ length: 6 }, (_, k) => `| item ${k} | ${at * k} | ${sentence(at + k, 40)} |`).join('\n'),
    ][i % 5]()
    parts.push(part)
    size += part.length + 2
  }
  return parts.join('\n\n').slice(0, length)
}

const runRow = (conversationId, id, status, at, end) => ({ id, ownerUserId: owner, conversationId, status, createdAt: at, startedAt: at, completedAt: end,
  error: null, promptTokens: 120_000, completionTokens: 900, totalTokens: 120_900, cachedPromptTokens: 119_000, cacheWritePromptTokens: null, providerMetrics: null,
  providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model', providerReasoningEffort: null })

/** One conversation's rows: per run a question, reasoning, a short reply with three tool calls, and the answer (6 items). */
function history(chat, items) {
  const conversationId = chatId(chat), runs = [], messages = [], tools = [], reasoning = []
  for (let n = 1; n <= Math.ceil(items / 6); n++) {
    const runId = uuid('a', chat, n), at = (ms) => stamp(chat, n, ms)
    runs.push(runRow(conversationId, runId, 'succeeded', at(0), at(90_000)))
    const message = (k, runSequence, role, content) => messages.push({ id: uuid('b', chat, n * 10 + k), conversationId, runId, runSequence, role, content, createdAt: at(k * 1_000) })
    message(0, 0, 'user', sentence(chat + n, 180))
    reasoning.push({ id: uuid('e', chat, n), conversationId, runId, runSequence: 1, contentBytes: 2_400, createdAt: at(500) })
    message(1, 2, 'assistant', sentence(n, 160))
    for (let k = 1; k <= 3; k++) tools.push({ id: uuid('d', chat, n * 10 + k), ownerUserId: owner, agentId, conversationId, runId, sequence: k, runSequence: 2 + k,
      providerCallId: `call-${n}-${k}`, providerTurnId: `turn-${n}`, providerToolName: 'exec',
      providerArgumentsJson: JSON.stringify({ command: `npm test -- --filter ${sentence(n + k, 120)}`, timeout_seconds: 120 }), command: `npm test -- --filter ${n}`,
      status: 'succeeded', stdoutBytes: 4_800, stderrBytes: 0, error: null, exitCode: 0, requestedAt: at(1_000 + k), startedAt: at(1_000 + k), completedAt: at(2_000 + k) })
    message(2, 6, 'assistant', `Answer ${n} of chat ${chat}. ` + answer(chat + n, 1_500))
  }
  return { conversationId, runs, messages, tools, reasoning }
}

const provider = { id: 'provider-a', name: 'Fixture provider', type: 'tensorfold', baseUrl: 'http://fixture/v1', model: 'fixture-model',
  requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: { baseUrl: 'http://fixture/v1' },
  isDefaultChat: true, isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false,
  isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultSkillLearning: false, credential: { configured: false, kind: 'none', username: null } }
const settings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 4,
  archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000, compactionEnableThinking: false, taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3,
  goalMaximumFollowUps: 50, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 }

const types = { '.html': 'text/html', '.js': 'application/javascript', '.css': 'text/css', '.woff2': 'font/woff2', '.svg': 'image/svg+xml', '.png': 'image/png', '.json': 'application/json' }

async function certificate() {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), 'harness-latency-tls-'))
  try {
    const made = spawnSync('openssl', ['req', '-x509', '-newkey', 'ec', '-pkeyopt', 'ec_paramgen_curve:prime256v1', '-nodes', '-subj', '/CN=localhost',
      '-days', '1', '-keyout', path.join(directory, 'key'), '-out', path.join(directory, 'crt')], { encoding: 'utf8' })
    if (made.status !== 0) throw new Error(made.stderr)
    return { key: await fs.readFile(path.join(directory, 'key')), cert: await fs.readFile(path.join(directory, 'crt')) }
  } finally { await fs.rm(directory, { recursive: true, force: true }) }
}

/**
 * Serves `dist` and the API; each API answer takes `think` milliseconds. `requests` lists every request in the order it arrived:
 * { method, path, search, start, end, bytes } with times on this process's clock.
 */
export async function latencyFixture(dist, { think = 15, chats = CHATS, longItems = LONG_ITEMS } = {}) {
  const requests = [], streams = new Set(), sessions = new Set()
  const conversations = Array.from({ length: chats }, (_, n) => ({ id: chatId(n), ownerUserId: owner, agentId, title: `${sentence(n, 34).slice(0, -1)} ${n}`, providerId: 'provider-a',
    providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, projectId: null, parentConversationId: null,
    createdAt: stamp(n, 0, 0), lastActivityAt: new Date(START + 90 * 86_400_000 - n * 3_600_000).toISOString() }))
  const held = new Map()
  // The history versions of docs/api.md: every durable change has a number, and a read holds those before it.
  const serverId = randomUUID().replaceAll('-', ''), changes = new Map()
  let lastChange = 0
  const changed = (id) => changes.set(id, ++lastChange)
  // What a check does with a request before the stand-in answers it: nothing, wait, or answer in its place.
  let intercept = () => undefined, refuseStreams = false
  // Chat 0 is the newest and the long one; the others have 60 to 360 items.
  const conversation = (id) => {
    if (!held.has(id)) {
      const n = conversations.findIndex((item) => item.id === id)
      if (n < 0) return null
      held.set(id, history(n, n === 0 ? longItems : 60 + (n % 6) * 60))
    }
    return held.get(id)
  }
  // Made before the first request: making them during one would count as the server's time.
  for (const { id } of conversations.slice(0, 8)) conversation(id)
  // The web image also holds a Brotli copy of each asset (web/brotli-assets.mjs), which browsers prefer.
  const files = new Map()
  for (const entry of await fs.readdir(dist, { recursive: true, withFileTypes: true })) {
    if (!entry.isFile() || entry.name.endsWith('.gz') || entry.name.endsWith('.br')) continue
    const file = path.join(entry.parentPath, entry.name), body = await fs.readFile(file), type = types[path.extname(entry.name)] ?? 'application/octet-stream'
    files.set('/' + path.relative(dist, file), { body, type, zipped: /^(text|application.j|image.svg)/.test(type) && body.length > 1024 ? gzipSync(body, { level: 9 }) : null })
  }

  const window = (data, limit) => {
    let items = 0, first = data.runs.length
    const count = new Map()
    for (const row of [...data.messages, ...data.tools]) count.set(row.runId, (count.get(row.runId) ?? 0) + 1)
    while (first > 0 && items + (count.get(data.runs[first - 1].id) ?? 0) <= limit) items += count.get(data.runs[--first].id) ?? 0
    return first
  }
  // A run's place in the history; Infinity when the read has no such bound.
  const lists = (data, from, before = Infinity) => {
    const ids = new Set(data.runs.slice(from, before).map((run) => run.id)), ofWindow = (row) => ids.has(row.runId)
    return { messages: data.messages.filter(ofWindow), 'reasoning-messages': data.reasoning.filter(ofWindow), runs: data.runs.slice(from, before), 'tool-executions': data.tools.filter(ofWindow) }
  }
  const snapshot = (data) => ({ conversationId: data.conversationId, agentId, messages: data.messages.slice(-50), runs: data.runs.slice(-100), reasoningMessages: data.reasoning.slice(-50),
    toolExecutions: data.tools.slice(-100), execJobs: [], interactiveSessions: [], compactions: [], taskLedger: null, targetedHistoryInvalidation: true,
    ...(data.subagents ? { subagents: data.subagents } : {}),
    coverage: { messagesComplete: data.messages.length <= 50, reasoningComplete: data.reasoning.length <= 50, runsComplete: data.runs.length <= 100, toolsComplete: data.tools.length <= 100, compactionsComplete: true,
      historyComplete: data.messages.length <= 50 && data.tools.length <= 100 && data.runs.length <= 100 && data.reasoning.length <= 50 } })

  const conversationRoute = (id, tail, url, body) => {
    const data = conversation(id)
    if (!data) return { status: 404, json: { error: 'Not found.' } }
    const at = (name) => { const run = url.searchParams.get(name); return run === null ? undefined : data.runs.findIndex((row) => row.id === run) }
    const position = (first) => first === 0 ? { fromRunId: null, fromRunSequence: null } : { fromRunId: data.runs[first].id, fromRunSequence: null }
    const before = at('beforeRunId')
    const older = before === undefined ? data : { ...data, runs: data.runs.slice(0, before) }
    if (tail === 'history-window') return { json: position(window(older, Number(url.searchParams.get('limit')))) }
    if (tail === 'history') {
      const first = at('fromRunId') ?? (url.searchParams.has('limit') ? window(older, Number(url.searchParams.get('limit'))) : 0)
      const read = lists(data, first, before)
      return { json: { version: `${serverId}.${lastChange}`, ...position(first), messages: read.messages, reasoningMessages: read['reasoning-messages'], runs: read.runs, toolExecutions: read['tool-executions'] } }
    }
    const list = lists(data, at('fromRunId') ?? 0, before)[tail]
    if (list) return { json: list }
    if (tail === 'execution-scopes') return { json: { selectionRequired: false, scopes: [] } }
    if (tail === 'context-estimate') return { status: 503, json: { error: 'No estimate' } }
    if (tail === 'turns') return { json: admit(data, body) }
    return { json: [] }
  }
  const admit = (data, body) => {
    const at = new Date().toISOString(), n = data.runs.length + 1, chat = conversations.findIndex((item) => item.id === data.conversationId)
    const run = runRow(data.conversationId, uuid('a', chat, n), 'running', at, null)
    const message = { id: uuid('b', chat, n * 10), conversationId: data.conversationId, runId: run.id, runSequence: 0, role: 'user', content: body.content, createdAt: at }
    data.runs.push(run); data.messages.push(message)
    changed(data.conversationId)
    return { message, run }
  }
  const api = (url, body) => {
    const p = url.pathname
    if (p === '/api/auth/state') return { json: authState() }
    if (p === '/api/client/bootstrap') return { json: clientBootstrap() }
    if (p === '/api/client/upgrade') return { status: 404, json: {} }
    if (p === '/api/auth/activity') return { status: 204 }
    if (p === '/api/health/live') return { json: { status: 'healthy' } }
    if (p === '/api/health/ready') return { json: { status: 'ready', database: 'healthy' } }
    if (p === '/api/agents') return { json: [{ id: agentId, ownerUserId: owner, name: 'Fixture agent', systemPrompt: '' }] }
    if (p === '/api/conversations') return { json: conversationList(url, conversations) }
    if (p === '/api/notifications/state/v2') return { json: attentionPage(url) }
    if (p === '/api/channel-bindings/conversations') return { json: { conversations: [] } }
    if (p === '/api/admin/feedback/summary') return { json: { awaitingReview: 0, inDiscussion: 0, ready: 0, declined: 0, topics: 0, failedJobs: 0, pendingJobs: 0,
      curation: { configured: false, paused: false, reason: 'Curation not configured.', provider: null } } }
    if (p === '/api/providers') return { json: [{ ...provider, scope: 'instance' }] }
    if (p === '/api/admin/providers') return { json: { providers: [provider], unavailableDefaultRoles: [] } }
    if (p === '/api/provider-plugins') return { json: [{ type: 'tensorfold', displayName: 'TensorFold', capabilities: 1, capabilityNames: ['health'], supportedPurposes: ['chat'], configurationFields: [] }] }
    if (p === '/api/runtime-settings') return { json: settings }
    if (p === '/api/providers/provider-a/models') return { json: { providerId: 'provider-a', providerType: 'tensorfold', availability: 'available', error: null,
      models: [{ id: 'fixture-model', name: null, displayName: null, description: null, contextMaximum: 8192, supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault: true }] } }
    const [, id, tail] = p.match(/^.api.conversations.([^/]+).(.+)$/) ?? []
    return id ? conversationRoute(id, tail, url, body) : { json: [] }
  }

  const server = http2.createSecureServer({ ...await certificate(), allowHTTP1: true })
  server.on('session', (session) => { sessions.add(session); session.on('close', () => sessions.delete(session)) })
  server.on('request', (request, response) => {
    const url = new URL(request.url, 'https://localhost'), record = { method: request.method, path: url.pathname, search: url.search, start: performance.now(), end: null, bytes: 0 }
    requests.push(record)
    const send = (status, headers, body = '') => {
      if (response.destroyed || response.stream?.destroyed) return
      record.bytes = Buffer.byteLength(body); record.end = performance.now()
      response.writeHead(status, headers); response.end(body)
    }
    if (!url.pathname.startsWith('/api/')) {
      const file = files.get(url.pathname === '/' ? '/index.html' : url.pathname)
      if (!file) return send(404, {})
      const brotli = files.get('/brotli' + url.pathname)?.body
      const zipped = !brotli && file.zipped && /gzip/.test(request.headers['accept-encoding'] ?? '')
      return send(200, { 'content-type': file.type, 'cache-control': url.pathname.startsWith('/assets/') ? 'public, max-age=31536000, immutable' : 'no-cache',
        ...(brotli || zipped ? { 'content-encoding': brotli ? 'br' : 'gzip', vary: 'Accept-Encoding' } : {}) }, brotli ?? (zipped ? file.zipped : file.body))
    }
    if (request.headers.accept === 'text/event-stream') {
      if (refuseStreams) return send(503, {})
      const stream = { conversationId: url.pathname.match(/conversations.([^/]+).events/)?.[1] ?? null, record,
        emit(type, value) { const text = `event: ${type}\ndata: ${JSON.stringify(value)}\n\n`; record.bytes += Buffer.byteLength(text); response.write(text) } }
      setTimeout(() => {
        response.writeHead(200, { 'content-type': 'text/event-stream', 'cache-control': 'no-cache' })
        response.write(': open\n\n')
        streams.add(stream)
        if (stream.conversationId && conversation(stream.conversationId)) {
          stream.emit('server-time', { now: new Date().toISOString() })
          stream.emit('history-version', { conversationId: stream.conversationId, version: `${serverId}.${changes.get(stream.conversationId) ?? 0}` })
          stream.emit('conversation-state', snapshot(conversation(stream.conversationId)))
        }
      }, think)
      response.on('close', () => { streams.delete(stream); record.end = performance.now() })
      return
    }
    const chunks = []
    request.on('data', (chunk) => chunks.push(chunk))
    request.on('end', async () => {
      const text = Buffer.concat(chunks).toString()
      const sent = text ? JSON.parse(text) : null
      const { status = 200, json } = await intercept(record, sent) ?? api(url, sent)
      const body = json === undefined ? '' : JSON.stringify(json)
      const zipped = body.length > 1024 ? gzipSync(body, { level: 5 }) : null
      setTimeout(() => send(status, { 'content-type': 'application/json', ...(zipped ? { 'content-encoding': 'gzip' } : {}) }, zipped ?? body), think)
    })
  })
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve))

  const emit = (conversationId, type, value) => {
    let sent = 0
    for (const stream of streams) if (stream.conversationId === conversationId) { stream.emit(type, value); sent++ }
    return sent
  }
  return {
    /** `handler(request, body)` runs before an API answer: it may wait, and answers itself by returning { status, json }. */
    intercept: (handler) => { intercept = handler ?? (() => undefined) },
    /** Whether event streams are refused, as by a server that is starting. */
    refuseStreams: (refused) => { refuseStreams = refused },
    origin: `https://127.0.0.1:${server.address().port}`, requests, conversations, conversation, emit,
    /** Sends the conversation's current state, as after any durable change. */
    publish: (conversationId) => { changed(conversationId); return emit(conversationId, 'conversation-state', snapshot(conversation(conversationId))) },
    openStreams: () => streams.size,
    /** Sends an event of the account's own stream (GET /api/notifications/events/v2) to every open page. */
    notify: (type, value) => { for (const stream of streams) if (stream.record.path.startsWith('/api/notifications/')) stream.emit(type, value) },
    /** A conversation's running team: `step` counts up one member's tokens and publishes it, as a team at work does. */
    team: (conversationId, size) => {
      const id = (space, n) => `${space}0000000-0000-4000-8000-${String(n).padStart(12, '0')}`, now = Date.now()
      const items = Array.from({ length: size }, (_, n) => ({ id: id('e', n), conversationId: id('f', n), handle: 'worker-' + (size - n), title: 'Check part ' + (size - n), status: 'running',
        createdAt: new Date(now - n * 1_000).toISOString(), startedAt: new Date(now - n * 1_000).toISOString(), completedAt: null, retiresAt: null, promptTokens: 1_000, completionTokens: 0,
        outputTokensPerSecond: 40, error: null, parentHandle: null, depth: 1, waitingFor: null }))
      const publish = () => { conversation(conversationId).subagents = { items: [...items], truncated: false, teamMessagesVersion: '1' }; emit(conversationId, 'conversation-state', snapshot(conversation(conversationId))) }
      publish()
      return { step: (n) => { const at = n % size; items[at] = { ...items[at], promptTokens: items[at].promptTokens + 900, completionTokens: items[at].completionTokens + 60 }; publish() } }
    },
    /** Starts a run with `content` as its message, as a turn from another device does. */
    start: (conversationId, content) => admit(conversation(conversationId), { content }).run,
    /** Streams `text` as the running run's reply: a piece of `size` characters every `interval` milliseconds. */
    async stream(conversationId, text, { size = 24, interval = 16 } = {}) {
      const run = conversation(conversationId).runs.at(-1)
      let sequence = 0
      emit(conversationId, 'assistant-reset', { conversationId, runId: run.id, sequence, text: '', reset: true, complete: false })
      for (let at = 0; at < text.length; at += size) {
        emit(conversationId, 'assistant-delta', { conversationId, runId: run.id, sequence: ++sequence, text: text.slice(at, at + size), reset: false, complete: false })
        await new Promise((resolve) => setTimeout(resolve, interval))
      }
      return run
    },
    /** Ends every connection. */
    dropConnections() { for (const session of sessions) session.destroy() },
    async close() {
      for (const session of sessions) session.destroy()
      await new Promise((resolve) => server.close(resolve))
    },
  }
}
