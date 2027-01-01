// Production App shell in isolated Chromium: code-split loading with the real
// vite.config.ts, render isolation, view-owner lifetimes and shell behavior.
// localhost-only HTTP/EventSource fixtures; no provider, no persisted data.
// Run from web/: node ../scripts/test-app-shell.mjs (nonzero on any failure).
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import { createHash } from 'node:crypto'
import { createRequire } from 'node:module'
import { EventEmitter, once } from 'node:events'
import { fileURLToPath } from 'node:url'
import { companionFixtureBody } from './companion-test-fixture.mjs'
import { attentionPage } from './attention-test-fixture.mjs'
import { conversationList } from './conversation-list-fixture.mjs'
import { fixtureStorageKey, installSessionRoutes, installFetchEventStreams } from './session-test-fixture.mjs'

const COMPOSER_SESSION_KEY = fixtureStorageKey(COMPOSER_SESSION_NAME)
const WORKSPACE_NAVIGATION_KEY = fixtureStorageKey(WORKSPACE_NAVIGATION_NAME)
import { COMPOSER_SESSION_KEY as COMPOSER_SESSION_NAME, encodeComposerSession } from '../web/src/composerSession.ts'
import { WORKSPACE_NAVIGATION_KEY as WORKSPACE_NAVIGATION_NAME } from '../web/src/workspaceNavigation.ts'
import { sectionPool } from './smoke-pool-fixture.mjs'
import { dragFiles } from './file-drag-fixture.mjs'

// The whole heading, exactly. Once the conversation's runs have loaded it also holds the last turn's timer, so an exact name
// matched only if the wait saw the heading before they arrived, which left a load-dependent race in these two waits.
const conversationTitle = (name) => new RegExp(`^${name}( (Current|Last) turn elapsed time: [\\d:]+)?$`)

// The one conversation list: a chat's row by its title, and a new chat with an agent chosen in the dialog.
const chatRow = (page, title) => page.locator('.workspace-rail .conversation-row').filter({ has: page.locator('strong', { hasText: new RegExp(`^${title}$`) }) })
const openChat = (page, title) => chatRow(page, title).click()
const startButton = (page) => page.locator('.workspace-rail').getByRole('button', { name: 'New conversation', exact: true })
/** Changes the model of the shown conversation: in a pane of the usual width it is behind the button named after the model. */
const chooseModel = async (page, model) => {
  await page.getByRole('button', { name: /^Conversation settings/ }).click()
  await page.locator('#conversation-model').selectOption(model)
  await page.getByRole('dialog', { name: 'Conversation settings' }).getByRole('button', { name: 'Done' }).click()
}
const startChat = async (page, agentName) => {
  await startButton(page).click()
  const dialog = page.getByRole('dialog', { name: 'New conversation' })
  await dialog.getByRole('radio', { name: new RegExp(`^${agentName}`) }).check()
  await dialog.getByRole('button', { name: 'Start chat', exact: true }).click()
  await dialog.waitFor({ state: 'detached' })
}

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { build, preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const output = await fs.mkdtemp(path.join(os.tmpdir(), 'harness-app-shell-'))
// The sections run concurrently (scripts/smoke-pool-fixture.mjs), each with its own context and fixture state.
const checks = [], failures = [], sections = sectionPool()
let browser, server

const uuid = (n) => `10000000-0000-4000-8000-${String(n).padStart(12, '0')}`
const agentA = uuid(1), agentB = uuid(2), agentC = uuid(3)
const alpha = uuid(11), empty = uuid(12), beta = uuid(13)
const stamp = (s) => new Date(Date.UTC(2026, 9, 1, 0, 0, s)).toISOString()
// The list is ordered by the newest turn: Alpha, then Empty, then Beta.
const lastActivity = { [alpha]: stamp(40), [empty]: stamp(30), [beta]: stamp(20) }
const conversation = (id, agentId, title) => ({ id, ownerUserId: 'fixture-user', agentId, title, lastActivityAt: lastActivity[id] ?? null,
  providerId: 'provider-a', providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, projectId: null, parentConversationId: null })
const run = (id, conversationId, status, s, error = null) => ({ id, ownerUserId: 'fixture-user', conversationId, status,
  createdAt: stamp(s), startedAt: stamp(s), completedAt: status === 'running' ? null : stamp(s + 1), error,
  promptTokens: null, completionTokens: null, totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null,
  providerMetrics: null, providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model',
  providerReasoningEffort: null })
const markdown = 'The change set is **verified**:\n\n- build passed\n- smoke passed\n\n| Check | Result |\n|---|---|\n| Unit | Passed |'
const messages = {
  [alpha]: Array.from({ length: 6 }, (_, i) => ({ id: uuid(100 + i), conversationId: alpha, runId: null, runSequence: null,
    role: i % 2 ? 'assistant' : 'user', content: i % 2 ? markdown : `Question ${i}`, createdAt: stamp(i) })),
  [empty]: [],
  [beta]: [{ id: uuid(200), conversationId: beta, runId: null, runSequence: null, role: 'user', content: 'Beta question', createdAt: stamp(1) }],
}
// A failed historical run before a later succeeded one: history, not a live alert.
const runs = {
  [alpha]: [run(uuid(300), alpha, 'failed', 2, 'Historical provider timeout'), run(uuid(301), alpha, 'succeeded', 7)],
  [empty]: [], [beta]: [],
}
// Reasoning is listed by size (includeContent=false) and its text read on demand by ID.
const reasoningRow = (n, s, content) => ({ id: uuid(n), conversationId: alpha, runId: uuid(301), runSequence: n - 600,
  content, createdAt: stamp(s) })
const reasoning = {
  [alpha]: [reasoningRow(600, 6, 'Plan the verification steps.'), reasoningRow(601, 6, 'Compare caf\u00e9 \u2192 r\u00e9sum\u00e9 \u{1F600}'),
    reasoningRow(602, 6, 'Retracted row'), reasoningRow(603, 6, 'Read after a retry.')],
}
const absentReasoning = new Set([uuid(602)])
const toolRow = (n, s, fields) => ({ id: uuid(n), ownerUserId: 'fixture-user', agentId: agentA, conversationId: alpha, runId: uuid(301),
  sequence: n - 699, runSequence: n - 690, providerCallId: `call-${n}`, providerTurnId: `turn-${n}`, providerToolName: 'exec', command: 'ls',
  stderr: '', error: null, requestedAt: stamp(s), startedAt: stamp(s), completedAt: stamp(s), ...fields })
const tools = {
  [alpha]: [toolRow(700, 7, { status: 'succeeded', exitCode: 0, stdout: 'README.md\n' + 'wide output '.repeat(40) }),
    toolRow(701, 8, { status: 'failed', exitCode: 2, stdout: '', stderr: 'ls: cannot access missing: No such file' })],
}
const callDetails = {
  [uuid(700)]: { id: uuid(700), providerToolName: 'exec', providerArgumentsJson: '{"command":"ls"}',
    providerReceivedToolName: null, providerReceivedArgumentsJson: null, providerCorrectionNote: null,
    rawPayloadRetiredAt: null },
  [uuid(701)]: { id: uuid(701), providerToolName: 'exec',
    providerArgumentsJson: '{"command":"printf café → 😀\\n","timeout_seconds":60}',
    providerReceivedToolName: 'Exec',
    providerReceivedArgumentsJson: ' { "command": "printf café → 😀\\n", "timeout_seconds": "60" } ',
    providerCorrectionNote: 'Normalized the tool name and timeout argument.', rawPayloadRetiredAt: null },
}
// The server's includeOutput=false rule: succeeded rows completed over 120 s ago carry sizes only.
const listedTool = (tool) => tool.status === 'succeeded' && Date.now() - Date.parse(tool.completedAt) > 120_000
  ? (({ stdout, stderr, ...row }) => ({ ...row, stdoutBytes: Buffer.byteLength(stdout), stderrBytes: Buffer.byteLength(stderr) }))(tool)
  : tool
const maintenance = {
  curation: { readyExplicit: 0, readyDream: 0, delayed: 0, processing: 0, failed: 2, oldestReadyAt: null, nextRetryAt: null,
    state: 'idle', completed: 1, applied: 1, alreadyRepresented: 0, notRetained: 0, headLastError: null,
    failedErrors: [{ error: 'context_unavailable', count: 2 }] },
  pageCount: 0, dreamBacklog: 0, pendingDreamPages: 0, delayedDreamPages: 0, stageOnePages: 0, stageTwoPages: 0,
  activeDreamTranscripts: 0, unprocessableDreamMessages: 0, idleHours: 8, maintenanceTimeZone: 'America/Phoenix', consolidationAssuranceDays: 30,
  consolidationTargetCatchUpDays: 7, consolidationHardCallLimit: 64, consolidationProgress: null, transcripts: [],
  dream: { status: 'failed', cutoffAt: stamp(0), conversationId: null, providerCalls: 1, callLimit: null, processedCount: 0,
    skippedCount: 0, targetRevision: null, targetPageCount: 0, databasePages: 0, databasePageLimit: null, candidateCount: 0,
    ambiguousCount: 0, chunkCount: 0, consolidationComplete: false, embeddingUnavailable: false, attempts: 1,
    lastError: 'context_unavailable', completedAt: stamp(1), lastSucceededAt: null, nextDueAt: stamp(3600) },
  consolidation: null,
}
const ledger = { revision: 2, kind: 'lead', earlier: 0, earlierDone: 0, goal: 'Ship the release', updatedAt: stamp(2), continuations: 0, maximumContinuations: 3, parts: [
  { id: 'publish', title: 'Publish them', doneWhen: null, after: ['build'], note: 'Which date?', state: 'blocked', agents: [], messages: [] },
  { id: 'build', title: 'Build the packages', doneWhen: 'All packages are signed', after: [], note: null, state: 'done', agents: ['builder1'], messages: [] }] }
const snapshot = (conversationId, extra = {}) => ({ conversationId, agentId: agentA, messages: messages[conversationId],
  runs: runs[conversationId], reasoningMessages: [], toolExecutions: [], execJobs: [], interactiveSessions: [], compactions: [],
  taskLedger: null, ledger: null, maintenanceFailures: [], ...extra })

// The server's message queue of one conversation (POST/PUT/DELETE /queue and the live state's `queuedTurns`), shared by
// the pages of a section as one server is shared by tabs and devices: every change is published to all of them.
function queueFixture(conversationId, activeRun) {
  const pages = new Set()
  const fixture = { entries: [], runs: [], messages: [], posts: [], files: new Map(), hold: null }
  fixture.snapshot = () => snapshot(conversationId, {
    runs: [...runs[conversationId].filter((listed) => !fixture.runs.some((changed) => changed.id === listed.id)), ...fixture.runs],
    messages: [...messages[conversationId], ...fixture.messages], ...(fixture.entries.length ? { queuedTurns: fixture.entries } : {}),
    ...(fixture.entries.length && fixture.hold ? { queueHold: fixture.hold } : {}) })
  fixture.publish = () => Promise.all([...pages].map((page) => page.evaluate(({ id, data }) => window.__emit(id, 'conversation-state', data),
    { id: conversationId, data: fixture.snapshot() })))
  // The run ends with no client involved: the first message becomes the next turn, the others wait behind it.
  fixture.endRun = async () => {
    const [head, ...waiting] = fixture.entries
    const ended = { ...activeRun, status: 'succeeded', completedAt: stamp(60) }, next = run(uuid(950 + fixture.runs.length), conversationId, 'running', 61)
    fixture.runs = [ended, next]
    fixture.messages = [...fixture.messages, { id: uuid(960 + fixture.messages.length), conversationId, runId: next.id, runSequence: 0, role: 'user',
      content: head.content, createdAt: stamp(61), attachments: head.attachments }]
    fixture.entries = waiting.map((entry) => ({ ...entry, runId: next.id }))
    await fixture.publish()
    return next
  }
  // The working run ends and the queue is held (`hold`: 'stopped'), or (null) a new turn works.
  fixture.setHold = async (hold) => {
    fixture.hold = hold
    fixture.runs = hold
      ? fixture.runs.map((listed) => listed.status === 'running' ? { ...listed, status: 'succeeded', completedAt: stamp(90) } : listed)
      : [...fixture.runs, run(uuid(970 + fixture.runs.length), conversationId, 'running', 95)]
    await fixture.publish()
  }
  fixture.attach = (page, state) => {
    pages.add(page)
    state.queue = async (route, request, entryId) => {
      const body = request.method() === 'DELETE' ? null : request.postDataJSON()
      const index = fixture.entries.findIndex((entry) => entry.id === entryId)
      if (entryId !== null && index < 0)
        return route.fulfill({ status: 404, json: { error: 'This queued message is no longer waiting: it was already sent, steered or deleted.', code: 'queue_entry_gone' } })
      if (entryId !== null && new URL(request.url()).searchParams.get('expectedQueueVersion') !== fixture.entries[index].queueVersion)
        return route.fulfill({ status: 409, json: { code: 'queue_entry_changed', error: 'The queued message changed.' } })
      if (request.method() === 'POST') {
        fixture.posts.push(body)
        let entry = fixture.entries.find((item) => item.requestId === body.requestId)
        if (!entry) {
          entry = { id: uuid(900 + fixture.posts.length), queueVersion: 'a'.repeat(64), requestId: body.requestId, runId: activeRun.id, content: body.content || 'Attached file(s) for review.',
            attachments: (body.attachmentIds ?? []).map((id) => fixture.files.get(id)), createdAt: stamp(40 + fixture.posts.length) }
          fixture.entries = [...fixture.entries, entry]
        }
        await route.fulfill({ status: 202, json: { disposition: 'queued', entry } })
      } else if (request.method() === 'PUT') {
        const entry = { ...fixture.entries[index], content: body.content, queueVersion: 'b'.repeat(64) }
        fixture.entries = fixture.entries.map((item) => item.id === entryId ? entry : item)
        await route.fulfill({ status: 200, json: entry })
      } else {
        const [removed] = fixture.entries.splice(index, 1)
        fixture.entries = [...fixture.entries]
        await route.fulfill({ status: 200, json: { attachmentIds: removed.attachments.map((file) => file.id) } })
      }
      await fixture.publish()
    }
  }
  return fixture
}

// Native sign-in lives on Account → Providers only (spec 9.1).
const openProviders = async (page) => {
  await page.getByRole('button', { name: 'Account', exact: true }).click()
  await page.getByRole('button', { name: /^Providers/ }).click()
}
const authenticationPlugin = (type, displayName, interactive = true) => ({ type, displayName, capabilities: 0,
  capabilityNames: interactive ? ['authentication', 'interactiveAuthentication'] : [],
  supportedPurposes: ['chat'], configurationFields: [] })
const authenticationProvider = (id, name, type) => ({ id, name, type, baseUrl: null, model: 'fixture-model',
  requestTimeoutSeconds: 120, enabled: true, displayOrder: 0, configuration: {}, embeddingDimensions: null,
  isDefaultChat: false, isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false,
  isDefaultSpeechToText: false, isDefaultTextToSpeech: false,
  isDefaultImageGeneration: false, isDefaultSkillLearning: false, credential: { configured: false, kind: 'none', username: null } })
// After a cancelled sign-in the card offers to start again and says the provider stays unavailable (spec 9.2.3, AC82).
const startAgain = (displayName) => `Start ${displayName} sign-in again`
const cancelledNotice = (displayName) => `Sign-in cancelled. ${displayName} is unavailable until a new sign-in completes.`
const nativeAccountAfter = (signIn, operation) => {
  const authenticationKey = `after${operation}Authenticated`, identifierKey = `after${operation}DisplayIdentifier`
  if (Object.hasOwn(signIn, authenticationKey)) signIn.authenticated = signIn[authenticationKey]
  if (Object.hasOwn(signIn, identifierKey)) signIn.displayIdentifier = signIn[identifierKey]
}

// Fake EventSource (events are emitted by the test) and a React DevTools hook
// counting which named components rendered in each commit (unminified build).
function pageSetup() {
  // Gate only React's queued scheduler callbacks when a race scenario asks for
  // it; network promises and discrete input events still run normally.
  const NativeMessageChannel = window.MessageChannel
  window.__holdReactScheduler = false
  window.__heldReactScheduler = []
  window.MessageChannel = class extends NativeMessageChannel {
    constructor() {
      super()
      const postMessage = this.port2.postMessage.bind(this.port2)
      this.port2.postMessage = (...args) => {
        if (window.__holdReactScheduler) window.__heldReactScheduler.push(() => postMessage(...args))
        else postMessage(...args)
      }
    }
  }
  window.__releaseReactScheduler = () => {
    window.__holdReactScheduler = false
    for (const callback of window.__heldReactScheduler.splice(0)) callback()
  }
  const sources = []
  window.__sources = sources
  window.EventSource = class extends EventTarget {
    static CONNECTING = 0; static OPEN = 1; static CLOSED = 2
    constructor(url) { super(); this.url = url; this.readyState = 1; this.onopen = null; this.onerror = null; sources.push(this)
      queueMicrotask(() => this.onopen?.(new Event('open'))) }
    close() { this.readyState = 2 }
  }
  window.__emit = (match, type, data) => {
    const source = [...sources].reverse().find((item) => item.readyState !== 2 && item.url.includes(match))
    if (!source) throw new Error('No open event source for ' + match)
    source.dispatchEvent(new MessageEvent(type, { data: typeof data === 'string' ? data : JSON.stringify(data) }))
  }
  const counts = {}
  window.__renders = counts
  const component = (tag) => tag === 0 || tag === 1 || tag === 11 || tag === 14 || tag === 15
  const name = (fiber) => { const type = fiber.type
    return typeof type === 'function' ? type.displayName || type.name : type?.displayName || type?.type?.name || type?.render?.name || '' }
  const record = (fiber) => { const key = name(fiber); if (key) counts[key] = (counts[key] ?? 0) + 1 }
  const mounted = (fiber) => { for (let item = fiber; item; item = item.sibling) { if (component(item.tag)) record(item); if (item.child) mounted(item.child) } }
  const visit = (next) => {
    const previous = next.alternate
    if (!previous) { if (component(next.tag)) record(next); if (next.child) mounted(next.child); return }
    if (component(next.tag) && (next.flags & 1)) record(next)
    if (next.child !== previous.child) for (let child = next.child; child; child = child.sibling) visit(child)
  }
  window.__REACT_DEVTOOLS_GLOBAL_HOOK__ = { supportsFiber: true, isDisabled: false, renderers: new Map(), inject: () => 1,
    onScheduleFiberRoot() {}, onCommitFiberUnmount() {}, onPostCommitFiberRoot() {}, checkDCE() {},
    onCommitFiberRoot(_id, fiberRoot) { const current = fiberRoot.current
      if (!current.alternate) { if (current.child) mounted(current.child) }
      else if (current.child !== current.alternate.child) for (let child = current.child; child; child = child.sibling) visit(child) } }
}

// Waits (up to 5 s) for something this process observes, such as a request reaching its route handler: the page can
// show an action's effect before the handler that records its request has run.
async function eventually(predicate) {
  for (let attempt = 0; attempt < 100 && !predicate(); attempt++) await new Promise((resolve) => setTimeout(resolve, 50))
  assert.ok(predicate())
}

async function check(name, action) {
  try { await action(); checks.push(name) } catch (error) { failures.push({ name, error: error.stack ?? String(error) }) }
}

try {
  // Unminified so component names are observable; chunking is the real config.
  await build({ root: root + '/web', configFile: root + '/web/vite.config.ts', logLevel: 'error',
    build: { outDir: output, emptyOutDir: true, minify: false } })
  server = await preview({ root: root + '/web', configFile: root + '/web/vite.config.ts', build: { outDir: output },
    preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const lazyChunk = /\/assets\/(xterm|SettingsPanel|CronJobsView|HelpView|SkillLibraryView|MemoryWikiPanel|SkillModeSettings|CodingViews)-/
  const indexHtml = await fs.readFile(path.join(output, 'index.html'), 'utf8')
  const bindingsOnly = process.env.HARNESS_TEST_SHELL_SCOPE === 'bindings'

  async function open({ agents = [{ id: agentA, ownerUserId: 'fixture-user', name: 'Alpha agent', systemPrompt: '' },
    { id: agentB, ownerUserId: 'fixture-user', name: 'Beta agent', systemPrompt: '' }], viewport = { width: 1400, height: 1000 },
  storage = null, clock = false, providers = [], plugins = null, deviceSignIn = null, providerSignIns = null, channels = null, touch = false, userAgent } = {}) {
    const context = await browser.newContext({ viewport, locale: 'en-US', hasTouch: touch, userAgent })
    const page = await context.newPage(); page.setDefaultTimeout(15000)
    const state = { requests: [], errors: [], hold: new Map(), abort: new Set(), maintenanceFails: false, requeued: 0,
      reasoningFails: false, failed: [], callDetailsFails: false, callDetailsOverrides: new Map(), authenticationEvents: new EventEmitter(), providersFail: false,
      wikiPages: {}, wikiPaged: new Set(), created: [] }
    page.on('pageerror', (error) => state.errors.push(error.message))
    page.on('requestfailed', (request) => state.failed.push({ path: new URL(request.url()).pathname, error: request.failure()?.errorText }))
    if (clock) await page.clock.install()
    await page.addInitScript(installFetchEventStreams)
    await page.addInitScript(pageSetup)
    if (storage) await page.addInitScript((entries) => { for (const [key, value] of entries) sessionStorage.setItem(key, value) }, storage)
    await page.route('**/*', async (route) => {
      const request = route.request(), url = new URL(request.url()), p = url.pathname
      if (url.origin !== origin) { state.errors.push('External request ' + url.origin); return route.abort() }
      state.requests.push({ method: request.method(), path: p, search: url.search })
      const callMatch = /^\/api\/tool-executions\/([^/]+)\/call$/.exec(p)
      const callResponse = callMatch ? state.callDetailsFails
        ? { value: { error: 'Controlled call details failure' }, status: 503 }
        : { value: state.callDetailsOverrides.get(callMatch[1]) ?? callDetails[callMatch[1]], status: 200 }
        : null // Capture a held read's response before fixture state changes.
      const participantRead = channels && /\/voice\/participants$/.test(p)
        ? structuredClone(channels.voice.status === 'connected' ? channels.roster : { context: null }) : null
      // The fixture's registry answers both reads: what an account consumes, and the shared catalog Settings manages.
      const providersResponse = (p === '/api/providers' || p === '/api/admin/providers') && request.method() === 'GET'
        ? { value: state.providersFail ? { error: 'Controlled registry refresh failure' }
          : p === '/api/providers'
            ? JSON.parse(JSON.stringify(providers)).map((item) => ({ ...item, scope: 'instance' }))
            : { providers: JSON.parse(JSON.stringify(providers)), unavailableDefaultRoles: [] },
          status: state.providersFail ? 503 : 200 }
        : null
      const accountProvidersResponse = p === '/api/account/providers' || /^\/api\/account\/providers\/[^/]+\/refresh$/.test(p)
        ? state.providersFail ? { value: { error: 'Controlled registry refresh failure' }, status: 503 }
          : { status: 200, value: { kinds: (plugins ?? []).filter((plugin) => ['codex', 'claude-code'].includes(plugin.type)).map((plugin) => {
            const account = providerSignIns?.[plugin.type] ?? (plugin.type === 'codex' ? deviceSignIn : null)
            const signedIn = Boolean(account?.authenticated ?? account?.complete)
            return { kind: plugin.type, displayName: plugin.displayName, models: [],
              configurations: providers.filter((provider) => provider.type === plugin.type).map((provider) => ({ id: provider.id, name: provider.name, model: provider.model,
                requestTimeoutSeconds: provider.requestTimeoutSeconds, enabled: provider.enabled, displayOrder: provider.displayOrder, configuration: {}, isPersonalDefaultChat: false })),
              status: { state: signedIn ? 'signed_in' : 'sign_in_required', accountType: null, displayIdentifier: signedIn ? account.displayIdentifier ?? `${plugin.type}@example.invalid` : null,
                planType: null, refreshFailed: false, verifiedAt: null } }
          }), defaultChat: { personalProviderId: null, instanceDefault: null, options: [] } } }
        : null
      const authenticationMatch = /^\/api\/provider-plugins\/([^/]+)\/authentication(?:\/login(?:\/([^/]+)(?:\/(code))?)?)?$/.exec(p)
      const signIn = authenticationMatch
        ? providerSignIns?.[authenticationMatch[1]] ?? (authenticationMatch[1] === 'codex' ? deviceSignIn : null)
        : null
      let authenticationResponse = null
      if (signIn) {
        const [, type, loginId, codeAction] = authenticationMatch
        const expiresAt = signIn.expiresAt ?? new Date(Date.now() + 600_000).toISOString()
        if (p.endsWith('/authentication')) {
          signIn.accountReads = (signIn.accountReads ?? 0) + 1
          authenticationResponse = { value: {
          authenticated: signIn.authenticated ?? signIn.complete, accountType: null,
          displayIdentifier: (signIn.authenticated ?? signIn.complete) ? signIn.displayIdentifier ?? `${type}@example.invalid` : null, planType: null },
        status: signIn.accountStatus ?? 200 }
        } else if (!loginId) {
          signIn.starts = (signIn.starts ?? 0) + 1
          authenticationResponse = { value: { loginId: 'login-1',
            flowKind: Object.hasOwn(signIn, 'flowKind') ? signIn.flowKind : 'deviceCode',
            verificationUrl: `https://verify.example.invalid/${type}`, userCode: Object.hasOwn(signIn, 'challengeUserCode') ? signIn.challengeUserCode
              : signIn.flowKind === 'browserAuthorizationCode' ? null : signIn.userCode ?? 'ABCD-1234',
            expiresAt, maxWaitSeconds: 0, pollIntervalSeconds: 1 }, status: signIn.startStatus ?? 201 }
        } else if (codeAction) {
          signIn.codeSubmissions = (signIn.codeSubmissions ?? 0) + 1
          const code = request.postDataJSON().authorizationCode
          signIn.codeLiteralMatched = code === signIn.expectedCode
          signIn.codeLiteralLength = code.length
          if (signIn.codeCompletion === 'succeeded' && (signIn.codeStatus ?? 200) === 200) signIn.authenticated = signIn.complete = true
          if ((signIn.codeStatus ?? 200) === 200 && ['succeeded', 'failed'].includes(signIn.codeCompletion)
            || signIn.codeStatus === 410 && ['cancelled', 'expired'].includes(signIn.codeCompletion)) nativeAccountAfter(signIn, 'Code')
          const codeExpiresAt = signIn.codeExpiresAt ?? expiresAt
          authenticationResponse = { value: signIn.codeStatus === 410
            ? { status: signIn.codeCompletion ?? 'cancelled', expiresAt: codeExpiresAt }
            : { status: signIn.codeCompletion ?? 'pending', expiresAt: codeExpiresAt, error: null }, status: signIn.codeStatus ?? 200 }
        } else if (request.method() === 'DELETE') {
          signIn.cancellations = (signIn.cancellations ?? 0) + 1
          if ((signIn.cancelStatus ?? 200) === 200 || signIn.cancelStatus === 410) nativeAccountAfter(signIn, 'Cancel')
          authenticationResponse = { value: signIn.cancelStatus === 410 && !signIn.invalidExpiredCancellation
            ? { status: 'expired', expiresAt } : { status: signIn.cancelResult ?? 'cancelled' }, status: signIn.cancelStatus ?? 200 }
        } else {
          signIn.polls++
          const pollStatus = signIn.pollStatus ?? (signIn.complete ? 'succeeded' : 'pending'), pollExpiresAt = signIn.pollExpiresAt ?? expiresAt
          if ((signIn.pollHttpStatus ?? 200) === 200 && ['succeeded', 'failed'].includes(pollStatus)
            || signIn.pollHttpStatus === 410 && ['cancelled', 'expired'].includes(pollStatus)) nativeAccountAfter(signIn, 'Poll')
          authenticationResponse = { value: signIn.pollHttpStatus === 410 ? { status: pollStatus, expiresAt: pollExpiresAt }
            : { status: pollStatus, expiresAt: pollExpiresAt, error: signIn.pollError ?? null }, status: signIn.pollHttpStatus ?? 200 }
        }
      }
      for (const [pattern, gate] of state.hold) if (pattern.test(p)) await gate
      for (const pattern of state.abort) if (pattern.test(p)) return route.abort()
      if (!p.startsWith('/api/')) return route.continue()
      const json = (value, status = 200) => route.fulfill({ status, json: value })
      if (callResponse) return json(callResponse.value, callResponse.status)
        .catch(() => {}) // A closed row or a conversation switch can abort a held read.
      if (providersResponse) return json(providersResponse.value, providersResponse.status)
        .catch(() => {}) // An old account/editor read can be cancelled before its snapshot is delivered.
      if (accountProvidersResponse) return json(accountProvidersResponse.value, accountProvidersResponse.status).catch(() => {}) // An aborted read.
      if (authenticationResponse) {
        await json(authenticationResponse.value, authenticationResponse.status)
          .catch(() => {}) // Plugin switches abort their outstanding account/poll reads.
        state.authenticationEvents.emit(`${request.method()} ${p}`)
        return
      }
      // Messages close in meaning: none for "nothing", and the answer may be held back or fail.
      if (p === '/api/conversations/message-search/related') {
        if (state.relatedGate) await state.relatedGate
        if (state.relatedFails) return json({ error: 'Controlled related failure' }, 503)
        const text = url.searchParams.get('q')
        return json(/nothing/.test(text) ? [] : [[971, 'The trip plan: «flights», then the hotel'], [972, 'Where do we stay in Lisbon?']].map(([number, snippet]) => ({
          conversationId: beta, agentId: agentB, agentName: 'Beta agent', title: 'Beta conversation', projectId: null,
          messageId: uuid(number), role: number === 971 ? 'assistant' : 'user', createdAt: stamp(6), snippet })))
      }
      const conversationMatch = /^\/api\/conversations\/([^/]+)\/(.+)$/.exec(p)
      if (conversationMatch) {
        const [, id, tail] = conversationMatch
        if (channels && tail === 'provider-selection' && request.method() === 'PUT') {
          const body = request.postDataJSON()
          channels.chatModels[id] = body.model
          channels.bindings = channels.bindings.map(binding => binding.conversationId === id
            ? { ...binding, providerId: body.providerId, selectedModel: body.model, reasoningEffort: body.reasoningEffort } : binding)
          return json({ ...conversation(id, agentA, 'Alpha conversation'), providerId: body.providerId,
            selectedModel: body.model, reasoningEffort: body.reasoningEffort })
        }
        // Whole histories: every window reaches the first run.
        if (tail === 'history-window') return json({ fromRunId: null })
        if (tail === 'messages') return json(messages[id] ?? [])
        if (tail === 'runs') return json(runs[id] ?? [])
        if (tail === 'compactions') return json([])
        if (tail === 'reasoning-messages') return json(url.searchParams.get('includeContent') === 'false'
          ? (reasoning[id] ?? []).map(({ content, ...row }) => ({ ...row, contentBytes: Buffer.byteLength(content) }))
          : reasoning[id] ?? [])
        if (tail === 'reasoning-messages/content') {
          if (state.reasoningFails) return json({ error: 'Controlled reasoning failure' }, 503)
          const ids = new Set(url.searchParams.get('ids').split(','))
          // The page may abort a held read (conversation switch); fulfilling it then fails harmlessly.
          return json((reasoning[id] ?? []).filter((row) => ids.has(row.id) && !absentReasoning.has(row.id))
            .map(({ id, content }) => ({ id, content }))).catch(() => {})
        }
        if (tail === 'tool-executions') return json((tools[id] ?? []).map(url.searchParams.get('includeOutput') === 'false' ? listedTool : (tool) => tool))
        if (tail === 'tool-executions/output') {
          const ids = new Set(url.searchParams.get('ids').split(','))
          return json((tools[id] ?? []).filter((tool) => ids.has(tool.id)).map(({ id, stdout, stderr }) => ({ id, stdout, stderr })))
        }
        if (['exec-jobs', 'attachments'].includes(tail) && request.method() === 'GET') return json([])
        if (tail === 'attachments') return route.fulfill({ status: 201,
          headers: { Location: `/api/conversations/${id}/attachments/${uuid(500)}` },
          json: { id: uuid(500), fileName: 'pasted.txt', mediaType: 'text/plain', kind: 'file', previewable: false,
            byteLength: 5, sha256: createHash('sha256').update('hello').digest('hex'),
            workspacePath: `inbox/${uuid(500)}/pasted.txt`, createdAt: stamp(9) } })
        if (tail === 'execution-scopes') return json({ selectionRequired: false, scopes: [] })
        if (tail === 'context-estimate') return json({ contextMaximum: 262144, promptTokens: 100, currentPromptTokens: 100,
          candidateMessageTokens: 0, availableTokens: 262044 })
        if (tail === 'turns') return json({ error: 'Turn fixture rejects' }, 503)
        // The conversation's server-side queue: a section that tests it supplies one (queueFixture).
        const queueRoute = /^queue(?:\/([^/]+))?$/.exec(tail)
        if (queueRoute) return state.queue ? state.queue(route, request, queueRoute[1] ?? null) : json({ error: 'Queue fixture rejects' }, 503)
        if (/^attachments\/[^/]+$/.test(tail) && request.method() === 'DELETE' && state.queue) return route.fulfill({ status: 204 })
        if (tail === 'context-reset') return json({ status: 'reset' })
        if (tail === 'branch' && state.branch) return state.branch(id, request.postDataJSON(), json)
        if (tail === 'pending-wake') return json({ wake: state.pendingWake ?? null })
        if (tail === `pending-wake/${state.pendingWake?.id}` && request.method() === 'DELETE') {
          if (state.rejectWakeCancellation) return json({ error: 'Timer cancellation fixture rejected' }, 409)
          state.cancelledWake = state.pendingWake.id
          state.pendingWake = null
          return route.fulfill({ status: 204 })
        }
        if (tail === 'context-injections') {
          if (state.contextInjectionsFail) return json({ error: 'Controlled injection failure' }, 503)
          const page = state.contextInjections ?? { injections: [], inputSpans: [], nextSequence: null }
          const after = Number(url.searchParams.get('after') ?? 0)
          return json({ ...page, injections: page.injections.filter((row) => row.sequence > after) })
        }
        return json({ error: 'Unexpected conversation route ' + tail }, 404)
      }
      // Message search (the rail's box): one message of the other agent's conversation holds the word "itinerary".
      if (p === '/api/conversations/message-search') return json('itinerary'.startsWith((url.searchParams.get('q') ?? '').trim().toLowerCase())
        ? [{ conversationId: beta, agentId: agentB, agentName: 'Beta agent', title: 'Beta conversation', projectId: null,
            messageId: uuid(970), role: 'assistant', createdAt: stamp(5), snippet: 'Here is the «itinerary» for Lisbon' }] : [])
      // Title search across every agent (the rail's box and Go to): the fixture's three titled conversations.
      if (p === '/api/conversations/search') {
        const text = (url.searchParams.get('q') ?? '').toLowerCase()
        return json([[alpha, agentA, 'Alpha agent', 'Alpha conversation'], [empty, agentA, 'Alpha agent', 'Empty conversation'], [beta, agentB, 'Beta agent', 'Beta conversation']]
          .filter(([, , , title]) => title.toLowerCase().includes(text))
          .map(([id, agentId, agentName, title]) => ({ id, agentId, agentName, title, projectId: null, lastActivityAt: null })))
      }
      if (p === '/api/agents' && request.method() === 'GET') return json(agents)
      if (p === '/api/agents' && request.method() === 'POST') {
        const created = { id: agentC, ownerUserId: 'fixture-user', ...request.postDataJSON() }
        agents = [...agents, created]
        return json(created, 201)
      }
      const agentMatch = /^\/api\/agents\/([^/]+)$/.exec(p)
      if (agentMatch && request.method() === 'PUT') {
        if (state.agentWriteFails) return json({ error: 'Controlled agent save failure' }, 503)
        agents = agents.map((agent) => agent.id === agentMatch[1] ? { ...agent, ...request.postDataJSON() } : agent)
        return json(agents.find((agent) => agent.id === agentMatch[1]))
      }
      if (agentMatch && request.method() === 'DELETE') {
        if (state.agentWriteFails) return json({ error: 'Controlled agent delete failure' }, 503)
        agents = agents.filter((agent) => agent.id !== agentMatch[1])
        return route.fulfill({ status: 204 })
      }
      if (p === '/api/conversations') {
        const listed = conversationList(url, (state.conversations ?? [conversation(alpha, agentA, 'Alpha conversation'), conversation(empty, agentA, 'Empty conversation'),
          conversation(beta, agentB, 'Beta conversation')]).concat(state.created).filter((value) => agents.some((agent) => agent.id === value.agentId))
          .map(value => channels?.chatModels[value.id] ? { ...value, selectedModel: channels.chatModels[value.id] } : value))
        // A read answered late still carries what the list was when it was asked.
        if (!url.searchParams.has('ids')) await state.listGate
        return json(listed)
      }
      const creation = /^\/api\/agents\/([^/]+)\/conversations$/.exec(p)
      if (creation && request.method() === 'POST') {
        const created = { ...conversation(uuid(20 + state.created.length), creation[1], request.postDataJSON().title), lastActivityAt: stamp(60 + state.created.length) }
        state.created.push(created)
        messages[created.id] = []; runs[created.id] = []
        return json(created, 201)
      }
      if (/\/memory-wiki\/maintenance$/.test(p)) return state.maintenanceFails ? json({ error: 'Controlled status failure' }, 503) : json(maintenance)
      const wikiDirectory = /^\/api\/agents\/([^/]+)\/memory-wiki\/directory$/.exec(p)
      if (wikiDirectory) {
        const listed = state.wikiPages[wikiDirectory[1]] ?? []
        // A paged agent's directory shows one page at a time.
        if (!state.wikiPaged.has(wikiDirectory[1])) return json({ pages: listed, hasMore: false, nextCursor: null })
        return url.searchParams.has('after') ? json({ pages: listed.slice(1), hasMore: false, nextCursor: null })
          : json({ pages: listed.slice(0, 1), hasMore: true, nextCursor: 'later-page' })
      }
      const wikiArticle = /^\/api\/agents\/([^/]+)\/memory-wiki\/pages\/([^/]+)$/.exec(p)
      const wikiPage = wikiArticle && state.wikiPages[wikiArticle[1]]?.find((item) => item.id === wikiArticle[2])
      if (wikiPage) return json({ ...wikiPage, markdown: `${wikiPage.title} body` })
      if (/\/memory-wiki\/pages\/[^/]+\/links$/.test(p)) return json({ error: 'Link inspection unavailable' }, 503)
      if (/\/memory-wiki\/curation\/retry$/.test(p)) { state.requeued++; state.maintenanceFails = true; return json({ requeued: 2, remainingFailed: 0 }) }
      if (/\/memory-index$/.test(p)) return json({ pending: 0, running: 0, retrying: 0, quarantined: 0, maxAttempts: 8, failures: [] })
      if (/\/memory-wiki\/edits$/.test(p)) return json({ edits: [] })
      if (/\/memory-wiki\/changes$/.test(p)) return json({ changes: [] })
      if (p === '/api/providers' && request.method() === 'POST') return json(null)
      if (p === '/api/providers/provider-a/deletion-preview') return json({ providerId: 'provider-a', providerName: 'Fixture provider',
        conversationCount: 2, defaultRoles: [], activeWork: false, replacementProviderId: 'provider-b',
        replacementProviderName: 'Replacement provider', replacementModel: 'replacement-model', blocker: null })
      if (p === '/api/providers/provider-a' && request.method() === 'DELETE') return route.fulfill({ status: 204 })
      if (p === '/api/provider-plugins') return json(plugins ?? [{ type: 'codex', displayName: 'Codex', capabilities: 0, capabilityNames: [],
        supportedPurposes: ['chat'], configurationFields: [] }])
      if (p === '/api/providers/provider-a/models' && state.catalogOffline) return json({ error: 'Catalog temporarily offline' }, 503)
      if (p === '/api/providers/provider-a/models') return json({ providerId: 'provider-a', providerType: 'codex', availability: 'available',
        error: null, models: (channels ? ['fixture-model', 'secondary-model'] : ['fixture-model']).map(id => ({ id, name: null, displayName: null, description: null, contextMaximum: 262144,
          supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault: id === 'fixture-model' })) })
      if (p === '/api/health/live') return json({ status: 'live' })
      if (p === '/api/health/ready') return state.databaseDown
        ? json({ error: 'The database is unavailable.', status: 'not_ready', database: 'unavailable' }, 503)
        : json({ status: 'ready', database: 'ready' })
      if (p === '/api/me') return json({ id: 'fixture-user', displayName: 'Fixture user' })
      // A new installation: no provider is chosen for new conversations (Program.cs GET /api/provider/status).
      if (p === '/api/provider/status' && state.noChatProvider)
        return json({ error: 'No provider is set up for new conversations yet.', code: 'no_chat_provider' }, 503)
      if (p === '/api/provider/status') return json({ provider: 'Fixture', model: 'fixture-model', status: state.catalogOffline ? 'unavailable' : 'reachable', contextMaximum: 262144,
        contextCapabilityStatus: 'available', compatibilityStatus: 'compatible', reservedCompletionTokens: 4096, exactPromptCountingStatus: 'not_probed' })
      if (p === '/api/settings') return json({ reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600,
        interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000,
        compactionEnableThinking: false, taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50,
        compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 })
      if (channels) {
        if (p === '/api/channel-plugins') return json(channels.plugins)
        if (p === '/api/projects') return json([])
        if (p === '/api/channel-accounts' && request.method() === 'POST') {
          const created = { ...channels.accounts[0], id: uuid(806), ...request.postDataJSON(), enabled: false,
            authenticationState: 'unconfigured', revision: 1, bindingCount: 0 }
          channels.accounts.push(created)
          return json(created, 201)
        }
        if (p === '/api/channel-accounts') return json(channels.accounts)
        const account = channels.accounts.find((item) => p.startsWith(`/api/channel-accounts/${item.id}/`))
        if (account && p === `/api/channel-accounts/${account.id}/directory`) {
          channels.directoryReads++
          return json({ scopeId: url.searchParams.get('scopeId'), observedAt: stamp(2), channels: channels.directory }).catch(() => {})
        }
        if (account && p === `/api/channel-accounts/${account.id}/directory/users`) {
          const query = url.searchParams.get('query') ?? '', prefix = query.toLowerCase()
          channels.memberReads.push({ scopeId: url.searchParams.get('scopeId'), query, channelId: url.searchParams.get('channelId') })
          return json({ scopeId: url.searchParams.get('scopeId'), query, observedAt: stamp(2), matchPolicy: 'prefix',
            users: channels.users.filter(user => [user.username, user.displayName, user.nickname]
              .some(name => typeof name === 'string' && name.toLowerCase().startsWith(prefix))).slice(0, 25) }).catch(() => {})
        }
        if (account && p.endsWith('/authentication')) {
          channels.authReads++
          return json({ accountId: account.id, authenticated: account.authenticationState === 'authenticated', state: account.authenticationState,
            displayName: null, enabled: account.enabled, revision: account.revision })
        }
        if (account && p.endsWith('/runtime')) return json({ accountId: account.id, status: 'ready', botId: null,
          botDisplayName: 'Fixture bot', lastError: null, connectedAt: null, updatedAt: null,
          pendingInbound: 0, failedInbound: 0, queuedOutbound: 0, failedOutbound: 0, indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 })
        if (p === '/api/channel-bindings' && request.method() === 'GET') return json(channels.bindings)
        const access = /^\/api\/channel-bindings\/([^/]+)\/allowed-users$/.exec(p)
        if (access && request.method() === 'PUT') {
          const body = request.postDataJSON(), binding = channels.bindings.find(item => item.id === access[1])
          channels.accessWrites.push({ bindingId: access[1], body })
          if (channels.accessConflict || body.expectedRevision !== binding.revision)
            return json({ error: 'Binding revision conflict. Refresh before changing access.' }, 409)
          if (Object.keys(body).sort().join(',') !== 'allowedUsers,expectedRevision')
            return json({ error: 'Access writes may only contain the ACL and its expected revision.' }, 400)
          const saved = { ...binding, revision: binding.revision + 1,
            allowedUsers: body.allowedUsers.map((user, index) => ({ ...user,
              id: binding.allowedUsers.find(old => old.nativeUserId === user.nativeUserId)?.id ?? uuid(850 + index),
              createdAt: stamp(0), updatedAt: stamp(1) })) }
          channels.bindings = channels.bindings.map(item => item.id === saved.id ? saved : item)
          return json(saved)
        }
        if (p.endsWith('/voice/activity')) return json({ activity: [], limit: 40, retentionDays: 30, pauses: { spokenInParts: 0, withAudiblePause: 0, audibleMs: 300 } }).catch(() => {})
        // A binding's channel name: the Text room's is known, every other binding's account is offline with none known.
        const named = /^\/api\/channel-bindings\/([^/]+)\/channel-name$/.exec(p)
        if (named && request.method() === 'GET') { channels.nameReads++; return json(channels.channelNames[named[1]] ?? { name: null, observedAt: null, state: 'offline' }) }
        if (participantRead) return json(participantRead).catch(() => {})
        const match = /^\/api\/channel-bindings(?:\/([^/]+)(?:\/(voice)(?:\/(join|leave))?)?)?$/.exec(p)
        if (match && request.method() === 'GET' && match[2]) { channels.voiceReads++; return json(channels.voice) }
        if (match && request.method() === 'POST' && match[3]) {
          const joined = match[3] === 'join', binding = channels.bindings.find(item => item.id === match[1])
          const moved = joined && channels.voice.status === 'otherAdministrator'
          channels.voice = { status: joined ? 'connected' : 'disconnected', scopeId: joined ? binding.nativeScopeId : null,
            conversationId: joined ? binding.nativeConversationId : null, joinedAt: joined ? stamp(1) : null,
            participants: joined ? channels.roster.context?.participants.map(({ displayName, ...user }) => user) ?? [] : [],
            mediaReady: joined, mediaState: joined ? 'duplexReady' : 'disconnected', canListen: joined, canSpeak: joined, movedFromAnotherAdministrator: false }
          return json({ ...channels.voice, movedFromAnotherAdministrator: moved })
        }
        if (match && request.method() === 'DELETE') {
          channels.bindings = channels.bindings.filter((binding) => binding.id !== match[1])
          return route.fulfill({ status: 204 })
        }
        if (match && ['POST', 'PUT'].includes(request.method())) {
          const body = request.postDataJSON(), previous = channels.bindings.find((binding) => binding.id === match[1]) ?? channels.bindings[0]
          const owner = channels.accounts.find(item => item.id === body.accountId)
          if (match[1] && body.expectedRevision !== previous.revision)
            return json({ error: 'Channel binding changed since it was loaded. Refresh and try again.' }, 409)
          channels.writes.push({ method: request.method(), body })
          const saved = { ...previous, ...body, id: match[1] ?? uuid(805), accountName: owner.name,
            agentName: agents.find(agent => agent.id === body.agentId)?.name, selectedModel: body.model,
            revision: request.method() === 'POST' ? 0 : body.expectedRevision + 1,
            allowedUsers: body.allowedUsers.map((user, index) => ({ ...user, id: uuid(850 + index), createdAt: stamp(0), updatedAt: stamp(0) })) }
          if (match[1]) channels.bindings = channels.bindings.map(binding => binding.id === saved.id ? saved : binding)
          else channels.bindings.push(saved)
          return json(saved, request.method() === 'POST' ? 201 : 200)
        }
      }
      if (['/api/channel-plugins', '/api/channel-accounts', '/api/channel-bindings', '/api/projects'].includes(p)) return json([])
      if (p === '/api/push/configuration') return json({ available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true })
      if (p === '/api/notifications/state/v2') return json(attentionPage(url))
      if (p === '/api/https') return json({ supported: false, configured: false, state: 'unavailable', hostname: null })
      if (p === '/api/storage') return json({ error: 'Outside this fixture.' }, 503)
      if (p === '/api/skills/settings') return json({ mode: 'shadow' })
      if (p === '/api/skills') return json({ skills: [], hasMore: false, nextCursor: null })
      if (p === '/api/skills/mining') return json({ pending: 0, completed: 0, failed: 0, stale: 0, calls: 0, promptTokens: 0,
        completionTokens: 0, unknownUsageCalls: 0, lastFailure: null })
      // The node controls, for a Harness with no devices.
      const companion = companionFixtureBody(p, request.method())
      if (companion) return json(companion)
      return json({ error: 'Outside this fixture' }, 404)
    })
    await installSessionRoutes(page)
    const gate = (pattern) => { let release; const promise = new Promise((resolve) => { release = resolve }); state.hold.set(pattern, promise)
      return () => { state.hold.delete(pattern); release() } }
    const counts = () => page.evaluate(() => ({ ...window.__renders }))
    const delta = (before, after) => Object.fromEntries(Object.keys(after).map((key) => [key, after[key] - (before[key] ?? 0)]).filter(([, n]) => n))
    const requested = (pattern) => state.requests.filter((request) => pattern.test(request.path + request.search))
    return { context, page, state, gate, counts, delta, requested }
  }

  if (!bindingsOnly) {
  sections.add(async () => {
    const { context, page, state, gate, counts, delta, requested } = await open()
    await page.goto(origin)
    await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)

    await check('first load preloads and requests no code-split view or terminal code', async () => {
      assert.doesNotMatch(indexHtml, lazyChunk)
      assert.deepEqual(requested(lazyChunk).map((request) => request.path), [])
      const initial = requested(/^\/assets\/.+\.(js|css)$/)
      assert.ok(initial.length > 0)
      for (const request of initial) {
        const text = await fs.readFile(path.join(output, request.path), 'utf8')
        // xterm's helper textarea class appears in both its code and stylesheet.
        assert.doesNotMatch(text, /xterm-helper-textarea/, `${request.path} carries the terminal library`)
      }
    })

    await check('speaker headings give each message a keyboard navigation point below the conversation title', async () => {
      for (const role of ['assistant', 'user']) {
        const article = page.locator(`article[data-role="${role}"]`).first()
        const heading = article.getByRole('heading', { level: 3 }).first()
        await heading.waitFor()
        const name = (await heading.textContent()).trim()
        assert.equal(await heading.getAttribute('aria-label'), `${name}, ${await article.locator('time').innerText()}`)
      }
    })

    await check('historical run failures are rendered without live alert roles', async () => {
      await page.locator('.run-failure').first().waitFor()
      assert.equal(await page.locator('[data-transcript-history] [role="alert"]').count(), 0)
      assert.equal(await page.locator('.run-failure[role]').count(), 0)
    })

    await check('tool groups start collapsed and older succeeded output is listed by size', async () => {
      assert.deepEqual(requested(/tool-executions/).map((request) => request.path + request.search),
        [`/api/conversations/${alpha}/tool-executions?includeOutput=false`])
      assert.equal(await page.evaluate((alpha) => window.__sources.filter((source) => source.url.includes(alpha))
        .every((source) => {
          const url = new URL(source.url, window.location.origin)
          return url.pathname.endsWith('/events') && url.searchParams.get('includeOutput') === 'false'
        }), alpha), true)
      const failed = page.locator('[data-transcript-history] .tool-group-error')
      assert.equal(await failed.locator('details').first().evaluate((element) => element.open), false)
      assert.equal(await failed.getByText('ls: cannot access missing: No such file').isVisible(), false)
      const succeeded = page.locator('[data-transcript-history] .tool-group:not(.tool-group-error)')
      assert.equal(await succeeded.locator('details').first().evaluate((element) => element.open), false)
      assert.equal(await succeeded.locator('pre').count(), 0)
    })

    await check('opening a succeeded tool reads its output once and re-renders only that tool', async () => {
      const group = page.locator('[data-transcript-history] .tool-group:not(.tool-group-error)')
      await group.locator('summary').first().click()
      await page.waitForFunction(() => document.querySelector('[data-transcript-history] .tool-group:not(.tool-group-error) .tool-bubble'))
      const renders = await counts()
      await group.locator('.tool-bubble > details > summary').click()
      await group.locator('pre', { hasText: 'README.md' }).waitFor()
      const rendered = delta(renders, await counts())
      // Unrelated owner state (context estimate, timers) may render ChatWorkspace; the transcript must not.
      for (const name of ['ChatTranscript', 'TranscriptMessage', 'TranscriptReasoning', 'Markdown'])
        assert.equal(rendered[name] ?? 0, 0, `${name} rendered when one tool output loaded: ${JSON.stringify(rendered)}`)
      await group.locator('.tool-bubble > details > summary').click()
      await group.locator('.tool-bubble > details > summary').click()
      await group.locator('pre', { hasText: 'README.md' }).waitFor()
      assert.deepEqual(requested(/tool-executions\/output/).map((request) => request.search), [`?ids=${uuid(700)}`])
      await group.locator('summary').first().click()
      // The toggle event and its render are queued tasks: let them finish inside this check.
      for (let i = 0; i < 2; i++) await page.evaluate(() => new Promise((resolve) => requestAnimationFrame(() => setTimeout(resolve))))
    })

    await check('reasoning history lists sizes only and reads no text until a row opens', async () => {
      assert.deepEqual(requested(/reasoning-messages/).map((request) => request.path + request.search),
        [`/api/conversations/${alpha}/reasoning-messages?includeContent=false`])
      const rows = page.locator('[data-transcript-history] .reasoning-bubble')
      assert.deepEqual(await rows.locator('summary').allTextContents(),
        ['Reasoning 28 B', 'Reasoning 31 B', 'Reasoning 13 B', 'Reasoning 19 B'])
      assert.equal(await rows.locator('details[open]').count(), 0)
      assert.equal(await rows.locator('.plain-message-body').count(), 0)
    })

    await check('opening a reasoning row reads its text once and re-renders only that row', async () => {
      const row = page.locator('[data-transcript-history] .reasoning-bubble').nth(0)
      const renders = await counts()
      await row.locator('summary').click()
      await row.locator('.plain-message-body').filter({ hasText: 'Plan the verification steps.' }).waitFor()
      const rendered = delta(renders, await counts())
      for (const name of ['ChatTranscript', 'ToolGroupBubble', 'TranscriptMessage', 'Markdown'])
        assert.equal(rendered[name] ?? 0, 0, `${name} rendered when one reasoning row loaded: ${JSON.stringify(rendered)}`)
      assert.equal(await row.getAttribute('aria-busy'), null)
      await row.locator('summary').focus()
      await page.keyboard.press('Enter')
      await page.waitForFunction(() => !document.querySelector('[data-transcript-history] .reasoning-bubble details').open)
      await page.keyboard.press('Enter')
      await row.locator('.plain-message-body').waitFor()
      assert.deepEqual(requested(/reasoning-messages\/content/).map((request) => request.search), [`?ids=${uuid(600)}`])
    })

    await check('a failed reasoning read offers a retry that loads the text', async () => {
      const row = page.locator('[data-transcript-history] .reasoning-bubble').nth(3)
      state.reasoningFails = true
      await row.locator('summary').click()
      await row.getByText('Could not load this reasoning (Controlled reasoning failure).').waitFor()
      state.reasoningFails = false
      await row.getByRole('button', { name: 'Retry loading reasoning' }).click()
      await row.locator('.plain-message-body').filter({ hasText: 'Read after a retry.' }).waitFor()
      assert.deepEqual(requested(/reasoning-messages\/content/).slice(1).map((request) => request.search), [`?ids=${uuid(603)}`, `?ids=${uuid(603)}`])
    })

    await check('the display gear follows Skills and controls tool groups without disabling individual disclosure', async () => {
      const gear = page.getByRole('button', { name: 'Conversation display options' })
      const skill = page.getByRole('button', { name: 'Attach a skill' })
      assert.ok((await skill.boundingBox()).x < (await gear.boundingBox()).x)
      assert.equal(await page.getByRole('checkbox', { name: 'Expand Tools' }).count(), 0)
      await gear.click()
      const panel = page.getByRole('dialog', { name: 'Conversation display options' })
      const tools = panel.getByRole('checkbox', { name: 'Expand Tools' })
      const failed = page.locator('[data-transcript-history] .tool-group-error > details')
      await tools.check()
      await failed.locator('pre', { hasText: 'ls: cannot access missing' }).waitFor()
      await tools.uncheck()
      await page.waitForFunction(() => !document.querySelector('.tool-group-error > details')?.open)
      await page.keyboard.press('Escape')
      assert.equal(await gear.evaluate(button => document.activeElement === button), true)
      assert.equal(await panel.count(), 0)
      await gear.press('Enter')
      await tools.focus()
      await page.keyboard.press('Tab')
      assert.equal(await panel.count(), 0)
      assert.equal(await gear.evaluate(button => !button.parentElement.contains(document.activeElement)), true)
      await failed.locator(':scope > summary').click()
      await failed.locator('pre', { hasText: 'ls: cannot access missing' }).waitFor()
      await failed.locator(':scope > summary').click()
      await page.waitForFunction(() => !document.querySelector('.tool-group-error > details')?.open)
      await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => setTimeout(resolve))))
    })

    await check('Expand Reasoning reads the unread visible rows in one batch; absent rows say so', async () => {
      const rows = page.locator('[data-transcript-history] .reasoning-bubble')
      const before = requested(/reasoning-messages\/content/).length
      await page.getByRole('button', { name: 'Conversation display options' }).click()
      const renders = await counts()
      await page.getByRole('checkbox', { name: 'Expand Reasoning' }).check()
      await rows.nth(1).locator('.plain-message-body').filter({ hasText: 'Compare caf\u00e9 \u2192 r\u00e9sum\u00e9 \u{1F600}' }).waitFor()
      await rows.nth(2).getByText('This reasoning is no longer available.').waitFor()
      const reads = requested(/reasoning-messages\/content/).slice(before)
      assert.equal(reads.length, 1)
      assert.deepEqual(new URLSearchParams(reads[0].search).get('ids').split(',').sort(), [uuid(601), uuid(602)])
      assert.equal(await rows.locator('details[open]').count(), 4)
      // Only reasoning rows render: tool groups and messages are memoized on unchanged props.
      const rendered = delta(renders, await counts())
      for (const name of ['ToolGroupBubble', 'ToolBubble', 'TranscriptMessage', 'Markdown', 'ConversationRail'])
        assert.equal(rendered[name] ?? 0, 0, `${name} rendered on reasoning expansion: ${JSON.stringify(rendered)}`)
      assert.ok(rendered.TranscriptReasoning >= 4, JSON.stringify(rendered))
      await page.getByRole('checkbox', { name: 'Expand Reasoning' }).uncheck()
      await page.keyboard.press('Escape')
      await page.waitForFunction(() => document.querySelectorAll('[data-transcript-history] .reasoning-bubble details[open]').length === 0)
    })

    await check('switching conversations aborts a pending reasoning read', async () => {
      // A new conversation lifecycle starts with an empty cache.
      await page.getByRole('button', { name: 'Empty conversation' }).click()
      await page.getByText('No messages yet.').waitFor()
      await page.getByRole('button', { name: 'Alpha conversation' }).click()
      await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
      const release = gate(/reasoning-messages\/content$/)
      const before = requested(/reasoning-messages\/content/).length
      await page.locator('[data-transcript-history] .reasoning-bubble summary').nth(1).click()
      await page.locator('[data-transcript-history] .reasoning-bubble[aria-busy="true"]').getByText('Loading reasoning\u2026').waitFor()
      // The row shows its loading state as the read starts; the read is counted once it reaches the fixture.
      await eventually(() => requested(/reasoning-messages\/content/).length > before)
      assert.equal(requested(/reasoning-messages\/content/).length, before + 1)
      const aborted = page.waitForEvent('requestfailed', { predicate: (request) => new URL(request.url()).pathname.endsWith('/reasoning-messages/content') })
      await page.getByRole('button', { name: 'Empty conversation' }).click()
      await page.getByText('No messages yet.').waitFor()
      // The abort reaches this process on its own schedule, not with the page's empty state: wait for it.
      await aborted
      release()
      await page.waitForTimeout(200)
      assert.deepEqual(state.failed.filter((failure) => failure.path.endsWith('/reasoning-messages/content')),
        [{ path: `/api/conversations/${alpha}/reasoning-messages/content`, error: 'net::ERR_ABORTED' }])
      await page.getByRole('button', { name: 'Alpha conversation' }).click()
      await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
    })

    await check('conversation selection controls expose their full values on hover', async () => {
      assert.equal(await page.locator('#conversation-provider').getAttribute('title'), 'Fixture provider')
      assert.equal(await page.locator('#conversation-model').getAttribute('title'), 'fixture-model')
      assert.equal(await page.locator('#conversation-thinking').getAttribute('title'), 'Provider default')
    })

    await check('composer typing re-renders no transcript row or markdown', async () => {
      const before = await counts()
      await page.locator('#message').pressSequentially('isolated draft', { delay: 5 })
      const rendered = delta(before, await counts())
      assert.equal(await page.locator('#message').inputValue(), 'isolated draft')
      for (const name of ['Markdown', 'TranscriptMessage', 'ChatTranscript', 'ConversationRail', 'ChatLiveTail'])
        assert.equal(rendered[name] ?? 0, 0, `${name} rendered while typing: ${JSON.stringify(rendered)}`)
      assert.ok((rendered.ChatComposer ?? 0) >= 'isolated draft'.length, JSON.stringify(rendered))
      await page.locator('#message').fill('')
    })

    await check('streaming deltas re-render only the live tail; one markdown parse per delta', async () => {
      await page.evaluate(({ alpha, data }) => window.__emit(alpha, 'conversation-state', data), { alpha, data: snapshot(alpha, { ledger }) })
      await page.getByRole('button', { name: /^Task Ledger/ }).click()
      await page.getByRole('region', { name: 'Task Ledger' }).getByText('Which date?').waitFor()
      await page.waitForTimeout(800) // let the draft's debounced context estimate settle first
      const before = await counts()
      const deltas = 8
      for (let i = 0; i < deltas; i++) {
        await page.evaluate(({ alpha, i }) => window.__emit(alpha, 'assistant-delta', { conversationId: alpha, runId: 'live-run',
          sequence: i, text: i ? ` token ${i}` : 'Streaming **reply**', reset: i === 0, complete: false }), { alpha, i })
        await page.waitForFunction((n) => document.querySelector('.partial-assistant')?.textContent?.includes(n ? `token ${n}` : 'Streaming'), i)
      }
      const rendered = delta(before, await counts())
      assert.equal(rendered.Markdown, deltas, JSON.stringify(rendered))
      assert.ok((before.TaskLedgerPanel ?? 0) > 0, JSON.stringify(before))
      for (const name of ['App', 'TranscriptMessage', 'ChatTranscript', 'ConversationRail', 'ChatComposer', 'TaskLedgerPanel', 'TaskLedgerBody'])
        assert.equal(rendered[name] ?? 0, 0, `${name} rendered while streaming: ${JSON.stringify(rendered)}`)
      await page.evaluate(({ alpha, data }) => window.__emit(alpha, 'conversation-state', data), { alpha, data: snapshot(alpha) })
      await page.locator('.task-ledger').waitFor({ state: 'detached' })
    })

    await check('a conversation switch reads execution scopes once; empty history disables context actions', async () => {
      const before = requested(/execution-scopes/).length
      const alphaBefore = requested(new RegExp(`${alpha}/execution-scopes`)).length
      await page.getByRole('button', { name: 'Empty conversation' }).click()
      await page.getByText('No messages yet.').waitFor()
      await page.waitForTimeout(300)
      assert.deepEqual(requested(/execution-scopes/).slice(before).map((request) => request.path), [`/api/conversations/${empty}/execution-scopes`])
      assert.equal(await page.getByRole('button', { name: 'Clear context' }).isDisabled(), true)
      assert.equal(await page.getByRole('button', { name: 'Compact' }).isDisabled(), true)
      await page.getByRole('button', { name: 'Alpha conversation' }).click()
      await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
      await page.waitForTimeout(300)
      assert.equal(requested(new RegExp(`${alpha}/execution-scopes`)).length, alphaBefore + 1) // the return
      assert.equal(await page.getByRole('button', { name: 'Compact' }).isDisabled(), false)
    })

    await check('pasting files into the composer uploads them through the attachment uploader', async () => {
      await page.locator('#message').evaluate((element) => {
        const data = new DataTransfer(); data.items.add(new File(['hello'], 'pasted.txt', { type: 'text/plain' }))
        element.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }))
      })
      await page.getByRole('list', { name: 'Files ready to send' }).getByText('pasted.txt').waitFor()
      assert.equal(state.requests.filter((request) => request.method === 'POST' && request.path === `/api/conversations/${alpha}/attachments`).length, 1)
      assert.equal(await page.locator('#message').inputValue(), '')
    })

    await check('a skip link moves keyboard focus past the transcript to the composer', async () => {
      await page.locator('body').evaluate((body) => { body.tabIndex = -1; body.focus(); body.removeAttribute('tabindex') })
      await page.keyboard.press('Tab')
      assert.equal(await page.evaluate(() => document.activeElement?.textContent), 'Skip to workspace')
      await page.keyboard.press('Tab')
      assert.equal(await page.evaluate(() => document.activeElement?.textContent), 'Skip to message composer')
      await page.keyboard.press('Enter')
      assert.equal(await page.evaluate(() => document.activeElement?.id), 'message')
    })

    await check('the status menu labels the workspace default provider as such', async () => {
      assert.equal(await page.locator('.status-list dt').filter({ hasText: /^Default provider$/ }).count(), 1)
      assert.equal(await page.locator('.status-list dt').filter({ hasText: /^Default model$/ }).count(), 1)
      assert.equal(await page.locator('.status-provider').getAttribute('title'), 'Default provider')
    })

    await check('the status menu closes on Escape and returns focus to its summary', async () => {
      await page.locator('.system-status > summary').click()
      assert.equal(await page.locator('.system-status').evaluate((element) => element.open), true)
      await page.keyboard.press('Escape')
      assert.equal(await page.locator('.system-status').evaluate((element) => element.open), false)
      assert.equal(await page.evaluate(() => document.activeElement?.tagName), 'SUMMARY')
    })

    await check('Memory Wiki loads its view chunk on first use and keeps worded maintenance status', async () => {
      await page.getByRole('button', { name: 'Memory Wiki', exact: true }).click()
      await page.getByRole('heading', { name: 'Memory Wiki' }).waitFor()
      assert.ok(requested(/\/assets\/MemoryWikiPanel-/).length >= 1)
      await page.getByText('No Wiki pages yet.').waitFor()
      await page.getByRole('heading', { name: 'This agent has no Wiki pages yet' }).waitFor()
      assert.equal(await page.getByRole('button', { name: /Previous topics|Next topics/ }).count(), 0, 'no paging for an empty directory')
      const directoryReads = requested(/memory-wiki\/directory/).length
      await page.getByRole('button', { name: 'Refresh pages', exact: true }).click()
      await page.waitForFunction(() => !document.querySelector('.wiki-topic-navigator[aria-busy="true"]'))
      assert.equal(requested(/memory-wiki\/directory/).length, directoryReads + 1)
      // The rail row counts what needs the owner (2 failed requests and the failed Dream run) and opens the status page.
      const statusRow = page.getByRole('button', { name: /^Memory status/ })
      assert.match(await statusRow.textContent(), /3 items need attention/)
      await statusRow.click()
      const status = page.getByRole('region', { name: 'Memory status' })
      await status.getByRole('heading', { name: 'Memory status' }).waitFor()
      await status.getByText('The latest run failed: provider could not measure or admit the context.', { exact: false }).waitFor()
      assert.equal(await status.getByText('context_unavailable', { exact: false }).count(), 0)
      assert.equal(await statusRow.getAttribute('aria-current'), 'true')
    })

    await check('a curation requeue acknowledgement survives a failing status refresh', async () => {
      await page.getByRole('button', { name: 'Requeue failed curation requests (2)' }).click()
      await page.getByText(/Requeue acknowledged for 2 requests/).waitFor()
      await page.getByRole('heading', { name: 'Memory status is unavailable' }).waitFor() // the refresh after settling failed
      assert.match(await page.getByRole('button', { name: /^Memory status/ }).textContent(), /Unavailable/)
      assert.equal(state.requeued, 1)
      assert.equal(await page.getByText(/Requeue acknowledged for 2 requests/).count(), 1)
    })

    await check('Settings shows a loading fallback while its chunk loads, then one Connections region', async () => {
      const release = gate(/\/assets\/SettingsPanel-/)
      await page.getByRole('button', { name: 'Settings', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Loading Settings…' }).waitFor()
      release()
      await page.getByRole('heading', { name: 'Settings', exact: true }).waitFor()
      await page.getByRole('heading', { name: 'Managed HTTPS' }).waitFor()
      assert.equal(await page.getByRole('region', { name: 'Connections' }).count(), 1)
    })

    await check('provider draft controls are disabled while an admitted save is pending', async () => {
      await page.getByRole('button', { name: 'Add provider', exact: true }).click()
      await page.locator('#provider-name').fill('Pending provider')
      await page.locator('#provider-model').fill('pending-model')
      const release = gate(/^\/api\/providers$/)
      await page.getByRole('button', { name: 'Save provider' }).click()
      await page.waitForFunction(() => document.querySelector('form[aria-labelledby="provider-form-title"] button[type="submit"]')?.textContent === 'Saving…')
      const enabled = await page.locator('form[aria-labelledby="provider-form-title"]').evaluate((form) =>
        [...form.querySelectorAll('input, select')].filter((control) => !control.disabled).map((control) => control.id || control.getAttribute('aria-label')))
      release()
      assert.deepEqual(enabled, [])
      await page.locator('form[aria-labelledby="provider-form-title"]').waitFor({ state: 'detached' })
    })

    await check('a failed view chunk is contained to that view and the shell keeps working', async () => {
      state.abort.add(/\/assets\/HelpView-/)
      await page.getByRole('button', { name: 'Help', exact: true }).click()
      await page.getByRole('alert').filter({ hasText: 'Help is unavailable' }).waitFor()
      assert.equal(await page.getByRole('button', { name: 'Reload Harness' }).count(), 1)
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
      state.abort.clear()
    })

    await check('Cron and Skill Library load their own chunks on first use', async () => {
      await page.getByRole('button', { name: 'Cron', exact: true }).click()
      await page.locator('[data-view="cron"]').waitFor()
      assert.ok(requested(/\/assets\/CronJobsView-/).length >= 1)
      await page.getByRole('button', { name: 'Skill Library', exact: true }).click()
      await page.locator('[data-view="skill-library"]').waitFor()
      assert.ok(requested(/\/assets\/SkillLibraryView-/).length >= 1)
    })

    await check('switching views does not re-send the unchanged conversation context estimate', async () => {
      await page.waitForTimeout(800)
      const estimates = () => requested(/context-estimate$/).length
      const before = estimates()
      for (const view of ['Settings', 'Chat', 'Memory Wiki', 'Chat', 'Settings', 'Chat']) {
        await page.getByRole('button', { name: view, exact: true }).click()
        if (view === 'Chat') await page.locator('[data-transcript-key]').first().waitFor()
        else await page.getByRole('heading', { name: view }).first().waitFor()
        await page.waitForTimeout(700)
      }
      assert.equal(estimates() - before, 0)
    })

    await check('the list opens the chats of every agent while independent editor browsing preserves Chat and drafts', async () => {
      const alphaReads = requested(new RegExp(`/api/conversations/${alpha}/messages`)).length
      const listReads = requested(/^\/api\/conversations(\?|$)/).length
      await page.getByRole('button', { name: 'Agents', exact: true }).click()
      await page.getByRole('button', { name: /^Beta agent/ }).click()
      await page.waitForFunction(() => document.querySelector('#edit-agent-name')?.value === 'Beta agent')
      await page.locator('#edit-agent-prompt').fill('Unsent editor draft')
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      assert.equal(requested(/^\/api\/conversations(\?|$)/).length, listReads)
      assert.equal(requested(new RegExp(`/api/conversations/${alpha}/messages`)).length, alphaReads)
      // No mode switch and no agent choice: the chats of both agents, each naming its agent.
      assert.equal(await page.getByRole('combobox', { name: 'Agent', exact: true }).count(), 0)
      assert.deepEqual((await page.locator('.workspace-rail .conversation-row .agent-list-copy').allTextContents()).map((text) => text.replace(/ · .*$/, '')),
        ['Alpha conversationAlpha agent', 'Empty conversationAlpha agent', 'Beta conversationBeta agent'])
      assert.equal(await chatRow(page, 'Alpha conversation').getAttribute('aria-current'), 'true')
      await openChat(page, 'Beta conversation')
      await page.getByRole('heading', { name: 'Beta conversation' }).waitFor()
      await page.locator('[data-transcript-key]').first().waitFor()
      assert.ok(requested(new RegExp(`/api/conversations/${beta}/messages`)).length >= 1)
      const betaReads = requested(new RegExp(`/api/conversations/${beta}/messages`)).length
      await page.locator('#message').fill('Beta Chat draft')
      // The open chat's own row changes nothing.
      await openChat(page, 'Beta conversation')
      assert.equal(await page.getByRole('heading', { name: 'Beta conversation' }).count(), 1)
      assert.equal(await page.locator('#message').inputValue(), 'Beta Chat draft')
      assert.equal(requested(new RegExp(`/api/conversations/${beta}/messages`)).length, betaReads)
      await page.getByRole('button', { name: 'Agents', exact: true }).click()
      assert.equal(await page.locator('#edit-agent-prompt').inputValue(), 'Unsent editor draft')
      await page.getByRole('button', { name: /^Alpha agent/ }).click()
      // The edited Beta draft is not discarded silently (owner decision, 2026-10-28): the switch asks first.
      const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      await discard.getByRole('button', { name: 'Discard', exact: true }).click()
      await discard.waitFor({ state: 'detached' })
      await page.waitForFunction(() => document.querySelector('#edit-agent-name')?.value === 'Alpha agent')
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await page.getByRole('heading', { name: 'Beta conversation' }).waitFor()
      assert.equal(await page.locator('#message').inputValue(), 'Beta Chat draft')
    })

    await check('browser history moves between views and a reload reopens the routed view', async () => {
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await page.getByRole('button', { name: 'Cron', exact: true }).click()
      await page.locator('[data-view="cron"]').waitFor()
      assert.equal(new URL(page.url()).hash, '#/cron')
      await page.goBack()
      await page.locator('[data-view="chat"]').waitFor()
      assert.equal(new URL(page.url()).hash, '#/chat')
      await page.goForward()
      await page.locator('[data-view="cron"]').waitFor()
      // (Help's chunk failed earlier in this session; Cron's is loaded.)
      // An in-page fragment (skip link target) is not a route and keeps the view.
      await page.locator('body').evaluate((body) => { body.tabIndex = -1; body.focus(); body.removeAttribute('tabindex') })
      // The deferred view-change recovery must respect this newer focus
      // choice even if its frame arrives before Tab.
      await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => setTimeout(resolve, 0))))
      await page.keyboard.press('Tab')
      assert.equal(await page.evaluate(() => document.activeElement?.textContent), 'Skip to workspace')
      await page.keyboard.press('Enter')
      // page.url() follows the browser's navigation events, which can arrive after the key press resolves: wait for them.
      await page.waitForURL((url) => url.hash === '#workspace')
      await page.goBack()
      assert.equal(await page.locator('[data-view="cron"]').count(), 1)
      await page.reload()
      await page.locator('[data-view="cron"]').waitFor()
    })

    await check('no page errors in the shell session', async () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state, requested, gate } = await open()
    await page.goto(origin)
    await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
    await check('live snapshot reasoning text is shown without a read and survives a later listing', async () => {
      const live = { ...reasoning[alpha][1], content: 'Live snapshot reasoning text.' }
      await page.evaluate(({ alpha, data }) => window.__emit(alpha, 'conversation-state', data), { alpha, data: snapshot(alpha, { reasoningMessages: [live] }) })
      const row = page.locator('[data-transcript-history] .reasoning-bubble').nth(1)
      await row.locator('summary').filter({ hasText: 'Reasoning 29 B' }).waitFor()
      await row.locator('summary').click()
      await row.locator('.plain-message-body').filter({ hasText: 'Live snapshot reasoning text.' }).waitFor()
      // A later snapshot without that row (older than its 50-row bound) keeps the known text.
      await page.evaluate(({ alpha, data }) => window.__emit(alpha, 'conversation-state', data), { alpha, data: snapshot(alpha) })
      await page.waitForTimeout(100)
      assert.equal(await row.locator('.plain-message-body').textContent(), 'Live snapshot reasoning text.')
      assert.equal(requested(/reasoning-messages\/content/).length, 0)
    })

    await check('the interactive terminal library and stylesheet load only when a terminal is opened', async () => {
      const live = run(uuid(302), alpha, 'running', 8)
      const session = { sessionId: uuid(600), agentId: agentA, runId: live.id, command: 'bash', status: 'running', exitCode: null,
        outputBytes: 0, rows: 24, columns: 80, startedAt: stamp(8), completedAt: null, error: null }
      await page.evaluate(({ alpha, data }) => window.__emit(alpha, 'conversation-state', data), { alpha,
        data: snapshot(alpha, { runs: [...runs[alpha], live], interactiveSessions: [session] }) })
      assert.equal(requested(/\/assets\/xterm-/).length, 0)
      await page.getByRole('button', { name: /open inspector$/ }).click()
      await page.getByRole('article', { name: 'Interactive terminal 1' }).getByRole('button', { name: 'Show live terminal' }).click()
      await page.waitForFunction(() => document.querySelector('.xterm'))
      assert.ok(requested(/\/assets\/xterm-.*\.js$/).length >= 1)
      assert.ok(requested(/\/assets\/xterm-.*\.css$/).length >= 1)
      await page.getByRole('article', { name: 'Interactive terminal 1' }).getByRole('button', { name: 'Hide live terminal' }).click()
      await page.evaluate(({ alpha, data }) => window.__emit(alpha, 'conversation-state', data), { alpha, data: snapshot(alpha) })
    })

    await check('no page errors in the terminal session', async () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state, gate, requested } = await open()
    state.pendingWake = { id: uuid(952), wakeAt: new Date(Date.now() + 3_600_000).toISOString(), reason: 'Waiting on a check' }
    state.rejectWakeCancellation = true
    await page.goto(origin)
    await check('a rejected timer cancellation stays visible after refresh and only retries on request', async () => {
      const cancel = page.locator('.pending-wake button')
      const failure = page.getByRole('alert').filter({ hasText: 'Timer cancellation fixture rejected' })
      const hold = gate(/\/pending-wake\//)
      try {
        await cancel.click()
        await page.getByRole('button', { name: 'Cancelling…' }).waitFor()
        assert.equal(await cancel.isDisabled(), true)
      } finally { hold() }
      await failure.waitFor()
      await cancel.waitFor()
      assert.equal(await failure.isVisible(), true)
      assert.equal(requested(/\/pending-wake\//).length, 1)
      state.rejectWakeCancellation = false
      await cancel.click()
      await cancel.waitFor({ state: 'detached' })
      assert.equal(await failure.count(), 0)
      assert.equal(state.cancelledWake, uuid(952))
      assert.equal(requested(/\/pending-wake\//).length, 2)
    })
    await context.close()
  })

  // Branch (docs/context.md "Branch"): a new chat from any settled message, with a person's text as its draft.
  sections.add(async () => {
    const { context, page, state, gate } = await open()
    const requests = [], working = run(uuid(302), alpha, 'running', 50)
    state.branch = (id, body, json) => {
      requests.push({ id, ...body })
      if (requests.length === 1) return json({ error: 'Branch fixture rejects' }, 503)
      const at = messages[id].findIndex((message) => message.id === body.messageId), message = messages[id][at], reply = message.role === 'assistant'
      const branch = { ...conversation(uuid(40 + requests.length), agentA, reply ? 'Alpha conversation (branch 2)' : 'Alpha conversation (branch)'),
        lastActivityAt: stamp(60 + requests.length), branchedFrom: { id, title: 'Alpha conversation' } }
      state.created.push(branch)
      messages[branch.id] = messages[id].slice(0, reply ? at + 1 : at).map((item, index) => ({ ...item, id: uuid(500 + requests.length * 10 + index), conversationId: branch.id }))
      runs[branch.id] = []
      return json({ conversation: branch, draft: reply ? null : { content: message.content, skillIds: [] } }, 201)
    }
    const title = (name) => page.getByRole('heading', { name: conversationTitle(name) }).waitFor()
    await page.goto(origin)
    await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
    await check('Branch at a person\'s message opens a chat with what came before it and its text as the draft; a retry asks for the same branch', async () => {
      const button = page.getByRole('button', { name: 'Branch from this message', exact: true })
      assert.equal(await button.count(), 3)
      await button.nth(1).focus()
      await page.keyboard.press('Enter')
      await page.getByRole('alert').filter({ hasText: 'Branch fixture rejects' }).waitFor()
      assert.equal(await button.nth(1).evaluate((element) => element === document.activeElement), true)
      const hold = gate(/\/branch$/)
      try {
        await page.keyboard.press('Enter')
        // One at a time: neither this button nor another asks again while the branch is made.
        const busy = page.getByRole('button', { name: 'Branching…', exact: true })
        await busy.waitFor()
        await page.keyboard.press('Enter')
        await button.first().click()
      } finally { hold() }
      await title('Alpha conversation \\(branch\\)')
      assert.deepEqual(requests.map((request) => [request.id, request.messageId]), [[alpha, uuid(102)], [alpha, uuid(102)]])
      assert.equal(requests[0].requestId, requests[1].requestId)
      assert.equal(await page.getByLabel('New user message').inputValue(), 'Question 2')
      await page.waitForFunction(() => document.querySelectorAll('[data-transcript-key]').length === 2)
    })
    await check('the branch links to its original, where every message still is', async () => {
      await page.getByText('Branched from').getByRole('button', { name: 'Alpha conversation', exact: true }).click()
      await title('Alpha conversation')
      await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
      assert.equal(await page.getByLabel('New user message').inputValue(), '')
      assert.equal(await page.getByText('Branched from').count(), 0)
    })
    await check('Branch at a reply keeps it and starts with an empty composer; a working turn offers none', async () => {
      const reply = page.getByRole('button', { name: 'Branch from this reply', exact: true })
      await page.evaluate(({ id, data }) => window.__emit(id, 'conversation-state', data), { id: alpha, data: snapshot(alpha, {
        runs: [...runs[alpha], working], messages: [...messages[alpha],
          { id: uuid(106), conversationId: alpha, runId: working.id, runSequence: 0, role: 'user', content: 'Working on it', createdAt: stamp(50) }] }) })
      await page.getByText('Working on it', { exact: true }).waitFor()
      assert.equal(await page.getByRole('button', { name: 'Branch from this message', exact: true }).count(), 3)
      await reply.nth(1).click()
      await title('Alpha conversation \\(branch 2\\)')
      assert.equal(requests[2].messageId, uuid(103))
      assert.equal(await page.getByLabel('New user message').inputValue(), '')
      assert.equal(await page.getByLabel('New user message').evaluate((element) => element === document.activeElement), true)
      await page.waitForFunction(() => document.querySelectorAll('[data-transcript-key]').length === 4)
    })
    await check('no page errors in the branch session', async () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // yield_until: the conversation resumes by itself; Chat says until when and why, and lets the user cancel the timer.
  sections.add(async () => {
    const { context, page, state } = await open()
    state.pendingWake = { id: uuid(951), wakeAt: new Date(Date.now() + 2 * 3_600_000).toISOString(), reason: 'Check the deployment.' }
    await page.goto(origin)
    await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
    await check('a conversation waiting on a timer says until when and why; Cancel, by keyboard, removes the timer and the notice', async () => {
      const notice = page.locator('.run-status.pending-wake')
      await notice.waitFor()
      assert.match(await notice.textContent(), /^Paused until .*\d{1,2}:\d{2}.* · Check the deployment\.Cancel$/)
      assert.equal(await notice.getAttribute('role'), 'status')
      // One line beside its button, at the width of the transcript.
      assert.ok((await notice.boundingBox()).height < 48)
      const cancel = notice.getByRole('button', { name: 'Cancel', exact: true })
      await cancel.focus()
      await page.keyboard.press('Enter')
      await notice.waitFor({ state: 'detached' })
      assert.equal(state.cancelledWake, uuid(951))
      assert.equal(state.requests.filter((request) => request.method === 'DELETE' && /\/pending-wake\//.test(request.path)).length, 1)
    })
    await check('no page errors in the timer session', async () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // Appearance (theme.ts, public/theme-boot.js): Dark is the default whatever the OS prefers; System follows the OS live;
  // every choice is kept in this browser and is on the page from its first frame after a reload.
  sections.add(async () => {
    const { context, page, state } = await open()
    const look = () => page.evaluate(() => ({ theme: document.documentElement.dataset.theme, scheme: getComputedStyle(document.documentElement).colorScheme,
      chrome: document.querySelector('meta[name="theme-color"]').content, meta: document.querySelector('meta[name="color-scheme"]').content,
      stored: localStorage.getItem('harness:theme'), firstFrame: window.__firstFrameTheme }))
    const dark = { theme: 'dark', scheme: 'dark', chrome: '#09100f', meta: 'dark' }, light = { theme: 'light', scheme: 'light', chrome: '#e9eeed', meta: 'light' }
    // What the first frame is painted with: requestAnimationFrame callbacks run before a frame is produced.
    await page.addInitScript(() => { requestAnimationFrame(() => { window.__firstFrameTheme = document.documentElement.dataset.theme ?? null }) })
    const theme = () => page.getByRole('group', { name: 'Theme' })
    const pressed = async () => theme().locator('button[aria-pressed="true"]').allTextContents()
    const reload = async () => { await page.reload(); await theme().waitFor() }
    await page.emulateMedia({ colorScheme: 'light' })
    await page.goto(origin + '/#/account')
    await theme().waitFor()
    await check('Appearance offers Dark, Light and System; with nothing stored it is Dark from the first frame, even on a light device', async () => {
      assert.deepEqual(await theme().getByRole('button').allTextContents(), ['Dark', 'Light', 'System'])
      assert.deepEqual(await pressed(), ['Dark'])
      assert.deepEqual(await look(), { ...dark, stored: null, firstFrame: 'dark' })
      await page.emulateMedia({ colorScheme: 'dark' })
      await page.emulateMedia({ colorScheme: 'light' })
      assert.deepEqual(await look(), { ...dark, stored: null, firstFrame: 'dark' })
    })
    await check('System follows emulateMedia both ways, live, and is kept across a reload', async () => {
      await theme().getByRole('button', { name: 'System' }).click()
      assert.deepEqual(await look(), { ...light, stored: 'system', firstFrame: 'dark' })
      await page.getByText(/Follows this device’s setting \(now light\)/).waitFor()
      await page.emulateMedia({ colorScheme: 'dark' })
      await page.waitForFunction(() => document.documentElement.dataset.theme === 'dark')
      assert.deepEqual(await look(), { ...dark, stored: 'system', firstFrame: 'dark' })
      await page.getByText(/Follows this device’s setting \(now dark\)/).waitFor()
      await page.emulateMedia({ colorScheme: 'light' })
      await page.waitForFunction(() => document.documentElement.dataset.theme === 'light')
      assert.deepEqual(await look(), { ...light, stored: 'system', firstFrame: 'dark' })
      await reload()
      assert.deepEqual(await look(), { ...light, stored: 'system', firstFrame: 'light' })
      assert.deepEqual(await pressed(), ['System'])
    })
    await check('Light overrides a dark device, is kept and applies from the first frame after a reload', async () => {
      await page.emulateMedia({ colorScheme: 'dark' })
      await page.waitForFunction(() => document.documentElement.dataset.theme === 'dark')
      await theme().getByRole('button', { name: 'Light' }).click()
      assert.deepEqual(await look(), { ...light, stored: 'light', firstFrame: 'light' })
      await reload()
      assert.deepEqual(await look(), { ...light, stored: 'light', firstFrame: 'light' })
      assert.deepEqual(await pressed(), ['Light'])
      // The light canvas and text, not the dark ones, are what the page shows.
      const colours = await page.evaluate(() => [getComputedStyle(document.body).color, getComputedStyle(document.documentElement).backgroundColor])
      assert.deepEqual(colours, ['rgb(15, 25, 24)', 'rgb(233, 238, 237)'])
    })
    await check('Dark again removes the stored choice and overrides a light device, from the first frame after a reload', async () => {
      await page.emulateMedia({ colorScheme: 'light' })
      await theme().getByRole('button', { name: 'Dark' }).click()
      assert.deepEqual(await look(), { ...dark, stored: null, firstFrame: 'light' })
      await reload()
      assert.deepEqual(await look(), { ...dark, stored: null, firstFrame: 'dark' })
      assert.deepEqual(await pressed(), ['Dark'])
      const colours = await page.evaluate(() => [getComputedStyle(document.body).color, getComputedStyle(document.documentElement).backgroundColor])
      assert.deepEqual(colours, ['rgb(237, 242, 241)', 'rgb(9, 12, 13)'])
    })
    await check('no page errors in the appearance session', async () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  sections.add(async () => {
    const fixtureProvider = { id: 'provider-a', name: 'Fixture provider', type: 'codex', baseUrl: null, model: 'fixture-model',
      requestTimeoutSeconds: 120, enabled: true, displayOrder: 0, isDefaultChat: false, isDefaultCompaction: false,
      isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false, isDefaultTextToSpeech: false,
      embeddingDimensions: null, configuration: {}, credential: { configured: false, kind: 'none', username: null } }
    const { context, page, state, requested } = await open({ providers: [fixtureProvider] })
    const dialogs = []
    page.on('dialog', (dialog) => { dialogs.push(dialog.message()); void dialog.dismiss() })
    const writes = (method, pattern) => state.requests.filter((request) => request.method === method && pattern.test(request.path + request.search))
    await page.goto(origin)
    await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)

    await check('clearing model context is confirmed inline before any request', async () => {
      const clear = page.getByRole('button', { name: 'Clear context', exact: true })
      await clear.click()
      const confirm = page.getByRole('button', { name: 'Confirm clear', exact: true })
      await confirm.waitFor()
      assert.equal(await confirm.evaluate((element) => element === document.activeElement), true)
      await page.getByRole('status').filter({ hasText: 'the next message starts with no prior conversation context' }).waitFor()
      assert.equal(writes('POST', /context-reset$/).length, 0)
      // The armed state is Cancel and Confirm on one line: no paragraph, no taller composer.
      const armed = page.locator('.confirm-action[data-armed]')
      assert.deepEqual((await armed.locator('button').allTextContents()), ['Cancel', 'Confirm'])
      assert.ok((await armed.boundingBox()).height < 48, 'the armed control stays one line')
      assert.match(await confirm.getAttribute('title'), /next message starts with no prior conversation context/)
      await confirm.click()
      await page.waitForFunction(() => document.querySelector('.manual-compaction')?.textContent === 'Clear context')
      assert.equal(writes('POST', /context-reset$/).length, 1)
    })

    await check('Show Injections reads nothing until on, then shows each injection at its message and everything else separately', async () => {
      const gear = page.getByRole('button', { name: 'Conversation display options' })
      await gear.click()
      const toggle = page.getByRole('checkbox', { name: 'Show Injections', exact: true })
      assert.equal(await toggle.isChecked(), false)
      assert.equal(requested(/\/context-injections/).length, 0, 'the record is read only while shown')
      assert.equal(await page.locator('.context-injection').count(), 0)
      const anchor = await page.locator('[data-transcript-key^="message:"]').first().getAttribute('data-transcript-key')
      const anchorId = anchor.slice('message:'.length)
      const row = (id, sequence, label, position, extra = {}) => ({ id, sequence, runId: null, providerRequest: 2, kind: 'prefix', label, carrier: 'user_prefix',
        anchorKind: 'message', anchorId, position, content: `${label} body`, contentChars: label.length + 5, createdAt: '2026-01-01T00:00:00Z', ...extra })
      state.contextInjections = { nextSequence: null, inputSpans: [{ messageId: anchorId, origin: 'internal_wake', content: 'Wake text' }], injections: [
        row('ci-1', 1, 'Harness context status', 'before'),
        row('ci-2', 2, 'Harness attachments', 'after', { carrier: 'user_suffix' }),
        row('ci-3', 3, 'Older notice', 'after', { anchorId: uuid(990) }),
      ] }
      await toggle.check()
      await page.waitForFunction(() => document.querySelector('.context-injection'))
      assert.ok(requested(/\/context-injections/).length >= 1)
      const placed = page.locator(`[data-transcript-key="${anchor}"]`)
      await placed.locator('.context-injection', { hasText: 'Harness context status' }).waitFor()
      assert.match(await placed.locator('.context-injection').first().textContent(), /Injected.*Harness context status.*added before this message.*request 2/)
      assert.ok(await placed.evaluate((element) => {
        const before = element.querySelector('.context-injection'), bubble = element.querySelector('article')
        return before.compareDocumentPosition(bubble) & Node.DOCUMENT_POSITION_FOLLOWING
      }), 'a prefix renders before its message')
      await placed.locator('.context-injection', { hasText: 'Harness attachments' }).waitFor()
      await placed.locator('.context-injection', { hasText: 'Harness’s message as the agent got it while it worked' }).waitFor()
      const outside = page.locator('.context-injection-outside')
      await outside.getByText('1 injection from earlier history or outside any loaded message').waitFor()
      await placed.locator('.context-injection summary').first().click()
      await placed.getByText('Harness context status body', { exact: true }).waitFor()
      await gear.click()
      await toggle.uncheck()
      await page.waitForFunction(() => !document.querySelector('.context-injection'))
      assert.equal(await page.locator('.context-injection-outside').count(), 0)
      assert.equal(await page.getByRole('checkbox', { name: 'Expand Reasoning', exact: true }).count(), 1)
      // A failed read says so; it never shows the previous conversation's injections as this one's.
      await toggle.check()
      await placed.locator('.context-injection').first().waitFor()
      state.contextInjectionsFail = true
      await page.locator('.workspace-list').getByRole('button', { name: /Empty conversation/ }).click()
      await page.getByRole('heading', { name: 'Empty conversation', exact: true }).waitFor()
      await page.locator('.context-injection-outside').getByRole('alert').filter({ hasText: 'Controlled injection failure' }).waitFor()
      assert.equal(await page.locator('.context-injection').count(), 0)
      state.contextInjectionsFail = false
      await page.locator('.workspace-list').getByRole('button', { name: /Alpha conversation/ }).click()
      await page.getByRole('heading', { name: conversationTitle('Alpha conversation') }).waitFor()
      await placed.locator('.context-injection').first().waitFor()
      await gear.click()
      await toggle.uncheck()
      await page.keyboard.press('Escape')
      await page.waitForFunction(() => !document.querySelector('.context-injection'))
      assert.deepEqual(state.errors, [])
      state.contextInjections = null
    })

    await check('an armed confirmation cancels by Escape, by Cancel or by pressing elsewhere, and a double-click never confirms', async () => {
      const clear = page.getByRole('button', { name: 'Clear context', exact: true })
      const confirm = page.getByRole('button', { name: 'Confirm clear', exact: true })
      const resets = writes('POST', /context-reset$/).length
      const composer = page.locator('.composer-actions')
      if (await clear.isDisabled()) await page.getByRole('button', { name: 'Compact' }).waitFor()
      if (!(await clear.isDisabled())) {
        const height = (await composer.boundingBox()).height
        await clear.click(); await confirm.waitFor()
        assert.ok(Math.abs((await composer.boundingBox()).height - height) < 2, 'arming does not change the composer height')
        await page.keyboard.press('Escape'); await clear.waitFor()
        assert.equal(await clear.evaluate((element) => element === document.activeElement), true)
        await clear.click()
        await page.locator('.confirm-action[data-armed]').getByRole('button', { name: 'Cancel', exact: true }).focus()
        await page.keyboard.press('Escape'); await clear.waitFor()
        await clear.click(); await confirm.waitFor()
        await page.locator('#messages-title').click(); await clear.waitFor()
        await clear.dblclick(); await page.waitForTimeout(100)
        assert.equal(writes('POST', /context-reset$/).length, resets, 'a double-click confirmed')
        assert.equal(await confirm.count(), 1, 'a double-click stays armed')
        // A deliberate second press after the double-click window is not swallowed.
        await page.waitForTimeout(450)
        await page.locator('.confirm-action[data-armed]').getByRole('button', { name: 'Cancel', exact: true }).click(); await clear.waitFor()
      }
    })

    await check('provider removal shows the reviewed consequences inline, then deletes once with them', async () => {
      await page.getByRole('button', { name: 'Settings', exact: true }).click()
      await page.locator('.provider-card-select').filter({ hasText: 'Fixture provider' }).click()
      await page.getByRole('button', { name: 'Remove Fixture provider', exact: true }).click()
      const impact = page.locator('.provider-removal-review')
      await impact.getByText('2 conversations will move to the default chat provider “Replacement provider” using model “replacement-model”', { exact: false }).waitFor()
      const confirmRemoval = page.getByRole('button', { name: 'Confirm removal', exact: true })
      await confirmRemoval.waitFor()
      assert.equal(writes('DELETE', /^\/api\/providers\//).length, 0)
      // Reading the impact does not cancel; Cancel leaves no stale impact behind.
      await impact.getByText('2 conversations will move', { exact: false }).click()
      await confirmRemoval.waitFor()
      await page.locator('.provider-danger-zone').getByRole('button', { name: 'Cancel', exact: true }).click()
      assert.equal(await impact.count(), 0)
      assert.equal(writes('DELETE', /^\/api\/providers\//).length, 0)
      await page.getByRole('button', { name: 'Remove Fixture provider', exact: true }).click()
      await confirmRemoval.waitFor()
      // A press landing as Confirm appears is ignored: the impact has to be readable first.
      await confirmRemoval.click()
      assert.equal(writes('DELETE', /^\/api\/providers\//).length, 0, 'a press right after the read confirmed')
      await page.waitForTimeout(550)
      await confirmRemoval.click()
      await page.getByRole('status').filter({ hasText: 'Provider removed.' }).waitFor()
      const removals = writes('DELETE', /^\/api\/providers\//)
      assert.equal(removals.length, 1)
      const query = new URLSearchParams(removals[0].search)
      assert.equal(query.get('expectedConversationCount'), '2')
      assert.equal(query.get('expectedReplacementProviderId'), 'provider-b')
      assert.equal(query.get('expectedReplacementModel'), 'replacement-model')
    })

    await check('agent deletion names its consequences inline and deletes only when confirmed', async () => {
      await page.getByRole('button', { name: 'Agents', exact: true }).click()
      await page.getByRole('button', { name: 'Delete Alpha agent', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Permanently delete agent “Alpha agent”' }).waitFor()
      await page.keyboard.press('Escape')
      assert.equal(writes('DELETE', /^\/api\/agents\//).length, 0)
      await page.getByRole('button', { name: 'Delete Alpha agent', exact: true }).click()
      await page.getByRole('button', { name: 'Confirm delete', exact: true }).click()
      await page.waitForFunction(() => !document.body.textContent.includes('Alpha agent'))
      assert.equal(writes('DELETE', /^\/api\/agents\//).length, 1)
    })

    await check('no browser dialog or page error in the inline confirmation session', async () => {
      assert.deepEqual(dialogs, [])
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })
  sections.add(async () => {
    // Use for (providers.md#use-for): a provider is offered only for the roles it is used for, one or several.
    const useForPlugin = { type: 'llama.cpp', displayName: 'llama.cpp', capabilities: 0, capabilityNames: [],
      supportedPurposes: ['chat', 'skillLearning', 'compaction', 'memoryCurator', 'embedding', 'reranking'],
      configurationFields: [
        { key: 'baseUrl', label: 'Base URL', kind: 'httpUrl', required: true, helpText: null, minimum: null, maximum: null,
          maximumLength: 2000, projectionName: 'baseUrl', options: null },
        { key: 'useFor', label: 'Use for', kind: 'choices', required: false, helpText: 'What Harness may use this provider for.',
          minimum: null, maximum: null, maximumLength: null, projectionName: 'useFor',
          options: [{ value: 'conversations', label: 'Conversations' }, { value: 'embeddings', label: 'Embeddings' }, { value: 'reranking', label: 'Reranking' }] },
      ] }
    const useForProvider = (id, name, useFor, dimensions, extra = {}) => ({ ...authenticationProvider(id, name, 'llama.cpp'),
      baseUrl: 'http://fixture.invalid/', embeddingDimensions: dimensions, useFor,
      configuration: { baseUrl: 'http://fixture.invalid/', useFor }, ...extra })
    const providers = [useForProvider('provider-a', 'Fixture provider', ['conversations', 'embeddings'], 768, { isDefaultChat: true }),
      useForProvider('provider-embed', 'Embedding server', ['embeddings'], 768, { displayOrder: 1 }),
      useForProvider('provider-chat', 'Chat server', ['conversations'], null, { displayOrder: 2 }),
      useForProvider('provider-rerank', 'Rerank server', ['reranking'], null, { displayOrder: 3 })]
    const { context, page, state } = await open({ plugins: [useForPlugin], providers })
    await page.goto(origin)
    await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)

    await check('the conversation provider picker leaves out an Embeddings-only and a Reranking provider', async () => {
      const options = page.locator('#conversation-provider option')
      // The conversation can show before the provider list has arrived; its own provider is then the only choice.
      await options.nth(1).waitFor({ state: 'attached' })
      assert.deepEqual(await options.allTextContents(), ['Fixture provider', 'Chat server'])
    })

    await check('Settings shows Use for with plain labels and offers each provider only the roles it serves', async () => {
      await page.getByRole('button', { name: 'Settings', exact: true }).click()
      await page.locator('.provider-card-select').filter({ hasText: 'Embedding server' }).click()
      await page.getByRole('heading', { name: 'Edit provider', exact: true }).waitFor()
      const useFor = page.getByRole('group', { name: 'Use for', exact: true })
      const chosen = async () => { await useFor.waitFor(); return useFor.locator('label', { has: page.locator('input:checked') }).allInnerTexts() }
      assert.deepEqual((await useFor.locator('label').allInnerTexts()).map((text) => text.trim()), ['Conversations', 'Embeddings', 'Reranking'])
      assert.deepEqual((await chosen()).map((text) => text.trim()), ['Embeddings'])
      assert.equal(await page.getByRole('button', { name: 'Set embedding default', exact: true }).count(), 1)
      assert.equal(await page.getByRole('button', { name: 'Set chat default', exact: true }).count(), 0)
      assert.equal(await page.getByRole('button', { name: 'Set compaction default', exact: true }).count(), 0)
      assert.equal(await page.getByRole('button', { name: 'Set reranking default', exact: true }).count(), 0)
      await page.locator('.provider-card-select').filter({ hasText: 'Rerank server' }).click()
      await page.waitForFunction((name) => [...document.querySelectorAll('.provider-use-for label')].filter((label) => label.querySelector('input').checked).map((label) => label.textContent.trim()).join() === name, 'Reranking')
      assert.equal(await page.getByRole('button', { name: 'Set reranking default', exact: true }).count(), 1)
      for (const role of ['chat', 'compaction', 'embedding', 'memory curator'])
        assert.equal(await page.getByRole('button', { name: `Set ${role} default`, exact: true }).count(), 0, role)
      await page.locator('.provider-card-select').filter({ hasText: 'Chat server' }).click()
      await page.waitForFunction((name) => [...document.querySelectorAll('.provider-use-for label')].filter((label) => label.querySelector('input').checked).map((label) => label.textContent.trim()).join() === name, 'Conversations')
      assert.equal(await page.getByRole('button', { name: 'Set chat default', exact: true }).count(), 1)
      assert.equal(await page.getByRole('button', { name: 'Set embedding default', exact: true }).count(), 0)
      // A new provider of the type starts on Conversations.
      await page.getByRole('button', { name: /Add provider/ }).first().click()
      await page.getByRole('combobox', { name: 'Type', exact: true }).selectOption('llama.cpp')
      await page.waitForFunction((name) => [...document.querySelectorAll('.provider-use-for label')].filter((label) => label.querySelector('input').checked).map((label) => label.textContent.trim()).join() === name, 'Conversations')
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state, requested, gate } = await open()
    await page.goto(origin)
    await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
    const succeeded = page.locator('[data-transcript-history] .tool-group:not(.tool-group-error)')
    const failed = page.locator('[data-transcript-history] .tool-group-error')
    const succeededInspector = succeeded.getByText('Inspect tool call', { exact: true }).locator('..')
    const failedInspector = failed.getByText('Inspect tool call', { exact: true }).locator('..')
    const callPath = `/api/tool-executions/${uuid(700)}/call`
    const read = (request) => new URL(request.url()).pathname === callPath
    const revealSucceeded = async () => {
      if (!await succeeded.locator('details').first().evaluate((element) => element.open))
        await succeeded.locator('summary').first().click()
      const detail = succeeded.locator('.tool-bubble > details')
      if (!await detail.evaluate((element) => element.open)) await detail.locator(':scope > summary').click()
      await succeededInspector.locator('summary').waitFor()
    }

    await check('tool call arguments are not prefetched, even for visible expanded tool output', async () => {
      await failed.locator('summary').first().click()
      await failed.getByText('ls: cannot access missing: No such file').waitFor()
      await revealSucceeded()
      await succeeded.locator('pre', { hasText: 'README.md' }).waitFor()
      assert.equal(await failedInspector.evaluate((element) => element.open), false)
      assert.equal(await succeededInspector.evaluate((element) => element.open), false)
      assert.deepEqual(requested(/^\/api\/tool-executions\/[^/]+\/call$/), [])
    })

    await check('tool call inspection retries a failed read and displays received and Harness text verbatim', async () => {
      state.callDetailsFails = true
      await failedInspector.locator('summary').click()
      await failedInspector.getByRole('alert').getByText('Controlled call details failure', { exact: true }).waitFor()
      state.callDetailsFails = false
      await failedInspector.getByRole('button', { name: 'Retry call details' }).click()
      await failedInspector.getByText(callDetails[uuid(701)].providerCorrectionNote, { exact: true }).waitFor()
      assert.deepEqual(await failedInspector.locator('strong').allTextContents(), ['Received call: Exec', 'Harness call: exec'])
      assert.deepEqual(await failedInspector.locator('pre').allTextContents(),
        [callDetails[uuid(701)].providerReceivedArgumentsJson, callDetails[uuid(701)].providerArgumentsJson])
      const reads = requested(new RegExp(`/tool-executions/${uuid(701)}/call$`))
      assert.equal(reads.length, 2)
      assert.ok(reads.every((entry) => entry.method === 'GET'))
      await failedInspector.locator('summary').click()
      await failedInspector.locator('summary').click()
      await failedInspector.locator('pre').first().waitFor()
      assert.equal(requested(new RegExp(`/tool-executions/${uuid(701)}/call$`)).length, 2, 'cached reopening must not read again')
    })

    await check('closing a pending tool call inspection aborts its read and discards the late response', async () => {
      const stale = { ...callDetails[uuid(700)], providerArgumentsJson: 'Stale closed call response → 😀' }
      state.callDetailsOverrides.set(uuid(700), stale)
      const release = gate(new RegExp(`^${callPath}$`))
      try {
        const pending = page.waitForRequest(read)
        await succeededInspector.locator('summary').click()
        await pending
        await succeededInspector.getByRole('status').filter({ hasText: 'Loading tool call details' }).waitFor()
        const aborted = page.waitForEvent('requestfailed', { predicate: read })
        await succeededInspector.locator('summary').click()
        await aborted
        state.callDetailsOverrides.set(uuid(700), callDetails[uuid(700)])
        release()
        await succeededInspector.locator('summary').click()
        await succeededInspector.locator('pre').waitFor()
        assert.deepEqual(await succeededInspector.locator('pre').allTextContents(), [callDetails[uuid(700)].providerArgumentsJson])
        assert.equal(await succeededInspector.getByText(stale.providerArgumentsJson, { exact: true }).count(), 0)
      } finally { release() }
    })

    await check('switching conversations aborts a pending tool call inspection without publishing stale data', async () => {
      // Collapsing the outer tool retires its inspector and starts a fresh read lifecycle.
      await succeeded.locator('.tool-bubble > details > summary').click()
      await revealSucceeded()
      const stale = { ...callDetails[uuid(700)], providerArgumentsJson: 'Stale switched call response → 😀' }
      state.callDetailsOverrides.set(uuid(700), stale)
      const release = gate(new RegExp(`^${callPath}$`))
      try {
        const pending = page.waitForRequest(read)
        await succeededInspector.locator('summary').click()
        await pending
        const aborted = page.waitForEvent('requestfailed', { predicate: read })
        await page.getByRole('button', { name: 'Empty conversation' }).click()
        await page.getByText('No messages yet.').waitFor()
        await aborted
        state.callDetailsOverrides.set(uuid(700), callDetails[uuid(700)])
        release()
        await page.getByRole('button', { name: 'Alpha conversation' }).click()
        await revealSucceeded()
        await succeededInspector.locator('summary').click()
        await succeededInspector.locator('pre').waitFor()
        assert.deepEqual(await succeededInspector.locator('pre').allTextContents(), [callDetails[uuid(700)].providerArgumentsJson])
        assert.equal(await page.getByText(stale.providerArgumentsJson, { exact: true }).count(), 0)
        assert.equal(state.failed.filter((entry) => entry.path === callPath && entry.error === 'net::ERR_ABORTED').length, 2)
      } finally { release() }
    })

    await check('a tool call response for another execution is rejected and can be retried', async () => {
      await succeeded.locator('.tool-bubble > details > summary').click()
      await revealSucceeded()
      state.callDetailsOverrides.set(uuid(700), { ...callDetails[uuid(700)], id: uuid(701) })
      await succeededInspector.locator('summary').click()
      await succeededInspector.getByRole('alert').getByText('Tool call details returned an invalid response.', { exact: true }).waitFor()
      assert.equal(await succeededInspector.locator('pre').count(), 0)
      state.callDetailsOverrides.set(uuid(700), callDetails[uuid(700)])
      await succeededInspector.getByRole('button', { name: 'Retry call details' }).click()
      await succeededInspector.locator('pre').waitFor()
      assert.deepEqual(await succeededInspector.locator('pre').allTextContents(), [callDetails[uuid(700)].providerArgumentsJson])
    })

    await check('a stalled tool call read reaches its browser deadline and permits an explicit retry', async () => {
      await succeeded.locator('.tool-bubble > details > summary').click()
      await revealSucceeded()
      const before = requested(new RegExp(`/tool-executions/${uuid(700)}/call$`)).length
      const release = gate(new RegExp(`^${callPath}$`))
      try {
        const aborted = page.waitForEvent('requestfailed', { predicate: read, timeout: 25_000 })
        await succeededInspector.locator('summary').click()
        await aborted // Uses the inspector's owned controller and shipped 15 s browser timer.
        await succeededInspector.getByRole('alert').getByText(/timed out/i).waitFor()
        release()
        await succeededInspector.getByRole('button', { name: 'Retry call details' }).click()
        await succeededInspector.locator('pre').waitFor()
        assert.deepEqual(await succeededInspector.locator('pre').allTextContents(), [callDetails[uuid(700)].providerArgumentsJson])
        assert.equal(requested(new RegExp(`/tool-executions/${uuid(700)}/call$`)).length, before + 2)
      } finally { release() }
    })

    await check('retired tool call payloads are explicitly unavailable, with no substitute original arguments', async () => {
      await succeeded.locator('.tool-bubble > details > summary').click()
      await revealSucceeded()
      state.callDetailsOverrides.set(uuid(700), { ...callDetails[uuid(700)], providerArgumentsJson: null,
        providerReceivedToolName: 'Exec', providerReceivedArgumentsJson: null, providerCorrectionNote: null,
        rawPayloadRetiredAt: '2026-10-11T12:34:56.123456Z' })
      await succeededInspector.locator('summary').click()
      await succeededInspector.getByText('The original call payload was retired by retention.', { exact: true }).waitFor()
      await succeededInspector.getByText('Call arguments are unavailable.', { exact: true }).waitFor()
      assert.equal(await succeededInspector.locator('pre').count(), 0)
      assert.deepEqual(await succeededInspector.locator('strong').allTextContents(), ['Call: exec'])
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state, gate, requested } = await open({ clock: true })
    await page.addInitScript(() => {
      Object.defineProperty(AbortSignal, 'any', { configurable: true, value: undefined })
      Object.defineProperty(AbortSignal, 'timeout', { configurable: true, value: undefined })
    })
    await page.goto(origin)
    await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
    await check('tool call inspection and deadline retry work without newer AbortSignal static methods', async () => {
      assert.deepEqual(await page.evaluate(() => [typeof AbortSignal.any, typeof AbortSignal.timeout]), ['undefined', 'undefined'])
      const failed = page.locator('[data-transcript-history] .tool-group-error')
      await failed.locator('summary').first().click()
      const inspector = failed.getByText('Inspect tool call', { exact: true }).locator('..')
      const callPath = `/api/tool-executions/${uuid(701)}/call`
      const read = (request) => new URL(request.url()).pathname === callPath
      const release = gate(new RegExp(`^${callPath}$`))
      try {
        const pending = page.waitForRequest(read)
        await inspector.locator('summary').click()
        await pending
        await inspector.getByRole('status').filter({ hasText: 'Loading tool call details' }).waitFor()
        const aborted = page.waitForEvent('requestfailed', { predicate: read })
        await page.clock.runFor(15_001)
        await aborted
        await inspector.getByRole('alert').getByText(/timed out/i).waitFor()
        release()
        await inspector.getByRole('button', { name: 'Retry call details' }).click()
        await inspector.locator('pre').first().waitFor()
        assert.deepEqual(await inspector.locator('pre').allTextContents(),
          [callDetails[uuid(701)].providerReceivedArgumentsJson, callDetails[uuid(701)].providerArgumentsJson])
        await page.clock.runFor(15_001)
        assert.equal(await inspector.getByRole('alert').count(), 0, 'completed reads clear their deadline')
        assert.equal(requested(new RegExp(`^${callPath}$`)).length, 2)
        assert.deepEqual(state.errors, [])
      } finally { release() }
    })
    await context.close()
  })

  sections.add(async () => {
    const deviceSignIn = { complete: false, polls: 0 }
    const { context, page, state } = await open({ deviceSignIn, plugins: [{ type: 'codex', displayName: 'Device',
      capabilities: 0, capabilityNames: ['interactiveAuthentication'], supportedPurposes: ['chat'], configurationFields: [] }] })
    await page.goto(origin)
    await check('device sign-in polling pauses while the tab is hidden and completes on return', async () => {
      await openProviders(page)
      await page.getByRole('button', { name: 'Sign in to Device', exact: true }).click()
      await page.getByText('ABCD-1234', { exact: true }).waitFor()
      const setHidden = (hidden) => page.evaluate((value) => {
        Object.defineProperty(document, 'hidden', { configurable: true, get: () => value })
        document.dispatchEvent(new Event('visibilitychange'))
      }, hidden)
      const started = Date.now()
      while (deviceSignIn.polls < 2 && Date.now() - started < 10_000) await page.waitForTimeout(100)
      assert.ok(deviceSignIn.polls >= 2, 'polls while visible')
      await setHidden(true)
      await page.waitForTimeout(300) // let an in-flight poll settle
      const hiddenPolls = deviceSignIn.polls
      await page.waitForTimeout(2_500)
      assert.equal(deviceSignIn.polls, hiddenPolls, 'no polling while hidden')
      deviceSignIn.complete = true
      await setHidden(false)
      await page.getByText('Signed in when last checked', { exact: true }).waitFor()
      assert.equal(await page.getByText('ABCD-1234', { exact: true }).count(), 0)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const signIns = {
      codex: { authenticated: true, complete: false, polls: 0, userCode: 'DEVICE-1111' },
      'claude-code': { authenticated: false, complete: false, polls: 0, userCode: 'OTHER-2222' },
    }
    const plugins = [authenticationPlugin('codex', 'Device'), authenticationPlugin('claude-code', 'Other'), authenticationPlugin('plain', 'Plain', false)]
    const providers = [authenticationProvider('provider-device', 'Device subscription', 'codex'),
      authenticationProvider('provider-plain', 'Plain connection', 'plain')]
    const { context, page, state, gate, requested } = await open({ plugins, providers, providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card').filter({ hasText: 'Your own Device' })
    const otherCard = page.locator('.provider-auth-card').filter({ hasText: 'Your own Other' })
    await page.goto(origin)

    await check('Settings has no native sign-in: Account is the only interface for it (spec 9.1)', async () => {
      await page.getByRole('button', { name: 'Settings', exact: true }).click()
      await page.locator('.provider-card-select').filter({ hasText: 'Device subscription' }).click()
      await page.getByRole('heading', { name: 'Edit provider', exact: true }).waitFor()
      await page.getByRole('button', { name: /Add provider/ }).first().click()
      await page.getByRole('combobox', { name: 'Type', exact: true }).waitFor()
      assert.equal(await page.locator('.provider-auth-card').count(), 0)
      assert.equal(await page.getByRole('button', { name: /^(Reconnect|Sign in to|Connect) / }).count(), 0)
      assert.equal(requested(/^\/api\/provider-plugins\/[^/]+\/authentication/).length, 0, 'Settings reads no native account')
      await page.getByRole('button', { name: 'Close provider form', exact: true }).click()
      await openProviders(page)
    })

    await check('each native kind has its own card, with reconnect once signed in, and opening reads no live account', async () => {
      await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).waitFor()
      await otherCard.getByRole('button', { name: 'Sign in to Other', exact: true }).waitFor()
      assert.equal(await page.locator('.provider-auth-card').count(), 2, 'only native kinds')
      assert.equal(requested(/^\/api\/provider-plugins\/[^/]+\/authentication/).length, 0, 'a page opening wakes nothing')
      await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).click()
      await authCard.getByText('DEVICE-1111', { exact: true }).waitFor()
      await authCard.getByText('Signed in when last checked', { exact: true }).waitFor()
      assert.equal(new URL(await authCard.getByRole('link', { name: 'Open Device verification page' }).getAttribute('href')).protocol, 'https:')
      assert.equal(await otherCard.locator('.provider-auth-login-flow').count(), 0, 'one card\'s sign-in is not another\'s')
      signIns.codex.complete = true
      await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).waitFor()
      assert.equal(await authCard.getByText('DEVICE-1111', { exact: true }).count(), 0)
      assert.equal(requested(/^\/api\/provider-plugins\/codex\/authentication\/login$/).filter((request) => request.method === 'POST').length, 1)
      assert.equal(requested(/^\/api\/provider-plugins\/plain\/authentication/).length, 0)
    })

    // Leaving the panel is not cancelling: the person may be finishing the device code elsewhere (spec 9.2.3).
    await check('leaving Providers keeps a late login receipt and shows it on return, without cancelling it', async () => {
      const release = gate(/^\/api\/provider-plugins\/claude-code\/authentication\/login$/)
      try {
        const started = page.waitForRequest((request) => request.method() === 'POST' && new URL(request.url()).pathname === '/api/provider-plugins/claude-code/authentication/login')
        await otherCard.getByRole('button', { name: 'Sign in to Other', exact: true }).click()
        await started
        await page.getByRole('button', { name: /^Sessions/ }).click()
        const received = page.waitForResponse((response) => response.request().method() === 'POST' && new URL(response.url()).pathname === '/api/provider-plugins/claude-code/authentication/login')
        release()
        await (await received).finished()
        await page.getByRole('button', { name: /^Providers/ }).click()
        await otherCard.getByText('OTHER-2222', { exact: true }).waitFor()
        assert.equal(signIns['claude-code'].cancellations ?? 0, 0, 'navigation cancels nothing')
        await otherCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
        await otherCard.getByRole('button', { name: startAgain('Other'), exact: true }).waitFor()
        assert.equal(signIns['claude-code'].cancellations, 1)
      } finally { release() }
    })

    await check('cancellation retains the challenge until native settlement and permits another attempt afterward', async () => {
      signIns.codex.complete = false
      await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).click()
      await authCard.getByText('DEVICE-1111', { exact: true }).waitFor()
      const release = gate(/^\/api\/provider-plugins\/codex\/authentication\/login\/login-1$/)
      try {
        await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
        await authCard.getByRole('button', { name: 'Cancelling sign-in…', exact: true }).waitFor()
        assert.equal(await authCard.getByText('DEVICE-1111', { exact: true }).count(), 1)
        assert.equal(await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).count(), 0)
        release()
        await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).waitFor()
        await authCard.getByRole('status').filter({ hasText: cancelledNotice('Device') }).waitFor()
        assert.equal(await authCard.getByText('DEVICE-1111', { exact: true }).count(), 0)
      } finally { release() }
    })

    await check('a cancellation failure keeps a retryable challenge and cannot start another login', async () => {
      await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).click()
      await authCard.getByText('DEVICE-1111', { exact: true }).waitFor()
      signIns.codex.cancelStatus = 503
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('alert').filter({ hasText: 'Please retry cancellation before starting another sign-in.' }).waitFor()
      assert.equal(await authCard.getByText('DEVICE-1111', { exact: true }).count(), 1)
      assert.equal(await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).count(), 0)
      signIns.codex.cancelStatus = 200
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).waitFor()
    })

    await check('leaving Providers pauses a known login without cancelling it, and returning resumes it to completion', async () => {
      const release = gate(/^\/api\/provider-plugins\/codex\/authentication\/login\/login-1$/)
      try {
        const polled = page.waitForRequest((request) => request.method() === 'GET' && new URL(request.url()).pathname === '/api/provider-plugins/codex/authentication/login/login-1')
        await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).click()
        await polled
        const cancellations = signIns.codex.cancellations
        // The poll held when leaving completes, but only after the person left: it must not settle a hidden card.
        signIns.codex.complete = true
        await page.getByRole('button', { name: /^Sessions/ }).click()
        const settled = once(state.authenticationEvents, 'GET /api/provider-plugins/codex/authentication/login/login-1', { signal: AbortSignal.timeout(15_000) })
        release()
        await settled
        const polls = signIns.codex.polls
        await page.waitForTimeout(1_500) // More than one poll interval: nothing polls while the panel is hidden.
        assert.equal(signIns.codex.polls, polls, 'no polling while hidden')
        assert.equal(signIns.codex.cancellations, cancellations, 'leaving cancels nothing')
        await page.getByRole('button', { name: /^Providers/ }).click()
        await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).waitFor()
        assert.equal(await authCard.getByText('DEVICE-1111', { exact: true }).count(), 0)
        assert.equal(signIns.codex.cancellations, cancellations)
        assert.equal(await authCard.getByRole('status').filter({ hasText: cancelledNotice('Device') }).count(), 0)
      } finally { release() }
    })
    await check('Settings shows its shared catalog\'s own loading state, never the visible list\'s', async () => {
      const release = gate(/^\/api\/providers$/)
      try {
        const visible = page.waitForRequest((request) => new URL(request.url()).pathname === '/api/providers')
        const shared = page.waitForResponse((response) => new URL(response.url()).pathname === '/api/admin/providers')
        await page.getByRole('button', { name: 'Settings', exact: true }).click()
        await visible
        await (await shared).finished()
        await page.locator('.provider-card-select').filter({ hasText: 'Device subscription' }).waitFor()
        await page.waitForFunction(() => !document.querySelector('.settings-registry-list[aria-busy="true"]'))
        assert.equal(await page.getByText('Loading providers…', { exact: true }).count(), 0)
      } finally { release() }
    })
    await check('provider authentication changes produce no page errors or provider mutations', async () => {
      assert.deepEqual(state.errors, [])
      assert.equal(requested(/^\/api\/providers(?:\/[^/]+)?$/).filter((request) => request.method !== 'GET').length, 0)
    })
    await context.close()
  })

  sections.add(async () => {
    const signIns = { codex: { authenticated: true, complete: false, polls: 0, expiresAt: new Date(0).toISOString(), cancelStatus: 410 } }
    const { context, page, state, requested } = await open({ plugins: [authenticationPlugin('codex', 'Device')], providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await check('an expired reauthentication code remains cancellable before another sign-in', async () => {
      await openProviders(page)
      await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).click()
      await authCard.getByRole('alert').filter({ hasText: 'sign-in code expired.' }).waitFor()
      assert.equal(await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).count(), 0)
      assert.equal(signIns.codex.polls, 0, 'expired code is not polled')
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).waitFor()
      assert.equal(requested(/^\/api\/provider-plugins\/codex\/authentication\/login\/login-1$/).filter((request) => request.method === 'DELETE').length, 1)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const signIns = { codex: { authenticated: false, complete: false, polls: 0, accountStatus: 503 } }
    const { context, page, state, requested } = await open({ plugins: [authenticationPlugin('codex', 'Device')], providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await check('an unavailable account-status read after a sign-in settles still offers the native connect action', async () => {
      await openProviders(page)
      await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).click()
      await authCard.getByText('ABCD-1234', { exact: true }).waitFor()
      assert.equal(requested(/^\/api\/provider-plugins\/codex\/authentication$/).length, 0, 'nothing read it before the sign-in settled')
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('alert').filter({ hasText: 'account status is temporarily unavailable' }).waitFor()
      await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).click()
      await authCard.getByText('ABCD-1234', { exact: true }).waitFor()
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).waitFor()
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const signIns = { codex: { authenticated: false, complete: false, polls: 0, pollStatus: 'pending' } }
    const { context, page, state, gate, requested } = await open({ clock: true,
      plugins: [authenticationPlugin('codex', 'Device')], providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await openProviders(page)
    await check('a start transport timeout reports unknown native state without inventing a receipt', async () => {
      const release = gate(/^\/api\/provider-plugins\/codex\/authentication\/login$/)
      try {
        const started = page.waitForRequest((request) => request.method() === 'POST' && new URL(request.url()).pathname === '/api/provider-plugins/codex/authentication/login')
        await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).click()
        await started
        await page.clock.runFor(60_001)
        await authCard.getByRole('alert').filter({ hasText: 'It may still be active until its code expires.' }).waitFor()
        assert.equal(await authCard.getByText('ABCD-1234', { exact: true }).count(), 0)
        assert.equal(requested(/authentication\/login\/login-1$/).length, 0, 'no login ID was consumed')
      } finally { release() }
    })
    await check('a cancellation transport timeout retains the known challenge until explicit retry settles', async () => {
      await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).click()
      await authCard.getByText('ABCD-1234', { exact: true }).waitFor()
      const release = gate(/^\/api\/provider-plugins\/codex\/authentication\/login\/login-1$/)
      try {
        const cancelled = page.waitForRequest((request) => request.method() === 'DELETE' && new URL(request.url()).pathname === '/api/provider-plugins/codex/authentication/login/login-1')
        await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
        await cancelled
        await page.clock.runFor(60_001)
        await authCard.getByRole('alert').filter({ hasText: 'Please retry cancellation before starting another sign-in.' }).waitFor()
        assert.equal(await authCard.getByText('ABCD-1234', { exact: true }).count(), 1)
        assert.equal(await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).count(), 0)
      } finally { release() }
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).waitFor()
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const signIns = { codex: { authenticated: false, complete: false, polls: 0, pollStatus: 'invalid', expiresAt: 'invalid' } }
    const { context, page, state } = await open({ plugins: [authenticationPlugin('codex', 'Device')], providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await check('an acknowledged invalid start receipt reports possible native state without displaying unvalidated fields', async () => {
      await openProviders(page)
      await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).click()
      await authCard.getByRole('alert').filter({ hasText: 'sign-in returned an invalid receipt' }).waitFor()
      assert.equal(await authCard.getByText('ABCD-1234', { exact: true }).count(), 0)
      assert.equal(await authCard.getByRole('link').count(), 0)
      assert.deepEqual(state.errors, [])
    })
    await check('a lost start response reports possible native admission without claiming the login failed to start', async () => {
      const abort = /^\/api\/provider-plugins\/codex\/authentication\/login$/
      state.abort.add(abort)
      try {
        await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).click()
        await authCard.getByRole('alert').filter({ hasText: 'sign-in receipt could not be received.' }).waitFor()
        assert.equal(await authCard.getByText('ABCD-1234', { exact: true }).count(), 0)
        assert.deepEqual(state.errors, [])
      } finally { state.abort.delete(abort) }
    })
    signIns.codex.expiresAt = new Date(Date.now() + 600_000).toISOString()
    await check('an invalid poll retains the challenge for cancellation and cannot open a competing login', async () => {
      await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).click()
      await authCard.getByRole('alert').filter({ hasText: 'sign-in status could not be checked.' }).waitFor()
      assert.equal(await authCard.getByText('ABCD-1234', { exact: true }).count(), 1)
      assert.equal(await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).count(), 0)
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).waitFor()
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const signIns = { codex: { authenticated: false, complete: false, polls: 0 } }
    const { context, page, state, gate } = await open({ plugins: [authenticationPlugin('codex', 'Device')], providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await openProviders(page)
    // Only the end of the session takes a sign-in away from its card (spec 9.2.3). The server settles that session's
    // pending sign-in itself; the page, already unbound, sends nothing more. Another tab's sign-out ends it here at once.
    // Resolves once the ended application is gone and the same account bootstraps again.
    const endSessionFromAnotherTab = async () => {
      const remounted = page.waitForResponse((response) => new URL(response.url()).pathname === '/api/client/bootstrap')
      await page.evaluate(() => new BroadcastChannel('harness-account-session')
        .postMessage({ type: 'harness-session-change', event: 'ended', sessionContext: null }))
      await remounted
    }
    await check('the session ending discards a received challenge, even before its delayed React commit', async () => {
      const release = gate(/^\/api\/provider-plugins\/codex\/authentication\/login$/)
      try {
        await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).click()
        await authCard.getByRole('button', { name: 'Starting Device sign-in…', exact: true }).waitFor()
        await page.evaluate(() => { window.__holdReactScheduler = true })
        const received = page.waitForResponse((response) => response.request().method() === 'POST' && new URL(response.url()).pathname === '/api/provider-plugins/codex/authentication/login')
        release()
        await (await received).finished()
        // Let receipt JSON/promise continuations drain while React's queued
        // challenge commit remains held. The next change has discrete priority.
        await page.evaluate(() => new Promise((resolve) => setTimeout(resolve, 0)))
        assert.equal(await authCard.getByText('ABCD-1234', { exact: true }).count(), 0, 'challenge has not committed')
        assert.ok(await page.evaluate(() => window.__heldReactScheduler.length > 0), 'actual React work was delayed')
        await endSessionFromAnotherTab()
        await page.evaluate(() => window.__releaseReactScheduler())
        // The same account remounts afresh, with nothing of the ended session's sign-in.
        await openProviders(page)
        await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).waitFor()
        assert.equal(await authCard.getByText('ABCD-1234', { exact: true }).count(), 0)
        assert.deepEqual(state.errors, [])
      } finally {
        release()
        await page.evaluate(() => window.__releaseReactScheduler())
      }
    })
    await check('a sign-in left waiting while another view is open survives until the session ends', async () => {
      const cancellations = signIns.codex.cancellations
      await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).click()
      await authCard.getByText('ABCD-1234', { exact: true }).waitFor()
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await page.locator('[data-view="chat"]').waitFor()
      await openProviders(page)
      await authCard.getByText('ABCD-1234', { exact: true }).waitFor()
      assert.equal(signIns.codex.cancellations, cancellations, 'leaving cancels nothing')
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await page.locator('[data-view="chat"]').waitFor()
      await endSessionFromAnotherTab()
      await openProviders(page)
      await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).waitFor()
      assert.equal(await authCard.getByText('ABCD-1234', { exact: true }).count(), 0)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const signIns = { codex: { authenticated: false, complete: false, polls: 0, expiresAt: new Date(0).toISOString(),
      cancelStatus: 410, invalidExpiredCancellation: true } }
    const { context, page, state } = await open({ plugins: [authenticationPlugin('codex', 'Device')], providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await check('an unqualified 410 cancellation response retains uncertainty until explicit expired metadata is received', async () => {
      await openProviders(page)
      await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).click()
      await authCard.getByRole('alert').filter({ hasText: 'sign-in code expired.' }).waitFor()
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('alert').filter({ hasText: 'Please retry cancellation' }).waitFor()
      assert.equal(await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).count(), 0)
      signIns.codex.invalidExpiredCancellation = false
      for (const timestamp of ['1', '2026-02-30T00:00:00Z', '2026-01-01T00:00:00']) {
        signIns.codex.expiresAt = timestamp
        const response = page.waitForResponse((response) => response.request().method() === 'DELETE'
          && new URL(response.url()).pathname === '/api/provider-plugins/codex/authentication/login/login-1')
        await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
        const acknowledgement = await response
        assert.equal(acknowledgement.status(), 410)
        assert.deepEqual(await acknowledgement.json(), { status: 'expired', expiresAt: timestamp })
        await acknowledgement.finished()
        await page.evaluate(() => new Promise((resolve) => setTimeout(resolve, 0)))
        await authCard.getByRole('alert').filter({ hasText: 'Please retry cancellation' }).waitFor()
        assert.equal(await authCard.getByText('ABCD-1234', { exact: true }).count(), 1)
        assert.equal(await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).count(), 0)
      }
      signIns.codex.expiresAt = new Date(0).toISOString()
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).waitFor()
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const signIns = {
      'claude-code': { authenticated: false, complete: false, polls: 0, flowKind: 'browserAuthorizationCode', expectedCode: 'synthetic-authorization#owned-state' },
      codex: { authenticated: false, complete: false, polls: 0, userCode: 'DEVICE-NEW' },
    }
    const plugins = [authenticationPlugin('claude-code', 'Claude Code'), authenticationPlugin('codex', 'Device')]
    const { context, page, state, gate, requested } = await open({ plugins, providerSignIns: signIns,
      providers: [authenticationProvider('provider-claude', 'Claude subscription', 'claude-code')] })
    const authCard = page.locator('.provider-auth-card').filter({ hasText: 'Your own Claude Code' })
    const codeInput = authCard.getByLabel('Authorization code', { exact: true })
    const codePath = '/api/provider-plugins/claude-code/authentication/login/login-1/code'
    await page.goto(origin)
    await openProviders(page)

    await check('Claude Code account card renders the browser-code flow and clear the full literal before submission', async () => {
      await authCard.getByRole('button', { name: 'Sign in to Claude Code', exact: true }).click()
      await codeInput.waitFor()
      assert.equal(await authCard.locator('.provider-auth-user-code').count(), 0)
      assert.equal(await codeInput.getAttribute('type'), 'password')
      assert.equal(await codeInput.getAttribute('autocomplete'), 'off')
      assert.equal(await codeInput.getAttribute('maxlength'), '4096')
      assert.equal(await authCard.getByRole('link', { name: 'Open Claude Code verification page' }).getAttribute('href'), 'https://verify.example.invalid/claude-code')
      await codeInput.fill(signIns['claude-code'].expectedCode)
      await codeInput.evaluate((input) => { window.__authorizationInput = input })
      const release = gate(new RegExp(`^${codePath}$`))
      try {
        const submitted = page.waitForRequest((request) => request.method() === 'POST' && new URL(request.url()).pathname === codePath)
        await authCard.getByRole('button', { name: 'Submit authorization code', exact: true }).click()
        await submitted
        assert.equal(await page.evaluate(() => window.__authorizationInput.value), '', 'input clears synchronously before the request is observed')
        assert.equal(signIns['claude-code'].codeLiteralMatched, true, 'complete code#state is sent unchanged')
        assert.equal(await page.evaluate(() => [...Object.values(localStorage), ...Object.values(sessionStorage)].some((value) => value.includes('synthetic-authorization'))), false)
        release()
        await authCard.getByRole('status').filter({ hasText: 'Authorization code submitted.' }).waitFor()
        assert.equal(await codeInput.count(), 0, 'an accepted code cannot be resubmitted')
        signIns['claude-code'].authenticated = signIns['claude-code'].complete = true
        await authCard.getByRole('button', { name: 'Reconnect Claude Code', exact: true }).waitFor()
        assert.equal(requested(new RegExp(`^${codePath}$`)).length, 1)
      } finally {
        release()
        await page.evaluate(() => { window.__authorizationInput = null })
      }
    })

    await check('a validation rejection permits corrected paste without retaining the rejected code', async () => {
      signIns['claude-code'].complete = false
      signIns['claude-code'].codeStatus = 400
      await authCard.getByRole('button', { name: 'Reconnect Claude Code', exact: true }).click()
      await codeInput.fill('partial-code')
      await authCard.getByRole('button', { name: 'Submit authorization code', exact: true }).click()
      await authCard.getByRole('alert').filter({ hasText: 'authorization code was rejected' }).waitFor()
      assert.equal(await codeInput.inputValue(), '')
      assert.equal(await authCard.getByRole('button', { name: 'Submit authorization code', exact: true }).isDisabled(), true)
      signIns['claude-code'].codeStatus = 200
      await codeInput.fill(signIns['claude-code'].expectedCode)
      await authCard.getByRole('button', { name: 'Submit authorization code', exact: true }).click()
      await authCard.getByRole('status').filter({ hasText: 'Authorization code submitted.' }).waitFor()
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('button', { name: startAgain('Claude Code'), exact: true }).waitFor()
    })

    await check('control characters and oversized pasted authorization codes are rejected before transport', async () => {
      await authCard.getByRole('button', { name: startAgain('Claude Code'), exact: true }).click()
      await codeInput.waitFor()
      const submissions = signIns['claude-code'].codeSubmissions
      for (const text of ['code\nowned-state', 'x'.repeat(4097)]) {
        await codeInput.evaluate((input, text) => {
          const clipboardData = new DataTransfer()
          clipboardData.setData('text', text)
          input.dispatchEvent(new ClipboardEvent('paste', { bubbles: true, cancelable: true, clipboardData }))
        }, text)
        assert.equal(await codeInput.inputValue(), '')
        assert.equal(await authCard.getByRole('button', { name: 'Submit authorization code', exact: true }).isDisabled(), true)
      }
      assert.equal(signIns['claude-code'].codeSubmissions, submissions)
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('button', { name: startAgain('Claude Code'), exact: true }).waitFor()
    })

    await check('pasted browser authorization codes clear when the view changes', async () => {
      await authCard.getByRole('button', { name: startAgain('Claude Code'), exact: true }).click()
      await codeInput.fill(signIns['claude-code'].expectedCode)
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await page.locator('[data-view="chat"]').waitFor()
      await openProviders(page)
      // Leaving keeps the sign-in for the return, but never the pasted code.
      const cancellations = signIns['claude-code'].cancellations
      await codeInput.waitFor()
      assert.equal(await codeInput.inputValue(), '')
      assert.equal(signIns['claude-code'].cancellations, cancellations, 'leaving cancels nothing')
      signIns['claude-code'].cancelResult = 'succeeded'
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('button', { name: 'Reconnect Claude Code', exact: true }).waitFor()
    })

    await check('a late code-submission success stays on its card and cannot touch another kind\'s challenge', async () => {
      signIns['claude-code'].codeCompletion = signIns['claude-code'].cancelResult = 'succeeded'
      await authCard.getByRole('button', { name: 'Reconnect Claude Code', exact: true }).click()
      await codeInput.fill(signIns['claude-code'].expectedCode)
      const release = gate(new RegExp(`^${codePath}$`))
      const deviceCard = page.locator('.provider-auth-card').filter({ hasText: 'Your own Device' })
      try {
        const submitted = page.waitForRequest((request) => request.method() === 'POST' && new URL(request.url()).pathname === codePath)
        await authCard.getByRole('button', { name: 'Submit authorization code', exact: true }).click()
        await submitted
        await deviceCard.getByRole('button', { name: 'Sign in to Device', exact: true }).click()
        await deviceCard.getByText('DEVICE-NEW', { exact: true }).waitFor()
        const received = page.waitForResponse((response) => response.request().method() === 'POST' && new URL(response.url()).pathname === codePath)
        release()
        await (await received).finished()
        await page.evaluate(() => new Promise((resolve) => setTimeout(resolve, 0)))
        await deviceCard.getByText('DEVICE-NEW', { exact: true }).waitFor()
        await deviceCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
        await deviceCard.getByRole('button', { name: startAgain('Device'), exact: true }).waitFor()
      } finally { release() }
    })
    await check('browser authorization never logs or persists codes through the application request fixture', async () => {
      assert.deepEqual(state.errors, [])
      assert.equal(state.requests.some((request) => JSON.stringify(request).includes('synthetic-authorization')), false)
      assert.equal(requested(/^\/api\/providers(?:\/[^/]+)?$/).filter((request) => request.method !== 'GET').length, 0)
    })
    await context.close()
  })

  sections.add(async () => {
    const signIns = { 'claude-code': { authenticated: false, complete: false, polls: 0, flowKind: 'browserAuthorizationCode', expectedCode: 'synthetic-authorization#owned-state' } }
    const { context, page, state, gate } = await open({ clock: true, plugins: [authenticationPlugin('claude-code', 'Claude Code')], providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await check('a browser-code transport timeout keeps native state uncertain and never resubmits automatically', async () => {
      await openProviders(page)
      await authCard.getByRole('button', { name: 'Sign in to Claude Code', exact: true }).click()
      await authCard.getByLabel('Authorization code', { exact: true }).fill(signIns['claude-code'].expectedCode)
      const codePath = '/api/provider-plugins/claude-code/authentication/login/login-1/code'
      const release = gate(new RegExp(`^${codePath}$`))
      try {
        const submitted = page.waitForRequest((request) => request.method() === 'POST' && new URL(request.url()).pathname === codePath)
        await authCard.getByRole('button', { name: 'Submit authorization code', exact: true }).click()
        await submitted
        await page.clock.runFor(60_001)
        await authCard.getByRole('alert').filter({ hasText: 'Authorization code submission could not be confirmed.' }).waitFor()
        assert.equal(await authCard.getByLabel('Authorization code', { exact: true }).count(), 0)
        assert.equal(await authCard.getByRole('button', { name: 'Submit authorization code', exact: true }).count(), 0)
        assert.equal(await authCard.getByRole('button', { name: 'Sign in to Claude Code', exact: true }).count(), 0)
        assert.equal(signIns['claude-code'].codeSubmissions, 1)
      } finally { release() }
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('button', { name: startAgain('Claude Code'), exact: true }).waitFor()
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  for (const variant of [{ flowKind: 'unsupported' }, { flowKind: 'browserAuthorizationCode', challengeUserCode: 'unexpected-device-code' }]) sections.add(async () => {
    const signIns = { 'claude-code': { authenticated: false, complete: false, polls: 0, ...variant } }
    const { context, page, state } = await open({ plugins: [authenticationPlugin('claude-code', 'Claude Code')], providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await check(`an invalid ${variant.flowKind} challenge never exposes an unsupported authorization interface`, async () => {
      await openProviders(page)
      await authCard.getByRole('button', { name: 'Sign in to Claude Code', exact: true }).click()
      await authCard.getByRole('alert').filter({ hasText: 'sign-in returned an invalid receipt' }).waitFor()
      assert.equal(await authCard.getByLabel('Authorization code', { exact: true }).count(), 0)
      assert.equal(await authCard.getByRole('link').count(), 0)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const signIns = { codex: { authenticated: true, complete: false, polls: 0, displayIdentifier: 'before@example.invalid' } }
    const providers = [authenticationProvider('provider-device', 'Initial registry entry', 'codex')]
    const { context, page, state, requested } = await open({ plugins: [authenticationPlugin('codex', 'Device')], providers, providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await openProviders(page)
    await authCard.getByText('before@example.invalid', { exact: true }).waitFor()
    const outcomes = [
      { status: 'cancelled', authenticated: true }, { status: 'failed', authenticated: false },
      { status: 'cancelled', authenticated: true }, { status: 'succeeded', authenticated: true },
      { status: 'expired', authenticated: false },
    ]
    let previousStatus = null
    for (const [index, outcome] of outcomes.entries()) {
      await check(`settled cancellation ${index + 1} (${outcome.status}) refreshes native account and provider registry independently`, async () => {
        const beforeIdentifier = signIns.codex.displayIdentifier
        signIns.codex.cancelStatus = outcome.status === 'expired' ? 410 : 200
        signIns.codex.cancelResult = outcome.status
        signIns.codex.afterCancelAuthenticated = outcome.authenticated
        signIns.codex.afterCancelDisplayIdentifier = `after-${index}@example.invalid`
        signIns.codex.expiresAt = outcome.status === 'expired' ? new Date(0).toISOString() : new Date(Date.now() + 600_000).toISOString()
        await authCard.getByRole('button', { name: previousStatus === 'cancelled' ? startAgain('Device') : signIns.codex.authenticated ? 'Reconnect Device' : 'Sign in to Device', exact: true }).click()
        await authCard.getByText('ABCD-1234', { exact: true }).waitFor()
        const reads = signIns.codex.accountReads ?? 0
        const registryReads = requested(/^\/api\/account\/providers$/).length
        providers[0].name = `Updated registry entry ${index}`
        await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
        previousStatus = outcome.status
        await authCard.getByRole('button', { name: outcome.status === 'cancelled' ? startAgain('Device') : outcome.authenticated ? 'Reconnect Device' : 'Sign in to Device', exact: true }).waitFor()
        assert.equal(await authCard.getByRole('status').filter({ hasText: cancelledNotice('Device') }).count(), outcome.status === 'cancelled' ? 1 : 0,
          'only a cancelled outcome says the provider stays unavailable')
        await page.locator('.provider-list li').filter({ hasText: providers[0].name }).waitFor()
        assert.ok(signIns.codex.accountReads > reads)
        assert.ok(requested(/^\/api\/account\/providers$/).length > registryReads, 'also refreshes the registry when the account became unauthenticated')
        if (outcome.authenticated) await authCard.getByText(signIns.codex.afterCancelDisplayIdentifier, { exact: true }).waitFor()
        else assert.equal(await authCard.getByText('Signed in when last checked', { exact: true }).count(), 0)
        assert.equal(await authCard.getByText(beforeIdentifier, { exact: true }).count(), 0)
        assert.deepEqual(state.errors, [])
      })
    }
    await context.close()
  })

  for (const outcome of [{ status: 'failed', httpStatus: 200, authenticated: false },
    { status: 'succeeded', httpStatus: 200, authenticated: true },
    { status: 'cancelled', httpStatus: 410, authenticated: true }, { status: 'expired', httpStatus: 410, authenticated: false }]) sections.add(async () => {
    const signIns = { codex: { authenticated: true, complete: false, polls: 0, displayIdentifier: 'before@example.invalid',
      pollStatus: outcome.status, pollHttpStatus: outcome.httpStatus, afterPollAuthenticated: outcome.authenticated,
      afterPollDisplayIdentifier: 'after-poll@example.invalid' } }
    const providers = [authenticationProvider('provider-device', 'Initial registry entry', 'codex')]
    const { context, page, state, requested } = await open({ plugins: [authenticationPlugin('codex', 'Device')], providers, providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await openProviders(page)
    await authCard.getByText('before@example.invalid', { exact: true }).waitFor()
    await check(`validated ${outcome.status} poll refreshes authoritative account and registry before another sign-in`, async () => {
      const reads = signIns.codex.accountReads ?? 0, registryReads = requested(/^\/api\/account\/providers$/).length
      providers[0].name = `After ${outcome.status} poll`
      await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).click()
      await authCard.getByRole('button', { name: outcome.authenticated ? 'Reconnect Device' : 'Sign in to Device', exact: true }).waitFor()
      await page.locator('.provider-list li').filter({ hasText: providers[0].name }).waitFor()
      assert.ok(signIns.codex.accountReads > reads)
      assert.ok(requested(/^\/api\/account\/providers$/).length > registryReads)
      if (outcome.authenticated) await authCard.getByText('after-poll@example.invalid', { exact: true }).waitFor()
      else assert.equal(await authCard.getByText('Signed in when last checked', { exact: true }).count(), 0)
      assert.equal(await authCard.getByText('before@example.invalid', { exact: true }).count(), 0)
      assert.equal(await authCard.getByText('ABCD-1234', { exact: true }).count(), 0)
      assert.deepEqual(state.errors, [])
    })
    await check(`returning to the providers after a ${outcome.status} sign-in reads them without waking the native client`, async () => {
      const refreshes = requested(/^\/api\/account\/providers\/codex\/refresh$/).length, reads = requested(/^\/api\/account\/providers$/).length
      await page.getByRole('button', { name: /^Profile and security/ }).click()
      await page.getByRole('button', { name: /^Providers/ }).click()
      while (requested(/^\/api\/account\/providers$/).length === reads) await page.waitForTimeout(20)
      await page.waitForTimeout(200)
      assert.equal(requested(/^\/api\/account\/providers\/codex\/refresh$/).length, refreshes)
    })
    await context.close()
  })

  for (const outcome of [{ status: 'pending', httpStatus: 404 }, { status: 'expired', httpStatus: 410, expiresAt: '1' },
    { status: 'cancelled', httpStatus: 410, expiresAt: '2026-02-30T00:00:00Z' }]) sections.add(async () => {
    const signIns = { codex: { authenticated: true, complete: false, polls: 0, pollStatus: outcome.status,
      pollHttpStatus: outcome.httpStatus, pollExpiresAt: outcome.expiresAt } }
    const { context, page, state } = await open({ plugins: [authenticationPlugin('codex', 'Device')], providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await check(`unattested ${outcome.httpStatus} poll retains the known challenge and cancellation action`, async () => {
      await openProviders(page)
      await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).click()
      await authCard.getByRole('alert').filter({ hasText: 'sign-in status could not be checked.' }).waitFor()
      await authCard.getByText('ABCD-1234', { exact: true }).waitFor()
      assert.equal(await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).count(), 0)
      signIns.codex.pollStatus = 'pending'
      signIns.codex.pollHttpStatus = 200
      signIns.codex.pollExpiresAt = undefined
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).waitFor()
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  for (const outcome of [{ status: 'failed', httpStatus: 200, authenticated: false },
    { status: 'succeeded', httpStatus: 200, authenticated: true },
    { status: 'cancelled', httpStatus: 410, authenticated: true }, { status: 'expired', httpStatus: 410, authenticated: false }]) sections.add(async () => {
    const signIns = { 'claude-code': { authenticated: true, complete: false, polls: 0, displayIdentifier: 'before@example.invalid',
      flowKind: 'browserAuthorizationCode', expectedCode: 'synthetic-authorization#owned-state',
      codeCompletion: outcome.status, codeStatus: outcome.httpStatus, afterCodeAuthenticated: outcome.authenticated,
      afterCodeDisplayIdentifier: 'after-code@example.invalid' } }
    const providers = [authenticationProvider('provider-claude', 'Initial registry entry', 'claude-code')]
    const { context, page, state, requested } = await open({ plugins: [authenticationPlugin('claude-code', 'Claude Code')], providers, providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await openProviders(page)
    await authCard.getByText('before@example.invalid', { exact: true }).waitFor()
    await check(`validated ${outcome.status} code submission refreshes authoritative account and registry`, async () => {
      await authCard.getByRole('button', { name: 'Reconnect Claude Code', exact: true }).click()
      await authCard.getByLabel('Authorization code', { exact: true }).fill(signIns['claude-code'].expectedCode)
      const reads = signIns['claude-code'].accountReads ?? 0, registryReads = requested(/^\/api\/account\/providers$/).length
      providers[0].name = `After ${outcome.status} code`
      await authCard.getByRole('button', { name: 'Submit authorization code', exact: true }).click()
      await authCard.getByRole('button', { name: outcome.authenticated ? 'Reconnect Claude Code' : 'Sign in to Claude Code', exact: true }).waitFor()
      await page.locator('.provider-list li').filter({ hasText: providers[0].name }).waitFor()
      assert.ok(signIns['claude-code'].accountReads > reads)
      assert.ok(requested(/^\/api\/account\/providers$/).length > registryReads)
      if (outcome.authenticated) await authCard.getByText('after-code@example.invalid', { exact: true }).waitFor()
      else assert.equal(await authCard.getByText('Signed in when last checked', { exact: true }).count(), 0)
      assert.equal(await authCard.getByText('before@example.invalid', { exact: true }).count(), 0)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  for (const outcome of [{ status: 'pending', httpStatus: 404 }, { status: 'expired', httpStatus: 410, expiresAt: '1' },
    { status: 'cancelled', httpStatus: 410, expiresAt: '2026-01-01T00:00:00' }]) sections.add(async () => {
    const signIns = { 'claude-code': { authenticated: true, complete: false, polls: 0, flowKind: 'browserAuthorizationCode',
      expectedCode: 'synthetic-authorization#owned-state', codeCompletion: outcome.status, codeStatus: outcome.httpStatus,
      codeExpiresAt: outcome.expiresAt } }
    const { context, page, state } = await open({ plugins: [authenticationPlugin('claude-code', 'Claude Code')], providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await check(`unattested ${outcome.httpStatus} code result preserves uncertain state without another submission`, async () => {
      await openProviders(page)
      await authCard.getByRole('button', { name: 'Reconnect Claude Code', exact: true }).click()
      await authCard.getByLabel('Authorization code', { exact: true }).fill(signIns['claude-code'].expectedCode)
      await authCard.getByRole('button', { name: 'Submit authorization code', exact: true }).click()
      await authCard.getByRole('alert').filter({ hasText: 'Authorization code submission could not be confirmed.' }).waitFor()
      assert.equal(await authCard.getByRole('button', { name: 'Reconnect Claude Code', exact: true }).count(), 0)
      assert.equal(await authCard.getByRole('button', { name: 'Submit authorization code', exact: true }).count(), 0)
      assert.equal(signIns['claude-code'].codeSubmissions, 1)
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await authCard.getByRole('button', { name: startAgain('Claude Code'), exact: true }).waitFor()
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const signIns = { codex: { authenticated: true, complete: false, polls: 0, afterCancelDisplayIdentifier: 'late@example.invalid' },
      'claude-code': { authenticated: false, complete: false, polls: 0, userCode: 'OTHER-CURRENT' } }
    const { context, page, state, gate, requested } = await open({ plugins: [authenticationPlugin('codex', 'Device'), authenticationPlugin('claude-code', 'Other')], providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card').filter({ hasText: 'Your own Device' })
    const otherCard = page.locator('.provider-auth-card').filter({ hasText: 'Your own Other' })
    await page.goto(origin)
    await check('a cancellation settling while Providers is hidden settles only its own card, and is not sent twice', async () => {
      await openProviders(page)
      await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).click()
      await authCard.getByText('ABCD-1234', { exact: true }).waitFor()
      const cancelPath = '/api/provider-plugins/codex/authentication/login/login-1'
      const release = gate(new RegExp(`^${cancelPath}$`))
      try {
        const first = page.waitForRequest((request) => request.method() === 'DELETE' && new URL(request.url()).pathname === cancelPath)
        await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
        const firstRequest = await first
        await page.getByRole('button', { name: /^Sessions/ }).click()
        await page.getByRole('button', { name: /^Providers/ }).click()
        await otherCard.getByRole('button', { name: 'Sign in to Other', exact: true }).click()
        await otherCard.getByText('OTHER-CURRENT', { exact: true }).waitFor()
        await page.getByRole('button', { name: /^Sessions/ }).click()
        const response = page.waitForResponse((candidate) => candidate.request() === firstRequest)
        release()
        await (await response).finished()
        await page.getByRole('button', { name: /^Providers/ }).click()
        await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).waitFor()
        await authCard.getByRole('status').filter({ hasText: cancelledNotice('Device') }).waitFor()
        await otherCard.getByText('OTHER-CURRENT', { exact: true }).waitFor()
        assert.equal(requested(new RegExp(`^${cancelPath}$`)).filter((request) => request.method === 'DELETE').length, 1)
        assert.equal(signIns['claude-code'].cancellations ?? 0, 0)
        assert.deepEqual(state.errors, [])
      } finally { release() }
    })
    await context.close()
  })

  sections.add(async () => {
    const signIns = { codex: { authenticated: true, complete: false, polls: 0, afterCancelAuthenticated: false } }
    const providers = [authenticationProvider('provider-device', 'Before registry retry', 'codex')]
    const { context, page, state, requested } = await open({ plugins: [authenticationPlugin('codex', 'Device')], providers, providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await check('a failed settled registry refresh remains retryable when the fresh account is unauthenticated', async () => {
      await openProviders(page)
      await authCard.getByRole('button', { name: 'Reconnect Device', exact: true }).click()
      await authCard.getByText('ABCD-1234', { exact: true }).waitFor()
      state.providersFail = true
      providers[0].name = 'After explicit registry retry'
      await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      // The list could not be read, so the card keeps its last-known status and says the read failed.
      await page.getByRole('alert').filter({ hasText: 'Controlled registry refresh failure' }).waitFor()
      await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).waitFor()
      await authCard.getByText('Signed in when last checked', { exact: true }).waitFor()
      await page.locator('.provider-list li').filter({ hasText: 'Before registry retry' }).waitFor()
      const registryReads = requested(/^\/api\/account\/providers$/).length
      state.providersFail = false
      await authCard.getByRole('button', { name: 'Check now', exact: true }).click()
      await page.locator('.provider-list li').filter({ hasText: 'After explicit registry retry' }).waitFor()
      await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).waitFor()
      await authCard.getByText('Sign-in required when last checked', { exact: true }).waitFor()
      assert.ok(requested(/^\/api\/account\/providers$/).length > registryReads)
      assert.equal(await page.getByRole('alert').filter({ hasText: 'Controlled registry refresh failure' }).count(), 0)
      assert.equal(await authCard.getByText('Signed in when last checked', { exact: true }).count(), 0)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const signIns = { codex: { authenticated: false, complete: false, polls: 0, afterCancelAuthenticated: false } }
    const providers = [authenticationProvider('provider-device', 'First settlement snapshot', 'codex')]
    const { context, page, state, gate, requested } = await open({ plugins: [authenticationPlugin('codex', 'Device')], providers, providerSignIns: signIns })
    const authCard = page.locator('.provider-auth-card')
    await page.goto(origin)
    await openProviders(page)
    await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).waitFor()
    await check('an older same-provider registry completion cannot retire a newer settlement refresh marker', async () => {
      const beforeReads = requested(/^\/api\/account\/providers$/).length
      const releaseRegistry = gate(/^\/api\/account\/providers$/)
      let releaseCancel = () => {}
      try {
        await authCard.getByRole('button', { name: 'Sign in to Device', exact: true }).click()
        await authCard.getByText('ABCD-1234', { exact: true }).waitFor()
        const firstRegistry = page.waitForRequest((request) => request.method() === 'GET' && new URL(request.url()).pathname === '/api/account/providers')
        await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
        const firstRequest = await firstRegistry
        await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).waitFor()
        await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).click()
        await authCard.getByText('ABCD-1234', { exact: true }).waitFor()
        providers[0].name = 'Second settlement snapshot'
        const cancelPath = '/api/provider-plugins/codex/authentication/login/login-1'
        releaseCancel = gate(new RegExp(`^${cancelPath}$`))
        const cancelled = page.waitForRequest((request) => request.method() === 'DELETE' && new URL(request.url()).pathname === cancelPath)
        await authCard.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
        await cancelled
        await authCard.getByRole('button', { name: 'Cancelling sign-in…', exact: true }).waitFor()
        await page.evaluate(() => { window.__holdReactScheduler = true })
        const cancelResponse = page.waitForResponse((response) => response.request().method() === 'DELETE' && new URL(response.url()).pathname === cancelPath)
        releaseCancel()
        await (await cancelResponse).finished()
        await page.evaluate(() => new Promise((resolve) => setTimeout(resolve, 0)))
        assert.ok(await page.evaluate(() => window.__heldReactScheduler.length > 0), 'second settlement React commit is held')
        const oldResponse = page.waitForResponse((response) => response.request() === firstRequest)
        releaseRegistry()
        const firstSnapshot = await oldResponse
        assert.equal((await firstSnapshot.json()).kinds[0].configurations[0].name, 'First settlement snapshot')
        await firstSnapshot.finished()
        await page.evaluate(() => new Promise((resolve) => setTimeout(resolve, 0)))
        const secondRegistry = page.waitForRequest((request) => request.method() === 'GET' && new URL(request.url()).pathname === '/api/account/providers')
        await page.evaluate(() => window.__releaseReactScheduler())
        await secondRegistry
        await page.locator('.provider-list li').filter({ hasText: 'Second settlement snapshot' }).waitFor()
        await authCard.getByRole('button', { name: startAgain('Device'), exact: true }).waitFor()
        assert.equal(requested(/^\/api\/account\/providers$/).length, beforeReads + 2)
        assert.equal(await authCard.getByText('Signed in when last checked', { exact: true }).count(), 0)
        assert.deepEqual(state.errors, [])
      } finally {
        releaseCancel()
        releaseRegistry()
        await page.evaluate(() => window.__releaseReactScheduler())
      }
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state, requested } = await open({ agents: [] })
    await page.goto(origin)
    await check('Skill Library opens without any agent', async () => {
      await page.getByRole('button', { name: 'Skill Library', exact: true }).click()
      await page.locator('[data-view="skill-library"]').waitFor()
      // The frame renders before the effect that fetches the Mine tab.
      // Wait for the list receipt rather than racing the request observer.
      await page.getByText('You have not written any skills yet.', { exact: true }).waitFor()
      assert.ok(requested(/^\/api\/skills\?origin=user$/).length >= 1)
      assert.equal(requested(/^\/api\/agents\/.+/).length, 0)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  }
  const channelFixture = () => {
    const field = (label) => ({ label, helpText: label + ' help', placeholder: null, required: true })
    const account = { id: uuid(800), name: 'Community bot', type: 'cloak', configuration: {}, authenticationState: 'authenticated',
      authenticationDisplayName: null, voiceFollowTargetUserId: null, enabled: true, revision: 7, createdAt: stamp(0), updatedAt: stamp(0), bindingCount: 2 }
    const binding = { id: uuid(801), accountId: account.id, accountName: account.name, channelType: account.type,
      agentId: agentA, agentName: 'Alpha agent', conversationId: alpha, providerId: 'provider-a', providerName: 'Fixture provider',
      selectedModel: 'fixture-model', reasoningEffort: null, displayName: 'Text room', conversationKind: 'group', nativeScopeId: 'server',
      nativeConversationId: 'text-room', nativeThreadId: null, routingMode: 'single', channelMode: 'text', requireAgentName: false, multiUser: false, voiceCoalescing: false, voiceStopPhrases: [], nodeRestricted: true, projectId: null, projectName: null, attachDiff: false,
      showThinking: true, showTokenUsage: true, enabled: true, nativeAvailable: true, nativeAvailabilityReason: null,
      nativeObservedAt: null, revision: 3, createdAt: stamp(0), updatedAt: stamp(0), disabledTools: [], activeMemory: false, activeMemorySummarize: 'agent', allowMemoryLookups: false, sidechatEnabled: false,
      allowedUsers: [{ id: uuid(850), nativeUserId: 'speaker', displayName: 'Speaker', enabled: true, createdAt: stamp(0), updatedAt: stamp(0) },
        { id: uuid(851), nativeUserId: 'outside-disabled', displayName: 'Outside disabled', enabled: false, createdAt: stamp(0), updatedAt: stamp(0) },
        { id: uuid(852), nativeUserId: 'outside-enabled', displayName: 'Outside enabled', enabled: true, createdAt: stamp(0), updatedAt: stamp(0) }] }
    const person = (nativeUserId, displayName) => ({ nativeUserId, displayName, muted: false, deafened: false,
      serverMuted: false, serverDeafened: false, reconnecting: false })
    const entry = (nativeConversationId, name, kind, nativeType, canBind = true) => ({ nativeConversationId, name, kind, nativeType,
      parentId: null, canBind, availabilityNote: canBind ? null : 'This native channel type cannot be bound.' })
    return { plugins: [{ type: account.type, displayName: 'Cloak',
      capabilityNames: ['authentication', 'inboundText', 'inboundGroupMessages', 'inboundThreads', 'voiceControl'],
      configurationFields: [{ key: 'token', label: 'Access token', kind: 'secret', required: true, helpText: 'Write-only fixture credential', minimum: null, maximum: null, maximumLength: 100 }],
      bindingPresentation: { helpText: 'Exact routing', displayName: field('Display name'), allowedUsers: field('Allowed users'), direct: null,
        group: { label: 'Channel', helpText: 'Channel routing', conversationId: field('Channel ID'), scopeId: field('Server ID'), threadId: null,
          subconversations: { label: 'Forum', helpText: 'One conversation per native forum child.' } }, discoverTopology: false } }],
      accounts: [account, { ...account, id: uuid(807), name: 'Second bot', bindingCount: 0 }],
      bindings: [binding, { ...binding, id: uuid(802), displayName: 'Voice room', channelMode: 'voice', nativeConversationId: 'voice-room', requireAgentName: true }],
      voice: { status: 'disconnected', scopeId: null, conversationId: null, joinedAt: null, participants: [], mediaReady: false, mediaState: 'disconnected', canListen: false, canSpeak: false, movedFromAnotherAdministrator: false },
      roster: { context: { sessionId: uuid(900), scopeId: 'server', conversationId: 'voice-room', joinedAt: stamp(1), observedAt: stamp(2),
        participants: [person('speaker', 'Speaker'), person('guest', 'Guest')] } },
      directory: [...Array.from({ length: 205 }, (_, index) => entry('archive-' + index, 'Archive room ' + index, 'text', 0)),
        entry('new-room', 'Native new room', 'text', 0), entry('lounge-voice', 'Native voice lounge', 'voice', 1),
        entry('forum', 'Native forum', 'forum', 4), entry('category', 'Native unsupported space', 'unsupported', 777, false),
        entry('calendar', 'Native calendar', 'unsupported', 2, false)],
      users: [{ nativeUserId: 'native-alice', username: 'alice', displayName: 'Alice', nickname: 'Ali', isBot: false,
        avatarUrl: 'https://avatars.invalid/alice.png' },
        { nativeUserId: 'native-bob', username: 'bob', displayName: 'Bob', nickname: null, isBot: false, avatarUrl: null }],
      channelNames: { [binding.id]: { name: 'lobby', observedAt: stamp(5), state: 'current' } }, nameReads: 0,
      authReads: 0, voiceReads: 0, directoryReads: 0, memberReads: [], accessWrites: [], accessConflict: false, chatModels: {}, writes: [] }
  }

  sections.add(async () => {
    const channels = { ...channelFixture(), accounts: [], bindings: [] }
    const { context, page } = await open({ channels })
    await check('empty bindings lead to channel setup, including a fresh link to the registry', async () => {
      await page.goto(origin + '/#/channel-bindings')
      await page.locator('.workspace-content').getByRole('link', { name: 'Settings → Channels' }).click()
      await page.waitForURL('**/#/settings/channels')
      const selected = page.locator('.settings-registry-tabs [aria-current="true"]')
      await selected.filter({ hasText: 'Channels' }).waitFor()
      const fresh = await open({ channels })
      try {
        await fresh.page.goto(page.url())
        await fresh.page.locator('.settings-registry-tabs [aria-current="true"]').filter({ hasText: 'Channels' }).waitFor()
      } finally { await fresh.context.close() }
    })
    await context.close()
  })

  sections.add(async () => {
    const channels = channelFixture()
    const { context, page, state, gate } = await open({ channels, providers: [authenticationProvider('provider-a', 'Fixture provider', 'codex')] })
    const selectBinding = async (name) => {
      await page.getByRole('complementary', { name: 'Binding directory', exact: true }).getByRole('button', { name: new RegExp('^' + name) }).click()
    }
    await page.goto(origin)
    await page.getByRole('heading', { name: 'Alpha conversation' }).waitFor()
    await page.locator('#message').fill('Keep Chat draft')
    await check('Channel Bindings sits between Skill Library and Settings and owns routing controls exclusively', async () => {
      const labels = await page.locator('.primary-navigation button').allInnerTexts()
      assert.equal(labels[labels.indexOf('Skill Library') + 1], 'Channel Bindings')
      assert.equal(labels[labels.indexOf('Channel Bindings') + 1], 'Settings')
      await page.getByRole('button', { name: 'Settings', exact: true }).click()
      const authenticated = page.waitForResponse((response) => new URL(response.url()).pathname === `/api/channel-accounts/${uuid(800)}/authentication`)
      await page.getByRole('button', { name: 'Channels', exact: true }).click()
      await authenticated
      await page.getByRole('heading', { name: 'Authentication', exact: true }).waitFor()
      assert.equal(await page.getByRole('button', { name: 'Add binding', exact: true }).count(), 0)
      assert.equal(await page.getByRole('button', { name: 'Bindings for Community bot', exact: true }).count(), 0)
      await page.getByLabel('Access token *', { exact: true }).fill('synthetic-secret')
      await page.locator('.channel-account-card .provider-card-select[aria-current="true"]').click()
      assert.equal(await page.getByRole('dialog').count(), 0)
      await page.getByRole('button', { name: 'Channel Bindings', exact: true }).click()
      await page.getByRole('button', { name: 'Keep editing' }).click()
      assert.equal(await page.getByLabel('Access token *', { exact: true }).inputValue(), 'synthetic-secret')
      const authReads = channels.authReads
      await page.getByRole('button', { name: 'Channel Bindings', exact: true }).click()
      await page.getByRole('dialog').getByRole('button', { name: 'Discard', exact: true }).click()
      await selectBinding('Text room')
      await page.getByRole('button', { name: 'Edit Text room', exact: true }).waitFor()
      // The channel is named as Cloak lists it (read once on opening, the stored name being old), never by its ID.
      await page.getByText('#lobby (Cloak does not send the server’s name)', { exact: true }).waitFor()
      assert.ok(channels.nameReads >= 1)
      assert.equal(await page.locator('.channel-binding').getByText('text-room').count(), 0)
      await selectBinding('Voice room')
      await page.getByText('Channel name not available while the Cloak account is offline', { exact: true }).waitFor()
      await selectBinding('Text room')
      await page.getByRole('button', { name: 'Edit Text room', exact: true }).waitFor()
      assert.equal(new URL(page.url()).hash, '#/channel-bindings')
      assert.equal(await page.getByRole('heading', { name: 'Authentication', exact: true }).count(), 0)
      assert.equal(await page.locator('#channel-account-toggle').count(), 0)
      assert.equal(channels.authReads, authReads)
      assert.equal(await page.locator('.configuration-workspaces').count(), 1)
      await page.getByRole('button', { name: 'Settings', exact: true }).click()
      assert.equal(await page.getByLabel('Access token *', { exact: true }).inputValue(), '')
      assert.equal(await page.getByRole('heading', { name: 'Adapter runtime', exact: true }).count(), 1)
    })
    await check('binding drafts and held revisioned saves survive page changes without duplicate mutations', async () => {
      await page.getByRole('button', { name: 'Channel Bindings', exact: true }).click()
      await selectBinding('Text room')
      await page.getByRole('button', { name: 'Edit Text room', exact: true }).click()
      await page.getByLabel('Display name', { exact: true }).fill('Edited room')
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      assert.equal(await page.locator('#message').inputValue(), 'Keep Chat draft')
      await page.getByRole('button', { name: 'Channel Bindings', exact: true }).click()
      assert.equal(await page.getByLabel('Display name', { exact: true }).inputValue(), 'Edited room')
      const release = gate(new RegExp(`/api/channel-bindings/${uuid(801)}$`))
      try {
        const pending = page.waitForRequest((request) => request.method() === 'PUT' && new URL(request.url()).pathname === `/api/channel-bindings/${uuid(801)}`)
        await page.getByRole('button', { name: 'Save binding', exact: true }).click()
        await pending
        await page.getByRole('button', { name: 'Settings', exact: true }).click()
        const saved = page.waitForResponse((response) => response.request().method() === 'PUT' && new URL(response.url()).pathname === `/api/channel-bindings/${uuid(801)}`)
        release(); await (await saved).finished()
        await page.getByRole('status').filter({ hasText: 'Channel binding updated.' }).waitFor()
        await page.getByRole('button', { name: 'Channel Bindings', exact: true }).click()
        await page.getByRole('button', { name: 'Edit Edited room', exact: true }).waitFor()
        assert.equal(channels.writes.length, 1)
        assert.equal(channels.writes[0].body.expectedRevision, 3)
        assert.equal(channels.writes[0].body.allowedUsers.find(user => user.nativeUserId === 'speaker').enabled, true)
        assert.equal(channels.writes[0].body.allowedUsers.find(user => user.nativeUserId === 'outside-disabled').enabled, false)
        assert.equal(await page.locator('#channel-binding-panel').isVisible(), false)
      } finally { release() }
    })
    await check('a binding changed elsewhere keeps the typed edits, saves after Refresh bindings and returns focus', async () => {
      const writes = channels.writes.length, name = page.getByLabel('Display name', { exact: true })
      const focused = (label) => page.waitForFunction((label) => (document.activeElement?.getAttribute('aria-label')
        ?? document.activeElement?.textContent) === label, label)
      // Save is disabled until the editor has read the provider's models, and a disabled button takes no focus: the key
      // press would go nowhere.
      const saveBinding = async () => {
        await page.getByRole('button', { name: 'Save binding', exact: true }).and(page.locator(':enabled')).focus()
        await page.keyboard.press('Enter')
      }
      await page.getByRole('button', { name: 'Edit Edited room', exact: true }).focus()
      await page.keyboard.press('Enter')
      await name.fill('Renamed room')
      // A /new in the channel: the server counts it as a revision of the binding.
      channels.bindings = channels.bindings.map(binding => binding.id === uuid(801) ? { ...binding, revision: binding.revision + 1 } : binding)
      await saveBinding()
      await page.getByRole('alert').filter({ hasText: 'Channel binding changed since it was loaded.' }).waitFor()
      await focused('Save binding')
      await page.getByRole('button', { name: 'Refresh bindings', exact: true }).focus()
      await page.keyboard.press('Enter')
      await page.getByRole('status').filter({ hasText: 'This binding changed after you opened it.' }).waitFor()
      await focused('Refresh bindings')
      assert.equal(await name.inputValue(), 'Renamed room')
      await saveBinding()
      await page.getByRole('status').filter({ hasText: 'Channel binding updated.' }).waitFor()
      assert.equal(channels.writes.length, writes + 1)
      assert.equal(channels.writes.at(-1).body.displayName, 'Renamed room')
      // The save disabled the button it was made from and closed the form: focus is on the button that opened it.
      await focused('Edit Renamed room')
      // An access switch is disabled while its write runs and has the focus again afterwards.
      const access = page.getByRole('checkbox', { name: 'Allow Speaker', exact: true })
      await access.focus()
      await page.keyboard.press('Space')
      await page.getByRole('status').filter({ hasText: 'Binding access updated.' }).waitFor()
      await focused('Allow Speaker')
      await page.keyboard.press('Space')
      await page.waitForFunction(() => document.querySelector('[aria-label="Allow Speaker"]').checked)
      await page.getByRole('button', { name: 'Edit Renamed room', exact: true }).click()
      await name.fill('Edited room')
      await page.getByRole('button', { name: 'Save binding', exact: true }).click()
      await page.getByRole('button', { name: 'Edit Edited room', exact: true }).waitFor()
    })
    await check('new binding drafts retain their selected account across refresh and page changes', async () => {
      const creates = state.requests.filter(request => request.method === 'POST' && request.path === '/api/channel-bindings').length
      await page.getByRole('button', { name: 'Add binding', exact: true }).click()
      await page.getByLabel('Channel account', { exact: true }).selectOption(uuid(807))
      await page.getByLabel('Display name', { exact: true }).fill('Cross-account draft')
      await page.getByLabel('Server ID', { exact: true }).fill('second-server')
      await page.getByLabel('Channel ID', { exact: true }).fill('second-channel')
      await page.getByLabel('Allowed users', { exact: true }).fill('second-user')
      await page.getByRole('button', { name: 'Refresh bindings', exact: true }).click()
      assert.equal(await page.getByLabel('Channel account', { exact: true }).inputValue(), uuid(807))
      assert.equal(await page.getByLabel('Display name', { exact: true }).inputValue(), 'Cross-account draft')
      await page.getByRole('button', { name: 'Settings', exact: true }).click()
      await page.getByRole('button', { name: 'Channel Bindings', exact: true }).click()
      assert.equal(await page.getByLabel('Channel account', { exact: true }).inputValue(), uuid(807))
      assert.equal(await page.getByLabel('Display name', { exact: true }).inputValue(), 'Cross-account draft')
      assert.equal(await page.getByLabel('Server ID', { exact: true }).inputValue(), 'second-server')
      assert.equal(await page.getByLabel('Channel ID', { exact: true }).inputValue(), 'second-channel')
      assert.equal(await page.getByLabel('Allowed users', { exact: true }).inputValue(), 'second-user')
      assert.equal(state.requests.filter(request => request.method === 'POST' && request.path === '/api/channel-bindings').length, creates)
      await page.getByRole('button', { name: 'Cancel', exact: true }).click()
      await selectBinding('Edited room')
    })
    await check('native directory and member discovery supplement manual fields and create the selected binding', async () => {
      // Opening the form focuses its first field in the next frame. Hold that frame until the user has
      // moved on: the late focus must not pull typing back into Display name (an intermittent failure).
      await page.evaluate(() => {
        const held = []
        window.__heldFrames = held
        window.__nativeFrame = window.requestAnimationFrame
        window.requestAnimationFrame = (callback) => { held.push(callback); return held.length }
      })
      await page.getByRole('button', { name: 'Add binding', exact: true }).click()
      await page.getByLabel('Display name', { exact: true }).fill('New room')
      await page.getByLabel('Server ID', { exact: true }).focus()
      await page.evaluate(() => {
        window.requestAnimationFrame = window.__nativeFrame
        for (const callback of window.__heldFrames.splice(0)) callback(performance.now())
      })
      assert.equal(await page.evaluate(() => document.activeElement?.getAttribute('aria-label')), 'Server ID', 'focus stays where the user moved it')
      await page.getByLabel('Server ID', { exact: true }).fill('server')
      assert.equal(await page.getByLabel('Display name', { exact: true }).inputValue(), 'New room')
      // Members can be searched before a channel is chosen: a blank Channel ID is no channel filter.
      assert.equal(await page.getByLabel('Channel ID', { exact: true }).inputValue(), '')
      const blankChannelSearch = page.locator('.channel-binding-form .channel-member-search')
      await blankChannelSearch.getByLabel('Member name prefix', { exact: true }).fill('Ali')
      await blankChannelSearch.getByRole('button', { name: 'Search members', exact: true }).click()
      await blankChannelSearch.getByRole('button', { name: 'Add member native-alice', exact: true }).waitFor()
      assert.equal(await blankChannelSearch.getByRole('alert').count(), 0)
      assert.deepEqual(channels.memberReads.at(-1), { scopeId: 'server', query: 'Ali', channelId: null })
      const directory = page.locator('.channel-directory-picker')
      try { await directory.getByRole('button', { name: 'Load channels', exact: true }).click() }
      catch (error) {
        const form = await page.locator('.channel-binding-form').evaluateAll(forms => forms.map(form => ({
          hidden: form.closest('#channel-binding-panel')?.hidden,
          fields: [...form.querySelectorAll('input,select,textarea')].map(field => ({ label: field.getAttribute('aria-label') || field.id,
            value: field.value, disabled: field.disabled })),
          buttons: [...form.querySelectorAll('button')].map(button => ({ label: button.textContent, disabled: button.disabled })),
        })))
        throw new Error(`${error.message}\nDirectory admission diagnostics: ${JSON.stringify({ form, errors: state.errors,
          alerts: await page.getByRole('alert').allTextContents(), writes: channels.writes })}`)
      }
      await directory.getByText('Showing 200 of 210 matching channels · 210 total.', { exact: true }).waitFor()
      assert.equal(await directory.getByRole('button', { name: /^Select channel / }).count(), 200)
      await directory.getByRole('button', { name: 'Show more channels', exact: true }).click()
      assert.equal(await directory.getByRole('button', { name: 'Select channel category', exact: true }).isDisabled(), true)
      assert.equal(await directory.getByRole('button', { name: 'Select channel calendar', exact: true }).isDisabled(), true)
      await directory.getByLabel('Channel type', { exact: true }).selectOption('voice')
      await directory.getByRole('button', { name: 'Select channel lounge-voice', exact: true }).click()
      const bindingName = page.getByLabel('Display name', { exact: true })
      assert.equal(await bindingName.inputValue(), 'New room', 'a directory selection preserves a custom name')
      await bindingName.fill('')
      await directory.getByRole('button', { name: 'Select channel lounge-voice', exact: true }).click()
      assert.equal(await bindingName.inputValue(), 'Native voice lounge')
      assert.equal(await page.getByLabel('Channel ID', { exact: true }).inputValue(), 'lounge-voice')
      assert.equal(await page.getByLabel('Channel format', { exact: true }).inputValue(), 'voice')
      await directory.getByLabel('Channel type', { exact: true }).selectOption('text')
      await directory.getByLabel('Filter channel names or IDs', { exact: true }).fill('Native new room')
      await directory.getByRole('button', { name: 'Select channel new-room', exact: true }).click()
      assert.equal(await page.getByLabel('Channel ID', { exact: true }).inputValue(), 'new-room')
      assert.equal(await bindingName.inputValue(), 'Native new room', 'an automatic name follows the selected channel')
      await bindingName.fill('New room')
      assert.equal(await page.getByLabel('Channel format', { exact: true }).inputValue(), 'text')
      const memberSearch = page.locator('.channel-binding-form .channel-member-search')
      await memberSearch.getByLabel('Member name prefix', { exact: true }).fill('Ali')
      await memberSearch.getByRole('button', { name: 'Search members', exact: true }).click()
      await memberSearch.getByRole('button', { name: 'Add member native-alice', exact: true }).click()
      assert.equal(await page.getByLabel('Allowed users', { exact: true }).inputValue(), 'native-alice | Ali')
      // A member that cannot be added is reported once, beside the member search.
      await page.getByLabel('Allowed users', { exact: true }).fill('dup\ndup')
      await memberSearch.getByRole('button', { name: 'Add member native-alice', exact: true }).click()
      await memberSearch.getByRole('alert').filter({ hasText: "Allowed user ID 'dup' is repeated." }).waitFor()
      assert.equal(await page.getByRole('alert').filter({ hasText: 'is repeated' }).count(), 1)
      await page.getByLabel('Allowed users', { exact: true }).fill('native-alice | Ali\nmanual-user')
      assert.deepEqual(channels.memberReads.at(-1), { scopeId: 'server', query: 'Ali', channelId: 'new-room' })
      try {
        await Promise.all([
          page.waitForRequest(request => request.method() === 'POST' && new URL(request.url()).pathname === '/api/channel-bindings', { timeout: 5000 }),
          page.waitForResponse(response => response.request().method() === 'POST' && new URL(response.url()).pathname === '/api/channel-bindings', { timeout: 5000 }),
          page.getByRole('button', { name: 'Create binding', exact: true }).click(),
        ])
        await page.getByRole('button', { name: 'Edit New room', exact: true }).waitFor()
      } catch (error) {
        const invalid = await page.locator('.channel-binding-form').evaluateAll(forms => forms.flatMap(form => [...form.querySelectorAll(':invalid')]
          .map(field => ({ label: field.getAttribute('aria-label') || field.id || field.name, value: field.value, message: field.validationMessage }))))
        throw new Error(`${error.message}\nCreate diagnostics: ${JSON.stringify({ invalid, errors: state.errors,
          alerts: await page.getByRole('alert').allTextContents(), writes: channels.writes })}`)
      }
      assert.equal(channels.writes.at(-1).body.expectedRevision, null)
      assert.equal(channels.writes.at(-1).body.allowedUsers[0].nativeUserId, 'native-alice')
      assert.equal(channels.writes.at(-1).body.allowedUsers[1].nativeUserId, 'manual-user')
    })
    await check('dedicated binding page retains voice, removal, open-chat and navigation actions for the selected row', async () => {
      await selectBinding('Voice room')
      await page.getByRole('button', { name: 'Join voice', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Joined the voice channel.' }).waitFor()
      await page.getByRole('button', { name: 'Leave voice', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Left the voice channel.' }).waitFor()
      await selectBinding('New room')
      await page.getByRole('button', { name: 'Remove New room', exact: true }).click()
      await page.getByRole('button', { name: 'Confirm remove', exact: true }).click()
      await page.getByRole('button', { name: 'Edit New room', exact: true }).waitFor({ state: 'detached' })
      await selectBinding('Edited room')
      await page.getByRole('button', { name: 'Open chat for Edited room', exact: true }).click()
      await page.getByRole('heading', { name: 'Alpha conversation' }).waitFor()
      assert.equal(await page.locator('#message').inputValue(), 'Keep Chat draft')
      await page.getByRole('button', { name: 'Channel Bindings', exact: true }).click()
      await page.goBack(); await page.locator('[data-view="chat"]').waitFor()
      await page.goForward(); await page.locator('[data-view="channel-bindings"]').waitFor()
      await page.reload()
      await selectBinding('Edited room')
      await page.getByRole('button', { name: 'Edit Edited room', exact: true }).waitFor()
      assert.equal(await page.getByRole('button', { name: 'Channel Bindings', exact: true }).getAttribute('aria-current'), 'page')
      assert.deepEqual(state.errors, [])
    })
    await check('the bot in another Administrator\'s room shows only as in use there; joining this room says it moved it', async () => {
      channels.voice = { status: 'otherAdministrator', scopeId: null, conversationId: null, joinedAt: null, participants: [],
        mediaReady: false, mediaState: 'disconnected', canListen: false, canSpeak: false, movedFromAnotherAdministrator: false }
      await selectBinding('Voice room')
      await page.getByText('in use in another Administrator’s room', { exact: true }).waitFor()
      // Leave acts only on this binding's room, so none is offered for theirs.
      assert.equal(await page.getByRole('button', { name: /^Leave/ }).count(), 0)
      await page.getByRole('button', { name: 'Join voice', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Joined the voice channel. The bot left another Administrator’s room to join it.' }).waitFor()
      await page.getByText('joined · 2 participants · duplex media ready', { exact: true }).waitFor()
      await page.getByRole('button', { name: 'Leave voice', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Left the voice channel.' }).waitFor()
      await page.getByText('not joined', { exact: true }).waitFor()
    })
    await check('current voice users change through ACL-only revisioned writes while an independent Chat model remains current', async () => {
      await selectBinding('Voice room')
      const before = structuredClone(channels.bindings.find(binding => binding.id === uuid(802)))
      await page.getByRole('button', { name: 'Open voice transcript for Voice room', exact: true }).click()
      const model = page.locator('#conversation-model')
      await model.waitFor({ state: 'attached' })
      const savedModel = page.waitForResponse(response => response.request().method() === 'PUT'
        && new URL(response.url()).pathname === `/api/conversations/${alpha}/provider-selection`)
      const holdSelection = gate(/\/provider-selection$/)
      const submissionCount = () => state.requests.filter(request => /\/(turns|edit-turn|queue)$/.test(request.path) && request.method === 'POST').length
      const sentBefore = submissionCount()
      const composer = page.locator('#message')
      try {
        await composer.fill('Keep this draft while changing models')
        await chooseModel(page, 'secondary-model')
        await page.locator('#selection-pending').waitFor()
        assert.equal(await page.locator('.message-submit').isDisabled(), true)
        await composer.press('Enter')
        assert.equal(await composer.inputValue(), 'Keep this draft while changing models')
        assert.equal(submissionCount(), sentBefore)
      } finally { holdSelection() }
      await savedModel
      await page.locator('#selection-pending').waitFor({ state: 'detached' })
      assert.equal(await composer.inputValue(), 'Keep this draft while changing models')
      assert.equal(submissionCount(), sentBefore)
      await composer.fill('')
      // The select is controlled by the saved selection, which applies once the page has read the PUT
      // response (after waitForResponse resolves): wait for it rather than reading the pre-save value.
      await page.waitForFunction(() => document.querySelector('#conversation-model')?.value === 'secondary-model')
      assert.equal(channels.bindings.find(binding => binding.id === uuid(802)).revision, before.revision)
      await page.getByRole('button', { name: 'Channel Bindings', exact: true }).click()
      await selectBinding('Voice room')
      await page.getByRole('button', { name: 'Join voice', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Joined the voice channel.' }).waitFor()
      // The join has already read the roster, and Refresh replaces it with the loading state before its own read
      // lands. Hold that read until the loading state shows, so the roster checked below is the refreshed one and
      // not the one about to be replaced.
      const refreshed = gate(new RegExp(`/api/channel-bindings/${uuid(802)}/voice/participants$`))
      try {
        await page.getByRole('button', { name: 'Refresh participants', exact: true }).click()
        await page.locator('.binding-voice-roster').getByRole('status').filter({ hasText: 'Loading participants…' }).waitFor()
      } finally { refreshed() }
      const guest = page.getByRole('checkbox', { name: 'Allow voice participant Guest', exact: true })
      await guest.waitFor()
      assert.equal(await guest.isChecked(), false)
      assert.equal(await page.getByRole('list', { name: 'Current voice participants', exact: true }).getByRole('listitem').count(), 2)
      const fullWrites = channels.writes.length
      const response = page.waitForResponse(value => value.request().method() === 'PUT'
        && new URL(value.url()).pathname === `/api/channel-bindings/${uuid(802)}/allowed-users`)
      await guest.click(); await response
      await page.getByRole('status').filter({ hasText: 'Binding access updated.' }).waitFor()
      assert.equal(await guest.isChecked(), true)
      const attempted = channels.accessWrites.at(-1)
      assert.deepEqual(Object.keys(attempted.body).sort(), ['allowedUsers', 'expectedRevision'])
      assert.equal(attempted.body.expectedRevision, before.revision)
      assert.deepEqual(attempted.body.allowedUsers.find(user => user.nativeUserId === 'outside-disabled'),
        { nativeUserId: 'outside-disabled', displayName: 'Outside disabled', enabled: false })
      assert.equal(attempted.body.allowedUsers.find(user => user.nativeUserId === 'outside-enabled').enabled, true)
      const after = channels.bindings.find(binding => binding.id === uuid(802))
      assert.equal(after.allowedUsers.find(user => user.nativeUserId === 'guest').enabled, true)
      assert.equal(after.selectedModel, 'secondary-model')
      for (const field of ['displayName', 'nativeScopeId', 'nativeConversationId', 'routingMode', 'channelMode']) assert.equal(after[field], before[field])
      assert.equal(channels.writes.length, fullWrites)
    })
    await check('a failed member access write reports the conflict without a false selection receipt or retry', async () => {
      const search = page.locator('.binding-access-panel .channel-member-search')
      await search.getByLabel('Member name prefix', { exact: true }).fill('Bob')
      await search.getByRole('button', { name: 'Search members', exact: true }).click()
      await search.getByRole('button', { name: 'Add member native-bob', exact: true }).waitFor()
      const writes = channels.accessWrites.length
      channels.accessConflict = true
      try {
        const rejected = page.waitForResponse(response => response.request().method() === 'PUT'
          && new URL(response.url()).pathname === `/api/channel-bindings/${uuid(802)}/allowed-users`)
        await search.getByRole('button', { name: 'Add member native-bob', exact: true }).click()
        assert.equal((await rejected).status(), 409)
        await page.locator('.workspace-feedback.error').filter({ hasText: 'Binding revision conflict.' }).waitFor()
        await page.locator('.binding-access-panel').getByRole('alert').filter({ hasText: 'Access update was not confirmed.' }).waitFor()
        assert.equal(await search.getByRole('status').filter({ hasText: 'Added Bob.' }).count(), 0)
        await page.waitForTimeout(150)
        assert.equal(channels.accessWrites.length, writes + 1)
        assert.equal(channels.bindings.find(binding => binding.id === uuid(802)).allowedUsers.some(user => user.nativeUserId === 'native-bob'), false)
      } finally { channels.accessConflict = false }
    })
    await check('full manual binding edits disable live access writes until the edit is saved or cancelled', async () => {
      await page.getByRole('button', { name: 'Edit Voice room', exact: true }).click()
      const writes = channels.accessWrites.length
      assert.equal(await page.getByRole('checkbox', { name: 'Allow voice participant Guest', exact: true }).isDisabled(), true)
      assert.equal(await page.locator('.binding-access-panel').getByRole('checkbox', { name: 'Allow Speaker', exact: true }).isDisabled(), true)
      const users = page.getByLabel('Allowed speakers', { exact: true })
      await users.fill((await users.inputValue()) + '\ndraft-only')
      assert.equal(channels.bindings.find(binding => binding.id === uuid(802)).allowedUsers.some(user => user.nativeUserId === 'draft-only'), false)
      assert.equal(channels.accessWrites.length, writes)
      await page.getByRole('button', { name: 'Cancel', exact: true }).click()
      assert.equal(await page.getByRole('checkbox', { name: 'Allow voice participant Guest', exact: true }).isEnabled(), true)
    })
    await check('off-room and late voice rosters cannot expose another binding participant selector', async () => {
      const correct = structuredClone(channels.roster)
      channels.roster = { context: { ...correct.context, conversationId: 'another-room' } }
      await page.getByRole('button', { name: 'Refresh participants', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Live participants unavailable: Voice participants do not match this binding.' }).waitFor()
      assert.equal(await page.getByRole('checkbox', { name: /^Allow voice participant / }).count(), 0)
      channels.roster = correct
      await page.getByRole('button', { name: 'Refresh participants', exact: true }).click()
      await page.getByRole('checkbox', { name: 'Allow voice participant Guest', exact: true }).waitFor()
      channels.roster = { context: { ...correct.context, participants: [{ ...correct.context.participants[0], nativeUserId: 'late-user', displayName: 'Late stale user' }] } }
      const release = gate(new RegExp(`/api/channel-bindings/${uuid(802)}/voice/participants$`))
      const writes = channels.accessWrites.length
      try {
        const pending = page.waitForRequest(request => new URL(request.url()).pathname === `/api/channel-bindings/${uuid(802)}/voice/participants`)
        await page.getByRole('button', { name: 'Refresh participants', exact: true }).click(); await pending
        await selectBinding('Edited room')
        release(); await page.waitForTimeout(150)
        assert.equal(await page.getByRole('checkbox', { name: 'Allow voice participant Late stale user', exact: true }).count(), 0)
        assert.equal(await page.getByRole('checkbox', { name: /^Allow voice participant / }).count(), 0)
        assert.equal(channels.accessWrites.length, writes)
      } finally { release(); channels.roster = correct }
    })
    await check('a delayed account creation cannot close a newer provider draft after leaving account settings', async () => {
      await page.getByRole('button', { name: 'Settings', exact: true }).click()
      await page.locator('#channel-account-toggle').click()
      await page.locator('#channel-account-name').fill('Created account')
      const release = gate(/^\/api\/channel-accounts$/)
      try {
        const pending = page.waitForRequest((request) => request.method() === 'POST' && new URL(request.url()).pathname === '/api/channel-accounts')
        await page.getByRole('button', { name: 'Create account', exact: true }).click(); await pending
        await page.getByRole('button', { name: 'Channel Bindings', exact: true }).click()
        await page.getByRole('button', { name: 'Settings', exact: true }).click()
        await page.getByRole('button', { name: 'Providers', exact: true }).click()
        await page.getByRole('button', { name: /Add provider/ }).click()
        await page.locator('#provider-name').fill('New provider draft')
        const saved = page.waitForResponse((response) => response.request().method() === 'POST' && new URL(response.url()).pathname === '/api/channel-accounts')
        release(); await (await saved).finished()
        await page.waitForTimeout(100)
        assert.equal(await page.locator('#provider-name').inputValue(), 'New provider draft')
        assert.deepEqual(state.errors, [])
      } finally { release() }
    })
    await context.close()
  })

  sections.add(async () => {
    const channels = channelFixture()
    channels.accounts.push(...Array.from({ length: 6 }, (_, index) => ({ ...channels.accounts[0], id: uuid(810 + index), name: 'Community account ' + index, bindingCount: 1 })))
    channels.bindings.push(...Array.from({ length: 6 }, (_, index) => ({ ...channels.bindings[0], id: uuid(830 + index),
      displayName: 'Overflow binding ' + index, accountId: uuid(810 + index), accountName: 'Community account ' + index,
      nativeConversationId: 'overflow-' + index })))
    const { context, page, state } = await open({ channels, viewport: { width: 360, height: 800 },
      providers: [authenticationProvider('provider-a', 'Fixture provider', 'codex')] })
    await page.goto(origin + '/#/channel-bindings')
    await check('phone Channel Bindings keeps every binding row reachable and binding forms within the page', async () => {
      // Phones show one pane: the detail first, the directory behind its back control.
      const rail = page.getByRole('complementary', { name: 'Binding directory', exact: true })
      const showDirectory = () => page.getByRole('button', { name: 'Bindings', exact: true }).click()
      await showDirectory()
      await rail.getByRole('button', { name: /^Overflow binding 5/ }).waitFor()
      const list = rail.locator('.workspace-list[aria-label="Channel bindings"]')
      // Every row stays reachable: the list either shows all rows or scrolls inside the directory pane.
      const reach = await list.evaluate((element) => ({ height: element.clientHeight, scroll: element.scrollHeight,
        scrolls: ['auto', 'scroll'].includes(getComputedStyle(element).overflowY) }))
      assert.ok(reach.height > 60 && (reach.scroll <= reach.height + 1 || reach.scrolls), 'every binding row is reachable in the directory pane')
      await rail.getByRole('button', { name: /^Overflow binding 5/ }).scrollIntoViewIfNeeded()
      assert.ok(await rail.getByRole('button', { name: /^Overflow binding 5/ }).isVisible())
      await rail.getByRole('button', { name: /^Overflow binding 5/ }).click()
      assert.equal(new URL(page.url()).hash, '#/channel-bindings')
      await page.getByRole('button', { name: 'Edit Overflow binding 5', exact: true }).waitFor()
      assert.equal(await rail.isVisible(), false, 'choosing a binding shows its detail pane')
      await showDirectory()
      await rail.getByRole('button', { name: /^Voice room/ }).click()
      await page.getByRole('button', { name: 'Edit Voice room', exact: true }).click()
      assert.equal(await page.getByRole('checkbox', { name: 'Require the agent to be addressed', exact: true }).isChecked(), true)
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth))
      await page.setViewportSize({ width: 1400, height: 1000 })
      const accessBounds = await page.locator('.binding-access-panel').evaluate(element => {
        const parent = element.parentElement, style = getComputedStyle(parent)
        return { width: element.getBoundingClientRect().width,
          available: parent.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight) }
      })
      assert.ok(Math.abs(accessBounds.width - accessBounds.available) <= 1, 'Access controls use the full detail row within one CSS pixel of rounding')
      await page.setViewportSize({ width: 360, height: 800 })
      if (process.env.HARNESS_TEST_SCREENSHOT_DIR) {
        await fs.mkdir(process.env.HARNESS_TEST_SCREENSHOT_DIR, { recursive: true })
        await page.getByRole('button', { name: 'Cancel', exact: true }).click()
        await page.getByRole('button', { name: 'Join voice', exact: true }).click()
        await page.getByRole('status').filter({ hasText: 'Joined the voice channel.' }).waitFor()
        await page.getByRole('checkbox', { name: 'Allow voice participant Guest', exact: true }).waitFor()
        await page.locator('[data-view="channel-bindings"]').evaluate(element => { element.scrollTop = 0 })
        await page.screenshot({ path: path.join(process.env.HARNESS_TEST_SCREENSHOT_DIR, 'bindings-phone.png') })
        await page.locator('.binding-voice-roster').scrollIntoViewIfNeeded()
        await page.screenshot({ path: path.join(process.env.HARNESS_TEST_SCREENSHOT_DIR, 'bindings-phone-users.png') })
        await page.setViewportSize({ width: 1400, height: 1000 })
        await page.locator('[data-view="channel-bindings"]').evaluate(element => { element.scrollTop = 0 })
        await page.locator('.binding-access-panel').scrollIntoViewIfNeeded()
        await page.screenshot({ path: path.join(process.env.HARNESS_TEST_SCREENSHOT_DIR, 'bindings-desktop.png') })
      }
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  if (!bindingsOnly) {
  sections.add(async () => {
    const { context, page, state, gate, requested } = await open()
    const releaseAgents = gate(/^\/api\/agents$/)
    await page.goto(origin)
    await check('the list says that it loads, and offers both ways to start once the agents are known', async () => {
      await page.locator('.workspace-rail').getByText('Loading conversations…').waitFor()
      assert.equal(await page.locator('.rail-new').count(), 0)
      releaseAgents()
      await startButton(page).waitFor()
      assert.deepEqual(await page.locator('.rail-new').evaluateAll((buttons) => buttons.map((button) => [button.textContent, button.ariaLabel, button.closest('.rail-section').querySelector('h3').textContent])),
        [['New', 'New project', 'Projects'], ['New', 'New conversation', 'Chats']])
    })
    releaseAgents()
    await page.getByRole('heading', { name: 'Alpha conversation' }).waitFor()
    await check('rapid selection between chats of two agents shows only the last one and keeps the draft', async () => {
      await page.locator('#message').fill('Keep Alpha draft')
      const releaseBeta = gate(new RegExp(`/api/conversations/${beta}/`))
      try {
        const betaRequested = page.waitForRequest((request) => new URL(request.url()).pathname.startsWith(`/api/conversations/${beta}/`))
        await openChat(page, 'Beta conversation')
        await betaRequested
        assert.equal(await page.locator('#message').inputValue(), '')
        assert.equal(await page.getByRole('heading', { name: 'Alpha conversation' }).count(), 0)
        await openChat(page, 'Alpha conversation')
        await page.getByRole('heading', { name: 'Alpha conversation' }).waitFor()
        assert.equal(await page.locator('#message').inputValue(), 'Keep Alpha draft')
        releaseBeta()
        await page.waitForTimeout(100)
        assert.equal(await page.getByRole('heading', { name: 'Beta conversation' }).count(), 0)
        assert.equal(await page.locator('#message').inputValue(), 'Keep Alpha draft')
        assert.deepEqual(state.errors, [])
      } finally { releaseBeta() }
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state, gate, requested } = await open()
    await page.goto(origin)
    await page.getByRole('heading', { name: 'Alpha conversation' }).waitFor()
    await page.locator('#message').fill('Preserve Chat Alpha')
    await check('agent save failures belong to the independent editor and delayed saves cannot replace another editor draft', async () => {
      await page.getByRole('button', { name: 'Agents', exact: true }).click()
      await page.getByRole('button', { name: /^Beta agent/ }).click()
      await page.locator('#edit-agent-name').fill('Beta renamed')
      state.agentWriteFails = true
      await page.getByRole('button', { name: 'Save changes', exact: true }).click()
      await page.getByRole('alert').filter({ hasText: 'Controlled agent save failure' }).waitFor()
      state.agentWriteFails = false
      const release = gate(new RegExp(`/api/agents/${agentB}$`))
      try {
        const saveRequested = page.waitForRequest((request) => request.method() === 'PUT' && new URL(request.url()).pathname === `/api/agents/${agentB}`)
        await page.getByRole('button', { name: 'Save changes', exact: true }).click()
        await saveRequested
        await page.getByRole('button', { name: /^Alpha agent/ }).click()
        await page.locator('#edit-agent-prompt').fill('Alpha editor draft')
        await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
        await startButton(page).click()
        const creation = page.getByRole('dialog', { name: 'New conversation' })
        await creation.getByRole('radio', { name: /^Beta agent/ }).check()
        const saved = page.waitForResponse((response) => response.request().method() === 'PUT' && new URL(response.url()).pathname === `/api/agents/${agentB}`)
        release()
        await (await saved).finished()
        await creation.getByRole('radio', { name: /^Beta renamed/ }).waitFor()
        assert.equal(await creation.getByRole('radio', { name: /^Beta renamed/ }).isChecked(), true)
        await page.keyboard.press('Escape')
        await creation.waitFor({ state: 'detached' })
        await page.getByRole('button', { name: 'Agents', exact: true }).click()
        await page.getByRole('button', { name: /^Beta renamed/ }).waitFor()
        assert.equal(await page.locator('#edit-agent-name').inputValue(), 'Alpha agent')
        assert.equal(await page.locator('#edit-agent-prompt').inputValue(), 'Alpha editor draft')
        await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
        assert.equal(await page.getByRole('heading', { name: 'Alpha conversation' }).count(), 1)
        assert.equal(await page.locator('#message').inputValue(), 'Preserve Chat Alpha')
        assert.equal(requested(new RegExp(`/api/agents/${agentB}/conversations`)).length, 0)
      } finally { release() }
    })
    await check('creating and deleting an unused agent changes the editor and the agents a new chat offers without navigating Chat', async () => {
      await page.getByRole('button', { name: 'Agents', exact: true }).click()
      await page.getByRole('button', { name: /Create agent.*Define a new assistant/ }).click()
      await page.locator('#new-agent-name').fill('Gamma agent')
      await page.getByRole('form', { name: 'Create agent' }).getByRole('button', { name: 'Create agent', exact: true }).click()
      // The previous scenario left a real unsaved Alpha draft. Creating
      // Gamma must not destroy it or steal the editor.
      const gamma = page.getByRole('button', { name: /^Gamma agent/ })
      await gamma.waitFor()
      assert.equal(await page.locator('#edit-agent-prompt').inputValue(), 'Alpha editor draft')
      await gamma.click()
      await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Discard', exact: true }).click()
      await page.waitForFunction(() => document.querySelector('#edit-agent-name')?.value === 'Gamma agent')
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      assert.equal(await page.getByRole('heading', { name: 'Alpha conversation' }).count(), 1)
      assert.equal(await page.locator('#message').inputValue(), 'Preserve Chat Alpha')
      await startButton(page).click()
      await page.getByRole('dialog', { name: 'New conversation' }).getByRole('radio', { name: /^Gamma agent/ }).waitFor()
      await page.keyboard.press('Escape')
      await page.getByRole('button', { name: 'Agents', exact: true }).click()
      await page.getByRole('button', { name: 'Delete Gamma agent', exact: true }).click()
      await page.getByRole('button', { name: 'Confirm delete', exact: true }).click()
      await page.getByRole('button', { name: /^Gamma agent/ }).waitFor({ state: 'detached' })
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      assert.equal(await page.getByRole('heading', { name: 'Alpha conversation' }).count(), 1)
      assert.equal(await page.locator('#message').inputValue(), 'Preserve Chat Alpha')
      assert.equal(requested(new RegExp(`/api/agents/${agentC}/conversations`)).length, 0)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state, gate, requested } = await open()
    await page.goto(origin)
    await page.getByRole('heading', { name: 'Alpha conversation' }).waitFor()
    await check('delete confirmation resets with the editor target and a delayed delete preserves newly selected Chat', async () => {
      await page.getByRole('button', { name: 'Agents', exact: true }).click()
      await page.getByRole('button', { name: 'Delete Alpha agent', exact: true }).click()
      await page.getByRole('button', { name: /^Beta agent/ }).click()
      assert.equal(await page.getByRole('button', { name: 'Confirm delete', exact: true }).count(), 0)
      assert.equal(await page.getByRole('button', { name: 'Delete Beta agent', exact: true }).count(), 1)
      await page.getByRole('button', { name: /^Alpha agent/ }).click()
      await page.getByRole('button', { name: 'Delete Alpha agent', exact: true }).click()
      const release = gate(new RegExp(`/api/agents/${agentA}$`))
      try {
        const deleting = page.waitForRequest((request) => request.method() === 'DELETE' && new URL(request.url()).pathname === `/api/agents/${agentA}`)
        await page.getByRole('button', { name: 'Confirm delete', exact: true }).click()
        await deleting
        await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
        // The messages read follows the window-start read, so the heading can show before it is sent: count after it.
        const betaRead = page.waitForResponse((response) => new RegExp(`/api/conversations/${beta}/messages`).test(new URL(response.url()).pathname))
        await openChat(page, 'Beta conversation')
        await page.getByRole('heading', { name: 'Beta conversation' }).waitFor()
        await betaRead
        await page.locator('#message').fill('Keep Beta draft')
        const betaReads = requested(new RegExp(`/api/conversations/${beta}/messages`)).length
        const deleted = page.waitForResponse((response) => response.request().method() === 'DELETE' && new URL(response.url()).pathname === `/api/agents/${agentA}`)
        release()
        await (await deleted).finished()
        await chatRow(page, 'Alpha conversation').waitFor({ state: 'detached' })
        assert.equal(await chatRow(page, 'Empty conversation').count(), 0)
        assert.equal(await page.getByRole('heading', { name: 'Beta conversation' }).count(), 1)
        assert.equal(await page.locator('#message').inputValue(), 'Keep Beta draft')
        assert.equal(requested(new RegExp(`/api/conversations/${beta}/messages`)).length, betaReads)
        assert.deepEqual(state.errors, [])
      } finally { release() }
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state } = await open({ agents: [] })
    await page.goto(origin)
    await check('without an agent Chat leads to Agents, and the first agent makes a chat possible', async () => {
      await page.getByRole('button', { name: 'Go to Agents', exact: true }).waitFor()
      assert.equal(await page.locator('.rail-new, .conversation-search').count(), 0)
      await page.getByRole('button', { name: 'Go to Agents', exact: true }).click()
      await page.locator('#new-agent-name').fill('First agent')
      await page.getByRole('form', { name: 'Create agent' }).getByRole('button', { name: 'Create agent', exact: true }).click()
      await page.waitForFunction(() => document.querySelector('#edit-agent-name')?.value === 'First agent')
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await page.getByText('No chats yet.', { exact: true }).waitFor()
      // With one agent there is nothing to choose: the chat starts at once and its row leaves the agent out.
      await startButton(page).click()
      await page.getByRole('heading', { name: conversationTitle('New conversation') }).waitFor()
      assert.equal(await page.getByRole('dialog').count(), 0)
      assert.equal(await page.evaluate(() => document.activeElement?.id), 'message')
      assert.doesNotMatch(await chatRow(page, 'New conversation').textContent(), /First agent/)
      assert.deepEqual(state.created.map((row) => row.agentId), [agentC])
      await page.getByRole('button', { name: 'Agents', exact: true }).click()
      await page.getByRole('button', { name: 'Delete First agent', exact: true }).click()
      await page.getByRole('button', { name: 'Confirm delete', exact: true }).click()
      await page.getByRole('heading', { name: 'No agent selected' }).waitFor()
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await page.getByRole('button', { name: 'Go to Agents', exact: true }).waitFor()
      assert.equal(await page.locator('.rail-new, .conversation-row').count(), 0)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    // Each view's place: Chat returns to an agent's conversation; the Wiki has its own agent and page.
    const threeAgents = [{ id: agentA, ownerUserId: 'fixture-user', name: 'Alpha agent', systemPrompt: '' },
      { id: agentB, ownerUserId: 'fixture-user', name: 'Beta agent', systemPrompt: '' },
      { id: agentC, ownerUserId: 'fixture-user', name: 'Gamma agent', systemPrompt: '' }]
    const wikiPage = (n, path, title) => ({ id: uuid(n), path, title, createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z' })
    const wikiPages = { [agentA]: [wikiPage(801, 'alpha-first', 'Alpha first'), wikiPage(802, 'alpha-second', 'Alpha second')],
      [agentB]: [wikiPage(803, 'beta-first', 'Beta first'), wikiPage(804, 'beta-second', 'Beta second')] }
    const { context, page, state, requested } = await open({ agents: threeAgents })
    state.wikiPages = wikiPages
    const viewButton = (name) => page.getByRole('banner').getByRole('button', { name, exact: true })
    const chatTitle = (name) => page.getByRole('heading', { name: conversationTitle(name) })
    const article = (name) => page.locator('#wiki-page-title').filter({ hasText: name })
    const openWikiPage = (name) => page.locator('.wiki-topic-page').getByRole('button', { name }).click()
    await page.goto(origin)
    await chatTitle('Alpha conversation').waitFor()
    await check('a reload returns to the open conversation', async () => {
      await openChat(page, 'Empty conversation')
      await chatTitle('Empty conversation').waitFor()
      await page.reload()
      await chatTitle('Empty conversation').waitFor()
      assert.equal(await chatTitle('Alpha conversation').count(), 0)
      assert.equal(await chatRow(page, 'Empty conversation').getAttribute('aria-current'), 'true')
    })
    await check('the Wiki opens on the Chat agent, then keeps its own agent through Chat and Agents selections', async () => {
      await viewButton('Memory Wiki').click()
      await article('Alpha first').waitFor()
      assert.equal(await page.locator('#wiki-agent').inputValue(), agentA)
      await openWikiPage('Alpha second')
      await article('Alpha second').waitFor()
      await page.getByLabel('Agent', { exact: true }).selectOption(agentB)
      await article('Beta first').waitFor()
      await openWikiPage('Beta second')
      await article('Beta second').waitFor()
      await viewButton('Chat').click()
      await chatTitle('Empty conversation').waitFor()
      await startChat(page, 'Gamma agent')
      await chatTitle('New conversation').waitFor()
      await viewButton('Agents').click()
      await page.getByRole('button', { name: /^Alpha agent/ }).click()
      await page.waitForFunction(() => document.querySelector('#edit-agent-name')?.value === 'Alpha agent')
      const betaReads = requested(new RegExp(`/api/agents/${agentB}/memory-wiki/directory`)).length
      const gammaReads = requested(new RegExp(`/api/agents/${agentC}/memory-wiki/directory`)).length
      await viewButton('Memory Wiki').click()
      await article('Beta second').waitFor()
      assert.equal(await page.locator('#wiki-agent').inputValue(), agentB)
      assert.equal(requested(new RegExp(`/api/agents/${agentC}/memory-wiki/directory`)).length, gammaReads)
      assert.equal(requested(new RegExp(`/api/agents/${agentB}/memory-wiki/directory`)).length, betaReads + 1, 'returning refreshes the listing')
    })
    await check('on a phone the back control goes to the open Wiki page in the list', async () => {
      await page.setViewportSize({ width: 360, height: 800 })
      const frame = page.locator('.workspace-frame[data-view="memory-wiki"]')
      const switcher = frame.locator(':scope > .workspace-pane-switch > button')
      if (await frame.getAttribute('data-pane') === 'rail') await switcher.click()
      await switcher.click()
      await page.waitForFunction(() => document.activeElement?.textContent?.startsWith('Beta second'))
      await page.keyboard.press('Enter')
      await article('Beta second').waitFor()
      await page.setViewportSize({ width: 1400, height: 1000 })
    })
    await check('the open Wiki page survives Refresh, and each agent returns to its own page, also after a reload', async () => {
      await page.getByRole('button', { name: 'Refresh pages', exact: true }).click()
      await page.waitForFunction(() => !document.querySelector('.wiki-topic-navigator[aria-busy="true"]'))
      await article('Beta second').waitFor()
      assert.match(await page.locator('.wiki-topic-page button[aria-current="true"]').textContent(), /^Beta second/)
      await page.locator('#wiki-agent').selectOption(agentA)
      await article('Alpha second').waitFor()
      await page.reload()
      await article('Alpha second').waitFor()
      assert.equal(await page.locator('#wiki-agent').inputValue(), agentA)
      await page.locator('#wiki-agent').selectOption(agentB)
      await article('Beta second').waitFor()
      await viewButton('Chat').click()
      // A reload keeps the open chat and the Wiki's own agent.
      await chatTitle('New conversation').waitFor()
    })
    await check('a remembered Wiki page that was deleted falls back to the first page on an agent flip', async () => {
      await viewButton('Memory Wiki').click()
      await article('Beta second').waitFor()
      state.wikiPages = { ...wikiPages, [agentA]: [wikiPages[agentA][0]] }
      await page.locator('#wiki-agent').selectOption(agentA)
      await article('Alpha first').waitFor()
      assert.equal(await page.locator('[role="alert"]').count(), 0)
      state.wikiPages = wikiPages
    })
    await check('flipping the Wiki agent from a later directory page reads the new agent once', async () => {
      state.wikiPaged.add(agentA)
      await page.getByRole('button', { name: 'Refresh pages', exact: true }).click()
      await page.getByRole('button', { name: 'Next topics' }).click()
      await article('Alpha second').waitFor()
      const betaReads = requested(new RegExp(`/api/agents/${agentB}/memory-wiki/directory`)).length
      await page.locator('#wiki-agent').selectOption(agentB)
      await article('Beta second').waitFor()
      assert.equal(requested(new RegExp(`/api/agents/${agentB}/memory-wiki/directory`)).length, betaReads + 1)
      assert.equal(await page.getByRole('button', { name: /Previous topics|Next topics/ }).count(), 0, 'the old agent\'s position does not carry over')
      state.wikiPaged.delete(agentA)
      await page.locator('#wiki-agent').selectOption(agentA)
      await article('Alpha').first().waitFor()
    })
    await check('deleting the Wiki\'s agent falls back to the Chat agent without reading the deleted agent again', async () => {
      await page.locator('#wiki-agent').selectOption(agentB)
      await article('Beta second').waitFor()
      const crossed = (agent, pages) => pages.flatMap((item) => requested(new RegExp(`/api/agents/${agent}/memory-wiki/pages/${item.id}$`)))
      assert.deepEqual([...crossed(agentA, wikiPages[agentB]), ...crossed(agentB, wikiPages[agentA])], [], 'an agent flip never reads the other agent\'s page')
      await viewButton('Agents').click()
      await page.getByRole('button', { name: /^Beta agent/ }).click()
      await page.waitForFunction(() => document.querySelector('#edit-agent-name')?.value === 'Beta agent')
      await page.getByRole('button', { name: 'Delete Beta agent', exact: true }).click()
      await page.getByRole('button', { name: 'Confirm delete', exact: true }).click()
      await page.getByRole('button', { name: /^Beta agent/ }).waitFor({ state: 'detached' })
      const betaReads = requested(new RegExp(`/api/agents/${agentB}/memory-wiki`)).length
      await viewButton('Memory Wiki').click()
      await page.waitForFunction((id) => document.querySelector('#wiki-agent')?.value === id, agentC)
      await page.getByText('No Wiki pages yet.').waitFor()
      await page.locator('.workspace-content').getByText('Loading Wiki page').waitFor({ state: 'detached' })
      assert.equal(requested(new RegExp(`/api/agents/${agentB}/memory-wiki`)).length, betaReads)
      assert.equal(requested(new RegExp(`/api/agents/${agentC}/memory-wiki/pages/`)).length, 0, 'no page of another agent is read under this agent')
      assert.equal(await page.locator('#wiki-agent option').filter({ hasText: 'Beta agent' }).count(), 0)
      assert.deepEqual(state.errors, [])
    })
    await check('the Wiki selector spans the phone rail', async () => {
      await page.setViewportSize({ width: 360, height: 800 })
      // With no page selected the phone already shows the rail; otherwise its back control reveals it.
      const switcher = page.locator('.workspace-pane-switch').getByRole('button', { name: 'Wiki pages', exact: true })
      if (await switcher.count()) await switcher.click()
      await page.locator('#wiki-agent').waitFor()
      const fit = await page.locator('#wiki-agent').evaluate((element) => {
        const box = element.getBoundingClientRect()
        return box.left >= 0 && box.right <= window.innerWidth && box.width > 200 && document.documentElement.scrollWidth <= window.innerWidth
      })
      assert.equal(fit, true)
      if (process.env.HARNESS_TEST_SCREENSHOT_DIR) {
        await fs.mkdir(process.env.HARNESS_TEST_SCREENSHOT_DIR, { recursive: true })
        await page.screenshot({ path: path.join(process.env.HARNESS_TEST_SCREENSHOT_DIR, 'wiki-phone.png') })
        await page.setViewportSize({ width: 1400, height: 1000 })
        await page.screenshot({ path: path.join(process.env.HARNESS_TEST_SCREENSHOT_DIR, 'wiki-desktop.png') })
      }
    })
    await context.close()
  })

  sections.add(async () => {
    // The Wiki seeds from the Chat agent of the moment it is first shown, not of startup.
    const { context, page, state } = await open({})
    state.wikiPages = { [agentB]: [{ id: uuid(805), path: 'beta-only', title: 'Beta only', createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z' }] }
    await page.goto(origin)
    await check('a Wiki not yet shown takes the Chat agent when first opened', async () => {
      await openChat(page, 'Beta conversation')
      await page.getByRole('heading', { name: 'Beta conversation' }).waitFor()
      await page.getByRole('banner').getByRole('button', { name: 'Memory Wiki', exact: true }).click()
      await page.locator('#wiki-page-title').filter({ hasText: 'Beta only' }).waitFor()
      assert.equal(await page.locator('#wiki-agent').inputValue(), agentB)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state } = await open({ viewport: { width: 360, height: 800 },
      providers: [authenticationProvider('provider-a', 'Fixture provider', 'codex')] })
    await page.goto(origin)
    await check('phone settings open at the first available field and Escape returns to the model control', async () => {
      const toggle = page.getByRole('button', { name: /^Conversation settings/ })
      await page.waitForFunction(() => document.querySelector('#conversation-provider:not(:disabled)'))
      await toggle.click()
      await page.getByRole('dialog', { name: 'Conversation settings' }).waitFor()
      await page.waitForFunction(() => document.activeElement?.id === 'conversation-provider')
      await page.keyboard.press('Escape')
      assert.equal(await toggle.evaluate(element => document.activeElement === element), true)
    })
    await check('the phone list shows both ways to start beside their headings and opens a chat of another agent', async () => {
      // Phones open on the conversation; its back control reveals the conversation list.
      await page.getByRole('button', { name: 'Conversations', exact: true }).click()
      const places = await page.locator('.rail-new').evaluateAll((buttons) => buttons.map((button) => {
        const box = button.getBoundingClientRect(), heading = button.closest('.rail-section').querySelector('h3').getBoundingClientRect(), rail = button.closest('.workspace-rail').getBoundingClientRect()
        return { height: box.height, beside: box.left >= heading.right && box.right <= rail.right && heading.top >= box.top && heading.bottom <= box.bottom }
      }))
      assert.deepEqual(places, [{ height: 40, beside: true }, { height: 40, beside: true }], 'beside the heading and large enough to touch')
      await openChat(page, 'Beta conversation')
      await page.getByRole('heading', { name: 'Beta conversation' }).waitFor()
      if (process.env.HARNESS_TEST_SCREENSHOT_DIR) {
        await fs.mkdir(process.env.HARNESS_TEST_SCREENSHOT_DIR, { recursive: true })
        await page.screenshot({ path: path.join(process.env.HARNESS_TEST_SCREENSHOT_DIR, 'chat-phone.png'), fullPage: true })
        await page.setViewportSize({ width: 1400, height: 1000 })
        await page.screenshot({ path: path.join(process.env.HARNESS_TEST_SCREENSHOT_DIR, 'chat-desktop.png'), fullPage: true })
        await page.setViewportSize({ width: 360, height: 800 })
      }
    })
    await check('the status summary keeps an accessible name at narrow widths', async () => {
      const name = await page.locator('.system-status > summary').evaluate((summary) => [...summary.children]
        .filter((child) => getComputedStyle(child).display !== 'none').map((child) => child.textContent.trim()).filter(Boolean).join(' '))
      assert.match(name, /System status/)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state } = await open({ viewport: { width: 390, height: 844 } })
    await page.goto(origin)
    await check('phone navigation menu names the current view, navigates, and closes on choice, Escape, or an outside press', async () => {
      const toggle = page.getByRole('button', { name: /^Navigation: Chat/ })
      const nav = page.getByRole('navigation', { name: 'Primary navigation' })
      await toggle.waitFor()
      assert.equal(await nav.isVisible(), false)
      await toggle.click()
      assert.equal(await toggle.getAttribute('aria-expanded'), 'true')
      await page.getByRole('button', { name: 'Cron', exact: true }).click()
      await page.waitForFunction(() => window.location.hash === '#/cron')
      // The chosen button is hidden with the menu: focus goes to the view, not to <body>.
      await page.waitForFunction(() => document.activeElement?.id === 'workspace')
      const cronToggle = page.getByRole('button', { name: /^Navigation: Cron/ })
      assert.equal(await cronToggle.getAttribute('aria-expanded'), 'false')
      assert.equal(await nav.isVisible(), false)
      await cronToggle.click()
      await page.getByRole('button', { name: 'Help', exact: true }).focus()
      await page.keyboard.press('Escape')
      assert.equal(await nav.isVisible(), false)
      assert.equal(await page.evaluate(() => document.activeElement?.classList.contains('nav-menu-toggle')), true, 'Escape returns focus to the menu button')
      await cronToggle.click()
      await page.locator('.system-status summary').click()
      assert.equal(await nav.isVisible(), false, 'status replaces the open menu')
      await cronToggle.click()
      assert.equal(await page.locator('.system-status').evaluate(status => status.open), false)
      await page.mouse.click(195, 600)
      assert.equal(await cronToggle.getAttribute('aria-expanded'), 'false', 'a press outside the header closes the menu')
      await cronToggle.click()
      await page.goBack()
      await page.waitForFunction(() => window.location.hash === '#/chat')
      assert.equal(await nav.isVisible(), false, 'a view change from Back closes the menu')
      await page.goForward()
      await page.waitForFunction(() => window.location.hash === '#/cron')
      assert.deepEqual(state.errors, [])
    })
    await check('phone panes keep keyboard focus in the pane that is shown', async () => {
      await page.getByRole('button', { name: /^Navigation: Cron/ }).click()
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await page.getByRole('heading', { name: 'Alpha conversation' }).waitFor()
      await page.getByRole('button', { name: 'Conversations', exact: true }).click()
      await page.waitForFunction(() => Boolean(document.activeElement?.closest('.workspace-rail')))
      assert.equal(await page.getByRole('heading', { name: 'Alpha conversation' }).isVisible(), false)
      // The rail pane keeps the switch, so the content is reachable without choosing a rail item.
      const hide = page.getByRole('button', { name: 'Hide Conversations', exact: true })
      await hide.click()
      await page.getByRole('heading', { name: 'Alpha conversation' }).waitFor()
      assert.equal(await page.locator('.workspace-rail').isVisible(), false)
      assert.equal(await page.evaluate(() => document.activeElement?.closest('.workspace-pane-switch') !== null), true,
        'focus stays on the pane switch')
      await page.getByRole('button', { name: 'Conversations', exact: true }).click()
      // Revealing the rail focuses its current item, not the first control before it.
      await page.waitForFunction(() => document.activeElement?.matches('.workspace-rail [aria-current="true"]')
        && document.activeElement.textContent.includes('Alpha conversation'))
      await openChat(page, 'Empty conversation')
      await page.getByRole('heading', { name: 'Empty conversation' }).waitFor()
      await page.waitForFunction(() => document.activeElement?.closest('.workspace-pane-switch') !== null)
      await page.setViewportSize({ width: 1400, height: 1000 })
      assert.deepEqual(await page.evaluate(() => ['.workspace-pane-switch', '.nav-menu-toggle', '.workspace-rail', '.primary-navigation']
        .map((selector) => getComputedStyle(document.querySelector(selector)).display !== 'none')), [false, false, true, true],
        'wider layouts show both panes and inline navigation')
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state } = await open({ providers: [authenticationProvider('provider-a', 'Fixture provider', 'codex')] })
    await page.goto(origin)
    const palette = page.getByRole('dialog', { name: 'Go to' })
    const search = palette.getByRole('combobox')
    const selected = () => palette.locator('[role="option"][aria-selected="true"]').textContent()
    await check('Go to opens from the keyboard and the header, searches, and goes to a view with Enter', async () => {
      await page.getByRole('heading', { name: conversationTitle('Alpha conversation') }).waitFor()
      await page.keyboard.press('Control+k')
      await search.waitFor()
      assert.equal(await search.evaluate((input) => input === document.activeElement), true, 'the search field takes focus')
      // Every view this role has is offered before anything is typed.
      assert.deepEqual(await palette.getByRole('group', { name: 'Views' }).getByRole('option').allTextContents(),
        ['Chat', 'Cron', 'Agents', 'Devices', 'Memory Wiki', 'Skill Library', 'Channel Bindings', 'Settings', 'Usage', 'Account', 'Help'])
      await search.fill('schedule')
      assert.equal(await selected(), 'Cron')
      await search.fill('cron')
      assert.equal(await selected(), 'Cron')
      assert.equal(await search.getAttribute('aria-activedescendant'), await palette.locator('[aria-selected="true"]').getAttribute('id'))
      await page.keyboard.press('Enter')
      await page.locator('[data-view="cron"]').waitFor()
      assert.equal(new URL(page.url()).hash, '#/cron')
      // The tab and the history entry name the view.
      await page.waitForFunction(() => document.title === 'Cron · Harness')
      assert.equal(await palette.count(), 0)
      await page.waitForFunction(() => document.activeElement?.id === 'workspace', null, { timeout: 5000 })
    })
    await check('the rail\'s search lists title and message matches, and a message match opens its conversation with its agent', async () => {
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await page.getByRole('heading', { name: conversationTitle('Alpha conversation') }).waitFor()
      const box = page.getByRole('searchbox', { name: 'Search titles, agents and messages of all conversations' })
      const results = page.getByRole('group', { name: 'Search results' })
      // A word no title holds: only the message group, with where and when the message was written and its fragment.
      await box.fill('itin')
      const hit = results.locator('.conversation-search-message')
      await hit.waitFor()
      assert.equal(await results.getByText('Results across all agents').isVisible(), true)
      assert.equal(await results.getByText('Titles', { exact: true }).count(), 0)
      assert.equal(await results.getByText('Messages', { exact: true }).count(), 1)
      assert.match(await hit.textContent(), /^Beta conversationBeta agent · reply · .*Here is the «itinerary» for Lisbon$/)
      assert.equal(await results.getByRole('alert').count(), 0)
      await box.press('ArrowDown')
      assert.equal(await hit.evaluate(button => document.activeElement === button), true)
      await hit.press('Escape')
      assert.equal(await box.inputValue(), '')
      assert.equal(await box.evaluate(input => document.activeElement === input), true)
      const failTitle = /\/conversations\/search$/
      state.abort.add(failTitle)
      try {
        await box.fill('itin')
        await hit.waitFor()
        await results.getByText(/Title search failed/).waitFor()
      } finally { state.abort.delete(failTitle) }
      await results.getByRole('button', { name: 'Retry search' }).click()
      await hit.waitFor()
      assert.equal(await results.getByRole('alert').count(), 0)
      await box.press('Enter')
      await page.getByRole('heading', { name: conversationTitle('Beta conversation') }).waitFor()
      await openChat(page, 'Alpha conversation')
      await page.getByRole('heading', { name: conversationTitle('Alpha conversation') }).waitFor()
      // A word of a title: the title group; no message holds it.
      await box.fill('empty')
      await results.getByRole('button', { name: /^Empty conversation/ }).waitFor()
      assert.equal(await results.getByText('Titles', { exact: true }).count(), 1)
      assert.equal(await results.locator('.conversation-search-message').count(), 0)
      await box.fill('nothing holds this')
      await results.getByText('No title, agent or message contains “nothing holds this”.').waitFor()
      await box.fill('itinerary')
      await hit.click()
      await page.getByRole('heading', { name: conversationTitle('Beta conversation') }).waitFor()
      assert.equal(await box.inputValue(), '')
      await openChat(page, 'Alpha conversation')
      await page.getByRole('heading', { name: conversationTitle('Alpha conversation') }).waitFor()
      assert.deepEqual(state.errors, [])
    })
    await check('related messages are asked for by a press alone, take the focus to the first one, and are forgotten with the text', async () => {
      const box = page.getByRole('searchbox', { name: 'Search titles, agents and messages of all conversations' })
      const results = page.getByRole('group', { name: 'Search results' })
      const related = results.getByRole('group', { name: 'Related messages' })
      const ask = results.getByRole('button', { name: /^Find related messages/ })
      const asked = () => state.requests.filter(request => request.path.endsWith('/message-search/related'))
      const from = asked().length
      // Typing asks for nothing. Nothing found: Enter asks, and the focus stays in the box.
      await box.fill('where did we stay')
      await ask.waitFor()
      assert.equal(asked().length, from)
      let open
      state.relatedGate = new Promise(resolve => { open = resolve })
      await box.press('Enter')
      await related.getByText('Looking for related messages…').waitFor()
      assert.equal(await ask.count(), 0)
      // Typing goes on while the answer is on its way: it is dropped, and the new text has its own row.
      await box.press('End'); await box.type(' then')
      await ask.waitFor()
      open(); state.relatedGate = null
      await page.waitForTimeout(300)
      assert.equal(await related.count(), 0)
      // The former text again: not asked again by itself.
      await box.fill('where did we stay')
      await ask.waitFor()
      assert.equal(asked().length, from + 1)
      // By the keyboard from the row itself: the focus goes on to the first related message, and the arrows work there.
      await box.press('ArrowDown')
      assert.equal(await ask.evaluate(button => document.activeElement === button), true)
      await page.keyboard.press('Enter')
      const hits = related.locator('.conversation-search-message')
      await hits.first().waitFor()
      await page.waitForFunction(() => document.activeElement?.closest('.conversation-related') && document.activeElement.tagName === 'BUTTON')
      assert.equal(await hits.first().evaluate(button => document.activeElement === button), true)
      assert.equal(await related.getByRole('status').textContent(), '2 related messages.')
      await page.keyboard.press('ArrowDown')
      assert.equal(await hits.nth(1).evaluate(button => document.activeElement === button), true)
      await page.keyboard.press('Escape')
      assert.equal(await box.inputValue(), '')
      // Below the words' results, which stay, and named to the server as listed.
      await box.fill('itin')
      await ask.click()
      await hits.first().waitFor()
      assert.equal(await results.locator('.conversation-search-message').count(), 3)
      assert.deepEqual(new URLSearchParams(asked().at(-1).search).getAll('shown'), [uuid(970)])
      // None, and a failure that can be tried again.
      await box.fill('nothing like it')
      await ask.click()
      await related.getByText('No related messages found.').waitFor()
      state.relatedFails = true
      await box.fill('where to stay')
      await ask.click()
      await related.getByRole('alert').filter({ hasText: 'Controlled related failure' }).waitFor()
      state.relatedFails = false
      await related.getByRole('button', { name: 'Try again' }).click()
      await hits.first().waitFor()
      await hits.first().click()
      await page.getByRole('heading', { name: conversationTitle('Beta conversation') }).waitFor()
      assert.equal(await box.inputValue(), '')
      // On a phone the list stays open for the answer.
      const size = page.viewportSize()
      await page.setViewportSize({ width: 390, height: 844 })
      await page.getByRole('button', { name: 'Conversations', exact: true }).click()
      await box.fill('where to stay')
      await ask.click()
      await hits.first().click()
      await page.getByRole('heading', { name: conversationTitle('Beta conversation') }).waitFor()
      await page.setViewportSize(size)
      await openChat(page, 'Alpha conversation')
      await page.getByRole('heading', { name: conversationTitle('Alpha conversation') }).waitFor()
      assert.deepEqual(state.errors, [])
    })
    await check('Go to can retry a failed remote title search without losing the query', async () => {
      const failSearch = /\/conversations\/search$/
      state.abort.add(failSearch)
      await page.keyboard.press('Control+k')
      try {
        await search.fill('beta conv')
        await palette.getByRole('button', { name: 'Retry search' }).waitFor()
        assert.equal(await palette.getByText(/Nothing matches/).count(), 0)
      } finally { state.abort.delete(failSearch) }
      await palette.getByRole('button', { name: 'Retry search' }).click()
      await palette.getByRole('option', { name: 'Beta conversation Beta agent' }).waitFor()
      assert.equal(await search.inputValue(), 'beta conv')
      assert.equal(await search.evaluate(el => el === document.activeElement), true)
      await page.keyboard.press('Escape')
    })
    await check('Go to finds a conversation and an agent, and the arrow keys move the choice', async () => {
      const button = page.getByRole('banner').getByRole('button', { name: 'Go to', exact: true })
      await button.click()
      await search.fill('conversation')
      // The action comes before the conversations, which are those of every agent.
      assert.equal(await selected(), 'New conversationChoose an agent')
      await palette.getByRole('option', { name: 'Beta conversation Beta agent' }).waitFor()
      assert.deepEqual(await palette.getByRole('group', { name: 'Conversations' }).getByRole('option').allTextContents(),
        ['Alpha conversationAlpha agent', 'Empty conversationAlpha agent', 'Beta conversationBeta agent'], 'a found conversation is listed once')
      await page.keyboard.press('ArrowDown')
      assert.equal(await selected(), 'Alpha conversationAlpha agent')
      await page.keyboard.press('ArrowDown')
      assert.equal(await selected(), 'Empty conversationAlpha agent')
      await page.keyboard.press('ArrowUp')
      await page.keyboard.press('ArrowUp')
      await page.keyboard.press('ArrowUp')
      // Last come the agents: each starts a new conversation.
      assert.equal(await selected(), 'Beta agentNew conversation', 'the choice wraps')
      await page.keyboard.press('ArrowDown')
      await page.keyboard.press('ArrowDown')
      await page.keyboard.press('ArrowDown')
      assert.equal(await selected(), 'Empty conversationAlpha agent')
      await page.keyboard.press('Enter')
      await page.getByRole('heading', { name: conversationTitle('Empty conversation') }).waitFor()
      assert.equal(new URL(page.url()).hash, '#/chat')
      // A conversation of another agent opens with its agent.
      await page.keyboard.press('Control+k')
      await search.fill('beta conv')
      await palette.getByRole('option', { name: 'Beta conversation Beta agent' }).click()
      await page.getByRole('heading', { name: conversationTitle('Beta conversation') }).waitFor()
      // An agent starts a chat with it: the dialog opens with that agent chosen, and Enter confirms.
      await page.keyboard.press('Control+k')
      await search.fill('alpha agent')
      // The agent's conversations are found by its name too, before the agent itself.
      assert.equal(await selected(), 'Alpha conversationAlpha agent')
      await palette.getByRole('option', { name: 'Alpha agent New conversation' }).click()
      const start = page.getByRole('dialog', { name: 'New conversation' })
      await start.getByRole('radio', { name: 'Alpha agent', checked: true }).waitFor()
      await page.waitForFunction(() => document.activeElement?.matches('dialog input[type="radio"]:checked'))
      await page.keyboard.press('Enter')
      await chatRow(page, 'New conversation').waitFor()
      await page.getByRole('heading', { name: conversationTitle('New conversation') }).waitFor()
      assert.deepEqual(state.created.map((row) => row.agentId), [agentA])
      await openChat(page, 'Beta conversation')
      await page.getByRole('heading', { name: conversationTitle('Beta conversation') }).waitFor()
    })
    await check('Go to opens a Settings section, reports no match, and Escape returns focus to its opener', async () => {
      const button = page.getByRole('banner').getByRole('button', { name: 'Go to', exact: true })
      await button.click()
      await search.fill('runtime')
      assert.equal(await selected(), 'RuntimeSettings')
      await page.keyboard.press('Enter')
      await page.locator('[data-view="settings"]').getByRole('heading', { name: 'Runtime', exact: true }).first().waitFor()
      // A Settings section has its own address: Back returns to the section before it, and the address reopens it.
      assert.equal(new URL(page.url()).hash, '#/settings/runtime')
      await page.locator('.settings-navigation').getByRole('button', { name: /^Rules/ }).click()
      await page.waitForFunction(() => window.location.hash === '#/settings/rules')
      await page.goBack()
      await page.waitForFunction(() => window.location.hash === '#/settings/runtime')
      await page.locator('.settings-navigation button[aria-current="true"]').filter({ hasText: 'Runtime' }).waitFor()
      await page.goForward()
      await page.locator('.settings-navigation button[aria-current="true"]').filter({ hasText: 'Rules' }).waitFor()
      await page.goBack()
      await button.focus()
      await page.keyboard.press('Enter')
      await search.fill('zzz-nothing')
      await palette.getByRole('status').filter({ hasText: 'Nothing matches' }).waitFor()
      assert.equal(await palette.getByRole('option').count(), 0)
      await page.keyboard.press('Enter')
      assert.equal(await palette.count(), 1, 'Enter with no match keeps the palette open')
      await page.keyboard.press('Escape')
      await palette.waitFor({ state: 'detached' })
      assert.equal(await button.evaluate((element) => element === document.activeElement), true)
      // The key toggles: a second press closes it.
      await page.keyboard.press('Control+k')
      await search.waitFor()
      await page.keyboard.press('Control+k')
      await palette.waitFor({ state: 'detached' })
      assert.deepEqual(state.errors, [])
    })
    await check('a Go to entry that would leave an unsaved form does nothing until Discard; Send feedback, which stays, asks nothing', async () => {
      const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      const name = page.getByLabel('Display name', { exact: true })
      const writes = () => state.requests.filter((request) => request.method !== 'GET').length
      const choose = async (text, option) => {
        await page.keyboard.press('Control+k')
        await search.fill(text)
        assert.equal(await selected(), option)
        await page.keyboard.press('Enter')
        await palette.waitFor({ state: 'detached' })
      }
      // An agent's own entry comes after its conversations, which its name finds too.
      const chooseAgent = async (agent) => {
        await page.keyboard.press('Control+k')
        await search.fill(agent)
        await palette.getByRole('group', { name: 'Agents' }).getByRole('option', { name: agent + ' New conversation' }).click()
        await palette.waitFor({ state: 'detached' })
      }
      const keptEditing = async (what) => {
        await discard.getByRole('button', { name: 'Keep editing', exact: true }).click()
        await discard.waitFor({ state: 'detached' })
        // Long enough for a request or a view change that had only been postponed to show.
        await page.waitForTimeout(300)
        assert.equal(await page.locator('[data-view="account"]').count(), 1, `${what}: Account is still shown`)
        assert.equal(new URL(page.url()).hash, '#/account')
        assert.equal(await name.inputValue(), 'Unsaved name', `${what}: the typed name is kept`)
      }
      await page.getByRole('banner').getByRole('button', { name: 'Account', exact: true }).click()
      await name.fill('Unsaved name')
      const before = writes()

      // An action: the conversation is not created while the question is open, nor after Keep editing.
      await choose('new conversation', 'New conversationChoose an agent')
      await discard.waitFor()
      assert.equal(writes(), before, 'nothing is written before the answer')
      await keptEditing('New conversation')
      assert.equal(writes(), before, 'Keep editing writes nothing')

      // A conversation of another agent, and an agent: the Chat selection does not move behind the question.
      await choose('alpha conv', 'Alpha conversationAlpha agent')
      await discard.waitFor()
      await keptEditing('a found conversation')
      await chooseAgent('Alpha agent')
      await discard.waitFor()
      await keptEditing('an agent')
      assert.equal(writes(), before, 'no chat is started behind the question')

      // A Settings section: Settings keeps the section it had (Runtime, from the check above).
      await choose('rules', 'RulesSettings')
      await discard.waitFor()
      await keptEditing('a Settings section')

      // The Cron action leaves no request behind to open the form on a later visit.
      await choose('add cron', 'Add cron jobBeta agent')
      await discard.waitFor()
      await keptEditing('Add cron job')

      // Send feedback opens over the view and leaves nothing: no question, and the form is as it was behind it.
      await choose('send feedback', 'Send feedback')
      const feedback = page.getByRole('dialog', { name: 'Send feedback' })
      await feedback.waitFor()
      assert.equal(await discard.count(), 0, 'an action that does not leave asks nothing')
      await feedback.getByRole('button', { name: 'Close', exact: true }).click()
      await feedback.waitFor({ state: 'detached' })
      assert.equal(await name.inputValue(), 'Unsaved name')
      assert.equal(writes(), before)

      // Discard runs the whole entry: the section opens in Settings, and focus follows to the workspace.
      await choose('rules', 'RulesSettings')
      await discard.getByRole('button', { name: 'Discard', exact: true }).click()
      await page.locator('.settings-navigation button[aria-current="true"]').filter({ hasText: 'Rules' }).waitFor()
      await page.waitForFunction(() => window.location.hash === '#/settings/rules')
      await page.waitForFunction(() => document.activeElement?.id === 'workspace')
      assert.equal(writes(), before)
      // And the action runs once: Discard asks for the conversation with the agent the entry named.
      await page.getByRole('banner').getByRole('button', { name: 'Account', exact: true }).click()
      await name.fill('Unsaved again')
      await chooseAgent('Beta agent')
      const created = page.waitForRequest((request) => request.method() === 'POST' && /\/conversations$/.test(new URL(request.url()).pathname))
      await discard.getByRole('button', { name: 'Discard', exact: true }).click()
      const start = page.getByRole('dialog', { name: 'New conversation' })
      await start.getByRole('radio', { name: 'Beta agent', checked: true }).waitFor()
      assert.equal(writes(), before)
      await start.getByRole('button', { name: 'Start chat', exact: true }).click()
      assert.equal(new URL((await created).url()).pathname, `/api/agents/${agentB}/conversations`)
      await page.locator('[data-view="chat"]').waitFor()
      assert.equal(writes(), before + 1, 'the conversation is created once')
      assert.deepEqual(state.errors, [])
    })
    await check('Back from a Settings section with an unsaved form keeps the address on the section shown until Discard', async () => {
      const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      await page.getByRole('banner').getByRole('button', { name: 'Settings', exact: true }).click()
      await page.locator('.settings-navigation').getByRole('button', { name: /^Runtime/ }).click()
      await page.waitForFunction(() => window.location.hash === '#/settings/runtime')
      await page.locator('.settings-navigation').getByRole('button', { name: /^Rules/ }).click()
      await page.waitForFunction(() => window.location.hash === '#/settings/rules')
      await page.getByRole('button', { name: /Add provider/ }).first().click()
      await page.locator('#provider-name').fill('Unsaved provider')
      const shown = await page.evaluate(() => window.location.hash)
      await page.goBack()
      await discard.waitFor()
      await page.waitForFunction((hash) => window.location.hash === hash, shown)
      await discard.getByRole('button', { name: 'Keep editing', exact: true }).click()
      await discard.waitFor({ state: 'detached' })
      await page.waitForTimeout(300)
      assert.equal(await page.evaluate(() => window.location.hash), shown, 'the address names the section that is shown')
      assert.equal(await page.locator('#provider-name').inputValue(), 'Unsaved provider')
      await page.goBack()
      await discard.getByRole('button', { name: 'Discard', exact: true }).click()
      await page.locator('#provider-name').waitFor({ state: 'detached' })
      await page.waitForFunction((hash) => window.location.hash !== hash && window.location.hash.startsWith('#/settings/'), shown)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state } = await open({ viewport: { width: 390, height: 844 } })
    await page.goto(origin)
    await page.getByRole('button', { name: /^Navigation: Chat/ }).waitFor()
    await check('phone: Escape on the discard question, asked from a rail entry that the pane change hides, does not leave focus on the page body', async () => {
      await page.getByRole('button', { name: /^Navigation: Chat/ }).click()
      await page.getByRole('banner').getByRole('button', { name: 'Settings', exact: true }).click()
      const frame = page.locator('.workspace-frame[data-view="settings"]')
      await frame.waitFor()
      const showRail = async () => {
        if (await frame.getAttribute('data-pane') !== 'rail') await frame.locator(':scope > .workspace-pane-switch > button').click()
        await page.waitForFunction(() => document.querySelector('.workspace-frame[data-view="settings"]')?.getAttribute('data-pane') === 'rail')
      }
      await showRail()
      // Add provider is a rail control: its press shows the form in the content pane.
      await frame.getByRole('button', { name: /Add provider/ }).first().click()
      await page.locator('#provider-name').fill('Unsaved on a phone')
      await showRail()
      await page.locator('.settings-navigation').getByRole('button', { name: /^Runtime/ }).click()
      const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      await discard.waitFor()
      await page.keyboard.press('Escape')
      await discard.waitFor({ state: 'detached' })
      // The entry that asked is hidden with its pane: focus is on the pane switch, where it goes after any other rail choice.
      await page.waitForFunction(() => document.activeElement?.closest('.workspace-frame[data-view="settings"] > .workspace-pane-switch') != null, null, { timeout: 5_000 })
      assert.equal(await page.locator('#provider-name').inputValue(), 'Unsaved on a phone')
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state } = await open({ viewport: { width: 390, height: 844 } })
    await page.goto(origin)
    await page.locator('#message').waitFor()
    await check('phone typing with a short visible height sets aside the top bar, pane switch and Runtime strip; More brings them back', async () => {
      const layout = () => page.evaluate(() => {
        const seen = (selector) => { const element = document.querySelector(selector); return element !== null && element.getBoundingClientRect().height > 2 }
        const more = document.querySelector('.composer-more')
        return { topbar: seen('.topbar'), gear: seen('.composer-skill-attach button[aria-label="Conversation display options"]'), paneSwitch: seen('.workspace-frame[data-view="chat"] > .workspace-pane-switch'),
          runtime: seen('.workspace-frame[data-view="chat"] > .jobs-inspector'), more: seen('.composer-more'), expanded: more?.getAttribute('aria-expanded') ?? null,
          send: seen('.message-submit'), attach: seen('.message-form > .attachment-controls button'), transcript: Math.round(document.querySelector('.messages').getBoundingClientRect().height) }
      })
      // A tall phone: nothing changes while typing, and More is not offered.
      await page.locator('#message').focus()
      assert.deepEqual({ ...await layout(), transcript: 0 }, { topbar: true, gear: true, paneSwitch: true, runtime: true, more: false, expanded: 'false', send: true, attach: true, transcript: 0 })
      // The keyboard shrinks the layout (Android) to a short height; the composer keeps focus.
      await page.setViewportSize({ width: 390, height: 480 })
      await page.waitForFunction(() => document.documentElement.hasAttribute('data-viewport-short'))
      const typing = await layout()
      assert.deepEqual({ ...typing, transcript: 0 }, { topbar: false, gear: true, paneSwitch: false, runtime: false, more: true, expanded: 'false', send: true, attach: true, transcript: 0 })
      // Out of sight, not out of reach: the box keeps its name, and the top bar, pane switch and Runtime stay in the accessibility tree.
      assert.equal(await page.getByRole('combobox', { name: 'New user message' }).count() + await page.getByRole('textbox', { name: 'New user message' }).count(), 1)
      assert.equal(await page.locator('.workspace-frame[data-view="chat"] > .workspace-pane-switch > button').isVisible(), true)
      assert.equal(await page.locator('.topbar .palette-button').isVisible(), true)
      // More is in the Tab order beside the toggles it shows; activating it keeps focus in the composer.
      for (let index = 0; index < 4 && !await page.locator('.composer-more').evaluate((button) => button === document.activeElement); index++) await page.keyboard.press('Tab')
      assert.equal(await page.locator('.composer-more').evaluate((button) => button === document.activeElement), true, 'More is reached by Tab from the message box')
      await page.keyboard.press('Enter')
      const shown = await layout()
      assert.deepEqual({ ...shown, transcript: 0 }, { topbar: true, gear: true, paneSwitch: true, runtime: true, more: true, expanded: 'true', send: true, attach: true, transcript: 0 })
      assert.ok(typing.transcript > shown.transcript, `typing keeps more transcript (${typing.transcript} px) than with More (${shown.transcript} px)`)
      const gear = page.getByRole('button', { name: 'Conversation display options' })
      await gear.click()
      assert.equal(await page.getByRole('checkbox', { name: 'Expand Tools' }).isVisible(), true)
      await page.keyboard.press('Escape')
      // A pointer press on More does not take focus from the message box (the on-screen keyboard stays up).
      await page.locator('#message').focus()
      await page.locator('.composer-more').click()
      assert.equal(await page.evaluate(() => document.activeElement?.id), 'message')
      assert.equal((await layout()).expanded, 'false')
      // Leaving the composer brings everything back and forgets More.
      await page.locator('.composer-more').click()
      await page.evaluate(() => document.activeElement.blur())
      assert.deepEqual({ ...await layout(), transcript: 0 }, { topbar: true, gear: true, paneSwitch: true, runtime: true, more: false, expanded: 'false', send: true, attach: true, transcript: 0 })
      await page.locator('#message').focus()
      assert.equal((await layout()).expanded, 'false', 'More starts closed on the next focus')
      // The keyboard closes with focus still in the box: the full layout is back.
      await page.setViewportSize({ width: 390, height: 844 })
      await page.waitForFunction(() => !document.documentElement.hasAttribute('data-viewport-short'))
      assert.deepEqual({ ...await layout(), transcript: 0 }, { topbar: true, gear: true, paneSwitch: true, runtime: true, more: false, expanded: 'false', send: true, attach: true, transcript: 0 })
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state, gate } = await open({ viewport: { width: 390, height: 844 }, touch: true })
    const release = gate(/\/execution-scopes$/)
    try {
      await page.goto(origin)
      await check('a slow context read and a closed task ledger keep space for typing, and More remains reversible', async () => {
        await page.getByText('Loading conversation contexts…').waitFor()
        await page.waitForFunction(id => window.__sources.some(source => source.url.includes(id)), alpha)
        await page.evaluate(({ alpha, data }) => window.__emit(alpha, 'conversation-state', data), { alpha, data: snapshot(alpha, { ledger }) })
        const panel = page.locator('.task-ledger')
        await panel.waitFor()
        const message = page.locator('#message')
        await message.fill('Draft to keep')
        await page.setViewportSize({ width: 390, height: 323 })
        await page.waitForFunction(() => document.documentElement.hasAttribute('data-viewport-short'))
        const submit = page.locator('.message-submit')
        assert.equal(await submit.isDisabled(), true)
        assert.equal(await submit.evaluate(button => document.getElementById(button.getAttribute('aria-describedby'))?.textContent), 'Loading conversation contexts…')
        assert.ok((await page.locator('.messages').boundingBox()).height >= 180)
        assert.ok((await panel.boundingBox()).height <= 2, 'the closed ledger steps aside while typing')
        const more = page.locator('.composer-more')
        await more.click()
        assert.ok((await panel.boundingBox()).height > 20)
        const runtime = await page.locator('.jobs-inspector').boundingBox()
        for (const button of [more, submit]) {
          const box = await button.boundingBox()
          assert.ok(box.y >= 0 && box.y + box.height <= runtime.y, `Less and Send stay reachable above Runtime: ${JSON.stringify({ box, runtime })}`)
        }
        await more.click()
        release()
        await page.locator('#conversation-context-status').waitFor({ state: 'detached' })
        await page.waitForFunction(() => document.querySelector('.message-submit')?.disabled === false)
        assert.equal(await message.inputValue(), 'Draft to keep')
        assert.equal(await message.evaluate(field => document.activeElement === field), true)
        assert.deepEqual(state.errors, [])
      })
    } finally { release(); await context.close() }
  })

  sections.add(async () => {
    // A touch phone (coarse pointer: the larger targets) with the keyboard up: an iPhone 15 leaves about 323 px.
    const { context, page, state } = await open({ viewport: { width: 390, height: 844 }, touch: true })
    await page.goto(origin)
    await page.locator('#message').waitFor()
    await check('phone typing keeps a readable transcript (180 px at 323 px visible, 230 px at 380 px) with the box, attach, More and Send on screen', async () => {
      const measure = () => page.evaluate(() => {
        const box = (selector) => document.querySelector(selector)?.getBoundingClientRect() ?? null
        const onScreen = (selector) => { const rect = box(selector); return rect !== null && rect.height > 2 && rect.top >= 0 && rect.bottom <= innerHeight + 0.5 }
        const textarea = document.querySelector('#message'), line = parseFloat(getComputedStyle(textarea).lineHeight)
        return { transcript: Math.round(box('.messages').height), boxLines: Math.round((box('#message').height / line) * 10) / 10,
          box: onScreen('#message'), attach: onScreen('.message-form > .attachment-controls button'), more: onScreen('.composer-more'), send: onScreen('.message-submit'),
          header: onScreen('[data-view="chat"] .workspace-content > .workspace-header'), topbar: (box('.topbar')?.height ?? 0) > 2 }
      })
      await page.locator('#message').focus()
      const minimums = { 323: 180, 380: 230 }
      for (const height of [323, 380]) {
        await page.setViewportSize({ width: 390, height })
        await page.waitForFunction(() => document.documentElement.hasAttribute('data-viewport-short'))
        const typing = await measure()
        assert.ok(typing.transcript >= minimums[height], `at ${height} px the transcript keeps ${typing.transcript} px while typing (at least ${minimums[height]})`)
        assert.ok(typing.boxLines >= 2, `the message box shows two lines (${typing.boxLines})`)
        assert.deepEqual({ ...typing, transcript: 0, boxLines: 0 }, { transcript: 0, boxLines: 0, box: true, attach: true, more: true, send: true, header: true, topbar: false })
        // A long draft grows the box only so far: Send and the action row stay above the keyboard.
        await page.locator('#message').fill(Array.from({ length: 14 }, (_, index) => `line ${index + 1} of a long draft`).join('\n'))
        const drafting = await measure()
        assert.ok(drafting.boxLines > typing.boxLines, `the box grows with the draft (${typing.boxLines} → ${drafting.boxLines} lines)`)
        assert.deepEqual({ ...drafting, transcript: 0, boxLines: 0 }, { transcript: 0, boxLines: 0, box: true, attach: true, more: true, send: true, header: true, topbar: false })
        await page.locator('#message').fill('')
      }
      // The top bar is out of sight, not out of reach: still in the accessibility tree, and focus there (Shift+Tab, a
      // screen reader) leaves the composer, so it shows again.
      assert.equal(await page.getByRole('button', { name: 'Go to', exact: true }).count(), 1)
      await page.locator('.topbar .palette-button').focus()
      assert.equal((await measure()).topbar, true)
      // Neither entering the composer on a button nor leaving it for a control
      // in the header may move the target between pointer press and release.
      await page.setViewportSize({ width: 390, height: 480 })
      await page.getByRole('button', { name: 'Context', exact: true }).tap()
      const contextDialog = page.getByRole('dialog', { name: 'Conversation context' })
      await contextDialog.getByRole('button', { name: 'Close dialog' }).tap()
      await contextDialog.waitFor({ state: 'detached' })
      await page.locator('#message').fill('Preserve this draft while checking the model')
      await page.getByRole('button', { name: /^Conversation settings/ }).tap()
      const settings = page.getByRole('dialog', { name: 'Conversation settings' })
      await settings.getByRole('button', { name: 'Done' }).tap()
      await settings.waitFor({ state: 'hidden' })
      assert.equal(await page.locator('#message').inputValue(), 'Preserve this draft while checking the model')
      // The keyboard closes: the tall phone layout is back.
      await page.locator('#message').focus()
      await page.setViewportSize({ width: 390, height: 844 })
      await page.waitForFunction(() => !document.documentElement.hasAttribute('data-viewport-short'))
      assert.equal((await measure()).topbar, true)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state } = await open({ viewport: { width: 390, height: 844 },
      providers: [authenticationProvider('provider-a', 'Fixture provider', 'codex')] })
    await page.route('**/api/agents/*/cron-jobs', route => route.fulfill({ json: [] }))
    await page.route('**/api/agents/*/cron-delivery-channels', route => route.fulfill({ json: { items: [] } }))
    // Presses the pane switch in the same frame the Cron view first shows it: sooner than any person, and than any
    // step of this script, which a loaded machine otherwise places before or after the frame's own timers by chance.
    await page.addInitScript(() => {
      const press = () => {
        const button = document.querySelector('.workspace-frame[data-view="cron"] .workspace-pane-switch > button')
        if (!button) return void requestAnimationFrame(press)
        window.__firstCronPane = button.textContent
        button.click()
      }
      requestAnimationFrame(press)
    })
    await page.goto(origin + '/#/cron')
    await check('the pane a phone user switches to stays, however soon after the view opens the press comes', async () => {
      await page.waitForFunction(() => window.__firstCronPane !== undefined)
      assert.equal(await page.evaluate(() => window.__firstCronPane), 'Hide Cron jobs', 'the view opened on its list')
      const frame = page.locator('.workspace-frame[data-view="cron"]')
      await page.waitForFunction(() => document.querySelector('.workspace-frame[data-view="cron"]')?.getAttribute('data-pane') === 'content')
      // List-first applies when a selection goes away; it never takes the pane back from a press.
      await page.waitForTimeout(500)
      assert.equal(await frame.getAttribute('data-pane'), 'content')
      await page.getByRole('button', { name: 'Cron jobs', exact: true }).click()
      assert.equal(await frame.getAttribute('data-pane'), 'rail')
    })
    await check('a phone view with nothing selected opens on its list, and on the content once something is chosen', async () => {
      const frame = page.locator('.workspace-frame[data-view="cron"]')
      await frame.waitFor()
      // No job is open: the list (and Add cron job) is what the phone shows, not "No cron job selected".
      await page.waitForFunction(() => document.querySelector('.workspace-frame[data-view="cron"]')?.getAttribute('data-pane') === 'rail')
      const add = page.getByRole('button', { name: /^Add cron job/ })
      assert.equal(await add.isVisible(), true)
      assert.equal(await page.getByRole('heading', { name: 'No cron job selected' }).isVisible(), false)
      await page.getByRole('button', { name: 'Hide Cron jobs', exact: true }).click()
      await page.getByRole('heading', { name: 'No cron job selected' }).waitFor()
      assert.equal(await frame.getAttribute('data-pane'), 'content')
      // The switch is the user's: list-first applies when a selection goes away, and never takes the pane back
      // from a press, however soon after the view opened it comes.
      // Cron has its own agent choice; changing it leaves Chat's conversation alone.
      await page.getByRole('button', { name: 'Cron jobs', exact: true }).click()
      const cronAgent = page.locator('#cron-agent')
      assert.equal(await cronAgent.inputValue(), agentA)
      await cronAgent.selectOption(agentB)
      await page.waitForFunction((id) => document.querySelector('#cron-agent')?.value === id, agentB)
      await page.getByRole('button', { name: /^Navigation: Cron/ }).click()
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await page.getByRole('button', { name: 'Conversations', exact: true }).click()
      assert.equal(await chatRow(page, 'Alpha conversation').getAttribute('aria-current'), 'true')
      assert.deepEqual(state.errors, [])
    })
    await check('Go to opens Add cron job directly on a phone', async () => {
      await page.getByRole('button', { name: 'Go to', exact: true }).click()
      const palette = page.getByRole('dialog', { name: 'Go to' })
      await palette.getByRole('combobox').fill('add cron')
      await palette.getByRole('option', { name: /^Add cron job/ }).click()
      await page.locator('#cron-prompt').waitFor()
      assert.equal(await page.locator('[data-view="cron"]').getAttribute('data-pane'), 'content')
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, requested } = await open()
    const originals = [0, 1].map(index => ({ id: uuid(110 + index), runId: uuid(300 + index),
      runSequence: 0, role: 'user', conversationId: alpha, createdAt: stamp(index + 1), content: 'Original ' + index }))
    await page.route(url => url.pathname === `/api/conversations/${alpha}/messages`, route =>
      route.fulfill({ json: [...messages[alpha], ...originals] }))
    await page.goto(origin)
    await check('clearing a sent edit and reloading preserves the editor, replacement guard and displaced draft', async () => {
      const box = page.locator('#message')
      const edit = index => page.locator(`[data-transcript-key="message:${originals[index].id}"] .message-edit`)
      await edit(0).waitFor()
      await box.fill('My original draft')
      await edit(0).click()
      await box.fill('')
      await page.waitForFunction(([key, id]) => {
        const saved = JSON.parse(sessionStorage.getItem(key) ?? '{}')
        return saved.sentEdit?.previousDraft === 'My original draft' && !saved.drafts[id]
      }, [COMPOSER_SESSION_KEY, alpha])
      await page.reload()
      await edit(1).waitFor()
      await page.getByText('Edit sent message', { exact: true }).waitFor()
      assert.equal(await box.inputValue(), '')
      await edit(1).click()
      const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      await discard.getByRole('button', { name: 'Keep editing' }).click()
      assert.equal(await box.inputValue(), '')
      await edit(1).click()
      await discard.getByRole('button', { name: 'Discard', exact: true }).click()
      assert.equal(await box.inputValue(), 'Original 1')
      await page.getByRole('button', { name: 'Cancel edit', exact: true }).click()
      assert.equal(await box.inputValue(), 'My original draft')
      assert.equal(requested(/\/(edit-turn|turns|queue)$/).length, 0)
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, requested, state } = await open()
    const originals = [{ id: uuid(110), runId: uuid(300), runSequence: 0, role: 'user', conversationId: alpha, createdAt: stamp(1), content: 'Original' }]
    const photo = { id: uuid(520), fileName: 'photo.png', mediaType: 'image/png', kind: 'image', previewable: true, byteLength: 70,
      sha256: 'b'.repeat(64), workspacePath: 'outbox/photo.png', createdAt: stamp(2) }
    await page.route(url => url.pathname === `/api/conversations/${alpha}/messages`, route =>
      route.fulfill({ json: [...messages[alpha], ...originals, { ...originals[0], id: uuid(111), runSequence: 1, role: 'assistant', content: 'Here it is', attachments: [photo] }] }))
    await page.route(url => url.pathname === `/api/attachments/${photo.id}/preview`, route => route.fulfill({ contentType: 'image/png',
      body: Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64') }))
    const uploads = []
    await page.route(url => url.pathname === `/api/conversations/${alpha}/attachments`, route => {
      if (route.request().method() !== 'POST') return route.fallback()
      const id = uuid(510 + uploads.length), name = /filename="([^"]+)"/.exec(route.request().postData() ?? '')?.[1]
      uploads.push(name)
      return route.fulfill({ status: 201, headers: { Location: `/api/conversations/${alpha}/attachments/${id}` },
        json: { id, fileName: name, mediaType: 'text/plain', kind: 'file', previewable: false, byteLength: 5,
          sha256: createHash('sha256').update('hello').digest('hex'), workspacePath: `inbox/${id}/${name}`, createdAt: stamp(9) } })
    })
    await page.goto(origin)
    const hint = page.locator('.file-drop'), ready = page.getByRole('list', { name: 'Files ready to send' })
    const transcript = page.locator('.messages'), rail = page.locator('.workspace-rail'), box = page.locator('#message')
    await page.locator('[data-transcript-key]').first().waitFor()

    // Events made in the page, for what the browser's own drags cannot do here: leave the page, or offer a file from it.
    const fire = (...types) => box.evaluate((element, names) => {
      const data = new DataTransfer(); data.items.add(new File(['x'], 'own.png', { type: 'image/png' }))
      for (const name of names) (name === 'dragstart' || name === 'dragend' ? document.body : element)
        .dispatchEvent(new DragEvent(name, { dataTransfer: data, bubbles: true, cancelable: true }))
    }, types)

    await check('a picture in a message opens over the page, not in a tab, and Escape returns to it', async () => {
      const picture = page.getByRole('list', { name: 'Message files' }).getByRole('button', { name: 'photo.png', exact: true })
      await picture.click()
      const viewer = page.getByRole('dialog', { name: 'photo.png' })
      await page.waitForFunction(() => document.querySelector('.media-viewer img')?.naturalWidth === 1)
      const download = viewer.getByRole('link', { name: 'Download' })
      assert.match(await download.getAttribute('href'), new RegExp(`^/api/attachments/${photo.id}/preview`))
      assert.equal(await download.getAttribute('download'), 'photo.png')
      await page.keyboard.press('Escape')
      await viewer.waitFor({ state: 'detached' })
      assert.equal(await picture.evaluate(element => element === document.activeElement), true)
      assert.equal(context.pages().length, 1)
    })
    await check('while a sent message is edited, a drag shows why no file can be added and a drop adds none', async () => {
      await page.locator(`[data-transcript-key="message:${originals[0].id}"] .message-edit`).click()
      await page.getByText('Edit sent message', { exact: true }).waitFor()
      const drag = await dragFiles(page, { 'edit.txt': 'hello' })
      await drag.over(transcript)
      await hint.getByText('Finish or cancel your edit before attaching files').waitFor()
      await drag.drop(transcript)
      await drag.cancel()
      await hint.waitFor({ state: 'hidden' })
      await drag.end()
      assert.equal(uploads.length, 0)
      assert.equal(new URL(page.url()).origin, origin)
      assert.equal(requested(/\/(turns|queue)$/).length, 0)
      await page.getByRole('button', { name: 'Cancel edit', exact: true }).click()
    })
    await check('an edit that starts during a drag changes the hint, which still goes when the drag leaves', async () => {
      await fire('dragenter', 'dragover')
      await hint.getByText('Drop files to attach them to your message').waitFor()
      await page.locator(`[data-transcript-key="message:${originals[0].id}"] .message-edit`).evaluate(button => button.click())
      await hint.getByText('Finish or cancel your edit before attaching files').waitFor()
      await fire('dragleave')
      await hint.waitFor({ state: 'hidden' })
      await page.getByRole('button', { name: 'Cancel edit', exact: true }).click()
    })
    await check('files dropped on the transcript or the message box are attached, in order', async () => {
      await box.fill('Look at these')
      const drag = await dragFiles(page, { 'one.txt': 'hello', 'two.txt': 'hello' })
      assert.equal(await hint.isVisible(), false)
      await drag.over(transcript)
      await hint.getByText('Drop files to attach them to your message').waitFor()
      const [pane, shown] = await Promise.all([page.locator('.workspace-content').boundingBox(), hint.boundingBox()])
      assert.deepEqual([shown.width, shown.height].map(Math.round), [pane.width, pane.height].map(Math.round))
      await drag.drop(transcript)
      await hint.waitFor({ state: 'hidden' })
      await ready.getByText('two.txt').waitFor()
      await drag.end()
      const onBox = await dragFiles(page, { 'three.txt': 'hello' })
      await onBox.drop(box)
      await ready.getByText('three.txt').waitFor()
      await onBox.end()
      assert.deepEqual(uploads, ['one.txt', 'two.txt', 'three.txt'])
      assert.equal(await box.inputValue(), 'Look at these')
    })
    await check('a drag that leaves or is cancelled takes its hint away and attaches nothing', async () => {
      const drag = await dragFiles(page, { 'left.txt': 'hello' })
      await drag.over(transcript); await hint.waitFor()
      await drag.over(rail); await hint.waitFor({ state: 'hidden' })
      await drag.over(transcript); await hint.waitFor()
      await drag.over(box); await page.waitForTimeout(250)
      assert.equal(await hint.isVisible(), true, 'moving within the conversation keeps the hint')
      await drag.cancel(); await hint.waitFor({ state: 'hidden' })
      await drag.end()
      assert.equal(uploads.length, 3)
    })
    await check('a file dropped outside the conversation or on a dialog is not opened in place of Harness', async () => {
      const drag = await dragFiles(page, { 'outside.txt': 'hello' })
      await drag.drop(rail)
      await page.getByRole('button', { name: 'File limits' }).click()
      const dialog = page.getByRole('dialog', { name: 'File limits' })
      await dialog.getByText(/drop files anywhere on the conversation/).waitFor()
      await drag.drop(dialog)
      await page.waitForTimeout(200)
      assert.equal(await hint.isVisible(), false)
      await page.keyboard.press('Escape')
      await drag.end()
      assert.equal(new URL(page.url()).origin, origin)
      assert.equal(await box.inputValue(), 'Look at these')
      assert.equal(uploads.length, 3)
    })
    await check('a dropped folder and too many files are refused with the reason, and nothing is uploaded', async () => {
      const folder = await dragFiles(page, { 'folder': null, 'beside.txt': 'hello' })
      await folder.drop(transcript)
      await page.getByText('Folders cannot be attached. Drop the files themselves, or a zip file.').waitFor()
      await folder.end()
      const many = await dragFiles(page, Object.fromEntries([1, 2, 3, 4, 5, 6, 7].map(n => [`many-${n}.txt`, 'hello'])))
      await many.drop(transcript)
      await page.getByText('A turn can include at most 6 files.').waitFor()
      await many.end()
      assert.equal(uploads.length, 3)
    })
    await check('text dragged into the message box still lands there', async () => {
      const text = await dragFiles(page, {}, [{ mimeType: 'text/plain', data: 'dragged words' }])
      await text.over(box)
      assert.equal(await hint.isVisible(), false)
      await text.drop(box)
      await text.end()
      assert.match(await box.inputValue(), /dragged words/)
      assert.equal(uploads.length, 3)
    })
    await check('an image dragged from the page itself is not attached, also after it left the page and came back', async () => {
      await fire('dragstart', 'dragenter', 'dragover', 'dragleave', 'dragenter', 'dragover')
      await page.waitForTimeout(100)
      assert.equal(await hint.isVisible(), false)
      await fire('drop', 'dragend')
      await page.waitForTimeout(100)
      assert.equal(uploads.length, 3)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  // Dropping several files at once is normal: whatever they are, the message box must not cover the conversation.
  for (const [device, viewport, transcriptHeight] of [['desktop', { width: 1280, height: 860 }, 200], ['phone', { width: 390, height: 844 }, 120], ['small phone', { width: 320, height: 640 }, 30]]) sections.add(async () => {
    const { context, page, state } = await open({ viewport, touch: device !== 'desktop' })
    const picture = (width, height) => ({ contentType: 'image/svg+xml',
      body: `<svg xmlns="http://www.w3.org/2000/svg" width="${width}" height="${height}"><rect width="100%" height="100%" fill="teal"/></svg>` })
    const sound = Buffer.alloc(44 + 16_000)
    sound.write('RIFF', 0); sound.writeUInt32LE(sound.length - 8, 4); sound.write('WAVEfmt ', 8); sound.writeUInt32LE(16, 16)
    sound.writeUInt16LE(1, 20); sound.writeUInt16LE(1, 22); sound.writeUInt32LE(8000, 24); sound.writeUInt32LE(16_000, 28)
    sound.writeUInt16LE(2, 32); sound.writeUInt16LE(16, 34); sound.write('data', 36); sound.writeUInt32LE(16_000, 40)
    const files = {
      'wide.png': ['image', 'image/png', picture(2400, 1500)], 'tall.jpg': ['image', 'image/jpeg', picture(600, 1400)],
      'clip.webm': ['video', 'video/webm', { contentType: 'video/webm', body: await fs.readFile(root + '/tests/Harness.Server.Tests/Fixtures/video-view.webm') }],
      'sound.wav': ['audio', 'audio/wav', { contentType: 'audio/wav', body: sound }], 'notes.txt': ['file', 'text/plain', null],
      'a picture whose name says at length what it shows, when and for whom.png': ['image', 'image/png', picture(1200, 900)],
    }
    const names = Object.keys(files), staged = [], removed = []
    const row = (index) => ({ id: uuid(530 + index), fileName: names[index], kind: files[names[index]][0], mediaType: files[names[index]][1],
      previewable: files[names[index]][2] !== null, byteLength: 5, sha256: createHash('sha256').update('hello').digest('hex'),
      workspacePath: `inbox/${uuid(530 + index)}/${names[index]}`, createdAt: stamp(9) })
    await page.route(url => url.pathname.startsWith(`/api/conversations/${alpha}/attachments`), route => {
      const method = route.request().method()
      if (method === 'DELETE') { removed.push(new URL(route.request().url()).pathname.split('/').at(-1)); return route.fulfill({ status: 204 }) }
      if (method !== 'POST') return route.fallback()
      const value = row(staged.length)
      staged.push(value.fileName)
      return route.fulfill({ status: 201, headers: { Location: `/api/conversations/${alpha}/attachments/${value.id}` }, json: value })
    })
    await page.route(url => /^\/api\/attachments\/[^/]+\/preview$/.test(url.pathname), route =>
      route.fulfill(files[names[Number(new URL(route.request().url()).pathname.split('/')[3].slice(-3)) - 530]][2]))
    // A text model: each picture, the video and the sound also gets a notice of its own.
    await page.route(url => url.pathname === '/api/providers/provider-a/models', route => route.fulfill({ json: { providerId: 'provider-a',
      providerType: 'codex', availability: 'available', error: null, media: { ceilingBytes: 2 ** 28, fileBytes: 2 ** 25, maxFiles: 6, turnBytes: 2 ** 29,
        mediaTypes: ['image/png', 'image/jpeg', 'video/webm', 'audio/wav'] }, models: [{ id: 'fixture-model', name: null, displayName: null, description: null,
        contextMaximum: 262144, supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault: true }] } }))
    await page.route(url => url.pathname.endsWith('/node-selection'), route => route.fulfill({ json: companionFixtureBody(new URL(route.request().url()).pathname) }))
    await page.goto(origin)
    await page.locator('[data-transcript-key]').first().waitFor()
    const list = page.getByRole('list', { name: 'Files ready to send' })
    const remove = (name) => list.getByRole('button', { name: `Remove ${name}`, exact: true })
    const whole = async (locator) => { const box = await locator.boundingBox()
      return box !== null && box.x >= 0 && box.y >= 0 && box.x + box.width <= viewport.width && box.y + box.height <= viewport.height }

    await check(`${device}: six staged files leave the transcript, Send and Attach files on the screen`, async () => {
      const drag = await dragFiles(page, Object.fromEntries(names.map((name) => [name, 'hello'])))
      await drag.drop(page.locator('.messages'))
      await drag.end()
      await list.getByText(names.at(-1), { exact: true }).waitFor()
      await page.waitForFunction(() => [...document.querySelectorAll('.staged-attachments img')].some((image) => image.naturalWidth === 2400)
        && document.querySelector('.staged-attachments video')?.readyState >= 1 && document.querySelector('.staged-attachments audio')?.readyState >= 1)
      await page.locator('.attachment-notice').nth(4).waitFor()
      assert.deepEqual([await whole(page.getByRole('button', { name: 'Send', exact: true })), await whole(page.locator('.attachment-controls button').first())], [true, true])
      const transcript = await page.locator('.messages').boundingBox()
      assert.ok(transcript.height >= transcriptHeight, `the transcript is ${transcript.height}px high`)
      assert.deepEqual(await page.evaluate(() => { const list = document.querySelector('.staged-attachments')
        return [list.scrollWidth - list.clientWidth, document.documentElement.scrollWidth - innerWidth] }), [0, 0])
    })
    await check(`${device}: every staged file shows its whole name, opens, and can be removed by touch and keyboard`, async () => {
      for (const name of names) {
        const text = list.getByText(name, { exact: true })
        await text.scrollIntoViewIfNeeded()
        const [frame, box, side] = await Promise.all([list.boundingBox(), text.boundingBox(), remove(name).boundingBox()])
        assert.ok(box.x >= frame.x && box.x + box.width <= side.x + 1 && box.y >= frame.y - 1 && box.y + box.height <= frame.y + frame.height + 1,
          `${name}: ${JSON.stringify({ frame, box, side })}`)
        assert.ok(Math.min(side.width, side.height) >= (device === 'desktop' ? 24 : 40), `${name}: ${JSON.stringify(side)}`)
      }
      await list.getByRole('button', { name: 'tall.jpg', exact: true }).click()
      const viewer = page.getByRole('dialog', { name: 'tall.jpg' })
      await page.waitForFunction(() => document.querySelector('.media-viewer img')?.naturalWidth === 600)
      // The server serves a file's content only once it was sent (a draft is not a published download): its preview always.
      const download = viewer.getByRole('link', { name: 'Download' })
      assert.match(await download.getAttribute('href'), new RegExp(`^/api/attachments/${uuid(531)}/preview`))
      assert.equal(await download.getAttribute('download'), 'tall.jpg')
      await page.keyboard.press('Escape')
      await viewer.waitFor({ state: 'detached' })
      const focused = () => page.evaluate(() => document.activeElement.getAttribute('aria-label') ?? document.activeElement.id)
      await remove('notes.txt').focus()
      await page.keyboard.press('Enter')
      await remove('notes.txt').waitFor({ state: 'detached' })
      await page.waitForFunction(() => document.activeElement !== document.body)
      assert.equal(await focused(), `Remove ${names.at(-1)}`)
      await page.keyboard.press('Enter')
      await remove(names.at(-1)).waitFor({ state: 'detached' })
      await page.waitForFunction(() => document.activeElement !== document.body)
      assert.equal(await focused(), 'Remove sound.wav')
      for (const name of ['wide.png', 'tall.jpg', 'clip.webm', 'sound.wav']) await (device === 'desktop' ? remove(name).click() : remove(name).tap())
      await list.waitFor({ state: 'detached' })
      assert.equal(removed.length, names.length)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    // An earlier tab may have saved the skill selection before learning the conversation title.
    const storage = encodeComposerSession({ drafts: {}, queues: {}, conversations: {},
      skills: { [alpha]: [{ id: uuid(343), title: 'Only attachment', origin: 'user' }] } })
    const { context, page, requested } = await open({ storage: [[COMPOSER_SESSION_KEY, storage]] })
    await page.goto(origin)
    await check('an unsent skill alone keeps its conversation while another is open and can be removed without sending', async () => {
      await page.getByRole('button', { name: 'Remove skill Only attachment' }).waitFor()
      await openChat(page, 'Beta conversation')
      await page.getByRole('heading', { name: 'Beta conversation' }).waitFor()
      const work = page.getByRole('navigation', { name: 'Unsent work in other conversations' })
      await work.getByRole('button', { name: /Alpha conversation · Draft/ }).waitFor()
      assert.doesNotMatch(await work.innerText(), /Only attachment/)
      // The page knows the conversation (any agent's), so its unsent work is removed where it is.
      assert.equal(await work.getByRole('button', { name: /^Remove/ }).count(), 0)
      await work.getByRole('button', { name: /Alpha conversation · Draft/ }).click()
      await page.getByRole('button', { name: 'Remove skill Only attachment' }).click()
      await openChat(page, 'Beta conversation')
      await page.getByRole('heading', { name: 'Beta conversation' }).waitFor()
      await work.waitFor({ state: 'detached' })
      await page.waitForFunction(([key, id]) => !JSON.parse(sessionStorage.getItem(key)).skills?.[id], [COMPOSER_SESSION_KEY, alpha])
      assert.equal(requested(/\/(turns|queue)$/).length, 0)
    })
    await context.close()
  })

  sections.add(async () => {
    const deleted = uuid(338)
    const storage = encodeComposerSession({ drafts: {}, queues: { [alpha]: [{ id: 'review', phase: 'failed', content: 'Review this' }] },
      conversations: { [deleted]: { agentId: agentA, title: 'Gone chat' } },
      sentEdit: { conversationId: deleted, runId: uuid(339), messageId: uuid(340), requestId: uuid(341),
        createdAt: stamp(1), hiddenTurns: 1, attachments: 0, coding: false, previousDraft: 'Do not revive',
        previousSkills: [{ id: uuid(342), title: 'Owned skill', origin: 'user' }] } })
    const { context, page } = await open({ storage: [[COMPOSER_SESSION_KEY, storage]] })
    await page.goto(origin)
    await check('removing a blank orphaned sent edit releases its ownership of the editor', async () => {
      await page.getByRole('button', { name: 'Remove orphaned unsent work for Gone chat' }).click()
      await page.getByRole('button', { name: 'Confirm remove', exact: true }).click()
      await page.waitForFunction(key => JSON.parse(sessionStorage.getItem(key) ?? '{}').sentEdit === null, COMPOSER_SESSION_KEY)
      await page.getByRole('button', { name: 'Edit queued turn 1' }).click()
      await page.getByText('Edit queued message', { exact: true }).waitFor()
      assert.equal(await page.locator('#message').inputValue(), 'Review this')
      const serialized = await page.evaluate(key => sessionStorage.getItem(key), COMPOSER_SESSION_KEY)
      assert.doesNotMatch(serialized, /Do not revive|Owned skill/)
    })
    await context.close()
  })

  sections.add(async () => {
    // A restored selection with a turn this tab still held (a queue kept in sessionStorage, as before the server
    // queue): nothing is sent before that conversation's runs are observed; then, with a run running, the turn goes
    // to the server's queue instead of waiting in the tab, and the tab keeps no copy.
    const queued = encodeComposerSession({ drafts: {}, queues: { [alpha]: [{ id: 'queued-turn-1', content: 'Queued work', phase: 'pending' }] },
      conversations: { [alpha]: { agentId: agentA, title: 'Alpha conversation' } } })
    const navigation = JSON.stringify({ view: 'settings', agentId: agentA, conversationId: alpha, settingsSection: 'connections',
      settingsRegistry: 'providers' })
    const active = run(uuid(303), alpha, 'running', 9)
    runs[alpha].push(active)
    const { context, page, state, gate, requested } = await open({ storage: [[COMPOSER_SESSION_KEY, queued], [WORKSPACE_NAVIGATION_KEY, navigation]] })
    const server = queueFixture(alpha, active)
    server.attach(page, state)
    const release = gate(new RegExp(`/api/conversations/${alpha}/runs$`))
    await page.goto(origin)
    await check('a turn held in the tab waits for the conversation run state, then goes to the server queue while the run is running', async () => {
      await page.waitForFunction(() => document.querySelector('[data-view="settings"]') || document.querySelector('[role="status"]'))
      await page.waitForFunction((alpha) => window.__sources.some((source) => source.url.includes(alpha)), alpha)
      await page.waitForTimeout(400)
      assert.equal(requested(/\/(turns|queue)$/).length, 0, 'sent before run state was observed')
      release()
      await page.waitForFunction(([key, id]) => !(JSON.parse(sessionStorage.getItem(key) ?? '{}').queues ?? {})[id]?.length, [COMPOSER_SESSION_KEY, alpha])
      // Sent once, to the queue, under the turn's own request ID; never as a turn while the run is running.
      assert.deepEqual(server.posts, [{ content: 'Queued work', requestId: 'queued-turn-1' }])
      assert.equal(requested(/\/turns$/).length, 0, 'sent as a turn while a run is running')
      assert.deepEqual(server.entries.map((entry) => entry.content), ['Queued work'])
      await page.waitForTimeout(400)
      assert.equal(requested(/\/queue$/).length, 1, 'sent again')
      assert.deepEqual(state.errors, [])
    })
    runs[alpha].pop()
    await context.close()
  }, { exclusive: true }) // It adds a run to the shared fixture while it runs.

  sections.add(async () => {
    // The queue head's dispatch starts in an effect, before its 'dispatching' phase renders.
    // A Delete handled in that window (here clicked as the dispatch writes its request, which it does synchronously)
    // still sees the pending row; it must neither drop the head nor delete its sent files.
    const file = uuid(501)
    const queued = encodeComposerSession({ drafts: {}, queues: { [alpha]: [{ id: 'queued-turn-2', content: 'With a file',
      attachmentIds: [file], phase: 'pending' }] }, conversations: { [alpha]: { agentId: agentA, title: 'Alpha conversation' } } })
    const navigation = JSON.stringify({ view: 'chat', agentId: agentA, conversationId: alpha, settingsSection: 'connections',
      settingsRegistry: 'providers' })
    const { context, page, state, requested, gate } = await open({ storage: [[COMPOSER_SESSION_KEY, queued], [WORKSPACE_NAVIGATION_KEY, navigation]] })
    await page.addInitScript(() => {
      const stringify = JSON.stringify
      window.__clickedDuringDispatch = null
      JSON.stringify = function (value, ...rest) {
        if (value?.content === 'With a file' && !value.phase && window.__clickedDuringDispatch === null) {
          const button = document.querySelector('button[aria-label="Delete queued turn 1"]')
          window.__clickedDuringDispatch = Boolean(button)
          button?.click()
        }
        return stringify.call(this, value, ...rest)
      }
    })
    await page.goto(origin)
    await check('a queued head whose dispatch has started is not discarded by a stale Delete', async () => {
      await page.waitForFunction(() => document.querySelector('.queued-turn-list li')?.textContent.includes('Failed'))
      assert.equal(await page.evaluate(() => window.__clickedDuringDispatch), true, 'Delete was not clicked during dispatch')
      assert.equal(requested(/\/turns$/).length, 1)
      assert.equal(requested(/\/queue$/).length, 0, 'nothing is running, so the message is a turn')
      assert.deepEqual(state.requests.filter((request) => request.method === 'DELETE').map((request) => request.path), [],
        'the dispatched turn\'s file was deleted')
      assert.equal(await page.locator('.queued-turn-list li').count(), 1)
      assert.deepEqual(state.errors, [])
    })
    await check('failed messages keep Retry on short screens, with no second Retry during dispatch', async () => {
      await page.setViewportSize({ width: 390, height: 480 })
      await page.waitForFunction(() => document.documentElement.hasAttribute('data-viewport-short'))
      const row = page.locator('.queued-turn-list li')
      const retry = row.getByRole('button', { name: 'Retry queued turn 1' })
      await retry.waitFor()
      assert.equal(await row.locator('.queued-turn-error').isVisible(), true)
      assert.equal(requested(/\/turns$/).length, 1)
      const hold = gate(/\/turns$/)
      try {
        await retry.click()
        // On its way it is a message of the transcript, and no longer one that waits.
        await page.locator('.messages').getByRole('article', { name: 'user, sending' }).waitFor()
        assert.equal(await row.count(), 0)
      } finally { hold() }
      await retry.waitFor()
      assert.equal(requested(/\/turns$/).length, 2)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    // The server-side queue seen from two pages of one account (two tabs, or two devices): what one queues the other
    // shows, edits and deletes, and the run's end sends the next message with neither page doing anything.
    const active = run(uuid(304), alpha, 'running', 9)
    runs[alpha].push(active)
    const server = queueFixture(alpha, active)
    const file = { id: uuid(500), fileName: 'pasted.txt', mediaType: 'text/plain', kind: 'file', previewable: false, byteLength: 5,
      sha256: createHash('sha256').update('hello').digest('hex'), workspacePath: `inbox/${uuid(500)}/pasted.txt`, createdAt: stamp(9) }
    server.files.set(file.id, file)
    const first = await open(), second = await open()
    for (const tab of [first, second]) {
      server.attach(tab.page, tab.state)
      await tab.page.goto(origin)
      await tab.page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
      await tab.page.getByRole('button', { name: 'Queue', exact: true }).waitFor()
    }
    const rows = (tab) => tab.page.locator('.queued-turn-list li')
    const rowTexts = (tab) => rows(tab).evaluateAll((items) => items.map((item) => item.querySelector('.queued-turn-preview').textContent.trim()))
    const mutations = (tab) => tab.state.requests.filter((request) => request.method !== 'GET' && /\/(queue(\/[^/]+)?|turns|steer)$/.test(request.path))
      .map((request) => `${request.method} ${request.path.split('/').slice(4).join('/')}`)

    await check('a message sent during a run is queued on the server at once and shows in another tab', async () => {
      await first.page.locator('#message').fill('Then run the tests')
      await first.page.getByRole('button', { name: 'Queue', exact: true }).click()
      await rows(second).filter({ hasText: '1. Then run the tests' }).waitFor()
      await rows(first).filter({ hasText: '1. Then run the tests' }).filter({ hasText: 'Waiting' }).waitFor()
      assert.equal(server.posts.length, 1)
      assert.equal(server.posts[0].content, 'Then run the tests')
      assert.deepEqual(mutations(first), ['POST queue'])
      assert.deepEqual(mutations(second), [])
      assert.equal(await first.page.locator('#message').inputValue(), '')
      // The server holds it: the tab keeps no copy that a closed page would lose.
      assert.deepEqual((JSON.parse(await first.page.evaluate((key) => sessionStorage.getItem(key), COMPOSER_SESSION_KEY) ?? '{}').queues ?? {})[alpha] ?? [], [])
      // What Queue does, and how Steer differs, is said beside the list in both tabs.
      for (const tab of [first, second]) {
        const explanation = tab.page.locator('.queue-explanation')
        const summary = explanation.locator('summary')
        assert.match(await summary.innerText(), /Stop keeps the queue/)
        await summary.click()
        const note = await explanation.innerText()
        assert.match(note, /sent one at a time, each as its own turn, when this work has finished, even if this page is closed/)
        assert.match(note, /Stop ends the current run and leaves the queue in place/)
        const stop = tab.page.getByRole('button', { name: 'Stop', exact: true })
        assert.match(await stop.getAttribute('title'), /The next queued message follows/)
        assert.equal(await stop.getAttribute('aria-describedby'), 'queue-explanation')
        assert.match(note, /Steer puts the first one into the running work now instead/)
        await summary.click()
        assert.match(await tab.page.getByRole('button', { name: 'Steer active run with first queued turn' }).getAttribute('title'), /instead of leaving it queued for a turn of its own/)
      }
    })

    await check('the other tab edits a queued message in place and the first tab shows the new text', async () => {
      await first.page.getByRole('button', { name: 'Edit queued turn 1' }).click()
      await first.page.locator('#message').fill('This edit must survive the other tab')
      await second.page.getByRole('button', { name: 'Edit queued turn 1' }).click()
      assert.equal(await second.page.locator('#message').inputValue(), 'Then run the tests')
      await second.page.getByText('Editing queued message 1; saving keeps its queue position.').waitFor()
      assert.equal(await second.page.evaluate(() => document.activeElement?.id), 'message')
      await second.page.locator('#message').fill('Then run the tests and the linter')
      const release = second.gate(/\/queue\/[^/]+$/)
      try {
        await second.page.getByRole('button', { name: 'Update', exact: true }).click()
        await second.page.getByText('Saving queued message…').waitFor()
        assert.equal(await second.page.getByRole('button', { name: 'Cancel edit' }).isDisabled(), true)
        assert.equal(await second.page.locator('#message').isEditable(), false)
        await second.page.locator('#message').press('Enter')
        assert.equal(mutations(second).length, 1)
      } finally { release() }
      await rows(first).filter({ hasText: '1. Then run the tests and the linter' }).waitFor()
      await rows(second).filter({ hasText: '1. Then run the tests and the linter' }).filter({ hasText: 'Waiting' }).waitFor()
      assert.deepEqual(mutations(second), [`PUT queue/${server.entries[0].id}`])
      assert.equal(await second.page.locator('#message').inputValue(), '')
      assert.equal(await second.page.getByText('Editing queued message').count(), 0)
      assert.equal(server.entries.length, 1)
      await first.page.getByText(/This message changed elsewhere/).waitFor()
      const originalViewport = first.page.viewportSize()
      await first.page.setViewportSize({ width: 320, height: 568 })
      const conflict = first.page.locator('.queue-edit-banner')
      assert.ok(await conflict.evaluate(row => row.scrollWidth <= row.clientWidth), 'actions fit the narrow edit banner')
      await conflict.locator('summary').click()
      await conflict.getByText('Then run the tests and the linter', { exact: true }).waitFor()
      await conflict.locator('summary').click()
      assert.equal(await first.page.locator('#message').inputValue(), 'This edit must survive the other tab')
      await first.page.setViewportSize(originalViewport)
      assert.equal(await first.page.getByRole('button', { name: 'Update', exact: true }).isDisabled(), true)
      await first.page.locator('#message').press('Enter')
      assert.deepEqual(mutations(first), ['POST queue'])
      await first.page.getByRole('button', { name: 'Cancel edit' }).click()
      const keep = first.page.getByRole('button', { name: 'Keep editing' })
      await keep.waitFor()
      assert.equal(await keep.evaluate(button => button === document.activeElement), true)
      await keep.click()
      await first.page.getByRole('button', { name: 'Use text as draft' }).click()
      assert.equal(await first.page.locator('#message').inputValue(), 'This edit must survive the other tab')
      await first.page.locator('#message').fill('')
    })

    await check('a queued message takes its staged files with it, and the other tab deletes it with them', async () => {
      await first.page.locator('#message').evaluate((element) => {
        const data = new DataTransfer(); data.items.add(new File(['hello'], 'pasted.txt', { type: 'text/plain' }))
        element.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }))
      })
      await first.page.getByRole('list', { name: 'Files ready to send' }).getByText('pasted.txt').waitFor()
      await first.page.locator('#message').fill('Review this file afterwards')
      await first.page.getByRole('button', { name: 'Queue', exact: true }).click()
      await rows(second).filter({ hasText: '2. Review this file afterwards · 1 file' }).waitFor()
      await rows(first).filter({ hasText: '2. Review this file afterwards · 1 file' }).waitFor()
      assert.deepEqual(server.posts[1].attachmentIds, [file.id])
      // The file is the queued message's now, no longer one of the composer's ready files.
      assert.equal(await first.page.getByRole('list', { name: 'Files ready to send' }).count(), 0)
      assert.deepEqual(await rowTexts(first), await rowTexts(second))
      // A message with files is always a turn of its own: Steer is not offered for it, only for the first, plain one.
      assert.equal(await second.page.locator('.queue-steer').count(), 1)

      const removed = server.entries[1].id
      await second.page.getByRole('button', { name: 'Delete queued turn 2' }).click()
      const dialog = second.page.getByRole('dialog', { name: 'Delete queued message?' })
      assert.equal(await dialog.getByRole('button', { name: 'Cancel', exact: true }).evaluate(button => button === document.activeElement), true)
      await second.page.keyboard.press('Escape')
      assert.equal(server.entries.length, 2)
      assert.equal(mutations(second).length, 1)
      await second.page.getByRole('button', { name: 'Delete queued turn 2' }).click()
      await dialog.getByRole('button', { name: 'Delete message', exact: true }).click()
      await first.page.waitForFunction(() => document.querySelectorAll('.queued-turn-list li').length === 1)
      await second.page.waitForFunction(() => document.querySelectorAll('.queued-turn-list li').length === 1)
      // The entry's deletion, then its file's removal, both by the tab that deleted it.
      assert.deepEqual(mutations(second).slice(1), [`DELETE queue/${removed}`])
      await eventually(() => second.state.requests.some((request) => request.method === 'DELETE' && request.path === `/api/conversations/${alpha}/attachments/${file.id}`))
      assert.deepEqual(server.entries.map((entry) => entry.content), ['Then run the tests and the linter'])
    })

    await check('when the run ends the next queued message is sent without any tab acting', async () => {
      const before = [mutations(first).length, mutations(second).length]
      await first.page.locator('#message').fill('And a last one')
      await first.page.getByRole('button', { name: 'Queue', exact: true }).click()
      await rows(second).filter({ hasText: '2. And a last one' }).waitFor()
      const next = await server.endRun()
      for (const tab of [first, second]) {
        // The message is in the transcript as the new turn; the other one still waits, now first, behind that turn.
        await tab.page.locator('[data-transcript-key]').filter({ hasText: 'Then run the tests and the linter' }).first().waitFor()
        await tab.page.waitForFunction(() => document.querySelectorAll('.queued-turn-list li').length === 1)
        assert.deepEqual(await rowTexts(tab), ['1. And a last one'])
      }
      assert.equal(server.entries[0].runId, next.id)
      await first.page.waitForTimeout(400)
      // Only the one message queued in this check was requested: neither tab sent a turn or queued anything again.
      assert.deepEqual([mutations(first).length, mutations(second).length], [before[0] + 1, before[1]])
      assert.equal(first.requested(/\/turns$/).length + second.requested(/\/turns$/).length, 0)
      assert.equal(server.posts.length, 3)
      // An entry that was sent meanwhile cannot be changed: the tab says so and drops the row.
      const stale = server.entries[0].id
      server.entries = []
      await second.page.getByRole('button', { name: 'Delete queued turn 1' }).click()
      await second.page.getByRole('button', { name: 'Delete message', exact: true }).click()
      await second.page.getByText('That queued message is no longer waiting: it was already sent, steered or deleted.').first().waitFor()
      await second.page.waitForFunction(() => document.querySelectorAll('.queued-turn-list li').length === 0)
      assert.deepEqual(mutations(second).at(-1), `DELETE queue/${stale}`)
      assert.deepEqual([...first.state.errors, ...second.state.errors], [])
    })

    await check('a queue left behind a stopped run says what sends it', async () => {
      await server.publish()
      await first.page.waitForFunction(() => document.querySelectorAll('.queued-turn-list li').length === 0)
      await first.page.locator('#message').fill('Written before the stop')
      await first.page.getByRole('button', { name: 'Queue', exact: true }).click()
      await rows(second).filter({ hasText: '1. Written before the stop' }).waitFor()
      // Held behind a run that was stopped (a refused deletion): the next message is sent, and the queue follows it.
      await server.setHold('stopped')
      for (const tab of [first, second]) {
        await tab.page.locator('.queue-explanation').filter({ hasText: 'the work before them was stopped' }).waitFor()
        assert.match(await tab.page.locator('.queue-explanation').textContent(), /sent in order after the next message you send/)
        await tab.page.getByRole('button', { name: 'Send', exact: true }).waitFor()
        // Nothing is working, so there is nothing to steer; the entry can still be edited or deleted.
        assert.equal(await tab.page.locator('.queue-steer').count(), 0)
        assert.equal(await tab.page.getByRole('button', { name: 'Edit queued turn 1' }).count(), 1)
        assert.equal(await tab.page.getByRole('button', { name: 'Delete queued turn 1' }).count(), 1)
      }
      server.entries = []
      await server.setHold(null)
      for (const tab of [first, second]) await tab.page.getByRole('button', { name: 'Queue', exact: true }).waitFor()
      assert.deepEqual([...first.state.errors, ...second.state.errors], [])
    })

    await check('the conditional write preserves a refused edit and deletion even before the live update arrives', async () => {
      const box = first.page.locator('#message')
      await box.fill('Original')
      await first.page.getByRole('button', { name: 'Queue', exact: true }).click()
      await first.page.getByRole('button', { name: 'Edit queued turn 1' }).click()
      await box.fill('Personal changes')
      const other = { ...server.entries[0], content: 'Concurrent change', queueVersion: 'c'.repeat(64) }
      server.entries = [other]
      await first.page.getByRole('button', { name: 'Update', exact: true }).click()
      await first.page.getByText(/This message changed elsewhere/).waitFor()
      assert.equal(await box.inputValue(), 'Personal changes')
      assert.equal(server.entries[0].content, 'Concurrent change')
      await first.page.getByRole('button', { name: 'Cancel edit' }).click()
      await first.page.getByRole('button', { name: 'Discard edit', exact: true }).click()
      await server.publish()
      await rows(first).filter({ hasText: 'Concurrent change' }).waitFor()
      await first.page.getByRole('button', { name: 'Edit queued turn 1' }).click()
      await box.fill('Keep my edit')
      await first.page.getByRole('button', { name: 'Delete queued turn 1' }).click()
      server.entries = [{ ...other, queueVersion: 'd'.repeat(64), content: 'Latest' }]
      await first.page.getByRole('button', { name: 'Delete message', exact: true }).click()
      await first.page.getByText(/This message changed elsewhere/).waitFor()
      assert.equal(await box.inputValue(), 'Keep my edit')
      assert.equal(server.entries[0].content, 'Latest')
      await first.page.getByRole('button', { name: 'Cancel edit' }).click()
      await first.page.getByRole('button', { name: 'Discard edit', exact: true }).click()
      await server.publish()
      await rows(first).filter({ hasText: 'Latest' }).waitFor()
    })

    await check('a server steer keeps its version across ambiguous replies and never resends a server-owned restart', async () => {
      const count = server.posts.length
      const observed = []
      const entry = server.entries[0]
      const payload = { requestId: entry.requestId, content: entry.content, expectedQueueVersion: entry.queueVersion }
      await first.page.route(/\/api\/runs\/[^/]+$/, (route, request) => {
        const runId = new URL(request.url()).pathname.split('/').at(-1)
        return route.fulfill({ json: run(runId, alpha, 'running', 95) })
      })
      await first.page.route(/\/runs\/[^/]+\/steer$/, (route, request) => {
        observed.push(request.postDataJSON())
        if (observed.length === 1)
          return route.fulfill({ status: 409, json: { error: 'Checking delivery.', code: 'steering_in_progress' } })
        if (observed.length === 2) return route.fulfill({ status: 202, json: { disposition: 'restart' } })
        if (observed.length === 3)
          return route.fulfill({ status: 202, json: { disposition: 'restart', queueRetained: true } })
        return route.fulfill({ status: 404, json: { error: 'The queued instruction is gone.', code: 'queue_entry_gone' } })
      })
      await first.page.locator('.queue-steer').click()
      const retry = first.page.getByRole('button', { name: 'Retry queued turn 1' })
      await retry.waitFor()
      assert.deepEqual(observed, [payload])
      await retry.click()
      await first.page.locator('.composer-status-text').filter({ hasText: 'did not confirm who holds' }).waitFor()
      assert.deepEqual(observed, [payload, payload])
      await retry.click()
      await first.page.locator('.queue-steer').waitFor()
      assert.deepEqual(observed, [payload, payload, payload])
      assert.equal(server.posts.length, count)
      // A separate click races deletion by another device. No new instruction.
      server.entries = []
      await first.page.locator('.queue-steer').click()
      await first.page.getByText('The queued instruction is gone.').first().waitFor()
      await first.page.waitForFunction(() => !document.querySelector('.queued-turn-list li'))
      assert.deepEqual(observed, [payload, payload, payload, payload])
      assert.equal(server.posts.length, count)
      assert.equal(first.requested(/\/turns$/).length, 0)
    })

    await check('a conversation with queued messages can be deleted: the confirmation says what is discarded and the request takes the queue along', async () => {
      // Working with nothing queued (both tabs read the emptied queue): Stop comes first, as before.
      await server.publish()
      await first.page.waitForFunction(() => document.querySelectorAll('.queued-turn-list li').length === 0)
      await first.page.getByText('Manage selected', { exact: true }).click()
      const remove = first.page.getByRole('button', { name: 'Delete conversation Alpha conversation', exact: true })
      assert.equal(await remove.isDisabled(), true)
      // With a queued message Stop would only send it, so the deletion is offered and says what goes with it.
      await first.page.locator('#message').fill('Never sent')
      await first.page.getByRole('button', { name: 'Queue', exact: true }).click()
      await rows(first).filter({ hasText: '1. Never sent' }).waitFor()
      await remove.click()
      await first.page.getByText('Delete conversation Alpha conversation? This cannot be undone. The work in progress will be stopped and its 1 queued message discarded without being sent.').waitFor()
      // Replacing the reviewed content still changes the consequences even with the same count.
      server.entries = [{ ...server.entries[0], content: 'Revised in another tab', queueVersion: 'd'.repeat(64) }]
      await server.publish()
      await rows(first).filter({ hasText: 'Revised in another tab' }).waitFor()
      await remove.waitFor()
      assert.equal(await first.page.getByRole('button', { name: 'Confirm delete', exact: true }).count(), 0)
      assert.equal(first.state.requests.filter(r => r.method === 'DELETE' && r.path === `/api/conversations/${alpha}`).length, 0)
      await remove.click()
      await first.page.route((url) => url.pathname === `/api/conversations/${alpha}`,
        (route, request) => request.method() === 'DELETE' ? route.fulfill({ status: 204 }) : route.fallback())
      const deleting = first.page.waitForRequest((request) => request.method() === 'DELETE' && new URL(request.url()).pathname === `/api/conversations/${alpha}`)
      await first.page.getByRole('button', { name: 'Confirm delete', exact: true }).click()
      assert.equal(new URL((await deleting).url()).search, '?discardQueue=true')
      await first.page.locator('#messages-title').filter({ hasText: 'Alpha conversation' }).waitFor({ state: 'detached' })
      assert.deepEqual(first.state.errors, [])
    })
    runs[alpha].pop()
    await first.context.close()
    await second.context.close()
  }, { exclusive: true }) // It adds a run to the shared fixture while it runs.

  sections.add(async () => {
    const { context, page, state } = await open()
    await page.route(url => url.pathname === '/api/usage', route => {
      const query = new URL(route.request().url()).searchParams
      const totals = { calls: 1, failedCalls: 0, cancelledCalls: 0, inputTokens: 10, cachedInputTokens: 0, cacheWriteInputTokens: 0,
        outputTokens: 2, uncountedCalls: 0, costUsd: 0, unpricedCalls: 1 }
      const rates = { prefillTps: null, decodeTps: null, ttftMs: null }
      const provider = { providerId: uuid(702), providerName: 'Test model', providerType: 'fixture', model: 'test' }
      const bucketStart = new Date(Date.parse(query.get('to')) - 86400000).toISOString()
      return route.fulfill({ json: {
        from: query.get('from'), to: query.get('to'), bucket: query.get('bucket'), timeZone: query.get('tz'), rawRetentionDays: 90,
        subject: { kind: 'self', userId: 'fixture-user', displayName: 'Fixture user' }, totals,
        byProvider: [{ ...totals, ...rates, ...provider }], byPurpose: [{ ...totals, kind: 'user', purpose: 'chat' }],
        series: [{ ...totals, ...rates, bucketStart, providerId: provider.providerId, kind: 'user' }],
        recentCalls: [{ ...provider, completedAt: stamp(0), purpose: 'chat', kind: 'user', outcome: 'succeeded',
          durationMs: 100, inputTokens: 10, cachedInputTokens: 0, cacheWriteInputTokens: 0, outputTokens: 2,
          queueMs: null, ttftMs: null, prefillMs: null, decodeMs: null, prefillTps: null, decodeTps: null, costUsd: null }],
        pricing: [{ ...provider, shared: false, canEdit: true, pricing: null }],
      } })
    })
    await page.goto(origin)
    await check('Usage filters preserve a pricing draft, and leaving its scope or view asks first', async () => {
      const nav = page.getByRole('navigation', { name: 'Primary navigation' })
      await nav.getByRole('button', { name: 'Usage', exact: true }).click()
      await page.getByRole('button', { name: 'Edit prices' }).click()
      const input = page.locator('#usage-pricing').getByLabel('Input', { exact: true })
      assert.equal(await input.evaluate(element => document.activeElement === element), true)
      await page.locator('#usage-pricing').getByRole('button', { name: 'Cancel', exact: true }).click()
      const editPrices = page.getByRole('button', { name: 'Edit prices' })
      await page.waitForFunction(() => document.activeElement?.textContent === 'Edit prices')
      await editPrices.click()
      await input.fill('1.25')
      await page.getByRole('group', { name: 'Kind of work' }).getByRole('button', { name: 'System' }).click()
      await page.getByRole('heading', { name: 'No usage' }).waitFor()
      assert.equal(await input.inputValue(), '1.25')
      await page.getByRole('button', { name: 'Clear filters' }).click()
      await page.locator('#usage-overview').waitFor()
      await page.getByRole('button', { name: /^All accounts/ }).click()
      await page.getByRole('button', { name: 'Keep editing' }).click()
      assert.equal(await input.inputValue(), '1.25')
      await nav.getByRole('button', { name: 'Help', exact: true }).click()
      await page.getByRole('button', { name: 'Discard', exact: true }).click()
      await page.locator('#help-start').waitFor()
      assert.deepEqual(state.errors, [])
    })
    await check('Usage keeps chart and call labels, distinguishes unpriced calls and shares sorting across widths', async () => {
      let failUsers = false
      await page.route(url => url.pathname === '/api/admin/usage/users', route => {
        if (failUsers) return route.fulfill({ status: 503, json: { error: 'Range could not be loaded' } })
        const row = { calls: 1, failedCalls: 0, cancelledCalls: 0, systemCalls: 0, cachedInputTokens: 0, cacheWriteInputTokens: 0,
          inputTokens: 0, outputTokens: 0, uncountedCalls: 0, costUsd: 0, unpricedCalls: 0, lastCallAt: null }
        return route.fulfill({ json: { users: [
          { ...row, userId: uuid(701), displayName: 'Zoe', inputTokens: 120, lastCallAt: stamp(1) },
          { ...row, userId: uuid(702), displayName: 'Bea', uncountedCalls: 1, unpricedCalls: 1, lastCallAt: stamp(2) },
          { ...row, userId: uuid(703), displayName: 'Al', lastCallAt: stamp(3) },
        ] } })
      })
      await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: 'Usage', exact: true }).click()
      await page.locator('#usage-tokens summary').click()
      await page.setViewportSize({ width: 390, height: 844 })
      for (const selector of ['#usage-tokens', '#usage-providers', '#usage-purposes', '#usage-recent']) {
        const table = page.locator(selector + ' table').first()
        await table.waitFor()
        const labels = await table.evaluate(element => ({
          columns: [...element.querySelectorAll('thead th')].slice(1).map(th => th.firstChild.textContent),
          visible: [...element.querySelectorAll('tbody tr:first-child td')].map(td => getComputedStyle(td, '::before').content.replaceAll('"', '')),
          fits: element.parentElement.scrollWidth <= element.parentElement.clientWidth,
        }))
        assert.ok(labels.visible.length > 0 && labels.fits, selector)
        assert.deepEqual(labels.visible, labels.columns, selector)
      }
      await page.locator('#usage-cost').getByText(/No calls in this range have a price/).waitFor()
      assert.equal(await page.locator('#usage-recent td[data-label="Est. cost"]').innerText(), 'Unpriced')
      await page.getByRole('button', { name: 'Usage', exact: true }).click()
      await page.getByRole('button', { name: /^All accounts/ }).click()
      const sort = page.getByRole('combobox', { name: 'Sort by', exact: true })
      await sort.waitFor()
      const rows = page.locator('section[aria-labelledby="usage-users-title"] tbody tr')
      const order = () => rows.locator('th button').allTextContents()
      assert.deepEqual(await order(), ['Zoe', 'Al', 'Bea'])
      await sort.selectOption('name')
      assert.deepEqual(await order(), ['Al', 'Bea', 'Zoe'])
      assert.equal(await rows.nth(0).locator('td[data-label="Total tokens"]').innerText(), '0')
      assert.equal(await rows.nth(1).locator('td[data-label="Total tokens"]').innerText(), '—')
      assert.equal(await rows.nth(0).locator('td[data-label="Est. cost"]').innerText(), '$0.00')
      assert.equal(await rows.nth(1).locator('td[data-label="Est. cost"]').innerText(), 'Unpriced')
      await page.getByRole('combobox', { name: 'Order', exact: true }).selectOption('desc')
      assert.deepEqual(await order(), ['Zoe', 'Bea', 'Al'])
      await page.setViewportSize({ width: 1440, height: 900 })
      const header = page.getByRole('columnheader', { name: 'Account', exact: true })
      assert.equal(await header.getAttribute('aria-sort'), 'descending')
      await header.getByRole('button').click()
      assert.deepEqual(await order(), ['Al', 'Bea', 'Zoe'])
      await page.setViewportSize({ width: 320, height: 680 })
      assert.equal(await sort.inputValue(), 'name')
      assert.equal(await page.getByRole('combobox', { name: 'Order', exact: true }).inputValue(), 'asc')
      assert.equal(await page.locator('.usage-mobile-sort').evaluate(el => el.scrollWidth <= el.clientWidth), true)
      failUsers = true
      await page.getByRole('button', { name: 'Custom', exact: true }).click()
      const dates = page.locator('.usage-custom-range')
      await dates.waitFor()
      assert.equal(await dates.evaluate(form => form.scrollWidth <= form.clientWidth
        && [...form.querySelectorAll('input,button')].every(field => field.getBoundingClientRect().right <= innerWidth)), true)
      await page.getByText(/Showing the last loaded range/).waitFor()
      await page.getByRole('alert').filter({ hasText: 'Range could not be loaded' }).waitFor()
      assert.deepEqual(await order(), ['Al', 'Bea', 'Zoe'])
      await dates.getByLabel('From').fill('')
      await dates.getByRole('button', { name: 'Apply' }).click()
      await page.getByRole('alert').filter({ hasText: 'Choose a start and an end date.' }).waitFor()
      assert.equal(await page.locator('.usage-content').getAttribute('aria-busy'), 'false')
      assert.equal(await page.getByRole('button', { name: 'Retry', exact: true }).count(), 0)
      failUsers = false
      await page.locator('.usage-range-options button').first().click()
      await page.getByText(/Showing the last loaded range/).waitFor({ state: 'detached' })
      assert.deepEqual(await order(), ['Al', 'Bea', 'Zoe'])
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, requested, state } = await open({ viewport: { width: 390, height: 844 }, touch: true })
    const path = /^\/api\/agents$/
    state.abort.add(path)
    await page.goto(origin + `/?agent=${agentB}&conversation=${beta}`)
    await check('retrying the agent directory preserves the notification destination and other view state', async () => {
      const retry = page.getByRole('button', { name: 'Retry loading agents', exact: true })
      await retry.waitFor()
      assert.equal(await page.getByText('No chats yet.').count(), 0)
      const reads = requested(path).length
      const plugins = requested(/\/api\/provider-plugins$/).length
      state.abort.delete(path)
      await retry.click()
      await page.waitForFunction(() => document.querySelector('#messages-title')?.textContent.includes('Beta conversation'))
      assert.equal(new URL(page.url()).search, '')
      assert.equal(requested(path).length, reads + 1)
      assert.equal(requested(/\/api\/provider-plugins$/).length, plugins)
      assert.equal(await retry.count(), 0)
      assert.deepEqual(state.errors, [])
    })
    await check('Memory status opens directly on a phone for the chat agent and never replaces an open Wiki editor', async () => {
      const openStatus = async () => {
        await page.getByRole('button', { name: 'Go to', exact: true }).click()
        const palette = page.getByRole('dialog', { name: 'Go to' })
        await palette.getByRole('combobox').fill('Memory status')
        return palette.getByRole('option', { name: 'Memory status Beta agent' })
      }
      await (await openStatus()).click()
      await page.locator('.workspace-content[aria-label="Memory status"]').waitFor()
      assert.equal(await page.locator('#wiki-agent').inputValue(), agentB)
      assert.equal(await (await openStatus()).count(), 0)
      await page.keyboard.press('Escape')
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    // Health read unavailable at startup (a database restart) is read again while the page is visible.
    const { context, page, state, requested } = await open({ clock: true })
    state.databaseDown = true
    await page.goto(origin)
    await check('an unavailable startup health reading recovers without a reload', async () => {
      const summary = page.locator('.system-status > summary')
      await summary.filter({ hasText: 'System issue' }).waitFor()
      const reads = requested(/\/api\/health\/ready$/).length
      state.databaseDown = false
      await page.clock.runFor(10_500)
      await summary.filter({ hasText: 'System ready' }).waitFor()
      assert.equal(requested(/\/api\/health\/ready$/).length, reads + 1)
      // Once ready, the next read waits the longer interval.
      await page.clock.runFor(30_000)
      assert.equal(requested(/\/api\/health\/ready$/).length, reads + 1)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, requested, state, gate } = await open()
    state.catalogOffline = true
    await page.goto(origin)
    await check('an unavailable provider is named and Reload models retries only its catalog read', async () => {
      const retry = page.getByRole('button', { name: 'Reload models' })
      await retry.waitFor()
      await page.locator('.system-status summary').filter({ hasText: 'Default unavailable' }).waitFor()
      const before = requested(/provider-a\/models/).length
      const release = gate(/provider-a\/models/)
      state.catalogOffline = false
      await retry.click()
      await eventually(() => requested(/provider-a\/models/).length > before)
      await retry.waitFor({ state: 'detached' })
      release()
      await page.waitForFunction(() => !document.querySelector('#conversation-model').disabled)
      assert.equal(requested(/provider-a\/models/).length, before + 1)
      assert.equal(requested(/provider-selection/).filter(request => request.method !== 'GET').length, 0)
      assert.equal(await page.locator('#conversation-model').inputValue(), 'fixture-model')
    })
    await check('a delayed conversation result does not replace the chosen agent in Go to', async () => {
      const release = gate(/conversations\/search$/)
      await page.keyboard.press('Control+k')
      const palette = page.getByRole('dialog', { name: 'Go to' })
      const input = palette.getByRole('combobox')
      await input.fill('beta')
      await input.press('ArrowDown')
      await eventually(() => requested(/conversations\/search/).length > 0)
      release()
      await palette.getByRole('option', { name: 'Beta conversation Beta agent' }).waitFor()
      assert.match(await palette.locator('[aria-selected="true"]').textContent(), /^Beta agent/)
      await input.fill('')
      await input.press('End')
      await input.fill('sessions')
      const option = palette.getByRole('option', { name: 'Sessions Account' })
      await option.waitFor()
      assert.equal(await option.evaluate(element => element.closest('[role=listbox]').scrollTop), 0)
      await option.click()
      await page.locator('#account-content-title').filter({ hasText: 'Sessions' }).waitFor()
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, requested, state } = await open({ viewport: { width: 360, height: 740 }, touch: true })
    await page.goto(origin)
    await check('the phone Context dialog explains actions and closing an armed clear sends nothing', async () => {
      await page.waitForFunction(() => document.querySelectorAll('[data-transcript-key]').length >= 6)
      const opener = page.getByRole('button', { name: 'Context', exact: true })
      const view = page.getByRole('dialog', { name: 'Conversation context' })
      await opener.click()
      await view.locator('summary').filter({ hasText: 'File limits' }).click()
      await view.getByText(/Up to 6 files/).waitFor()
      await view.getByText(/next message starts with no prior conversation context/).waitFor()
      await view.getByRole('button', { name: 'Clear context' }).click()
      await view.getByRole('button', { name: 'Confirm clear' }).waitFor()
      await view.getByRole('button', { name: 'Close dialog' }).click()
      await view.waitFor({ state: 'detached' })
      assert.ok(await opener.evaluate(button => button === document.activeElement))
      await opener.click()
      assert.equal(await view.getByRole('button', { name: 'Confirm clear' }).count(), 0)
      await view.getByRole('button', { name: 'Compact', exact: true }).waitFor()
      await page.keyboard.press('Escape')
      assert.equal(requested(/context-reset/).length, 0)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state } = await open({ viewport: { width: 390, height: 844 } })
    await page.goto(origin + '/#/settings/runtime')
    await check('a phone search opens the chosen settings section even from its list pane', async () => {
      await page.locator('[data-view="settings"] .workspace-pane-switch > button').click()
      await page.getByRole('searchbox', { name: 'Find settings and providers' }).waitFor()
      await page.getByRole('button', { name: 'Go to', exact: true }).click()
      const input = page.getByRole('dialog', { name: 'Go to' }).getByRole('combobox')
      // The health endpoint can still be reachable with no eligible providers in this account's catalog.
      await input.fill('add cron')
      await page.getByRole('dialog', { name: 'Go to' }).getByRole('status').filter({ hasText: 'Nothing matches' }).waitFor()
      assert.equal(await page.getByRole('option', { name: /^Add cron job/ }).count(), 0)
      await input.fill('connections')
      await input.press('Enter')
      await page.getByRole('heading', { name: 'Default providers', exact: true }).waitFor()
      assert.equal(await page.locator('[data-view="settings"]').getAttribute('data-pane'), 'content')
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page } = await open({ viewport: { width: 820, height: 610 }, touch: true })
    await page.goto(origin)
    await check('a narrow tablet keeps history above Send and opens the model controls together', async () => {
      await page.locator('#message').waitFor()
      const toggle = page.getByRole('button', { name: /^Conversation settings/ })
      await toggle.click()
      const panel = page.getByRole('dialog', { name: 'Conversation settings' })
      await panel.locator('#conversation-model').waitFor()
      await panel.getByRole('button', { name: 'Done' }).click()
      await panel.waitFor({ state: 'hidden' })
      const [history, send] = await Promise.all([page.locator('.messages').boundingBox(), page.locator('.message-submit').boundingBox()])
      assert.ok(history.height > 0 && history.y + history.height <= send.y && send.y + send.height <= 610)
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state } = await open({ viewport: { width: 390, height: 844 }, touch: true })
    await page.goto(origin + '/#/help')
    const frame = page.locator('[data-view="help"]')
    const list = frame.getByRole('button', { name: 'Help topics', exact: true })
    const expectTopic = async id => {
      await page.waitForFunction(target => {
        const article = document.querySelector('.help-content')?.getBoundingClientRect()
        const heading = document.querySelector('#' + target + ' h3')
        const rect = heading?.getBoundingClientRect()
        return location.hash === '#' + target && article && rect && rect.height > 0 &&
          rect.top >= article.top && rect.bottom <= article.bottom && document.activeElement === heading
      }, id)
      assert.equal(await frame.getAttribute('data-pane'), 'content')
    }
    await check('Help topics open directly, work with Back and reload, and reveal their headings from the phone list', async () => {
      await list.click()
      const search = page.getByRole('searchbox', { name: 'Filter help topics' })
      await search.fill('ssh devices')
      await search.press('Enter')
      await expectTopic('help-devices')
      await list.click()
      await search.fill('')
      const devicesLink = page.locator('a[href="#help-devices"]')
      assert.equal(await devicesLink.getAttribute('aria-current'), 'true')
      await page.locator('a[href="#llama-launch"]').click()
      await expectTopic('llama-launch')
      await page.goBack()
      await expectTopic('help-devices')
      await page.reload()
      await expectTopic('help-devices')
      await list.click()
      await page.locator('.palette-button').click()
      const go = page.getByRole('dialog', { name: 'Go to' })
      await go.getByRole('combobox').fill('keyboard')
      await go.getByRole('option', { name: /Keyboard shortcuts/ }).click()
      await expectTopic('help-keyboard')
      await page.locator('.palette-button').click()
      await go.getByRole('combobox').fill('help shadow')
      await go.getByRole('group', { name: 'Help' }).getByRole('option', { name: /Skill Library.*Write, attach and manage skills/ }).click()
      await expectTopic('help-skills')
      await page.locator('.palette-button').click()
      await go.getByRole('combobox').fill('cloak voice')
      await go.getByRole('group', { name: 'Help' }).getByRole('option', { name: /^Channels/ }).click()
      await expectTopic('help-channels')
      await page.locator('.nav-menu-toggle').click()
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await page.locator('[data-view="chat"]').waitFor()
      await page.goBack()
      await expectTopic('help-channels')
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  // First use: with no provider chosen for new conversations, Chat and the system status say so and lead an
  // Administrator to Settings → Connections; once one exists the hint is gone and a conversation can be started.
  sections.add(async () => {
    const { context, page, state } = await open()
    state.noChatProvider = true
    state.conversations = []
    await page.goto(origin)
    const content = page.locator('.workspace-content')
    const railStart = startButton(page)
    await check('a new installation says that a provider comes first, where to add it, and stops saying so once one exists', async () => {
      await content.getByRole('heading', { name: 'Add a provider first', exact: true }).waitFor()
      assert.match(await content.innerText(), /Settings → Connections/)
      // Nothing offers a conversation that would be refused, and the status names the step instead of an outage.
      assert.equal(await railStart.count(), 0)
      await page.keyboard.press('Control+k')
      const go = page.getByRole('dialog', { name: 'Go to' })
      await go.getByRole('combobox').waitFor()
      assert.equal(await go.getByRole('option', { name: /New conversation|Add cron job/ }).count(), 0)
      await page.keyboard.press('Escape')
      await go.waitFor({ state: 'detached' })
      const status = page.locator('.system-status')
      assert.match(await status.locator('summary').innerText(), /No provider/)
      assert.doesNotMatch(await status.locator('summary').innerText(), /unavailable/)
      await status.locator('summary').click()
      await status.getByRole('button', { name: 'Add a provider', exact: true }).waitFor()
      await page.keyboard.press('Escape')
      await content.getByRole('button', { name: 'Add a provider', exact: true }).click()
      await page.getByRole('heading', { name: 'Default providers', exact: true }).waitFor()
      // The provider now exists (added here, or by someone else): returning to Chat reads again and the hint is gone.
      state.noChatProvider = false
      await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
      await railStart.waitFor()
      assert.equal(await page.getByRole('heading', { name: 'Add a provider first', exact: true }).count(), 0)
      assert.doesNotMatch(await status.locator('summary').innerText(), /No provider/)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  // What another tab, device, command or channel changes reaches this page through its two streams, without a
  // reload: the list (conversations-changed), the wake marker and pending steering (live state), the server's clock.
  sections.add(async () => {
    const { context, page, state } = await open()
    await page.goto(origin)
    await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
    const notifications = '/api/notifications/events/v2'
    // Each change is [conversationId, change, agentId?]; several are sent in one task, as a burst arrives.
    const changed = (...changes) => page.evaluate(([match, events]) => { for (const data of events) window.__emit(match, 'conversations-changed', data) },
      [notifications, changes.map(([conversationId, change, agentId = agentA]) => ({ agentId, conversationId, change }))])
    const listReads = () => state.requests.filter((request) => request.path === '/api/conversations').map((request) => request.search)
    const railTitles = () => page.locator('.workspace-rail .conversation-row strong').allTextContents()
    await check('a conversation renamed, created, used or deleted elsewhere changes the rail and keeps the selection and the draft', async () => {
      await page.locator('#message').fill('An unsent draft')
      const rows = await page.locator('[data-transcript-key]').count()
      const reads = listReads().length
      const phone = uuid(14), away = uuid(16)
      messages[away] = []; runs[away] = []
      const betaRow = conversation(beta, agentB, 'Beta conversation')
      state.conversations = [betaRow, { ...conversation(alpha, agentA, 'Renamed elsewhere'), selectedModel: 'other-model' },
        conversation(empty, agentA, 'Empty conversation'),
        { ...conversation(phone, agentA, 'Made on the phone'), lastActivityAt: stamp(50), createdAt: stamp(50) }]
      await changed([beta, 'changed', agentB], [alpha, 'changed'], [phone, 'created'])
      await chatRow(page, 'Made on the phone').waitFor()
      await chatRow(page, 'Renamed elsewhere').waitFor()
      assert.equal(await chatRow(page, 'Alpha conversation').count(), 0)
      // The changes arrived together: one read, of just these conversations. The selection, its transcript and the draft
      // are as they were.
      assert.deepEqual(listReads().slice(reads), [`?ids=${[beta, alpha, phone].join(',')}`])
      assert.equal(await page.locator('[data-transcript-key]').count(), rows)
      assert.equal(await page.locator('#message').inputValue(), 'An unsent draft')
      // The title editor follows the rename: nothing here is an unsaved edit.
      const titleEditor = page.locator('.conversation-controls', { hasText: 'Manage selected' })
      assert.equal(await titleEditor.locator('input').inputValue(), 'Renamed elsewhere')
      assert.equal(await titleEditor.getByText('Reset title').count(), 0)
      assert.deepEqual(await railTitles(), ['Made on the phone', 'Renamed elsewhere', 'Empty conversation', 'Beta conversation'])

      // A turn started elsewhere (another tab, a channel, the queue): its row moves to the top at once, with no read,
      // and the selection, transcript and draft stay.
      const now = new Date(Date.now() + 60_000).toISOString()
      await page.evaluate(([match, events]) => { for (const data of events) window.__emit(match, 'conversations-changed', data) },
        [notifications, [{ conversationId: beta, change: 'activity', at: new Date(Date.now() + 30_000).toISOString() }, { conversationId: empty, change: 'activity', at: now }]])
      await page.waitForFunction(() => document.querySelector('.workspace-rail .conversation-row strong')?.textContent === 'Empty conversation')
      assert.deepEqual(await railTitles(), ['Empty conversation', 'Beta conversation', 'Made on the phone', 'Renamed elsewhere'])
      assert.equal(listReads().length, reads + 1)
      assert.equal(await page.locator('[data-transcript-key]').count(), rows)
      assert.equal(await page.locator('#message').inputValue(), 'An unsent draft')

      // Deleted elsewhere: a conversation that is not shown just leaves the list (no read) ...
      await changed([empty, 'deleted'])
      await chatRow(page, 'Empty conversation').waitFor({ state: 'detached' })
      assert.equal(listReads().length, reads + 1)
      assert.equal(await page.locator('#message').inputValue(), 'An unsent draft')
      assert.equal(await page.locator('[data-transcript-key]').count(), rows)
      // ... missed changes are caught up by reading the list again; the one it lacks is asked for by its ID before it goes ...
      state.conversations = [betaRow, conversation(alpha, agentA, 'Renamed elsewhere'), { ...conversation(away, agentA, 'Made while away'), lastActivityAt: stamp(45) }]
      await page.evaluate((match) => window.__emit(match, 'conversations-changed', { change: 'resync' }), notifications)
      await chatRow(page, 'Made while away').waitFor()
      await chatRow(page, 'Made on the phone').waitFor({ state: 'detached' })
      assert.deepEqual(listReads().slice(reads + 1), ['?limit=100', `?ids=${phone}`])
      assert.equal(await page.locator('[data-transcript-key]').count(), rows)
      // ... an edit of the title is kept when the title changes elsewhere ...
      await titleEditor.locator('summary').click()
      await titleEditor.locator('input').fill('Being renamed here')
      state.conversations = state.conversations.map((row) => row.id === alpha ? { ...row, title: 'Renamed again elsewhere' } : row)
      await changed([alpha, 'changed'])
      await chatRow(page, 'Renamed again elsewhere').waitFor()
      assert.equal(await titleEditor.locator('input').inputValue(), 'Being renamed here')
      await titleEditor.getByRole('button', { name: 'Reset title' }).click()
      assert.equal(await titleEditor.locator('input').inputValue(), 'Renamed again elsewhere')
      // ... and the shown one moves the chat to its neighbour, as its own Delete does.
      await changed([alpha, 'deleted'])
      await page.getByRole('heading', { name: conversationTitle('Made while away') }).waitFor()
      await page.getByText('No messages yet').first().waitFor()
      assert.equal(await chatRow(page, 'Renamed again elsewhere').count(), 0)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  // The list is read in pages: a chat outside them is not a deleted one, and changes cost one small read by ID.
  sections.add(async () => {
    const older = (n) => uuid(1000 + n)
    // 120 chats, "Chat 001" the newest; the open one and the one with a draft are on later pages.
    const chats = Array.from({ length: 120 }, (_, index) => ({ ...conversation(older(index + 1), index % 2 ? agentB : agentA, `Chat ${String(index + 1).padStart(3, '0')}`),
      lastActivityAt: stamp(100_000 - index * 60), createdAt: stamp(100_000 - index * 60) }))
    for (const chat of chats) { messages[chat.id] = []; runs[chat.id] = [] }
    const title = (n) => `Chat ${String(n).padStart(3, '0')}`
    const { context, page, state } = await open({ storage: [[WORKSPACE_NAVIGATION_KEY, JSON.stringify({ view: 'chat', agentId: agentA, conversationId: older(105),
      settingsSection: 'connections', settingsRegistry: 'providers' })]] })
    state.conversations = chats
    const notifications = '/api/notifications/events/v2'
    const emit = (...events) => page.evaluate(([match, list]) => { for (const data of list) window.__emit(match, 'conversations-changed', data) }, [notifications, events])
    const listReads = () => state.requests.filter((request) => request.path === '/api/conversations').map((request) => request.search)
    const settledReads = async (count) => {
      for (const until = Date.now() + 10_000; listReads().length < count && Date.now() < until;) await page.waitForTimeout(50)
      await page.waitForTimeout(1_500) // longer than the pause between two background reads
      return listReads()
    }
    const rows = () => page.locator('.workspace-rail .conversation-row strong').allTextContents()
    await check('a conversation outside the first page opens by its ID and stays with its draft; Show older adds pages', async () => {
      await page.goto(origin)
      await page.getByRole('heading', { name: conversationTitle(title(105)) }).waitFor()
      await chatRow(page, title(1)).waitFor()
      assert.deepEqual((await settledReads(2)).sort(), ['?limit=50', `?ids=${older(105)}`].sort())
      // The first page, and the open chat after it although the chats between them are not loaded.
      assert.deepEqual(await rows(), [...Array.from({ length: 50 }, (_, index) => title(index + 1)), title(105)])
      await page.locator('#message').fill('Kept on an unlisted chat')
      await openChat(page, title(2))
      await page.getByRole('heading', { name: conversationTitle(title(2)) }).waitFor()
      assert.equal(await chatRow(page, title(105)).count(), 0)
      const unsent = page.getByRole('navigation', { name: 'Unsent work in other conversations' }).getByRole('button', { name: /^Chat 105 · Draft/ })
      await unsent.waitFor()
      // Missed changes: the pages are read again and lack the drafted chat; the read by ID says that it exists.
      await emit({ change: 'resync' })
      assert.deepEqual((await settledReads(4)).slice(2), ['?limit=100', `?ids=${older(105)}`])
      assert.equal(await unsent.count(), 1)
      await page.getByRole('button', { name: 'Show older', exact: true }).click()
      await chatRow(page, title(120)).waitFor()
      assert.equal((await rows()).length, 120)
      assert.equal(await page.getByRole('button', { name: 'Show older', exact: true }).count(), 0)
      await unsent.click()
      await page.getByRole('heading', { name: conversationTitle(title(105)) }).waitFor()
      assert.equal(await page.locator('#message').inputValue(), 'Kept on an unlisted chat')
      assert.equal(await chatRow(page, title(105)).getAttribute('aria-current'), 'true')
    })
    await check('a turn elsewhere lifts a chat that is not loaded, and a burst of other activity is one read', async () => {
      await page.reload()
      await chatRow(page, title(1)).waitFor()
      await settledReads(0)
      const before = listReads().length
      const at = (seconds) => new Date(Date.now() + seconds * 1_000).toISOString()
      // A subagent's and a scheduled job's conversations are active all the time: read once, never again.
      const child = { ...conversation(uuid(1201), agentA, 'A subagent'), parentConversationId: older(1) }
      const job = { ...conversation(uuid(1202), agentA, 'A scheduled job'), cronJobId: uuid(1203) }
      state.conversations = chats.map((chat) => chat.id === older(90) ? { ...chat, lastActivityAt: at(5) } : chat).concat(child, job)
      const burst = [child.id, job.id, older(90)].flatMap((conversationId) => Array.from({ length: 30 }, (_, index) => ({ change: 'activity', conversationId, at: at(index / 10) })))
      await emit(...burst)
      await page.waitForFunction((first) => document.querySelector('.workspace-rail .conversation-row strong')?.textContent === first, title(90))
      const reads = (await settledReads(before + 1)).slice(before)
      assert.equal(reads.length, 1, reads.join(' '))
      assert.deepEqual(new URLSearchParams(reads[0]).get('ids').split(',').sort(), [child.id, job.id, older(90)].sort())
      await emit(...burst, ...burst)
      assert.equal((await settledReads(before + 1)).length, before + 1)
      for (const name of ['A subagent', 'A scheduled job']) assert.equal(await chatRow(page, name).count(), 0)
    })
    await check('only a deletion removes a chat with its draft', async () => {
      await page.getByRole('heading', { name: conversationTitle(title(105)) }).waitFor()
      assert.equal(await page.locator('#message').inputValue(), 'Kept on an unlisted chat')
      await openChat(page, title(3))
      const unsent = page.getByRole('navigation', { name: 'Unsent work in other conversations' })
      await unsent.getByRole('button', { name: /^Chat 105 · Draft/ }).waitFor()
      await emit({ change: 'deleted', agentId: agentA, conversationId: older(105) })
      await unsent.waitFor({ state: 'detached' })
      await page.getByRole('heading', { name: conversationTitle(title(3)) }).waitFor()
    })
    await check('no unexpected requests or page errors (pages of chats)', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // A change announced while the list is read, or made before the change stream first opens, is not lost.
  sections.add(async () => {
    const { context, page, state } = await open()
    const notifications = '/api/notifications/events/v2'
    const row = (name) => chatRow(page, name)
    await check('a conversation deleted while the list is being read does not stay in it', async () => {
      const gate = Promise.withResolvers()
      state.listGate = gate.promise
      const listed = page.waitForRequest((request) => new URL(request.url()).pathname === '/api/conversations')
      await page.goto(origin)
      await listed
      await page.waitForFunction((match) => { try { window.__emit(match, 'fixture-probe', {}); return true } catch { return false } }, notifications)
      state.conversations = [conversation(alpha, agentA, 'Alpha conversation'), conversation(beta, agentB, 'Beta conversation')]
      await page.evaluate(([match, data]) => window.__emit(match, 'conversations-changed', data),
        [notifications, { agentId: agentA, conversationId: empty, change: 'deleted' }])
      gate.resolve()
      state.listGate = null
      await row('Alpha conversation').first().waitFor()
      await row('Empty conversation').waitFor({ state: 'detached' })
      assert.equal(await row('Empty conversation').count(), 0)
    })
    await check('a change made before the change stream first opened is read once it opens', async () => {
      await page.addInitScript((match) => {
        const fetch = window.fetch
        let refused = false
        const opens = new Promise((resolve) => { window.__openChangeStream = resolve })
        window.fetch = (input, init) => {
          if (!String(input).includes(match)) return fetch(input, init)
          if (refused) return opens.then(() => fetch(input, init))
          refused = true
          return Promise.reject(new TypeError('Fixture stream refused'))
        }
      }, notifications)
      await page.reload()
      await row('Alpha conversation').first().waitFor()
      state.conversations = [...state.conversations, conversation(uuid(14), agentA, 'Made on the phone')]
      await page.evaluate(() => window.__openChangeStream())
      await row('Made on the phone').waitFor()
    })
    await check('a notification is announced when it arrives, and dismissing it does not announce an older one again', async () => {
      const spoken = () => page.evaluate(() => document.querySelector('[aria-live="polite"][aria-atomic="true"].visually-hidden').textContent)
      const notify = (id, conversationTitle) => page.evaluate(([match, data]) => window.__emit(match, 'notification', data), [notifications, { id,
        kind: 'needs_input', conversationId: beta, agentId: agentB, runId: null, questionExecutionId: uuid(15), conversationTitle, agentName: 'Beta agent', createdAt: stamp(3) }])
      const toasts = page.getByRole('complementary', { name: 'Notifications' })
      await notify(50, 'The older one')
      await toasts.getByText('The older one').waitFor()
      assert.match(await spoken(), /The older one/)
      await notify(51, 'The newer one')
      await toasts.getByText('The newer one').waitFor()
      assert.match(await spoken(), /The newer one/)
      await toasts.getByRole('button', { name: 'Dismiss notification for The newer one' }).click()
      await toasts.getByText('The newer one').waitFor({ state: 'detached' })
      assert.equal(await toasts.getByText('The older one').count(), 1)
      assert.equal(await spoken(), '')
    })
    await check('no unexpected requests or page errors (list changes)', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state } = await open()
    await page.goto(origin)
    await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
    await check('the live state marks Harness\'s own turn, shows messages that wait for the agent until they are delivered or taken back, and the timer runs on the server\'s clock', async () => {
      const wake = { ...run(uuid(310), alpha, 'succeeded', 20), wake: true }, typed = run(uuid(311), alpha, 'succeeded', 30)
      const active = run(uuid(312), alpha, 'running', 40)
      const opening = (n, runId, s, content) => ({ id: uuid(n), conversationId: alpha, runId, runSequence: 0, role: 'user', content, createdAt: stamp(s) })
      const notice = '[Harness timer elapsed]\nWake reason: check the build'
      const settled = snapshot(alpha, { runs: [...runs[alpha], wake, typed],
        messages: [...messages[alpha], opening(320, wake.id, 20, notice), opening(321, typed.id, 30, notice)] })
      const state1 = snapshot(alpha, {
        runs: [...settled.runs, active],
        messages: [...settled.messages, opening(322, active.id, 40, 'Keep working')],
        pendingSteering: { runId: active.id, count: 2, requests: [
          { id: uuid(330), requestId: 'steer-a', preview: 'Also check the tests', shortened: false, acceptedAt: stamp(41) },
          { id: uuid(331), requestId: 'steer-b', preview: 'And update the docs', shortened: false, acceptedAt: stamp(42),
            skills: [{ id: uuid(332), title: 'Writing docs', origin: 'user' }] }] },
      })
      await page.evaluate(({ alpha, data }) => window.__emit(alpha, 'conversation-state', data), { alpha, data: settled })
      // The same words: Harness's turn is a notice without Edit, the person's is their message with Edit.
      const harness = page.locator(`[data-transcript-key="message:${uuid(320)}"] article`), person = page.locator(`[data-transcript-key="message:${uuid(321)}"] article`)
      await harness.waitFor()
      assert.equal(await harness.getAttribute('data-origin'), 'harness')
      assert.match(await harness.locator('.message-label strong').textContent(), /Harness · Timer elapsed/)
      assert.equal(await harness.locator('.message-edit, .message-branch').count(), 0)
      assert.equal(await person.getAttribute('data-origin'), null)
      assert.match(await person.locator('.message-label strong').textContent(), /^user$/i)
      assert.equal(await person.locator('.message-edit').count(), 1)
      await page.locator('#message').fill('Unsent draft')
      await person.locator('.message-edit').click()
      assert.equal(await page.evaluate(() => document.activeElement?.id), 'message')
      await page.locator('#message').fill('Unsent edit')
      await person.locator('.message-edit').click()
      assert.equal(await page.locator('#message').inputValue(), 'Unsent edit')
      await page.getByRole('button', { name: 'Cancel edit', exact: true }).click()
      const abandon = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      await abandon.getByRole('button', { name: 'Keep editing' }).waitFor()
      await page.keyboard.press('Escape')
      assert.equal(await page.locator('#message').inputValue(), 'Unsent edit')
      await page.getByRole('button', { name: 'Cancel edit', exact: true }).click()
      await abandon.getByRole('button', { name: 'Discard', exact: true }).click()
      assert.equal(await page.locator('#message').inputValue(), 'Unsent draft')
      const held = Promise.withResolvers()
      const edits = []
      await page.route(/\/edit-turn$/, (route, request) => {
        edits.push(request.postDataJSON())
        return held.promise.then(() => route.fulfill({ status: 200, contentType: 'application/json', body: '{' }))
      })
      await person.locator('.message-edit').click()
      const box = page.locator('#message')
      await box.fill('Apply once')
      try {
        await page.getByRole('button', { name: 'Rewind & send' }).click()
        await eventually(() => edits.length === 1)
        assert.equal(await box.isEditable(), false)
        assert.equal(await page.getByRole('button', { name: 'Cancel edit' }).isDisabled(), true)
        await box.press('Enter')
      } finally { held.resolve() }
      await page.getByText(/The edited message was accepted/).first().waitFor()
      assert.equal(await box.inputValue(), 'Unsent draft')
      assert.equal(edits.length, 1)
      await box.fill('')
      // Steering accepted in another tab (or before a reload) is shown from the state, below everything else.
      await page.evaluate(({ alpha, data }) => window.__emit(alpha, 'conversation-state', data), { alpha, data: state1 })
      const waiting = page.locator('article[data-waiting]')
      await waiting.filter({ hasText: 'And update the docs' }).waitFor()
      assert.equal(await waiting.count(), 2)
      assert.match(await waiting.first().innerText(), /Also check the tests\s+Waiting\. The agent gets this after its current step/)
      assert.equal(await waiting.last().locator('.message-skills').innerText(), 'Skill: Writing docs')
      // The page's clock is weeks ahead of the fixture's timestamps: against the server's clock the turn has run 65 s.
      const timer = page.locator('.turn-timer')
      assert.doesNotMatch(await timer.textContent(), /^0:01:/)
      await page.evaluate(({ alpha, now }) => window.__emit(alpha, 'server-time', { now }), { alpha, now: stamp(105) })
      await page.waitForFunction(() => /^0:01:0[5-9]$/.test(document.querySelector('.turn-timer')?.textContent ?? ''))
      // Taken back: it waits in the queue again. Too late for the other one: it says so and the message stays.
      const takenBack = []
      await page.route(/\/steering\/[^/]+\/take-back$/, (route, request) => {
        const id = new URL(request.url()).pathname.split('/').at(-2)
        takenBack.push(id)
        return id === uuid(330)
          ? route.fulfill({ json: { id, queueVersion: 'b'.repeat(64), requestId: 'steer-a', runId: active.id, content: 'Also check the tests', attachments: [], createdAt: stamp(41) } })
          : route.fulfill({ status: 409, json: { code: 'steering_delivered', error: 'The agent already has this message.' } })
      })
      await waiting.first().getByRole('button', { name: 'Take back' }).click()
      await page.locator('.queued-turn-list li').filter({ hasText: 'Also check the tests' }).waitFor()
      assert.equal(await waiting.count(), 1)
      await waiting.getByRole('button', { name: 'Take back' }).click()
      await page.getByText('The agent already has this message.').first().waitFor()
      assert.deepEqual(takenBack, [uuid(330), uuid(331)])
      // Delivered: the next state has it as a message of its own at the place where the agent got it, without Edit.
      const delivered = { ...opening(331, active.id, 45, 'And update the docs'), runSequence: 2, delivered: { origin: 'user_steering', offset: 20 },
        skills: [{ id: uuid(332), title: 'Writing docs', origin: 'user' }] }
      await page.evaluate(({ alpha, data }) => window.__emit(alpha, 'conversation-state', data), { alpha,
        data: { ...state1, pendingSteering: undefined, messages: [...state1.messages, delivered,
          { ...opening(323, active.id, 44, 'Working on it.'), runSequence: 1, role: 'assistant' },
          { ...opening(324, active.id, 46, 'The docs are next.'), runSequence: 3, role: 'assistant' }] } })
      const steered = page.locator(`[data-transcript-key="message:${uuid(331)}"]`)
      await steered.waitFor()
      assert.equal(await waiting.count(), 0)
      const order = await page.locator('[data-transcript-key^="message:"]').evaluateAll((rows) => rows.slice(-4).map((row) => row.dataset.transcriptKey.slice(-4)))
      assert.deepEqual(order, [322, 323, 331, 324].map((n) => uuid(n).slice(-4)))
      assert.equal(await steered.locator('article').getAttribute('data-role'), 'user')
      assert.equal(await steered.locator('.message-edit').count(), 0)
      assert.equal(await steered.locator('.message-skills').innerText(), 'Skill: Writing docs')
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  sections.add(async () => {
    const { context, page, state } = await open({ clock: true })
    await page.goto(origin)
    await page.waitForFunction((n) => document.querySelectorAll('[data-transcript-key]').length >= n, 6)
    await check('an invalid snapshot reconnects with bounded backoff and a visible notice', async () => {
      const sourcesFor = () => page.evaluate((alpha) => window.__sources.filter((source) => source.url.includes(alpha)).length, alpha)
      const initial = await sourcesFor()
      await page.evaluate((alpha) => window.__emit(alpha, 'conversation-state', '{"conversationId":"other"}'), alpha)
      await page.getByRole('alert').filter({ hasText: 'reconnecting (attempt 1 of 3)' }).waitFor()
      await page.clock.runFor(2_100)
      await page.waitForFunction(({ alpha, initial }) => window.__sources.filter((source) => source.url.includes(alpha)).length > initial, { alpha, initial })
      await page.evaluate(({ alpha, data }) => window.__emit(alpha, 'conversation-state', data), { alpha, data: snapshot(alpha) })
      await page.waitForFunction(() => ![...document.querySelectorAll('[role="alert"]')].some((element) => element.textContent.includes('Live updates')))
      for (let attempt = 1; attempt <= 4; attempt++) {
        await page.evaluate((alpha) => window.__emit(alpha, 'conversation-state', 'not json'), alpha)
        if (attempt <= 3) {
          await page.getByRole('alert').filter({ hasText: `reconnecting (attempt ${attempt} of 3)` }).waitFor()
          await page.clock.runFor(2_000 * 2 ** (attempt - 1) + 100)
          await page.waitForFunction(({ alpha, count }) => window.__sources.filter((source) => source.url.includes(alpha)).length >= count, { alpha, count: initial + 1 + attempt })
        }
      }
      await page.getByRole('alert').filter({ hasText: 'Live updates returned invalid responses and were stopped' }).waitFor()
      assert.equal(await sourcesFor(), initial + 4)
      assert.equal(await page.getByRole('button', { name: 'Reload conversation' }).count(), 1)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })
  // An open question (ask_user), asked in the loaded history or (`earlier`) before it, where only its receipt has it.
  for (const earlier of [false, true]) sections.add(async () => {
    const { context, page, state, gate } = await open({ channels: channelFixture(),
      providers: [authenticationProvider('provider-a', 'Fixture provider', 'codex')] })
    const choices = [{ id: '1', label: 'Route A', description: null }, { id: '2', label: 'Route B', description: null }]
    const asked = [{ id: uuid(702).replaceAll('-', ''), prompt: 'Choose a route', allowCustomResponse: true, allowMultiple: false, choices }]
    const question = toolRow(702, 8, { status: 'succeeded', providerToolName: 'ask_user', command: null, stdout: '', exitCode: null, questions: asked })
    const lines = [...messages[alpha]], turns = [...runs[alpha]], bodies = []
    let waiting = true
    await page.route(url => url.pathname === '/api/notifications/state/v2', route => route.fulfill({
      json: attentionPage(new URL(route.request().url()), waiting ? [{ conversationId: alpha, agentId: agentA, runId: question.runId,
        executionId: question.id, conversationTitle: 'Alpha conversation', agentName: 'Alpha agent', createdAt: stamp(8), reminderDueAt: stamp(28) }] : []),
    }))
    await page.route(url => url.pathname === `/api/conversations/${alpha}/pending-question`, route => route.fulfill({ json: { questions: waiting ? [question] : [] } }))
    if (!earlier) {
      lines.push({ ...messages[alpha].at(-1), id: uuid(107), runId: question.runId,
        runSequence: question.runSequence + 1, createdAt: stamp(9), content: asked[0].prompt })
      await page.route(url => url.pathname === `/api/conversations/${alpha}/tool-executions`, route => route.fulfill({ json: [listedTool(question)] }))
    }
    await page.route(url => url.pathname === `/api/conversations/${alpha}/messages`, route => route.fulfill({ json: lines }))
    await page.route(url => url.pathname === `/api/conversations/${alpha}/runs`, route => route.fulfill({ json: turns }))
    // The server's turns: an ordinary message leaves the question open, its answer closes it.
    await page.route(url => /\/(turns|queue)$/.test(url.pathname), async route => {
      const path = new URL(route.request().url()).pathname, body = route.request().postDataJSON()
      bodies.push([path.split('/').at(-1), body])
      if (body.answerToQuestionId) waiting = false
      if (path.endsWith('/queue')) return route.fulfill({ status: 202, json: { disposition: 'answered' } })
      const next = run(uuid(980 + bodies.length), alpha, 'running', 40 + bodies.length)
      const line = { id: uuid(985 + bodies.length), conversationId: alpha, runId: next.id, runSequence: 0, role: 'user', content: body.content, createdAt: stamp(40 + bodies.length) }
      turns.push(next); lines.push(line)
      return route.fulfill({ status: 202, json: { message: line, run: next } })
    })
    await page.goto(origin)
    const card = page.getByRole('region', { name: 'Question from Alpha agent' })
    const typed = card.getByRole('textbox', { name: 'My own answer' })
    await check(`a held model selection blocks the ${earlier ? 'earlier' : 'loaded'} question without losing its draft`, async () => {
      const submit = card.getByRole('button', { name: 'Send answer' })
      const dismiss = card.getByRole('button', { name: 'Dismiss', exact: true })
      await typed.fill('Keep these directions')
      const record = page.getByRole('article', { name: 'Question from Alpha agent' })
      assert.equal(await record.count(), earlier ? 0 : 1)
      if (!earlier) await record.getByText('Waiting for your answer below').waitFor()
      const release = gate(/\/provider-selection$/)
      try {
        await chooseModel(page, 'secondary-model')
        await card.getByText('Waiting for conversation settings…').waitFor()
        for (const control of [typed, card.getByRole('radio', { name: 'Route A' }), submit, dismiss])
          assert.equal(await control.isDisabled(), true)
        await card.locator('form').evaluate(form => form.requestSubmit())
      } finally { release() }
      await card.getByText('Waiting for your answer').waitFor()
      assert.equal(await typed.inputValue(), 'Keep these directions')
      for (const control of [typed, submit, dismiss]) assert.equal(await control.isEnabled(), true)
      assert.deepEqual(bodies, [])
    })
    await check('Clear context says that it closes the open question', async () => {
      await page.getByRole('button', { name: 'Clear context', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'The agent’s open questions close unanswered.' }).waitFor()
      await page.getByRole('button', { name: 'Cancel', exact: true }).click()
      assert.deepEqual(bodies, [])
    })
    await check(`an ordinary message leaves the ${earlier ? 'earlier' : 'loaded'} question open with what was entered`, async () => {
      await page.locator('#message').fill('First tell me how far each one is')
      await page.getByRole('button', { name: 'Send', exact: true }).click()
      await page.locator('.messages').getByText('First tell me how far each one is').waitFor()
      assert.deepEqual(bodies.map(([path, body]) => [path, body.content, 'answerToQuestionId' in body]), [['turns', 'First tell me how far each one is', false]])
      await page.evaluate((alpha) => window.__emit('/notifications', 'attention-invalidated', { protocol: 'attention-pages-v1' }), alpha)
      await page.getByRole('button', { name: 'Queue', exact: true }).waitFor()
      assert.equal(await typed.inputValue(), 'Keep these directions')
      assert.equal(await card.getByRole('button', { name: 'Send answer' }).isEnabled(), true)
      if (process.env.HARNESS_TEST_SCREENSHOT_DIR && !earlier) {
        await page.screenshot({ path: path.join(process.env.HARNESS_TEST_SCREENSHOT_DIR, 'question-desktop.png') })
        await page.setViewportSize({ width: 390, height: 844 })
        await page.screenshot({ path: path.join(process.env.HARNESS_TEST_SCREENSHOT_DIR, 'question-phone.png') })
        await page.setViewportSize({ width: 1400, height: 1000 })
      }
    })
    await check(`the ${earlier ? 'earlier' : 'loaded'} question survives another conversation and a reload`, async () => {
      await openChat(page, 'Empty conversation')
      await card.waitFor({ state: 'detached' })
      await openChat(page, 'Alpha conversation')
      await card.waitFor()
      assert.equal(await typed.inputValue(), 'Keep these directions')
      await page.reload()
      await card.waitFor()
      assert.equal(await typed.inputValue(), 'Keep these directions')
    })
    await check(`an answer to the ${earlier ? 'earlier' : 'loaded'} question goes to the agent while it works, and closes the question`, async () => {
      await page.getByRole('button', { name: 'Queue', exact: true }).waitFor()
      await card.getByText(/^The agent is working/).waitFor()
      await card.getByRole('button', { name: 'Send answer' }).click()
      await card.waitFor({ state: 'detached' })
      assert.deepEqual(bodies.slice(1).map(([path, body]) => [path, body.content, body.answerToQuestionId]),
        [['queue', 'Q: Choose a route\nA: Keep these directions', question.id]])
      assert.equal(await page.evaluate(() => Object.values(sessionStorage).some((value) => value.includes('Keep these directions'))), false)
      assert.deepEqual(state.errors, [])
    })
    await context.close()
  })

  // Harness Companion's window (web/src/companionWindow.ts) is this app with a user agent of its own.
  for (const companion of [true, false]) sections.add(async () => {
    const { context, page, state } = await open(companion ? { userAgent: 'Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/605.1.15 (KHTML, like Gecko) HarnessCompanion/1.0.0+0a1b2c3d4e5f Safari/605.1.15' } : {})
    const shows = (search, hash) => page.waitForFunction(([s, h]) => location.search === s && location.hash === h, [search, hash])
    const conversationInAddress = (id) => companion ? `?conversation=${id}` : ''
    const heading = (name) => page.getByRole('heading', { name: conversationTitle(name) })
    await page.goto(origin + '/?conversation=' + beta)
    await check(companion ? 'the companion window keeps the open conversation in its address and goes to the one it is asked for'
      : 'a browser keeps no conversation in its address and leaves the companion\'s request unanswered', async () => {
      await heading('Beta conversation').waitFor()
      await shows(conversationInAddress(beta), '#/chat')
      const answered = await page.evaluate((id) => !dispatchEvent(new CustomEvent('harness-open-conversation', { cancelable: true, detail: id })), alpha)
      assert.equal(answered, companion)
      if (!companion) await openChat(page, 'Alpha conversation')
      await heading('Alpha conversation').waitFor()
      await shows(conversationInAddress(alpha), '#/chat')
      await page.getByRole('button', { name: 'Help', exact: true }).first().click()
      await shows('', '#/help')
      await page.goBack()
      await shows(conversationInAddress(alpha), '#/chat')
      await page.reload()
      await heading('Alpha conversation').waitFor()
      await shows(conversationInAddress(alpha), '#/chat')
    })
    await check(`desktop notifications are ${companion ? 'the companion\'s in its window' : 'set for this browser elsewhere'}`, async () => {
      await page.getByRole('banner').getByRole('button', { name: 'Account', exact: true }).click()
      const reads = () => state.requests.filter(({ path: read }) => read === '/api/push/configuration').length, before = reads()
      await page.locator('[data-view="account"]').getByRole('button', { name: /^Notifications/ }).click()
      const card = page.getByRole('region', { name: 'Desktop notifications' })
      await card.getByText('Harness Companion shows notifications on this computer').waitFor({ state: companion ? 'visible' : 'detached' })
      assert.equal(await card.getByRole('group', { name: 'Notify me when' }).count(), companion ? 0 : 1)
      assert.equal(reads() - before, companion ? 0 : 1)
    })
    await context.close()
  })
  }
  await sections.settle()
} catch (error) {
  failures.push({ name: 'harness', error: error.stack ?? String(error) })
} finally {
  await sections.settle().catch(() => {})
  const cleanup = await Promise.allSettled([browser?.close(),
    server ? new Promise((resolve, reject) => server.httpServer.close((error) => error ? reject(error) : resolve())) : undefined,
    fs.rm(output, { recursive: true, force: true })])
  for (const result of cleanup) if (result.status === 'rejected') failures.push({ name: 'cleanup', error: String(result.reason) })
}
const sources = Object.fromEntries(await Promise.all(['web/src/App.tsx', 'web/src/ChatWorkspace.tsx', 'web/src/ConversationRail.tsx', 'web/src/AgentsWorkspace.tsx', 'web/src/styles.css', 'web/vite.config.ts',
  'web/src/AppPrimitives.tsx', 'web/src/ToolCallDetails.tsx', 'web/src/toolCallDetails.ts',
  'web/src/SettingsPanel.tsx', 'web/src/SettingsWorkspace.tsx', 'web/src/ChannelsView.tsx', 'web/src/ChannelBindingsPanel.tsx', 'web/src/viewArchitecture.ts', 'web/src/providerAuth.ts', 'web/src/appApi.ts',
  'web/src/channelDiscovery.ts', 'web/src/ChannelDirectoryPicker.tsx', 'web/src/ChannelMemberSearch.tsx', 'web/src/BindingAccessPanel.tsx', 'web/src/channelBindingAccess.ts',
  'web/src/settingsActions.ts',
  'scripts/test-app-shell.mjs'].map(async (source) => [source, createHash('sha256').update(await fs.readFile(root + '/' + source)).digest('hex')])))
console.log(JSON.stringify({ checks, failures, node: process.version, chromium: browser?.version(), sources,
  scope: 'Production build (unminified for component names) with the repository vite.config.ts and isolated fixtures.' }, null, 2))
if (failures.length) process.exitCode = 1
