// Standalone view components in Chromium (development React, StrictMode) with
// isolated HTTP fixtures. Never contacts a live service. Each check reports
// separately so a regression run names every failed contract.
// HARNESS_VIEWS_ONLY=<regex> runs only the scenarios whose name matches (while developing; not a gate), and
// HARNESS_VIEWS_SCREENSHOTS=<dir> saves the states a scenario names with shot().
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { createRequire } from 'node:module'
import { randomUUID } from 'node:crypto'
import { fileURLToPath } from 'node:url'
import { companionFixtureBody } from './companion-test-fixture.mjs'
import { fixtureRoutes, installFetchEventStreams } from './session-test-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const htmlName = `.views-check-${randomUUID()}.html`
const htmlPath = root + '/web/' + htmlName
const html = `<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="/src/styles.css"></head><body>
<main id="root"></main>
<script type="module">
import { sessionTransport } from '/src/sessionTransport.ts'
sessionTransport.bind({ sessionContext: 'fixture-context', userId: 'fixture-user' })
import { createElement as h, StrictMode, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { api } from '/src/appApi.ts'
import { WikiTopicTree } from '/src/WikiTopicTree.tsx'
import { ChannelSettings } from '/src/ChannelsView.tsx'
import { CronJobsView } from '/src/CronJobsView.tsx'
import { MemoryIndexPanel } from '/src/MemoryIndexPanel.tsx'
import { SkillLibraryView } from '/src/SkillLibraryView.tsx'
import { SkillModeSettings } from '/src/SkillModeSettings.tsx'
import { HelpView } from '/src/HelpView.tsx'
import { WebSearchSettings } from '/src/WebSearchSettings.tsx'
import { EbaySettings } from '/src/EbaySettings.tsx'
import { LanguagePackSettings } from '/src/LanguagePackSettings.tsx'
import { RulesSettings } from '/src/RulesSettings.tsx'
import { CommandTemplateSettings } from '/src/CommandTemplateSettings.tsx'
import { ConversationCompactionBubble, ToolGroupBubble } from '/src/AppPrimitives.tsx'
import { AccountSessionContext } from '/src/AccountSessionContext.ts'
import { OpenQuestions } from '/src/QuestionPicker.tsx'
import { MaintenanceFailureNotices } from '/src/MaintenanceFailureNotices.tsx'
import { McpResourcePicker } from '/src/McpResourcePicker.tsx'
import { useContextInjections } from '/src/contextInjections.ts'
const fixture = window.viewFixture
function ResourcePicker() {
  // The conversation's server list can change while the picker is open (a /mcp reply re-reads it).
  const [servers, setServers] = useState(fixture.servers)
  window.dropFirstServer = () => setServers((current) => current.slice(1))
  return h(McpResourcePicker, { conversationId: fixture.conversationId, servers, onAttached() {}, onClose() {} })
}
function Wiki() {
  const [selected, setSelected] = useState(fixture.selected)
  return h('div', null,
    fixture.pages.map((page) => h('button', { key: page.id, className: 'external-select', type: 'button', onClick: () => setSelected(page.id) }, 'Open ' + page.id)),
    h('nav', { 'aria-label': 'Wiki topics' }, h(WikiTopicTree, { pages: fixture.pages, selected, select: setSelected })))
}
function Channels() {
  const [bindingsActive, setBindingsActive] = useState(fixture.bindingsActive)
  return h('div', null,
    h('nav', { 'aria-label': 'Fixture channel surface' },
      h('button', { type: 'button', onClick: () => setBindingsActive(false) }, 'Channel account settings'),
      h('button', { type: 'button', onClick: () => setBindingsActive(true) }, 'Channel bindings')),
    h(ChannelSettings, { active: true, bindingsActive, agents: fixture.agents, agentListState: 'ready', providers: fixture.providers, providerPlugins: fixture.providerPlugins,
      request: api, onSelectAccount(proceed) { proceed() }, onOpenConversation() {} }, (view) => h('div', null,
        h('h2', { id: 'channel-title' }, view.title), h('p', { id: 'channel-description' }, view.description),
        h('aside', { 'aria-label': bindingsActive ? 'Channel bindings' : 'Channel accounts' }, view.rail), h('div', { id: 'channel-actions' }, view.actions),
        h('section', { 'aria-label': 'Channel detail' }, view.feedback, view.detail))))
}
// Show Injections' record of a conversation with an active run, as ChatWorkspace reads it.
function Injections() {
  const state = useContextInjections(fixture.conversationId, true, 'transcript', true)
  return h('p', null, state.error ?? state.injections.length + ' injections')
}
// Cron as the App hosts it: the view unmounts when the user goes to another workspace, and its agent can change.
function CronHost() {
  const [keptCronDrafts] = useState(() => new Map())
  const [shown, setShown] = useState(true)
  const [creating, setCreating] = useState(false)
  const [agent, setAgent] = useState(fixture.agent)
  // Like the real shell, let the workspace flex into the space below the navigation.
  return h('div', { style: { display: 'contents' } },
    h('nav', { 'aria-label': 'Fixture shell' },
      h('button', { type: 'button', onClick: () => setShown((value) => !value) }, shown ? 'Leave Cron' : 'Return to Cron'),
      !shown && h('button', { type: 'button', onClick: () => { setShown(true); setCreating(true) } }, 'Return to add a job'),
      h('button', { type: 'button', onClick: () => setAgent((value) => value.id === fixture.agent.id ? fixture.otherAgent : fixture.agent) }, 'Switch agent')),
    shown && h(CronJobsView, { keptCronDrafts, administrator: true, agent, createRequested: creating, onCreateHandled: () => setCreating(false), providers: fixture.providers, providerPlugins: fixture.providerPlugins, request: api, onOpenAgents() {}, openSetup(target) { window.setupTarget = target } }))
}
// The open questions above the message box, as ChatWorkspace shows them. The scenario adds calls and settles answers.
const noneSent = new Set()
function Questions() {
  const [tools, setTools] = useState(fixture.questions)
  const [sent, setSent] = useState(noneSent)
  const [failed, setFailed] = useState(noneSent)
  window.ask = (tool) => setTools((current) => [...current, tool])
  window.settle = (id) => setTools((current) => current.filter((tool) => tool.id !== id))
  window.refuse = () => { setSent(noneSent); setFailed(noneSent) }
  window.fail = () => setFailed(sent)
  return h('section', { className: 'chat-pane', style: { display: 'flex', flexDirection: 'column', height: '100dvh' } },
    h('div', { className: 'messages', style: { flex: '1 1 0', minHeight: 0 } }, h('p', null, 'The transcript stays in view.')),
    h(OpenQuestions, { tools, agentName: 'Planner', directId: fixture.directId ?? null, sentIds: sent, failedIds: failed, locked: null, note: fixture.note ?? null, action: null,
      onAnswer(id, content) { window.answers.push([id, content]); setSent(new Set([id])); return true },
      onDismiss: async (id) => { window.dismissed.push(id); window.settle(id) } }),
    h('form', { className: 'composer' }, h('textarea', { id: 'message', 'aria-label': 'Message', placeholder: 'Message Planner' })))
}
const session = { session: { scope: { instanceId: 'fixture', userId: 'fixture-user' }, user: { id: 'fixture-user', role: 'Administrator' } }, controller: {} }
window.dismissed = []
const views = {
  questions: () => h(Questions),
  'cron-host': () => h(CronHost),
  wiki: () => h(Wiki),
  channels: () => h(Channels),
  cron: () => h(CronJobsView, { keptCronDrafts: new Map(), administrator: fixture.administrator ?? true, agent: fixture.agent, providers: fixture.providers, providerPlugins: fixture.providerPlugins, request: api, onOpenAgents() {}, openSetup(target) { window.setupTarget = target } }),
  'memory-index': () => h(MemoryIndexPanel, { agentId: fixture.agentId, request: api }),
  'skill-library': () => h(SkillLibraryView),
  'skill-mode': () => h(SkillModeSettings),
  help: () => h(HelpView, { administrator: false, topic: null, revision: 0, open(id) { window.openedTopic = id } }),
  'web-search': () => h(WebSearchSettings),
  ebay: () => h(EbaySettings),
  'language-packs': () => h(LanguagePackSettings, { agents: fixture.agents ?? [] }),
  rules: () => h(RulesSettings, { agents: fixture.agents }),
  'command-templates': () => h(CommandTemplateSettings),
  'mcp-resource-picker': () => h(ResourcePicker),
  injections: () => h(Injections),
  notices: () => h('div', { className: 'messages' }, h(MaintenanceFailureNotices, { failures: fixture.failures }),
    fixture.compactions.map((compaction) => h(ConversationCompactionBubble, { key: compaction.id, compaction })),
    h(ToolGroupBubble, { tools: fixture.tools })),
}
window.answers = []
createRoot(document.getElementById('root')).render(h(StrictMode, null, h(AccountSessionContext, { value: session }, views[fixture.view]())))
window.ready = true
</script></body></html>`

const stamp = '2026-10-01T12:00:00Z'
const agentId = '11111111-1111-4111-8111-111111111111'
const providerId = '22222222-2222-4222-8222-222222222222'
const provider = { id: providerId, name: 'Fixture provider', type: 'fixture', baseUrl: null, model: 'fixture-model', requestTimeoutSeconds: 60,
  enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: {}, useFor: null, isDefaultChat: true, isDefaultCompaction: false,
  isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false, isDefaultTextToSpeech: false,
  isDefaultImageGeneration: false, isDefaultSkillLearning: false }
const providerPlugin = { type: 'fixture', displayName: 'Fixture', capabilities: 0, capabilityNames: ['chat'], supportedPurposes: ['chat'], configurationFields: [] }
const catalog = { providerId, providerType: 'fixture', availability: 'available', error: null, models: [{ id: 'fixture-model', name: null,
  displayName: 'Fixture model', description: null, contextMaximum: 8192, supportedReasoningEfforts: null, defaultReasoningEffort: null,
  inputModalities: null, isDefault: true }] }

let server, browser, chromiumVersion = null, ownsHtml = false
const results = [], failures = []
const held = new Set()
function hold() {
  let release
  const promise = new Promise((resolve) => { release = resolve })
  held.add(release)
  return { promise, release: () => { held.delete(release); release() } }
}

const only = process.env.HARNESS_VIEWS_ONLY ? new RegExp(process.env.HARNESS_VIEWS_ONLY) : null
const screenshots = process.env.HARNESS_VIEWS_SCREENSHOTS || null
// Event streams as fake sources the scenario drives (window.__streams.emit), as test-history-windows does.
function fakeEventSources() {
  const sources = []
  window.EventSource = class extends EventTarget {
    static CONNECTING = 0; static OPEN = 1; static CLOSED = 2
    constructor(url) { super(); this.url = url; this.readyState = 1; sources.push(this); queueMicrotask(() => this.onopen?.(new Event('open'))) }
    close() { this.readyState = 2 }
  }
  window.__streams = { emit(type, value) {
    let delivered = 0
    for (const source of sources) if (source.readyState === 1 && source.url.includes(`/conversations/${value.conversationId}/`)) {
      source.dispatchEvent(new MessageEvent(type, { data: JSON.stringify(value) })); delivered++
    }
    return delivered
  } }
}

async function scenario(name, view, fixture, routes, body, { fakeClock = false, viewport = { width: 1280, height: 900 }, eventStreams = false } = {}) {
  if (only && !only.test(name)) return
  const page = await browser.newPage({ viewport })
  page.setDefaultTimeout(10_000)
  if (fakeClock) await page.clock.install()
  if (eventStreams) { await page.addInitScript(installFetchEventStreams); await page.addInitScript(fakeEventSources) }
  const shot = async (label) => { if (screenshots) await page.screenshot({ path: `${screenshots}/${label}.png` }) }
  const problems = []
  page.on('pageerror', (error) => problems.push('page error: ' + error.message))
  page.on('console', (message) => {
    if (message.type() === 'error' && !/Failed to load resource/.test(message.text())) problems.push('console error: ' + message.text())
  })
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const requests = []
  await page.route(fixtureRoutes(origin), async (route) => {
    const request = route.request(), url = new URL(request.url())
    if (url.origin !== origin) { problems.push('external request: ' + url.origin); return route.abort() }
    const entry = { method: request.method(), path: url.pathname, search: url.search }
    requests.push(entry)
    const response = await routes(entry, request)
    if (response) return route.fulfill(response).catch(() => {})
    // The binding and cron forms' node list, for a Harness with no devices.
    const companion = companionFixtureBody(entry.path, entry.method)
    if (companion) return route.fulfill({ json: companion }).catch(() => {})
    // A voice binding's details read its recent activity; a scenario that does not serve it has none.
    if (entry.path.endsWith('/voice/activity')) return route.fulfill({ json: { activity: [], limit: 40, retentionDays: 30, pauses: { spokenInParts: 0, withAudiblePause: 0, audibleMs: 300 } } }).catch(() => {})
    // A binding's details read its channel name when none is stored; a scenario that does not serve it has no directory.
    if (entry.method === 'GET' && /^\/api\/channel-bindings\/[^/]+\/channel-name$/.test(entry.path))
      return route.fulfill({ json: { name: null, observedAt: null, state: 'none' } }).catch(() => {})
    // The cron editor reads the agent's channels for "Deliver results to"; a scenario that does not serve them has none.
    if (entry.method === 'GET' && /^\/api\/agents\/[^/]+\/cron-delivery-channels$/.test(entry.path))
      return route.fulfill({ json: { items: [] } }).catch(() => {})
    problems.push('unexpected API request: ' + entry.method + ' ' + entry.path)
    return route.fulfill({ status: 404, json: { error: 'Unexpected fixture route' } }).catch(() => {})
  })
  await page.addInitScript((value) => {
    window.viewFixture = value
    // Records transient states that a single later assertion could miss.
    window.renderedTexts = new Set()
    new MutationObserver((records) => {
      for (const record of records) for (const node of record.addedNodes)
        if (node.nodeType === Node.ELEMENT_NODE && node.textContent) window.renderedTexts.add(node.textContent)
    }).observe(document, { childList: true, subtree: true })
  }, { ...fixture, view })
  await page.goto(origin + '/' + htmlName)
  await page.waitForFunction(() => window.ready)
  const check = async (label, fn) => {
    try { await fn(); results.push({ check: `${name}: ${label}`, passed: true }) }
    catch (error) { results.push({ check: `${name}: ${label}`, passed: false, error: error.message.split('\n').slice(0, 8).join(' | ') }) }
  }
  try { await body({ page, requests, check, shot }) }
  finally {
    await check('no page errors, React errors, or unexpected requests', () => assert.deepEqual(problems, []))
    for (const release of [...held]) release()
    await page.close()
  }
}

// Simulates a background tab; Chromium otherwise reports the headless page as visible.
const setHidden = (page, hidden) => page.evaluate((value) => {
  Object.defineProperty(document, 'hidden', { configurable: true, get: () => value })
  document.dispatchEvent(new Event('visibilitychange'))
}, hidden)
const countAfter = async (page, requests, predicate, milliseconds) => {
  const before = requests.filter(predicate).length
  await page.clock.runFor(milliseconds)
  await page.waitForTimeout(150)
  return requests.filter(predicate).length - before
}

const accessibleName = (locator) => locator.evaluate((element) => {
  const ids = element.getAttribute('aria-labelledby')
  if (ids) return ids.split(/\s+/).map((id) => document.getElementById(id)?.textContent ?? '').join(' ').trim()
  if (element.hasAttribute('aria-label')) return element.getAttribute('aria-label')
  return (element.labels?.[0]?.textContent ?? element.textContent ?? '').trim()
})

try {
  await fs.writeFile(htmlPath, html, { flag: 'wx' }); ownsHtml = true
  server = await createServer({ root: root + '/web', server: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  await server.listen()
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  chromiumVersion = browser.version()

  const wikiPages = [['p1', 'ops/db/primary', 'Primary'], ['p2', 'ops/db/replica', 'Replica'], ['p3', 'ops/net/dns', 'DNS'], ['p4', 'top', 'Top']]
    .map(([id, path, title]) => ({ id, path, title, createdAt: stamp, updatedAt: stamp }))
  await scenario('Wiki topic tree', 'wiki', { pages: wikiPages, selected: 'p1' }, () => null, async ({ page, check }) => {
    const summary = (name) => page.locator(`summary:has(> span:text-is("${name}"))`)
    const isOpen = (name) => summary(name).evaluate((element) => element.parentElement.open)
    await check('a page two folders deep mounts and reveals its ancestors', async () => {
      await page.getByRole('button', { name: /^Primary/ }).waitFor()
      assert.equal(await isOpen('ops'), true)
      assert.equal(await isOpen('db'), true)
      assert.equal(await isOpen('net'), false)
    })
    await check('a collapsed folder reopens when a page inside it is selected elsewhere', async () => {
      await summary('db').click()
      await page.waitForFunction(() => [...document.querySelectorAll('details')].some((element) => element.querySelector('summary > span')?.textContent === 'db' && !element.open))
      await page.getByRole('button', { name: 'Open p2', exact: true }).click()
      await page.waitForFunction(() => [...document.querySelectorAll('details')].some((element) => element.querySelector('summary > span')?.textContent === 'db' && element.open))
      assert.equal(await page.getByRole('button', { name: /^Replica/ }).getAttribute('aria-current'), 'true')
    })
    await check('rapid user toggles keep folder state consistent', async () => {
      const net = summary('net')
      await net.click(); await net.click(); await net.click()
      await page.waitForTimeout(100)
      assert.equal(await isOpen('net'), true)
      await page.getByRole('button', { name: /^DNS/ }).waitFor()
    })
  })

  const accountA = '33333333-3333-4333-8333-333333333333', accountB = '44444444-4444-4444-8444-444444444444'
  const accountC = '55555555-5555-4555-8555-555555555555', bindingId = '66666666-6666-4666-8666-666666666666'
  const presentationField = (label) => ({ label, helpText: `${label} help.`, placeholder: null, required: true })
  const channelPlugin = { type: 'fixture-chat', displayName: 'Fixture Chat', capabilityNames: ['authentication', 'inboundText', 'inboundGroupMessages', 'voiceControl'],
    configurationFields: [
      { key: 'serverUrl', label: 'Server URL', kind: 'httpUrl', required: true, helpText: 'Base address of the fixture service.', minimum: null, maximum: null, maximumLength: 200 },
      { key: 'accessToken', label: 'Access token', kind: 'secret', required: true, helpText: 'Write-only credential for the adapter.', minimum: null, maximum: null, maximumLength: 200 },
    ],
    bindingPresentation: { helpText: 'Fixture routing.', displayName: presentationField('Display name'), allowedUsers: presentationField('Allowed users'), direct: null,
      group: { label: 'Channel', helpText: 'Fixture channel.', conversationId: presentationField('Channel ID'), scopeId: presentationField('Server ID'), threadId: null, subconversations: null },
      discoverTopology: false } }
  const account = (id, name, authenticationState, enabled, revision) => ({ id, name, type: 'fixture-chat', configuration: { serverUrl: 'https://fixture.invalid' },
    authenticationState, authenticationDisplayName: null, voiceFollowTargetUserId: null, enabled, revision, createdAt: stamp, updatedAt: stamp, bindingCount: id === accountA ? 1 : 0 })
  const channelState = { accounts: [account(accountA, 'Primary', 'authenticated', true, 3), account(accountB, 'Secondary', 'unconfigured', false, 1), account(accountC, 'Legacy', 'invalid', true, 2)],
    runtimeFails: true, authenticationReads: 0 }
  const voiceBinding = { id: bindingId, accountId: accountA, accountName: 'Primary', channelType: 'fixture-chat', agentId, agentName: 'Fixture agent', conversationId: 'conversation-1',
    providerId, providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, displayName: 'Voice room', conversationKind: 'group',
    nativeScopeId: 'server-1', nativeConversationId: 'voice-1', nativeThreadId: null, routingMode: 'single', channelMode: 'voice', requireAgentName: false, multiUser: false, voiceCoalescing: false, voiceStopPhrases: ['stop'], nodeRestricted: true, projectId: null, projectName: null, attachDiff: false, showThinking: true, showTokenUsage: true,
    enabled: true, nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: null, revision: 1, createdAt: stamp, updatedAt: stamp, allowedUsers: [], disabledTools: [], activeMemory: false, activeMemorySummarize: 'agent', allowMemoryLookups: false, sidechatEnabled: false }
  const firstAccountGate = Promise.withResolvers()
  let firstAccount = null
  await scenario('First channel setup and target ownership', 'channels', { bindingsActive: false,
    agents: [{ id: agentId, name: 'Fixture agent' }], providers: [provider], providerPlugins: [providerPlugin] }, async (request, raw) => {
    if (request.path === '/api/channel-plugins') return { json: [{ ...channelPlugin, type: 'cloak', displayName: 'Cloak' }] }
    if (request.path === '/api/projects' || request.path === '/api/channel-bindings') return { json: [] }
    if (request.path === '/api/channel-accounts' && request.method === 'GET') return { json: firstAccount ? [firstAccount] : [] }
    if (request.path === '/api/channel-accounts' && request.method === 'POST') {
      firstAccount = { ...account(accountA, raw.postDataJSON().name, 'unconfigured', false, 0), type: 'cloak', bindingCount: 0 }
      return { status: 201, json: firstAccount }
    }
    if (request.path.endsWith('/runtime')) return { json: { accountId: accountA, status: 'ready', botId: null,
      botDisplayName: null, lastError: null, connectedAt: null, updatedAt: null, pendingInbound: 0, failedInbound: 0,
      queuedOutbound: 0, failedOutbound: 0, indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 } }
    if (request.path.endsWith('/authentication')) return { json: { accountId: accountA, authenticated: false,
      state: 'unconfigured', displayName: null, enabled: false, revision: firstAccount.revision } }
    if (request.path === `/api/channel-accounts/${accountA}/voice-follow-target` && request.method === 'PUT') {
      await firstAccountGate.promise
      firstAccount = { ...firstAccount, voiceFollowTargetUserId: raw.postDataJSON().userId, revision: firstAccount.revision + 1 }
      return { json: firstAccount }
    }
    return null
  }, async ({ page, check }) => {
    await check('the empty details pane owns one creation form and a late follow receipt preserves a newer target', async () => {
      await page.getByRole('heading', { name: 'Add your first channel account' }).waitFor()
      const detail = page.getByRole('region', { name: 'Channel detail' })
      assert.equal(await page.locator('#channel-account-name').count(), 1)
      await detail.locator('#channel-account-name').fill('Fixture account')
      await detail.getByLabel('Server URL *', { exact: true }).fill('https://fixture.invalid')
      await detail.getByRole('button', { name: 'Create account' }).click()
      const target = detail.getByLabel('Cloak user ID', { exact: true })
      await target.fill('first-user')
      try {
        const started = page.waitForRequest(request => new URL(request.url()).pathname.endsWith('/voice-follow-target'))
        await detail.getByRole('button', { name: 'Save target' }).click()
        await started
        await target.fill('newer-user')
      } finally { firstAccountGate.resolve() }
      await detail.getByText('Cloak voice follow target saved.').waitFor()
      assert.equal(firstAccount.voiceFollowTargetUserId, 'first-user')
      assert.equal(await target.inputValue(), 'newer-user')
      assert.equal(await detail.getByRole('button', { name: 'Save target' }).isEnabled(), true)
      await page.getByRole('navigation', { name: 'Fixture channel surface' }).getByRole('button', { name: 'Channel bindings' }).click()
      await page.getByText('No bindings yet.').waitFor()
      assert.equal(await page.getByLabel('Find a binding').count(), 0)
    })
  })
  await scenario('Channel settings', 'channels', { bindingsActive: false, agents: [{ id: agentId, name: 'Fixture agent' }], providers: [provider], providerPlugins: [providerPlugin] }, (request, raw) => {
    if (request.path === '/api/channel-plugins') return { json: [channelPlugin] }
    if (request.path === '/api/projects' && request.method === 'GET') return { json: [] }
    if (request.path === '/api/channel-accounts' && request.method === 'GET') return { json: channelState.accounts }
    if (request.path === '/api/channel-bindings') return { json: [voiceBinding] }
    const match = /^\/api\/channel-accounts\/([^/]+)(?:\/(runtime|authentication))?$/.exec(request.path)
    if (match?.[2] === 'runtime') {
      if (channelState.runtimeFails) return { status: 503, json: { error: 'Runtime fixture outage' } }
      return { json: { accountId: match[1], status: 'ready', botId: null, botDisplayName: 'Fixture bot', lastError: null, connectedAt: null, updatedAt: null,
        pendingInbound: 0, failedInbound: 0, queuedOutbound: 0, failedOutbound: 0, indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 } }
    }
    if (match?.[2] === 'authentication') {
      channelState.authenticationReads++
      const current = channelState.accounts.find((item) => item.id === match[1])
      return { json: { accountId: current.id, authenticated: current.authenticationState === 'authenticated', state: current.authenticationState,
        displayName: null, enabled: current.enabled, revision: current.revision } }
    }
    if (match && request.method === 'PUT') {
      const body = raw.postDataJSON()
      channelState.accounts = channelState.accounts.map((item) => item.id === match[1] ? { ...item, enabled: body.enabled, revision: item.revision + 1 } : item)
      return { json: channelState.accounts.find((item) => item.id === match[1]) }
    }
    if (request.path === `/api/channel-bindings/${bindingId}/voice`) return { status: 503, json: { error: 'Voice fixture outage' } }
    return null
  }, async ({ page, requests, check }) => {
    const rail = page.getByRole('complementary', { name: 'Channel accounts' })
    const pageAlert = page.locator('.workspace-feedback.error')
    await check('account cards and header describe the adapter and authentication in words', async () => {
      await rail.getByText('Fixture Chat · Not authenticated', { exact: true }).waitFor()
      await rail.getByText('Fixture Chat · Authenticated', { exact: true }).waitFor()
      await rail.getByText('Fixture Chat · Authentication invalid', { exact: true }).waitFor()
      assert.equal(await page.locator('#channel-description').textContent(), 'Authenticated')
      assert.doesNotMatch(await rail.innerText(), /unconfigured|fixture-chat/)
    })
    await check('configuration and credential names exclude their help text, which is a description', async () => {
      const token = page.getByLabel('Access token *', { exact: true })
      assert.equal(await token.count(), 1)
      assert.equal(await token.evaluate((element) => document.getElementById(element.getAttribute('aria-describedby'))?.textContent), 'Write-only credential for the adapter.')
      await page.getByRole('button', { name: 'Add account' }).click()
      assert.equal(await page.getByLabel('Server URL *', { exact: true }).count(), 1)
      await page.locator('#channel-account-name').fill('Pending adapter')
      assert.equal(await page.getByRole('button', { name: 'Add binding', exact: true }).count(), 0)
      assert.equal(await rail.getByRole('button', { name: 'Bindings for Primary', exact: true }).count(), 0)
      assert.equal(requests.filter((request) => request.path === `/api/channel-bindings/${bindingId}/voice`).length, 0)
    })
    await check('failed account runtime polls stay in the account section, not the page error', async () => {
      await page.getByText('Runtime fixture outage', { exact: false }).waitFor()
      assert.equal(await page.getByRole('heading', { name: 'Adapter runtime' }).locator('xpath=..').locator('small').textContent(), 'Runtime status unavailable')
      assert.equal(await pageAlert.count(), 0)
    })
    await check('the bindings surface owns voice status and binding controls without account credentials or authentication probes', async () => {
      const reads = channelState.authenticationReads
      await page.getByRole('navigation', { name: 'Fixture channel surface' }).getByRole('button', { name: 'Channel bindings', exact: true }).click()
      await page.getByRole('button', { name: 'Add binding', exact: true }).waitFor()
      await page.getByText('Voice session status could not be refreshed: Voice fixture outage', { exact: true }).waitFor()
      await page.getByText('status unavailable', { exact: true }).waitFor()
      assert.equal(await pageAlert.count(), 0)
      assert.equal(await page.getByRole('button', { name: 'Add account', exact: true }).count(), 0)
      assert.equal(await page.getByLabel('Access token *', { exact: true }).count(), 0)
      assert.equal(await page.getByRole('heading', { name: 'Adapter runtime', exact: true }).count(), 0)
      assert.equal(await page.getByRole('button', { name: 'Disable Primary', exact: true }).count(), 0)
      assert.equal(channelState.authenticationReads, reads)
    })
    await check('the binding directory names and selects the routing record independently of its account', async () => {
      const bindingRail = page.getByRole('complementary', { name: 'Channel bindings', exact: true })
      const binding = bindingRail.getByRole('button', { name: /^Voice room/ })
      await binding.click()
      assert.equal(await binding.getAttribute('aria-current'), 'true')
      assert.match(await accessibleName(binding), /Voice room.*Voice.*Fixture agent.*Primary/)
      assert.equal(await bindingRail.getByRole('button', { name: 'Bindings for Primary', exact: true }).count(), 0)
      await page.getByRole('button', { name: 'Edit Voice room', exact: true }).waitFor()
      await page.locator('#channel-actions').getByRole('button', { name: 'Refresh bindings', exact: true }).waitFor()
      const filter = page.getByLabel('Find a binding', { exact: true })
      await filter.fill(' enabled ')
      await binding.waitFor()
      await filter.fill('not-a-matching-binding')
      await bindingRail.getByText('No matching bindings.', { exact: true }).waitFor()
      await page.getByRole('button', { name: 'Edit Voice room', exact: true }).waitFor()
      await filter.fill('')
      assert.equal(await binding.getAttribute('aria-current'), 'true')
    })
    await check('switching back keeps the shared account draft and hides binding-only controls and status', async () => {
      const authentication = page.waitForResponse((response) => new URL(response.url()).pathname === `/api/channel-accounts/${accountA}/authentication`)
      await page.getByRole('navigation', { name: 'Fixture channel surface' }).getByRole('button', { name: 'Channel account settings', exact: true }).click()
      await authentication
      await page.getByLabel('Access token *', { exact: true }).waitFor()
      assert.equal(await page.locator('#channel-account-name').inputValue(), 'Pending adapter')
      assert.equal(await page.getByRole('button', { name: 'Add binding', exact: true }).count(), 0)
      assert.equal(await page.getByText('Voice session status could not be refreshed: Voice fixture outage', { exact: true }).count(), 0)
      assert.equal(await rail.getByRole('button', { name: 'Bindings for Primary', exact: true }).count(), 0)
    })
    const readsBeforeMutation = channelState.authenticationReads
    await check('a mutation reload neither re-probes authentication nor keeps a stale poll error', async () => {
      channelState.runtimeFails = false
      await page.locator('#channel-actions').getByRole('button', { name: 'Disable Primary', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Channel account disabled.' }).waitFor()
      await page.getByText('ready · Fixture bot', { exact: true }).waitFor()
      await page.waitForTimeout(300)
      assert.equal(await page.getByText('Runtime fixture outage', { exact: false }).count(), 0)
      assert.equal(channelState.authenticationReads, readsBeforeMutation)
      assert.ok(requests.filter((request) => request.path === '/api/channel-accounts').length >= 2)
    })
    await check('an enabled account whose authentication became invalid can still be disabled', async () => {
      await rail.getByRole('button', { name: /^Legacy/ }).click()
      await page.locator('#channel-title').filter({ hasText: 'Legacy' }).waitFor()
      assert.equal(await page.getByRole('button', { name: 'Disable Legacy', exact: true }).isEnabled(), true)
      await rail.getByRole('button', { name: /^Secondary/ }).click()
      await page.locator('#channel-title').filter({ hasText: 'Secondary' }).waitFor()
      assert.equal(await page.getByRole('button', { name: 'Enable Secondary', exact: true }).isDisabled(), true)
    })
  })

  const nameTriggerPlugin = { ...channelPlugin,
    capabilityNames: [...channelPlugin.capabilityNames, 'inboundDirectMessages'],
    bindingPresentation: { ...channelPlugin.bindingPresentation,
      direct: { label: 'Direct conversation', helpText: 'One direct conversation.',
        conversationId: presentationField('Conversation ID'), scopeId: null, threadId: null, subconversations: null } } }
  const nameTriggerBindings = [{ ...voiceBinding, requireAgentName: true }]
  const nameTriggerSaves = []
  await scenario('Voice agent-name trigger', 'channels', { bindingsActive: true, agents: [{ id: agentId, name: 'Fixture agent' }], providers: [provider], providerPlugins: [providerPlugin] }, (request, raw) => {
    if (request.path === '/api/channel-plugins') return { json: [nameTriggerPlugin] }
    if (request.path === '/api/projects' && request.method === 'GET') return { json: [] }
    if (request.path === '/api/channel-accounts') return { json: [account(accountA, 'Primary', 'authenticated', true, 3)] }
    if (request.path === '/api/channel-bindings' && request.method === 'GET') return { json: nameTriggerBindings }
    if (request.path === `/api/providers/${providerId}/models`) return { json: catalog }
    if (request.path.endsWith('/runtime')) return { json: { accountId: accountA, status: 'ready', botId: null, botDisplayName: 'Fixture bot', lastError: null,
      connectedAt: null, updatedAt: null, pendingInbound: 0, failedInbound: 0, queuedOutbound: 0, failedOutbound: 0,
      indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 } }
    if (request.path.endsWith('/authentication')) return { json: { accountId: accountA, authenticated: true, state: 'authenticated', displayName: null, enabled: true, revision: 3 } }
    if (request.path === `/api/channel-bindings/${bindingId}/voice/activity`) return { json: { limit: 40, retentionDays: 30,
      pauses: { spokenInParts: 7, withAudiblePause: 1, audibleMs: 300 }, activity: [
      { id: 'v3', kind: 'agent_speech', at: stamp, endedAt: stamp, speaker: null, outcome: 'spoken', reason: null, transcriptionMs: null, quietWaitMs: 0, synthesisMs: 900, parts: 4, longestPauseMs: 310, audiblePauses: 1 },
      { id: 'v2', kind: 'agent_speech', at: stamp, endedAt: stamp, speaker: null, outcome: 'not_spoken', reason: 'synthesis_failed', transcriptionMs: null, quietWaitMs: 0, synthesisMs: 12, parts: 0, longestPauseMs: 0, audiblePauses: 0 },
      { id: 'v1', kind: 'utterance', at: stamp, endedAt: stamp, speaker: 'Kyle', outcome: 'name_not_said', reason: null, transcriptionMs: 420, quietWaitMs: null, synthesisMs: null, parts: null, longestPauseMs: null, audiblePauses: null }] } }
    if (request.path === `/api/channel-bindings/${bindingId}/voice/join`) return { json: { status: 'disconnected',
      scopeId: null, conversationId: null, joinedAt: null, participants: [], mediaReady: false, mediaState: 'disconnected',
      canListen: false, canSpeak: false, movedFromAnotherAdministrator: false } }
    if (nameTriggerBindings.some((binding) => request.path === `/api/channel-bindings/${binding.id}/voice`)) return { json: { status: 'disconnected', scopeId: null, conversationId: null, joinedAt: null,
      participants: [], mediaReady: false, mediaState: 'disconnected', canListen: false, canSpeak: false, movedFromAnotherAdministrator: false } }
    if ((request.path === `/api/channel-bindings/${bindingId}` && request.method === 'PUT')
        || (request.path === '/api/channel-bindings' && request.method === 'POST')) {
      const body = raw.postDataJSON()
      nameTriggerSaves.push(body)
      const id = request.method === 'POST' ? 'new-binding' : bindingId
      const saved = { ...voiceBinding, ...body, id, selectedModel: body.model,
        revision: (body.expectedRevision ?? 0) + 1,
        allowedUsers: body.allowedUsers.map((user, index) => ({ ...user, id: `allowed-${index}`, createdAt: stamp, updatedAt: stamp })) }
      const index = nameTriggerBindings.findIndex((binding) => binding.id === id)
      if (index < 0) nameTriggerBindings.push(saved)
      else nameTriggerBindings[index] = saved
      return { json: saved }
    }
    return null
  }, async ({ page, requests, check }) => {
    const option = page.locator('input[aria-describedby="channel-binding-agent-name-help"]')
    const edit = async () => {
      await page.getByRole('complementary', { name: 'Channel bindings', exact: true }).getByRole('button', { name: /^Voice room/ }).click()
      await page.getByRole('button', { name: 'Edit Voice room', exact: true }).click()
    }
    const save = async () => {
      await page.getByRole('button', { name: 'Save binding', exact: true }).click()
      await page.locator('#channel-binding-panel').waitFor({ state: 'hidden' })
    }
    await check('binding-first activation exposes voice settings without probing account authentication', async () => {
      await page.getByText('Only when Fixture agent is called by name', { exact: true }).waitFor()
      assert.equal(await page.getByRole('button', { name: 'Add account', exact: true }).count(), 0)
      assert.equal(await page.getByLabel('Access token *', { exact: true }).count(), 0)
      assert.equal(requests.filter((request) => request.path.endsWith('/authentication')).length, 0)
    })
    await check('a disconnected join receipt cannot report success', async () => {
      await page.getByRole('button', { name: 'Join voice', exact: true }).click()
      await page.getByRole('alert').filter({ hasText: 'The bot is not in this voice channel.' }).waitFor()
      assert.equal(await page.getByText('Joined the voice channel.').count(), 0)
      await page.getByRole('button', { name: 'Refresh bindings' }).click()
      await page.getByRole('alert').filter({ hasText: 'The bot is not in this voice channel.' }).waitFor({ state: 'hidden' })
    })
    await check('a voice binding says what would leave the room silent, and can be started fresh', async () => {
      // The fixture's provider is default for neither speech role.
      await page.getByRole('status').filter({ hasText: 'No default speech-to-text or text-to-speech provider is set, so the agent cannot hear or answer in this voice channel. Choose them in Settings → Connections.' }).waitFor()
      assert.equal(await page.getByRole('status').getByRole('link', { name: 'Settings → Connections' }).getAttribute('href'), '#/settings/connections')
      // Nobody can say /new in a call: the web offers it for a voice binding too.
      await page.getByRole('button', { name: 'Start fresh conversation for Voice room', exact: true }).waitFor()
      // Why the bot did or did not answer, from the room's recent activity: names and outcomes, nothing that was said.
      const activity = page.getByRole('list', { name: 'Recent voice activity', exact: true })
      await activity.getByText('Fixture agent’s reply was not spoken: text-to-speech failed', { exact: true }).waitFor()
      await activity.getByText('Kyle was heard, but did not say “Fixture agent”', { exact: true }).waitFor()
      // A reply spoken while it was written: its parts and longest pause, and the room's pause summary.
      await activity.getByText('Fixture agent answered aloud, spoken in 4 parts, longest pause 0.3 s', { exact: true }).waitFor()
      await page.getByText('1 of 7 replies spoken in parts in the last 30 days had an audible pause (more than 0.3 s of silence between two parts)', { exact: true }).waitFor()
      // The saved binding's details carry no heading card with the form's how-to, and no raw conversation ID.
      assert.equal(await page.getByText('Fixture routing.', { exact: true }).count(), 0)
      assert.equal(await page.getByText('conversation-1', { exact: true }).count(), 0)
      await page.getByRole('button', { name: 'Edit Voice room', exact: true }).click()
      await page.getByText('Fixture routing.', { exact: true }).waitFor()
      await page.getByRole('heading', { name: 'Edit binding', exact: true }).waitFor()
      await page.getByRole('button', { name: 'Cancel', exact: true }).click()
    })
    await check('saved enabled status and edit state use the configured agent name', async () => {
      await page.getByText('Only when Fixture agent is called by name', { exact: true }).waitFor()
      await edit()
      assert.equal(await option.isChecked(), true)
      assert.equal(await accessibleName(option), 'Require the agent to be addressed')
      assert.match(await page.locator('#channel-binding-agent-name-help').textContent(), /Authorized speech is still transcribed.*Name calls address the agent.*Sidechat reply decisions/)
      await page.getByLabel('Allowed speakers', { exact: true }).fill('speaker')
      await option.uncheck()
      await save()
      assert.equal(nameTriggerSaves.at(-1).requireAgentName, false)
      assert.equal(nameTriggerSaves.at(-1).expectedRevision, 1)
      await page.getByText('All authorized speech', { exact: true }).waitFor()
      await edit()
      assert.equal(await option.isChecked(), false)
    })
    await check('one shared owner preserves the binding edit draft across surfaces and clears hidden credential text', async () => {
      const surface = page.getByRole('navigation', { name: 'Fixture channel surface' })
      await page.getByLabel('Display name', { exact: true }).fill('Pending voice route')
      await surface.getByRole('button', { name: 'Channel account settings', exact: true }).click()
      await page.getByLabel('Access token *', { exact: true }).fill('synthetic-credential')
      assert.equal(await option.count(), 0)
      assert.equal(await page.getByRole('button', { name: 'Add binding', exact: true }).count(), 0)
      await surface.getByRole('button', { name: 'Channel bindings', exact: true }).click()
      await page.getByLabel('Display name', { exact: true }).waitFor()
      assert.equal(await page.getByLabel('Display name', { exact: true }).inputValue(), 'Pending voice route')
      assert.equal(await option.isChecked(), false)
      await surface.getByRole('button', { name: 'Channel account settings', exact: true }).click()
      assert.equal(await page.getByLabel('Access token *', { exact: true }).inputValue(), '')
      await surface.getByRole('button', { name: 'Channel bindings', exact: true }).click()
      await page.getByLabel('Display name', { exact: true }).fill('Voice room')
    })
    await check('the requirement is one setting of a server channel: text shows it as mentioned-or-named and keeps it', async () => {
      const addressed = page.locator('input[aria-describedby="channel-binding-addressed-help"]')
      await option.check()
      await page.getByLabel('Channel format', { exact: true }).selectOption('text')
      assert.equal(await option.count(), 0)
      assert.equal(await addressed.isChecked(), true)
      assert.match(await page.locator('#channel-binding-addressed-help').textContent(), /Mentions of the bot, replies to its messages, and calls to the agent by name.*“Fixture agent”.*Sidechat reply decisions.*carried into the next addressed turn/)
      await save()
      assert.equal(nameTriggerSaves.at(-1).channelMode, 'text')
      assert.equal(nameTriggerSaves.at(-1).requireAgentName, true)
      assert.equal(nameTriggerSaves.at(-1).expectedRevision, 2)
      assert.equal(await page.getByText('Voice trigger', { exact: true }).count(), 0)
      await page.getByText('Mentions, replies, and name calls', { exact: true }).waitFor()
      await edit()
      await addressed.uncheck()
      await save()
      assert.equal(nameTriggerSaves.at(-1).requireAgentName, false)
      await page.getByText('Every message from allowed users', { exact: true }).waitFor()
      await edit()
      assert.equal(await option.count(), 0)
      await page.getByLabel('Channel format', { exact: true }).selectOption('voice')
      assert.equal(await option.isChecked(), false)
      await option.check()
      await save()
      assert.equal(nameTriggerSaves.at(-1).requireAgentName, true)
      await edit()
      assert.equal(await option.isChecked(), true)
    })
    await check('leaving voice through conversation kind also clears the option', async () => {
      await page.getByLabel('Conversation type', { exact: true }).selectOption('direct')
      assert.equal(await option.count(), 0)
      await page.getByLabel('Conversation type', { exact: true }).selectOption('group')
      await page.getByLabel('Channel format', { exact: true }).selectOption('voice')
      assert.equal(await option.isChecked(), false)
      await page.getByRole('button', { name: 'Cancel', exact: true }).click()
    })
    await check('new voice bindings start unchecked and submit explicit false', async () => {
      await page.getByRole('button', { name: 'Add binding', exact: true }).click()
      assert.equal(await option.count(), 0)
      await page.getByLabel('Display name', { exact: true }).fill('New voice room')
      await page.getByLabel('Conversation type', { exact: true }).selectOption('group')
      await page.getByLabel('Channel format', { exact: true }).selectOption('voice')
      assert.equal(await option.isChecked(), false)
      await page.getByLabel('Server ID', { exact: true }).fill('server-1')
      await page.getByLabel('Channel ID', { exact: true }).fill('new-voice')
      await page.getByLabel('Allowed speakers', { exact: true }).fill('speaker')
      await page.getByRole('button', { name: 'Create binding', exact: true }).click()
      await page.locator('#channel-binding-panel').waitFor({ state: 'hidden' })
      assert.equal(nameTriggerSaves.at(-1).requireAgentName, false)
      assert.equal(nameTriggerSaves.at(-1).expectedRevision, null)
    })
    await check('discovered voice edits preserve the trigger without asserting client topology', async () => {
      nameTriggerPlugin.bindingPresentation.discoverTopology = true
      await page.reload()
      await edit()
      assert.equal(await option.isChecked(), true)
      assert.equal(await page.getByLabel('Channel format', { exact: true }).count(), 0)
      await save()
      const saved = nameTriggerSaves.at(-1)
      assert.equal(saved.requireAgentName, true)
      assert.equal(Object.hasOwn(saved, 'channelMode'), false)
      assert.equal(Object.hasOwn(saved, 'routingMode'), false)
    })
  })

  const multiUserBinding = { ...voiceBinding, displayName: 'Team room', nativeConversationId: 'text-1', channelMode: 'text', multiUser: true }
  const multiUserBindings = [multiUserBinding]
  const multiUserSaves = []
  // The previous scenario switched its plugin to discovered topology; this one edits the format.
  const multiUserPlugin = { ...nameTriggerPlugin, bindingPresentation: { ...nameTriggerPlugin.bindingPresentation, discoverTopology: false } }
  await scenario('Multi-user channel option', 'channels', { bindingsActive: true, agents: [{ id: agentId, name: 'Fixture agent' }], providers: [provider], providerPlugins: [providerPlugin] }, (request, raw) => {
    if (request.path === '/api/channel-plugins') return { json: [multiUserPlugin] }
    if (request.path === '/api/projects' && request.method === 'GET') return { json: [] }
    if (request.path === '/api/channel-accounts') return { json: [account(accountA, 'Primary', 'authenticated', true, 3)] }
    if (request.path === '/api/channel-bindings' && request.method === 'GET') return { json: multiUserBindings }
    if (request.path === `/api/providers/${providerId}/models`) return { json: catalog }
    if (request.path.endsWith('/runtime')) return { json: { accountId: accountA, status: 'ready', botId: null, botDisplayName: 'Fixture bot', lastError: null,
      connectedAt: null, updatedAt: null, pendingInbound: 0, failedInbound: 0, queuedOutbound: 0, failedOutbound: 0,
      indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 } }
    if (request.path.endsWith('/authentication')) return { json: { accountId: accountA, authenticated: true, state: 'authenticated', displayName: null, enabled: true, revision: 3 } }
    if (multiUserBindings.some((binding) => request.path === `/api/channel-bindings/${binding.id}/voice`)) return { json: { status: 'disconnected', scopeId: null, conversationId: null, joinedAt: null,
      participants: [], mediaReady: false, mediaState: 'disconnected', canListen: false, canSpeak: false, movedFromAnotherAdministrator: false } }
    if ((request.path === `/api/channel-bindings/${bindingId}` && request.method === 'PUT')
        || (request.path === '/api/channel-bindings' && request.method === 'POST')) {
      const body = raw.postDataJSON()
      multiUserSaves.push(body)
      const id = request.method === 'POST' ? `new-binding-${multiUserSaves.length}` : bindingId
      const saved = { ...multiUserBinding, ...body, id, selectedModel: body.model, nativeScopeId: body.nativeScopeId,
        revision: (body.expectedRevision ?? 0) + 1,
        allowedUsers: body.allowedUsers.map((user, index) => ({ ...user, id: `allowed-${index}`, createdAt: stamp, updatedAt: stamp })) }
      const index = multiUserBindings.findIndex((binding) => binding.id === id)
      if (index < 0) multiUserBindings.push(saved)
      else multiUserBindings[index] = saved
      return { json: saved }
    }
    return null
  }, async ({ page, check }) => {
    const option = page.getByRole('checkbox', { name: 'Multi-user channel', exact: true })
    const summary = (value) => page.getByText(value, { exact: true }).first()
    const edit = async () => {
      await page.getByRole('complementary', { name: 'Channel bindings', exact: true }).getByRole('button', { name: /^Team room/ }).click()
      await page.getByRole('button', { name: 'Edit Team room', exact: true }).click()
    }
    const save = async () => {
      await page.getByRole('button', { name: 'Save binding', exact: true }).click()
      await page.locator('#channel-binding-panel').waitFor({ state: 'hidden' })
    }
    await check('binding details state the multi-user setting', async () => {
      await page.getByRole('complementary', { name: 'Channel bindings', exact: true }).getByRole('button', { name: /^Team room/ }).click()
      await summary('on · each message carries its sender’s name').waitFor()
    })
    await check('the editor shows the saved option with its description and saves a cleared value', async () => {
      await edit()
      assert.equal(await option.isChecked(), true)
      assert.equal(await accessibleName(option), 'Multi-user channel')
      assert.match(await page.locator('#channel-binding-multi-user-help').textContent(), /sender’s name, as “\[user: NAME\]: message”/)
      await page.getByLabel('Allowed users', { exact: true }).fill('member')
      await option.uncheck()
      await save()
      assert.equal(multiUserSaves.at(-1).multiUser, false)
      assert.equal(multiUserSaves.at(-1).expectedRevision, 1)
      await summary('off').waitFor()
      await edit()
      assert.equal(await option.isChecked(), false)
      await option.check()
      await save()
      assert.equal(multiUserSaves.at(-1).multiUser, true)
    })
    await check('memory lookups start off, are shown only for a multi-user binding, and are cleared with it', async () => {
      const lookups = page.getByRole('checkbox', { name: 'Allow memory lookups', exact: true })
      await summary('off · the agent cannot search or read its memory here').waitFor()
      await edit()
      assert.equal(await lookups.isChecked(), false)
      assert.match(await page.locator('#channel-binding-memory-lookups-help').textContent(), /not revealed to the other people in this channel/)
      await lookups.check()
      await save()
      assert.equal(multiUserSaves.at(-1).allowMemoryLookups, true)
      await summary('allowed · people here may learn what the agent remembers').waitFor()
      await edit()
      assert.equal(await lookups.isChecked(), true)
      await option.uncheck()
      assert.equal(await lookups.count(), 0)
      await save()
      assert.deepEqual([multiUserSaves.at(-1).multiUser, multiUserSaves.at(-1).allowMemoryLookups], [false, false])
      await edit()
      await option.check()
      assert.equal(await lookups.isChecked(), false)
      await save()
      assert.deepEqual([multiUserSaves.at(-1).multiUser, multiUserSaves.at(-1).allowMemoryLookups], [true, false])
    })
    await check('Sidechat saves an explicit boolean, is inactive without named replies, and clears with multi-user', async () => {
      const sidechat = page.getByRole('checkbox', { name: 'Sidechat reply decisions', exact: true })
      const named = page.getByRole('checkbox', { name: 'Require the agent to be addressed', exact: true })
      const detail = page.locator('div:has(> dt:text-is("Sidechat reply decisions")) > dd').first()
      assert.equal(await detail.textContent(), 'off')
      await edit()
      assert.equal(await named.isChecked(), false)
      assert.equal(await sidechat.count(), 0)
      await named.check()
      assert.equal(await sidechat.isChecked(), false)
      await sidechat.check()
      await save()
      assert.deepEqual([multiUserSaves.at(-1).requireAgentName, multiUserSaves.at(-1).sidechatEnabled], [true, true])
      assert.equal(await detail.textContent(), 'on')
      assert.equal(await page.locator('div:has(> dt:text-is("Responds to")) > dd').textContent(),
        'Mentions, replies, name calls, and Sidechat decisions')
      await edit()
      assert.equal(await sidechat.isChecked(), true)
      await sidechat.uncheck()
      await save()
      assert.equal(multiUserSaves.at(-1).sidechatEnabled, false)
      await edit()
      assert.equal(await sidechat.isChecked(), false)
      await sidechat.check()
      await named.uncheck()
      assert.equal(await sidechat.count(), 0)
      await save()
      assert.deepEqual([multiUserSaves.at(-1).requireAgentName, multiUserSaves.at(-1).sidechatEnabled], [false, true])
      assert.match(await detail.textContent(), /inactive/)
      await edit()
      await named.check()
      assert.equal(await sidechat.isChecked(), true)
      await option.uncheck()
      await save()
      assert.deepEqual([multiUserSaves.at(-1).multiUser, multiUserSaves.at(-1).sidechatEnabled], [false, false])
      await edit()
      await option.check()
      assert.equal(await sidechat.isChecked(), false)
      await named.uncheck()
      await save()
      assert.deepEqual([multiUserSaves.at(-1).multiUser, multiUserSaves.at(-1).sidechatEnabled], [true, false])
    })
    await check('a binding stays restricted until unticked, warns for every device even on Harness, and keeps the choice', async () => {
      const restrict = page.getByRole('checkbox', { name: 'Restrict to this node only', exact: true })
      const everyDevice = page.getByText(/run commands on every device/)
      const line = page.getByText('Harness by default; any device can be used', { exact: true })
      await edit()
      assert.equal(await restrict.isChecked(), true)
      assert.equal(await everyDevice.count(), 0)
      await restrict.uncheck()
      await everyDevice.waitFor()
      await save()
      assert.equal(multiUserSaves.at(-1).nodeRestricted, false)
      await line.waitFor()
      await edit()
      assert.equal(await restrict.isChecked(), false)
      await everyDevice.waitFor()
      await restrict.check()
      assert.equal(await everyDevice.count(), 0)
      await save()
      assert.equal(multiUserSaves.at(-1).nodeRestricted, true)
      await line.waitFor({ state: 'hidden' })
    })
    await check('the option applies to group text and voice formats alike', async () => {
      await edit()
      assert.equal(await option.isChecked(), true)
      await page.getByLabel('Channel format', { exact: true }).selectOption('voice')
      assert.equal(await option.isChecked(), true)
      await page.getByLabel('Channel format', { exact: true }).selectOption('text')
      assert.equal(await option.isChecked(), true)
    })
    await check('a direct conversation hides the option and clears it', async () => {
      await page.getByLabel('Conversation type', { exact: true }).selectOption('direct')
      assert.equal(await option.count(), 0)
      await page.getByLabel('Conversation type', { exact: true }).selectOption('group')
      assert.equal(await option.isChecked(), false)
      await page.getByRole('button', { name: 'Cancel', exact: true }).click()
    })
    await check('new bindings start unchecked; direct ones submit false', async () => {
      await page.getByRole('button', { name: 'Add binding', exact: true }).click()
      await page.getByLabel('Display name', { exact: true }).fill('New team room')
      await page.getByLabel('Conversation type', { exact: true }).selectOption('group')
      assert.equal(await option.isChecked(), false)
      await option.check()
      await page.getByLabel('Server ID', { exact: true }).fill('server-1')
      await page.getByLabel('Channel ID', { exact: true }).fill('new-team')
      await page.getByLabel('Allowed users', { exact: true }).fill('member')
      await page.getByRole('button', { name: 'Create binding', exact: true }).click()
      await page.locator('#channel-binding-panel').waitFor({ state: 'hidden' })
      assert.equal(multiUserSaves.at(-1).multiUser, true)
      assert.equal(multiUserSaves.at(-1).conversationKind, 'group')
      await page.getByRole('button', { name: 'Add binding', exact: true }).click()
      await page.getByLabel('Display name', { exact: true }).fill('Direct room')
      await page.getByLabel('Conversation type', { exact: true }).selectOption('direct')
      assert.equal(await option.count(), 0)
      await page.getByLabel('Conversation ID', { exact: true }).fill('dm-1')
      await page.getByLabel('Allowed users', { exact: true }).fill('member')
      await page.getByRole('button', { name: 'Create binding', exact: true }).click()
      await page.locator('#channel-binding-panel').waitFor({ state: 'hidden' })
      assert.equal(multiUserSaves.at(-1).multiUser, false)
      assert.equal(multiUserSaves.at(-1).conversationKind, 'direct')
    })
  })

  // The per-binding tool switches (docs/design/ssh-implementation.md section 7). The catalog is the shared fixture's six tools.
  const toolsBinding = { ...voiceBinding, displayName: 'Tools room', nativeConversationId: 'text-tools', channelMode: 'text', disabledTools: ['exec'] }
  const toolsBindings = [toolsBinding]
  const toolsSaves = []
  let toolListOutage = true
  await scenario('Binding tools', 'channels', { bindingsActive: true, agents: [{ id: agentId, name: 'Fixture agent' }], providers: [provider], providerPlugins: [providerPlugin] }, (request, raw) => {
    if (request.path === '/api/channel-bindings/tools' && toolListOutage) { toolListOutage = false; return { status: 503, json: { error: 'Tool list outage.' } } }
    if (request.path === '/api/channel-plugins') return { json: [multiUserPlugin] }
    if (request.path === '/api/projects' && request.method === 'GET') return { json: [] }
    if (request.path === '/api/channel-accounts') return { json: [account(accountA, 'Primary', 'authenticated', true, 3)] }
    if (request.path === '/api/channel-bindings' && request.method === 'GET') return { json: toolsBindings }
    if (request.path === `/api/providers/${providerId}/models`) return { json: catalog }
    if (request.path.endsWith('/runtime')) return { json: { accountId: accountA, status: 'ready', botId: null, botDisplayName: 'Fixture bot', lastError: null,
      connectedAt: null, updatedAt: null, pendingInbound: 0, failedInbound: 0, queuedOutbound: 0, failedOutbound: 0,
      indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 } }
    if (request.path.endsWith('/authentication')) return { json: { accountId: accountA, authenticated: true, state: 'authenticated', displayName: null, enabled: true, revision: 3 } }
    if ((request.path === `/api/channel-bindings/${bindingId}` && request.method === 'PUT')
        || (request.path === '/api/channel-bindings' && request.method === 'POST')) {
      const body = raw.postDataJSON()
      toolsSaves.push(body)
      const id = request.method === 'POST' ? `new-binding-${toolsSaves.length}` : bindingId
      const previous = toolsBindings.find((binding) => binding.id === id) ?? { ...toolsBinding, disabledTools: [] }
      // Omitted disabledTools keeps the binding's set, as the server does.
      const saved = { ...previous, ...body, id, selectedModel: body.model, nativeScopeId: body.nativeScopeId, revision: (body.expectedRevision ?? -1) + 1,
        allowedUsers: body.allowedUsers.map((user, index) => ({ ...user, id: `allowed-${index}`, createdAt: stamp, updatedAt: stamp })) }
      const index = toolsBindings.findIndex((binding) => binding.id === id)
      if (index < 0) toolsBindings.push(saved)
      else toolsBindings[index] = saved
      return { json: saved }
    }
    return null
  }, async ({ page, check }) => {
    const rail = page.getByRole('complementary', { name: 'Channel bindings', exact: true })
    const tools = page.locator('.channel-binding-tools')
    const summary = (value) => page.locator('.channel-binding dd', { hasText: value }).first()
    const edit = async () => {
      await rail.getByRole('button', { name: /^Tools room/ }).click()
      await page.getByRole('button', { name: 'Edit Tools room', exact: true }).click()
      await page.getByLabel('Allowed users', { exact: true }).fill('member')
    }
    const save = async (label = 'Save binding') => {
      await page.getByRole('button', { name: label, exact: true }).click()
      await page.locator('#channel-binding-panel').waitFor({ state: 'hidden' })
    }
    await check('an unread tool list says so in the editor, and the save leaves the set to the server', async () => {
      await rail.getByRole('button', { name: /^Tools room/ }).click()
      await summary('1 switched off').waitFor()
      await edit()
      await tools.getByRole('alert').filter({ hasText: 'The tool list could not be read: Tool list outage.' }).waitFor()
      assert.match(await tools.innerText(), /MCP tools are not listed here/)
      assert.equal(await tools.getByRole('checkbox').count(), 0)
      await save()
      assert.equal(Object.hasOwn(toolsSaves.at(-1), 'disabledTools'), false)
      await summary('1 switched off').waitFor()
    })
    await check('Retry loads the switches: a checked box is on, and the saved set comes back', async () => {
      await edit()
      await tools.getByRole('button', { name: 'Retry', exact: true }).click()
      await tools.getByRole('checkbox', { name: 'Run commands' }).waitFor()
      assert.equal(await tools.getByRole('checkbox').count(), 6)
      assert.equal(await tools.getByRole('checkbox', { name: 'Run commands' }).isChecked(), false)
      assert.equal(await tools.getByRole('checkbox', { name: 'SSH hosts' }).isChecked(), true)
      assert.deepEqual(await tools.locator('legend').allTextContents(), ['Tools', 'Commands', 'Files', 'Web', 'Devices'])
      await tools.getByText('5 of 6 tools on', { exact: true }).waitFor()
    })
    await check('filtering tools preserves hidden choices and hides group-wide actions', async () => {
      const filter = tools.getByRole('searchbox', { name: 'Find a tool' })
      await filter.fill('WEB_SEARCH')
      assert.equal(await tools.getByRole('checkbox').count(), 1)
      assert.equal(await tools.getByRole('button', { name: 'Switch off all Web tools' }).count(), 0)
      await filter.press('Enter')
      await filter.fill('')
      assert.equal(await tools.getByRole('checkbox').count(), 6)
      assert.equal(await tools.getByRole('checkbox', { name: 'Run commands' }).isChecked(), false)
    })
    await check('switches and group toggles save the switched-off tools in catalog order', async () => {
      await tools.getByRole('checkbox', { name: 'Run commands' }).check()
      await tools.getByRole('button', { name: 'Switch off all Web tools', exact: true }).click()
      assert.equal(await tools.getByRole('button', { name: 'Switch off all Web tools', exact: true }).isDisabled(), true)
      await tools.getByRole('checkbox', { name: 'SSH hosts' }).uncheck()
      await tools.getByText('3 of 6 tools on', { exact: true }).waitFor()
      await save()
      assert.deepEqual(toolsSaves.at(-1).disabledTools, ['web_search', 'web_fetch', 'ssh'])
      await summary('3 of 6 tools on').waitFor()
      await edit()
      assert.equal(await tools.getByRole('checkbox', { name: 'Web search' }).isChecked(), false)
      await tools.getByRole('button', { name: 'Switch on all Web tools', exact: true }).click()
      await save()
      assert.deepEqual(toolsSaves.at(-1).disabledTools, ['ssh'])
    })
    await check('a new binding starts with every tool on and sends an empty set', async () => {
      await page.getByRole('button', { name: 'Add binding', exact: true }).click()
      await tools.getByText('6 of 6 tools on', { exact: true }).waitFor()
      for (const box of await tools.getByRole('checkbox').all()) assert.equal(await box.isChecked(), true)
      await page.getByLabel('Display name', { exact: true }).fill('New tools room')
      await page.getByLabel('Server ID', { exact: true }).fill('server-1')
      await page.getByLabel('Channel ID', { exact: true }).fill('new-tools')
      await page.getByLabel('Allowed users', { exact: true }).fill('member')
      await save('Create binding')
      assert.deepEqual(toolsSaves.at(-1).disabledTools, [])
    })
  })

  const rapidBinding = { ...voiceBinding, displayName: 'Rapid room', nativeConversationId: 'voice-rapid', voiceCoalescing: true }
  const rapidBindings = [rapidBinding]
  const rapidSaves = []
  await scenario('Combine rapid voice messages option', 'channels', { bindingsActive: true, agents: [{ id: agentId, name: 'Fixture agent' }], providers: [provider], providerPlugins: [providerPlugin] }, (request, raw) => {
    if (request.path === '/api/channel-plugins') return { json: [multiUserPlugin] }
    if (request.path === '/api/projects' && request.method === 'GET') return { json: [] }
    if (request.path === '/api/channel-accounts') return { json: [account(accountA, 'Primary', 'authenticated', true, 3)] }
    if (request.path === '/api/channel-bindings' && request.method === 'GET') return { json: rapidBindings }
    if (request.path === `/api/providers/${providerId}/models`) return { json: catalog }
    if (request.path.endsWith('/runtime')) return { json: { accountId: accountA, status: 'ready', botId: null, botDisplayName: 'Fixture bot', lastError: null,
      connectedAt: null, updatedAt: null, pendingInbound: 0, failedInbound: 0, queuedOutbound: 0, failedOutbound: 0,
      indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 } }
    if (request.path.endsWith('/authentication')) return { json: { accountId: accountA, authenticated: true, state: 'authenticated', displayName: null, enabled: true, revision: 3 } }
    if (rapidBindings.some((binding) => request.path === `/api/channel-bindings/${binding.id}/voice`)) return { json: { status: 'disconnected', scopeId: null, conversationId: null, joinedAt: null,
      participants: [], mediaReady: false, mediaState: 'disconnected', canListen: false, canSpeak: false, movedFromAnotherAdministrator: false } }
    const rapidEdited = rapidBindings.find((binding) => request.path === `/api/channel-bindings/${binding.id}`)
    if ((rapidEdited && request.method === 'PUT')
        || (request.path === '/api/channel-bindings' && request.method === 'POST')) {
      const body = raw.postDataJSON()
      rapidSaves.push(body)
      const id = request.method === 'POST' ? `rapid-binding-${rapidSaves.length}` : rapidEdited.id
      const saved = { ...(rapidEdited ?? rapidBinding), ...body, id, selectedModel: body.model, nativeScopeId: body.nativeScopeId,
        revision: (body.expectedRevision ?? 0) + 1,
        allowedUsers: body.allowedUsers.map((user, index) => ({ ...user, id: `allowed-${index}`, createdAt: stamp, updatedAt: stamp })) }
      const index = rapidBindings.findIndex((binding) => binding.id === id)
      if (index < 0) rapidBindings.push(saved)
      else rapidBindings[index] = saved
      return { json: saved }
    }
    return null
  }, async ({ page, check }) => {
    const option = page.getByRole('checkbox', { name: 'Combine rapid voice messages', exact: true })
    const summary = (value) => page.getByText(value, { exact: true }).first()
    const edit = async () => {
      await page.getByRole('complementary', { name: 'Channel bindings', exact: true }).getByRole('button', { name: /^Rapid room/ }).click()
      await page.getByRole('button', { name: 'Edit Rapid room', exact: true }).click()
    }
    const save = async () => {
      await page.getByRole('button', { name: 'Save binding', exact: true }).click()
      await page.locator('#channel-binding-panel').waitFor({ state: 'hidden' })
    }
    await check('voice binding details state whether rapid messages are combined', async () => {
      await page.getByRole('complementary', { name: 'Channel bindings', exact: true }).getByRole('button', { name: /^Rapid room/ }).click()
      await page.getByText('Rapid voice messages', { exact: true }).waitFor()
      await summary('combined into one reply').waitFor()
    })
    await check('the editor shows the saved option with its description and saves a cleared value', async () => {
      await edit()
      assert.equal(await option.isChecked(), true)
      assert.equal(await accessibleName(option), 'Combine rapid voice messages')
      assert.match(await page.locator('#channel-binding-voice-coalescing-help').textContent(),
        /in quick succession, before it starts answering.*one reply/)
      await page.getByLabel('Allowed speakers', { exact: true }).fill('speaker')
      await option.uncheck()
      await save()
      assert.equal(rapidSaves.at(-1).voiceCoalescing, false)
      assert.equal(rapidSaves.at(-1).expectedRevision, 1)
      await summary('answered one by one').waitFor()
      await edit()
      assert.equal(await option.isChecked(), false)
      await option.check()
      await save()
      assert.equal(rapidSaves.at(-1).voiceCoalescing, true)
    })
    await check('a text format hides the option, its status and submits false', async () => {
      await edit()
      await page.getByLabel('Channel format', { exact: true }).selectOption('text')
      assert.equal(await option.count(), 0)
      await page.getByLabel('Allowed users', { exact: true }).fill('member')
      await save()
      assert.equal(rapidSaves.at(-1).channelMode, 'text')
      assert.equal(rapidSaves.at(-1).voiceCoalescing, false)
      assert.equal(await page.getByText('Rapid voice messages', { exact: true }).count(), 0)
      await edit()
      await page.getByLabel('Channel format', { exact: true }).selectOption('voice')
      assert.equal(await option.isChecked(), true)
      await page.getByRole('button', { name: 'Cancel', exact: true }).click()
    })
    await check('new voice bindings start checked and submit true', async () => {
      await page.getByRole('button', { name: 'Add binding', exact: true }).click()
      assert.equal(await option.count(), 0)
      await page.getByLabel('Display name', { exact: true }).fill('New rapid room')
      await page.getByLabel('Conversation type', { exact: true }).selectOption('group')
      await page.getByLabel('Channel format', { exact: true }).selectOption('voice')
      assert.equal(await option.isChecked(), true)
      await page.getByLabel('Server ID', { exact: true }).fill('server-1')
      await page.getByLabel('Channel ID', { exact: true }).fill('new-rapid')
      await page.getByLabel('Allowed speakers', { exact: true }).fill('speaker')
      await page.getByRole('button', { name: 'Create binding', exact: true }).click()
      await page.locator('#channel-binding-panel').waitFor({ state: 'hidden' })
      assert.equal(rapidSaves.at(-1).voiceCoalescing, true)
      assert.equal(rapidSaves.at(-1).channelMode, 'voice')
      assert.equal(rapidSaves.at(-1).expectedRevision, null)
    })
    await check('discovered topology: a typed channel ID leaves the option to the server, a discovered voice edit submits it', async () => {
      // The adapter, not the draft, decides the format: an explicit false would turn the option off for a typed
      // voice channel ID although the user never saw it (the server's default is on for a binding that is or becomes voice).
      multiUserPlugin.bindingPresentation.discoverTopology = true
      await page.reload()
      await page.getByRole('button', { name: 'Add binding', exact: true }).click()
      await page.getByLabel('Display name', { exact: true }).fill('Typed room')
      await page.getByLabel('Conversation type', { exact: true }).selectOption('group')
      assert.equal(await option.count(), 0)
      await page.getByLabel('Server ID', { exact: true }).fill('server-1')
      await page.getByLabel('Channel ID', { exact: true }).fill('typed-voice')
      await page.getByLabel('Allowed users', { exact: true }).fill('speaker')
      await page.getByRole('button', { name: 'Create binding', exact: true }).click()
      await page.locator('#channel-binding-panel').waitFor({ state: 'hidden' })
      const typed = rapidSaves.at(-1)
      assert.equal(typed.nativeConversationId, 'typed-voice')
      assert.equal(Object.hasOwn(typed, 'channelMode'), false)
      assert.equal(Object.hasOwn(typed, 'voiceCoalescing'), false)
      await page.getByRole('complementary', { name: 'Channel bindings', exact: true }).getByRole('button', { name: /^New rapid room/ }).click()
      await page.getByRole('button', { name: 'Edit New rapid room', exact: true }).click()
      assert.equal(await option.isChecked(), true)
      await option.uncheck()
      await save()
      assert.equal(rapidSaves.at(-1).voiceCoalescing, false)
      assert.equal(Object.hasOwn(rapidSaves.at(-1), 'channelMode'), false)
    })
    await check('discovered topology: retyping a voice binding\'s channel ID leaves its voice-only options to the server', async () => {
      // The typed channel may be a text channel, which refuses voice options; the server keeps or defaults them.
      await page.getByRole('complementary', { name: 'Channel bindings', exact: true }).getByRole('button', { name: /^New rapid room/ }).click()
      await page.getByRole('button', { name: 'Edit New rapid room', exact: true }).click()
      await page.getByLabel('Channel ID', { exact: true }).fill('typed-text')
      await save()
      const retyped = rapidSaves.at(-1)
      assert.equal(retyped.nativeConversationId, 'typed-text')
      assert.equal(Object.hasOwn(retyped, 'voiceCoalescing'), false)
      // The name requirement is a server channel's setting in either format, so it is sent as the form showed it.
      assert.equal(typeof retyped.requireAgentName, 'boolean')
      assert.equal(Object.hasOwn(retyped, 'channelMode'), false)
      assert.equal(retyped.projectId, null)
    })
  })

  // A voice binding's stop words: listed in its details, edited as a list (add, remove), validated with the server's messages.
  const stopBinding = { ...voiceBinding, displayName: 'Stop room', nativeConversationId: 'voice-stop' }
  const stopBindings = [stopBinding]
  const stopSaves = []
  // The editor's own channel format (the previous scenario left the adapter discovering it).
  const discoveredBefore = multiUserPlugin.bindingPresentation.discoverTopology
  multiUserPlugin.bindingPresentation.discoverTopology = false
  await scenario('Voice stop words', 'channels', { bindingsActive: true, agents: [{ id: agentId, name: 'Fixture agent' }], providers: [provider], providerPlugins: [providerPlugin] }, (request, raw) => {
    if (request.path === '/api/channel-plugins') return { json: [multiUserPlugin] }
    if (request.path === '/api/projects' && request.method === 'GET') return { json: [] }
    if (request.path === '/api/channel-accounts') return { json: [account(accountA, 'Primary', 'authenticated', true, 3)] }
    if (request.path === '/api/channel-bindings' && request.method === 'GET') return { json: stopBindings }
    if (request.path === `/api/providers/${providerId}/models`) return { json: catalog }
    if (request.path.endsWith('/runtime')) return { json: { accountId: accountA, status: 'ready', botId: null, botDisplayName: 'Fixture bot', lastError: null,
      connectedAt: null, updatedAt: null, pendingInbound: 0, failedInbound: 0, queuedOutbound: 0, failedOutbound: 0,
      indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 } }
    if (request.path.endsWith('/authentication')) return { json: { accountId: accountA, authenticated: true, state: 'authenticated', displayName: null, enabled: true, revision: 3 } }
    if (stopBindings.some((binding) => request.path === `/api/channel-bindings/${binding.id}/voice`)) return { json: { status: 'disconnected', scopeId: null, conversationId: null, joinedAt: null,
      participants: [], mediaReady: false, mediaState: 'disconnected', canListen: false, canSpeak: false, movedFromAnotherAdministrator: false } }
    const edited = stopBindings.find((binding) => request.path === `/api/channel-bindings/${binding.id}`)
    if ((edited && request.method === 'PUT') || (request.path === '/api/channel-bindings' && request.method === 'POST')) {
      const body = raw.postDataJSON()
      stopSaves.push(body)
      const id = request.method === 'POST' ? `stop-binding-${stopSaves.length}` : edited.id
      const saved = { ...(edited ?? stopBinding), ...body, id, selectedModel: body.model, revision: (body.expectedRevision ?? 0) + 1,
        voiceStopPhrases: body.channelMode === 'voice' ? body.voiceStopPhrases ?? (edited ?? stopBinding).voiceStopPhrases : [],
        allowedUsers: body.allowedUsers.map((user, index) => ({ ...user, id: `allowed-${index}`, createdAt: stamp, updatedAt: stamp })) }
      const index = stopBindings.findIndex((binding) => binding.id === id)
      if (index < 0) stopBindings.push(saved)
      else stopBindings[index] = saved
      return { json: saved }
    }
    return null
  }, async ({ page, check }) => {
    const entry = (number) => page.getByLabel(`Stop word ${number}`, { exact: true })
    const edit = async () => {
      await page.getByRole('complementary', { name: 'Channel bindings', exact: true }).getByRole('button', { name: /^Stop room/ }).click()
      await page.getByRole('button', { name: 'Edit Stop room', exact: true }).click()
    }
    const save = async () => {
      await page.getByRole('button', { name: 'Save binding', exact: true }).click()
      await page.locator('#channel-binding-panel').waitFor({ state: 'hidden' })
    }
    await check('voice binding details list the stop words', async () => {
      await page.getByRole('complementary', { name: 'Channel bindings', exact: true }).getByRole('button', { name: /^Stop room/ }).click()
      await page.getByText('Stop words', { exact: true }).waitFor()
      await page.getByText('“stop”', { exact: true }).waitFor()
    })
    await check('the editor shows the default with its help, adds, removes and saves a normalized list', async () => {
      await edit()
      assert.equal(await entry(1).inputValue(), 'stop')
      assert.equal(await entry(2).count(), 0)
      assert.equal(await page.getByRole('button', { name: 'Remove stop word 1', exact: true }).isDisabled(), true)
      const help = await page.getByRole('group', { name: 'Stop words', exact: true }).locator('small').textContent()
      assert.match(help, /Saying “Fixture agent” with one of these stops everything the bot is playing.*The default is “stop”.*up to 4 words.*followed by one of “it”, “that”, “now”, “please”, “talking” or “playing”, so “keep” would also stop on “keep playing”/)
      await page.getByLabel('Allowed speakers', { exact: true }).fill('speaker')
      await page.getByRole('button', { name: 'Add stop word', exact: true }).click()
      await entry(2).fill('Cancel')
      await page.getByRole('button', { name: 'Add stop word', exact: true }).click()
      await entry(3).fill('  Be   QUIET ')
      await page.getByRole('button', { name: 'Remove stop word 1', exact: true }).click()
      assert.equal(await entry(1).inputValue(), 'Cancel')
      await save()
      assert.deepEqual(stopSaves.at(-1).voiceStopPhrases, ['cancel', 'be quiet'])
      await page.getByText('“cancel”, “be quiet”', { exact: true }).waitFor()
      await edit()
      assert.equal(await entry(1).inputValue(), 'cancel')
      assert.equal(await entry(2).inputValue(), 'be quiet')
    })
    await check('an invalid entry is refused with the server\'s message and nothing is saved', async () => {
      const saves = stopSaves.length
      for (const [value, message] of [['stop!', 'Stop word 2 may contain only letters, digits, apostrophes and spaces.'],
        ['please', 'Stop word 2 needs a word other than hey, ok, okay, please, it, that, now, talking and playing.'],
        ['fixture agent stop', 'Stop word 2 must not contain the agent’s name.'],
        ['one two three four five', 'Stop word 2 must be at most 4 words.'], ['', 'Stop word 2 is empty.']]) {
        await entry(2).fill(value)
        await page.getByRole('button', { name: 'Save binding', exact: true }).click()
        await page.getByText(message, { exact: true }).waitFor()
      }
      assert.equal(stopSaves.length, saves)
      await page.getByRole('button', { name: 'Remove stop word 2', exact: true }).click()
      await save()
      assert.deepEqual(stopSaves.at(-1).voiceStopPhrases, ['cancel'])
    })
    await check('a text binding has no stop words and does not submit them', async () => {
      await edit()
      await page.getByLabel('Channel format', { exact: true }).selectOption('text')
      assert.equal(await entry(1).count(), 0)
      await page.getByLabel('Allowed users', { exact: true }).fill('member')
      await save()
      assert.equal(Object.hasOwn(stopSaves.at(-1), 'voiceStopPhrases'), false)
      assert.equal(await page.getByText('Stop words', { exact: true }).count(), 0)
    })
  })
  multiUserPlugin.bindingPresentation.discoverTopology = discoveredBefore

  // Switching away from an edited binding draft asks first (Discard unsaved changes?); a clean one switches at once.
  const draftBindings = [{ ...voiceBinding, displayName: 'Existing room' }]
  await scenario('Binding draft discard confirmation', 'channels', { bindingsActive: true, agents: [{ id: agentId, name: 'Fixture agent' }], providers: [provider], providerPlugins: [providerPlugin] }, (request) => {
    if (request.path === '/api/channel-plugins') return { json: [multiUserPlugin] }
    if (request.path === '/api/projects' && request.method === 'GET') return { json: [] }
    if (request.path === '/api/channel-accounts') return { json: [account(accountA, 'Primary', 'authenticated', true, 3), account(accountB, 'Secondary', 'authenticated', true, 1)] }
    if (request.path === '/api/channel-bindings' && request.method === 'GET') return { json: draftBindings }
    if (request.path === `/api/providers/${providerId}/models`) return { json: catalog }
    const runtime = /^\/api\/channel-accounts\/([^/]+)\/runtime$/.exec(request.path)
    if (runtime) return { json: { accountId: runtime[1], status: 'ready', botId: null, botDisplayName: 'Fixture bot', lastError: null,
      connectedAt: null, updatedAt: null, pendingInbound: 0, failedInbound: 0, queuedOutbound: 0, failedOutbound: 0,
      indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 } }
    const authentication = /^\/api\/channel-accounts\/([^/]+)\/authentication$/.exec(request.path)
    if (authentication) return { json: { accountId: authentication[1], authenticated: true, state: 'authenticated', displayName: null, enabled: true,
      revision: authentication[1] === accountA ? 3 : 1 } }
    if (request.path === `/api/channel-bindings/${bindingId}/voice`) return { json: { status: 'disconnected', scopeId: null, conversationId: null, joinedAt: null,
      participants: [], mediaReady: false, mediaState: 'disconnected', canListen: false, canSpeak: false, movedFromAnotherAdministrator: false } }
    return null
  }, async ({ page, check }) => {
    const prompt = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
    const surface = (name) => page.getByRole('navigation', { name: 'Fixture channel surface' }).getByRole('button', { name, exact: true }).click()
    const accountCard = (name) => page.getByRole('complementary', { name: 'Channel accounts' }).getByRole('button', { name: new RegExp(`^${name}`) })
    const displayName = page.getByLabel('Display name', { exact: true })
    await check('a clean binding editor switches account without asking', async () => {
      await page.getByRole('button', { name: 'Add binding', exact: true }).click()
      await displayName.waitFor()
      await surface('Channel account settings')
      await accountCard('Secondary').click()
      assert.equal(await prompt.count(), 0)
      assert.equal(await accountCard('Secondary').getAttribute('aria-current'), 'true')
    })
    await check('an edited binding draft asks; Keep editing keeps the account and the draft', async () => {
      await surface('Channel bindings')
      await page.getByRole('button', { name: 'Add binding', exact: true }).click()
      // Returning to the bindings surface follows the selected binding's account (Primary).
      assert.equal(await page.getByLabel('Channel account', { exact: true }).inputValue(), accountA)
      await displayName.fill('Draft room')
      await surface('Channel account settings')
      await accountCard('Secondary').click()
      await prompt.waitFor()
      assert.equal(await page.evaluate(() => document.activeElement?.textContent), 'Keep editing')
      await prompt.getByRole('button', { name: 'Keep editing', exact: true }).click()
      await prompt.waitFor({ state: 'detached' })
      assert.equal(await accountCard('Primary').getAttribute('aria-current'), 'true')
      await surface('Channel bindings')
      assert.equal(await displayName.inputValue(), 'Draft room')
      assert.equal(await page.getByLabel('Channel account', { exact: true }).inputValue(), accountA)
      // Selecting a binding row and choosing another account in the form ask the same way.
      await page.getByRole('complementary', { name: 'Channel bindings', exact: true }).getByRole('button', { name: /^Existing room/ }).click()
      await prompt.waitFor()
      await prompt.getByRole('button', { name: 'Keep editing', exact: true }).click()
      await prompt.waitFor({ state: 'detached' })
      await page.getByLabel('Channel account', { exact: true }).selectOption(accountB)
      await prompt.waitFor()
      await page.keyboard.press('Escape')
      await prompt.waitFor({ state: 'detached' })
      assert.equal(await page.getByLabel('Channel account', { exact: true }).inputValue(), accountA)
      assert.equal(await displayName.inputValue(), 'Draft room')
      assert.equal(await page.locator('#channel-binding-panel').isVisible(), true)
    })
    await check('Discard switches the account and drops the draft', async () => {
      await surface('Channel account settings')
      await accountCard('Secondary').click()
      await prompt.getByRole('button', { name: 'Discard', exact: true }).click()
      await prompt.waitFor({ state: 'detached' })
      assert.equal(await accountCard('Secondary').getAttribute('aria-current'), 'true')
      await surface('Channel bindings')
      assert.equal(await page.locator('#channel-binding-panel').isVisible(), false)
      await page.getByRole('button', { name: 'Add binding', exact: true }).click()
      assert.equal(await prompt.count(), 0)
      assert.equal(await displayName.inputValue(), '')
    })
  })

  const modelCatalog = (request) => {
    return { ...catalog, models: ['fixture-model', 'secondary/model'].map(id => ({ ...catalog.models[0], id,
      displayName: id, isDefault: id === 'fixture-model',
      supportedReasoningEfforts: id === 'secondary/model' ? ['low', 'high'] : null,
      defaultReasoningEffort: id === 'secondary/model' ? 'low' : null })) }
  }
  let bindingOutage = true
  await scenario('Channel selected-model thinking', 'channels', { bindingsActive: true, agents: [{ id: agentId, name: 'Fixture agent' }], providers: [provider], providerPlugins: [providerPlugin] }, (request) => {
    if (request.path === '/api/channel-plugins') return { json: [channelPlugin] }
    if (request.path === '/api/projects' && request.method === 'GET') return { json: [] }
    if (request.path === '/api/channel-accounts') return { json: [account(accountA, 'Primary', 'authenticated', true, 3)] }
    if (request.path === '/api/channel-bindings') return { json: [{ ...voiceBinding, channelMode: 'text', displayName: 'Model binding' }] }
    if (request.path === `/api/providers/${providerId}/models`) return bindingOutage ? { status: 503, json: { error: 'Model list failed' } } : { json: modelCatalog(request) }
    if (request.path.endsWith('/runtime')) return { json: { accountId: accountA, status: 'ready', botId: null, botDisplayName: 'Fixture bot', lastError: null,
      connectedAt: null, updatedAt: null, pendingInbound: 0, failedInbound: 0, queuedOutbound: 0, failedOutbound: 0,
      indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 } }
    if (request.path.endsWith('/authentication')) return { json: { accountId: accountA, authenticated: true, state: 'authenticated', displayName: null, enabled: true, revision: 3 } }
    return null
  }, async ({ page, requests, check }) => {
    await check('changing a binding model queries its thinking capabilities', async () => {
      const selected = page.getByRole('complementary', { name: 'Channel bindings', exact: true }).getByRole('button', { name: /^Model binding/ })
      await selected.click()
      assert.equal(await selected.getAttribute('aria-current'), 'true')
      await page.getByRole('button', { name: 'Edit Model binding', exact: true }).click()
      await page.locator('#channel-binding-name').fill('Unfinished name')
      await page.getByRole('button', { name: 'Back to editor' }).click()
      assert.equal(await page.locator('#channel-binding-name').inputValue(), 'Unfinished name')
      await page.locator('#channel-binding-provider-error').filter({ hasText: 'Model list failed' }).waitFor()
      bindingOutage = false
      await page.getByRole('button', { name: 'Retry models' }).click()
      const model = page.getByLabel('Model', { exact: true }), thinking = page.getByLabel('Thinking', { exact: true })
      await page.waitForFunction(() => !document.querySelector('[aria-label="Model"]').disabled)
      assert.equal(await thinking.isDisabled(), true)
      assert.equal(await page.locator('#channel-binding-name').inputValue(), 'Unfinished name')
      await model.selectOption('secondary/model')
      await page.waitForFunction(() => !document.querySelector('[aria-label="Thinking"]').disabled)
      assert.equal(new URLSearchParams(requests.filter(request => request.path.endsWith('/models')).at(-1).search).get('model'), 'secondary/model')
      assert.equal(await thinking.inputValue(), '')
      await thinking.selectOption('high')
      assert.equal(await thinking.inputValue(), 'high')
      await model.selectOption('fixture-model')
      await page.waitForFunction(() => !document.querySelector('[aria-label="Model"]').disabled
        && document.querySelector('[aria-label="Thinking"]').disabled)
      assert.equal(new URLSearchParams(requests.filter(request => request.path.endsWith('/models')).at(-1).search).get('model'), 'fixture-model')
    })
  })
  await scenario('Cron selected-model thinking', 'cron', { agent: { id: agentId, name: 'Fixture agent' }, providers: [provider], providerPlugins: [providerPlugin] }, (request) => {
    if (request.path === `/api/agents/${agentId}/cron-jobs`) return { json: [] }
    if (request.path === `/api/providers/${providerId}/models`) return { json: modelCatalog(request) }
    return null
  }, async ({ page, requests, check }) => {
    await check('changing a scheduled-job model queries its thinking capabilities', async () => {
      await page.getByRole('button', { name: /Add cron job/ }).click()
      await page.waitForFunction(() => !document.querySelector('#cron-model').disabled)
      assert.equal(await page.locator('#cron-thinking').isDisabled(), true)
      await page.locator('#cron-model').selectOption('secondary/model')
      await page.waitForFunction(() => !document.querySelector('#cron-thinking').disabled)
      assert.equal(new URLSearchParams(requests.filter(request => request.path.endsWith('/models')).at(-1).search).get('model'), 'secondary/model')
      assert.equal(await page.locator('#cron-thinking').inputValue(), '')
      await page.locator('#cron-thinking').selectOption('high')
      assert.equal(await page.locator('#cron-thinking').inputValue(), 'high')
      await page.locator('#cron-model').selectOption('fixture-model')
      await page.waitForFunction(() => !document.querySelector('#cron-model').disabled && document.querySelector('#cron-thinking').disabled)
      assert.equal(new URLSearchParams(requests.filter(request => request.path.endsWith('/models')).at(-1).search).get('model'), 'fixture-model')
    })
  })

  const cronState = { jobsHeld: hold(), catalogHeld: null }
  await scenario('Cron jobs', 'cron', { agent: { id: agentId, name: 'Fixture agent' }, providers: [provider], providerPlugins: [providerPlugin] }, async (request) => {
    if (request.path === `/api/agents/${agentId}/cron-jobs`) { await cronState.jobsHeld.promise; return { json: [] } }
    if (request.path === `/api/providers/${providerId}/models`) {
      if (cronState.catalogHeld) await cronState.catalogHeld.promise
      return { json: catalog }
    }
    return null
  }, async ({ page, check }) => {
    await check('initial loading is announced by one live region', async () => {
      await page.getByText('Loading cron jobs…').first().waitFor()
      assert.equal(await page.getByRole('status').filter({ hasText: 'Loading cron jobs…' }).count(), 1)
      cronState.jobsHeld.release()
      await page.getByText('No cron jobs yet.', { exact: true }).waitFor()
    })
    await check('the job count badge reads as a complete phrase', async () => {
      assert.match(await page.getByRole('complementary', { name: 'Cron jobs' }).ariaSnapshot(), /0 cron jobs/)
    })
    cronState.catalogHeld = hold()
    await check('a pristine form and a loading model catalog are not reported as invalid', async () => {
      try {
        await page.getByRole('button', { name: /Add cron job/ }).click()
        await page.getByText('Loading provider models…', { exact: true }).waitFor()
        assert.notEqual(await page.locator('#cron-prompt').getAttribute('aria-invalid'), 'true')
        assert.notEqual(await page.locator('#cron-provider').getAttribute('aria-invalid'), 'true')
        assert.equal(await page.locator('.field-error').count(), 0)
      } finally { cronState.catalogHeld.release(); cronState.catalogHeld = null }
      await page.waitForFunction(() => !document.querySelector('#cron-model').disabled)
      assert.equal(await page.locator('.field-error').count(), 0)
    })
    await check('a save attempt reports and focuses the empty prompt', async () => {
      await page.getByRole('button', { name: 'Save job', exact: true }).click()
      await page.locator('#cron-prompt-error').filter({ hasText: 'Prompt is required.' }).waitFor()
      assert.equal(await page.locator('#cron-prompt').getAttribute('aria-invalid'), 'true')
      await page.waitForFunction(() => document.activeElement?.id === 'cron-prompt')
    })
    await check('option checkboxes are named by their titles and described by their help', async () => {
      const isolated = page.getByRole('checkbox', { name: 'Isolated', exact: true })
      assert.equal(await isolated.count(), 1)
      assert.match(await isolated.evaluate((element) => document.getElementById(element.getAttribute('aria-describedby'))?.textContent ?? ''), /fresh model context/)
      assert.equal(await page.getByRole('checkbox', { name: 'One-shot', exact: true }).count(), 1)
    })
  })

  let outage = true
  await scenario('Cron jobs with an unavailable model catalog', 'cron', { agent: { id: agentId, name: 'Fixture agent' }, providers: [provider], providerPlugins: [providerPlugin] }, (request) => {
    if (request.path === `/api/agents/${agentId}/cron-jobs`) return { json: [] }
    if (request.path === `/api/providers/${providerId}/models`) return outage ? { status: 503, json: { error: 'Catalog fixture outage' } } : { json: catalog }
    return null
  }, async ({ page, check }) => {
    await check('a model catalog failure is shown once, at the provider fields', async () => {
      await page.getByText('No cron jobs yet.', { exact: true }).waitFor()
      await page.getByRole('button', { name: /Add cron job/ }).click()
      await page.locator('#cron-provider-error').filter({ hasText: 'Catalog fixture outage' }).waitFor()
      assert.equal(await page.locator('.workspace-feedback.error').count(), 0)
      assert.equal(await page.locator('#cron-provider').getAttribute('aria-invalid'), 'true')
      assert.notEqual(await page.locator('#cron-thinking').getAttribute('aria-invalid'), 'true')
      await page.locator('#cron-prompt').fill('Keep this draft')
      outage = false
      await page.getByRole('button', { name: 'Retry models' }).click()
      await page.waitForFunction(() => !document.querySelector('#cron-model').disabled)
      assert.equal(await page.locator('#cron-prompt').inputValue(), 'Keep this draft')
    })
  })

  // A saved job's runs: when it runs next (in the viewer's time zone, named), a run on request, its transcript, and
  // the states in which nothing will run (provider on hold, a one-shot already admitted).
  const cronJob = (n, overrides = {}) => ({ id: `33333333-3333-4333-8333-33333333330${n}`, ownerUserId: 'fixture-user-id', agentId, prompt: `Scheduled prompt ${n}`,
    intervalSeconds: 86_400, maxRunDurationSeconds: 3_600, isolated: false, oneShot: false, nextRunAt: '2026-10-02T16:00:00Z', pending: false, revision: 3,
    createdAt: stamp, updatedAt: stamp, providerId, providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, lastRun: null,
    conversationId: `44444444-4444-4444-8444-44444444440${n}`, held: null, oneShotAdmitted: false, ...overrides })
  const cronRun = (status, overrides = {}) => ({ id: '55555555-5555-4555-8555-555555555501', status, createdAt: '2026-10-01T16:00:00Z', startedAt: '2026-10-01T16:00:02Z',
    completedAt: status === 'succeeded' || status === 'failed' ? '2026-10-01T16:03:00Z' : null, error: status === 'failed' ? 'Provider call failed.' : null,
    scheduledFor: '2026-10-01T16:00:00Z', cancellationRequestedAt: null, timedOutAt: null, ...overrides })
  const cronRuns = { jobs: [cronJob(1, { lastRun: cronRun('succeeded') }), cronJob(2), cronJob(3, { held: 'provider', lastRun: cronRun('failed') }),
    cronJob(4, { oneShot: true, oneShotAdmitted: true, lastRun: cronRun('succeeded') }),
    cronJob(5, { localTime: '09:00', weekdays: 31, deliverToOrigin: true, origin: { kind: 'conversation', title: 'Planning', available: true }, instanceTimeZone: 'America/Phoenix',
      lastRun: cronRun('succeeded', { delivery: 'delivered', deliveryDetail: 'Shown in the conversation that created this job.', deliveredAt: '2026-10-01T16:03:02Z' }) })], posts: [],
    channels: [{ id: '88888888-8888-4888-8888-888888888801', displayName: 'Ops room', channelName: 'ops', thread: false, memoryLookupsBlocked: true, unavailable: null },
      { id: '88888888-8888-4888-8888-888888888802', displayName: 'Ideas', channelName: 'ideas', thread: false, memoryLookupsBlocked: false,
        unavailable: 'This is a forum, where every message needs a post of its own; results go only to a text channel or thread.' }] }
  const cronRunList = [
    { id: '55555555-5555-4555-8555-555555555503', status: 'succeeded', scheduledFor: '2026-10-01T16:00:00Z', startedAt: '2026-10-01T16:00:02Z', completedAt: '2026-10-01T16:03:00Z', error: null, timedOut: false,
      delivery: 'delivered', deliveryDetail: 'Shown in the conversation that created this job.', deliveredAt: '2026-10-01T16:03:02Z' },
    { id: '55555555-5555-4555-8555-555555555502', status: 'succeeded', scheduledFor: '2026-09-30T16:00:00Z', startedAt: '2026-09-30T16:00:02Z', completedAt: '2026-09-30T16:01:00Z', error: null, timedOut: false,
      delivery: 'nothing', deliveryDetail: 'The run had nothing to report.', deliveredAt: '2026-09-30T16:01:02Z' },
    { id: '55555555-5555-4555-8555-555555555501', status: 'failed', scheduledFor: '2026-09-29T16:00:00Z', startedAt: '2026-09-29T16:00:02Z', completedAt: '2026-09-29T16:00:09Z', error: 'Provider call failed.', timedOut: false,
      delivery: 'unavailable', deliveryDetail: 'The channel message was not sent. The reply was older than the reply age limit.', deliveredAt: '2026-09-29T16:00:10Z' }]
  const cronConversation = cronRuns.jobs[0].conversationId
  const cronRunId = cronRuns.jobs[0].lastRun.id
  const cronSnapshot = { conversationId: cronConversation, agentId, messages: [
    { id: '66666666-6666-4666-8666-666666666601', conversationId: cronConversation, runId: cronRunId, runSequence: 0, role: 'user', content: 'Scheduled prompt 1', createdAt: '2026-10-01T16:00:00Z' },
    { id: '66666666-6666-4666-8666-666666666602', conversationId: cronConversation, runId: cronRunId, runSequence: 1, role: 'assistant', content: 'The nightly build is green.', createdAt: '2026-10-01T16:03:00Z' }],
  runs: [{ id: cronRunId, ownerUserId: 'fixture-user', conversationId: cronConversation, status: 'succeeded', createdAt: '2026-10-01T16:00:00Z',
    startedAt: '2026-10-01T16:00:02Z', completedAt: '2026-10-01T16:03:00Z', error: null, promptTokens: null, completionTokens: null, totalTokens: null,
    cachedPromptTokens: null, cacheWritePromptTokens: null, providerId, providerName: 'Fixture provider', providerModel: 'fixture-model', providerReasoningEffort: null }],
  reasoningMessages: [], toolExecutions: [], execJobs: [], interactiveSessions: [], compactions: [], taskLedger: null, maintenanceFailures: [] }
  // A run that ended by asking the user (ask_user): the job conversation's pending question, which only Run history shows.
  const cronQuestionTool = { id: '77777777-7777-4777-8777-777777777701', ownerUserId: 'fixture-user', agentId, conversationId: cronConversation, runId: cronRunId,
    sequence: 1, runSequence: 1, providerCallId: 'call-ask', providerTurnId: null, providerToolName: 'ask_user', command: 'ask_user', status: 'succeeded',
    stdout: '', stderr: '', error: null, exitCode: 0, requestedAt: '2026-10-01T16:02:00Z', startedAt: '2026-10-01T16:02:00Z', completedAt: '2026-10-01T16:02:01Z',
    questions: [{ id: 'question-cron', prompt: 'The build is red. Open an issue?', allowMultiple: false, allowCustomResponse: true,
      choices: [{ id: 'yes', label: 'Open an issue', description: null }, { id: 'no', label: 'Leave it', description: null }] }] }
  const cronQuestionSnapshot = { ...cronSnapshot, toolExecutions: [cronQuestionTool],
    messages: [cronSnapshot.messages[0], { ...cronSnapshot.messages[1], runSequence: 2, content: 'The build is red. Open an issue?' }] }
  const cronRunsRoutes = async (request, raw) => {
    if (request.path === `/api/agents/${agentId}/cron-jobs`) return { json: cronRuns.jobs }
    if (request.path === `/api/agents/${agentId}/cron-delivery-channels`) return { json: { items: cronRuns.channels } }
    if (request.path === `/api/conversations/${cronConversation}/pending-question`) {
      return { json: { questions: cronRuns.question ? [cronRuns.question] : [] } }
    }
    if (request.method === 'DELETE' && request.path === `/api/conversations/${cronConversation}/pending-question/${cronQuestionTool.id}`) {
      cronRuns.posts.push('dismissed'); cronRuns.question = null
      return { status: 204, body: '' }
    }
    if (request.method === 'POST' && request.path === `/api/conversations/${cronConversation}/queue`) {
      const body = raw.postDataJSON()
      cronRuns.posts.push(body)
      if (cronRuns.refuseAnswer) { cronRuns.refuseAnswer = false; return { status: 409, json: { error: 'The job is busy; try again.' } } }
      cronRuns.question = null
      return { status: 202, json: {} }
    }
    if (request.path === `/api/providers/${providerId}/models`) return { json: catalog }
    if (/^\/api\/conversations\/[^/]+\/pending-question$/.test(request.path)) return { json: { questions: [] } }
    if (/^\/api\/cron-jobs\/[^/]+\/runs$/.test(request.path)) return { json: { items: request.path.includes(cronRuns.jobs[4]?.id) ? cronRunList : [] } }
    if (request.method === 'POST' && /\/(pause|resume)$/.test(request.path)) {
      cronRuns.posts.push(request.path)
      const job = cronRuns.jobs.find((item) => request.path.includes(item.id))
      job.pausedAt = request.path.endsWith('/pause') ? '2026-10-01T18:00:00Z' : null
      return { status: 204, body: '' }
    }
    if (request.method === 'POST' && request.path.endsWith('/run')) {
      cronRuns.posts.push(request.path)
      const job = cronRuns.jobs.find((item) => request.path.includes(item.id))
      job.pending = true
      await cronRuns.runGate
      return { status: 204, body: '' }
    }
    if (request.method === 'PUT' && request.path.startsWith('/api/cron-jobs/')) {
      const body = raw.postDataJSON(), job = cronRuns.jobs.find((item) => request.path.endsWith(item.id))
      cronRuns.posts.push(body)
      Object.assign(job, { revision: job.revision + 1, ...(body.nextRunAt ? { nextRunAt: body.nextRunAt } : {}),
        ...(body.schedule === 'calendar' ? { localTime: body.localTime, weekdays: body.weekdays } : { localTime: null, weekdays: null }),
        ...(typeof body.deliverToOrigin === 'boolean' ? { deliverToOrigin: body.deliverToOrigin } : {}),
        ...('deliveryBindingId' in body ? { deliveryBinding: body.deliveryBindingId
          ? (({ memoryLookupsBlocked, ...names }) => ({ ...names, unavailable: null }))(cronRuns.channels.find((item) => item.id === body.deliveryBindingId)) : null } : {}) })
      return { json: job }
    }
    return null
  }
  // An agent's heartbeat is listed with its jobs, read-only: the agent's settings are the only place that changes it.
  const heartbeatJob = cronJob(6, { kind: 'heartbeat', prompt: 'Look at the build server.', intervalSeconds: 1_800, maxRunDurationSeconds: 600, isolated: true, activeFrom: '08:00', activeUntil: '22:00',
    activeDays: 31, pausedByFailures: false, instanceTimeZone: null, lastRun: cronRun('succeeded', { delivery: 'nothing', deliveryDetail: 'The run had nothing to report.', deliveredAt: '2026-10-01T16:03:02Z' }) })
  await scenario('Cron heartbeat', 'cron', { agent: { id: agentId, name: 'Fixture agent' }, providers: [provider], providerPlugins: [providerPlugin] }, (request) =>
    request.path === `/api/agents/${agentId}/cron-jobs` ? { json: [cronJob(1), heartbeatJob] }
      : request.path === `/api/providers/${providerId}/models` ? { json: catalog } : null,
  async ({ page, check, shot }) => {
    const row = page.getByRole('complementary', { name: 'Cron jobs' }).getByRole('button', { name: /^Heartbeat/ })
    await check('it is named, with its hours, and opens without any control that changes it', async () => {
      await row.waitFor()
      assert.match(await row.locator('small').last().textContent(), /^Every 30m, Weekdays, 8:00\sAM to 10:00\sPM · next /)
      await row.click()
      await page.getByRole('heading', { name: 'Heartbeat', exact: true }).waitFor()
      const detail = page.locator('.cron-editor-body')
      assert.match(await detail.textContent(), /Look at the build server\./)
      assert.equal(await detail.locator('input, select, textarea').count(), 0)
      for (const name of [/Save/, /Run now/, /Pause/, /Delete/]) assert.equal(await page.getByRole('button', { name }).count(), 0, String(name))
      await page.getByRole('button', { name: 'Open agent settings', exact: true }).waitFor()
      await shot('cron-heartbeat')
    })
    await check('an ordinary job opens in the editor after it', async () => {
      await page.getByRole('complementary', { name: 'Cron jobs' }).getByRole('button', { name: /Scheduled prompt 1/ }).click()
      await page.waitForFunction(() => document.querySelector('#cron-prompt')?.value === 'Scheduled prompt 1')
    })
  })
  await scenario('Cron job runs', 'cron', { agent: { id: agentId, name: 'Fixture agent' }, providers: [provider], providerPlugins: [providerPlugin] }, cronRunsRoutes,
    async ({ page, check, shot }) => {
      const rail = page.getByRole('complementary', { name: 'Cron jobs' })
      const row = (n) => rail.getByRole('button', { name: new RegExp(`Scheduled prompt ${n}`) })
      const localTime = (value) => page.evaluate((instant) => new Date(instant).toLocaleString(undefined,
        { year: 'numeric', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit', timeZoneName: 'short' }), value)
      await check('each job says when it runs next, or why nothing will run', async () => {
        await row(1).waitFor()
        const lines = (n) => row(n).locator('small').allTextContents()
        const next = await page.evaluate(() => new Date('2026-10-02T16:00:00Z').toLocaleString(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }))
        assert.deepEqual(await lines(1), ['Last run succeeded', `Every day · next ${next} · continuous`])
        assert.deepEqual(await lines(2), ['Awaiting first run', `Every day · next ${next} · continuous`])
        assert.deepEqual(await lines(3), ['On hold: provider unavailable', 'Every day · continuous'])
        assert.deepEqual(await lines(4), ['Last run succeeded', 'One-shot · no further runs · continuous'])
        // Nothing a row says is cut off.
        assert.deepEqual(await rail.locator('.cron-job-row small').evaluateAll((items) => items.filter((item) => item.scrollWidth > item.clientWidth).map((item) => item.textContent)), [])
        await shot('cron-desktop-list')
      })
      await check('job search matches prompt and current status without editing any schedule', async () => {
        const search = rail.getByRole('searchbox', { name: 'Find a job' })
        await search.fill(' Prompt 2 ')
        await row(2).waitFor()
        assert.equal(await rail.locator('.cron-job-row').count(), 1)
        await search.fill('ON HOLD')
        await row(3).waitFor()
        assert.equal(await rail.locator('.cron-job-row').count(), 1)
        await search.fill('no such job')
        await rail.getByText('No jobs match this search.').waitFor()
        assert.equal(await rail.locator('.cron-job-row').count(), 0)
        await search.fill('')
        await row(1).waitFor()
        assert.equal(await rail.locator('.cron-job-row').count(), cronRuns.jobs.length)
        assert.equal(cronRuns.posts.length, 0)
      })
      await check('the next run is shown in the browser\'s time zone with the zone named', async () => {
        await row(1).click()
        const meta = `Next run ${await localTime('2026-10-02T16:00:00Z')}`
        await page.getByText(meta, { exact: true }).waitFor()
        assert.match(meta, /\d{1,2}:\d{2}.* \S+$/)
        await page.getByText(`Scheduled ${await localTime('2026-10-01T16:00:00Z')}`, { exact: true }).waitFor()
        await shot('cron-desktop-editor')
      })
      await check('Run history shows the job\'s transcript read-only and returns to the schedule', async () => {
        await page.getByRole('button', { name: 'Run history', exact: true }).click()
        const banner = page.getByRole('region', { name: 'Run history' })
        await banner.waitFor()
        await page.waitForFunction((conversationId) => window.__streams.emit('conversation-state', conversationId) === 1, cronSnapshot)
          .catch(async () => { throw new Error('no stream for the job conversation') })
        const transcript = page.getByRole('region', { name: 'Scheduled job transcript' })
        await transcript.getByText('The nightly build is green.').waitFor()
        assert.match(await banner.textContent(), /Run history:\s*Scheduled prompt 1Finished/)
        assert.equal(await page.locator('#cron-prompt').count(), 0)
        assert.equal(await page.locator('textarea').count(), 0)
        await shot('cron-desktop-history')
        // Keyboard: the banner takes the focus the opening button lost, and Back returns it to that button.
        assert.equal(await page.evaluate(() => document.activeElement?.getAttribute('aria-label')), 'Run history')
        await page.keyboard.press('Tab')
        assert.equal(await page.evaluate(() => document.activeElement?.textContent), 'Back to schedule')
        await page.keyboard.press('Enter')
        assert.equal(await page.locator('#cron-prompt').inputValue(), 'Scheduled prompt 1')
        await page.waitForFunction(() => document.activeElement?.id === 'cron-run-history')
      })
      await check('Run now requests one run, says so, and waits for it instead of offering another', async () => {
        const gate = Promise.withResolvers()
        cronRuns.runGate = gate.promise
        try {
          await page.getByRole('button', { name: 'Run now', exact: true }).click()
          await page.getByRole('button', { name: 'Requesting run…' }).waitFor()
          assert.equal(await page.getByRole('button', { name: 'Delete cron job', exact: true }).isDisabled(), true)
          assert.equal(await page.getByRole('button', { name: 'Save job', exact: true }).isDisabled(), true)
        } finally { gate.resolve() }
        await page.getByRole('status').filter({ hasText: 'Run requested. It starts within a few seconds; the schedule is unchanged.' }).waitFor()
        assert.deepEqual(cronRuns.posts, [`/api/cron-jobs/${cronRuns.jobs[0].id}/run`])
        await page.getByText(/· one occurrence waiting$/).waitFor()
        assert.equal(await page.getByRole('button', { name: 'Run now', exact: true }).isDisabled(), true)
        assert.match(await row(1).textContent(), /One run waiting/)
      })
      await check('a job that has not run offers Run now and no history; a changed next run is saved as an instant', async () => {
        await row(2).click()
        await page.getByText('This job has not run yet.', { exact: true }).waitFor()
        assert.equal(await page.getByRole('button', { name: 'Run history', exact: true }).count(), 0)
        assert.equal(await page.getByRole('button', { name: 'Run now', exact: true }).isEnabled(), true)
        const field = page.getByLabel('Next run')
        const shown = await page.evaluate(() => { const d = new Date('2026-10-02T16:00:00Z'); const p = (n) => String(n).padStart(2, '0')
          return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}T${p(d.getHours())}:${p(d.getMinutes())}` })
        assert.equal(await field.inputValue(), shown)
        await field.fill('2020-01-01T09:00')
        await page.getByText('Next run must be in the future.', { exact: true }).waitFor()
        const next = await page.evaluate(() => { const d = new Date(Date.now() + 3 * 86_400_000); d.setHours(9, 0, 0, 0); const p = (n) => String(n).padStart(2, '0')
          return { local: `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}T09:00`, instant: d.toISOString() } })
        await field.fill(next.local)
        await page.waitForFunction(() => !document.querySelector('#cron-model').disabled)
        cronRuns.posts.length = 0
        await page.getByRole('button', { name: 'Save job', exact: true }).click()
        await page.getByRole('status').filter({ hasText: 'Scheduled job updated.' }).waitFor()
        assert.equal(cronRuns.posts[0].nextRunAt, next.instant)
        await page.getByText(`Next run ${await localTime(next.instant)}`, { exact: true }).waitFor()
      })
      await check('an unchanged next run is not sent, so an edit keeps the schedule', async () => {
        cronRuns.posts.length = 0
        await page.locator('#cron-prompt').fill('Scheduled prompt 2, revised')
        await page.getByRole('button', { name: 'Save job', exact: true }).click()
        await page.getByRole('status').filter({ hasText: 'Scheduled job updated.' }).waitFor()
        assert.equal('nextRunAt' in cronRuns.posts[0], false)
      })
      await check('a question the job asked is answered from its run history, and a refused answer can be sent again', async () => {
        cronRuns.question = cronQuestionTool
        cronRuns.posts.length = 0
        await row(1).click()
        await page.getByRole('button', { name: 'Run history', exact: true }).click()
        await page.getByRole('region', { name: 'Run history' }).waitFor()
        await page.waitForFunction((snapshot) => window.__streams.emit('conversation-state', snapshot) === 1, cronQuestionSnapshot)
        await page.getByRole('region', { name: 'Scheduled job transcript' }).getByRole('article', { name: /^Question from / }).getByText('Waiting for your answer below').waitFor()
        const card = page.getByRole('region', { name: /^Question from / })
        const choice = card.getByRole('radio', { name: /Open an issue/ })
        await card.getByRole('status').filter({ hasText: 'Waiting for your answer' }).waitFor()
        await shot('cron-desktop-question')
        cronRuns.refuseAnswer = true
        await choice.check()
        await card.getByRole('button', { name: 'Send answer', exact: true }).click()
        await page.getByRole('alert').filter({ hasText: 'The job is busy; try again.' }).waitFor()
        await card.getByRole('status').filter({ hasText: 'Waiting for your answer' }).waitFor()
        // The choice is still made.
        assert.equal(await choice.isChecked(), true)
        await card.getByRole('button', { name: 'Send answer', exact: true }).click()
        await card.waitFor({ state: 'detached' })
        assert.equal(cronRuns.posts.length, 2)
        assert.deepEqual([cronRuns.posts[1].answerToQuestionId, typeof cronRuns.posts[1].requestId, cronRuns.posts[1].content],
          [cronQuestionTool.id, 'string', 'Open an issue'])
        // The same answer again is the same request: if only the response was lost, the server finds the first one.
        assert.equal(cronRuns.posts[0].requestId, cronRuns.posts[1].requestId)
        assert.equal(await page.getByRole('alert').count(), 0)
        await page.getByRole('button', { name: 'Back to schedule', exact: true }).click()
      })
      await check('a job on hold says why and cannot be run; an admitted one-shot has no next run', async () => {
        await row(3).click()
        await page.getByText(/^On hold until its provider is available · scheduled /).waitFor()
        assert.deepEqual(await rail.locator('.cron-job-row[aria-current="true"] strong').allTextContents(), ['Scheduled prompt 3'])
        const run = page.getByRole('button', { name: 'Run now', exact: true })
        assert.equal(await run.isDisabled(), true)
        assert.match(await run.evaluate((element) => document.getElementById(element.getAttribute('aria-describedby'))?.textContent ?? ''), /provider is disabled or no longer used for chat/)
        await shot('cron-desktop-held')
        await row(4).click()
        await page.getByText('No further runs: a one-shot job is removed 3 days after it finishes', { exact: true }).waitFor()
        assert.equal(await page.getByRole('button', { name: 'Run now', exact: true }).isDisabled(), true)
        assert.equal(await page.getByLabel('Next run').isDisabled(), true)
      })
      await check('a calendar job shows its time of day and days, where its results go, and what became of the last one', async () => {
        const next = await page.evaluate(() => new Date('2026-10-02T16:00:00Z').toLocaleString(undefined, { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }))
        assert.deepEqual(await row(5).locator('small').allTextContents(), ['Last run succeeded', `Weekdays at 9:00 AM · next ${next} · continuous`])
        await row(5).click()
        assert.equal(await page.getByRole('radio', { name: 'At a time of day' }).isChecked(), true)
        assert.equal(await page.locator('#cron-local-time').inputValue(), '09:00')
        assert.match(await page.locator('#cron-local-time-help').textContent(), /The instance’s time zone \(America\/Phoenix\), where the agent reads its clock/)
        const days = page.getByRole('group', { name: 'Days' })
        assert.deepEqual(await days.getByRole('checkbox').evaluateAll((boxes) => boxes.map((box) => `${box.getAttribute('aria-label')}:${box.checked}`)),
          ['Monday:true', 'Tuesday:true', 'Wednesday:true', 'Thursday:true', 'Friday:true', 'Saturday:false', 'Sunday:false'])
        // A calendar sets its own next run: there is no cadence and no Next run field.
        assert.equal(await page.getByLabel('Next run').count(), 0)
        assert.equal(await page.getByRole('group', { name: 'Run every' }).count(), 0)
        const destination = page.getByLabel('Deliver results to')
        assert.equal(await destination.inputValue(), 'origin')
        assert.deepEqual(await destination.locator('option').allTextContents(),
          ['Nowhere (Run history only)', 'Where it was created: the conversation “Planning”', 'Ops room (#ops)', 'Ideas (#ideas) (not available)'])
        // A binding that cannot take results is listed, unselectable, with why, so it is never just missing.
        assert.equal(await destination.locator('option', { hasText: 'Ideas' }).evaluate((option) => option.disabled), true)
        await page.locator('#cron-destination-not-offered').filter({ hasText: 'Ideas (#ideas): This is a forum, where every message needs a post of its own' }).waitFor()
        await page.locator('.cron-delivery').filter({ hasText: 'Results: the conversation “Planning”' }).waitFor()
        await page.locator('.cron-delivery').filter({ hasText: 'Shown in the conversation that created this job.' }).waitFor()
        await shot('cron-desktop-calendar')
      })
      await check('days are chosen with the keyboard; no day is an error; the save sends the calendar and the delivery choice', async () => {
        await page.getByRole('radio', { name: 'Every so often' }).check()
        await page.locator('#cron-cadence-days').fill('0')
        await page.locator('#cron-cadence-error').waitFor()
        await page.getByRole('radio', { name: 'At a time of day' }).check()
        const days = page.getByRole('group', { name: 'Days' })
        for (const day of ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday']) { await days.getByRole('checkbox', { name: day }).focus(); await page.keyboard.press('Space') }
        await page.getByText('Choose at least one day.', { exact: true }).waitFor()
        await page.waitForFunction(() => !document.querySelector('#cron-model').disabled)
        cronRuns.posts.length = 0
        await page.getByRole('button', { name: 'Save job', exact: true }).click()
        await page.getByRole('alert').filter({ hasText: 'Choose at least one day.' }).waitFor()
        await page.waitForFunction(() => document.activeElement?.closest('.cron-weekdays[aria-invalid="true"]') !== null)
        assert.deepEqual(cronRuns.posts, [])
        await days.getByRole('button', { name: 'Every day', exact: true }).click()
        await page.locator('#cron-local-time').fill('18:30')
        // A channel of the agent takes the results instead; its help says the runs lose memory lookups there.
        await page.getByLabel('Deliver results to').selectOption({ label: 'Ops room (#ops)' })
        assert.match(await page.locator('#cron-destination-help').textContent(), /does not allow memory lookups, so this job’s runs cannot look up the agent’s memory either/)
        await page.getByRole('button', { name: 'Save job', exact: true }).click()
        await page.getByRole('status').filter({ hasText: 'Scheduled job updated.' }).waitFor()
        assert.equal(cronRuns.posts[0].intervalSeconds, cronRuns.jobs[4].intervalSeconds, 'calendar retains the saved interval')
        assert.deepEqual([cronRuns.posts[0].schedule, cronRuns.posts[0].localTime, cronRuns.posts[0].weekdays, cronRuns.posts[0].deliverToOrigin,
          cronRuns.posts[0].deliveryBindingId, 'nextRunAt' in cronRuns.posts[0]], ['calendar', '18:30', 127, false, cronRuns.channels[0].id, false])
        await page.locator('.cron-delivery').filter({ hasText: 'Results: the channel Ops room (#ops)' }).waitFor()
        assert.match(await row(5).textContent(), /Every day at 6:30 PM/)
      })
      await check('Pause stops the schedule and says so; Resume starts it again', async () => {
        cronRuns.posts.length = 0
        await page.getByRole('button', { name: 'Pause', exact: true }).click()
        await page.getByRole('status').filter({ hasText: 'Job paused. Nothing runs until it is resumed; a run in progress finishes.' }).waitFor()
        assert.deepEqual(cronRuns.posts, [`/api/cron-jobs/${cronRuns.jobs[4].id}/pause`])
        await page.getByText('Paused: no runs until it is resumed', { exact: true }).waitFor()
        assert.deepEqual(await row(5).locator('small').allTextContents(), ['Paused', 'Every day at 6:30 PM · continuous'])
        assert.equal(await page.getByRole('button', { name: 'Run now', exact: true }).isDisabled(), true)
        const resume = page.getByRole('button', { name: 'Resume', exact: true })
        assert.equal(await resume.getAttribute('aria-pressed'), 'true')
        await shot('cron-desktop-paused')
        await resume.click()
        await page.getByRole('status').filter({ hasText: 'Job resumed. Runs missed while it was paused are skipped.' }).waitFor()
        assert.equal(await page.getByRole('button', { name: 'Pause', exact: true }).getAttribute('aria-pressed'), 'false')
        assert.equal(cronRuns.posts[1], `/api/cron-jobs/${cronRuns.jobs[4].id}/resume`)
      })
      await check('Run history lists each run with where its result went, or why it went nowhere', async () => {
        Object.assign(cronRuns.jobs[4], { deliverToOrigin: true, deliveryBinding: null })
        await page.getByRole('button', { name: 'Run history', exact: true }).click()
        const runs = page.getByRole('list', { name: 'Runs, newest first' })
        await runs.waitFor()
        assert.deepEqual(await runs.getByRole('listitem').locator('small').allTextContents(), [
          'Shown in the conversation that created this job.',
          'Not delivered: the run had nothing to report.',
          'Provider call failed. · Could not be delivered: the channel message was not sent. The reply was older than the reply age limit.'])
        await shot('cron-desktop-run-list')
        await page.getByRole('button', { name: 'Back to schedule', exact: true }).click()
      })
      await check('a new job chooses between a cadence and a time of day; a time of day needs no next run', async () => {
        await page.getByRole('button', { name: /Add cron job/ }).click()
        assert.equal(await page.getByRole('radio', { name: 'Every so often' }).isChecked(), true)
        // A new job has no place it was created: its results stay in Run history unless one of the agent's channels is chosen.
        assert.equal(await page.getByLabel('Deliver results to').inputValue(), 'none')
        assert.deepEqual(await page.getByLabel('Deliver results to').locator('option').allTextContents(), ['Nowhere (Run history only)', 'Ops room (#ops)', 'Ideas (#ideas) (not available)'])
        await page.getByText('Every run stays in Run history; nothing is posted anywhere.', { exact: true }).waitFor()
        await page.getByRole('radio', { name: 'At a time of day' }).check()
        assert.equal(await page.locator('#cron-local-time').inputValue(), '09:00')
        assert.equal(await page.getByLabel('Next run').count(), 0)
        await page.getByRole('radio', { name: 'Every so often' }).check()
        assert.equal(await page.getByLabel('Next run').count(), 1)
      })
    }, { eventStreams: true })
  // Unsaved edits: a switch inside the view asks first; leaving the view or the agent keeps the draft for the return.
  const otherAgentId = '11111111-1111-4111-8111-111111111112'
  cronRuns.jobs = [cronJob(1, { lastRun: cronRun('succeeded') }), cronJob(2)]
  for (const discard of [false, true]) {
    let heldList = null
    await scenario(`Cron phone pending restore ${discard ? 'discard' : 'keep'}`, 'cron-host',
      { agent: { id: agentId, name: 'Fixture agent' }, providers: [provider], providerPlugins: [providerPlugin] },
      async (request, raw) => {
        if (heldList && request.path.endsWith('/cron-jobs')) await heldList.promise
        return cronRunsRoutes(request, raw)
      }, async ({ page, check }) => {
        await check('a direct Add while checking an edit asks before replacing it and respects the choice', async () => {
          await page.getByRole('button', { name: /Scheduled prompt 1/ }).click()
          const prompt = page.locator('#cron-prompt')
          await prompt.fill('Existing changes')
          await page.getByRole('button', { name: 'Leave Cron' }).click()
          heldList = hold()
          await page.getByRole('button', { name: 'Return to add a job' }).click()
          const modal = page.locator('dialog[open]')
          await modal.waitFor({ state: 'attached' })
          assert.deepEqual(await modal.evaluate(element => ({
            modal: element.matches(':modal'), visible: element.getClientRects().length > 0,
            hiddenPane: element.closest('.workspace-pane')?.checkVisibility() === false,
          })), { modal: true, visible: true, hiddenPane: false })
          const dialog = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
          await dialog.getByRole('button', { name: discard ? 'Discard' : 'Keep editing', exact: true }).click()
          if (discard) await prompt.fill('New schedule')
          heldList.release()
          await page.waitForFunction(() => document.querySelector('[data-view="cron"] .cron-job-row') !== null)
          await prompt.waitFor()
          assert.equal(await prompt.inputValue(), discard ? 'New schedule' : 'Existing changes')
          assert.equal(await page.locator('[data-view="cron"]').getAttribute('data-pane'), 'content')
        })
      }, { viewport: { width: 390, height: 844 } })
  }
  await scenario('Cron unsaved edits', 'cron-host', { agent: { id: agentId, name: 'Fixture agent' }, otherAgent: { id: otherAgentId, name: 'Other agent' },
    providers: [provider], providerPlugins: [providerPlugin] }, async (request, raw) => request.path === `/api/agents/${otherAgentId}/cron-jobs` ? { json: [] } : cronRunsRoutes(request, raw),
    async ({ page, check }) => {
      const rail = page.getByRole('complementary', { name: 'Cron jobs' })
      const row = (n) => rail.getByRole('button', { name: new RegExp(`Scheduled prompt ${n}`) })
      const dialog = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      const kept = page.getByRole('status').filter({ hasText: 'Your unsaved changes were kept while you were away.' })
      await check('choosing another job or Add cron job with unsaved edits asks first; Keep editing changes nothing', async () => {
        await row(1).click()
        await row(2).click()
        assert.equal(await dialog.count(), 0, 'a clean editor switches at once')
        await page.locator('#cron-prompt').fill('Half-written change')
        await row(1).click()
        await dialog.waitFor()
        await dialog.getByRole('button', { name: 'Keep editing', exact: true }).click()
        assert.equal(await page.locator('#cron-prompt').inputValue(), 'Half-written change')
        assert.equal(await row(2).getAttribute('aria-current'), 'true')
        await page.getByRole('button', { name: /Add cron job/ }).click()
        await dialog.waitFor()
        await page.keyboard.press('Escape')
        assert.equal(await page.locator('#cron-prompt').inputValue(), 'Half-written change')
        await row(1).click()
        await dialog.getByRole('button', { name: 'Discard', exact: true }).click()
        assert.equal(await page.locator('#cron-prompt').inputValue(), 'Scheduled prompt 1')
      })
      await check('an unsaved edit survives leaving the Cron view and returns with a notice', async () => {
        await page.locator('#cron-prompt').fill('Edited before leaving')
        await page.getByLabel('Days').first().fill('2')
        await page.getByRole('button', { name: 'Leave Cron', exact: true }).click()
        assert.equal(await page.locator('#cron-prompt').count(), 0)
        await page.getByRole('button', { name: 'Return to Cron', exact: true }).click()
        await kept.waitFor()
        assert.equal(await page.locator('#cron-prompt').inputValue(), 'Edited before leaving')
        assert.equal(await page.getByLabel('Days').first().inputValue(), '2')
        assert.equal(await row(1).getAttribute('aria-current'), 'true')
        // It is still an unsaved draft: switching away asks, and saving sends it against the revision it was based on.
        await row(2).click()
        await dialog.getByRole('button', { name: 'Keep editing', exact: true }).click()
        await page.waitForFunction(() => !document.querySelector('#cron-model').disabled)
        cronRuns.posts.length = 0
        await page.getByRole('button', { name: 'Save job', exact: true }).click()
        await page.getByRole('status').filter({ hasText: 'Scheduled job updated.' }).waitFor()
        assert.deepEqual([cronRuns.posts[0].prompt, cronRuns.posts[0].intervalSeconds, cronRuns.posts[0].expectedRevision], ['Edited before leaving', 172_800, 3])
        await row(2).click()
        assert.equal(await dialog.count(), 0, 'a saved editor is clean again')
      })
      await check('a new job\'s draft survives a change of agent and is not offered to the other agent', async () => {
        await page.getByRole('button', { name: /Add cron job/ }).click()
        await page.locator('#cron-prompt').fill('A new job, not saved yet')
        await page.getByRole('button', { name: 'Switch agent', exact: true }).click()
        await page.getByText('No cron jobs yet.', { exact: true }).waitFor()
        assert.equal(await page.locator('#cron-prompt').count(), 0)
        await page.getByRole('button', { name: 'Switch agent', exact: true }).click()
        await kept.waitFor()
        assert.equal(await page.locator('#cron-prompt').inputValue(), 'A new job, not saved yet')
        assert.match(await page.getByRole('heading', { name: 'Add cron job' }).textContent(), /Add cron job/)
      })
      await check('an edit whose job changed meanwhile is not restored over the newer job, and says so', async () => {
        await row(1).click()
        await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Discard', exact: true }).click()
        await page.locator('#cron-prompt').fill('Based on an old revision')
        await page.getByRole('button', { name: 'Leave Cron', exact: true }).click()
        cronRuns.jobs[0].revision += 1
        await page.getByRole('button', { name: 'Return to Cron', exact: true }).click()
        await page.getByRole('status').filter({ hasText: 'This job changed while you were away, so your unsaved edits to it were not restored.' }).waitFor()
        assert.equal(await page.locator('#cron-prompt').count(), 0)
      })
    })
  cronRuns.jobs = [cronJob(1, { lastRun: cronRun('succeeded') }), cronJob(3, { held: 'provider', lastRun: cronRun('failed') }),
    cronJob(6, { localTime: '09:00', weekdays: 31, deliverToOrigin: true, origin: { kind: 'channel', title: 'Build room', available: false }, instanceTimeZone: 'America/Phoenix',
      lastRun: cronRun('succeeded', { delivery: 'unavailable', deliveryDetail: 'The channel that created this job is disabled, removed or bound elsewhere.', deliveredAt: '2026-10-01T16:03:02Z' }) })]
  await scenario('Cron job runs at phone width', 'cron', { agent: { id: agentId, name: 'Fixture agent' }, providers: [provider], providerPlugins: [providerPlugin] }, cronRunsRoutes,
    async ({ page, check, shot }) => {
      await check('the editor, its run controls and the run history fit a phone without sideways scrolling', async () => {
        // A phone shows one pane: with no job chosen it is the job list, and choosing a job shows the editor.
        const rail = page.getByRole('complementary', { name: 'Cron jobs' })
        await rail.getByRole('button', { name: /Scheduled prompt 1/ }).waitFor()
        await shot('cron-phone-list')
        await rail.getByRole('button', { name: /Scheduled prompt 1/ }).click()
        await page.getByRole('button', { name: 'Run now', exact: true }).scrollIntoViewIfNeeded()
        await shot('cron-phone-editor')
        const overflow = () => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
        assert.equal(await overflow(), 0)
        await page.getByRole('button', { name: 'Run history', exact: true }).click()
        await page.getByRole('region', { name: 'Run history' }).waitFor()
        await page.waitForFunction((conversationId) => window.__streams.emit('conversation-state', conversationId) === 1, cronSnapshot)
        await page.getByText('The nightly build is green.').waitFor()
        await shot('cron-phone-history')
        assert.equal(await overflow(), 0)
      })
      await check('a calendar job with an unreachable channel fits a phone: days, Pause, and why results stay in Run history', async () => {
        const overflow = () => page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
        await page.getByRole('button', { name: 'Back to schedule', exact: true }).click()
        await page.getByRole('button', { name: 'Cron jobs', exact: true }).click()
        await page.getByRole('complementary', { name: 'Cron jobs' }).getByRole('button', { name: /Scheduled prompt 6/ }).click()
        await page.getByRole('button', { name: 'Pause', exact: true }).scrollIntoViewIfNeeded()
        assert.equal(await overflow(), 0)
        const days = page.getByRole('group', { name: 'Days' })
        await days.scrollIntoViewIfNeeded()
        assert.equal(await days.getByRole('checkbox').count(), 7)
        // Every day toggle is inside the viewport's width.
        assert.deepEqual(await days.getByRole('checkbox').evaluateAll((boxes) => boxes.filter((box) => box.getBoundingClientRect().right > window.innerWidth).length), 0)
        await shot('cron-phone-calendar')
        await page.getByText('That channel can no longer be reached', { exact: false }).scrollIntoViewIfNeeded()
        const destination = page.getByLabel('Deliver results to')
        await destination.waitFor()
        assert.equal(await destination.inputValue(), 'origin')
        assert.equal(await destination.locator('option:checked').textContent(), 'Where it was created: the channel “Build room” (unreachable)')
        assert.deepEqual(await destination.evaluate((select) => select.getBoundingClientRect().right <= window.innerWidth), true)
        await page.getByText(/^Could not be delivered: the channel that created this job is disabled/).first().waitFor()
        await shot('cron-phone-results')
        assert.equal(await overflow(), 0)
      })
    }, { eventStreams: true, viewport: { width: 390, height: 844 } })

  const sourceId = '77777777-7777-4777-8777-777777777777'
  await scenario('Memory index panel', 'memory-index', { agentId }, (request) => request.path === `/api/agents/${agentId}/memory-index/retry`
    ? { status: 409, json: { error: 'Selected messages can no longer be retried.' } }
    : request.path === `/api/agents/${agentId}/memory-index`
    ? { json: { pending: 0, running: 0, retrying: 0, quarantined: 1, maxAttempts: 8, failures: [{ sourceMessageId: sourceId, attempts: 1,
      historicalAttempts: 1, failureKind: 'permanent', errorCode: 'invalid_input', error: 'Fixture extraction failed', updatedAt: stamp }] } } : null,
  async ({ page, check }) => {
    await check('the refresh button name is its visible text', async () => {
      const button = page.getByRole('button', { name: /Refresh/ })
      assert.equal(await accessibleName(button), (await button.textContent()).trim())
    })
    await check('a failure is worded, a single attempt is singular, and an unnamed source falls back to its id', async () => {
      await page.getByText(/Fixture extraction failed/).waitFor()
      assert.equal((await page.getByText(/Fixture extraction failed/).textContent()).trim(),
        'the message could not be prepared for embedding: Fixture extraction failed 1 failed attempt.')
      await page.getByRole('list', { name: 'Messages that need attention' }).getByText(sourceId).waitFor()
    })
    await check('Select all selects every listed message and enables the retry', async () => {
      const retry = page.getByRole('button', { name: /^Retry selected/ })
      assert.equal(await retry.isDisabled(), true)
      await page.getByRole('checkbox', { name: 'Select all 1 shown' }).check()
      assert.equal(await page.getByRole('list', { name: 'Messages that need attention' }).getByRole('checkbox').isChecked(), true)
      assert.equal((await retry.textContent()).trim(), 'Retry selected (1)')
      assert.equal(await retry.isEnabled(), true)
    })
    await check('the retry refusal stays visible after reloading the index', async () => {
      const reread = page.waitForResponse(response => new URL(response.url()).pathname === `/api/agents/${agentId}/memory-index`)
      await page.getByRole('button', { name: /^Retry selected/ }).click()
      await reread
      await page.getByRole('button', { name: 'Refresh', exact: true }).waitFor()
      await page.getByRole('alert').filter({ hasText: 'Selected messages can no longer be retried.' }).waitFor()
    })
  })

  const skillId = '88888888-8888-4888-8888-888888888888', laterSkillId = '99999999-9999-4999-8999-999999999999'
  const skillState = { mode: 'shadow', putHeld: null, mineResponse: { queued: 2 }, laterStatus: 'shadow' }
  await scenario('Skill Library', 'skill-library', {}, async (request, raw) => {
    if (request.path === '/api/skills/settings') {
      if (request.method === 'PUT') { if (skillState.putHeld) await skillState.putHeld.promise; skillState.mode = raw.postDataJSON().mode }
      return { json: { mode: skillState.mode } }
    }
    if (request.path === '/api/skills/mining') return { json: { pending: 0, completed: 0, failed: 0, stale: 0, calls: 1, promptTokens: null, completionTokens: null, unknownUsageCalls: 1,
      lastFailure: 'invalid_response:invalid_schema; stage=review; path=$; reason=missing_field' } }
    if (request.path === '/api/skills/mine') return { json: skillState.mineResponse }
    if (request.path === '/api/skills/outcomes') return { json: { skills: [], report: { days: 30, missesByCause: {}, usesByTrigger: {}, usesByTriage: {},
      lifecycle: {}, recurrences: {}, usageReviews: {}, providerCallsAdded: 0 } } }
    // The tab (origin) is not a filter here: these are the learned skills.
    if (request.path === '/api/skills') return { json: request.search.replace(/[?&]origin=(user|learned)/, '')
      ? { skills: [{ id: laterSkillId, title: 'Later procedure', status: skillState.laterStatus, revision: 1,
        retirementReason: skillState.laterStatus === 'retired' ? 'operator' : null, originAgentId: null, originAgentName: null }],
        hasMore: false, nextCursor: null }
      : { skills: [{ id: skillId, title: 'Fixture procedure', status: 'shadow', revision: 1, retirementReason: null, originAgentId: agentId, originAgentName: 'Fixture agent' }],
        hasMore: true, nextCursor: skillId } }
    if (request.path === `/api/skills/${laterSkillId}/retire`) { skillState.laterStatus = 'retired'; return { status: 204 } }
    if (request.path === `/api/skills/${skillId}` && request.method !== 'GET') return null
    if (request.path === `/api/skills/${skillId}`) return { json: { id: skillId, revision: 1, status: 'shadow', body: 'FIXTURE_SKILL_BODY', validation: 'evidence_reviewed',
      originAgentId: agentId, originAgentName: 'Fixture agent' } }
    return null
  }, async ({ page, requests, check }) => {
    const select = page.getByLabel('Skill use across all agents')
    const dialogs = []
    page.on('dialog', (dialog) => { dialogs.push(dialog.message()); void dialog.dismiss() })
    await page.getByRole('tab', { name: /^Learned/ }).click()
    await page.getByText('Fixture procedure', { exact: true }).waitFor()
    await check('a mining failure code is described in words with the code kept available', async () => {
      await page.getByText('Last failure: The learning provider returned a response that did not match the required format. It happened while reviewing the procedure.', { exact: true }).waitFor()
      await page.getByText('Diagnostic code', { exact: true }).click()
      await page.getByText('invalid_response:invalid_schema; stage=review; path=$; reason=missing_field', { exact: true }).waitFor()
    })
    await check('a requested mode stays displayed while its save is pending', async () => {
      skillState.putHeld = hold()
      try {
        await select.selectOption('active')
        await page.waitForFunction(() => document.querySelector('select').disabled)
        assert.equal(await select.inputValue(), 'active')
      } finally { skillState.putHeld.release(); skillState.putHeld = null }
      await page.waitForFunction(() => !document.querySelector('select').disabled)
      assert.equal(await select.inputValue(), 'active')
    })
    await check('a malformed mining acknowledgement is rejected instead of displayed', async () => {
      await page.getByRole('button', { name: 'Mine past conversations', exact: true }).click()
      await page.getByRole('button', { name: 'Confirm mining', exact: true }).click()
      await page.getByRole('alert').filter({ hasText: 'Invalid Skill Library mining response.' }).waitFor()
      assert.equal(await page.getByText(/object Object/).count(), 0)
    })
    await check('single counts are singular', async () => {
      skillState.mineResponse = 1
      await page.getByRole('button', { name: 'Mine past conversations', exact: true }).click()
      await page.getByRole('button', { name: 'Confirm mining', exact: true }).click()
      await page.getByText('1 past conversation queued for mining. Progress shows below.', { exact: true }).waitFor()
      await page.getByText('1 provider call · usage not reported for 1 call', { exact: true }).waitFor()
    })
    await check('deletion confirms inline: focus stays, the warning is announced, and double-click, Escape and Cancel never delete', async () => {
      const remove = page.getByRole('button', { name: 'Delete Fixture procedure', exact: true })
      await remove.dblclick()
      const confirm = page.getByRole('button', { name: 'Confirm delete', exact: true })
      await confirm.waitFor()
      assert.equal(await confirm.evaluate((element) => element === document.activeElement), true, 'armed button keeps focus')
      await page.getByRole('status').filter({ hasText: 'Active runs using it will stop across all your agents.' }).waitFor()
      assert.match(await confirm.evaluate((element) => document.getElementById(element.getAttribute('aria-describedby'))?.textContent ?? ''), /Permanently delete “Fixture procedure”/)
      await page.keyboard.press('Escape')
      await remove.waitFor()
      assert.equal(await remove.evaluate((element) => element === document.activeElement), true, 'Escape keeps focus')
      await remove.click()
      await page.getByRole('button', { name: 'Cancel', exact: true }).click()
      assert.equal(await remove.evaluate((element) => element === document.activeElement), true, 'Cancel returns focus')
      // Keyboard focus leaving an armed button disarms it: coming back, one Enter arms again and does not delete.
      await page.keyboard.press('Enter')
      await confirm.waitFor()
      await page.keyboard.press('Tab')
      await remove.waitFor()
      assert.equal(await confirm.count(), 0, 'Tab away disarms')
      await page.keyboard.press('Shift+Tab')
      assert.equal(await remove.evaluate((element) => element === document.activeElement), true)
      await page.keyboard.press('Enter')
      await confirm.waitFor()
      // Moving between Cancel and Confirm is not leaving.
      await page.keyboard.press('Shift+Tab')
      assert.equal(await page.getByRole('button', { name: 'Cancel', exact: true }).evaluate((element) => element === document.activeElement), true)
      assert.equal(await confirm.count(), 1, 'focus on Cancel keeps it armed')
      await page.keyboard.press('Escape')
      await remove.waitFor()
      assert.equal(requests.filter((request) => request.method === 'DELETE').length, 0)
      assert.deepEqual(dialogs, [])
    })
    await check('skill actions are named for their skill and keep the visible text first', async () => {
      for (const name of ['Read Fixture procedure', 'Delete Fixture procedure', 'Retire Fixture procedure']) {
        const button = page.getByRole('button', { name, exact: true })
        assert.equal(await button.count(), 1)
        assert.ok(name.startsWith((await button.textContent()).trim()))
      }
    })
    await check('an open skill can be hidden without another read', async () => {
      await page.getByRole('button', { name: 'Read Fixture procedure', exact: true }).click()
      await page.getByText('FIXTURE_SKILL_BODY', { exact: true }).waitFor()
      await page.getByText(/Checked against the conversations it was learned from/).waitFor()
      const reads = requests.filter((request) => request.path === `/api/skills/${skillId}`).length
      const hide = page.getByRole('button', { name: 'Hide Fixture procedure', exact: true })
      assert.equal(await hide.getAttribute('aria-expanded'), 'true')
      await hide.click()
      assert.equal(await page.getByText('FIXTURE_SKILL_BODY', { exact: true }).count(), 0)
      assert.equal(await page.getByRole('button', { name: 'Read Fixture procedure', exact: true }).getAttribute('aria-expanded'), 'false')
      assert.equal(requests.filter((request) => request.path === `/api/skills/${skillId}`).length, reads)
    })
    await check('a mutation on a later page re-reads that page instead of returning to the first', async () => {
      await page.getByRole('button', { name: 'Next page', exact: true }).click()
      await page.getByText('Later procedure', { exact: true }).waitFor()
      await page.getByRole('button', { name: 'Retire Later procedure', exact: true }).click()
      assert.equal(requests.some((request) => request.path.endsWith('/retire')), false)
      await page.getByRole('button', { name: 'Confirm retire', exact: true }).click()
      await page.getByText('Skill retired from future selection across all your agents.', { exact: true }).waitFor()
      await page.getByText('Learned by a removed agent · revision 1', { exact: true }).waitFor()
      assert.equal(await page.locator('.skill-library-title .tone-badge').innerText(), 'Retired')
      await page.getByText('Retired by you.', { exact: true }).waitFor()
      assert.equal(await page.getByText('Fixture procedure', { exact: true }).count(), 0)
      assert.equal(requests.filter((request) => request.path === '/api/skills').at(-1).search, '?after=' + skillId + '&origin=learned')
    })
  })

  const modeState = { mode: 'shadow', putFails: false, held: null }
  await scenario('Skill mode settings', 'skill-mode', {}, async (request, raw) => {
    if (request.path !== '/api/skills/settings') return null
    if (modeState.held) await modeState.held.promise
    if (request.method === 'PUT') {
      if (modeState.putFails) return { status: 503, json: { error: 'Controlled save failure' } }
      modeState.mode = raw.postDataJSON().mode
    }
    return { json: { mode: modeState.mode } }
  }, async ({ page, check }) => {
    const select = page.getByLabel('Skill use across all agents')
    await page.waitForFunction(() => document.querySelector('select') && !document.querySelector('select').disabled)
    await check('a requested mode stays displayed while its save is pending', async () => {
      modeState.held = hold()
      try {
        await select.selectOption('disabled')
        await page.getByText('Saving skill mode…', { exact: true }).waitFor()
        assert.equal(await select.inputValue(), 'disabled')
      } finally { modeState.held.release(); modeState.held = null }
      await page.getByText('Skill mode saved.', { exact: true }).waitFor()
      assert.equal(await select.inputValue(), 'disabled')
    })
    await check('reloading after a failed save is described as loading, not saving', async () => {
      modeState.putFails = true
      await select.selectOption('active')
      await page.getByRole('alert').filter({ hasText: 'Controlled save failure' }).waitFor()
      assert.equal(await select.inputValue(), 'disabled')
      modeState.putFails = false
      modeState.held = hold()
      try {
        await page.getByRole('button', { name: 'Reload skill mode', exact: true }).click()
        await page.getByText('Loading skill mode…', { exact: true }).waitFor()
        assert.equal(await page.getByText('Saving skill mode…', { exact: true }).count(), 0)
      } finally { modeState.held.release(); modeState.held = null }
    })
  })

  await scenario('eBay settings', 'ebay', {}, async (request) => {
    if (request.path !== '/api/ebay/settings') return null
    return { json: { settings: { revision: '10000000-0000-0000-0000-000000000001', enabled: false, clientId: 'Harness-PRD-0123', secretConfigured: true,
      marketplace: 'EBAY_US', marketplaces: ['EBAY_US', 'EBAY_GB'] }, availability: { state: 'disabled', checkedAt: null, detail: null, retryAt: null } } }
  }, async ({ page, check }) => {
    await check('the saved keyset shows its Client ID, never a secret, and the secret field is a password field', async () => {
      await page.locator('#ebay-client-secret').waitFor()
      assert.equal(await page.locator('#ebay-client-secret').getAttribute('type'), 'password')
      assert.equal(await page.locator('#ebay-client-secret').inputValue(), '')
      assert.equal(await page.getByText('Harness-PRD-0123', { exact: true }).count(), 1)
      assert.equal(await page.locator('#ebay-marketplace').inputValue(), 'EBAY_US')
      assert.equal(await page.getByRole('option', { name: 'United Kingdom (ebay.co.uk)' }).count(), 1)
    })
    await check('testing is offered for the saved keyset and saving only after a change', async () => {
      assert.equal(await page.getByRole('button', { name: 'Test connection', exact: true }).isEnabled(), true)
      assert.equal(await page.getByRole('button', { name: 'Save eBay settings', exact: true }).isEnabled(), false)
      await page.locator('#ebay-marketplace').selectOption('EBAY_GB')
      assert.equal(await page.getByRole('button', { name: 'Save eBay settings', exact: true }).isEnabled(), true)
      assert.equal(await page.getByRole('button', { name: 'Test connection', exact: true }).isEnabled(), false)
    })
    await check('the section is a settings surface titled below the page heading', async () => {
      const heading = page.getByRole('heading', { name: 'eBay search', exact: true })
      assert.equal(await heading.evaluate((element) => element.tagName), 'H3')
      assert.equal(await heading.evaluate((element) => element.closest('section')?.classList.contains('workspace-surface')), true)
    })
  })

  const searchState = { held: hold() }
  await scenario('Web Search settings', 'web-search', {}, async (request) => {
    if (request.path !== '/api/web-search/settings') return null
    await searchState.held.promise
    return { json: { settings: { revision: '10000000-0000-0000-0000-000000000001', enabled: false, keyConfigured: false, safeSearch: 'moderate', country: 'US',
      language: 'en', countries: ['US'], languages: ['en'] }, availability: { state: 'disabled', checkedAt: null, detail: null, retryAt: null } } }
  }, async ({ page, check }) => {
    await check('the initial load never paints the failed-load recovery button', async () => {
      try {
        await page.getByText('Loading Web Search settings…', { exact: true }).waitFor()
        assert.equal(await page.getByRole('button', { name: 'Reload Web Search settings' }).count(), 0)
      } finally { searchState.held.release() }
      await page.locator('#web-search-key').waitFor()
      assert.equal(await page.evaluate(() => [...window.renderedTexts].some((text) => text.includes('Reload Web Search settings'))), false)
    })
    await check('the section is a settings surface titled below the page heading', async () => {
      const heading = page.getByRole('heading', { name: 'Brave Web Search', exact: true })
      assert.equal(await heading.evaluate((element) => element.tagName), 'H3')
      assert.equal(await heading.evaluate((element) => element.closest('section')?.classList.contains('workspace-surface')), true)
    })
  })

  const packComponent = (id, bytes) => ({ id, name: id, version: '1.0.0', licence: 'MIT', licenceUrl: 'https://example.invalid/licence',
    sourceUrl: `https://example.invalid/${id}.tgz`, bytes, sha256: 'a'.repeat(64) })
  const pack = (id, language, overrides) => ({ id, language, version: '2026.10.26', summary: `${language} diagnostics and navigation.`,
    fileTypes: ['*.py'], features: { diagnostics: true, navigation: true, formatter: 'ruff-format', linters: ['ruff'] },
    requires: [{ name: 'node', path: '/usr/local/bin/node' }], downloadBytes: 14_600_000, components: [packComponent(`${id}-server`, 4_226_827)],
    defaultIgnores: ['.venv/'], notes: 'Create a virtual environment first.', idleSeconds: null, installed: null, operation: null, lastError: null,
    ...overrides })
  await scenario('Language packs settings', 'language-packs', { agents: [{ id: agentId, name: 'Fixture agent' }] }, (request) => {
    if (request.path === '/api/language-packs') return { json: { toolsVolume: { available: true, error: null }, packs: [
      pack('python', 'Python', { installed: { version: '2026.10.01', installedAt: stamp, current: false } }),
      pack('typescript', 'TypeScript and JavaScript', { fileTypes: ['*.ts', '*.tsx'], idleSeconds: 5_400, operation: { kind: 'install', version: '2026.10.26',
        startedAt: stamp, phase: 'downloading', component: 'typescript', bytesDone: 7_300_000, bytesTotal: 14_600_000 } })] } }
    if (request.path === '/api/language-packs/runtime') return { json: { status: 'available', error: null,
      limits: { maxSessions: 3, memoryBudgetBytes: 1_610_612_736, idleSeconds: 600 },
      sessions: [{ packId: 'python', packVersion: '2026.10.01', root: 'worktree', agentId, state: 'ready', rssBytes: 180_000_000, startedAt: stamp,
        lastUsedAt: stamp, restarts: 0, openDocuments: 2, error: null }] } }
    return null
  }, async ({ page, check }) => {
    await check('installed, outdated and installing packs show their state and live progress', async () => {
      await page.getByRole('heading', { name: 'Python', exact: true }).waitFor()
      await page.getByRole('button', { name: 'Update Python to v2026.10.26' }).waitFor()
      const progress = page.getByRole('progressbar', { name: 'TypeScript and JavaScript installation progress' })
      assert.equal(await progress.evaluate((element) => element.value), 0.5)
      await page.getByText('Language server sessions', { exact: true }).waitFor()
      // A session names its agent and what it serves (never the agent's ID).
      await page.getByRole('cell', { name: 'Fixture agent · coding worktree', exact: true }).waitFor()
    })
    await check('each pack shows its own idle grace, or the runtime default', async () => {
      await page.getByText(/an idle session stops after its pack’s idle grace \(default 10 min\)/).waitFor()
      const grace = (language) => page.getByRole('article', { name: language }).locator('dt', { hasText: 'Idle sessions stop after' }).locator('xpath=following-sibling::dd')
      assert.equal(await grace('Python').textContent(), '10 min (runtime default)')
      assert.equal(await grace('TypeScript and JavaScript').textContent(), '90 min')
    })
    await check('the section fits a phone-width viewport without horizontal scrolling', async () => {
      await page.setViewportSize({ width: 390, height: 844 })
      await page.waitForTimeout(100)
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true)
    })
    await check('component details, the full checksum and active language sessions fit at phone widths', async () => {
      const python = page.getByRole('article', { name: 'Python' })
      await python.locator('summary').filter({ hasText: 'Components and licences' }).press('Enter')
      const digest = python.locator('.language-pack-digest')
      await digest.locator('summary').press('Enter')
      assert.equal(await digest.locator(':scope > code').innerText(), 'a'.repeat(64))
      for (const width of [390, 320]) {
        await page.setViewportSize({ width, height: 680 })
        const tables = await page.locator('.language-pack-table:visible').evaluateAll(regions => regions.map(region => ({
          fits: region.scrollWidth <= region.clientWidth,
          labels: [...region.querySelectorAll('th')].map(th => th.textContent),
          cells: [...region.querySelectorAll('tbody tr:first-child td')].map(td => td.dataset.label),
        })))
        assert.equal(tables.length, 2)
        for (const table of tables) {
          assert.equal(table.fits, true, `table at ${width}px: ${table.labels.join(', ')}`)
          assert.deepEqual(table.cells, table.labels)
        }
      }
    })
  })

  const ruleBase = { projectId: null, agentId: null, access: null, enabled: true, defaultKey: null, source: 'settings', revision: 1,
    createdAt: stamp, updatedAt: stamp, validationError: null }
  const rulesState = {
    rules: [
      { ...ruleBase, id: '30000000-0000-4000-8000-000000000001', scope: 'global', kind: 'shell', effect: 'deny', pattern: 'git * push * {--force*,-f*} *',
        note: 'Force-pushing rewrites published history.', position: 1, defaultKey: 'force-push' },
      { ...ruleBase, id: '30000000-0000-4000-8000-000000000002', scope: 'agent', agentId, kind: 'path', effect: 'deny', access: 'read',
        pattern: 'secrets/**', note: 'Vault copies only.', position: 1 },
    ],
    posted: [],
  }
  const ruleList = () => ({ rules: rulesState.rules, canEditGlobal: true, parser: { available: true, error: null }, knownTools: ['exec', 'file_read'] })
  let holdRules = false, releaseRules = () => {}
  await scenario('Rules settings', 'rules', { agents: [{ id: agentId, name: 'Fixture agent' }] }, (request, raw) => {
    // Project names for rule scopes (RulesSettings); this fixture has none.
    if (request.path === '/api/projects') return { json: [] }
    if (request.path === '/api/rules' && request.method === 'GET') {
      if (!holdRules) return { json: ruleList() }
      holdRules = false
      return new Promise(resolve => { releaseRules = () => resolve({ json: ruleList() }) })
    }
    if (request.path === '/api/rules' && request.method === 'POST') {
      const body = raw.postDataJSON()
      rulesState.posted.push(body)
      if (body.pattern === 'git [push') return { status: 400, json: { error: "Token 'git [push' has an unterminated or empty [...] class." } }
      const created = { ...ruleBase, id: `30000000-0000-4000-8000-00000000000${rulesState.rules.length + 1}`, ...body, position: 2 }
      rulesState.rules = [...rulesState.rules, created]
      return { status: 201, json: created }
    }
    if (request.path.startsWith('/api/rules/3') && request.method === 'PUT') {
      const body = raw.postDataJSON()
      const id = request.path.split('/').at(-1)
      rulesState.rules = rulesState.rules.map((rule) => rule.id === id ? { ...rule, ...body, revision: rule.revision + 1 } : rule)
      return { json: rulesState.rules.find((rule) => rule.id === id) }
    }
    if (request.path === '/api/rules/evaluate') return { json: {
      allowed: false, analysed: true,
      denials: [{ subjectKind: 'command', subject: 'git push -f', construct: "script run by path 'release.sh'", reason: 'Matches the global shell deny rule.',
        suggestion: 'Ask the user.', uncertain: false, scope: 'global', rule: rulesState.rules[0] }],
      matches: [{ subjectKind: 'command', subject: 'git push -f', scope: 'global', match: 'definite', rule: rulesState.rules[0] }],
      commands: [{ argv: ['./release.sh'], dynamic: [false], origin: 'command' }, { argv: ['git', 'push', '-f'], dynamic: [false, false, false], origin: "script run by path 'release.sh'" }],
      paths: [], opaque: [], parser: { available: true, error: null } } }
    return null
  }, async ({ page, check }) => {
    await check('rules are grouped by scope with their notes', async () => {
      await page.getByRole('heading', { name: /^Global/ }).waitFor()
      await page.getByRole('heading', { name: /^Agent: Fixture agent/ }).waitFor()
      await page.getByText('Vault copies only.', { exact: true }).waitFor()
      assert.equal(await page.getByRole('heading', { name: 'Rules', exact: true }).evaluate((element) => element.closest('section')?.classList.contains('workspace-surface')), true)
    })
    await check('server validation errors are shown and keep the editor open', async () => {
      await page.getByRole('button', { name: 'Add rule', exact: true }).first().click()
      await page.getByLabel('Pattern').fill('git [push')
      await page.getByLabel('Note').fill('Ask before pushing.')
      await page.locator('form').filter({ hasText: 'New rule' }).getByRole('button', { name: 'Add rule', exact: true }).click()
      await page.getByRole('alert').filter({ hasText: 'unterminated' }).waitFor()
      assert.equal(await page.getByText('New rule', { exact: true }).count(), 1)
    })
    await check('a valid rule is created and listed', async () => {
      await page.getByLabel('Pattern').fill('git push *')
      await page.locator('form').filter({ hasText: 'New rule' }).getByRole('button', { name: 'Add rule', exact: true }).click()
      await page.getByRole('status').filter({ hasText: "Rule 'git push *' added." }).waitFor()
      await page.locator('.deny-rule code', { hasText: 'git push *' }).waitFor()
      assert.deepEqual(rulesState.posted.at(-1), { scope: 'global', agentId: null, projectId: null, kind: 'shell', effect: 'deny', access: null,
        pattern: 'git push *', note: 'Ask before pushing.', enabled: true })
    })
    await check('an MCP tool pattern can be entered as a tool rule', async () => {
      await page.getByRole('button', { name: 'Add rule', exact: true }).first().click()
      const editor = page.locator('form').filter({ hasText: 'New rule' })
      await editor.getByLabel('Kind').selectOption('tool')
      assert.deepEqual(await editor.locator('#rule-known-tools option').evaluateAll(options => options.map(option => option.value)), ['exec', 'file_read'])
      await editor.getByLabel('Tool', { exact: true }).fill('github__*')
      await editor.getByRole('button', { name: 'Add rule', exact: true }).click()
      await page.getByRole('status').filter({ hasText: "Rule 'github__*' added." }).waitFor()
      assert.deepEqual(rulesState.posted.at(-1), { scope: 'global', agentId: null, projectId: null, kind: 'tool', effect: 'deny', access: null,
        pattern: 'github__*', note: '', enabled: true })
    })
    await check('reloading the rules is announced as loading, not saving', async () => {
      holdRules = true
      await page.getByRole('button', { name: 'Reload rules', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Loading rules…' }).waitFor()
      assert.equal(await page.getByText('Saving rules…').count(), 0)
      releaseRules()
      await page.getByRole('button', { name: 'Reload rules', exact: true }).and(page.locator(':enabled')).waitFor()
    })
    await check('disabling sends the current revision and shows the rule as disabled', async () => {
      const card = page.locator('.deny-rule').filter({ hasText: 'Vault copies only.' })
      await card.getByRole('button', { name: 'Disable', exact: true }).click()
      await card.getByText('disabled', { exact: true }).waitFor()
      assert.equal(rulesState.rules[1].enabled, false)
      assert.equal(rulesState.rules[1].revision, 2)
    })
    await check('testing a command shows the decision, matching rule and parsed commands', async () => {
      await page.getByLabel('Command', { exact: true }).fill('./release.sh')
      await page.getByRole('button', { name: 'Test against rules', exact: true }).click()
      const result = page.locator('.rule-evaluation')
      await result.getByText('refused', { exact: true }).waitFor()
      await result.getByText('git push -f', { exact: true }).first().waitFor()
      assert.match(await result.textContent(), /Commands that would run/)
      assert.match(await result.textContent(), /release\.sh/)
    })
  })

  // The composer's MCP resource picker: the shown listing, the server selector and Attach stay on one server.
  const conversationId = '50000000-0000-4000-8000-000000000001'
  const mcpServer = (serverId, name) => ({ serverId, name, status: 'connected', lastError: null, enabled: true,
    capabilities: { prompts: false, resources: true, completions: false }, offerPrompts: false, credentialMode: 'shared', ownCredential: null, tools: [] })
  const serverA = '50000000-0000-4000-8000-00000000000a', serverB = '50000000-0000-4000-8000-00000000000b'
  const attachBodies = []
  await scenario('MCP resource picker', 'mcp-resource-picker', { conversationId, servers: [mcpServer(serverA, 'alpha'), mcpServer(serverB, 'beta')] }, (request, raw) => {
    if (request.path === `/api/conversations/${conversationId}/mcp/resources`) {
      const serverId = new URLSearchParams(request.search).get('serverId')
      const name = serverId === serverA ? 'alpha' : 'beta'
      return { json: { serverId, resources: [{ uri: `${name}://doc`, name: `${name} doc`, title: null, description: null, mimeType: null, size: null }],
        templates: [], nextCursor: null } }
    }
    if (request.path === `/api/conversations/${conversationId}/mcp/resources/attach`) {
      attachBodies.push(raw.postDataJSON())
      return { status: 422, json: { error: 'The resource is empty; nothing was attached.' } }
    }
    return null
  }, async ({ page, check }) => {
    await check('a chosen server that leaves the list never pairs its resources with another server', async () => {
      const dialog = page.getByRole('dialog', { name: 'Attach MCP resource' })
      await dialog.getByText('alpha://doc', { exact: true }).waitFor()
      await page.evaluate(() => window.dropFirstServer())
      await dialog.getByText('beta://doc', { exact: true }).waitFor()
      assert.equal(await dialog.getByText('alpha://doc', { exact: true }).count(), 0)
      await dialog.getByRole('button', { name: 'Attach beta doc', exact: true }).click()
      await dialog.getByRole('alert').filter({ hasText: 'nothing was attached' }).waitFor()
      assert.deepEqual(attachBodies, [{ serverId: serverB, uri: 'beta://doc' }])
    })
  })

  // Settings → Command templates against the /api/command-templates contract (docs/api.md): create,
  // a refused parse, an edit with a stale revision, and a revision-checked delete.
  const templateId = '40000000-0000-4000-8000-000000000001'
  const templateState = {
    templates: [{ id: templateId, name: 'review', content: '---\ndescription: Review the changes\nargument-hint: [focus]\n---\nReview $ARGUMENTS',
      revision: 1, description: 'Review the changes', argumentHint: '[focus]', agent: null, model: null, subagent: false, createdAt: stamp, updatedAt: stamp }],
    bodies: [], deletes: [],
  }
  const parsedTemplate = (id, body, revision) => {
    const description = /^description: (.*)$/m.exec(body.content)?.[1] ?? null
    return { id, name: body.name, content: body.content, revision, description, argumentHint: null, agent: null, model: null, subagent: false,
      createdAt: stamp, updatedAt: stamp }
  }
  await scenario('Command template settings', 'command-templates', {}, (request, raw) => {
    if (request.path === '/api/command-templates' && request.method === 'GET') return { json: templateState.templates }
    if (request.path === '/api/command-templates' && request.method === 'POST') {
      const body = raw.postDataJSON()
      templateState.bodies.push(['POST', body])
      if (body.content.startsWith('---\nagent: [')) return { status: 400, json: { error: "Frontmatter line 2: 'agent' must be a single value." } }
      const created = parsedTemplate('40000000-0000-4000-8000-000000000002', body, 1)
      templateState.templates = [...templateState.templates, created].sort((left, right) => left.name < right.name ? -1 : 1)
      return { status: 201, json: created }
    }
    if (request.path === `/api/command-templates/${templateId}` && request.method === 'PUT') {
      const body = raw.postDataJSON()
      templateState.bodies.push(['PUT', body])
      const current = templateState.templates.find((template) => template.id === templateId)
      if (body.expectedRevision !== current.revision)
        return { status: 409, json: { error: 'The template changed since it was read.', code: 'stale_revision' } }
      const saved = parsedTemplate(templateId, body, current.revision + 1)
      templateState.templates = templateState.templates.map((template) => template.id === templateId ? saved : template)
      return { json: saved }
    }
    if (request.path.startsWith('/api/command-templates/') && request.method === 'DELETE') {
      const id = request.path.split('/').at(-1)
      const current = templateState.templates.find((template) => template.id === id)
      templateState.deletes.push([id, request.search])
      if (!current) return { status: 404, json: { error: 'The template was not found.' } }
      if (request.search !== `?expectedRevision=${current.revision}`) return { status: 409, json: { error: 'Stale.', code: 'stale_revision' } }
      templateState.templates = templateState.templates.filter((template) => template.id !== id)
      return { status: 204 }
    }
    return null
  }, async ({ page, check }) => {
    const editor = page.locator('form.settings-form')
    await check('templates are listed with their argument hint, description and target', async () => {
      await page.getByRole('heading', { name: 'Command templates', exact: true }).waitFor()
      await page.locator('.command-template-list h3', { hasText: '/review' }).waitFor()
      await page.getByText('[focus]', { exact: true }).waitFor()
      await page.getByText('Review the changes', { exact: true }).waitFor()
      await page.getByText(/Agent: the conversation’s · Model: the conversation’s · Revision 1/).waitFor()
    })
    await check('a refused parse shows the server diagnostic and keeps the draft open', async () => {
      await page.getByRole('button', { name: 'New template', exact: true }).click()
      assert.equal(await page.getByLabel('Name', { exact: true }).evaluate(field => document.activeElement === field), true)
      await page.getByLabel('Name', { exact: true }).fill('explain')
      await page.getByLabel('Content (Markdown)').fill('---\nagent: [a, b]\n---\nExplain $1')
      await editor.getByRole('button', { name: 'Create template', exact: true }).click()
      await page.getByRole('alert').filter({ hasText: "'agent' must be a single value" }).waitFor()
      assert.equal(await page.getByLabel('Name', { exact: true }).inputValue(), 'explain')
      assert.equal(await editor.getByRole('group', { name: 'New template' }).count(), 1)
    })
    await check('an invalid name is refused in the page without a request', async () => {
      const before = templateState.bodies.length
      await page.getByLabel('Name', { exact: true }).fill('Bad Name')
      await editor.getByRole('button', { name: 'Create template', exact: true }).click()
      await page.getByRole('alert').filter({ hasText: 'Command names are 1 to 32 lowercase letters' }).waitFor()
      assert.equal(templateState.bodies.length, before)
    })
    await check('a valid template is created, listed in name order, and announced', async () => {
      await page.getByLabel('Name', { exact: true }).fill('explain')
      await page.getByLabel('Content (Markdown)').fill('---\ndescription: Explain a file\n---\nExplain $1')
      await editor.getByRole('button', { name: 'Create template', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Template /explain saved.' }).waitFor()
      assert.equal(await editor.count(), 0)
      assert.deepEqual(await page.locator('.command-template-list h3 code').allTextContents(), ['/explain', '/review'])
      assert.deepEqual(templateState.bodies.at(-1), ['POST', { name: 'explain', content: '---\ndescription: Explain a file\n---\nExplain $1' }])
    })
    await check('an edit against a stale revision explains how to recover and keeps the edits', async () => {
      // Another tab saved /review meanwhile (revision 2); this page still holds revision 1.
      templateState.templates = templateState.templates.map((template) => template.id === templateId ? { ...template, revision: 2 } : template)
      await page.getByRole('button', { name: 'Edit /review', exact: true }).click()
      await page.getByLabel('Content (Markdown)').fill('Review $ARGUMENTS carefully')
      await editor.getByRole('button', { name: 'Save template', exact: true }).click()
      await page.getByRole('alert').filter({ hasText: 'This template was changed or deleted since it was loaded.' }).waitFor()
      assert.deepEqual(templateState.bodies.at(-1), ['PUT', { name: 'review', content: 'Review $ARGUMENTS carefully', expectedRevision: 1 }])
      assert.equal(await page.getByLabel('Content (Markdown)').inputValue(), 'Review $ARGUMENTS carefully')
      assert.equal(await page.getByRole('button', { name: 'Delete /review', exact: true }).isDisabled(), true)
      await page.getByRole('button', { name: 'Reload templates', exact: true }).click()
      const compare = editor.getByText('Review the saved version', { exact: true })
      await compare.waitFor()
      assert.equal(await page.getByLabel('Content (Markdown)').inputValue(), 'Review $ARGUMENTS carefully')
      assert.equal(await editor.getByRole('button', { name: 'Save template' }).isDisabled(), true)
      await compare.click()
      await editor.getByRole('button', { name: 'Keep my draft and edit revision 2' }).click()
      assert.equal(await editor.getByRole('button', { name: 'Save template' }).isEnabled(), true)
      assert.equal(await page.getByLabel('Content (Markdown)').inputValue(), 'Review $ARGUMENTS carefully')
      await editor.getByRole('button', { name: 'Cancel', exact: true }).click()
      await page.getByRole('button', { name: 'Reload templates', exact: true }).click()
      await page.getByText(/Revision 2/).waitFor()
      await page.getByRole('button', { name: 'Edit /review', exact: true }).click()
      await page.getByLabel('Content (Markdown)').fill('Review $ARGUMENTS carefully')
      await editor.getByRole('button', { name: 'Save template', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Template /review saved.' }).waitFor()
      assert.deepEqual(templateState.bodies.at(-1), ['PUT', { name: 'review', content: 'Review $ARGUMENTS carefully', expectedRevision: 2 }])
      await page.getByText(/Revision 3/).waitFor()
    })
    await check('delete asks for confirmation and sends the current revision', async () => {
      await page.getByRole('button', { name: 'Delete /explain', exact: true }).click()
      await page.getByRole('button', { name: 'Confirm delete', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Template /explain deleted.' }).waitFor()
      assert.deepEqual(templateState.deletes, [['40000000-0000-4000-8000-000000000002', '?expectedRevision=1']])
      assert.deepEqual(await page.locator('.command-template-list h3 code').allTextContents(), ['/review'])
    })
  })

  const activeJob = { id: '99999999-9999-4999-8999-999999999999', ownerUserId: 'fixture-user', agentId, prompt: 'Summarize the fixture inbox.', intervalSeconds: 3600,
    maxRunDurationSeconds: 600, isolated: false, oneShot: false, nextRunAt: stamp, pending: false, revision: 1, createdAt: stamp, updatedAt: stamp, providerId,
    providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null,
    lastRun: { id: 'run-1', status: 'running', createdAt: stamp, scheduledFor: stamp, startedAt: stamp, completedAt: null, error: null, cancellationRequestedAt: null, timedOutAt: null } }
  await scenario('Cron jobs without a chat provider, for a User', 'cron', { administrator: false, agent: { id: agentId, name: 'Fixture agent' }, providers: [], providerPlugins: [providerPlugin] }, (request) => {
    if (request.path === `/api/agents/${agentId}/cron-jobs`) return { json: [] }
    return null
  }, async ({ page, check }) => {
    await check('a User is pointed at a personal native provider or an Administrator, never at Settings', async () => {
      const add = page.getByRole('button', { name: /Add cron job/ })
      assert.equal(await add.isDisabled(), true)
      const reason = await add.evaluate((element) => document.getElementById(element.getAttribute('aria-describedby'))?.textContent ?? '')
      assert.match(reason, /own Codex or Claude Code in Account → Providers/)
      await page.locator('#cron-provider-required').getByRole('button', { name: 'Account → Providers' }).click()
      assert.equal(await page.evaluate(() => window.setupTarget), 'account')
      assert.match(reason, /ask an Administrator/)
      assert.doesNotMatch(reason, /Settings/)
    })
  })
  await scenario('Cron jobs without a chat provider', 'cron', { agent: { id: agentId, name: 'Fixture agent' }, providers: [], providerPlugins: [providerPlugin] }, (request) => {
    if (request.path === `/api/agents/${agentId}/cron-jobs`) return { json: [activeJob] }
    if (request.path === `/api/providers/${providerId}/models`) return { json: catalog }
    return null
  }, async ({ page, check }) => {
    await check('a disabled Add action says why it is unavailable', async () => {
      const add = page.getByRole('button', { name: /Add cron job/ })
      assert.equal(await add.isDisabled(), true)
      // An Administrator has both routes (spec 17.1).
      const reason = await add.evaluate((element) => document.getElementById(element.getAttribute('aria-describedby'))?.textContent ?? '')
      assert.match(reason, /own Codex or Claude Code in Account → Providers/)
      await page.locator('#cron-provider-required').getByRole('button', { name: 'Account → Providers' }).click()
      assert.equal(await page.evaluate(() => window.setupTarget), 'account')
      assert.match(reason, /shared chat-capable provider in Settings/)
      await page.locator('#cron-provider-required').getByRole('button', { name: 'Settings' }).click()
      assert.equal(await page.evaluate(() => window.setupTarget), 'connections')
    })
    await check('a running job explains why it cannot be saved', async () => {
      await page.getByRole('button', { name: /Summarize the fixture inbox/ }).click()
      const save = page.getByRole('button', { name: 'Save job', exact: true })
      assert.equal(await save.isDisabled(), true)
      assert.match(await save.evaluate((element) => document.getElementById(element.getAttribute('aria-describedby'))?.textContent ?? ''), /queued or in progress/)
    })
    await check('a job whose provider is no longer eligible names it as unavailable', async () => {
      assert.equal(await page.locator('#cron-provider option:checked').textContent(), 'Fixture provider (unavailable)')
    })
  })

  // The open questions of a conversation (QuestionPicker.tsx).
  const ask = (id, questions) => ({ id, requestedAt: stamp, completedAt: stamp, questions: questions.map((item, index) => ({ id: `${id}-${index}`,
    allowMultiple: false, allowCustomResponse: true, ...item, choices: (item.choices ?? []).map((choice, at) => typeof choice === 'string'
      ? { id: String(at + 1), label: choice, description: null } : { id: String(at + 1), ...choice }) })) })
  const release = { prompt: 'How should the release go out?', choices: [{ label: 'In stages', description: 'A tenth of the users first, everyone after a day.' },
    { label: 'All at once', description: 'Everyone gets it today.' }, { label: 'Not this week', description: null }] }
  const threeQuestions = [release, { prompt: 'Which checks must pass before it does?', allowMultiple: true, choices: ['Unit tests', 'Browser tests', 'A manual look'] },
    { prompt: 'Who should be told when it is done?' }]
  const answers = (page) => page.evaluate(() => window.answers)
  const panel = (page) => page.getByRole('region', { name: /(Question|questions) from Planner/ })
  const focused = (page) => page.evaluate(() => { const at = document.activeElement
    return at.getAttribute('aria-label') ?? (at.labels?.[0]?.textContent || at.textContent).trim() })
  const fits = async (page) => {
    // The panel leaves room for the transcript, and nothing in it is wider than it.
    const sizes = await page.evaluate(() => { const box = document.querySelector('.open-questions'), forms = box.querySelector('.open-questions-forms')
      return { share: box.getBoundingClientRect().height / innerHeight, wide: [box, forms, ...forms.querySelectorAll('*')].filter((item) => item.scrollWidth > item.clientWidth + 1 && getComputedStyle(item).overflowX !== 'visible').map((item) => item.className),
        page: document.documentElement.scrollWidth - innerWidth, submit: box.querySelector('[type=submit]').getBoundingClientRect().bottom <= box.getBoundingClientRect().bottom + 1 } })
    assert.ok(sizes.share <= 0.56, `the panel takes ${sizes.share} of the window`)
    assert.deepEqual([sizes.wide, sizes.page > 0, sizes.submit], [[], false, true])
  }
  const looks = [['desktop-dark', { width: 1280, height: 900 }, null], ['desktop-light', { width: 1280, height: 900 }, 'light'],
    ['phone-dark', { width: 390, height: 844 }, null], ['phone-light', { width: 390, height: 844 }, 'light'], ['narrow-dark', { width: 320, height: 640 }, null]]
  const dress = (page, theme) => page.evaluate((value) => { if (value) document.documentElement.dataset.theme = value }, theme)

  await scenario('One open question', 'questions', { questions: [ask('call-1', [release])], directId: 'call-1' }, () => null, async ({ page, check, shot }) => {
    const card = panel(page)
    await check('the choices are described by the question, and typing is always one of them', async () => {
      const group = card.getByRole('group', { name: 'How should the release go out?' })
      assert.deepEqual(await group.getByRole('radio').evaluateAll((radios) => radios.map((radio) => radio.closest('label').querySelector('strong').textContent)),
        ['In stages', 'All at once', 'Not this week', 'My own answer'])
      assert.equal(await card.getByRole('button', { name: 'Send answer' }).isDisabled(), true)
    })
    await check('typed words choose themselves, and are kept when a choice is made instead', async () => {
      const box = card.getByRole('textbox', { name: 'My own answer' })
      await box.fill('Friday, in stages')
      assert.equal(await card.getByRole('radio', { name: 'My own answer' }).isChecked(), true)
      await card.getByRole('radio', { name: 'All at once' }).check()
      await card.getByText('Kept, but not sent while another answer is chosen.').waitFor()
      assert.equal(await box.inputValue(), 'Friday, in stages')
      // Dismissing asks first, now that something was entered.
      await card.getByRole('button', { name: 'Dismiss', exact: true }).click()
      await card.getByText('Dismiss this question without sending what you entered?').waitFor()
      await card.getByRole('button', { name: 'Cancel', exact: true }).click()
    })
    await check('what was entered survives a reload', async () => {
      await page.reload()
      await page.waitForFunction(() => window.ready)
      assert.equal(await card.getByRole('radio', { name: 'All at once' }).isChecked(), true)
      assert.equal(await card.getByRole('textbox', { name: 'My own answer' }).inputValue(), 'Friday, in stages')
    })
    await check('hiding the panel keeps it, and another question opens it again', async () => {
      await card.getByRole('button', { name: /^Question from Planner/ }).click()
      await card.getByRole('radio').first().waitFor({ state: 'hidden' })
      await page.evaluate((tool) => window.ask(tool), ask('call-2', [{ prompt: 'And who writes the note?' }]))
      await page.getByRole('region', { name: '2 questions from Planner' }).waitFor()
      const forms = card.locator('form')
      // The oldest comes first; each is answered on its own.
      assert.deepEqual(await forms.locator('legend').allTextContents(), ['How should the release go out?', 'And who writes the note?'])
      assert.equal(await forms.first().getByRole('radio', { name: 'All at once' }).isChecked(), true)
      await forms.nth(1).getByRole('textbox', { name: 'Your answer' }).fill('Ada')
      await forms.nth(1).getByRole('button', { name: 'Send answer' }).click()
      // Not the turn's last question: the message names it.
      assert.deepEqual(await answers(page), [['call-2', 'Q: And who writes the note?\nA: Ada']])
      await page.evaluate(() => window.settle('call-2'))
    })
    await check('a question answered by keyboard in its own words is sent bare, and the message box follows', async () => {
      await card.getByRole('radio', { name: 'All at once' }).focus()
      await page.keyboard.press('ArrowDown'); await page.keyboard.press('ArrowDown')
      assert.equal(await card.getByRole('radio', { name: 'My own answer' }).isChecked(), true)
      await page.keyboard.press('Tab')
      assert.equal(await focused(page), 'My own answer')
      await page.keyboard.press('End'); await page.keyboard.type(' please')
      await page.keyboard.press('Shift+Enter'); await page.keyboard.type('and tell me')
      await page.keyboard.press('Enter')
      assert.deepEqual((await answers(page)).at(-1), ['call-1', 'Friday, in stages please\nand tell me'])
      await card.getByRole('status').filter({ hasText: 'Sending your answer…' }).waitFor()
      assert.equal(await focused(page), 'Message')
      // Failed: it waits in the message queue below, and the panel says so.
      await page.evaluate(() => window.fail())
      await card.getByRole('status').filter({ hasText: 'Your answer was not sent.' }).waitFor()
      await shot('questions-1-not-sent-desktop-dark')
      assert.equal(await card.getByRole('button', { name: 'Send answer' }).isDisabled(), true)
      // Dropped there: the same answer is still here to send again.
      await page.evaluate(() => window.refuse())
      await card.getByRole('status').filter({ hasText: 'Waiting for your answer' }).waitFor()
      assert.equal(await card.getByRole('textbox', { name: 'My own answer' }).inputValue(), 'Friday, in stages please\nand tell me')
    })
  })

  await scenario('Several open questions', 'questions', { questions: [ask('call-3', threeQuestions)], directId: 'call-3',
    note: 'The agent is working. It gets your answer after its current step.' }, () => null, async ({ page, check, shot }) => {
    const card = panel(page)
    await check('a call is answered with the keyboard alone, one question after the other, and checked before it is sent', async () => {
      await card.getByRole('radio', { name: 'In stages' }).focus()
      await page.keyboard.press('Space'); await page.keyboard.press('Enter')
      await card.getByRole('group', { name: 'Question 2 of 3 Which checks must pass before it does?' }).waitFor()
      assert.equal(await focused(page), 'Unit tests')
      await page.keyboard.press('Space'); await page.keyboard.press('Tab'); await page.keyboard.press('Space')
      await page.keyboard.press('Tab'); await page.keyboard.press('Tab')
      assert.equal(await focused(page), 'In your own words')
      await page.keyboard.type('the import by hand')
      await page.keyboard.press('Enter')
      await card.getByText('Question 3 of 3').waitFor()
      assert.equal(await focused(page), 'Your answer')
      await shot('questions-3-text-desktop-dark')
      // Nothing typed: the button says what happens.
      await page.keyboard.press('Tab')
      assert.equal(await focused(page), 'Skip')
      await page.keyboard.press('Enter')
      await card.getByText('Check your answers. 1 skipped').waitFor()
      assert.equal(await focused(page), 'Send answers')
      await shot('questions-3-overview-desktop-dark')
    })
    await check('an answer opened from the overview leads back to it', async () => {
      await card.getByRole('button', { name: /^3\. Who should be told/ }).click()
      await card.getByRole('textbox', { name: 'Your answer' }).fill('Ada and the support desk')
      await card.getByRole('button', { name: 'Back to overview' }).click()
      await card.getByText('Check your answers', { exact: true }).waitFor()
      await card.getByText('3 of 3 answered').waitFor()
    })
    await check('a reload opens it at the same place', async () => {
      await page.reload()
      await page.waitForFunction(() => window.ready)
      await card.getByRole('button', { name: 'Send answers' }).click()
      assert.deepEqual(await answers(page), [['call-3', [
        'Q1: How should the release go out?', 'A1: In stages', 'Q2: Which checks must pass before it does?',
        'A2: Unit tests; Browser tests; also: the import by hand', 'Q3: Who should be told when it is done?', 'A3: Ada and the support desk'].join('\n')]])
      await page.evaluate(() => window.refuse())
    })
    await check('answers too long for one message are said at the question they are typed at, with how much too long', async () => {
      await card.getByRole('button', { name: /^3\. Who should be told/ }).click()
      const box = card.getByRole('textbox', { name: 'Your answer' })
      await box.fill('x'.repeat(20_000))
      await card.getByRole('alert').filter({ hasText: /Your answers together are too long for one message \(20,000 characters\)\.\s+Shorten what you typed by \d+ or more\./ }).waitFor()
      await shot('questions-3-too-long-desktop-dark')
      const excess = Number(/by (\d+) or more/.exec(await card.getByRole('alert').textContent())[1])
      await box.fill('x'.repeat(20_000 - excess))
      await card.getByRole('alert').waitFor({ state: 'detached' })
      await card.getByRole('button', { name: 'Back to overview' }).click()
      assert.equal(await card.getByRole('button', { name: 'Send answers' }).isEnabled(), true)
    })
    await check('dismissing closes the call without an answer', async () => {
      await card.getByRole('button', { name: 'Dismiss', exact: true }).click()
      await card.getByRole('button', { name: 'Confirm dismissal' }).click()
      await card.waitFor({ state: 'detached' })
      assert.deepEqual(await page.evaluate(() => window.dismissed), ['call-3'])
    })
  })

  for (const [look, viewport, theme] of looks) await scenario(`Questions, ${look}`, 'questions', { questions: [ask('call-1', [release])], directId: 'call-1' }, () => null, async ({ page, check, shot }) => {
    await dress(page, theme)
    await check('1, 3 and 96 questions fit', async () => {
      await panel(page).waitFor()
      await fits(page); await shot(`questions-1-${look}`)
      await panel(page).getByRole('textbox', { name: 'My own answer' }).fill('In stages, but start with the test group')
      await fits(page); await shot(`questions-1-typed-${look}`)
      await page.evaluate((tool) => { window.settle('call-1'); window.ask(tool) }, ask('call-3', threeQuestions))
      await panel(page).getByText('Question 1 of 3').waitFor()
      await panel(page).getByRole('radio', { name: 'In stages' }).check()
      await panel(page).getByRole('button', { name: 'Next' }).click()
      await panel(page).getByRole('checkbox', { name: 'Unit tests' }).check()
      await fits(page); await shot(`questions-3-${look}`)
      await panel(page).getByRole('button', { name: 'Overview' }).click()
      await fits(page); await shot(`questions-3-overview-${look}`)
      const many = Array.from({ length: 96 }, (_, index) => index % 3 === 2 ? { prompt: `What should section ${index + 1} of the handbook say about holidays?` }
        : { ...threeQuestions[index % 3], prompt: `Section ${index + 1}: ${threeQuestions[index % 3].prompt}` })
      await page.evaluate((tool) => { window.settle('call-3'); window.ask(tool) }, ask('call-96', many))
      await panel(page).getByText('Question 1 of 96').waitFor()
      for (let index = 0; index < 48; index++) {
        const form = panel(page).locator('form')
        if (index % 3 === 2) await form.getByRole('textbox').fill('Ask the office first')
        else if (index % 5) await form.locator('input').first().check()
        await form.locator('[type=submit]').click()
      }
      await panel(page).getByText('Question 49 of 96').waitFor()
      await fits(page); await shot(`questions-96-${look}`)
      await panel(page).getByRole('button', { name: 'Overview' }).click()
      await panel(page).getByText(/^Check your answers\. \d+ skipped$/).waitFor()
      await fits(page); await shot(`questions-96-overview-${look}`)
      await panel(page).getByRole('button', { name: 'Send answers' }).click()
      const [[id, content]] = await answers(page)
      assert.deepEqual([id, content.split('\n').length], ['call-96', 192])
      assert.match(content, /\nQ96: What should section 96 of the handbook say about holidays\?\nA96: \(skipped\)$/)
    })
  }, { viewport })

  const failure = { executionScopeId: 'scope-1', kind: 'toolPair', state: 'failed', phase: 'measurement', providerId: null, providerName: null, providerModel: null,
    diagnostic: 'Fixture measurement failed.', firstFailedAt: stamp, lastFailedAt: stamp, failureCount: 1, resolvedAt: null }
  const compaction = (id, status, usage = {}) => ({ id, conversationId: 'conversation-1', parentCompactionId: null, triggerRunId: null, status, cutoffKind: 'run', cutoffSourceId: 'run-1',
    sourceUnitCount: 2, sourceUsage: 10, outputUsage: null, contextUsageBefore: 900, contextUsageAfter: null, contextUsageMaximum: 1000, contextUsageUnit: 'tokens',
    summaryBytes: null, error: status === 'failed' ? 'Fixture summary failed.' : null, createdAt: stamp, completedAt: status === 'pending' ? null : stamp,
    providerName: 'Fixture provider', providerModel: 'fixture-model', active: false, ...usage })
  // Byte-measured records (native-continuation providers, transport safety net) describe the transcript limit.
  const byteCompaction = compaction('c-3', 'succeeded', { contextUsageBefore: 737_280, contextUsageAfter: 122_880,
    contextUsageMaximum: 1_048_576, contextUsageUnit: 'utf8_bytes', summaryBytes: 13 })
  const resultsPass = compaction('c-4', 'succeeded', { cutoffKind: 'tool_results', sourceUnitCount: 3, contextUsageBefore: 65_536, contextUsageAfter: 2_048,
    contextUsageMaximum: null, contextUsageUnit: 'utf8_bytes', summaryBytes: 2_048, providerName: '', providerModel: '' })
  const cleared = compaction('c-5', 'succeeded', { sourceUsage: 0, contextUsageBefore: null, contextUsageMaximum: null, summaryBytes: 0 })
  const toolRun = { id: 'tool-2', ownerUserId: 'fixture-user', agentId, conversationId: 'conversation-1', runId: 'run-1', sequence: 1, runSequence: 1, providerCallId: 'call-1',
    providerTurnId: null, providerToolName: 'exec', command: 'ls', status: 'failed', stdout: Array.from({ length: 40 }, (_, line) => `output line ${line}`).join('\n'),
    stderr: 'fixture failure', error: null, exitCode: 1, requestedAt: stamp, startedAt: stamp, completedAt: stamp }
  await scenario('Transcript notices', 'notices', { failures: [failure], compactions: [compaction('c-1', 'pending'), compaction('c-2', 'failed'), byteCompaction, resultsPass, cleared], tools: [toolRun] },
    () => null, async ({ page, check }) => {
    await check('live-region roles wrap article content instead of replacing the article role', async () => {
      assert.equal(await page.locator('article[role]').count(), 0)
      await page.getByRole('article', { name: 'Context summarization in progress' }).getByRole('status').waitFor()
      await page.getByRole('article', { name: 'Context summarization failed' }).getByRole('alert').waitFor()
    })
    await check('overflowing tool output is a named keyboard stop; short output is not', async () => {
      const group = page.locator('.tool-group > details')
      await group.locator(':scope > summary').press('Enter')
      const call = group.locator('.tool-bubble > details')
      if (!await call.evaluate((element) => element.open))
        await call.locator(':scope > summary').press('Enter')
      const output = page.getByRole('region', { name: 'stdout', exact: true })
      assert.equal(await output.getAttribute('tabindex'), '0')
      assert.ok(await output.evaluate((element) => element.scrollHeight > element.clientHeight))
      assert.equal(await page.locator('pre', { hasText: 'fixture failure' }).getAttribute('tabindex'), null)
      await output.focus()
      await page.keyboard.press('End')
      await output.evaluate((element) => new Promise((resolve, reject) => {
        const deadline = performance.now() + 2_000
        const poll = () => element.scrollTop > 0 ? resolve() : performance.now() > deadline ? reject(new Error('End did not scroll the focused output')) : requestAnimationFrame(poll)
        poll()
      }))
    })
    await check('a divider says how much smaller the context became, in tokens or bytes, and what it was', async () => {
      assert.match(await page.getByRole('article', { name: 'Context summarized', exact: true }).locator('summary').textContent(),
        /^Context summarized720 KiB → 120 KiB \(70% → 12%\) · \S/)
      assert.match(await page.getByRole('article', { name: 'Tool results summarized' }).locator('summary').textContent(), /^3 tool results summarized64 KiB → 2\.0 KiB · \S/)
      assert.match(await page.getByRole('article', { name: 'Conversation context cleared' }).textContent(), /^Context cleared.*You can still read it above\.$/)
      assert.equal(await page.getByRole('article', { name: 'Context summarization in progress' }).locator('.message-header span').textContent(),
        '900 tokens / 1K tokens (90.0%)')
    })
    await check('maintenance failures name their phase', async () => {
      assert.equal(await page.getByRole('alert', { name: 'Context maintenance failure' }).locator('.message-header span').textContent(), 'measurement phase')
    })
  })

  const cronRead = (request) => request.path === `/api/agents/${agentId}/cron-jobs`
  let schedulesOffline = true
  await scenario('Cron phone retry', 'cron', { agent: { id: agentId, name: 'Fixture agent' }, providers: [provider], providerPlugins: [providerPlugin] }, request => {
    if (cronRead(request)) return schedulesOffline ? { status: 503, json: { error: 'Schedules temporarily unavailable' } } : { json: [] }
    if (request.path === `/api/providers/${providerId}/models`) return { json: modelCatalog(request) }
    return null
  }, async ({ page, requests, check }) => {
    await check('a failed read is visible above the phone list and retries only the list', async () => {
      const retry = page.getByRole('button', { name: 'Retry loading jobs' })
      await page.getByRole('alert').filter({ hasText: 'Schedules temporarily unavailable' }).waitFor()
      assert.equal(await page.locator('[data-view="cron"]').getAttribute('data-pane'), 'rail')
      const before = requests.filter(cronRead).length
      schedulesOffline = false
      await retry.click()
      await page.getByText('No cron jobs yet.').waitFor()
      assert.deepEqual(requests.filter(cronRead).slice(before).map(r => r.method), ['GET'])
      assert.equal(await page.getByRole('alert').count(), 0)
      await page.getByRole('button', { name: 'Hide Cron jobs' }).click()
      await page.getByRole('button', { name: 'Schedule a prompt' }).click()
      await page.locator('#cron-prompt').waitFor()
    })
  }, { viewport: { width: 320, height: 568 } })
  await scenario('Cron polling', 'cron', { agent: { id: agentId, name: 'Fixture agent' }, providers: [provider], providerPlugins: [providerPlugin] }, (request) => {
    if (cronRead(request)) return { json: [] }
    return null
  }, async ({ page, requests, check }) => {
    await page.getByText('No cron jobs yet.', { exact: true }).waitFor()
    await page.waitForTimeout(150)
    await check('an empty schedule list is re-read once a minute, not every ten seconds', async () => {
      assert.equal(await countAfter(page, requests, cronRead, 15_000), 0)
      assert.equal(await countAfter(page, requests, cronRead, 46_000), 1)
    })
    await check('a hidden tab stops polling and refreshes once when shown', async () => {
      await setHidden(page, true)
      assert.equal(await countAfter(page, requests, cronRead, 180_000), 0)
      const before = requests.filter(cronRead).length
      await setHidden(page, false)
      await page.waitForTimeout(150)
      assert.equal(requests.filter(cronRead).length - before, 1)
    })
  }, { fakeClock: true })

  const runtimeRead = (request) => /\/runtime$/.test(request.path)
  await scenario('Channel polling', 'channels', { bindingsActive: false, agents: [{ id: agentId, name: 'Fixture agent' }], providers: [provider], providerPlugins: [providerPlugin] }, (request) => {
    if (request.path === '/api/channel-plugins') return { json: [{ ...channelPlugin, capabilityNames: ['inboundText', 'inboundGroupMessages'] }] }
    if (request.path === '/api/projects' && request.method === 'GET') return { json: [] }
    if (request.path === '/api/channel-accounts') return { json: [{ ...account(accountA, 'Primary', 'notRequired', true, 1), bindingCount: 0 }] }
    if (request.path === '/api/channel-bindings') return { json: [] }
    if (runtimeRead(request)) return { json: { accountId: accountA, status: 'ready', botId: null, botDisplayName: 'Fixture bot', lastError: null, connectedAt: null,
      updatedAt: null, pendingInbound: 0, failedInbound: 0, queuedOutbound: 0, failedOutbound: 0, indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 } }
    return null
  }, async ({ page, requests, check }) => {
    await page.getByText('ready · Fixture bot', { exact: true }).waitFor()
    await page.waitForTimeout(150)
    await check('a settled adapter runtime is re-read every 30 seconds, not every five', async () => {
      assert.equal(await countAfter(page, requests, runtimeRead, 20_000), 0)
      assert.equal(await countAfter(page, requests, runtimeRead, 11_000), 1)
    })
    await check('a hidden tab stops runtime polling', async () => {
      await setHidden(page, true)
      assert.equal(await countAfter(page, requests, runtimeRead, 120_000), 0)
      await setHidden(page, false)
      await page.waitForTimeout(150)
      assert.equal(requests.filter(runtimeRead).length > 0, true)
    })
  }, { fakeClock: true })

  const injectionRead = (request) => request.path === `/api/conversations/${agentId}/context-injections`
  await scenario('Show Injections polling', 'injections', { conversationId: agentId }, (request) => {
    if (injectionRead(request)) return { json: { injections: [], inputSpans: [], nextSequence: null } }
    return null
  }, async ({ page, requests, check }) => {
    await page.getByText('0 injections', { exact: true }).waitFor()
    await page.waitForTimeout(150)
    await check('an active run\'s record is re-read every five seconds while the page is visible', async () => {
      assert.equal(await countAfter(page, requests, injectionRead, 5_100), 1)
    })
    await check('a hidden tab stops the re-reads and reads once when shown again', async () => {
      await setHidden(page, true)
      assert.equal(await countAfter(page, requests, injectionRead, 60_000), 0)
      const before = requests.filter(injectionRead).length
      await setHidden(page, false)
      await page.waitForTimeout(150)
      assert.equal(requests.filter(injectionRead).length - before, 1)
    })
  }, { fakeClock: true })

  await scenario('Help', 'help', {}, () => null, async ({ page, check }) => {
    await check('the guide links to views this user can open', async () => {
      const guide = page.locator('#help-start')
      assert.equal(await guide.getByRole('link', { name: 'Chat', exact: true }).getAttribute('href'), '#/chat')
      assert.equal(await guide.getByRole('link', { name: /Settings|Channel Bindings/ }).count(), 0)
    })
    await check('every Help section is reachable from Help topics', async () => {
      const sections = await page.locator('.help-content section[id]').evaluateAll((elements) => elements.map((element) => element.id))
      const links = await page.getByRole('navigation', { name: 'Help topics' }).getByRole('link').evaluateAll((elements) => elements.map((element) => element.getAttribute('href')))
      assert.ok(sections.length >= 7)
      assert.deepEqual(links, sections.map((id) => '#' + id))
    })
    await check('filtering Help narrows topic links and leaves the article available', async () => {
      const search = page.getByRole('searchbox', { name: 'Filter help topics' })
      const links = page.getByRole('navigation', { name: 'Help topics' }).getByRole('link')
      const count = await links.count()
      await search.fill('ssh devices')
      assert.equal(await links.count(), 1)
      assert.equal(await links.first().getAttribute('href'), '#help-devices')
      await search.press('Enter')
      assert.equal(await page.evaluate(() => window.openedTopic), 'help-devices')
      assert.equal(await page.locator('.help-content section[id]').count(), count)
      await search.fill('')
      assert.equal(await links.count(), count)
    })
    await check('the scrolling Help article is a named keyboard stop; launch blocks are while they overflow', async () => {
      const article = page.getByRole('article', { name: 'Using Harness' })
      assert.equal(await article.getAttribute('tabindex'), '0')
      const blocks = () => page.locator('.help-content pre').evaluateAll((elements) => elements.map((element) => ({
        overflows: element.scrollWidth > element.clientWidth || element.scrollHeight > element.clientHeight,
        focusable: element.getAttribute('tabindex') === '0' && element.getAttribute('role') === 'region' && Boolean(element.getAttribute('aria-label')),
      })))
      for (const block of await blocks()) assert.equal(block.focusable, block.overflows)
      await page.setViewportSize({ width: 390, height: 844 })
      await page.waitForFunction(() => [...document.querySelectorAll('.help-content pre')].some((element) => element.getAttribute('tabindex') === '0'))
      for (const block of await blocks()) assert.equal(block.focusable, block.overflows)
      await page.getByRole('region', { name: 'TensorFold launch command', exact: true }).waitFor()
    })
  })
} catch (error) { failures.push(error) }
finally {
  for (const release of [...held]) release()
  const cleanup = await Promise.allSettled([browser?.close(), server?.close(), ownsHtml ? fs.unlink(htmlPath) : undefined])
  for (const result of cleanup) if (result.status === 'rejected') failures.push(result.reason)
}
const failed = results.filter((result) => !result.passed)
console.log(JSON.stringify({ environment: { node: process.version, chromium: chromiumVersion, developmentReact: true, strictMode: true, mockedHttp: true },
  passed: results.length - failed.length, failed: failed.length, results }, null, 2))
if (failed.length) failures.push(new Error(`${failed.length} view checks failed`))
if (failures.length) throw new AggregateError(failures, 'Standalone view verification failed.')
