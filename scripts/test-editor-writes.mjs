// Actual App in Chromium with loopback-only HTTP/SSE fixtures. Held write
// receipts verify newer drafts and accepted identities/revisions independently.
import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { companionFixtureBody } from './companion-test-fixture.mjs'
import { attentionPage } from './attention-test-fixture.mjs'
import { conversationList } from './conversation-list-fixture.mjs'
import { fixtureRoutes, fixtureStorageKey, installSessionRoutes, installFetchEventStreams } from './session-test-fixture.mjs'
import { WORKSPACE_NAVIGATION_KEY } from '../web/src/workspaceNavigation.ts'
import { isConversationState } from '../web/src/appState.ts'
import { sectionPool } from './smoke-pool-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const ids = Object.fromEntries(['agent', 'provider', 'account', 'binding', 'conversation', 'cron', 'newBinding', 'newCron', 'newProvider', 'newAccount', 'newConversation', 'cronZero', 'alternateConversation'].map((key, index) =>
  [key, `10000000-0000-4000-8000-${String(index + 1).padStart(12, '0')}`]))
const stamp = '2026-10-25T12:00:00Z'
const submittedCredential = 'synthetic-submitted-credential'
const laterCredential = 'synthetic-later-credential'
const field = label => ({ label, helpText: `${label} help.`, placeholder: null, required: true })
const provider = { id: ids.provider, name: 'Fixture provider', type: 'fixture', baseUrl: null, model: 'fixture-model',
  requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: {},
  isDefaultChat: true, isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false,
  isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false,
  isDefaultSkillLearning: false, credential: { configured: false, kind: 'none', username: null } }
const providerPlugin = { type: 'fixture', displayName: 'Fixture', capabilities: 0, capabilityNames: ['chat'],
  supportedPurposes: ['chat'], configurationFields: [] }
const catalog = { providerId: ids.provider, providerType: 'fixture', availability: 'available', error: null,
  models: [{ id: 'fixture-model', name: null, displayName: 'Fixture model', description: null,
    contextMaximum: 131072, supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: null, isDefault: true }] }
const channelPlugin = { type: 'fixture-chat', displayName: 'Fixture Chat',
  capabilityNames: ['authentication', 'inboundText', 'inboundGroupMessages'], configurationFields: [
    { key: 'serverUrl', label: 'Server URL', kind: 'httpUrl', required: true, helpText: 'Fixture adapter address.', minimum: null, maximum: null, maximumLength: 200 },
    { key: 'accessToken', label: 'Access token', kind: 'secret', required: true, helpText: 'Write-only fixture credential.', minimum: null, maximum: null, maximumLength: 200 },
  ],
  bindingPresentation: { helpText: 'Exact fixture routing.', displayName: field('Display name'), allowedUsers: field('Allowed users'),
    direct: null, group: { label: 'Channel', helpText: 'Fixture channel.', conversationId: field('Channel ID'),
      scopeId: field('Server ID'), threadId: null, subconversations: null }, discoverTopology: false } }
const initialAccount = { id: ids.account, name: 'Fixture account', type: 'fixture-chat',
  configuration: { serverUrl: 'https://fixture.invalid' }, authenticationState: 'authenticated', authenticationDisplayName: null,
  voiceFollowTargetUserId: null, enabled: true, revision: 1, createdAt: stamp, updatedAt: stamp, bindingCount: 1 }
const initialBinding = { id: ids.binding, accountId: ids.account, accountName: 'Fixture account', channelType: 'fixture-chat',
  agentId: ids.agent, agentName: 'Fixture agent', conversationId: ids.conversation, providerId: ids.provider,
  providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, displayName: 'Original binding',
  conversationKind: 'group', nativeScopeId: 'server-1', nativeConversationId: 'channel-1', nativeThreadId: null,
  routingMode: 'single', channelMode: 'text', requireAgentName: false, multiUser: false, voiceCoalescing: false, voiceStopPhrases: [], nodeRestricted: true, projectId: null, projectName: null, attachDiff: false,
  showThinking: true, showTokenUsage: true, enabled: true, nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: null, revision: 1,
  createdAt: stamp, updatedAt: stamp, disabledTools: [], activeMemory: false, activeMemorySummarize: 'agent', allowMemoryLookups: false, sidechatEnabled: false, allowedUsers: [{ id: 'access-entry-1', nativeUserId: 'user-1', displayName: null,
    enabled: true, createdAt: stamp, updatedAt: stamp }] }
const initialCron = { id: ids.cron, ownerUserId: 'fixture-user', agentId: ids.agent, prompt: 'Original cron prompt',
  intervalSeconds: 3600, maxRunDurationSeconds: 600, isolated: false, oneShot: false, nextRunAt: stamp,
  pending: false, revision: 1, createdAt: stamp, updatedAt: stamp, providerId: ids.provider,
  providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, lastRun: null }
const initialSettings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120,
  backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000,
  recentSummaryTargetCharacters: 8000,
  compactionEnableThinking: false, taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50,
  compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 }
let server, browser
// Scenarios run concurrently, each in its own browser context with its own fixture state; results keep their order.
const results = [], held = new Set(), scenarios = sectionPool()
// A context estimate is a read whose candidate travels in a POST body: it is not a write, and it
// must not take a held receipt meant for the write under test.
const isWrite = (method, path) => method !== 'GET' && path.startsWith('/api/') && !path.endsWith('/context-estimate')
// New beside Chats: with one agent it creates a conversation at once.
const startChat = page => page.locator('.workspace-rail').getByRole('button', { name: 'New conversation', exact: true })
// A gate is owned by the scenario that made it (`owned`) and by the run (`held`), so each can release its own.
function gate(owned) {
  let release, admit
  const promise = new Promise(resolve => { release = resolve })
  const admitted = new Promise(resolve => { admit = resolve })
  const entry = { promise, admitted, admit, release: () => { held.delete(entry); owned.delete(entry); release() } }; held.add(entry); owned.add(entry)
  return entry
}

function scenario(...args) {
  const index = results.length
  results.push(null)
  scenarios.add(() => runScenario(index, ...args))
}

async function runScenario(index, name, view, body, configure = () => {}) {
  if (process.env.HARNESS_TEST_EDITOR_WRITES_SCOPE === 'uploads' && !name.startsWith('upload ')) return
  if (process.env.HARNESS_TEST_EDITOR_WRITES_SCOPE === 'causality' && !name.startsWith('binding causal') && !name.startsWith('account causal')) return
  if (process.env.HARNESS_TEST_EDITOR_WRITES_SCOPE === 'scopes' && !name.startsWith('execution scopes ')) return
  const page = await browser.newPage({ viewport: { width: 1400, height: 1000 } })
  page.setDefaultTimeout(12_000)
  const errors = [], writes = [], requests = [], owned = new Set(), ownedGate = () => gate(owned)
  const state = { bindings: [structuredClone(initialBinding)], jobs: [structuredClone(initialCron)],
    providers: [structuredClone(provider)], accounts: [structuredClone(initialAccount)], createdConversations: [],
    settings: structuredClone(initialSettings), conversationTitle: 'Original conversation', nextWrite: null, nextReceipt: null, nextLocation: undefined,
    nextConcurrentWrite: false }
  Object.assign(state, { staged: { [ids.conversation]: [], [ids.alternateConversation]: [] }, uploadAttempts: 0, storedUploads: 0,
    failUploadAt: 0, uploadFailureMode: null, nextStagedRead: null, failConversationDirectory: false, conversationMissing: false, agentDeleted: false })
  state.scopeValues = { [ids.conversation]: { selectionRequired: false, scopes: [] }, [ids.alternateConversation]: { selectionRequired: false, scopes: [] } }
  configure(state, ownedGate)
  const origin = `http://127.0.0.1:${server.httpServer.address().port}`
  page.on('pageerror', error => errors.push(error.message))
  page.on('console', message => {
    if (message.text().includes(submittedCredential) || message.text().includes(laterCredential)) errors.push('A synthetic credential literal was logged.')
  })
  await page.addInitScript(installFetchEventStreams)
  // The tab had this conversation open; a reload keeps what the page itself saved since.
  await page.addInitScript(([key, value]) => { if (sessionStorage.getItem(key) === null) sessionStorage.setItem(key, value) },
    [fixtureStorageKey(WORKSPACE_NAVIGATION_KEY), JSON.stringify({ view: 'chat', agentId: ids.agent, conversationId: ids.conversation,
      settingsSection: 'connections', settingsRegistry: 'providers' })])
  await page.addInitScript(() => {
    // This audit targets HTTP editor ownership, not live event transport.
    const sources = []
    window.EventSource = class extends EventTarget {
      constructor(url) { super(); this.url = url; this.closed = false; sources.push(this); queueMicrotask(() => { if (!this.closed) this.onopen?.(new Event('open')) }) }
      close() { this.closed = true }
    }
    window.__conversationsChanged = change => {
      for (const source of sources) if (!source.closed && source.url.includes('/notifications/events'))
        source.dispatchEvent(new MessageEvent('conversations-changed', { data: JSON.stringify(change) }))
    }
    window.__editorSnapshot = value => {
      let count = 0
      for (const source of sources) if (!source.closed && source.url.includes(`/conversations/${value.conversationId}/`)) {
        source.dispatchEvent(new MessageEvent('conversation-state', { data: JSON.stringify(value) })); count++
      }
      return count
    }
  })
  if (state.controlledScopeBodies) await page.addInitScript(() => {
    const nativeFetch = window.fetch.bind(window)
    window.__scopeBodies = { holdNext: true, held: [] }
    window.fetch = async (...args) => {
      const response = await nativeFetch(...args)
      const url = new URL(typeof args[0] === 'string' ? args[0] : args[0].url, location.origin)
      if (!url.pathname.endsWith('/execution-scopes') || !window.__scopeBodies.holdNext) return response
      window.__scopeBodies.holdNext = false
      // Native fetch and JSON consumption complete before this held value.
      // Aborting the completed reader cannot retract a queued success.
      const value = await response.json()
      const copy = Response.json(value, { status: response.status, headers: response.headers })
      copy.json = () => new Promise(resolve => { window.__scopeBodies.held.push(() => resolve(value)) })
      return copy
    }
  })
  if (state.controlledBindingBodies || state.controlledAccountBodies) await page.addInitScript(resource => {
    const nativeFetch = window.fetch.bind(window)
    window.__bindingBodies = { armed: false, read: null, write: null, fresh: null, captureFresh: false, ready: [], trace: [] }
    window.fetch = async (...args) => {
      const response = await nativeFetch(...args)
      const control = window.__bindingBodies
      const url = new URL(typeof args[0] === 'string' ? args[0] : args[0].url, location.origin)
      const method = args[1]?.method ?? 'GET'
      if (!control.armed) {
        if (!(control.captureFresh && method === 'GET' && url.pathname === resource)) return response
        control.captureFresh = false
        const value = await response.json()
        const copy = Response.json(value, { status: response.status, headers: response.headers })
        copy.json = () => new Promise(resolve => { control.fresh = () => resolve(value) })
        return copy
      }
      if (url.pathname === resource && (method === 'GET' && !control.read || method === 'POST' && !control.write)) {
        const value = await response.json()
        const copy = Response.json(value, { status: response.status, headers: response.headers })
        const role = method === 'GET' ? 'read' : 'write'
        copy.json = () => new Promise(resolve => {
          control[role] = () => { control.trace.push(`${role} resolved`); resolve(value) }
        })
        return copy
      }
      if (method === 'GET' && url.pathname !== resource && ['/api/channel-plugins', '/api/channel-accounts', '/api/channel-bindings'].includes(url.pathname)) {
        const read = response.json.bind(response)
        response.json = async () => {
          const value = await read()
          control.ready.push(url.pathname)
          return value
        }
      }
      return response
    }
  }, state.controlledAccountBodies ? '/api/channel-accounts' : '/api/channel-bindings')
  await page.route(fixtureRoutes(origin), async route => {
    const request = route.request(), url = new URL(request.url()), p = url.pathname, method = request.method()
    if (url.origin !== origin) { errors.push(`External request ${url.origin}`); return route.abort() }
    requests.push({ path: p, method })
    const attachmentRoute = /^\/api\/conversations\/([^/]+)\/attachments(?:\/([^/]+))?$/.exec(p)
    let upload = null
    if (attachmentRoute && method === 'POST') {
      const form = await new Request('http://owned-fixture.invalid/upload', { method: 'POST',
        headers: { 'Content-Type': request.headers()['content-type'] }, body: request.postDataBuffer() }).formData()
      const file = form.get('file')
      upload = { fileName: file.name, byteLength: file.size }
      state.uploadAttempts++
    }
    let receipt = null
    let creationLocation
    let concurrentWrite = false
    if (isWrite(method, p)) {
      const body = upload ?? (request.postData() === null ? null : request.postDataJSON())
      writes.push({ path: p, method, body: p.endsWith('/authentication') ? {
        credentialKeys: Object.keys(body.credentials), submittedLiteralMatched: body.credentials.accessToken === submittedCredential,
      } : body })
      receipt = state.nextReceipt; state.nextReceipt = null
      if (upload && state.failUploadAt === state.uploadAttempts) receipt = state.uploadFailureMode
      creationLocation = state.nextLocation; state.nextLocation = undefined
      concurrentWrite = state.nextConcurrentWrite; state.nextConcurrentWrite = false
      const pending = state.nextWrite; state.nextWrite = null
      if (pending) { pending.admit(); await pending.promise }
    }
    // Mutation routes below first apply their owned fixture state, then publish
    // this controlled receipt. A broken receipt does not undo the fixture write.
    const json = (value, status = 200, headers = {}) => receipt === 'malformed'
      ? route.fulfill({ status, headers, contentType: 'application/json', body: '{' })
      : route.fulfill({ status, headers, json: receipt === 'invalidDto' ? { unexpectedDto: true }
        : receipt === 'wrongAccountType' ? { ...value, type: 'fixture-chat-two' }
          : receipt === 'wrongCronAgent' ? { ...value, agentId: 'foreign-agent' }
            : receipt === 'wrongCronId' ? { ...value, id: ids.cronZero, revision: 0, prompt: 'Existing zero revision job' } : value })
    if (p === '/api/health/live') return json({ status: 'live' })
    if (p === '/api/health/ready') return json({ status: 'ready', database: 'ready' })
    if (p === '/api/me') return json({ id: 'fixture-user', displayName: 'Fixture user' })
    // Runtime reads the instance Chat default's context window when the shell's status names another provider.
    if (/^\/api\/providers\/[^/]+\/status$/.test(p)) return json({ providerId: p.split('/')[3], status: 'reachable', detail: null,
      metadata: { capability: { status: 'available', contextMaximum: 131072 }, compatibility: { status: 'compatible', detail: null } } })
    if (p === '/api/provider/status') return json({ provider: 'Fixture', model: 'fixture-model', status: 'reachable',
      contextMaximum: 131072, contextCapabilityStatus: 'available', compatibilityStatus: 'compatible',
      reservedCompletionTokens: state.settings.reservedCompletionTokens, exactPromptCountingStatus: 'not_probed' })
    if (p === '/api/providers') {
      if (method === 'POST') {
        const created = { ...provider, ...request.postDataJSON(), id: ids.newProvider, isDefaultChat: false }
        state.providers.push(created); return json(created, 201)
      }
      return json(state.providers.map(item => ({ ...item, scope: 'instance' })))
    }
    if (p === '/api/admin/providers') return json({ providers: state.providers, unavailableDefaultRoles: [] })
    if (p === '/api/provider-plugins') return json([providerPlugin])
    if (p === `/api/providers/${ids.provider}/models`) return json(catalog)
    if (p === '/api/agents') return json(state.agentDeleted ? [] : [{ id: ids.agent, ownerUserId: 'fixture-user', name: 'Fixture agent', systemPrompt: '' }])
    if (p === `/api/agents/${ids.agent}` && method === 'DELETE') {
      state.agentDeleted = true
      return route.fulfill({ status: 204 })
    }
    if (p === '/api/notifications/state/v2') return json(attentionPage(url))
    if (p === '/api/push/configuration') return json({ available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true })
    if (p === '/api/https') return json({ supported: false, configured: false, state: 'unavailable', hostname: null })
    if (p === '/api/storage') return json({ error: 'Storage outside this fixture.' }, 503)
    if (p === '/api/skills/settings') return json({ mode: 'shadow' })
    if (p === '/api/settings/subagents') return json({ activeChildrenPerAgent: 4, creationsPerRun: 32, activationMinutes: 60,
      retirementMinutes: 60, waitTimeoutMinutes: 60, maxDepth: 1, activeMembersPerTeam: 8, messagesPerTurn: 200, messagesPerActivation: 20,
      teamTokenBudget: 0, revision: 0 })
    if (p === '/api/settings') {
      if (method === 'PUT') {
        const { expectedRevision, ...values } = request.postDataJSON()
        assert.equal(expectedRevision, state.settings.revision)
        state.settings = { ...values, revision: expectedRevision + 1 }
      }
      return json(state.settings)
    }
    const conversation = () => ({ id: ids.conversation, ownerUserId: 'fixture-user', agentId: ids.agent,
      title: state.conversationTitle, providerId: ids.provider, providerName: 'Fixture provider',
      selectedModel: 'fixture-model', reasoningEffort: null, projectId: null, parentConversationId: null })
    if (p === '/api/projects') return json([])
    if (p === '/api/conversations') {
      if (state.failConversationDirectory) return json({ error: 'Controlled conversation read failure.' }, 503)
      const list = conversationList(url, view === 'chat' ? [...(state.conversationMissing ? [] : [conversation()]),
        { ...conversation(), id: ids.alternateConversation, title: 'Other conversation' },
        ...(state.hideCreatedChat ? [] : state.createdConversations)] : [])
      // A page need not show every conversation; asked for by its ID, one that exists is always there.
      return json(url.searchParams.has('ids') ? list : { ...list, conversations: list.conversations.filter(item => item.id !== state.unlistedConversation) })
    }
    if (p === `/api/agents/${ids.agent}/conversations` && method === 'POST') {
      // A later creation is another conversation: an ID that was reported missing never comes back.
      const created = { ...conversation(), id: ids.newConversation.slice(0, -4) + String(Number(ids.newConversation.slice(-4)) + 1000 * state.createdConversations.length).padStart(4, '0'),
        title: request.postDataJSON().title }
      state.createdConversations.push(created)
      return json(created, 201, creationLocation ? { Location: creationLocation } : {})
    }
    if (p === `/api/conversations/${ids.conversation}` && method === 'DELETE') {
      state.conversationMissing = true
      return route.fulfill({ status: 204 })
    }
    if (p === `/api/conversations/${ids.conversation}` && method === 'PUT') {
      state.conversationTitle = request.postDataJSON().title
      return json(conversation())
    }
    if (attachmentRoute) {
      const [, scope, attachmentId] = attachmentRoute
      if (method === 'GET') {
        const snapshot = structuredClone(state.staged[scope] ?? [])
        const pending = state.nextStagedRead; state.nextStagedRead = null
        if (pending) { pending.admit(); await pending.promise }
        return json(snapshot).catch(error => { if (!request.failure() && !page.isClosed()) throw error })
      }
      if (method === 'DELETE') {
        state.staged[scope] = (state.staged[scope] ?? []).filter(row => row.id !== attachmentId)
        return route.fulfill({ status: 204 })
      }
      if (upload) {
        if ((state.staged[scope] ?? []).length >= 6) return json({ error: 'Controlled 6-file staging limit.' }, 413)
        const id = `20000000-0000-4000-8000-${String(++state.storedUploads).padStart(12, '0')}`
        const stored = { id, ...upload, kind: 'file', mediaType: 'text/plain', previewable: false,
          sha256: 'a'.repeat(64), workspacePath: `inbox/${id}/${upload.fileName}`, createdAt: stamp }
        state.staged[scope] = [...(state.staged[scope] ?? []), stored]
        if (receipt === 'transportUnknown') return route.abort('failed')
        if (receipt === 'confirmed503' || receipt === 'unconfirmed503' || receipt === 'malformed503') return json({
          error: 'Original publication or database-retirement warning.', attachmentId: id, workspacePath: stored.workspacePath,
          publicationConfirmed: receipt === 'malformed503' ? 'true' : receipt === 'confirmed503', publicationUnconfirmed: receipt === 'unconfirmed503',
        }, 503)
        const location = creationLocation === undefined ? `/api/conversations/${scope}/attachments/${id}` : creationLocation
        const value = receipt === 'wrongAttachmentId' ? { ...stored, id: '30000000-0000-4000-8000-000000000099' } : stored
        return json(value, 201, location ? { Location: location } : {}).catch(error => { if (!request.failure() && !page.isClosed()) throw error })
      }
    }
    if (p.startsWith('/api/conversations/')) {
      const tail = p.split('/').at(-1)
      if (tail === 'history-window') return json({ fromRunId: null })
      if (tail === 'messages' && state.firstMessage && p === `/api/conversations/${ids.conversation}/messages`)
        return json([{ id: '40000000-0000-4000-8000-000000000001', conversationId: ids.conversation, role: 'user',
          content: state.firstMessage, createdAt: stamp, runId: null, runSequence: null }])
      if (['messages', 'reasoning-messages', 'runs', 'tool-executions', 'exec-jobs', 'attachments', 'compactions'].includes(tail)) return json([])
      if (tail === 'execution-scopes') return json(state.scopeValues[p.split('/')[3]] ?? { selectionRequired: false, scopes: [] })
      if (tail === 'context-estimate') return json({ contextMaximum: 131072, promptTokens: 100,
        currentPromptTokens: 100, candidateMessageTokens: 0, availableTokens: 130972 })
      // The header's MCP control reads the conversation's (here empty) MCP selection.
      if (tail === 'mcp' && method === 'GET') return json({ readOnly: false, servers: [], totals: { enabledTools: 0, tokenEstimate: 0 } })
    }
    // Channels offers coding projects for a binding (none here).
    if (p === '/api/projects' && method === 'GET') return json([])
    if (p === '/api/channel-plugins') return json([channelPlugin, { ...channelPlugin, type: 'fixture-chat-two', displayName: 'Fixture Chat Two' }])
    const authentication = /^\/api\/channel-accounts\/([^/]+)\/authentication$/.exec(p)
    if (authentication) {
      const account = state.accounts.find(account => account.id === authentication[1])
      if (!account) return json({ error: 'The submitted account was removed while authentication was pending.' }, 409)
      if (method === 'PUT') { account.authenticationState = 'authenticated'; account.revision++ }
      return json({ accountId: account.id, authenticated: account.authenticationState === 'authenticated',
        state: account.authenticationState, displayName: null, enabled: account.enabled, revision: account.revision })
    }
    if (/^\/api\/channel-accounts\/[^/]+\/runtime$/.test(p)) return json({ accountId: p.split('/')[3], status: 'ready',
      botId: null, botDisplayName: null, lastError: null, connectedAt: null, updatedAt: null,
      pendingInbound: 0, failedInbound: 0, queuedOutbound: 0, failedOutbound: 0,
      indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 })
    if (p === '/api/channel-accounts') {
      if (method === 'POST') {
        const created = { ...initialAccount, ...request.postDataJSON(), id: ids.newAccount,
          authenticationState: 'unconfigured', enabled: false, bindingCount: 0, revision: 0 }
        state.accounts.push(created); return json(created, 201)
      }
      return json(state.accounts.map(account => ({ ...account, bindingCount: state.bindings.filter(binding => binding.accountId === account.id).length })))
    }
    if (p === '/api/channel-bindings' && method === 'GET') return json(state.bindings)
    // Opening a binding reads its channel name; this fixture's adapter has no directory.
    if (/^\/api\/channel-bindings\/[^/]+\/channel-name$/.test(p) && method === 'GET') return json({ name: null, observedAt: null, state: 'none' })
    if (p === '/api/channel-bindings' && method === 'POST' || p.startsWith('/api/channel-bindings/') && method === 'PUT') {
      const values = request.postDataJSON(), current = state.bindings.find(binding => binding.id === p.split('/').at(-1))
      if (method === 'PUT' && values.expectedRevision !== current.revision)
        return json({ error: 'Controlled binding revision conflict.' }, 409)
      const saved = { ...initialBinding, ...values, id: method === 'POST' ? ids.newBinding : current.id, selectedModel: values.model,
        allowedUsers: values.allowedUsers.map((user, index) => ({ ...user, id: `access-entry-${index + 1}`, createdAt: stamp, updatedAt: stamp })),
        revision: method === 'PUT' ? current.revision + 1 : 0 }
      state.bindings = [...state.bindings.filter(binding => binding.id !== saved.id), saved]
      const external = concurrentWrite ? { ...saved, revision: saved.revision + 1, displayName: 'External binding revision',
        allowedUsers: [...saved.allowedUsers, { id: 'external-access-entry', nativeUserId: 'external-user', displayName: 'External access',
          enabled: true, createdAt: stamp, updatedAt: stamp }] } : null
      if (external) state.bindings = state.bindings.map(binding => binding.id === external.id ? external : binding)
      return json(receipt === 'laterRevision' ? external : saved, method === 'POST' ? 201 : 200)
    }
    if (p === `/api/agents/${ids.agent}/cron-jobs` && method === 'GET') return json(state.jobs)
    // The cron editor's "Deliver results to" channels: this agent has none.
    if (p === `/api/agents/${ids.agent}/cron-delivery-channels` && method === 'GET') return json({ items: [] })
    if (p === `/api/agents/${ids.agent}/cron-jobs` && method === 'POST' || p.startsWith('/api/cron-jobs/') && method === 'PUT') {
      const values = request.postDataJSON(), current = state.jobs.find(job => job.id === p.split('/').at(-1))
      if (method === 'PUT' && values.expectedRevision !== current.revision)
        return json({ error: 'Controlled Cron revision conflict.' }, 409)
      const saved = { ...initialCron, ...values, id: method === 'POST' ? ids.newCron : current.id, selectedModel: values.model, revision: method === 'PUT' ? current.revision + 1 : 0 }
      state.jobs = [...state.jobs.filter(job => job.id !== saved.id), saved]
      const external = concurrentWrite ? { ...saved, revision: saved.revision + 1, prompt: 'External cron revision' } : null
      if (external) state.jobs = state.jobs.map(job => job.id === external.id ? external : job)
      const location = method === 'POST' ? creationLocation === undefined ? `/api/cron-jobs/${saved.id}` : creationLocation : null
      return json(receipt === 'laterRevision' ? external : saved, method === 'POST' ? 201 : 200, location ? { Location: location } : {})
    }
    // The node controls in the header and the binding and cron forms, for a Harness with no devices.
    const companion = companionFixtureBody(p, method)
    if (companion) return json(companion)
    errors.push(`Unexpected API ${method} ${p}`)
    return json({ error: 'Unexpected fixture route.' }, 404)
  })
  await installSessionRoutes(page)
  // No conversation here waits on a timer (pendingWake.ts).
  await page.route('**/api/conversations/*/pending-wake', (route) => route.fulfill({ json: { wake: null } }))
  const holdNext = () => { const pending = ownedGate(); state.nextWrite = pending; return pending }
  const submit = async button => {
    // Observe both failures even when the control never becomes clickable.
    await Promise.all([
      page.waitForRequest(request => isWrite(request.method(), new URL(request.url()).pathname)),
      button.click(),
    ])
  }
  const release = async pending => {
    const response = page.waitForResponse(response => isWrite(response.request().method(), new URL(response.url()).pathname))
    pending.release(); await response
    await page.waitForFunction(() => !document.body.textContent.includes('Saving…'))
  }
  try {
    await page.goto(`${origin}/#/${view}`)
    await body({ page, state, writes, requests, holdNext, release, submit, gate: ownedGate })
    assert.deepEqual(errors, [])
    results[index] = { check: name, passed: true }
  } catch (error) { results[index] = { check: name, passed: false, error: error.stack, writes, errors,
    rendered: (await page.locator('body').textContent()).slice(0, 5000) } }
  finally { for (const pending of [...owned]) pending.release(); await page.close() }
}

try {
  server = await createServer({ root: root + '/web', server: { host: '127.0.0.1', port: 0 }, logLevel: 'error' }); await server.listen()
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  for (const creating of [false, true]) {
    await scenario(`binding ${creating ? 'creation' : 'update'} retains newer draft and saves again using the accepted ID/revision`, 'channel-bindings', async ({ page, state, writes, holdNext, release, submit }) => {
      await page.getByRole('button', { name: 'Edit Original binding', exact: true }).waitFor()
      if (creating) await page.getByRole('button', { name: /Add binding/ }).click()
      else await page.getByRole('button', { name: 'Edit Original binding', exact: true }).click()
      await page.locator('#channel-binding-name').fill('Submitted binding')
      if (creating) {
        await page.getByLabel('Server ID', { exact: false }).fill('server-1')
        await page.getByLabel('Channel ID', { exact: false }).fill('new-channel-1')
        await page.getByLabel('Allowed users', { exact: false }).fill('user-1')
      }
      const save = () => page.getByRole('button', { name: creating && writes.length === 0 ? 'Create binding' : 'Save binding', exact: true })
      const pending = holdNext()
      await submit(save())
      await page.locator('#channel-binding-name').fill('Newer binding draft')
      await release(pending)
      await page.getByRole('status').filter({ hasText: 'Submitted binding settings saved. Newer edits remain unsaved.' }).waitFor()
      assert.equal(state.bindings.find(binding => binding.id === (creating ? ids.newBinding : ids.binding)).displayName, 'Submitted binding')
      assert.equal(await page.locator('#channel-binding-name').inputValue(), 'Newer binding draft')
      await page.getByRole('button', { name: 'Save binding', exact: true }).click()
      await page.waitForFunction(() => document.querySelector('#channel-binding-panel').hidden)
      assert.deepEqual(writes.map(write => write.method), [creating ? 'POST' : 'PUT', 'PUT'])
      assert.equal(writes[1].body.expectedRevision, creating ? 0 : 2)
      assert.equal(state.bindings.find(binding => binding.id === (creating ? ids.newBinding : ids.binding)).displayName, 'Newer binding draft')
      assert.equal(writes[1].path, `/api/channel-bindings/${creating ? ids.newBinding : ids.binding}`)
      if (creating) assert.deepEqual(state.bindings.find(binding => binding.id === ids.binding), initialBinding)
    })
    await scenario(`cron ${creating ? 'creation' : 'update'} retains newer prompt/timing and advances the accepted revision`, 'cron', async ({ page, state, writes, holdNext, release }) => {
      await page.getByRole('button').filter({ hasText: 'Original cron prompt' }).waitFor()
      if (creating) await page.getByRole('button', { name: /Add cron job/ }).click()
      else await page.getByRole('button').filter({ hasText: 'Original cron prompt' }).click()
      await page.locator('#cron-prompt').fill('Submitted cron prompt')
      const pending = holdNext()
      await page.waitForFunction(() => !document.querySelector('#cron-model').disabled)
      await page.getByRole('button', { name: 'Save job', exact: true }).click()
      await page.locator('#cron-prompt').fill('Newer cron draft')
      await page.locator('#cron-cadence-minutes').fill('17')
      await release(pending)
      await page.getByRole('status').filter({ hasText: /Newer edits remain unsaved/ }).waitFor()
      assert.equal(state.jobs.find(job => job.id === (creating ? ids.newCron : ids.cron)).prompt, 'Submitted cron prompt')
      assert.equal(await page.locator('#cron-prompt').inputValue(), 'Newer cron draft')
      assert.equal(await page.locator('#cron-cadence-minutes').inputValue(), '17')
      await page.waitForFunction(() => !document.querySelector('#cron-model').disabled)
      await page.getByRole('button', { name: 'Save job', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Scheduled job updated.' }).waitFor()
      assert.deepEqual(writes.map(write => write.method), [creating ? 'POST' : 'PUT', 'PUT'])
      assert.equal(writes[1].body.expectedRevision, creating ? 0 : 2)
      assert.equal(state.jobs.find(job => job.id === (creating ? ids.newCron : ids.cron)).prompt, 'Newer cron draft')
      assert.equal(writes[1].path, `/api/cron-jobs/${creating ? ids.newCron : ids.cron}`)
      if (creating) assert.deepEqual(state.jobs.find(job => job.id === ids.cron), initialCron)
    })
  }
  await scenario('a cron job changed elsewhere is followed by an untouched form and never replaced by edits without being asked', 'cron', async ({ page, state, writes, submit }) => {
    const changeElsewhere = prompt => { state.jobs = state.jobs.map(job => job.id === ids.cron ? { ...job, prompt, revision: job.revision + 1 } : job) }
    // The next read of the list, without waiting for the idle poll.
    const returnToPage = () => page.evaluate(() => {
      Object.defineProperty(document, 'hidden', { configurable: true, value: true })
      document.dispatchEvent(new Event('visibilitychange'))
      delete document.hidden
      document.dispatchEvent(new Event('visibilitychange'))
    })
    const prompt = page.locator('#cron-prompt'), changed = page.getByRole('region', { name: 'Changed elsewhere' })
    await page.getByRole('button').filter({ hasText: 'Original cron prompt' }).click()
    changeElsewhere('Second cron prompt')
    await returnToPage()
    await page.waitForFunction(() => document.querySelector('#cron-prompt')?.value === 'Second cron prompt')
    assert.equal(await changed.count(), 0)

    await prompt.fill('My cron prompt')
    changeElsewhere('Third cron prompt')
    await submit(page.getByRole('button', { name: 'Save job', exact: true }))
    await changed.getByRole('alert').getByText(/was changed elsewhere after you opened it/).waitFor()
    assert.equal(writes[0].body.expectedRevision, 2)
    assert.equal(await prompt.inputValue(), 'My cron prompt')
    await page.waitForFunction(() => document.activeElement !== document.body)
    await changed.getByRole('button', { name: 'Keep my edits and replace that change' }).click()
    assert.equal(await prompt.evaluate(element => element === document.activeElement), true)
    assert.equal(await changed.count(), 0)
    await submit(page.getByRole('button', { name: 'Save job', exact: true }))
    await page.getByRole('status').filter({ hasText: 'Scheduled job updated.' }).waitFor()
    assert.equal(writes[1].body.expectedRevision, 3)
    assert.equal(state.jobs.find(job => job.id === ids.cron).prompt, 'My cron prompt')

    await prompt.fill('Edits to drop')
    changeElsewhere('Fifth cron prompt')
    await returnToPage()
    await changed.getByRole('button', { name: 'Discard my edits and show it' }).click()
    assert.equal(await prompt.inputValue(), 'Fifth cron prompt')
    assert.equal(writes.length, 2)
  })
  await scenario('runtime save retains newer numeric draft across navigation and advances its expected revision', 'settings', async ({ page, state, writes, holdNext, release, submit }) => {
    await page.getByRole('button', { name: 'Runtime Context and command limits', exact: true }).click()
    await page.locator('#settings-reserve-tokens').fill('6000')
    const pending = holdNext()
    await submit(page.getByRole('button', { name: 'Save runtime settings', exact: true }))
    await page.locator('#settings-reserve-tokens').fill('7000')
    await page.locator('#settings-foreground-exec-seconds').fill('250')
    await page.getByRole('button', { name: 'Agents', exact: true }).click()
    await page.getByRole('button', { name: 'Settings', exact: true }).click()
    await release(pending)
    await page.getByRole('status').filter({ hasText: 'Submitted runtime settings saved. Newer edits remain unsaved.' }).waitFor()
    assert.equal(state.settings.reservedCompletionTokens, 6000)
    assert.equal(await page.locator('#settings-reserve-tokens').inputValue(), '7000')
    assert.equal(await page.locator('#settings-foreground-exec-seconds').inputValue(), '250')
    await page.getByRole('button', { name: 'Save runtime settings', exact: true }).click()
    await page.getByRole('status').filter({ hasText: 'Saved. New provider calls' }).waitFor()
    assert.deepEqual(writes.map(write => write.body.expectedRevision), [7, 8])
    assert.equal(state.settings.reservedCompletionTokens, 7000)
    assert.equal(state.settings.foregroundExecTimeoutSeconds, 250)
  })
  await scenario('automatic naming never replaces a title being typed, and Reset restores the accepted title', 'chat', async ({ page, state, writes, release }) => {
    await page.getByText('Manage selected', { exact: true }).click()
    const title = page.locator('.edit-form input')
    await page.getByText(state.firstMessage, { exact: true }).first().waitFor()
    await title.fill('My unsaved title')
    const save = page.getByRole('button', { name: 'Save title', exact: true })
    assert.equal(await save.isDisabled(), true, 'a rename must wait for the automatic title write')
    await release(state.heldTitle)
    await page.getByRole('heading', { name: state.firstMessage, exact: true }).first().waitFor()
    assert.equal(await title.inputValue(), 'My unsaved title')
    assert.equal(await save.isEnabled(), true)
    await page.getByRole('button', { name: 'Reset title', exact: true }).click()
    assert.equal(await title.inputValue(), state.firstMessage)
    assert.equal(await save.isDisabled(), true)
    assert.deepEqual(writes.map(item => item.body), [{ title: state.firstMessage }])
  }, (state, hold) => {
    state.conversationTitle = 'New conversation'
    state.firstMessage = 'Outline the release'
    state.nextWrite = state.heldTitle = hold()
  })

  await scenario('conversation rename retains a newer title while publishing the saved title in the directory', 'chat', async ({ page, state, writes, holdNext, release }) => {
    await page.getByText('Manage selected', { exact: true }).click()
    const title = page.locator('.edit-form input')
    await title.fill('Submitted title')
    const pending = holdNext()
    await page.getByRole('button', { name: 'Save title', exact: true }).click()
    await title.fill('Newer title draft')
    await release(pending)
    await page.getByRole('status').filter({ hasText: 'Earlier title saved; newer edits remain unsaved.' }).waitFor()
    assert.equal(state.conversationTitle, 'Submitted title')
    assert.equal(await title.inputValue(), 'Newer title draft')
    await page.getByRole('complementary', { name: 'Conversations' }).getByRole('button', { name: 'Submitted title', exact: true }).waitFor()
    await page.getByRole('button', { name: 'Save title', exact: true }).click()
    await page.getByText('Saved.', { exact: true }).waitFor()
    assert.equal(state.conversationTitle, 'Newer title draft')
    assert.equal(writes.length, 2)
  })

  for (const chooseAnother of [false, true]) {
    await scenario(`phone creation ${chooseAnother ? 'respects a later selection' : 'opens the new conversation ready to type'}`, 'chat', async ({ page, state, writes, holdNext, release, submit }) => {
      await page.locator('#message').waitFor()
      await page.setViewportSize({ width: 390, height: 844 })
      await page.getByRole('button', { name: 'Conversations', exact: true }).click()
      const pending = holdNext()
      await submit(startChat(page))
      await pending.admitted
      const other = 'Other conversation'
      if (chooseAnother) {
        await page.getByRole('complementary', { name: 'Conversations' }).getByRole('button', { name: other, exact: true }).click()
        await page.getByRole('heading', { name: other, exact: true }).waitFor()
        await page.locator('#message').fill('Keep this draft')
      }
      await release(pending)
      await page.waitForFunction(() => !document.querySelector('.rail-new[aria-label="New conversation"]')?.disabled)
      await page.getByRole('heading', { name: chooseAnother ? other : 'New conversation', exact: true }).waitFor()
      if (!chooseAnother) await page.waitForFunction(() => document.activeElement?.id === 'message')
      assert.equal(await page.locator('#message').isVisible(), true)
      assert.equal(await page.locator('#message').inputValue(), chooseAnother ? 'Keep this draft' : '')
      assert.deepEqual(state.createdConversations.map(conversation => conversation.id), [ids.newConversation])
      assert.equal(writes.length, 1)
    })
  }

  await scenario('a created chat whose details cannot be read opens on Retry without repeating creation', 'chat', async ({ page, state, writes }) => {
    await page.locator('#message').waitFor()
    await page.setViewportSize({ width: 320, height: 568 })
    state.failConversationDirectory = true
    state.nextReceipt = 'malformed'
    state.nextLocation = `/api/conversations/${ids.newConversation}`
    await page.locator('.workspace-pane-actions').getByRole('button', { name: /^New chat with/ }).click()
    const failure = page.getByRole('alert').filter({ hasText: 'Controlled conversation read failure.' })
    await failure.waitFor()
    assert.match(await failure.textContent(), /The conversation could not be opened/)
    assert.equal(await page.locator('#messages-title').textContent(), 'Original conversation', 'the shown conversation stays')
    assert.equal(await page.evaluate(() => document.activeElement?.id === 'message'), false)
    state.failConversationDirectory = false
    await failure.getByRole('button', { name: 'Retry', exact: true }).click()
    await page.getByRole('heading', { name: 'New conversation', exact: true }).waitFor()
    await page.waitForFunction(() => document.activeElement?.id === 'message')
    assert.equal(await failure.count(), 0)
    assert.deepEqual(state.createdConversations.map(row => row.id), [ids.newConversation])
    assert.equal(writes.length, 1)
  })

  await scenario('phone title editing stays in the rail', 'chat', async ({ page, state }) => {
    await page.locator('#message').waitFor()
    await page.setViewportSize({ width: 390, height: 844 })
    await page.getByRole('button', { name: 'Conversations', exact: true }).click()
    await page.getByText('Manage selected', { exact: true }).click()
    await page.locator('.edit-form input').fill('A revised title')
    await page.getByRole('button', { name: 'Save title', exact: true }).click()
    await page.locator('.edit-form').getByText('Saved.', { exact: true }).waitFor()
    assert.equal(await page.locator('[data-view="chat"]').getAttribute('data-pane'), 'rail')
    assert.equal(state.conversationTitle, 'A revised title')
  })

  for (const receipt of ['malformed', 'invalidDto']) {
    await scenario(`a ${receipt} 201 body reads the conversation its Location names and opens it once`, 'chat', async ({ page, state, writes }) => {
      await page.locator('#message').waitFor()
      state.nextReceipt = receipt
      state.nextLocation = `/api/conversations/${ids.newConversation}`
      await startChat(page).click()
      await page.getByRole('heading', { name: 'New conversation', exact: true }).waitFor()
      await page.waitForFunction(() => document.activeElement?.id === 'message')
      assert.deepEqual(writes.map(write => [write.method, write.path]), [['POST', `/api/agents/${ids.agent}/conversations`]])
      assert.equal(state.createdConversations.length, 1)
    })
  }

  await scenario('a conflicting conversation receipt never opens the wrong conversation', 'chat', async ({ page, state, writes }) => {
    await page.locator('#message').waitFor()
    state.nextLocation = `/api/conversations/${ids.alternateConversation}`
    await startChat(page).click()
    await page.getByRole('alert').filter({ hasText: 'identifiers disagree' }).waitFor()
    assert.equal(await page.locator('#messages-title').textContent(), 'Original conversation')
    assert.equal(writes.length, 1)
  })

  for (const followUp of ['Dismiss', 'Choose another', 'Create again']) {
    await scenario(`a created chat that is gone before it opens leaves the shown one, then ${followUp}`, 'chat', async ({ page, state, writes, requests }) => {
      await page.locator('#message').fill('Keep the original draft')
      const cronReads = () => requests.filter(request => request.path.endsWith('/cron-jobs')).length
      const before = cronReads()
      state.hideCreatedChat = true
      state.nextReceipt = 'malformed'
      state.nextLocation = `/api/conversations/${ids.newConversation}`
      await startChat(page).click()
      const alert = page.getByRole('alert').filter({ hasText: 'This conversation no longer exists.' })
      await alert.waitFor()
      assert.equal(await page.locator('#messages-title').textContent(), 'Original conversation')
      assert.equal(await page.locator('#message').inputValue(), 'Keep the original draft')
      assert.equal(await alert.getByRole('button', { name: 'Retry', exact: true }).count(), 0)
      state.hideCreatedChat = false
      if (followUp === 'Dismiss') await alert.getByRole('button', { name: 'Dismiss', exact: true }).click()
      else if (followUp === 'Choose another') {
        await page.getByRole('button', { name: 'Other conversation', exact: true }).click()
        await page.locator('#messages-title').filter({ hasText: 'Other conversation' }).waitFor()
      } else {
        await startChat(page).click()
        await page.locator('#messages-title').filter({ hasText: 'New conversation' }).waitFor()
      }
      await alert.waitFor({ state: 'detached' })
      assert.equal(writes.length, followUp === 'Create again' ? 2 : 1)
      assert.equal(cronReads(), before)
    })
  }

  await scenario('a creation answered unreadably after the user left does not take the page back or repeat', 'chat', async ({ page, state, writes, holdNext, release, submit }) => {
    await page.locator('#message').waitFor()
    const pending = holdNext(); state.nextReceipt = 'malformed'
    await submit(startChat(page))
    await page.getByRole('button', { name: 'Agents', exact: true }).click()
    await release(pending)
    await page.getByRole('alert').filter({ hasText: 'The conversation was created, but its response could not be read.' }).waitFor()
    assert.equal(await page.locator('[data-view="agents"]').count(), 1)
    assert.deepEqual(state.createdConversations.map(conversation => [conversation.id, conversation.title]), [[ids.newConversation, 'New conversation']])
    await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
    assert.equal(writes.length, 1)
    assert.equal(await page.getByRole('complementary', { name: 'Conversations' }).getByRole('button', { name: 'Original conversation', exact: true }).getAttribute('aria-current'), 'true')
  })

  for (const newerEditor of [false, true]) {
    await scenario(`acknowledged provider creation ${newerEditor ? 'preserves a newer editor' : 'consumes its own editor'} and refreshes once without replay`, 'settings', async ({ page, state, writes, holdNext, release, submit }) => {
      await page.locator('.provider-card-select').filter({ hasText: 'Fixture provider' }).waitFor()
      await page.getByRole('button', { name: /Add provider/ }).click()
      await page.locator('#provider-name').fill('Acknowledged provider')
      await page.locator('#provider-model').fill('fixture-model')
      const pending = holdNext(); state.nextReceipt = 'malformed'
      await submit(page.getByRole('button', { name: 'Save provider', exact: true }))
      if (newerEditor) await page.locator('.provider-card-select').filter({ hasText: 'Fixture provider' }).click()
      await release(pending)
      await page.getByRole('status').filter({ hasText: 'Provider creation for “Acknowledged provider” was acknowledged, but its response could not be read.' }).waitFor()
      await page.locator('.provider-card-select').filter({ hasText: 'Acknowledged provider' }).waitFor()
      assert.equal(state.providers.length, 2)
      assert.equal(state.providers.find(provider => provider.id === ids.newProvider).name, 'Acknowledged provider')
      assert.deepEqual(writes.map(write => [write.method, write.path]), [['POST', '/api/providers']])
      if (newerEditor) assert.equal(await page.locator('#provider-name').inputValue(), 'Fixture provider')
      else assert.equal(await page.locator('#provider-name').count(), 0)
    })
  }

  for (const [receipt, newerDraft] of [[null, true], ['malformed', true], ['invalidDto', true], ['wrongAccountType', true], ['malformed', false]]) {
    await scenario(`channel account ${receipt ?? 'valid'} receipt ${newerDraft ? 'preserves newer name/adapter/config' : 'consumes only submitted creation'} without duplicate POST`, 'settings', async ({ page, state, writes, holdNext, release, submit }) => {
      await page.getByRole('button', { name: 'Channels', exact: true }).click()
      await page.locator('#channel-account-toggle').click()
      await page.locator('#channel-account-name').fill('Acknowledged account')
      await page.getByLabel('Server URL *', { exact: true }).fill('https://submitted.example.invalid')
      const pending = holdNext(); state.nextReceipt = receipt
      await submit(page.getByRole('button', { name: 'Create account', exact: true }))
      if (newerDraft) {
        await page.locator('#channel-account-name').fill('Next account draft')
        await page.locator('#channel-account-panel select').selectOption('fixture-chat-two')
        await page.getByLabel('Server URL *', { exact: true }).fill('https://next.example.invalid')
      }
      await release(pending)
      if (receipt === null) await page.getByRole('status').filter({ hasText: 'Your newer account draft remains unsaved.' }).waitFor()
      else await page.getByRole('alert').filter({ hasText: 'Channel account creation for “Acknowledged account” was acknowledged, but its returned account data is unavailable or invalid.' }).waitFor()
      assert.equal(state.accounts.length, 2)
      assert.equal(state.accounts.find(account => account.id === ids.newAccount).name, 'Acknowledged account')
      assert.equal(state.accounts.find(account => account.id === ids.newAccount).configuration.serverUrl, 'https://submitted.example.invalid')
      assert.deepEqual(writes.map(write => [write.method, write.path]), [['POST', '/api/channel-accounts']])
      if (newerDraft) {
        assert.equal(await page.locator('#channel-account-name').inputValue(), 'Next account draft')
        assert.equal(await page.locator('#channel-account-panel select').inputValue(), 'fixture-chat-two')
        assert.equal(await page.getByLabel('Server URL *', { exact: true }).inputValue(), 'https://next.example.invalid')
        assert.equal(await page.locator('#channel-account-panel').isVisible(), true)
      } else {
        assert.equal(await page.locator('#channel-account-name').inputValue(), '')
        assert.equal(await page.locator('#channel-account-panel').isVisible(), false)
      }
    })
  }

  for (const receipt of ['malformed', 'invalidDto', 'wrongCronAgent']) {
    await scenario(`cron creation ${receipt} receipt reconciles exact Location identity from the supported agent list`, 'cron', async ({ page, state, writes, requests, holdNext, release, submit }) => {
      await page.getByRole('button', { name: /Add cron job/ }).click()
      await page.locator('#cron-prompt').fill('Acknowledged cron prompt')
      const pending = holdNext(); state.nextReceipt = receipt
      await submit(page.getByRole('button', { name: 'Save job', exact: true }))
      const readsAtAdmission = requests.filter(request => request.method === 'GET' && request.path.endsWith('/cron-jobs')).length
      await page.locator('#cron-prompt').fill('Newer acknowledged cron draft')
      await release(pending)
      await page.getByRole('status').filter({ hasText: /initial receipt.*verified by its resource identity.*Newer edits remain unsaved/ }).waitFor()
      assert.equal(await page.locator('#cron-prompt').inputValue(), 'Newer acknowledged cron draft')
      assert.equal(state.jobs.length, 2)
      assert.equal(requests.filter(request => request.method === 'GET' && request.path.endsWith('/cron-jobs')).length - readsAtAdmission, 1)
      assert.equal(requests.some(request => request.method === 'GET' && request.path.startsWith('/api/cron-jobs/')), false)
      await page.waitForFunction(() => !document.querySelector('#cron-model').disabled)
      await page.getByRole('button', { name: 'Save job', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Scheduled job updated.' }).waitFor()
      assert.deepEqual(writes.map(write => [write.method, write.path]), [['POST', `/api/agents/${ids.agent}/cron-jobs`], ['PUT', `/api/cron-jobs/${ids.newCron}`]])
      assert.equal(writes[1].body.expectedRevision, 0)
    })
  }

  for (const location of [null, 'https://external.example.invalid/api/cron-jobs/10000000-0000-4000-8000-000000000099']) {
    await scenario(`cron creation with ${location === null ? 'missing' : 'external'} Location retains an unconfirmed newer draft without replay`, 'cron', async ({ page, state, writes, holdNext, release, submit }) => {
      await page.getByRole('button', { name: /Add cron job/ }).click()
      await page.locator('#cron-prompt').fill('Acknowledged cron prompt')
      const pending = holdNext(); state.nextReceipt = 'malformed'; state.nextLocation = location
      await submit(page.getByRole('button', { name: 'Save job', exact: true }))
      await page.locator('#cron-prompt').fill('Retained uncertain cron draft')
      await release(pending)
      await page.getByRole('alert').filter({ hasText: 'Scheduled job creation was acknowledged, but its identity or current revision could not be verified.' }).waitFor()
      assert.equal(await page.locator('#cron-prompt').inputValue(), 'Retained uncertain cron draft')
      assert.equal(await page.getByRole('button', { name: 'Save job', exact: true }).isDisabled(), true)
      await page.locator('.cron-editor').evaluate(form => form.requestSubmit())
      assert.equal(writes.length, 1)
      assert.equal(state.jobs.length, 2)
    })
  }

  await scenario('Cron creation never adopts a different same-agent revision0 body when Location identifies the actual created job', 'cron', async ({ page, state, writes, holdNext, release, submit }) => {
    const existing = { ...structuredClone(initialCron), id: ids.cronZero, revision: 0, prompt: 'Existing zero revision job' }
    state.jobs.push(existing)
    await page.getByRole('button', { name: /Add cron job/ }).click()
    await page.locator('#cron-prompt').fill('Actual created job')
    const pending = holdNext(); state.nextReceipt = 'wrongCronId'
    await submit(page.getByRole('button', { name: 'Save job', exact: true }))
    await page.locator('#cron-prompt').fill('Newer created job draft')
    await release(pending)
    await page.getByRole('status').filter({ hasText: /initial receipt.*verified by its resource identity.*Newer edits remain unsaved/ }).waitFor()
    await page.waitForFunction(() => !document.querySelector('#cron-model').disabled)
    await page.getByRole('button', { name: 'Save job', exact: true }).click()
    await page.getByRole('status').filter({ hasText: 'Scheduled job updated.' }).waitFor()
    assert.deepEqual(writes.map(write => [write.method, write.path]), [['POST', `/api/agents/${ids.agent}/cron-jobs`], ['PUT', `/api/cron-jobs/${ids.newCron}`]])
    assert.deepEqual(state.jobs.find(job => job.id === ids.cronZero), existing)
    assert.equal(state.jobs.find(job => job.id === ids.newCron).prompt, 'Newer created job draft')
  })

  await scenario('cron update unreadable receipt reloads its known identity and retains newer edits', 'cron', async ({ page, state, writes, holdNext, release, submit }) => {
    await page.getByRole('button').filter({ hasText: 'Original cron prompt' }).click()
    await page.locator('#cron-prompt').fill('Acknowledged cron update')
    const pending = holdNext(); state.nextReceipt = 'malformed'
    await submit(page.getByRole('button', { name: 'Save job', exact: true }))
    await page.locator('#cron-prompt').fill('Newer cron update draft')
    await release(pending)
    await page.getByRole('status').filter({ hasText: /initial receipt.*verified by its resource identity.*Newer edits remain unsaved/ }).waitFor()
    assert.equal(await page.locator('#cron-prompt').inputValue(), 'Newer cron update draft')
    await page.waitForFunction(() => !document.querySelector('#cron-model').disabled)
    await page.getByRole('button', { name: 'Save job', exact: true }).click()
    await page.getByRole('status').filter({ hasText: 'Scheduled job updated.' }).waitFor()
    assert.deepEqual(writes.map(write => [write.method, write.path]), [['PUT', `/api/cron-jobs/${ids.cron}`], ['PUT', `/api/cron-jobs/${ids.cron}`]])
    assert.equal(writes[1].body.expectedRevision, 2)
    assert.equal(state.jobs.length, 1)
  })

  for (const [receipt, newerDraft] of [['malformed', true], ['invalidDto', false]]) {
    await scenario(`binding creation ${receipt} receipt ${newerDraft ? 'retains but fences a newer draft' : 'consumes its submitted draft'} without guessed identity`, 'channel-bindings', async ({ page, state, writes, holdNext, release, submit }) => {
      await page.getByRole('button', { name: /Add binding/ }).click()
      await page.locator('#channel-binding-name').fill('Acknowledged binding')
      await page.getByLabel('Server ID', { exact: false }).fill('server-1')
      await page.getByLabel('Channel ID', { exact: false }).fill('new-channel-1')
      await page.getByLabel('Allowed users', { exact: false }).fill('user-1')
      const pending = holdNext(); state.nextReceipt = receipt
      await submit(page.getByRole('button', { name: 'Create binding', exact: true }))
      if (newerDraft) await page.locator('#channel-binding-name').fill('Retained binding draft')
      await release(pending)
      await page.getByRole('alert').filter({ hasText: 'Channel binding creation was acknowledged, but its identity or current revision could not be verified.' }).waitFor()
      assert.equal(state.bindings.length, 2)
      assert.equal(writes.length, 1)
      if (newerDraft) {
        assert.equal(await page.locator('#channel-binding-name').inputValue(), 'Retained binding draft')
        assert.equal(await page.getByRole('button', { name: 'Create binding', exact: true }).isDisabled(), true)
        await page.locator('.channel-binding-form').evaluate(form => form.requestSubmit())
        assert.equal(writes.length, 1)
      } else {
        assert.equal(await page.locator('#channel-binding-panel').isVisible(), false)
        await page.getByRole('button', { name: /Add binding/ }).click()
        assert.equal(await page.locator('#channel-binding-name').inputValue(), '')
      }
    })
  }

  await scenario('binding update unreadable receipt verifies its known identity and revision before preserving a newer draft', 'channel-bindings', async ({ page, state, writes, holdNext, release, submit }) => {
    await page.getByRole('button', { name: 'Edit Original binding', exact: true }).click()
    await page.locator('#channel-binding-name').fill('Acknowledged binding update')
    const pending = holdNext(); state.nextReceipt = 'malformed'
    await submit(page.getByRole('button', { name: 'Save binding', exact: true }))
    await page.locator('#channel-binding-name').fill('Newer binding update draft')
    await release(pending)
    await page.getByRole('status').filter({ hasText: /Newer edits remain unsaved.*initial receipt.*saved binding was reloaded/ }).waitFor()
    assert.equal(await page.locator('#channel-binding-name').inputValue(), 'Newer binding update draft')
    await page.getByRole('button', { name: 'Save binding', exact: true }).click()
    await page.waitForFunction(() => document.querySelector('#channel-binding-panel').hidden)
    assert.equal(writes[1].body.expectedRevision, 2)
    assert.equal(state.bindings.length, 1)
  })

  await scenario('an unchanged binding draft still closes after catalog refresh during a held save and page round trip', 'channel-bindings', async ({ page, holdNext, release, submit }) => {
    await page.getByRole('button', { name: 'Edit Original binding', exact: true }).click()
    await page.locator('#channel-binding-name').fill('Submitted binding without later edits')
    const pending = holdNext()
    await submit(page.getByRole('button', { name: 'Save binding', exact: true }))
    await page.getByRole('button', { name: 'Settings', exact: true }).click()
    const catalog = page.waitForResponse(response => new URL(response.url()).pathname === `/api/providers/${ids.provider}/models`)
    await page.getByRole('button', { name: 'Channel Bindings', exact: true }).click()
    await catalog
    await page.getByRole('combobox', { name: 'Model', exact: true }).waitFor()
    await release(pending)
    await page.getByRole('status').filter({ hasText: /Channel binding updated\.|Submitted binding settings saved\./ }).waitFor()
    assert.equal(await page.locator('#channel-binding-panel').isVisible(), false)
  })

  await scenario('channel authentication consumes only admitted credentials and preserves subsequent secret typing', 'settings', async ({ page, state, writes, holdNext, release, submit }) => {
    state.accounts[0].enabled = false
    await page.getByRole('button', { name: 'Channels', exact: true }).click()
    const token = page.getByLabel('Access token *', { exact: true })
    await token.fill(submittedCredential)
    const pending = holdNext()
    await submit(page.getByRole('button', { name: 'Replace credentials', exact: true }))
    assert.equal((await token.inputValue()).length, 0)
    await token.fill(laterCredential)
    await release(pending)
    await page.getByRole('status').filter({ hasText: 'Channel authentication verified for “Fixture account”.' }).waitFor()
    assert.equal(await token.inputValue() === laterCredential, true)
    assert.deepEqual(writes.map(write => write.body), [{ credentialKeys: ['accessToken'], submittedLiteralMatched: true }])
    const stored = await page.evaluate(() => JSON.stringify({ local: { ...localStorage }, session: { ...sessionStorage } }))
    assert.equal(stored.includes(submittedCredential) || stored.includes(laterCredential), false)
  })

  await scenario('late authentication settlement cannot clear another account credential draft', 'settings', async ({ page, state, writes, holdNext, release, submit }) => {
    state.accounts[0].enabled = false
    state.accounts.push({ ...structuredClone(initialAccount), id: ids.newAccount, name: 'Other account',
      type: 'fixture-chat-two', authenticationState: 'unconfigured', enabled: false, bindingCount: 0 })
    await page.getByRole('button', { name: 'Channels', exact: true }).click()
    const token = page.getByLabel('Access token *', { exact: true })
    await token.fill(submittedCredential)
    const pending = holdNext()
    await submit(page.getByRole('button', { name: 'Replace credentials', exact: true }))
    assert.equal((await token.inputValue()).length, 0)
    state.accounts = state.accounts.filter(account => account.id !== ids.account)
    await page.getByRole('button', { name: 'Runtime Context and command limits', exact: true }).click()
    await page.getByRole('button', { name: 'Channels', exact: true }).click()
    await page.getByRole('heading', { name: 'Other account', exact: true }).waitFor()
    await token.fill(laterCredential)
    await release(pending)
    await page.getByRole('alert').filter({ hasText: 'Authentication for “Fixture account” was not confirmed' }).waitFor()
    assert.equal(await token.inputValue() === laterCredential, true)
    assert.equal(writes.length, 1)
    const stored = await page.evaluate(() => JSON.stringify({ local: { ...localStorage }, session: { ...sessionStorage } }))
    assert.equal(stored.includes(submittedCredential) || stored.includes(laterCredential), false)
  })

  for (const entity of ['binding', 'cron']) for (const creating of [false, true]) for (const receipt of ['ownThenLater', 'laterRevision', 'malformed']) {
    await scenario(`${entity} ${creating ? 'create' : 'update'} ${receipt} receipt preserves external writes without rebasing newer local edits`, entity === 'binding' ? 'channel-bindings' : 'cron', async ({ page, state, writes, holdNext, release, submit }) => {
      const binding = entity === 'binding'
      if (binding) {
        await page.getByRole('button', { name: 'Edit Original binding', exact: true }).waitFor()
        if (creating) await page.getByRole('button', { name: /Add binding/ }).click()
        else await page.getByRole('button', { name: 'Edit Original binding', exact: true }).click()
        await page.locator('#channel-binding-name').fill('Submitted binding revision')
        if (creating) {
          await page.getByLabel('Server ID', { exact: false }).fill('server-1')
          await page.getByLabel('Channel ID', { exact: false }).fill('new-channel-1')
          await page.getByLabel('Allowed users', { exact: false }).fill('user-1')
        }
      } else {
        await page.getByRole('button').filter({ hasText: 'Original cron prompt' }).waitFor()
        if (creating) await page.getByRole('button', { name: /Add cron job/ }).click()
        else await page.getByRole('button').filter({ hasText: 'Original cron prompt' }).click()
        await page.locator('#cron-prompt').fill('Submitted cron revision')
      }
      const localInput = page.locator(binding ? '#channel-binding-name' : '#cron-prompt')
      const pending = holdNext()
      state.nextConcurrentWrite = true
      state.nextReceipt = receipt === 'ownThenLater' ? null : receipt
      await submit(page.getByRole('button', { name: binding ? creating ? 'Create binding' : 'Save binding' : 'Save job', exact: true }))
      await localInput.fill('Newer retained local draft')
      await release(pending)
      const ownRevision = creating ? 0 : 2
      const id = binding ? creating ? ids.newBinding : ids.binding : creating ? ids.newCron : ids.cron
      if (receipt === 'ownThenLater') {
        await page.getByRole('status').filter({ hasText: 'Newer edits remain unsaved.' }).waitFor()
        if (binding) await page.getByRole('complementary', { name: 'Binding directory' }).getByRole('button').filter({ hasText: 'External binding revision' }).waitFor()
        else {
          await page.getByRole('complementary', { name: 'Cron jobs' }).getByRole('button').filter({ hasText: 'External cron revision' }).waitFor()
          await page.waitForFunction(() => !document.querySelector('#cron-model').disabled)
        }
        const rejected = page.waitForResponse(response => response.request().method() === 'PUT'
          && new URL(response.url()).pathname === (binding ? `/api/channel-bindings/${id}` : `/api/cron-jobs/${id}`))
        await submit(page.getByRole('button', { name: binding ? 'Save binding' : 'Save job', exact: true }))
        assert.equal((await rejected).status(), 409)
        await page.getByRole('alert').filter({ hasText: binding ? 'Controlled binding revision conflict.' : 'Controlled Cron revision conflict.' }).waitFor()
        assert.equal(writes[1].body.expectedRevision, ownRevision)
        assert.equal(writes.length, 2)
      } else {
        await page.getByRole('alert').filter({ hasText: /was acknowledged.*identity or current revision could not be verified/ }).waitFor()
        const save = page.getByRole('button', { name: binding ? creating ? 'Create binding' : 'Save binding' : 'Save job', exact: true })
        assert.equal(await save.isDisabled(), true)
        await page.locator(binding ? '.channel-binding-form' : '.cron-editor').evaluate(form => form.requestSubmit())
        assert.equal(writes.length, 1)
      }
      assert.equal(await localInput.inputValue(), 'Newer retained local draft')
      const external = (binding ? state.bindings : state.jobs).find(row => row.id === id)
      assert.equal(external.revision, ownRevision + 1)
      if (binding) {
        assert.equal(external.allowedUsers.some(user => user.nativeUserId === 'external-user' && user.enabled), true)
        await page.getByRole('complementary', { name: 'Binding directory' }).getByRole('button').filter({ hasText: 'External binding revision' }).waitFor()
      } else {
        assert.equal(external.prompt, 'External cron revision')
        await page.getByRole('complementary', { name: 'Cron jobs' }).getByRole('button').filter({ hasText: 'External cron revision' }).waitFor()
      }
    })
  }

  const payload = name => ({ name, mimeType: 'text/plain', buffer: Buffer.from('owned synthetic file payload') })
  const stagedFile = (id, fileName) => ({ id, fileName, kind: 'file', mediaType: 'text/plain', previewable: false,
    byteLength: 3, sha256: 'a'.repeat(64), workspacePath: `inbox/${id}/${fileName}`, createdAt: stamp })
  const ready = page => page.locator('.staged-attachments > li')
  const pendingPane = page => page.locator('[aria-label="Pending file uploads"]')
  const selectFiles = async (page, values) => {
    const started = page.waitForRequest(request => request.method() === 'POST' && /\/attachments$/.test(new URL(request.url()).pathname))
    await page.locator('.message-form input[type="file"]').setInputFiles(values)
    await started
  }
  const waitReady = (page, count) => page.waitForFunction(count => document.querySelectorAll('.staged-attachments > li').length === count, count)

  for (const mode of ['malformed', 'invalidDto', 'wrongAttachmentId', 'confirmed503']) {
    await scenario(`upload ${mode} receipt recovers only its exact staged ID and continues the never-sent batch once`, 'chat', async ({ page, state, writes, holdNext }) => {
      state.nextReceipt = mode
      const gate = holdNext()
      await selectFiles(page, [payload('alpha.txt'), payload('beta.txt')])
      await gate.admitted
      state.staged[ids.conversation].push({ id: '30000000-0000-4000-8000-000000000099', fileName: 'other-tab.txt', kind: 'file',
        mediaType: 'text/plain', previewable: false, byteLength: 3, sha256: 'a'.repeat(64), workspacePath: 'inbox/other/other-tab.txt', createdAt: stamp })
      gate.release()
      await waitReady(page, 2)
      await page.waitForFunction(() => !document.querySelector('[aria-label="Pending file uploads"]'))
      assert.deepEqual(await ready(page).locator('strong').allTextContents(), ['alpha.txt', 'beta.txt'])
      assert.deepEqual(writes.filter(write => write.path.endsWith('/attachments')).map(write => write.body.fileName), ['alpha.txt', 'beta.txt'])
      assert.equal(state.uploadAttempts, 2)
      assert.equal(state.staged[ids.conversation].length, 3)
      if (mode === 'confirmed503') assert.match(await page.locator('.attachment-error').textContent(), /HTTP 503.*Original publication or database-retirement warning/)
    })
  }

  for (const mode of ['unconfirmed503', 'malformed503']) {
    await scenario(`upload ${mode} keeps uncertainty despite an assigned ID and a visible server row`, 'chat', async ({ page, state, writes, holdNext }) => {
      state.nextReceipt = mode
      const gate = holdNext()
      await selectFiles(page, [payload('uncertain.txt'), payload('never-sent.txt')])
      await gate.admitted; gate.release()
      await pendingPane(page).getByRole('alert').waitFor()
      assert.equal(await ready(page).count(), 0)
      assert.equal(state.staged[ids.conversation].length, 1)
      assert.deepEqual(await pendingPane(page).locator('li').allTextContents(), ['never-sent.txt'])
      assert.equal(writes.length, 1)
      await page.getByRole('button', { name: 'Discard remaining files', exact: true }).click()
      assert.equal(await pendingPane(page).count(), 0)
    })
  }

  await scenario('upload transport-unknown outcome supports explicit exact-row review and sends only remaining user files', 'chat', async ({ page, state, writes, holdNext }) => {
    await page.setViewportSize({ width: 390, height: 844 })
    state.nextReceipt = 'transportUnknown'
    const gate = holdNext()
    await selectFiles(page, [payload('unknown.txt'), payload('remaining.txt')])
    await gate.admitted; gate.release()
    await pendingPane(page).getByRole('alert').waitFor()
    assert.equal(await ready(page).count(), 0)
    assert.deepEqual(await pendingPane(page).locator('li').allTextContents(), ['remaining.txt'])
    const pictureId = '40000000-0000-4000-8000-000000000002'
    state.staged[ids.conversation].push({ ...stagedFile(pictureId, 'photo.png'), kind: 'image', mediaType: 'image/png', previewable: true })
    await page.getByRole('button', { name: 'Review staged files', exact: true }).click()
    const uploaded = state.staged[ids.conversation][0]
    const row = page.locator(`[data-staged-upload-id="${uploaded.id}"]`)
    // A file that is not sent yet has only a preview to open, and a text file has none.
    assert.equal(await row.getByRole('link', { name: 'Inspect file' }).count(), 0)
    const picture = page.locator(`[data-staged-upload-id="${pictureId}"]`).getByRole('link', { name: 'Inspect file' })
    assert.equal(new URL(await picture.getAttribute('href'), page.url()).pathname, `/api/attachments/${pictureId}/preview`)
    state.staged[ids.conversation].pop()
    await row.getByRole('button', { name: 'Add unknown.txt to ready files', exact: true }).click()
    await waitReady(page, 1)
    assert.equal(state.uploadAttempts, 1)
    await page.getByRole('button', { name: 'Upload remaining files', exact: true }).click()
    await waitReady(page, 2)
    await page.waitForFunction(() => !document.querySelector('[aria-label="Pending file uploads"]'))
    assert.deepEqual(writes.filter(write => write.path.endsWith('/attachments')).map(write => write.body.fileName), ['unknown.txt', 'remaining.txt'])
    assert.equal(state.staged[ids.conversation].length, 2)
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), true)
  })

  await scenario('upload partial success preserves the draft and never-sent files while discard permits a new batch without replay', 'chat', async ({ page, state, writes }) => {
    state.failUploadAt = 2; state.uploadFailureMode = 'transportUnknown'
    await page.locator('#message').fill('Draft remains intact')
    await selectFiles(page, [payload('first.txt'), payload('unknown.txt'), payload('unsent.txt')])
    await pendingPane(page).getByRole('alert').waitFor()
    await waitReady(page, 1)
    assert.deepEqual(await pendingPane(page).locator('li').allTextContents(), ['unsent.txt'])
    assert.equal(await page.locator('#message').inputValue(), 'Draft remains intact')
    await page.locator('.message-form input[type="file"]').setInputFiles(payload('new-choice.txt'))
    await page.locator('.attachment-error').filter({ hasText: 'These files were not added.' }).waitFor()
    assert.equal(state.uploadAttempts, 2)
    assert.deepEqual(await pendingPane(page).locator('li').allTextContents(), ['unsent.txt'])
    await page.getByRole('button', { name: 'Discard remaining files', exact: true }).click()
    await selectFiles(page, payload('new-choice.txt'))
    await waitReady(page, 2)
    assert.deepEqual(writes.filter(write => write.path.endsWith('/attachments')).map(write => write.body.fileName), ['first.txt', 'unknown.txt', 'new-choice.txt'])
    const stored = await page.evaluate(() => JSON.stringify({ local: { ...localStorage }, session: { ...sessionStorage } }))
    assert.equal(stored.includes('owned synthetic file payload') || stored.includes('unsent.txt'), false)
  })

  await scenario('a refused file selection leaves the file input empty, so choosing the same files again is a new choice', 'chat', async ({ page, state }) => {
    const input = page.locator('.message-form input[type="file"]')
    await input.setInputFiles(Array.from({ length: 7 }, (_, index) => payload(`refused-${index}.txt`)))
    await page.locator('.attachment-error').filter({ hasText: 'A turn can include at most 6 files.' }).waitFor()
    // A browser fires no change event when the chosen files equal the input's value.
    assert.equal(await input.evaluate(element => element.value), '')
    assert.equal(state.uploadAttempts, 0)
  })

  await scenario('upload parked batch survives conversation ABA, rejects a replacement batch and resumes only its captured scope', 'chat', async ({ page, state, writes, holdNext }) => {
    const gate = holdNext()
    await selectFiles(page, [payload('interrupted.txt'), payload('captured-remaining.txt')])
    await gate.admitted
    await page.getByRole('complementary', { name: 'Conversations' }).getByRole('button', { name: 'Other conversation', exact: true }).click()
    gate.release()
    await pendingPane(page).getByRole('alert').waitFor()
    await page.locator('.message-form input[type="file"]').setInputFiles(payload('wrong-scope.txt'))
    await page.locator('.attachment-error').filter({ hasText: 'These files were not added.' }).waitFor()
    assert.equal(state.uploadAttempts, 1)
    await page.getByRole('button', { name: 'Return to upload conversation', exact: true }).click()
    await page.getByRole('button', { name: 'Upload remaining files', exact: true }).waitFor()
    assert.equal(state.uploadAttempts, 1)
    await page.getByRole('button', { name: 'Upload remaining files', exact: true }).click()
    await waitReady(page, 1)
    assert.equal(await ready(page).locator('strong').textContent(), 'captured-remaining.txt')
    assert.deepEqual(writes.filter(write => write.path.endsWith('/attachments')).map(write => write.path),
      [`/api/conversations/${ids.conversation}/attachments`, `/api/conversations/${ids.conversation}/attachments`])
    assert.equal(state.staged[ids.alternateConversation].length, 0)
  })

  await scenario('upload pending metadata names local files in agent deletion and clears only after authoritative owner deletion', 'chat', async ({ page, state, writes, holdNext }) => {
    state.nextReceipt = 'transportUnknown'
    const gate = holdNext()
    await selectFiles(page, [payload('unknown.txt'), payload('retained.txt')])
    await gate.admitted; gate.release()
    await pendingPane(page).getByRole('alert').waitFor()
    await page.getByRole('button', { name: 'Agents', exact: true }).click()
    await page.getByRole('button', { name: 'Delete Fixture agent', exact: true }).click()
    await page.getByRole('status').filter({ hasText: /1 selected file \([\d.,]+ (B|KiB|MiB)\) is still uploading or being checked/ }).waitFor()
    await page.getByRole('button', { name: 'Confirm delete', exact: true }).click()
    await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
    await page.waitForFunction(() => !document.querySelector('[aria-label="Pending file uploads"]'))
    assert.equal(state.agentDeleted, true)
    assert.equal(writes.filter(write => write.path.endsWith('/attachments')).length, 1)
  })

  await scenario('upload files, draft and row survive a failed list read and a page without their conversation, and go with its deletion', 'chat', async ({ page, state, requests, holdNext }) => {
    state.nextReceipt = 'transportUnknown'
    const gate = holdNext()
    await selectFiles(page, [payload('unknown.txt'), payload('retained.txt')])
    await gate.admitted; gate.release()
    await pendingPane(page).getByRole('alert').waitFor()
    await page.locator('#message').fill('Keep this draft')
    const rail = page.getByRole('complementary', { name: 'Conversations' }), row = name => rail.getByRole('button', { name, exact: true })
    await row('Other conversation').click()
    await page.locator('#messages-title').filter({ hasText: 'Other conversation' }).waitFor()
    const announce = change => page.evaluate(change => window.__conversationsChanged(change), change)
    const listReads = () => requests.filter(request => request.path.startsWith('/api/conversations') && !request.path.startsWith('/api/conversations/')).length
    const reread = async () => {
      const before = listReads()
      await announce({ change: 'resync' })
      for (let attempt = 0; attempt < 100 && listReads() === before; attempt++) await page.waitForTimeout(50)
      assert.ok(listReads() > before)
      await page.waitForTimeout(400)
    }
    state.failConversationDirectory = true
    await reread()
    assert.equal(await pendingPane(page).count(), 1)
    assert.equal(await row('Original conversation').count(), 1)
    state.failConversationDirectory = false; state.unlistedConversation = ids.conversation
    await reread()
    assert.equal(await pendingPane(page).count(), 1)
    await page.getByRole('button', { name: 'Return to upload conversation', exact: true }).click()
    await page.locator('#messages-title').filter({ hasText: 'Original conversation' }).waitFor()
    assert.equal(await page.locator('#message').inputValue(), 'Keep this draft')
    state.conversationMissing = true
    await announce({ change: 'deleted', agentId: ids.agent, conversationId: ids.conversation })
    await page.waitForFunction(() => !document.querySelector('[aria-label="Pending file uploads"]'))
    await page.locator('#messages-title').filter({ hasText: 'Other conversation' }).waitFor()
    assert.equal(await page.locator('#message').inputValue(), '')
    assert.equal(state.uploadAttempts, 1)
  })

  await scenario('upload wrong-conversation Location cannot adopt even a well-shaped upload body', 'chat', async ({ page, state, holdNext }) => {
    state.nextLocation = `/api/conversations/${ids.alternateConversation}/attachments/20000000-0000-4000-8000-000000000001`
    const gate = holdNext()
    await selectFiles(page, [payload('wrong-location.txt'), payload('never-sent.txt')])
    await gate.admitted; gate.release()
    await pendingPane(page).getByRole('alert').waitFor()
    assert.equal(await ready(page).count(), 0)
    assert.equal(state.uploadAttempts, 1)
    assert.deepEqual(await pendingPane(page).locator('li').allTextContents(), ['never-sent.txt'])
  })

  await scenario('upload recovery preserves a newer confirmed removal while adopting only the acknowledged upload', 'chat', async ({ page, state, holdNext, gate }) => {
    await waitReady(page, 1)
    const readGate = gate()
    state.nextStagedRead = readGate
    state.nextReceipt = 'malformed'
    const uploadGate = holdNext()
    await selectFiles(page, payload('owned.txt'))
    await uploadGate.admitted; uploadGate.release()
    await readGate.admitted
    await page.getByRole('button', { name: 'Remove selected-before.txt', exact: true }).click()
    await waitReady(page, 0)
    readGate.release()
    await waitReady(page, 1)
    assert.equal(await ready(page).locator('strong').textContent(), 'owned.txt')
    assert.equal(state.staged[ids.conversation].some(row => row.fileName === 'selected-before.txt'), false)
  }, state => { state.staged[ids.conversation] = [stagedFile('40000000-0000-4000-8000-000000000001', 'selected-before.txt')] })

  await scenario('upload stale review cannot cross conversation ABA or restore rows removed before a newer review', 'chat', async ({ page, state, holdNext, gate }) => {
    state.nextReceipt = 'transportUnknown'
    const uploadGate = holdNext()
    await selectFiles(page, [payload('unknown.txt'), payload('remaining.txt')])
    await uploadGate.admitted; uploadGate.release()
    await pendingPane(page).getByRole('alert').waitFor()
    const reviewGate = gate(); state.nextStagedRead = reviewGate
    await page.getByRole('button', { name: 'Review staged files', exact: true }).click()
    await reviewGate.admitted
    await page.getByRole('complementary', { name: 'Conversations' }).getByRole('button', { name: 'Other conversation', exact: true }).click()
    state.staged[ids.conversation] = []
    await page.getByRole('button', { name: 'Return to upload conversation', exact: true }).click()
    await page.getByRole('button', { name: 'Review staged files', exact: true }).click()
    await page.getByRole('status').filter({ hasText: 'No files are currently staged.' }).waitFor()
    reviewGate.release()
    assert.equal(await page.locator('[aria-label="Staged file review"] [data-staged-upload-id]').count(), 0)
    assert.equal(await ready(page).count(), 0)
  })

  await scenario('upload local conversation deletion names retained files and releases the exact pending batch', 'chat', async ({ page, state, holdNext }) => {
    state.nextReceipt = 'transportUnknown'
    const uploadGate = holdNext()
    await selectFiles(page, [payload('unknown.txt'), payload('retained.txt')])
    await uploadGate.admitted; uploadGate.release()
    await pendingPane(page).getByRole('alert').waitFor()
    await page.getByText('Manage selected', { exact: true }).click()
    await page.getByRole('button', { name: 'Delete conversation Original conversation', exact: true }).click()
    const confirmed = page.getByRole('button', { name: 'Confirm delete', exact: true })
    assert.match(await confirmed.getAttribute('title'), /Original conversation.*1 selected file \([\d.,]+ (B|KiB|MiB)\) is still uploading or being checked/)
    await confirmed.click()
    await page.waitForFunction(() => !document.querySelector('[aria-label="Pending file uploads"]'))
    assert.equal(state.conversationMissing, true)
    assert.equal(state.uploadAttempts, 1)
  })

  await scenario('upload capacity is revalidated before dispatch and preserves the never-sent file after newer manual choices', 'chat', async ({ page, state, holdNext }) => {
    await waitReady(page, 4)
    state.nextReceipt = 'transportUnknown'
    const uploadGate = holdNext()
    await selectFiles(page, [payload('unknown.txt'), payload('remaining.txt')])
    await uploadGate.admitted; uploadGate.release()
    await pendingPane(page).getByRole('alert').waitFor()
    const extra = stagedFile('40000000-0000-4000-8000-000000000099', 'newer-choice.txt')
    state.staged[ids.conversation].push(extra)
    await page.getByRole('button', { name: 'Review staged files', exact: true }).click()
    const unknown = state.staged[ids.conversation].find(row => row.fileName === 'unknown.txt')
    await page.locator(`[data-staged-upload-id="${unknown.id}"]`).getByRole('button').click()
    await page.locator(`[data-staged-upload-id="${extra.id}"]`).getByRole('button').click()
    await waitReady(page, 6)
    await page.getByRole('button', { name: 'Upload remaining files', exact: true }).click()
    await pendingPane(page).getByRole('alert').filter({ hasText: 'Ready files already reach this turn’s capacity.' }).waitFor()
    assert.equal(state.uploadAttempts, 1)
    assert.equal(await pendingPane(page).getByText('remaining.txt', { exact: true }).count(), 1)
    await page.getByRole('button', { name: 'Remove baseline-0.txt', exact: true }).click()
    await waitReady(page, 5)
    await page.getByRole('button', { name: 'Upload remaining files', exact: true }).click()
    await waitReady(page, 6)
    assert.equal(state.uploadAttempts, 2)
    assert.equal(await ready(page).locator('strong').allTextContents().then(names => names.includes('newer-choice.txt')), true)
  }, state => { state.staged[ids.conversation] = Array.from({ length: 4 }, (_, index) => stagedFile(`40000000-0000-4000-8000-${String(index + 1).padStart(12, '0')}`, `baseline-${index}.txt`)) })

  await scenario('binding causal precommit list cannot replace an accepted create or its newer editor selection', 'channel-bindings', async ({ page, state, writes, holdNext, submit }) => {
    await page.getByRole('button', { name: 'Edit Original binding', exact: true }).waitFor()
    await page.getByRole('button', { name: /Add binding/ }).click()
    await page.locator('#channel-binding-name').fill('Causal created binding')
    await page.getByLabel('Server ID', { exact: false }).fill('server-1')
    await page.getByLabel('Channel ID', { exact: false }).fill('new-channel-1')
    await page.getByLabel('Allowed users', { exact: false }).fill('user-1')
    const gate = holdNext()
    await page.evaluate(() => { window.__bindingBodies.armed = true })
    await submit(page.getByRole('button', { name: 'Create binding', exact: true }))
    await gate.admitted
    await page.getByRole('button', { name: 'Settings', exact: true }).click()
    await page.getByRole('button', { name: 'Channel Bindings', exact: true }).click()
    await page.waitForFunction(() => window.__bindingBodies.read
      && window.__bindingBodies.ready.includes('/api/channel-plugins') && window.__bindingBodies.ready.includes('/api/channel-accounts'))
    await page.locator('#channel-binding-name').fill('Newer retained binding draft')
    gate.release()
    await page.waitForFunction(() => window.__bindingBodies.write)
    // Both parsed body values exist. Resolving the captured precommit list
    // first puts its Promise.all continuation between the accepted write's
    // action publication and the outer mutation's post-write refresh.
    await page.evaluate(() => {
      const control = window.__bindingBodies
      control.armed = false
      control.captureFresh = true
      control.read()
      control.write()
    })
    await page.waitForFunction(() => window.__bindingBodies.fresh)
    const created = page.getByRole('complementary', { name: 'Binding directory' }).getByRole('button').filter({ hasText: 'Causal created binding' })
    await created.waitFor()
    assert.deepEqual(await page.evaluate(() => window.__bindingBodies.trace), ['read resolved', 'write resolved'])
    assert.equal(await created.getAttribute('aria-current'), 'true')
    assert.equal(await page.locator('#channel-binding-name').inputValue(), 'Newer retained binding draft')
    await page.getByRole('button', { name: 'Open chat for Causal created binding', exact: true }).waitFor()
    // The post-write list has not been admitted yet: these assertions prove
    // accepted state survived the stale read, rather than being repaired later.
    await page.evaluate(() => window.__bindingBodies.fresh())
    await page.getByRole('status').filter({ hasText: 'Submitted binding settings saved. Newer edits remain unsaved.' }).waitFor()
    await page.getByRole('button', { name: 'Save binding', exact: true }).click()
    await page.waitForFunction(() => document.querySelector('#channel-binding-panel').hidden)
    assert.deepEqual(writes.map(write => [write.method, write.path]), [['POST', '/api/channel-bindings'], ['PUT', `/api/channel-bindings/${ids.newBinding}`]])
    assert.equal(state.bindings.find(binding => binding.id === ids.newBinding).displayName, 'Newer retained binding draft')
  }, state => { state.controlledBindingBodies = true })

  await scenario('account causal precommit list cannot replace an accepted create selection', 'settings', async ({ page, state, writes, holdNext, submit }) => {
    await page.getByRole('button', { name: 'Channels', exact: true }).click()
    await page.locator('#channel-account-toggle').click()
    await page.locator('#channel-account-name').fill('Causal created account')
    await page.getByLabel('Server URL *', { exact: true }).fill('https://causal.example.invalid')
    const gate = holdNext()
    await page.evaluate(() => { window.__bindingBodies.armed = true })
    await submit(page.getByRole('button', { name: 'Create account', exact: true }))
    await gate.admitted
    await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
    await page.getByRole('button', { name: 'Settings', exact: true }).click()
    await page.waitForFunction(() => window.__bindingBodies.read
      && window.__bindingBodies.ready.includes('/api/channel-plugins') && window.__bindingBodies.ready.includes('/api/channel-bindings'))
    gate.release()
    await page.waitForFunction(() => window.__bindingBodies.write)
    await page.evaluate(() => {
      const control = window.__bindingBodies
      control.armed = false
      control.captureFresh = true
      control.read()
      control.write()
    })
    await page.waitForFunction(() => window.__bindingBodies.fresh)
    const original = page.locator('.channel-account-card .provider-card-select').filter({ hasText: 'Fixture account' })
    assert.notEqual(await original.getAttribute('aria-current'), 'true')
    assert.deepEqual(await page.evaluate(() => window.__bindingBodies.trace), ['read resolved', 'write resolved'])
    await page.evaluate(() => window.__bindingBodies.fresh())
    await page.getByRole('status').filter({ hasText: 'Channel account created.' }).waitFor()
    const created = page.locator('.channel-account-card .provider-card-select').filter({ hasText: 'Causal created account' })
    await created.waitFor()
    assert.equal(await created.getAttribute('aria-current'), 'true')
    assert.equal(await page.locator('#channel-account-panel').evaluate(element => element.hidden), true)
    assert.deepEqual(writes.map(write => [write.method, write.path]), [['POST', '/api/channel-accounts']])
    assert.equal(state.accounts.find(account => account.id === ids.newAccount).name, 'Causal created account')
  }, state => { state.controlledAccountBodies = true })

  const contextScope = (resumeRunId, kind = 'isolated') => ({ resumeRunId, createdAt: stamp, kind })
  const oldScopeId = '50000000-0000-4000-8000-000000000001'
  const freshScopeId = '60000000-0000-4000-8000-000000000001'
  const otherScopeId = '70000000-0000-4000-8000-000000000001'
  for (const invalid of [{}, { selectionRequired: false, scopes: [{ resumeRunId: false, createdAt: stamp, kind: 'isolated' }] }]) {
    await scenario(`execution scopes malformed ${'scopes' in invalid ? 'fields' : 'root'} preserves the draft and exposes an explicit retry`, 'chat', async ({ page, state, writes }) => {
      await page.getByRole('status').filter({ hasText: 'Conversation contexts unavailable.' }).waitFor()
      await page.locator('#message').fill('Keep the unsent scope draft')
      assert.equal(await page.locator('.message-submit').isDisabled(), true)
      assert.equal(await page.getByRole('combobox', { name: /Context to continue/ }).count(), 0)
      state.scopeValues[ids.conversation] = { selectionRequired: true, scopes: [contextScope(freshScopeId)] }
      await page.getByRole('button', { name: 'Retry contexts', exact: true }).click()
      await page.getByRole('combobox', { name: /Context to continue/ }).waitFor()
      assert.equal(await page.locator('#message').inputValue(), 'Keep the unsent scope draft')
      assert.equal(await page.getByRole('status').filter({ hasText: 'Conversation contexts unavailable.' }).count(), 0)
      assert.equal(writes.length, 0)
    }, state => { state.scopeValues[ids.conversation] = invalid })
  }

  await scenario('execution scopes failed refresh retains verified selected context and the unsent draft', 'chat', async ({ page, state, writes }) => {
    const choice = page.getByRole('combobox', { name: /Context to continue/ })
    await choice.selectOption(oldScopeId)
    await page.locator('#message').fill('Keep my chosen context and draft')
    state.scopeValues[ids.conversation] = {}
    const snapshot = { conversationId: ids.conversation, agentId: ids.agent, messages: [], reasoningMessages: [],
      toolExecutions: [], execJobs: [], interactiveSessions: [], compactions: [], taskLedger: null, runs: [{
        id: freshScopeId, ownerUserId: 'fixture-user', conversationId: ids.conversation, status: 'succeeded',
        createdAt: stamp, startedAt: stamp, completedAt: stamp, error: null, promptTokens: null, completionTokens: null,
        totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null,
        providerId: ids.provider, providerName: 'Fixture provider', providerModel: 'fixture-model', providerReasoningEffort: null,
      }] }
    assert.equal(isConversationState(snapshot, ids.conversation), true)
    assert.ok(await page.evaluate(value => window.__editorSnapshot(value), snapshot) > 0)
    await page.getByRole('status').filter({ hasText: 'Showing the last verified choices.' }).waitFor()
    assert.equal(await choice.inputValue(), oldScopeId)
    assert.equal(await page.locator('#message').inputValue(), 'Keep my chosen context and draft')
    assert.equal(await page.locator('.message-submit').isEnabled(), true)
    state.scopeValues[ids.conversation] = { selectionRequired: true, scopes: [contextScope(oldScopeId), contextScope(freshScopeId)] }
    await page.getByRole('button', { name: 'Retry contexts', exact: true }).click()
    await choice.locator(`option[value="${freshScopeId}"]`).waitFor({ state: 'attached' })
    assert.equal(await choice.inputValue(), oldScopeId)
    assert.equal(await page.locator('#message').inputValue(), 'Keep my chosen context and draft')
    assert.equal(writes.length, 0)
  }, state => { state.scopeValues[ids.conversation] = { selectionRequired: true, scopes: [contextScope(oldScopeId)] } })

  for (const aba of [false, true]) {
    await scenario(`execution scopes late fully-read success cannot cross ${aba ? 'conversation ABA' : 'conversation selection'}`, 'chat', async ({ page, state, writes }) => {
      await page.waitForFunction(() => window.__scopeBodies.held.length === 1)
      await page.locator('#message').fill('Retain original conversation draft')
      state.scopeValues[ids.conversation] = { selectionRequired: true, scopes: [contextScope(freshScopeId)] }
      await page.getByRole('complementary', { name: 'Conversations' }).getByRole('button', { name: 'Other conversation', exact: true }).click()
      const choice = page.getByRole('combobox', { name: /Context to continue/ })
      await choice.locator(`option[value="${otherScopeId}"]`).waitFor({ state: 'attached' })
      if (aba) {
        await page.getByRole('complementary', { name: 'Conversations' }).getByRole('button', { name: 'Original conversation', exact: true }).click()
        await choice.locator(`option[value="${freshScopeId}"]`).waitFor({ state: 'attached' })
        assert.equal(await page.locator('#message').inputValue(), 'Retain original conversation draft')
      }
      await choice.selectOption(aba ? freshScopeId : otherScopeId)
      await page.evaluate(async () => {
        window.__scopeBodies.held[0]()
        // The held parsed value and its owner continuation settle before these
        // frame commits; assertions cannot run ahead of an obsolete publication.
        await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))
      })
      await page.waitForFunction(() => !document.body.textContent.includes('Loading conversation contexts…'))
      assert.equal(await choice.inputValue(), aba ? freshScopeId : otherScopeId)
      assert.equal(await choice.locator(`option[value="${oldScopeId}"]`).count(), 0)
      assert.equal(writes.length, 0)
    }, state => {
      state.controlledScopeBodies = true
      state.scopeValues[ids.conversation] = { selectionRequired: true, scopes: [contextScope(oldScopeId)] }
      state.scopeValues[ids.alternateConversation] = { selectionRequired: true, scopes: [contextScope(otherScopeId)] }
    })
  }
  await scenarios.settle()
} finally {
  await scenarios.settle().catch(() => {})
  for (const pending of [...held]) pending.release()
  await browser?.close(); await server?.close()
}
const reported = results.filter(Boolean)
console.log(JSON.stringify({ scope: process.env.HARNESS_TEST_EDITOR_WRITES_SCOPE === 'scopes' ? 'execution-scopes-only' : process.env.HARNESS_TEST_EDITOR_WRITES_SCOPE === 'uploads' ? 'uploads-only'
  : process.env.HARNESS_TEST_EDITOR_WRITES_SCOPE === 'causality' ? 'causality-only' : 'full', chromium: browser?.version(), results: reported, passed: reported.filter(result => result.passed).length,
  failed: reported.filter(result => !result.passed).length }, null, 2))
if (reported.some(result => !result.passed)) process.exitCode = 1
