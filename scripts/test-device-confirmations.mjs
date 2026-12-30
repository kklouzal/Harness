// Device protections in the web UI, in isolated Chromium: confirmation cards in a running conversation's
// transcript (docs/design/device-protections.md, "Surfaces"), the attention they ask for (badge, tab title,
// rail, toast) and Devices → device → Approved folders with its revision, in the
// real App (vite dev server, StrictMode) against a stateful localhost-only fixture of the API. Never contacts a
// live service; every external or unexpected request fails the run. Says nothing about the server's classifier.
// Run: npm --prefix web run test:device-confirmations. HARNESS_DEVICE_SCREENSHOTS=<dir> also saves key states.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { attentionPage } from './attention-test-fixture.mjs'
import { companionFixtureBody } from './companion-test-fixture.mjs'
import { conversationList } from './conversation-list-fixture.mjs'
import { WORKSPACE_NAVIGATION_KEY as WORKSPACE_NAVIGATION_NAME } from '../web/src/workspaceNavigation.ts'
import { fixtureRoutes, authState, fixtureStorageKey, fixtureUserId, installFetchEventStreams, installSessionRoutes } from './session-test-fixture.mjs'
import { sectionPool } from './smoke-pool-fixture.mjs'

const WORKSPACE_NAVIGATION_KEY = fixtureStorageKey(WORKSPACE_NAVIGATION_NAME)
const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const screenshots = process.env.HARNESS_DEVICE_SCREENSHOTS || null
if (screenshots) await fs.mkdir(screenshots, { recursive: true })

const uuid = (n) => `10000000-0000-4000-8000-${String(n).padStart(12, '0')}`
const stamp = (minutes) => new Date(Date.UTC(2026, 10, 7, 9, minutes)).toISOString()
const agentA = uuid(1), chat = uuid(11), runBusy = uuid(41), toolRunning = uuid(301), linuxDevice = uuid(501), windowsDevice = uuid(502)
const deleteCard = uuid(601), severeCard = uuid(602), protectedCard = uuid(603), goneCard = uuid(604), expiredCard = uuid(605),
  onceCard = uuid(606), conversationCard = uuid(607), denyCard = uuid(608)
// The sections run concurrently (scripts/smoke-pool-fixture.mjs), each with its own context and fixture state.
const checks = [], failures = [], sections = sectionPool()
let server, browser

/** Expires far enough ahead of the real clock for the countdown; the fixture's own timestamps are fixed. */
const later = () => new Date(Date.now() + 9 * 60_000).toISOString()
const choices = ['/home/me/projects', '/home/me/projects/site', '/home/me/projects/site/build']
const finding = (overrides = {}) => ({ kind: 'delete_outside_folders', reason: 'It deletes a file outside the approved folders.',
  targets: ['/home/me/projects/site/build/old.log'], folderChoices: choices, ...overrides })
// The snapshot's view of a card (DeviceConfirmationService.View): what it offers is the server's decision.
const confirmation = (id, overrides = {}) => ({ id, runId: runBusy, toolExecutionId: toolRunning, toolName: 'exec', deviceId: linuxDevice, node: 'dev-01',
  summary: 'rm /home/me/projects/site/build/old.log', findings: [finding()], onceOnly: false, decisions: ['once', 'conversation', 'folder', 'decline'],
  folderChoices: choices, createdAt: stamp(3), expiresAt: later(), subagent: null, ...overrides })
const onceOnly = (findings) => ({ findings, onceOnly: true, decisions: ['once', 'decline'], folderChoices: [] })
const severe = (id, overrides = {}) => confirmation(id, { toolExecutionId: uuid(399), summary: 'sudo mkfs.ext4 /dev/sdb1',
  ...onceOnly([finding({ kind: 'catastrophic', reason: 'It formats a disk.', targets: ['/dev/sdb1'], folderChoices: [] }),
    finding({ kind: 'catastrophic', reason: 'It runs as another user (sudo).', targets: ['sudo mkfs.ext4 /dev/sdb1'], folderChoices: [] })]), ...overrides })

const conversation = { id: chat, ownerUserId: fixtureUserId, agentId: agentA, title: 'Clean the build', providerId: 'provider-a',
  providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, projectId: null, parentConversationId: null }
const run = { id: runBusy, ownerUserId: fixtureUserId, conversationId: chat, status: 'running', createdAt: stamp(3), startedAt: stamp(3),
  completedAt: null, error: null, promptTokens: null, completionTokens: null, totalTokens: null, cachedPromptTokens: null,
  cacheWritePromptTokens: null, providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model', providerReasoningEffort: null }
const toolExecution = { id: toolRunning, ownerUserId: fixtureUserId, agentId: agentA, conversationId: chat, runId: runBusy, sequence: 1, runSequence: 1,
  providerCallId: 'call-rm', providerTurnId: null, providerToolName: 'exec', command: 'rm /home/me/projects/site/build/old.log', status: 'running',
  stdout: '', stderr: '', error: null, exitCode: null, requestedAt: stamp(3), startedAt: stamp(3), completedAt: null, question: null }
const snapshot = (confirmations) => ({ conversationId: chat, agentId: agentA,
  messages: [{ id: uuid(800), conversationId: chat, runId: null, runSequence: null, role: 'user', content: 'Clean the old build logs.', createdAt: stamp(2) }],
  runs: [run], reasoningMessages: [], toolExecutions: [toolExecution], execJobs: [], interactiveSessions: [], compactions: [], taskLedger: null,
  maintenanceFailures: [], ...(confirmations.length > 0 ? { deviceConfirmations: confirmations } : {}) })

const device = (id, name, platform, overrides = {}) => ({ id, state: 'active', name, nodeLabel: name, platform, osVersion: null, architecture: 'x86_64',
  version: '0.1.0+abc', offeredVersion: '0.1.0+abc', online: true, lastSeenAt: stamp(1), registeredAt: stamp(0), revokedAt: null, agentStopped: false,
  desktop: null, capabilities: ['exec'], certificate: { serial: 'aa', notAfter: '2027-02-01T00:00:00Z', generation: 1 },
  trust: { generation: 1, successorRootInstalled: null, successorCredentialInUse: null, error: null }, serverCertificate: { serial: 'bb', notAfter: '2029-01-01T00:00:00Z' },
  companionUrlAcknowledged: null, companionUrlError: null, update: { state: 'idle', version: null, error: null }, ...overrides })
const support = { available: true, code: null, reason: null, https: true, httpsUrl: 'https://harness.example.internal/', companionUrl: 'https://companion.example.internal',
  payloadProblem: null, version: '0.1.0+abc', unsigned: true, targets: [], roots: [] }
const folder = (path, createdBy = 'default') => ({ path, createdBy, createdAt: stamp(0) })

function fixture() {
  return {
    requests: [], errors: [], bodies: [],
    confirmations: [],
    /** The attention page's conversations with device confirmations waiting. */
    approvals: [],
    /** The attention page's failed memory requests. */
    memoryRequests: [],
    /** Answers to these ids are refused with 409 (the card stopped waiting elsewhere). */
    stale: new Set(),
    answerRefusals: new Map(),
    answerReceipts: new Map(),
    confirmedStatuses: new Map(),
    folders: {
      // A small limit, so the editor's refusal at the limit is reachable.
      [linuxDevice]: { os: 'linux', home: '/home/me', defaults: ['/home/me/Harness', '/tmp', '/var/tmp'], maxFolders: 4, revision: 1,
        folders: [folder('/home/me/Harness'), folder('/tmp'), folder('/var/tmp')] },
      [windowsDevice]: { os: 'windows', home: 'C:\\Users\\me', maxFolders: 64, revision: 1, defaults: ['C:\\Users\\me\\Harness', 'C:\\Users\\me\\AppData\\Local\\Temp'],
        folders: [folder('C:\\Users\\me\\Harness'), folder('C:\\Users\\me\\AppData\\Local\\Temp')] },
    },
  }
}

function pageSetup() {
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
    if (!source) return false
    source.dispatchEvent(new MessageEvent(type, { data: JSON.stringify(data) }))
    return true
  }
}

const statusOf = { once: 'approved_once', conversation: 'approved_conversation', folder: 'approved_folder', decline: 'declined' }

async function route(state, request) {
  const url = new URL(request.url()), p = url.pathname, method = request.method()
  const json = (value, status = 200) => ({ status, json: value })
  const body = () => { const value = request.postDataJSON(); state.bodies.push({ method, path: p, body: value }); return value }
  if (p === '/api/health/live') return json({ status: 'live' })
  if (p === '/api/health/ready') return json({ status: 'ready', database: 'ready' })
  if (p === '/api/me') return json({ id: fixtureUserId, displayName: 'Fixture user' })
  // A running call asks once whether it can go on in the background; one on a device cannot.
  if (method === 'GET' && /\/tool-executions\/[^/]+\/background$/.test(p)) return json({ available: false })
  if (p === '/api/provider/status') return json({ provider: 'Fixture', model: 'fixture-model', status: 'reachable', contextMaximum: 262144,
    contextCapabilityStatus: 'available', compatibilityStatus: 'compatible', reservedCompletionTokens: 4096, exactPromptCountingStatus: 'not_probed' })
  if (p === '/api/settings') return json({ reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600,
    interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000,
    compactionEnableThinking: false, taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50,
    compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 })
  if (p === '/api/agents') return json([{ id: agentA, ownerUserId: fixtureUserId, name: 'Coder', systemPrompt: '' }])
  if (p === '/api/provider-plugins') return json([{ type: 'fixture', displayName: 'Fixture', capabilities: 0, capabilityNames: ['chat'],
    supportedPurposes: ['chat'], configurationFields: [] }])
  const provider = { id: 'provider-a', name: 'Fixture provider', type: 'fixture', baseUrl: null, model: 'fixture-model', requestTimeoutSeconds: 60,
    enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: {}, isDefaultChat: true, isDefaultCompaction: false,
    isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false, isDefaultTextToSpeech: false,
    isDefaultImageGeneration: false, isDefaultSkillLearning: false, credential: { configured: false, kind: 'none', username: null } }
  if (p === '/api/providers') return json([{ scope: 'instance', ...provider }])
  if (p === '/api/admin/providers') return json({ providers: [provider], unavailableDefaultRoles: [] })
  if (/^\/api\/providers\/[^/]+\/models$/.test(p)) return json({ providerId: p.split('/')[3], providerType: 'fixture', availability: 'available',
    error: null, models: [{ id: 'fixture-model', name: null, displayName: 'Fixture model', description: null, contextMaximum: 262144,
      supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault: true }] })
  if (p === '/api/notifications/state/v2') return json(attentionPage(url, [], state.approvals, state.memoryRequests))
  // Memory Wiki is opened only to check where a failed memory request leads; its contents are outside this fixture.
  if (p.startsWith(`/api/agents/${agentA}/memory-`)) return json({ error: 'Outside the fixture' }, 503)
  if (p === '/api/push/configuration') return json({ available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true })
  if (p === '/api/storage') return json({ error: 'Outside this fixture.' }, 503)
  if (p === '/api/conversations') return json(conversationList(url, [conversation]))
  if (p === '/api/commands') return json({ commands: [], diagnostics: [] })
  if (p === '/api/projects') return json([])

  // Devices.
  if (p === '/api/devices' && method === 'GET') return json({ devices: [device(linuxDevice, 'dev-01', 'linux'), device(windowsDevice, 'laptop', 'windows')], pending: [] })
  if (p === '/api/devices/support') return json(support)
  if (p === '/api/devices/ssh') return json({ available: true, unavailableReason: null, keys: [], hosts: [] })
  const folders = /^\/api\/devices\/([^/]+)\/approved-folders$/.exec(p)
  if (folders) {
    const current = state.folders[folders[1]]
    if (!current) return json({ error: 'No such device.' }, 404)
    if (method === 'PUT') {
      // The server's PUT (DeviceProtectionEndpoints): a stale revision is refused whole; a refused folder names its index.
      const request = body()
      if (request.expectedRevision !== current.revision)
        return json({ error: 'The approved folders changed since they were read (a confirmation may have added one). Reload them and try again.',
          code: 'revision_conflict' }, 409)
      const refusedAt = request.folders.findIndex((item) => item.startsWith('/etc'))
      if (refusedAt >= 0) return json({ error: 'This folder cannot be approved: it is the home folder or one above it, a system folder or inside one, or a protected location.',
        field: `folders[${refusedAt}]` }, 400)
      current.folders = request.folders.map((path) => current.folders.find((item) => item.path === path) ?? folder(path, 'user'))
      current.revision++
    }
    return json({ deviceId: folders[1], ...current })
  }

  const conversationMatch = /^\/api\/conversations\/([^/]+)\/(.+)$/.exec(p)
  if (conversationMatch) {
    const [, , tail] = conversationMatch
    const answer = /^device-confirmations\/([^/]+)$/.exec(tail)
    if (answer && method === 'GET' && state.confirmedStatuses.has(answer[1]))
      return json({ id: answer[1], status: state.confirmedStatuses.get(answer[1]) })
    if (answer && method === 'POST') {
      const request = body()
      const pending = state.confirmations.find((item) => item.id === answer[1])
      if (!pending) return json({ error: 'No such confirmation.' }, 404)
      if (state.answerRefusals.has(pending.id)) return state.answerRefusals.get(pending.id)
      if (state.answerReceipts.has(pending.id)) return state.answerReceipts.get(pending.id)
      if (state.stale.has(pending.id)) return json({ error: 'This confirmation is no longer waiting: it was answered in Cloak.' }, 409)
      state.confirmations = state.confirmations.filter((item) => item !== pending)
      return json({ id: pending.id, status: statusOf[request.decision] })
    }
    if (tail === 'history-window') return json({ fromRunId: null })
    if (tail === 'messages') return json(snapshot([]).messages)
    if (['runs', 'tool-executions', 'compactions', 'exec-jobs', 'attachments', 'reasoning-messages'].includes(tail)) return json([])
    if (tail === 'subagents') return json({ items: [] })
    if (tail === 'pending-wake') return json({ wake: null })
    if (tail === 'mcp') return json({ readOnly: false, servers: [], totals: { enabledTools: 0, tokenEstimate: 0 } })
    if (tail === 'execution-scopes') return json({ selectionRequired: false, scopes: [] })
    if (tail === 'context-estimate') return json({ contextMaximum: 262144, promptTokens: 100, currentPromptTokens: 100, candidateMessageTokens: 0, availableTokens: 262044 })
  }
  return null
}

async function check(name, action) {
  try { await action(); checks.push(name) } catch (error) { failures.push({ name, error: (error.stack ?? String(error)).split('\n').slice(0, 6).join(' | ') }) }
}

const chatNavigation = { view: 'chat', agentId: agentA, conversationId: chat, settingsSection: 'connections', settingsRegistry: 'providers' }
const devicesNavigation = { ...chatNavigation, view: 'devices' }

async function open({ viewport = { width: 1440, height: 900 }, navigation = chatNavigation, forcedColors = 'none' } = {}) {
  const state = fixture()
  const context = await browser.newContext({ viewport, locale: 'en-US', colorScheme: 'dark', forcedColors, reducedMotion: 'reduce' })
  const page = await context.newPage()
  page.setDefaultTimeout(10_000)
  page.on('pageerror', (error) => state.errors.push('page error: ' + error.message))
  page.on('console', (message) => {
    if (message.type() === 'error' && !/Failed to load resource/.test(message.text())) state.errors.push('console: ' + message.text())
  })
  await page.addInitScript(installFetchEventStreams)
  await page.addInitScript(pageSetup)
  await page.addInitScript(([key, value]) => sessionStorage.setItem(key, value), [WORKSPACE_NAVIGATION_KEY, JSON.stringify(navigation)])
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  await page.route(fixtureRoutes(origin), async (handle) => {
    const request = handle.request(), url = new URL(request.url())
    if (url.origin !== origin) { state.errors.push('external request: ' + url.origin); return handle.abort() }
    state.requests.push({ method: request.method(), path: url.pathname })
    if (url.pathname.endsWith('/events')) return handle.abort()
    const response = await route(state, request)
    if (response) return handle.fulfill(response).catch(() => {})
    const companion = companionFixtureBody(url.pathname, request.method())
    if (companion) return handle.fulfill({ json: companion }).catch(() => {})
    state.errors.push(`unexpected API request: ${request.method()} ${url.pathname}${url.search}`)
    return handle.fulfill({ status: 404, json: { error: 'Outside the fixture' } }).catch(() => {})
  })
  await installSessionRoutes(page, { auth: () => authState() })
  // The first load compiles the whole app; on a busy machine that alone can take longer than any check may.
  await page.goto(origin + '/#/' + navigation.view, { timeout: 60_000 })
  const shot = async (name) => { if (screenshots) await page.screenshot({ path: `${screenshots}/${name}.png`, fullPage: false }) }
  const overflow = () => page.evaluate(() => {
    const wide = [...document.querySelectorAll('body *')].filter((element) => {
      const box = element.getBoundingClientRect()
      return box.width > 0 && box.right > innerWidth + 1 && getComputedStyle(element).position !== 'fixed' && !element.closest('.primary-navigation')
    }).map((element) => `${element.tagName.toLowerCase()}.${[...element.classList].join('.')}`)
    return { scroll: document.scrollingElement.scrollWidth - innerWidth, wide: wide.slice(0, 5) }
  })
  return { context, page, state, shot, overflow }
}

/** The running conversation, with a publisher of its snapshot (the fixture's pending cards). */
async function openChat(options) {
  const opened = await open(options)
  const { page, state } = opened
  await page.locator('#messages-title', { hasText: 'Clean the build' }).waitFor()
  const events = `/conversations/${chat}/events`
  await page.waitForFunction((value) => window.__sources.some((source) => source.readyState !== 2 && source.url.includes(value)), events)
  const publish = () => page.evaluate(([match, data]) => window.__emit(match, 'conversation-state', data), [events, snapshot(state.confirmations)])
  const card = (title) => page.locator('.device-confirmation-card').filter({ has: page.getByRole('heading', { name: title }) })
  const answers = () => state.bodies.filter((item) => item.path.includes('/device-confirmations/')).map((item) => [item.path.split('/').at(-1), item.body])
  return { ...opened, publish, card, answers }
}

try {
  server = await createServer({ root: root + '/web', configFile: root + '/web/vite.config.ts', server: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  await server.listen()
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })

  // 1. Cards in the transcript: what, why, where, the scopes each allows, and each decision's body.
  sections.add(async () => {
    const { context, page, state, shot, publish, card, answers } = await openChat()
    state.confirmations = [confirmation(deleteCard), severe(severeCard)]
    await publish()
    const deletion = card('Delete outside approved folders on dev-01')
    const formatting = card('Could break the system on dev-01')
    await check('a delete card sits right after its running tool call and shows the reason, command and target', async () => {
      await deletion.waitFor()
      assert.equal(await deletion.evaluate((element) => element.previousElementSibling?.classList.contains('tool-group')), true, 'beside its tool call')
      await deletion.getByText('It deletes a file outside the approved folders.').waitFor()
      assert.equal(await deletion.locator('.device-confirmation-summary').textContent(), 'rm /home/me/projects/site/build/old.log')
      assert.deepEqual(await deletion.locator('.device-confirmation-targets li').allTextContents(), ['/home/me/projects/site/build/old.log'])
      assert.match(await deletion.locator('.device-confirmation-header').innerText(), /Declines by itself in (8|9):\d\d$/)
      assert.equal(await deletion.locator('.device-confirmation-header [role="status"]').textContent(), 'Waiting for you')
      assert.deepEqual(await deletion.locator('.device-confirmation-actions button').allTextContents(),
        ['Approve once', 'Approve for this conversation', 'Add folder ▾', 'Deny'])
      // The conversation scope names the folder it grants.
      const grant = deletion.getByRole('button', { name: 'Approve for this conversation' })
      const described = await grant.getAttribute('aria-describedby')
      assert.equal(await deletion.locator(`[id="${described}"]`).textContent(),
        'For this conversation, deletes inside /home/me/projects/site/build run without asking.')
      await shot('desktop-delete-card')
    })
    await check('a catastrophic card without a shown tool call ends the live tail, is marked severe and offers only Approve once and Deny', async () => {
      await formatting.waitFor()
      assert.equal(await page.locator('.messages .device-confirmation-card').last().getAttribute('class'), 'device-confirmation-card severe')
      assert.deepEqual(await formatting.locator('.device-confirmation-reason li').allTextContents(), ['It formats a disk.', 'It runs as another user (sudo).'])
      await formatting.getByText('This can make the device unusable. Approve only if you meant it.').waitFor()
      assert.deepEqual(await formatting.locator('.device-confirmation-actions button').allTextContents(), ['Approve once', 'Deny'])
      await shot('desktop-severe-card')
    })
    await check('Add folder opens a depth picker, shallowest to deepest with the deepest chosen; Escape closes it back to its button', async () => {
      const toggle = deletion.getByRole('button', { name: 'Add folder', exact: true })
      assert.equal(await toggle.getAttribute('aria-expanded'), 'false')
      await toggle.click()
      const picker = deletion.getByRole('group', { name: 'Approve deletes inside this folder on dev-01 from now on' })
      await picker.waitFor()
      assert.equal(await toggle.getAttribute('aria-expanded'), 'true')
      assert.deepEqual(await picker.getByRole('radio').evaluateAll((items) => items.map((item) => [item.value, item.checked])),
        [[choices[0], false], [choices[1], false], [choices[2], true]])
      await page.waitForFunction((value) => document.activeElement?.value === value, choices[2]).catch(() => assert.fail('focus moves to the chosen folder'))
      await shot('desktop-folder-picker')
      await page.keyboard.press('Escape')
      await picker.waitFor({ state: 'detached' })
      await page.waitForFunction(() => document.activeElement?.getAttribute('aria-expanded') === 'false').catch(() => assert.fail('focus returns to Add folder'))
      // Neither press stops the running response behind the card, although Escape is also the key of Stop.
      await page.keyboard.press('Escape')
      await page.waitForTimeout(200)
      assert.equal(state.requests.some((request) => request.path.endsWith('/cancel')), false)
      assert.deepEqual(answers(), [], 'nothing is sent before a decision')
    })
    await check('the keyboard picks a shallower folder, and Add folder and approve sends that folder', async () => {
      await page.keyboard.press('Enter')
      const picker = deletion.getByRole('group', { name: /Approve deletes inside this folder/ })
      await picker.waitFor()
      await page.waitForFunction((value) => document.activeElement?.value === value, choices[2])
      await page.keyboard.press('ArrowUp')
      assert.equal(await picker.getByRole('radio', { name: choices[1], exact: true }).isChecked(), true)
      await picker.getByRole('button', { name: 'Add folder and approve' }).click()
      await deletion.locator('[role="status"]', { hasText: 'Folder added and approved' }).waitFor()
      assert.deepEqual(answers(), [[deleteCard, { decision: 'folder', folder: choices[1] }]])
      assert.equal(await deletion.getByRole('button').count(), 0, 'an answered card offers nothing more')
      assert.equal(await deletion.evaluate((element) => element === document.activeElement), true, 'focus stays on the answered card')
      await publish()
      await deletion.waitFor({ state: 'detached' })
    })
    await check('Approve once on a catastrophic card sends only its decision', async () => {
      await formatting.getByRole('button', { name: 'Approve once' }).click()
      await formatting.locator('[role="status"]', { hasText: 'Approved once' }).waitFor()
      assert.deepEqual(answers().at(-1), [severeCard, { decision: 'once' }])
    })
    await check('Approve once, Approve for this conversation and Deny each send their decision', async () => {
      state.confirmations = [confirmation(onceCard, { node: 'once-box' }), confirmation(conversationCard, { node: 'conversation-box' }),
        confirmation(denyCard, { node: 'deny-box' })]
      await publish()
      await card('Delete outside approved folders on once-box').getByRole('button', { name: 'Approve once' }).click()
      await card('Delete outside approved folders on once-box').getByText('Approved once', { exact: true }).waitFor()
      await card('Delete outside approved folders on conversation-box').getByRole('button', { name: 'Approve for this conversation' }).click()
      await card('Delete outside approved folders on conversation-box').locator('[role="status"]', { hasText: 'Approved for this conversation' }).waitFor()
      const deny = card('Delete outside approved folders on deny-box')
      await deny.getByRole('button', { name: 'Deny' }).focus()
      await page.keyboard.press('Enter')
      await deny.getByText('Denied; nothing was run').waitFor()
      assert.deepEqual(answers().slice(-3), [[onceCard, { decision: 'once' }], [conversationCard, { decision: 'conversation' }], [denyCard, { decision: 'decline' }]])
      await publish()
      await page.locator('.device-confirmation-card').first().waitFor({ state: 'detached' })
      // The settled card held focus when it left: focus goes to the message box, not to the page body.
      await page.waitForFunction(() => document.activeElement?.id === 'message', null, { timeout: 5000 })
        .catch(async () => assert.fail('focus after the settled cards left: ' + await page.evaluate(() => document.activeElement?.tagName + '#' + document.activeElement?.id)))
    })
    await check('a protected-path card offers only Approve once and Deny; a card answered elsewhere reports the server’s refusal', async () => {
      state.confirmations = [confirmation(protectedCard, { toolName: 'file_write', summary: '/home/me/.bashrc', subagent: 'Set up the shell',
        ...onceOnly([finding({ kind: 'protected_path', reason: 'It writes a shell profile, which runs code at every login.', targets: ['/home/me/.bashrc'], folderChoices: [] })]) }),
        confirmation(goneCard, { node: 'gone-box' })]
      state.stale.add(goneCard)
      await publish()
      const protectedWrite = card('Write to a protected file on dev-01')
      await protectedWrite.waitFor()
      await protectedWrite.getByText('Asked by the subagent Set up the shell').waitFor()
      assert.deepEqual(await protectedWrite.locator('.device-confirmation-actions button').allTextContents(), ['Approve once', 'Deny'])
      assert.equal(await protectedWrite.locator('.device-confirmation-targets').count(), 0, 'a target equal to the summary is not repeated')
      const gone = card('Delete outside approved folders on gone-box')
      await gone.getByRole('button', { name: 'Approve once' }).click()
      await gone.getByRole('alert').getByText('This confirmation is no longer waiting: it was answered in Cloak.').waitFor()
      assert.equal(await gone.getByRole('button', { name: 'Approve once' }).isDisabled(), false, 'the card stays answerable until the snapshot drops it')
    })
    await check('400 and folder_limit keep the narrower decline choice and never retry an approval', async () => {
      for (const [id, status, body] of [
        [uuid(609), 400, { field: 'folder', error: 'This folder cannot be approved.' }],
        [uuid(610), 409, { code: 'folder_limit', error: 'This device already has 64 approved folders.' }],
      ]) {
        state.confirmations = [confirmation(id)]
        state.answerRefusals.set(id, { status, json: body })
        await publish()
        const target = card('Delete outside approved folders on dev-01')
        await target.getByRole('button', { name: 'Add folder', exact: true }).click()
        await target.getByRole('button', { name: 'Add folder and approve' }).click()
        await target.getByRole('alert').filter({ hasText: body.error }).waitFor()
        assert.equal(await target.getByRole('button', { name: 'Check status' }).count(), 0)
        state.answerRefusals.delete(id)
        await target.getByRole('button', { name: 'Deny', exact: true }).click()
        await target.getByText('Denied; nothing was run').waitFor()
        assert.deepEqual(answers().filter(([key]) => key === id), [
          [id, { decision: 'folder', folder: choices.at(-1) }], [id, { decision: 'decline' }],
        ])
        await publish()
        await target.waitFor({ state: 'detached' })
      }
    })
    await check('a typed closed refusal retires approval until a status read reports the actual outcome', async () => {
      const id = uuid(611)
      state.confirmations = [confirmation(id, { node: 'closed-box' })]
      state.answerRefusals.set(id, { status: 409, json: { code: 'confirmation_closed', error: 'This confirmation is no longer pending.' } })
      state.confirmedStatuses.set(id, 'expired')
      await publish()
      const target = card('Delete outside approved folders on closed-box')
      await target.getByRole('button', { name: 'Approve once' }).click()
      await target.getByText('Closed', { exact: true }).waitFor()
      assert.equal(await target.locator('.device-confirmation-actions').count(), 0)
      await target.getByRole('button', { name: 'Check status' }).click()
      await target.getByText('Expired', { exact: true }).waitFor()
      assert.equal(await target.locator('.device-confirmation-actions').count(), 0)
      assert.deepEqual(state.requests.filter(item => item.path.endsWith('/device-confirmations/' + id)).map(item => item.method), ['POST', 'GET'])
    })
    await check('an unreadable or mismatched successful answer stays fenced and verifies by GET without replay', async () => {
      for (const [id, receipt] of [
        [uuid(612), { status: 200, contentType: 'application/json', body: '{' }],
        [uuid(613), { status: 200, json: { id: uuid(614), status: 'approved_once' } }],
      ]) {
        const node = 'pending-' + id
        state.confirmations = [confirmation(id, { node })]
        state.answerReceipts.set(id, receipt)
        state.confirmedStatuses.set(id, 'approved_once')
        await publish()
        const target = card('Delete outside approved folders on ' + node)
        await target.getByRole('button', { name: 'Approve once' }).click()
        await target.getByText('Answer unconfirmed', { exact: true }).waitFor()
        assert.equal(await target.locator('.device-confirmation-actions').count(), 0)
        const requests = () => state.requests.filter(item => item.path === `/api/conversations/${chat}/device-confirmations/${id}`).map(item => item.method)
        assert.deepEqual(requests(), ['POST'])
        await publish()
        await target.getByRole('button', { name: 'Check status' }).click()
        await target.getByText('Approved once', { exact: true }).waitFor()
        assert.equal(await target.locator('.device-confirmation-actions').count(), 0)
        assert.deepEqual(requests(), ['POST', 'GET'])
      }
    })
    await check('server time expires an idle neighbor without overriding a sent answer or stealing focus', async () => {
      const id = uuid(615)
      const held = Promise.withResolvers()
      state.confirmations = [confirmation(id, { node: 'sent-box' }), confirmation(uuid(616), { node: 'idle-box' })]
      state.answerReceipts.set(id, held.promise)
      await publish()
      const sent = card('Delete outside approved folders on sent-box')
      const idle = card('Delete outside approved folders on idle-box')
      const serverTime = offset => page.evaluate(([match, offset]) => window.__emit(match, 'server-time',
        { now: new Date(Date.now() + offset).toISOString() }), [`/conversations/${chat}/events`, offset])
      try {
        await sent.getByRole('button', { name: 'Approve once' }).click()
        await sent.getByText('Sending…', { exact: true }).waitFor()
        await idle.focus()
        assert.equal(await serverTime(12 * 60_000), true)
        await idle.getByText('Expired', { exact: true }).waitFor()
        assert.equal(await idle.getByRole('button').count(), 0)
        assert.equal(await sent.getByRole('button', { name: 'Approving…' }).isDisabled(), true)
        assert.doesNotMatch(await sent.innerText(), /expired|nothing was run/i)
        held.resolve({ status: 200, json: { id, status: 'approved_once' } })
        await sent.getByText('Approved once', { exact: true }).waitFor()
        assert.equal(await idle.evaluate(element => element === document.activeElement), true)
        assert.deepEqual(answers().filter(([key]) => key === id), [[id, { decision: 'once' }]])
      } finally {
        held.resolve({ status: 500, json: { error: 'Test ended before receipt.' } })
        await serverTime(0)
      }
    })
    await check('a local deadline offers no action and does not assert an execution outcome', async () => {
      state.confirmations = [confirmation(expiredCard, { expiresAt: new Date(Date.now() - 60_000).toISOString() })]
      await publish()
      const expired = card('Delete outside approved folders on dev-01')
      await expired.getByText('The time to answer has passed. An unanswered request is declined, and nothing is run.').waitFor()
      assert.doesNotMatch(await expired.innerText(), /nothing was run/i)
      assert.equal(await expired.locator('.device-confirmation-header [role="status"]').textContent(), 'Expired')
      assert.equal(await expired.getByRole('button').count(), 0)
      assert.match(await expired.getAttribute('class'), /settled/)
      state.confirmations = []
      await publish()
      await expired.waitFor({ state: 'detached' })
    })
    await check('cards: no external, unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 1b. Jump to latest appears beside the transcript while the reader is scrolled away: a card action
  // reached with the keyboard is scrolled clear of it, at a wide page and on a phone.
  for (const [label, viewport] of [['desktop 1440×900', { width: 1440, height: 900 }], ['phone 390×844', { width: 390, height: 844 }]]) sections.add(async () => {
    const { context, page, state, shot, publish, card } = await openChat({ viewport })
    await check(`${label}: Jump to latest never covers a card action that has keyboard focus`, async () => {
      state.confirmations = [confirmation(deleteCard), severe(severeCard)]
      await publish()
      await card('Could break the system on dev-01').waitFor()
      const jump = page.getByRole('button', { name: 'Jump to latest' })
      // Scrolled away from the end, as a reader going back over the transcript is.
      await page.locator('.messages').first().hover()
      await page.mouse.wheel(0, -4000)
      await jump.waitFor()
      const scroller = await page.locator('.messages').first().boundingBox()
      const jumper = await jump.boundingBox()
      assert.ok(jumper.y >= scroller.y + scroller.height, 'the jump button cannot cover a pointer target anywhere in the transcript')
      // Settled: focus scrolling is done, and at the transcript's end the pill has gone (a render after the scroll).
      const clear = () => page.waitForFunction(() => {
        const pill = document.querySelector('.jump-to-latest button')?.getBoundingClientRect(), focused = document.activeElement.getBoundingClientRect()
        return pill === undefined || !(pill.left < focused.right && focused.left < pill.right && pill.top < focused.bottom && focused.top < pill.bottom)
      }, null, { timeout: 2000 }).then(() => true, () => false)
      const actions = page.locator('.device-confirmation-card button')
      const count = await actions.count()
      assert.ok(count >= 5, 'both cards offer their actions')
      await actions.first().focus()
      const seen = []
      for (let index = 0; index < count; index++) {
        const name = await page.evaluate(() => document.activeElement.textContent)
        seen.push(name)
        if (!await clear()) { await shot(`${label.split(' ')[0]}-jump-covers`); assert.fail(`Jump to latest covers the focused “${name}”`) }
        await page.keyboard.press('Tab')
      }
      assert.ok(seen.includes('Approve for this conversation') && seen.some((name) => name.startsWith('Add folder')), `the walk reached the cards’ actions: ${seen.join(', ')}`)
    })
    await check(`${label}: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 2. Phones: the cards and the picker fit.
  for (const width of [390, 320]) sections.add(async () => {
    const { context, page, state, shot, overflow, publish, card } = await openChat({ viewport: { width, height: 800 } })
    await check(`phone ${width}: the cards, their actions and the folder picker fit without horizontal scrolling`, async () => {
      state.confirmations = [confirmation(deleteCard, { summary: `rm -rf /home/me/projects/site/build/${'deeply-nested-folder/'.repeat(8)}cache` }), severe(severeCard)]
      await publish()
      const deletion = card('Delete outside approved folders on dev-01')
      await deletion.getByRole('button', { name: 'Add folder', exact: true }).click()
      await deletion.getByRole('radio', { name: choices[2], exact: true }).waitFor()
      await card('Could break the system on dev-01').waitFor()
      await deletion.scrollIntoViewIfNeeded()
      await shot(`phone-${width}-cards`)
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
      for (const button of await deletion.getByRole('button').all()) assert.equal(await button.isVisible(), true)
    })
    await check(`phone ${width}: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 3. Forced colors: the card keeps a visible border.
  sections.add(async () => {
    const { context, state, publish, card } = await openChat({ forcedColors: 'active' })
    await check('forced colors: a card keeps its border', async () => {
      state.confirmations = [confirmation(deleteCard)]
      await publish()
      const deletion = card('Delete outside approved folders on dev-01')
      await deletion.waitFor()
      assert.notEqual(await deletion.evaluate((element) => getComputedStyle(element).borderTopStyle), 'none')
    })
    await context.close()
  })

  // 3b. Attention: a waiting confirmation is counted in the badge and the tab title, listed in the rail, and toasted.
  sections.add(async () => {
    const { context, page, state } = await openChat()
    const notifications = '/api/notifications/events/v2'
    await page.waitForFunction((value) => window.__sources.some((source) => source.readyState !== 2 && source.url.includes(value)), notifications)
    const invalidate = () => page.evaluate((match) => window.__emit(match, 'attention-invalidated', { protocol: 'attention-pages-v1' }), notifications)
    const rail = page.locator('[aria-label="Conversations with device actions waiting for approval"]')
    await check('attention: a waiting device confirmation is counted in the badge and the tab title and listed in the rail', async () => {
      assert.equal(await page.title(), 'Chat · Harness')
      state.approvals = [{ conversationId: chat, agentId: agentA, conversationTitle: 'Clean the build', agentName: 'Coder', count: 2,
        createdAt: stamp(3), expiresAt: later() }]
      await invalidate()
      await page.getByText('Needs approval (2)', { exact: true }).waitFor()
      await rail.getByRole('button', { name: /Clean the build/ }).getByText('2 approvals').waitFor()
      const badge = page.locator('#primary-navigation .nav-attention-count')
      assert.equal(await badge.textContent(), '2')
      assert.equal(await badge.getAttribute('aria-label'), '2 device actions need approval')
      await page.waitForFunction(() => document.title === '(2) Chat · Harness')
      await page.locator('.workspace-rail button', { hasText: 'Clean the build' }).filter({ hasNotText: 'approvals' }).getByText('Needs approval').waitFor()
    })
    await check('dismissing a toast keeps the pending approval and does not navigate', async () => {
      const before = page.url()
      await page.evaluate(([match, data]) => window.__emit(match, 'notification', data), [notifications, { id: 40, kind: 'needs_input', conversationId: chat,
        agentId: agentA, runId: null, questionExecutionId: toolRunning, conversationTitle: 'Clean the build', agentName: 'Coder', createdAt: stamp(3),
        deviceConfirmationId: '55555555-5555-4555-8555-555555555555' }])
      const toast = page.getByRole('complementary', { name: 'Notifications' })
      await toast.getByRole('button', { name: 'Dismiss notification for Clean the build' }).click()
      await toast.waitFor({ state: 'detached' })
      assert.equal(page.url(), before)
      assert.equal(await page.locator('#primary-navigation .nav-attention-count').textContent(), '2')
      assert.equal(await rail.getByText('2 approvals').isVisible(), true)
    })
    await check('attention: the needs_input notification of a confirmation is toasted as needing approval and opens its conversation', async () => {
      await page.evaluate(([match, data]) => window.__emit(match, 'notification', data), [notifications, { id: 41, kind: 'needs_input', conversationId: chat,
        agentId: agentA, runId: null, questionExecutionId: toolRunning, conversationTitle: 'Clean the build', agentName: 'Coder', createdAt: stamp(3),
        deviceConfirmationId: '55555555-5555-4555-8555-555555555555' }])
      const toast = page.getByRole('complementary', { name: 'Notifications' }).getByRole('button', { name: /Coder needs approval/ })
      await toast.click()
      await toast.waitFor({ state: 'detached' })
    })
    await check('attention: an answered confirmation leaves the badge, the title and the rail', async () => {
      state.approvals = []
      await invalidate()
      await rail.waitFor({ state: 'detached' })
      await page.waitForFunction(() => document.title === 'Chat · Harness')
      assert.equal(await page.locator('#primary-navigation .nav-attention-count').count(), 0)
    })
    await check('attention: no unexpected requests or page errors', () => assert.deepEqual(state.errors, []))
    await context.close()
  })

  // 3c. Attention: a failed memory request is counted, says what failed and what to do, and opens Memory status.
  sections.add(async () => {
    const { context, page, state } = await openChat()
    const notifications = '/api/notifications/events/v2'
    await page.waitForFunction((value) => window.__sources.some((source) => source.readyState !== 2 && source.url.includes(value)), notifications)
    const invalidate = () => page.evaluate((match) => window.__emit(match, 'attention-invalidated', { protocol: 'attention-pages-v1' }), notifications)
    const rail = page.locator('[aria-label="Memory requests that failed"]')
    await check('attention: a failed memory request is counted in the badge and listed with what failed and the next step', async () => {
      state.memoryRequests = [{ id: uuid(901), agentId: agentA, agentName: 'Coder', action: 'revise',
        snippet: 'The deploy window moved to Friday.', truncated: false, failedAt: stamp(3) }]
      await invalidate()
      await page.getByText('Memory requests failed (1)', { exact: true }).waitFor()
      const row = rail.getByRole('button', { name: /A memory request failed: The deploy window moved to Friday\./ })
      await row.getByText('Coder · Requeue or review it in Memory status; the correction has not been made.').waitFor()
      const badge = page.locator('#primary-navigation .nav-attention-count')
      assert.equal(await badge.textContent(), '1')
      assert.equal(await badge.getAttribute('aria-label'), '1 memory request failed')
      await page.waitForFunction(() => document.title === '(1) Chat · Harness')
    })
    await check('attention: the failed memory request opens Memory Wiki → Memory status for its agent', async () => {
      await rail.getByRole('button', { name: /A memory request failed/ }).click()
      await page.waitForFunction(() => location.hash === '#/memory-wiki')
      await page.locator('#memory-status-title', { hasText: 'Memory status' }).waitFor()
    })
    await check('attention: a requeued request leaves the badge', async () => {
      state.memoryRequests = []
      await invalidate()
      await page.waitForFunction(() => document.title === 'Memory Wiki · Harness')
      assert.equal(await page.locator('#primary-navigation .nav-attention-count').count(), 0)
    })
    await check('attention: no unexpected requests or page errors outside Memory Wiki', () =>
      assert.deepEqual(state.errors.filter((error) => !/503|Outside the fixture/.test(error)), []))
    await context.close()
  })

  // 4. Devices → device → Approved folders.
  for (const [label, viewport] of [['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }]]) sections.add(async () => {
    const { context, page, state, shot, overflow } = await open({ viewport, navigation: devicesNavigation })
    const puts = () => state.bodies.filter((item) => item.method === 'PUT').map((item) => [item.path.split('/').at(-2), item.body])
    const openDevice = async (name) => {
      if (label === 'phone') await page.locator('.workspace-pane-switch > button').click()
      await page.locator('.workspace-rail').getByRole('button', { name: new RegExp(`^${name}`) }).click()
      const section = page.getByRole('region', { name: 'Approved folders' })
      await section.waitFor()
      return section
    }
    await check(`${label}: a device lists its approved folders with their origin, and explains the defaults and the protections`, async () => {
      const section = await openDevice('dev-01')
      const list = section.getByRole('list', { name: 'Approved folders on dev-01' })
      await list.waitFor()
      assert.deepEqual(await list.locator('li code').allTextContents(), ['/home/me/Harness', '/tmp', '/var/tmp'])
      assert.deepEqual(await list.locator('li small').allTextContents(), ['Default', 'Default', 'Default'])
      assert.equal(await section.getByText(/^Defaults:/).textContent(),
        'Defaults: the Harness folder in the companion user’s home and the temp folders (/home/me/Harness, /tmp, /var/tmp).')
      await section.getByText(/A guardrail against accidents, not a sandbox\./).waitFor()
      assert.equal(await section.getByLabel('Add a folder').getAttribute('placeholder'), '/home/you/projects')
      await shot(`${label}-approved-folders`)
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
    })
    await check(`${label}: a relative path, the home folder itself or a listed folder is refused in the form; nothing is saved`, async () => {
      const section = page.getByRole('region', { name: 'Approved folders' })
      const field = section.getByLabel('Add a folder')
      await field.fill('projects/site')
      await section.getByRole('button', { name: 'Add folder' }).click()
      await section.getByText('Enter an absolute path, such as /home/you/projects.').waitFor()
      assert.equal(await field.getAttribute('aria-invalid'), 'true')
      await field.fill('/home/me/')
      await field.press('Enter')
      await section.getByText('The home folder itself cannot be an approved folder; approve a folder inside it.').waitFor()
      await field.fill('/tmp/')
      await field.press('Enter')
      await section.getByText('This folder is already approved.').waitFor()
      assert.deepEqual(puts(), [])
    })
    await check(`${label}: adding saves the normalised folder up to the device's limit, and removing saves the list without it`, async () => {
      const section = page.getByRole('region', { name: 'Approved folders' })
      const field = section.getByLabel('Add a folder')
      await field.fill('/home/me//projects/')
      await section.getByRole('button', { name: 'Add folder' }).click()
      await section.getByRole('status').getByText('Added /home/me/projects.').waitFor()
      assert.equal(await field.inputValue(), '')
      assert.deepEqual(puts().at(-1), [linuxDevice, { expectedRevision: 1, folders: ['/home/me/Harness', '/tmp', '/var/tmp', '/home/me/projects'] }])
      const list = section.getByRole('list', { name: 'Approved folders on dev-01' })
      assert.deepEqual(await list.locator('li small').allTextContents(), ['Default', 'Default', 'Default', 'Added here'])
      await field.fill('/home/me/more')
      await field.press('Enter')
      await section.getByText('dev-01 already has 4 approved folders; remove one first.').waitFor()
      assert.equal(puts().length, 1, 'nothing is sent beyond the limit')
      await section.getByRole('button', { name: 'Remove /tmp' }).click()
      await section.getByRole('status').getByText('Removed /tmp.').waitFor()
      assert.deepEqual(puts().at(-1), [linuxDevice, { expectedRevision: 2, folders: ['/home/me/Harness', '/var/tmp', '/home/me/projects'] }])
      assert.deepEqual(await list.locator('li code').allTextContents(), ['/home/me/Harness', '/var/tmp', '/home/me/projects'])
      assert.equal(await field.evaluate((element) => element === document.activeElement), true, 'focus stays in the section')
    })
    await check(`${label}: a folder the server refuses is named at the field and nothing changes`, async () => {
      const section = page.getByRole('region', { name: 'Approved folders' })
      const field = section.getByLabel('Add a folder')
      await field.fill('/etc/app')
      await field.press('Enter')
      await section.getByText(/^This folder cannot be approved: it is the home folder or one above it/).waitFor()
      assert.equal(await field.getAttribute('aria-invalid'), 'true')
      assert.equal(await field.inputValue(), '/etc/app', 'the typed folder stays to correct')
      assert.deepEqual(puts().at(-1), [linuxDevice, { expectedRevision: 3, folders: ['/home/me/Harness', '/var/tmp', '/home/me/projects', '/etc/app'] }])
      assert.deepEqual(await section.getByRole('list', { name: 'Approved folders on dev-01' }).locator('li code').allTextContents(),
        ['/home/me/Harness', '/var/tmp', '/home/me/projects'])
      await field.fill('')
    })
    await check(`${label}: an edit made after the list changed elsewhere is refused, the list reloads and says so plainly`, async () => {
      const section = page.getByRole('region', { name: 'Approved folders' })
      const list = section.getByRole('list', { name: 'Approved folders on dev-01' })
      // A confirmation answered meanwhile adds a folder; this page still shows revision 3.
      const linux = state.folders[linuxDevice]
      linux.folders.push(folder('/home/me/build', 'confirmation'))
      linux.revision++
      await section.getByRole('button', { name: 'Remove /var/tmp' }).click()
      await section.getByRole('alert').getByText('The approved folders changed since they were shown (a confirmation may have added one). ' +
        'The current list is shown now; nothing was saved, so make the change again.').waitFor()
      assert.deepEqual(puts().at(-1), [linuxDevice, { expectedRevision: 3, folders: ['/home/me/Harness', '/home/me/projects'] }])
      await list.getByText('/home/me/build').waitFor()
      assert.deepEqual(await list.locator('li code').allTextContents(), ['/home/me/Harness', '/var/tmp', '/home/me/projects', '/home/me/build'])
      assert.deepEqual(await list.locator('li small').allTextContents(), ['Default', 'Default', 'Added here', 'Added from a confirmation'])
      // Made again on the current list, it saves and keeps the folder added meanwhile.
      await section.getByRole('button', { name: 'Remove /var/tmp' }).click()
      await section.getByRole('status').getByText('Removed /var/tmp.').waitFor()
      assert.deepEqual(puts().at(-1), [linuxDevice, { expectedRevision: 4, folders: ['/home/me/Harness', '/home/me/projects', '/home/me/build'] }])
      assert.equal(await section.getByRole('alert').count(), 0)
    })
    await check(`${label}: a Windows device takes drive paths with either separator and compares them case-insensitively`, async () => {
      const section = await openDevice('laptop')
      await section.getByRole('list', { name: 'Approved folders on laptop' }).waitFor()
      const field = section.getByLabel('Add a folder')
      assert.equal(await field.getAttribute('placeholder'), 'D:\\Projects')
      await field.fill('c:/users/me/harness')
      await field.press('Enter')
      await section.getByText('This folder is already approved.').waitFor()
      await field.fill('d:/Projects/web/')
      await field.press('Enter')
      await section.getByRole('status').getByText('Added d:\\Projects\\web.').waitFor()
      assert.deepEqual(puts().at(-1), [windowsDevice, { expectedRevision: 1,
        folders: ['C:\\Users\\me\\Harness', 'C:\\Users\\me\\AppData\\Local\\Temp', 'd:\\Projects\\web'] }])
      assert.deepEqual(await overflow(), { scroll: 0, wide: [] })
    })
    await check(`${label}: no unexpected requests or page errors`, () => assert.deepEqual(state.errors, []))
    await context.close()
  })
  await sections.settle()
} catch (error) {
  failures.push({ name: 'harness', error: error.stack ?? String(error) })
} finally {
  await sections.settle().catch(() => {})
  await Promise.allSettled([browser?.close(), server?.close()])
}
console.log(JSON.stringify({ checks: checks.length, passed: checks, failures, node: process.version, chromium: browser?.version(),
  scope: 'Real App (vite dev, StrictMode) with an isolated device-protections API fixture; not a test of the server.' }, null, 2))
if (failures.length) process.exitCode = 1
