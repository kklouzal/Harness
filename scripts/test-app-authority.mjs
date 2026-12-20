// Production App DOM authority gates, with localhost-only HTTP/EventSource
// fixtures. Run: node scripts/test-app-authority.mjs (Node/package toolchain).
// Does not call a provider or persist server data. Owns/join-cleans its temporary
// Vite preview, browser and build directory (the gate runner's shared build is only read); nonzero on assertion/cleanup failure.
import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { createHash } from 'node:crypto'
import { fileURLToPath } from 'node:url'
import { companionFixtureBody } from './companion-test-fixture.mjs'
import { attentionPage } from './attention-test-fixture.mjs'
import { installSessionRoutes, installFetchEventStreams } from './session-test-fixture.mjs'
import { isConversationState } from '../web/src/appState.ts'
import { webAppBuild } from './web-build-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const app = await webAppBuild('harness-app-authority-'), { output } = app
const failures = [], checks = []
let browser, server
try {
  await app.build()
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const page = await browser.newPage({ viewport: { width: 1400, height: 1000 }, locale: 'en-US' })
  page.setDefaultTimeout(15000)
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const errors = [], counts = [], steering = [], queued = [], httpsWrites = [], compactionRequests = []
  page.on('pageerror', error => errors.push(error.message))
  // Exercise authority even if an independently owned transport ignores abort.
  await page.addInitScript(installFetchEventStreams)
  await page.addInitScript(() => {
    const nativeFetch = window.fetch.bind(window)
    window.fetch = (input, init) => {
      const url = typeof input === 'string' ? input : input.url
      return nativeFetch(input, /\/context-estimate$|\/model-catalog$|\/api\/https$|\/api\/storage$/.test(url)
        ? { ...init, signal: undefined } : init)
    }
    const sources = []
    window.EventSource = class extends EventTarget {
      static CONNECTING = 0; static OPEN = 1; static CLOSED = 2
      constructor(url) { super(); this.url = url; this.readyState = 1; sources.push(this); queueMicrotask(() => { this.onopen?.(new Event('open')); this.dispatchEvent(new Event('open')) }) }
      close() { this.readyState = 2 }
    }
    window.__invalidateConversation = id => {
      let delivered = 0
      for (const source of sources) if (source.readyState === 1 && source.url.includes('/conversations/')) {
        source.dispatchEvent(new MessageEvent('conversation-history-invalidated', { data: JSON.stringify({ conversationId: id }) }))
        delivered++
      }
      return delivered
    }
    window.__emitConversation = value => {
      let delivered = 0
      for (const source of sources)
        if (source.readyState === 1 && source.url.includes('/conversations/')) {
          source.dispatchEvent(new MessageEvent('conversation-state', { data: JSON.stringify(value) }))
          delivered++
        }
      return delivered
    }
  })
  const owner = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', agentId = '11111111-1111-4111-8111-111111111111'
  const conversationId = '22222222-2222-4222-8222-222222222222', providerId = '33333333-3333-4333-8333-333333333333'
  const codexProviderId = '44444444-4444-4444-8444-444444444444'
  const stamp = '2026-10-06T00:00:00Z'
  let agent = { id: agentId, ownerUserId: owner, name: 'Fixture agent', systemPrompt: 'Original prompt' }
  let conversation = { id: conversationId, ownerUserId: owner, agentId, title: 'Fixture conversation', providerId, providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, projectId: null, parentConversationId: null }
  let runStatus = 'succeeded', currentRunId = 'run-a', storedCount = 100, turnCount = 0
  let messages = [{ id: 'message-a', conversationId, runId: null, runSequence: null, role: 'user', content: 'Original durable text', createdAt: stamp }]
  const tool = { id: 'tool-a', ownerUserId: owner, agentId, conversationId, runId: 'run-a', sequence: 0, runSequence: 0,
    providerCallId: 'call-a', providerTurnId: 'turn-a', providerToolName: 'exec', command: 'fixture', status: 'succeeded', stdout: 'Original output', stderr: '', error: null,
    exitCode: 0, requestedAt: stamp, startedAt: stamp, completedAt: stamp, question: null }
  let tools = [tool]
  const run = (id = currentRunId, status = runStatus) => ({ id, ownerUserId: owner, conversationId, status, createdAt: id === 'run-a' ? stamp : '2026-10-06T00:00:02Z', startedAt: id === 'run-a' ? stamp : '2026-10-06T00:00:02Z',
    completedAt: status === 'running' ? null : id === 'run-a' ? stamp : '2026-10-06T00:00:03Z', error: null, goalLedgerError: null, promptTokens: null, completionTokens: null,
    totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null,
    providerId: id === 'run-a' ? providerId : codexProviderId, providerName: id === 'run-a' ? 'Fixture provider' : 'Fixture Codex', providerModel: 'fixture-model', providerReasoningEffort: null })
  const currentRuns = () => currentRunId === 'run-a' ? [run()] : [run('run-a', 'succeeded'), run()]
  let maintenanceFailures = [], attempts = [], boundaries = [], liveCompactions = []
  const snapshot = () => ({ conversationId, agentId, messages, runs: currentRuns(), reasoningMessages: [], toolExecutions: tools,
    execJobs: [], interactiveSessions: [], compactions: liveCompactions, goalLedger: null, maintenanceFailures })
  const emit = async () => {
    const value = snapshot()
    assert.equal(isConversationState(value, conversationId), true, 'Every emitted fixture uses the actual strict conversation-state decoder')
    assert.ok(await page.evaluate(value => window.__emitConversation(value), value) > 0, 'A live conversation source handled this emission')
  }
  // Closing a provider form that holds edits asks first (Settings' unsaved-changes question); these checks discard.
  const closeProviderForm = async () => {
    await page.getByRole('button', { name: 'Close provider form', exact: true }).click()
    const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Discard', exact: true })
    if (await discard.isVisible().catch(() => false)) await discard.click()
  }
  const settings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 4,
    archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000, goalLedgerMaxTokens: 16384, goalLedgerMode: 'disabled', goalLedgerEnableThinking: false,
    compactionEnableThinking: false, goalLedgerPromptCaching: true, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 }
  const plugin = { type: 'tensorfold', displayName: 'TensorFold', capabilities: 1, capabilityNames: ['health', 'modelCatalog'], supportedPurposes: ['chat'], configurationFields: [
    { key: 'baseUrl', label: 'Base URL', kind: 'httpUrl', required: true, helpText: null, minimum: null, maximum: null, maximumLength: 2000, projectionName: 'baseUrl' },
  ] }
  const provider = { id: providerId, name: 'Fixture provider', type: 'tensorfold', baseUrl: 'http://fixture/v1', model: 'fixture-model', requestTimeoutSeconds: 60,
    enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: { baseUrl: 'http://fixture/v1' }, isDefaultChat: true, isDefaultCompaction: false,
    isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultGoalLedger: false, isDefaultSkillLearning: false,
    credential: { configured: true, kind: 'basic', username: 'fixture-admin' } }
  const codexPlugin = { type: 'codex', displayName: 'Codex', configurationFields: [], supportedPurposes: ['chat'],
    capabilities: [0, 1, 2, 4, 5, 9, 10, 11, 13, 14, 15, 18].reduce((mask, bit) => mask | 1 << bit, 0),
    capabilityNames: ['chat', 'streaming', 'tools', 'reasoningEffortSelection', 'nativeContinuation', 'modelCatalog', 'health', 'authentication', 'inlineToolExecution', 'interactiveAuthentication', 'promptCaching', 'runSteering'] }
  const codexProvider = { ...provider, id: codexProviderId, name: 'Fixture Codex', type: 'codex', baseUrl: null, configuration: {}, displayOrder: 1, isDefaultChat: false,
    credential: { configured: false, kind: 'none', username: null } }
  // Write-only provider credentials: what discovery and saves sent, and every request URL (secrets belong only in bodies).
  const catalogBodies = [], providerWrites = [], requestUrls = []
  page.on('request', request => requestUrls.push(request.url()))
  const modelCatalog = (model, id = providerId, type = 'tensorfold') => ({ providerId: id, providerType: type, availability: 'available', error: null, connectionStatus: 'reachable', models: [
    { id: model, name: null, displayName: null, description: null, contextMaximum: 8192, supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault: true },
  ] })
  let httpsStatus = { supported: true, configured: true, hostname: 'old.example', state: 'ready', message: null, httpsUrl: 'https://old.example/', externalAddress: null,
    notBefore: null, notAfter: null, renewAt: null, caCertificateAvailable: false, caNotAfter: null, certificateDurationDays: 825, certificateRenewBeforeDays: 95 }
  let holdCount = false, heldCount, holdCatalog = false, heldCatalog, holdHttps = false, heldHttps, malformedHttps = false
  let holdAttemptPage = false, heldAttemptPage
  let holdStorage = false, heldStorage, invalidStorage = false, retirementConfirmed = false, attachmentDeletes = 0
  // What GET /api/storage adds or withholds by role (StorageGovernanceStatus.VisibleTo); empty: an older server's reply.
  let storageRole = {}
  const storage = { minimumAgeDays: 120, eligibleBefore: stamp, databaseBytes: 1024, messageCount: 4, messageBytes: 20,
    attachedFileCount: 0, attachedFileBytes: 0, stagedFileCount: 0, stagedFileBytes: 0, eligibleStagedFileCount: 0, eligibleStagedFileBytes: 0,
    semanticIndexCount: 0, semanticIndexBytes: 0, eligibleSemanticIndexCount: 0, retiredSemanticIndexCount: 0,
    wikiPageCount: 0, wikiBytes: 0, dreamBacklog: 0, channelPayloadCount: 0, channelPayloadBytes: 0,
    eligibleChannelPayloadCount: 0, canonicalHistoryAutomaticDeletion: false, pendingManagedCopyRetirements: 2, blockedManagedCopyRetirements: 1 }
  const attachmentBytes = Buffer.from('a')
  const attachment = { id: '55555555-5555-4555-8555-555555555555', fileName: 'retirement-fixture.txt', kind: 'file',
    mediaType: 'text/plain', previewable: false, byteLength: attachmentBytes.length, sha256: createHash('sha256').update(attachmentBytes).digest('hex'),
    workspacePath: 'inbox/55555555-5555-4555-8555-555555555555/retirement-fixture.txt', createdAt: stamp }
  let staged = [], holdStagingRead = false, heldStagingRead = null
  await page.route('**/*', async route => {
    const request = route.request(), url = new URL(request.url()), pathname = url.pathname
    if (url.origin !== origin) { errors.push('Unexpected external request'); return route.abort() }
    if (!pathname.startsWith('/api/')) return route.continue()
    if (pathname === '/api/agents') return route.fulfill({ json: [agent] })
    if (pathname === `/api/agents/${agentId}` && request.method() === 'PUT') {
      agent = { ...agent, ...request.postDataJSON() }; storedCount = 500
      return route.fulfill({ json: agent })
    }
    if (pathname === `/api/agents/${agentId}/conversations`) return route.fulfill({ json: [conversation] })
    // Whole histories: every window reaches the first run.
    if (pathname === `/api/conversations/${conversationId}/history-window`) return route.fulfill({ json: { fromRunId: null } })
    if (pathname === `/api/conversations/${conversationId}/messages`) return route.fulfill({ json: messages })
    if (pathname === `/api/conversations/${conversationId}/runs`) return route.fulfill({ json: currentRuns() })
    if (pathname === '/api/runs/run-a' || pathname === '/api/runs/run-b') return route.fulfill({ json: run(pathname.endsWith('run-a') ? 'run-a' : 'run-b', pathname.endsWith('run-a') ? 'succeeded' : runStatus) })
    if (pathname === `/api/conversations/${conversationId}/tool-executions`) return route.fulfill({ json: tools })
    if (pathname === `/api/conversations/${conversationId}/compactions`) {
      compactionRequests.push(url.search)
      if (url.searchParams.get('succeededOnly') === 'true') {
        assert.equal(url.searchParams.get('limit'), '1')
        const beforeId = url.searchParams.get('beforeId')
        const before = beforeId === null ? boundaries.length : boundaries.findIndex(item => item.id === beforeId)
        assert.ok(before >= 0, 'Owned boundary cursor is known')
        return route.fulfill({ json: before > 0 ? [boundaries[before - 1]] : [] })
      }
      assert.equal(url.searchParams.get('history'), 'true')
      if (holdAttemptPage) { holdAttemptPage = false; heldAttemptPage = route; return }
      return route.fulfill({ json: attempts })
    }
    if (pathname === `/api/conversations/${conversationId}/provider-selection`) {
      const selected = request.postDataJSON()
      conversation = { ...conversation, providerId: selected.providerId, providerName: selected.providerId === codexProviderId ? 'Fixture Codex' : 'Fixture provider', selectedModel: selected.model, reasoningEffort: selected.reasoningEffort }
      return route.fulfill({ json: conversation })
    }
    if (pathname === `/api/conversations/${conversationId}/execution-scopes`) return route.fulfill({ json: { selectionRequired: false, scopes: [{ resumeRunId: '50000000-0000-4000-8000-000000000001', kind: 'ordinary', createdAt: stamp }] } })
    if (pathname === `/api/conversations/${conversationId}/context-estimate`) {
      counts.push(request.postDataJSON())
      if (conversation.providerId === codexProviderId) return route.fulfill({ status: 503, json: { error: 'Native Codex exact counting is unavailable' } })
      if (holdCount) { holdCount = false; heldCount = route; return }
      const candidate = request.postDataJSON().candidateMessage === null ? 0 : 10
      return route.fulfill({ json: { contextMaximum: 8192, currentPromptTokens: storedCount, promptTokens: storedCount + candidate, candidateMessageTokens: candidate, availableTokens: 8192 - storedCount - candidate } })
    }
    if (pathname === '/api/runs/run-b/steer') { assert.ok(codexPlugin.capabilityNames.includes('runSteering')); steering.push(request.postDataJSON()); return route.fulfill({ json: { disposition: 'unknown' } }) }
    // A message sent during a run waits in the server's queue (the live state of this fixture does not list it).
    if (pathname === `/api/conversations/${conversationId}/queue`) {
      const body = request.postDataJSON()
      queued.push(body)
      return route.fulfill({ status: 202, json: { disposition: 'queued', entry: { id: '5a000000-0000-4000-8000-000000000001', requestId: body.requestId,
        runId: currentRunId, content: body.content, attachments: [], createdAt: stamp, queueVersion: 'a'.repeat(64) } } })
    }
    if (pathname === `/api/conversations/${conversationId}/turns`) { turnCount++; return route.fulfill({ status: 409, json: { error: 'Unexpected automatic replay', code: 'run_active' } }) }
    if (pathname === '/api/providers/model-catalog') {
      catalogBodies.push(request.postDataJSON())
      if (holdCatalog) { holdCatalog = false; heldCatalog = route; return }
      return route.fulfill({ json: modelCatalog('new-catalog-model') })
    }
    if (pathname === `/api/providers/${providerId}/models`) return route.fulfill({ json: modelCatalog('fixture-model') })
    if (pathname === `/api/providers/${providerId}/status`) return route.fulfill({ json: { providerId, status: 'reachable', metadata: null } })
    if (pathname === `/api/providers/${providerId}` && request.method() === 'PUT') {
      providerWrites.push(request.postDataJSON())
      return route.fulfill({ status: 204 })
    }
    if (pathname === `/api/providers/${codexProviderId}/models`) return route.fulfill({ json: modelCatalog('fixture-model', codexProviderId, 'codex') })
    if (pathname === '/api/provider-plugins/codex/authentication') return route.fulfill({ json: { authenticated: false, accountType: null, displayIdentifier: null, planType: null } })
    if (pathname === '/api/providers') return route.fulfill({ json: [{ ...provider, scope: 'instance' }, { ...codexProvider, scope: 'personal' }] })
    if (pathname === '/api/admin/providers') return route.fulfill({ json: { providers: [provider], unavailableDefaultRoles: [] } })
    if (pathname === '/api/provider-plugins') return route.fulfill({ json: [plugin, codexPlugin] })
    if (pathname === '/api/https') {
      if (request.method() === 'GET') {
        if (holdHttps) { holdHttps = false; heldHttps = route; return }
        return route.fulfill({ json: httpsStatus })
      }
      httpsWrites.push(request.method())
      if (malformedHttps) return route.fulfill({ status: 200, contentType: 'application/json', body: '{invalid' })
      httpsStatus = { ...httpsStatus, hostname: request.postDataJSON().hostname, httpsUrl: `https://${request.postDataJSON().hostname}/` }
      return route.fulfill({ json: httpsStatus })
    }
    if (pathname === '/api/settings') return route.fulfill({ json: settings })
    if (pathname === '/api/goal-ledger/status') return route.fulfill({ json: { mode: 'disabled', observes: false, activeForAll: false, canaryOwnerCount: 0, canaryConversationCount: 0, providerConfigured: false, providerEligible: false, providerId: null, providerName: null, providerModel: null } })
    if (pathname === '/api/provider/status') return route.fulfill({ json: { provider: 'Fixture', model: 'fixture-model', status: 'reachable', contextMaximum: 8192, contextCapabilityStatus: 'available', compatibilityStatus: 'compatible', reservedCompletionTokens: 4096, exactPromptCountingStatus: 'not_probed' } })
    if (pathname === '/api/health/live') return route.fulfill({ json: { status: 'live' } })
    if (pathname === '/api/health/ready') return route.fulfill({ json: { status: 'ready', database: 'ready' } })
    if (pathname === '/api/me') return route.fulfill({ json: { id: owner, displayName: 'Fixture user' } })
    if (pathname === '/api/push/configuration') return route.fulfill({ json: { available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true } })
    if (pathname === '/api/notifications/state/v2') return route.fulfill({ json: attentionPage(url) })
    if (pathname === '/api/skills/settings') return route.fulfill({ json: { mode: 'disabled' } })
    if (pathname === '/api/storage') {
      if (holdStorage) { holdStorage = false; heldStorage = route; return }
      return route.fulfill({ json: invalidStorage ? { ...storage, canonicalHistoryAutomaticDeletion: true } : { ...storage, ...storageRole } })
    }
    if (pathname === `/api/conversations/${conversationId}/attachments`) {
      if (request.method() === 'POST') {
        const form = await new Request('http://owned-fixture.invalid/upload', { method: 'POST',
          headers: { 'Content-Type': request.headers()['content-type'] }, body: request.postDataBuffer() }).formData()
        const file = form.get('file')
        assert.equal(file.name, attachment.fileName)
        assert.equal(file.size, attachment.byteLength)
        assert.equal(createHash('sha256').update(Buffer.from(await file.arrayBuffer())).digest('hex'), attachment.sha256)
        staged = [attachment]
        return route.fulfill({ status: 201, headers: { Location: `/api/conversations/${conversationId}/attachments/${attachment.id}` }, json: attachment })
      }
      if (holdStagingRead) { holdStagingRead = false; heldStagingRead = route; return }
      return route.fulfill({ json: staged })
    }
    if (pathname === `/api/conversations/${conversationId}/attachments/${attachment.id}` && request.method() === 'DELETE') {
      attachmentDeletes++
      if (retirementConfirmed) staged = []
      return route.fulfill({ status: 503, json: { error: retirementConfirmed ? 'Fixture retirement committed; physical cleanup pending.' : 'Fixture retirement acknowledgement unavailable.',
        attachmentId: attachment.id, stagedRetired: retirementConfirmed, retirementUnconfirmed: !retirementConfirmed, cleanupPending: true, workspacePath: attachment.workspacePath } })
    }
    if (['reasoning-messages', 'exec-jobs'].some(endpoint => pathname === `/api/conversations/${conversationId}/${endpoint}`)
      || ['/api/channel-plugins', '/api/channel-accounts', '/api/channel-bindings'].includes(pathname)) return route.fulfill({ json: [] })
    // The conversation header's MCP control reads the selection (mcp.ts); this fixture registers no MCP servers.
    if (pathname === `/api/conversations/${conversationId}/mcp` && request.method() === 'GET')
      return route.fulfill({ json: { readOnly: false, servers: [], totals: { enabledTools: 0, tokenEstimate: 0 } } })
    // The conversation header's node control, for a Harness with no devices.
    const companion = companionFixtureBody(pathname, request.method())
    if (companion) return route.fulfill({ json: companion })
    errors.push('Unexpected API request: ' + request.method() + ' ' + pathname)
    return route.fulfill({ status: 404, json: { error: 'Unexpected fixture route' } })
  })
  await installSessionRoutes(page)
  // No conversation here waits on a timer (pendingWake.ts).
  await page.route('**/api/conversations/*/pending-wake', (route) => route.fulfill({ json: { wake: null } }))
  await page.goto(origin)
  const context = page.locator('.composer-status-text')
  await context.filter({ hasText: 'snapshot 100' }).waitFor()
  const before = counts.length
  maintenanceFailures = [{ executionScopeId: 'fixture-scope', kind: 'conversation', state: 'failed', phase: 'measurement',
    providerId: null, providerName: null, providerModel: null, diagnostic: 'Fixture SSE was handled', firstFailedAt: stamp, lastFailedAt: stamp, failureCount: 1, resolvedAt: null }]
  await emit()
  await page.getByText('Fixture SSE was handled', { exact: true }).waitFor()
  await page.waitForTimeout(750)
  assert.equal(counts.length, before)
  checks.push('Identical durable SSE snapshots do not cancel or repeat exact counting')
  await page.locator('.attachment-controls input[type="file"]').setInputFiles({ name: attachment.fileName, mimeType: 'text/plain', buffer: attachmentBytes })
  await page.getByRole('button', { name: 'Remove ' + attachment.fileName, exact: true }).click()
  await page.getByRole('alert').filter({ hasText: 'retirement acknowledgement unavailable' }).waitFor()
  assert.equal(await page.getByRole('button', { name: 'Remove ' + attachment.fileName, exact: true }).count(), 1)
  await page.waitForTimeout(100)
  assert.equal(attachmentDeletes, 1)
  retirementConfirmed = true
  await page.getByRole('button', { name: 'Remove ' + attachment.fileName, exact: true }).click()
  await page.getByRole('alert').filter({ hasText: 'retirement committed; physical cleanup pending' }).waitFor()
  assert.equal(await page.getByRole('button', { name: 'Remove ' + attachment.fileName, exact: true }).count(), 0)
  assert.equal(attachmentDeletes, 2)
  checks.push('Unknown retirement retains staged item; confirmed canonical retirement removes it while preserving cleanup warning and never replaying automatically')
  holdCount = true
  await page.locator('#message').fill('old draft')
  await assertEventually(() => Boolean(heldCount))
  storedCount = 400
  messages = [{ ...messages[0], content: 'Changed text with unchanged ID' }]
  tools = [{ ...tool, stdout: 'Changed receipt with unchanged ID' }]
  await page.locator('#message').fill('new draft'); await emit()
  await page.getByText('Changed text with unchanged ID', { exact: true }).waitFor()
  assert.match(await page.locator('.tool-bubble pre').textContent(), /Changed receipt with unchanged ID/)
  assert.doesNotMatch(await context.innerText(), /snapshot 100/)
  await context.filter({ hasText: 'snapshot 400' }).waitFor()
  await heldCount.fulfill({ json: { contextMaximum: 8192, currentPromptTokens: 200, promptTokens: 220, candidateMessageTokens: 20, availableTokens: 7972 } })
  await page.waitForTimeout(100)
  assert.match(await context.innerText(), /snapshot 400/)
  assert.equal(await page.locator('label[for="message"]').innerText(), 'New user message (10 tokens)')
  checks.push('Changed content/tool receipt and new draft reject a delayed old count even when fetch ignores abort')
  await page.getByRole('button', { name: 'Agents', exact: true }).click()
  await page.locator('#edit-agent-prompt').fill('Changed system prompt')
  await page.getByRole('button', { name: 'Save changes', exact: true }).click()
  await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
  await context.filter({ hasText: 'snapshot 500' }).waitFor()
  checks.push('Acknowledged system prompt change invalidates context measurement without message ID changes')
  await page.locator('#message').fill('')
  await page.locator('#conversation-provider').selectOption(codexProviderId)
  await page.waitForFunction(id => document.querySelector('#conversation-provider')?.value === id && !document.querySelector('#conversation-provider')?.disabled, codexProviderId)
  currentRunId = 'run-b'; runStatus = 'running'; await emit()
  await page.getByRole('button', { name: 'Stop', exact: true }).waitFor()
  await page.locator('#message').fill('one ambiguous steering request')
  await page.getByRole('button', { name: 'Queue', exact: true }).click()
  await page.getByRole('button', { name: 'Steer active run with first queued turn' }).click()
  await page.locator('.queued-turn-phase').filter({ hasText: 'Failed' }).waitFor()
  assert.equal(steering.length, 1)
  // The steering request is the queued message itself: its text under its request ID, which the server turns into steering.
  assert.deepEqual(steering[0], { content: 'one ambiguous steering request', requestId: queued[0].requestId, expectedQueueVersion: 'a'.repeat(64) })
  assert.equal(queued.length, 1)
  runStatus = 'succeeded'; await emit(); await page.waitForTimeout(750)
  assert.equal(turnCount, 0)
  assert.equal(steering.length, 1)
  checks.push('Malformed steering 2xx retains failed original request rather than automatically sending a normal turn')
  // The Storage section measures when it is shown and again on Refresh; a held first read must not replace the newer one.
  holdStorage = true
  await page.getByRole('button', { name: 'Settings', exact: true }).click()
  await page.getByRole('button', { name: /^Storage/ }).click()
  await assertEventually(() => Boolean(heldStorage))
  const storageView = page.locator('.storage-governance')
  await storageView.getByRole('button', { name: 'Refreshing…', exact: true }).waitFor()
  assert.equal(await storageView.getByRole('button', { name: 'Refreshing…', exact: true }).isDisabled(), true)
  await page.getByRole('button', { name: /^Connections/ }).click()
  await page.getByRole('button', { name: /^Storage/ }).click()
  await storageView.getByText('4 · 20 B', { exact: false }).waitFor()
  await heldStorage.fulfill({ json: { ...storage, messageCount: 999 } })
  await page.waitForTimeout(100)
  assert.match(await storageView.innerText(), /4 · 20 B/)
  assert.doesNotMatch(await storageView.innerText(), /999/)
  assert.match(await storageView.innerText(), /File copies awaiting deletion\s+2\s+Removed unsent files whose copy on disk is still to be deleted\.\s+1 could not be deleted automatically/i)
  assert.doesNotMatch(await storageView.innerText(), /Housekeeping runs/)
  // An Administrator's reply has the instance-wide figures: the housekeeping pass and the database size.
  const refreshStorage = async (reply) => {
    storageRole = reply
    await storageView.getByRole('button', { name: 'Refresh', exact: true }).click()
    await storageView.getByRole('button', { name: 'Refresh', exact: true }).waitFor()
    return (await storageView.innerText()).replace(/\s+/g, ' ')
  }
  const administratorStorage = await refreshStorage({ housekeeping: { intervalHours: 6, lastCompletedAt: '2026-10-01T12:00:00Z', lastRemoved: 14, lastFailedSteps: [], nextRunAt: '2026-10-01T18:00:00Z' } })
  assert.match(administratorStorage, /Housekeeping runs every 6 hours\. Last run .+: removed 14 items across all accounts\. Next run .+\./)
  assert.match(administratorStorage, /Database 1\.0 KiB The whole server, every account\./i)
  // Until the first pass after a start finishes (it starts with the server), the card says so instead of a time.
  assert.match(await refreshStorage({ housekeeping: { intervalHours: 6, lastCompletedAt: null, lastRemoved: null, lastFailedSteps: [], nextRunAt: null } }),
    /Housekeeping runs every 6 hours\. The first run since the server started has not finished yet\./)
  assert.match(await refreshStorage({ housekeeping: { intervalHours: 6, lastCompletedAt: '2026-10-01T12:00:00Z', lastRemoved: 0, lastFailedSteps: ['staged-file'], nextRunAt: '2026-10-01T12:05:00Z' } }),
    /The last run could not clean up unsent files\. It tries again .+; the server log has the cause\./)
  // A User's reply withholds both (null): the card shows the account's own figures and claims nothing about a pass or the server.
  const userStorage = await refreshStorage({ databaseBytes: null, housekeeping: null })
  assert.match(userStorage, /Messages 4 · 20 B/i)
  assert.doesNotMatch(userStorage, /Housekeeping runs|Last run|all accounts|every account/i)
  assert.equal(await storageView.locator('.storage-metrics dt').filter({ hasText: 'Database' }).count(), 0)
  checks.push('Storage shows an Administrator the housekeeping pass (finished, not yet finished, a failed step) and the database size, and a reply without them (a User’s) only the account’s own figures')
  storageRole = {}
  invalidStorage = true
  await storageView.getByRole('button', { name: 'Refresh', exact: true }).click()
  await storageView.getByRole('alert').filter({ hasText: 'invalid or unsupported retention metadata' }).waitFor()
  assert.equal(await storageView.locator('.storage-metrics').count(), 0)
  checks.push('Actual storage view measures when shown, fences an abort-ignoring stale response, reports copies awaiting deletion separately, refreshes on request and rejects an unsupported retention policy without old/zero metrics')
  await page.evaluate(() => {
    const native = window.requestAnimationFrame.bind(window), held = []
    window.requestAnimationFrame = callback => { held.push(callback); return -held.length }
    window.__releaseEditorFrames = () => {
      window.requestAnimationFrame = native
      for (const callback of held.splice(0)) callback(performance.now())
    }
  })
  await page.getByRole('button', { name: /Add provider/ }).click()
  await page.locator('#provider-configuration-baseUrl').focus()
  await page.evaluate(() => window.__releaseEditorFrames())
  assert.equal(await page.evaluate(() => document.activeElement.id), 'provider-configuration-baseUrl')
  checks.push('Delayed editor autofocus cannot steal an explicit user focus change and redirect typed input')
  await page.locator('#provider-name').fill('Discovery fixture')
  assert.equal(await page.locator('#provider-name').inputValue(), 'Discovery fixture')
  await page.locator('#provider-configuration-baseUrl').fill('http://old-fixture/v1')
  assert.equal(await page.locator('#provider-configuration-baseUrl').inputValue(), 'http://old-fixture/v1')
  await page.locator('#provider-model').fill('manual-model')
  assert.equal(await page.locator('#provider-model').inputValue(), 'manual-model')
  assert.deepEqual(await page.locator('form[aria-labelledby="provider-form-title"]').evaluate(form => ({
    name: form.querySelector('#provider-name').value, baseUrl: form.querySelector('#provider-configuration-baseUrl').value,
    model: form.querySelector('#provider-model').value, timeout: form.querySelector('#provider-timeout').value,
  })), { name: 'Discovery fixture', baseUrl: 'http://old-fixture/v1', model: 'manual-model', timeout: '900' }, 'Discovery is exercised with the intended valid draft')
  holdCatalog = true
  await page.getByRole('button', { name: 'Discover models', exact: true }).click()
  await assertEventually(() => Boolean(heldCatalog)).catch(async failure => {
    throw new Error(failure.message + '; isolated form diagnostic: ' + await page.locator('form[aria-labelledby="provider-form-title"]').innerText())
  })
  await page.locator('#provider-configuration-baseUrl').fill('http://new-fixture/v1')
  await page.getByRole('button', { name: 'Discover models', exact: true }).click()
  await page.locator('#provider-model option[value="new-catalog-model"]').waitFor({ state: 'attached' })
  await heldCatalog.fulfill({ json: modelCatalog('stale-catalog-model') })
  await page.waitForTimeout(100)
  assert.equal(await page.locator('#provider-model').inputValue(), 'new-catalog-model')
  assert.equal(await page.getByRole('button', { name: 'Discover models', exact: true }).isEnabled(), true)
  checks.push('Same-type changed endpoint and newer discovery fence stale catalog/model/loading completion')
  await closeProviderForm()

  // Authentication: a stored credential is shown as configured (basic: with its username), never with a value.
  const SECRET = 'synthetic-provider-secret'
  const providerForm = page.locator('form[aria-labelledby="provider-form-title"]')
  const auth = providerForm.getByRole('group', { name: 'Authentication' })
  const radio = name => auth.getByRole('radio', { name, exact: true })
  await page.locator('.provider-card-select').filter({ hasText: 'Fixture provider' }).click()
  await auth.waitFor()
  assert.equal(await auth.locator('#provider-credential-kind').inputValue(), 'basic')
  await auth.getByText('Configured: basic credentials for the username “fixture-admin”. Values are write-only and never shown.', { exact: true }).waitFor()
  assert.equal(await radio('Keep it').isChecked(), true)
  assert.equal(await radio('Replace it').count() + await radio('Remove it').count(), 2)
  assert.equal(await auth.locator('input[type="password"]').count(), 0, 'a kept credential offers no value field')
  // Another origin cannot keep it: only Replace or Remove, with the reason.
  await providerForm.locator('#provider-configuration-baseUrl').fill('http://moved-fixture/v1')
  assert.equal(await radio('Keep it').count(), 0)
  assert.equal(await radio('Replace it').isChecked(), true)
  await auth.getByText('The base URL now points to another server, so the stored credential is not sent there: replace or remove it.', { exact: true }).waitFor()
  assert.equal(await auth.locator('#provider-credential-password').getAttribute('autocomplete'), 'new-password')
  await providerForm.locator('#provider-configuration-baseUrl').fill('http://fixture/v1')
  assert.equal(await radio('Keep it').isChecked(), true)
  // Discovery names the edited provider and sends the credential draft.
  await providerForm.getByRole('button', { name: 'Discover models', exact: true }).click()
  await assertEventually(() => catalogBodies.at(-1)?.providerId === providerId)
  assert.deepEqual(catalogBodies.at(-1).credential, { action: 'keep' })
  await radio('Replace it').check()
  assert.equal(await auth.locator('#provider-credential').inputValue(), 'fixture-admin')
  await auth.locator('#provider-credential-password').fill(SECRET)
  const discovered = catalogBodies.length
  await providerForm.getByRole('button', { name: 'Discover models', exact: true }).click()
  await assertEventually(() => catalogBodies.length > discovered)
  assert.deepEqual(catalogBodies.at(-1).credential, { action: 'replace', kind: 'basic', username: 'fixture-admin', password: SECRET })
  assert.equal(await auth.locator('#provider-credential-password').inputValue(), SECRET, 'discovery keeps the typed value for saving')
  await providerForm.getByRole('button', { name: 'Save provider', exact: true }).click()
  await assertEventually(() => providerWrites.length === 1)
  assert.deepEqual(providerWrites[0].credential, { action: 'replace', kind: 'basic', username: 'fixture-admin', password: SECRET })
  await page.getByText('Provider saved.', { exact: true }).waitFor()
  // Reopened, the form holds no saved or typed secret.
  await page.locator('.provider-card-select').filter({ hasText: 'Fixture provider' }).click()
  assert.equal(await radio('Keep it').isChecked(), true)
  await radio('Replace it').check()
  assert.equal(await auth.locator('#provider-credential-password').inputValue(), '')
  await radio('Remove it').check()
  await auth.getByText('Requests then carry no credential.', { exact: true }).waitFor()
  await providerForm.getByRole('button', { name: 'Save provider', exact: true }).click()
  await assertEventually(() => providerWrites.length === 2)
  assert.deepEqual(providerWrites[1].credential, { action: 'remove' })
  // Another method replaces the stored one; None removes it.
  await page.locator('.provider-card-select').filter({ hasText: 'Fixture provider' }).click()
  await auth.locator('#provider-credential-kind').selectOption('bearer')
  assert.equal(await radio('Keep it').count(), 0)
  assert.equal(await auth.locator('#provider-credential').getAttribute('type'), 'password')
  await auth.getByText('The stored credential of the previous method is replaced.', { exact: false }).waitFor()
  await auth.locator('#provider-credential-kind').selectOption('none')
  await auth.getByText('Requests carry no credential. Saving removes the stored credential.', { exact: true }).waitFor()
  await auth.locator('#provider-credential-kind').selectOption('headers')
  await auth.locator('#provider-credential').fill('Host')
  await auth.locator('#provider-auth-header-0-value').fill('x')
  await providerForm.getByRole('button', { name: 'Save provider', exact: true }).click()
  await auth.locator('#provider-credential-error').filter({ hasText: 'Harness sets the Host header itself; it cannot be configured.' }).waitFor()
  assert.equal(providerWrites.length, 2)
  await closeProviderForm()
  // A new HTTP provider starts without a credential; Basic asks for both values. Its /v1 rule is TensorFold's.
  await page.getByRole('button', { name: /Add provider/ }).click()
  assert.equal(await auth.locator('#provider-credential-kind').inputValue(), 'none')
  await auth.locator('#provider-credential-kind').selectOption('basic')
  assert.equal(await auth.locator('#provider-credential').getAttribute('autocomplete'), 'off')
  assert.equal(await auth.locator('#provider-credential-password').getAttribute('type'), 'password')
  await auth.locator('#provider-credential-password').fill(SECRET)
  assert.doesNotMatch(await page.evaluate(() => JSON.stringify({ ...localStorage }) + JSON.stringify({ ...sessionStorage })), new RegExp(SECRET))
  await closeProviderForm()
  assert.equal(requestUrls.filter(url => url.includes(SECRET)).length, 0)
  checks.push('Provider Authentication shows a stored credential as configured without values, forces Replace or Remove for another origin, sends providerId and the credential draft with discovery, saves keep/replace/remove exactly, clears typed secrets and never puts them in URLs or browser storage')
  await page.getByRole('button', { name: /^Connections/ }).click()
  const https = page.locator('.https-settings')
  await https.locator('#settings-https-hostname').fill('new.example')
  holdHttps = true
  // Two committed DOM handlers in one turn exercise the old-read/write race
  // before rendering hides loading controls; refs must arbitrate admission.
  await https.evaluate(form => { [...form.querySelectorAll('button')].find(button => button.textContent === 'Refresh status').click(); form.requestSubmit() })
  await assertEventually(() => Boolean(heldHttps))
  await https.getByRole('status').filter({ hasText: 'Managed HTTPS is ready' }).waitFor()
  await heldHttps.fulfill({ json: { ...httpsStatus, hostname: 'stale.example', httpsUrl: 'https://stale.example/' } })
  await page.waitForTimeout(100)
  assert.equal(await https.locator('#settings-https-hostname').inputValue(), 'new.example')
  assert.equal(httpsWrites.length, 1)
  malformedHttps = true
  await https.locator('#settings-https-hostname').fill('unverified.example')
  await https.getByRole('button', { name: 'Update hostname', exact: true }).click()
  await https.getByRole('alert').filter({ hasText: 'request was acknowledged' }).waitFor()
  assert.match(await https.getByRole('status').innerText(), /acknowledged.*unverified/)
  await page.waitForTimeout(750)
  assert.equal(httpsWrites.length, 2)
  assert.equal(await https.locator('#settings-https-hostname').count(), 0)
  checks.push('Held HTTPS GET cannot overwrite write acknowledgement; malformed 2xx stays acknowledged/status-unverified with no replay')

  // A long failed-attempt tail must neither scan nor hide the latest success;
  // an old active SSE outlier must not skip the missing middle boundary.
  const compaction = (index, status = 'succeeded') => ({ id: `00000000-0000-4000-8000-${String(index).padStart(12, '0')}`,
    conversationId, parentCompactionId: null, triggerRunId: null, status, cutoffKind: 'ordinary_turn', cutoffSourceId: 'boundary-message-' + index,
    sourceUnitCount: 2, sourceUsage: 1000, outputUsage: status === 'succeeded' ? 100 : null,
    contextUsageBefore: 1000, contextUsageAfter: status === 'succeeded' ? 100 : null, contextUsageMaximum: 8192, contextUsageUnit: 'tokens',
    archiveContent: status === 'succeeded' ? 'Bounded fixture archive ' + index : null, recentContent: status === 'succeeded' ? 'Bounded fixture recent ' + index : null,
    error: status === 'failed' ? 'Controlled failed attempt' : null,
    createdAt: new Date(Date.UTC(2026, 9, 6, 0, 0, index)).toISOString(), completedAt: new Date(Date.UTC(2026, 9, 6, 0, 0, index + 1)).toISOString(),
    providerName: 'Fixture provider', providerModel: 'fixture-model', active: index === 0 })
  boundaries = [0, 20, 30].map(index => compaction(index))
  attempts = Array.from({ length: 50 }, (_, index) => compaction(index + 60, 'failed'))
  messages = [{ ...messages[0], id: 'raw-before-boundary', content: 'Raw oldest transcript is preserved', createdAt: '2026-10-05T23:59:59Z' },
    ...[0, 20, 30, 31].map(index => ({ ...messages[0], id: 'boundary-message-' + index, content: 'Boundary fixture message ' + index, createdAt: new Date(Date.UTC(2026, 9, 6, 0, 0, index)).toISOString() }))]
  currentRunId = 'run-a'; runStatus = 'succeeded'
  conversation = { ...conversation, providerId, providerName: 'Fixture provider' }
  liveCompactions = []; maintenanceFailures = []
  compactionRequests.length = 0
  holdAttemptPage = true
  await page.evaluate(() => { sessionStorage.clear(); localStorage.clear() })
  // Open the base URL afresh: a reload would keep the routed view (#/settings),
  // and the conversation loads only once Chat is shown.
  await page.goto(origin)
  await assertEventually(() => Boolean(heldAttemptPage))
  liveCompactions = [boundaries[0], { ...boundaries[2], status: 'pending', archiveContent: null, recentContent: null,
    outputUsage: null, contextUsageAfter: null, completedAt: null, active: false }]
  await emit()
  await heldAttemptPage.fulfill({ json: attempts })
  const firstRow = () => page.locator('[data-transcript-key]').first().getAttribute('data-transcript-key')
  await page.waitForFunction(id => document.querySelector('[data-transcript-key]')?.getAttribute('data-transcript-key') === 'compaction:' + id, boundaries[2].id)
  assert.match(await page.locator('[data-transcript-key]').first().innerText(), /current status unavailable/)
  assert.equal(await page.getByRole('article', { name: 'Context summarization in progress' }).count(), 0)
  checks.push('Deferred initial pending SSE cannot replace later REST successful receipt; activation remains explicitly unknown')
  assert.equal(compactionRequests.length, 2)
  assert.match(await page.locator('.history-loader small').innerText(), /attempt.*outside the loaded window/)
  liveCompactions = [boundaries[0], boundaries[2]]
  await emit()
  assert.equal(await firstRow(), 'compaction:' + boundaries[2].id)
  // Each step is the control's own action. A pointer click would first scroll the button into view, and in this short
  // transcript (it overflows by a few pixels) that scroll reaches the top, which itself loads older history: the step
  // would run twice or race the click. The button is pressed where it is, once it is enabled.
  const loadOlderHistory = async () => {
    const control = page.getByRole('button', { name: 'Load older history', exact: true })
    await control.waitFor()
    await page.waitForFunction(() => [...document.querySelectorAll('.history-loader button')].some(button => !button.disabled))
    await control.dispatchEvent('click')
  }
  await loadOlderHistory()
  await page.waitForFunction(id => document.querySelector('[data-transcript-key]')?.getAttribute('data-transcript-key') === 'compaction:' + id, boundaries[1].id)
  assert.equal(compactionRequests.length, 3)
  assert.ok(compactionRequests[2].includes('succeededOnly=true') && compactionRequests[2].includes('beforeId=' + boundaries[2].id))
  await loadOlderHistory()
  await page.waitForFunction(id => document.querySelector('[data-transcript-key]')?.getAttribute('data-transcript-key') === 'compaction:' + id, boundaries[0].id)
  assert.equal(compactionRequests.length, 4)
  await loadOlderHistory()
  await page.waitForFunction(() => document.querySelector('[data-transcript-key]')?.getAttribute('data-transcript-key') === 'message:raw-before-boundary')
  assert.equal(compactionRequests.length, 5)
  assert.equal(compactionRequests.filter(query => query.includes('history=true')).length, 1)
  checks.push('Initial failed tail uses two bounded reads; each explicit earlier boundary uses one lookup, old active outlier cannot skip middle success, empty lookup safely reveals raw transcript')
  // A terminal buffered receipt may be newer than a held REST pending row.
  // Promote lifecycle and content without inventing its independent activation.
  const terminalBuffered = { ...compaction(130), active: true }
  messages = [...messages, ...[130, 131].map(index => ({ ...messages.at(-1), id: 'boundary-message-' + index,
    content: 'Buffered receipt boundary ' + index, createdAt: new Date(Date.UTC(2026, 9, 6, 0, 0, index)).toISOString() }))]
  boundaries = []
  attempts = [{ ...terminalBuffered, status: 'pending', active: false, archiveContent: null, recentContent: null,
    outputUsage: null, contextUsageAfter: null, completedAt: null }]
  liveCompactions = []
  heldAttemptPage = null
  holdAttemptPage = true
  await page.goto(origin)
  await assertEventually(() => Boolean(heldAttemptPage))
  liveCompactions = [terminalBuffered]
  await emit()
  await heldAttemptPage.fulfill({ json: attempts }); heldAttemptPage = null
  const promoted = page.locator(`[data-transcript-key="compaction:${terminalBuffered.id}"]`)
  await promoted.waitFor()
  await promoted.getByText('Context boundary (current status unavailable)', { exact: true }).waitFor()
  await promoted.locator('summary').click()
  await promoted.getByText('Bounded fixture archive 130', { exact: true }).waitFor()
  assert.equal(await page.getByRole('article', { name: 'Context summarization in progress' }).count(), 0)
  checks.push('Buffered terminal receipt advances a held pending REST row, preserving content and unknown activation')
  // A background read must not discard upload ACKs or resurrect removal ACKs,
  // including an attachment inserted and removed after that read began.
  const staging = page.getByRole('list', { name: 'Files ready to send' })
  const upload = () => page.locator('input[type="file"]').setInputFiles({ name: attachment.fileName,
    mimeType: 'text/plain', buffer: attachmentBytes })
  holdStagingRead = true
  assert.ok(await page.evaluate(id => window.__invalidateConversation(id), conversationId) > 0)
  await assertEventually(() => Boolean(heldStagingRead))
  await upload()
  await staging.getByText(attachment.fileName, { exact: true }).waitFor()
  await heldStagingRead.fulfill({ json: [] }); heldStagingRead = null
  await page.waitForTimeout(100)
  await staging.getByText(attachment.fileName, { exact: true }).waitFor()
  checks.push('A stale background staging read preserves a later upload acknowledgement')
  retirementConfirmed = true
  await page.getByRole('button', { name: 'Remove ' + attachment.fileName, exact: true }).click()
  await staging.waitFor({ state: 'detached' })
  holdStagingRead = true
  assert.ok(await page.evaluate(id => window.__invalidateConversation(id), conversationId) > 0)
  await assertEventually(() => Boolean(heldStagingRead))
  await upload()
  await staging.getByText(attachment.fileName, { exact: true }).waitFor()
  const responseBetweenUploadAndRemoval = [...staged]
  await page.getByRole('button', { name: 'Remove ' + attachment.fileName, exact: true }).click()
  await staging.waitFor({ state: 'detached' })
  await page.evaluate(() => {
    window.__stagingResurrections = []
    new MutationObserver(records => {
      for (const record of records) for (const node of record.addedNodes)
        if (node.nodeType === Node.ELEMENT_NODE && (node.matches?.('.staged-attachments') || node.querySelector?.('.staged-attachments')))
          window.__stagingResurrections.push(node.textContent)
    }).observe(document.body, { childList: true, subtree: true })
  })
  await heldStagingRead.fulfill({ json: responseBetweenUploadAndRemoval }); heldStagingRead = null
  await page.waitForTimeout(150)
  assert.equal(await staging.count(), 0)
  assert.deepEqual(await page.evaluate(() => window.__stagingResurrections), [])
  checks.push('A post-start upload followed by confirmed removal cannot be resurrected by an intervening REST snapshot')
  assert.deepEqual(errors, [])
  console.log(JSON.stringify({ environment: { node: process.version, chromium: browser.version(), productionBuild: true, mockedHttp: true, abortIgnoringReadFixtures: true }, checks }, null, 2))
} catch (error) { failures.push(error) }
finally {
  try { await browser?.close() } catch (error) { failures.push(error) }
  try { if (server) await new Promise((resolve, reject) => server.httpServer.close(error => error ? reject(error) : resolve())) } catch (error) { failures.push(error) }
  try { await app.dispose() } catch (error) { failures.push(error) }
}
if (failures.length) throw new AggregateError(failures, 'App authority browser verification failed')

async function assertEventually(predicate) {
  const deadline = Date.now() + 15000
  while (!predicate()) {
    if (Date.now() >= deadline) throw new Error('Controlled request was not observed before its deadline')
    await new Promise(resolve => setTimeout(resolve, 10))
  }
}
