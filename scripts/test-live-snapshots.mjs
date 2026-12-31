// Production App, isolated HTTP/EventSource fixtures. No production data or providers.
import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { isConversationState } from '../web/src/appState.ts'
import { conversationList } from './conversation-list-fixture.mjs'
import { installSessionRoutes, installFetchEventStreams } from './session-test-fixture.mjs'
import { webAppBuild } from './web-build-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const app = await webAppBuild('harness-live-snapshots-'), { output } = app
const failures = [], checks = []
let browser, server
try {
  await app.build()
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const page = await browser.newPage({ viewport: { width: 1400, height: 1000 } })
  page.setDefaultTimeout(15000)
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const errors = [], abortedHistoryReads = []
  page.on('requestfailed', request => {
    if (request.url().endsWith('/messages') && /abort|cancel/i.test(request.failure()?.errorText ?? '')) abortedHistoryReads.push(request.url())
  })
  page.on('pageerror', error => errors.push(error.message))
  await page.addInitScript(installFetchEventStreams)
  await page.addInitScript(() => {
    // Vite8's declared target includes Safari16.4/Chrome111. AbortSignal.any is
    // newer, so exercise the supported listener-based cancellation path directly.
    AbortSignal.any = undefined
    const sources = []
    let requests = 0
    const nativeFetch = window.fetch.bind(window)
    window.fetch = (...args) => { requests++; return nativeFetch(...args).finally(() => { requests-- }) }
    window.EventSource = class extends EventTarget {
      static CONNECTING = 0; static OPEN = 1; static CLOSED = 2
      constructor(url) { super(); this.url = url; this.readyState = 1; sources.push(this); queueMicrotask(() => this.onopen?.(new Event('open'))) }
      close() { this.readyState = 2 }
    }
    window.__liveFixture = {
      emit(type, value) { let delivered = 0; for (const source of sources) if (source.readyState === 1 && source.url.includes('/conversations/')) {
        source.dispatchEvent(new MessageEvent(type, { data: JSON.stringify(value) })); delivered++
      } return delivered },
      reconnect() { for (const source of sources) if (source.readyState === 1 && source.url.includes('/conversations/')) source.onerror?.(new Event('error')) },
      pending() { return requests },
      urls() { return sources.filter(source => source.readyState === 1).map(source => source.url) },
    }
  })
  const owner = 'fixture-user', agentId = '11111111-1111-4111-8111-111111111111'
  const conversationId = '22222222-2222-4222-8222-222222222222', otherId = '33333333-3333-4333-8333-333333333333'
  const stamp = '2026-10-06T00:00:00Z'
  let fixtureRuns = [], fixtureSessions = [], fixtureCompactions = [], fixtureExecJobs = [], fixtureTools = []
  const compactionResponses = []
  const execJobResponses = []
  let failJobs = false
  let messages = Array.from({ length: 8 }, (_, i) => ({ id: 'message-' + i, conversationId, runId: null,
    runSequence: null, role: 'user', content: 'Durable message ' + i, createdAt: new Date(Date.parse(stamp) + i * 1000).toISOString() }))
  const agent = { id: agentId, ownerUserId: owner, name: 'Fixture agent', systemPrompt: '' }
  let selectedModel = 'fixture-model', selectedReasoningEffort = null, selectedProviderId = 'provider-a'
  const modelCatalogQueries = [], providerCatalogQueries = [], providerSelectionMutations = []
  const conversation = id => ({ id, ownerUserId: owner, agentId, title: id === conversationId ? 'Live fixture' : 'Other fixture',
    providerId: selectedProviderId, providerName: selectedProviderId === 'provider-a' ? 'Fixture provider' : 'Second provider',
    selectedModel, reasoningEffort: selectedReasoningEffort, projectId: null, parentConversationId: null,
    lastActivityAt: id === conversationId ? stamp : '2026-10-01T00:00:00Z' })
  const settings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600,
    interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000,
    compactionEnableThinking: false,
    taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 }
  const provider = { id: 'provider-a', name: 'Fixture provider', type: 'tensorfold', baseUrl: 'http://fixture/v1', model: 'fixture-model',
    requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: { baseUrl: 'http://fixture/v1' },
    isDefaultChat: true, isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false,
    isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultSkillLearning: false, credential: { configured: false, kind: 'none', username: null } }
  const coverage = complete => ({ messagesComplete: complete, reasoningComplete: true, runsComplete: true,
    toolsComplete: true, compactionsComplete: true, historyComplete: complete })
  const snapshot = complete => ({ conversationId, agentId, messages: complete ? messages : messages.slice(-2), runs: fixtureRuns,
    reasoningMessages: [], toolExecutions: fixtureTools, execJobs: fixtureExecJobs, interactiveSessions: fixtureSessions, compactions: complete ? fixtureCompactions : fixtureCompactions.slice(-1), taskLedger: null,
    coverage: { ...coverage(complete), compactionsComplete: complete || fixtureCompactions.length <= 1 } })
  // Fixture rows hold a summary's text; the lists and the live state name its size, and a read of its own returns it.
  const listed = ({ archiveContent, recentContent, ...row }) => ({ ...row,
    summaryBytes: archiveContent === null ? null : archiveContent.length + recentContent.length })
  const emit = async (type, value) => {
    if (type === 'conversation-state') value = { ...value, compactions: value.compactions.map(listed) }
    if (type === 'conversation-state') assert.equal(isConversationState(value, conversationId), true)
    assert.ok(await page.evaluate(([type, value]) => window.__liveFixture.emit(type, value), [type, value]) > 0)
  }
  const idle = async () => {
    await page.waitForFunction(() => window.__liveFixture.pending() === 0)
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))))
    await page.waitForFunction(() => window.__liveFixture.pending() === 0)
  }
  let reads = 0, hold = false, held = null, fail = false
  // The skills the chat box's picker offers (GET /api/skills?attachable=true), and what each turn request carried.
  const skillId = n => `5${n}${n}${n}${n}${n}${n}${n}-aaaa-4aaa-8aaa-aaaaaaaaaaaa`
  const attachable = [
    { id: skillId(1), title: 'Deploy the web app', summary: 'Builds and rolls out the web image.', status: 'active', origin: 'user' },
    { id: skillId(2), title: 'Rotate build logs', summary: 'Keeps the build disk from filling.', status: 'active', origin: 'user' },
    { id: skillId(3), title: 'Check a zebra archive', summary: 'Lists members before extraction.', status: 'shadow', origin: 'learned' },
    { id: skillId(4), title: 'Review a migration', summary: 'Reads the down SQL first.', status: 'active', origin: 'learned' },
  ].map(skill => ({ ...skill, revision: 1, retirementReason: null, originAgentId: null, originAgentName: null,
    deliveredBytes: skill.title === 'Deploy the web app' ? 300 : 8400 }))
  const skillQueries = [], turnBodies = []
  let pendingSkillSearch = null
  const eventually = async predicate => { for (let i = 0; i < 150; i++) { if (predicate()) return; await new Promise(resolve => setTimeout(resolve, 20)) } assert.fail('Fixture condition did not settle') }
  await page.route('**/*', async route => {
    const url = new URL(route.request().url()), pathname = url.pathname
    if (url.origin !== origin) { errors.push('Unexpected external request'); return route.abort() }
    if (!pathname.startsWith('/api/')) return route.continue()
    if (pathname === '/api/agents') return route.fulfill({ json: [agent] })
    if (pathname === '/api/projects') return route.fulfill({ json: [] })
    if (pathname === '/api/conversations') return route.fulfill({ json: conversationList(url, [conversation(conversationId), conversation(otherId)]) })
    if (pathname === `/api/conversations/${conversationId}/provider-selection` && route.request().method() === 'PUT') {
      const body = route.request().postDataJSON()
      assert.ok(['provider-a', 'provider-b'].includes(body.providerId))
      providerSelectionMutations.push(body)
      selectedProviderId = body.providerId; selectedModel = body.model; selectedReasoningEffort = body.reasoningEffort
      return route.fulfill({ json: conversation(conversationId) })
    }
    // Whole histories: every window reaches the first run.
    if (pathname.endsWith('/history-window')) return route.fulfill({ json: { fromRunId: null } })
    if (pathname === `/api/conversations/${conversationId}/messages`) {
      reads++
      if (hold) { hold = false; held = route; return }
      if (fail) return route.fulfill({ status: 503, json: { error: 'Fixture history read failed' } })
      return route.fulfill({ json: messages })
    }
    if (pathname === `/api/conversations/${conversationId}/compactions`) {
      if (url.searchParams.get('succeededOnly') === 'true') {
        throw new Error('Nothing precedes a first list of fewer than 50 rows')
      }
      const rows = fixtureCompactions
      compactionResponses.push({ query: url.search, ids: rows.map(row => row.id), archives: rows.map(row => row.archiveContent) })
      return route.fulfill({ json: rows.map(listed) })
    }
    if (pathname.startsWith(`/api/conversations/${conversationId}/compactions/`)) {
      const { id, archiveContent, recentContent } = fixtureCompactions.find(row => row.id === pathname.split('/').at(-1))
      return route.fulfill({ json: { id, archiveContent, recentContent, toolResults: [] } })
    }
    if (pathname === `/api/conversations/${conversationId}/tool-executions`) return route.fulfill({ json: fixtureTools })
    if (pathname === `/api/conversations/${conversationId}/exec-jobs`) {
      if (failJobs) return route.fulfill({ status: 503, json: { error: 'Fixture sibling failure' } })
      execJobResponses.push(fixtureExecJobs.map(job => ({ id: job.id, status: job.status, settlement: job.scheduling?.settlement })))
      return route.fulfill({ json: fixtureExecJobs })
    }
    if (pathname === `/api/conversations/${conversationId}/exec-jobs/held-exec-job`) return route.fulfill({ json: {
      ...fixtureExecJobs.find(job => job.id === 'held-exec-job'), stdoutTail: '', stderrTail: '',
      stdoutTruncated: false, stderrTruncated: false, stdoutTailAvailable: true, stderrTailAvailable: true,
    } })
    if (pathname === '/api/skills') {
      skillQueries.push(url.search)
      if (url.searchParams.get('query') === 'pending') { pendingSkillSearch = route; return }
      const text = (url.searchParams.get('query') ?? '').toLowerCase(), from = url.searchParams.get('origin')
      const skills = attachable.filter(skill => (!from || skill.origin === from)
        && (`${skill.title} ${skill.summary}`.toLowerCase().includes(text)))
      if (from === 'learned') return route.fulfill({ json: url.searchParams.has('after')
        ? { skills: skills.slice(1), hasMore: false, nextCursor: null }
        : { skills: skills.slice(0, 1), hasMore: true, nextCursor: skills[0].id } })
      return route.fulfill({ json: { skills, hasMore: false, nextCursor: null } })
    }
    if (pathname === `/api/conversations/${conversationId}/turns`) {
      turnBodies.push(route.request().postDataJSON())
      const content = route.request().postDataJSON().content
      const skills = (route.request().postDataJSON().skillIds ?? []).map(id => {
        const skill = attachable.find(item => item.id === id)
        return { id, title: skill.title, origin: skill.origin }
      })
      const run = { id: 'accepted-local-run', ownerUserId: owner, conversationId, status: 'queued', createdAt: '2026-10-06T00:03:00Z',
        startedAt: null, completedAt: null, error: null, promptTokens: null, completionTokens: null,
        totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null,
        providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model', providerReasoningEffort: null }
      const message = { id: 'accepted-local-message', conversationId, runId: run.id, runSequence: 0,
        role: 'user', content, createdAt: run.createdAt, ...(skills.length ? { skills } : {}) }
      messages = [...messages, message]; fixtureRuns = [run]
      return route.fulfill({ status: 201, json: { message, run } })
    }
    if (pathname === `/api/conversations/${conversationId}/runs`) return route.fulfill({ json: fixtureRuns })
    if (pathname.startsWith('/api/runs/')) return route.fulfill({ json: fixtureRuns[0] })
    if (pathname === `/api/conversations/${conversationId}/execution-scopes`) return route.fulfill({ json: { selectionRequired: false, scopes: [] } })
    if (pathname === `/api/conversations/${conversationId}/context-estimate`) return route.fulfill({ json: {
      contextMaximum: 8192, currentPromptTokens: 100, promptTokens: 100, candidateMessageTokens: 0, availableTokens: 8092 } })
    const fixtureProviders = [provider, { ...provider, id: 'provider-b', name: 'Second provider', displayOrder: 1, isDefaultChat: false }]
    if (pathname === '/api/providers') return route.fulfill({ json: fixtureProviders.map((item) => ({ ...item, scope: 'instance' })) })
    if (pathname === '/api/admin/providers') return route.fulfill({ json: { providers: fixtureProviders, unavailableDefaultRoles: [] } })
    if (pathname === '/api/provider-plugins') return route.fulfill({ json: [{ type: 'tensorfold', displayName: 'TensorFold', capabilities: 1,
      capabilityNames: ['health'], supportedPurposes: ['chat'], configurationFields: [
        { key: 'baseUrl', label: 'Base URL', kind: 'httpUrl', required: true, helpText: null,
          minimum: null, maximum: null, maximumLength: 2000, projectionName: 'baseUrl' },
      ] }] })
    if (pathname === '/api/runtime-settings') return route.fulfill({ json: settings })
    if (pathname === '/api/me') return route.fulfill({ json: { id: owner, displayName: 'Fixture user' } })
    if (pathname.endsWith('/execution-scopes')) return route.fulfill({ json: { selectionRequired: false, scopes: [] } })
    if (pathname.endsWith('/context-estimate')) return route.fulfill({ status: 503, json: { error: 'No selected provider' } })
    const catalogProvider = /^\/api\/providers\/(provider-a|provider-b)\/models$/.exec(pathname)?.[1]
    if (catalogProvider) {
      const requestedModel = url.searchParams.get('model')
      modelCatalogQueries.push(requestedModel)
      providerCatalogQueries.push({ providerId: catalogProvider, model: requestedModel })
      return route.fulfill({ json: { providerId: catalogProvider, providerType: 'tensorfold', availability: 'available', error: null,
        models: ['fixture-model', 'secondary/model'].map(id => {
          const knownEfforts = id === 'secondary/model' && (catalogProvider === 'provider-a' || requestedModel === id)
          return { id, name: null, displayName: null, description: null,
            contextMaximum: 8192, supportedReasoningEfforts: knownEfforts ? ['low', 'high'] : null,
            defaultReasoningEffort: knownEfforts ? (catalogProvider === 'provider-b' ? 'high' : 'low') : null,
            inputModalities: ['text'], isDefault: id === 'fixture-model' }
        }) } })
    }
    return route.fulfill({ json: [] })
  })
  await installSessionRoutes(page)
  await page.goto(origin)
  await page.getByText('Durable message 0', { exact: true }).waitFor()
  await idle()
  // The stream's first baseline comes after the first read ended: an older row changed between the two, which no event says.
  const readsBeforeBaseline = reads
  messages = messages.map(row => row.id === 'message-0' ? { ...row, content: 'Changed before the first baseline' } : row)
  await emit('conversation-state', snapshot(false))
  await page.getByText('Changed before the first baseline', { exact: true }).waitFor()
  await idle()
  assert.equal(reads, readsBeforeBaseline + 1)
  checks.push('A partial first baseline after the first read ended reads the history once more')
  assert.ok((await page.evaluate(() => window.__liveFixture.urls())).some(url =>
    url.includes('liveWindow=true') && url.includes('targetedHistory=true')))
  await idle()
  assert.equal(modelCatalogQueries.at(-1), 'fixture-model')
  assert.equal(await page.locator('#conversation-thinking').isDisabled(), true)
  // In a pane of this width Provider, Model and Thinking are behind the button named after the model.
  await page.getByRole('button', { name: /^Conversation settings/ }).click()
  await page.locator('#conversation-model').selectOption('secondary/model')
  await page.waitForFunction(() => !document.querySelector('#conversation-thinking').disabled)
  await eventually(() => modelCatalogQueries.at(-1) === 'secondary/model')
  await idle()
  assert.equal(modelCatalogQueries.at(-1), 'secondary/model')
  assert.equal(selectedReasoningEffort, null)
  assert.equal(await page.locator('#conversation-thinking').inputValue(), '')
  await page.locator('#conversation-thinking').selectOption('high')
  await eventually(() => selectedReasoningEffort === 'high')
  await idle()
  await page.locator('#conversation-thinking').selectOption('low')
  await eventually(() => selectedReasoningEffort === 'low')
  await idle()
  await page.locator('#conversation-provider').selectOption('provider-b')
  await eventually(() => selectedProviderId === 'provider-b')
  await idle()
  assert.deepEqual(providerCatalogQueries.find(query => query.providerId === 'provider-b'), {
    providerId: 'provider-b', model: 'secondary/model',
  })
  assert.deepEqual(providerSelectionMutations.find(mutation => mutation.providerId === 'provider-b'), {
    providerId: 'provider-b', model: 'secondary/model', reasoningEffort: 'low',
  })
  assert.equal(await page.locator('#conversation-thinking').inputValue(), 'low')
  await page.locator('#conversation-provider').selectOption('provider-a')
  await eventually(() => selectedProviderId === 'provider-a')
  await idle()
  assert.equal(selectedReasoningEffort, 'low')
  checks.push('Provider switch probes the retained model and preserves its valid explicit thinking preference')
  await page.locator('#conversation-model').selectOption('fixture-model')
  await page.waitForFunction(() => document.querySelector('#conversation-model').value === 'fixture-model'
    && !document.querySelector('#conversation-model').disabled && document.querySelector('#conversation-thinking').disabled)
  await eventually(() => modelCatalogQueries.at(-1) === 'fixture-model')
  await idle()
  assert.equal(modelCatalogQueries.at(-1), 'fixture-model')
  await page.getByRole('dialog', { name: 'Conversation settings' }).getByRole('button', { name: 'Done' }).click()
  checks.push('Chat model switches refresh model-specific thinking capabilities and save the selected level')
  await idle()
  const initialReads = reads
  messages = messages.filter(row => row.id !== 'message-1').map(row => row.id === 'message-0' ? { ...row, content: 'Edited historical message' } : row)
  messages.push({ ...messages.at(-1), id: 'message-new', content: 'New live message', createdAt: '2026-10-06T00:01:00Z' })
  await emit('conversation-state', snapshot(false))
  await emit('conversation-history-invalidated', { conversationId })
  await page.getByText('Edited historical message', { exact: true }).waitFor()
  await page.getByText('New live message', { exact: true }).waitFor()
  assert.equal(await page.getByText('Durable message 1', { exact: true }).count(), 0)
  await idle()
  assert.equal(reads, initialReads + 1)
  checks.push('Partial window reconciles old edits, deletions and simultaneous new rows through REST')
  hold = true
  await emit('conversation-history-invalidated', { conversationId })
  await eventually(() => held !== null)
  const heldReads = reads
  for (let i = 0; i < 20; i++) await emit('conversation-history-invalidated', { conversationId })
  assert.equal(reads, heldReads)
  await held.fulfill({ json: messages }); held = null
  await eventually(() => reads === heldReads + 1)
  await idle()
  checks.push('Invalidation burst retains one in-flight history read and one coalesced follow-up')
  await emit('conversation-state', snapshot(true))
  messages = messages.filter(row => row.id !== 'message-3')
  await idle()
  const beforeComplete = reads
  await emit('conversation-state', snapshot(true))
  await page.getByText('Durable message 3', { exact: true }).waitFor({ state: 'detached' })
  await idle()
  assert.equal(reads, beforeComplete + 1)
  checks.push('Complete-window omission reconciles authoritative deletion without revoking newer local receipts')
  await emit('conversation-state', snapshot(false))
  const beforeReconnect = reads
  await page.evaluate(() => window.__liveFixture.reconnect())
  await eventually(() => reads === beforeReconnect + 1)
  checks.push('Reconnect refreshes partial history even when the visible window has not changed')
  fail = true
  await emit('conversation-history-invalidated', { conversationId })
  await page.getByRole('alert').filter({ hasText: 'Fixture history read failed' }).waitFor()
  await page.getByText('Edited historical message', { exact: true }).waitFor()
  fail = false
  await emit('conversation-history-invalidated', { conversationId })
  await page.getByRole('alert').filter({ hasText: 'Fixture history read failed' }).waitFor({ state: 'detached' })
  checks.push('History failure is visible, retains loaded history and a later invalidation retries')
  // A healthy stream continues applying during a slow canonical reconciliation.
  const beforeLegacyPartialRead = reads
  hold = true
  await emit('conversation-history-invalidated', { conversationId })
  await eventually(() => held !== null)
  messages.push({ ...messages.at(-1), id: 'while-held', content: 'Live row while history read waits', createdAt: '2026-10-06T00:02:00Z' })
  await emit('conversation-state', snapshot(false))
  await page.getByText('Live row while history read waits', { exact: true }).waitFor()
  await held.fulfill({ json: messages }); held = null
  await idle()
  assert.equal(reads, beforeLegacyPartialRead + 2, 'a server without the capability retains conservative partial repair')
  checks.push('Slow history reconciliation keeps healthy live durable updates visible')
  // A negotiated partial frame is mergeable while a read is out. Only an
  // explicit invalidation schedules another read after the captured response.
  const targeted = () => ({ ...snapshot(false), targetedHistoryInvalidation: true })
  const beforeTargetedRead = reads
  hold = true
  await emit('conversation-history-invalidated', { conversationId })
  await eventually(() => held !== null)
  const historyBeforeTargetedFrames = [...messages]
  for (let i = 0; i < 8; i++) {
    messages = [...messages, { ...messages.at(-1), id: 'covered-targeted-' + i, content: 'Covered update ' + i,
      createdAt: new Date(Date.parse('2026-10-06T00:02:00Z') + i + 1).toISOString() }]
    await emit('conversation-state', targeted())
  }
  await page.getByText('Covered update 7', { exact: true }).waitFor()
  await held.fulfill({ json: historyBeforeTargetedFrames }); held = null
  await idle()
  assert.equal(reads, beforeTargetedRead + 1)
  assert.equal(await page.getByText('Covered update 7', { exact: true }).count(), 1)
  const beforeTargetedInvalidation = reads
  hold = true
  await emit('conversation-history-invalidated', { conversationId })
  await eventually(() => held !== null)
  const historyBeforeEdit = [...messages]
  messages = messages.map(row => row.id === 'message-0' ? { ...row, content: 'Uncovered historical edit' } : row)
  await emit('conversation-state', targeted())
  await emit('conversation-history-invalidated', { conversationId })
  await held.fulfill({ json: historyBeforeEdit }); held = null
  await page.getByText('Uncovered historical edit', { exact: true }).waitFor()
  await idle()
  assert.equal(reads, beforeTargetedInvalidation + 2)
  checks.push('Targeted partial updates produce no extra history fetch, and an uncovered edit still reconciles')
  // A failed exec-job list aborts the held history read beside it; a later invalidation can restart.
  const abortedBefore = abortedHistoryReads.length
  hold = true; failJobs = true
  await emit('conversation-history-invalidated', { conversationId })
  await eventually(() => held !== null)
  await page.getByRole('alert').filter({ hasText: 'Fixture sibling failure' }).waitFor()
  await eventually(() => abortedHistoryReads.length > abortedBefore)
  failJobs = false
  await emit('conversation-history-invalidated', { conversationId })
  await page.getByRole('alert').filter({ hasText: 'Fixture sibling failure' }).waitFor({ state: 'detached' })
  await held.fulfill({ json: messages }).catch(() => {}); held = null
  await idle()
  checks.push('Failed batch aborts and settles a held sibling before retry')
  // The first frame after reconnect may be partial even if the old one was complete.
  await emit('conversation-state', snapshot(true)); await idle()
  messages[0] = { ...messages[0], content: 'Offline historical edit' }
  const beforeCompleteReconnect = reads
  await page.evaluate(() => window.__liveFixture.reconnect())
  await eventually(() => reads > beforeCompleteReconnect)
  await emit('conversation-state', snapshot(false))
  await page.getByText('Offline historical edit', { exact: true }).waitFor()
  await idle()
  checks.push('Complete-to-partial reconnect reconciles an invisible offline edit')
  // Every connection begins with a snapshot, which arrives while the reconnect's own history read is out. One that
  // covers the whole history asks for no second read, unless the read holds rows that snapshot no longer has.
  await emit('conversation-state', snapshot(true)); await idle()
  hold = true
  const beforeCompleteFrame = reads
  await page.evaluate(() => window.__liveFixture.reconnect())
  await eventually(() => held !== null)
  await emit('conversation-state', snapshot(true))
  await held.fulfill({ json: messages }); held = null
  await idle()
  assert.equal(reads, beforeCompleteFrame + 1, 'A complete snapshot during the reconnect read needs no second read')
  hold = true
  const beforeStaleRead = reads
  await page.evaluate(() => window.__liveFixture.reconnect())
  await eventually(() => held !== null)
  const readBeforeDeletion = [...messages]
  messages = messages.filter(row => row.id !== 'message-2')
  await emit('conversation-state', snapshot(true))
  await held.fulfill({ json: readBeforeDeletion }); held = null
  await page.getByText('Durable message 2', { exact: true }).waitFor({ state: 'detached' })
  await idle()
  assert.equal(reads, beforeStaleRead + 2, 'A read older than the snapshot is repaired once')
  checks.push('A reconnect reads history once when its first snapshot is complete, and still repairs a stale read')
  // Acknowledgement can arrive before an older complete durable frame.
  const preAcknowledgement = structuredClone(snapshot(true))
  // Skills attached from the chat box: the button at the box's top right opens a picker focused on its search box.
  const skillButton = page.getByRole('button', { name: 'Attach a skill', exact: true })
  const skillSearch = page.getByRole('combobox', { name: 'Search skills to attach' })
  const options = page.locator('.skill-picker [role="option"]')
  const pills = page.locator('.staged-skills li')
  await skillButton.click()
  await skillSearch.waitFor()
  assert.equal(await page.evaluate(() => document.activeElement?.getAttribute('role')), 'combobox')
  await eventually(() => skillQueries.at(-1) === '?attachable=true')
  await options.nth(3).waitFor()
  assert.deepEqual(await page.locator('.skill-picker-title strong').allInnerTexts(), attachable.map(skill => skill.title))
  // The Learning (shadow) skill is marked; each says whose it is.
  assert.deepEqual(await options.nth(2).locator('.tone-badge').allInnerTexts(), ['Learning', 'Learned'])
  assert.deepEqual(await options.nth(0).locator('.tone-badge').allInnerTexts(), ['Mine'])
  const picker = page.getByRole('dialog', { name: 'Attach a skill' })
  await picker.getByRole('button', { name: 'Learned', exact: true }).click()
  await picker.getByRole('button', { name: 'Next page' }).click()
  await picker.getByText(attachable[3].title, { exact: true }).waitFor()
  assert.equal(skillQueries.at(-1), `?attachable=true&origin=learned&after=${skillId(3)}`)
  assert.deepEqual(await picker.locator('.skill-picker-title strong').allInnerTexts(), [attachable[3].title])
  await picker.getByRole('button', { name: 'Previous page' }).click()
  await picker.getByRole('button', { name: 'Next page' }).waitFor()
  assert.equal(skillQueries.at(-1), '?attachable=true&origin=learned')
  await page.getByRole('button', { name: 'Mine', exact: true }).click()
  await eventually(() => skillQueries.at(-1) === '?attachable=true&origin=user')
  await page.waitForFunction(() => document.querySelectorAll('.skill-picker [role="option"]').length === 2)
  await page.getByRole('button', { name: 'All', exact: true }).click()
  await options.nth(3).waitFor()
  await skillSearch.fill('pending')
  await eventually(() => pendingSkillSearch !== null)
  await skillSearch.press('Enter')
  assert.equal(await pills.count(), 0, 'Enter cannot attach a skill from the previous filter')
  await pendingSkillSearch.fulfill({ json: { skills: [], hasMore: false, nextCursor: null } })
  await skillSearch.fill('zebra')
  await eventually(() => skillQueries.at(-1) === '?attachable=true&query=zebra')
  await page.waitForFunction(() => document.querySelectorAll('.skill-picker [role="option"]').length === 1)
  // Keyboard: the arrows move from the search box, Enter attaches, Escape closes and gives the focus back to the box.
  await skillSearch.press('Enter')
  await pills.first().waitFor()
  assert.match(await pills.first().innerText(), /^Skill: Check a zebra archive/)
  await skillSearch.fill('')
  await page.waitForFunction(() => document.querySelectorAll('.skill-picker [role="option"]').length === 4)
  await skillSearch.press('ArrowDown')
  await skillSearch.press('Enter')
  await pills.nth(1).waitFor()
  await skillSearch.press('Escape')
  await skillSearch.waitFor({ state: 'detached' })
  await page.waitForFunction(() => document.activeElement?.id === 'message')
  // At three the rest are listed but disabled, with why, and the picker closes on the third.
  await skillButton.click()
  await skillSearch.waitFor()
  await options.nth(3).waitFor()
  assert.equal(await options.nth(2).getAttribute('aria-disabled'), 'true')
  assert.equal(await options.nth(2).locator('.skill-picker-unavailable').innerText(), 'Already attached')
  await options.nth(3).click()
  await skillSearch.waitFor({ state: 'detached' })
  assert.equal(await pills.count(), 3)
  // Three large skills may not fit beside the conversation: the box says what the agent gets then.
  const sizeNote = 'Together these skills are 25 KiB. If that does not fit the model’s context, the agent gets a short card for the largest and reads the text itself.'
  const composerNote = page.locator('.message-form > .skill-size-note')
  await composerNote.getByText(sizeNote, { exact: true }).waitFor()
  await skillButton.click()
  await page.getByText('A message can carry at most 3 skills. Remove one above the message box to attach another.', { exact: true }).waitFor()
  assert.equal(await options.nth(0).getAttribute('aria-disabled'), 'true')
  assert.match(await options.nth(0).locator('.skill-picker-unavailable').innerText(), /at most 3 skills/)
  await page.locator('.skill-picker').getByText(sizeNote, { exact: true }).waitFor()
  await skillSearch.press('Escape')
  await page.getByRole('button', { name: 'Remove skill Review a migration', exact: true }).click()
  assert.equal(await pills.count(), 2)
  assert.equal(await composerNote.count(), 0)
  assert.equal(await skillButton.locator('.composer-skill-label').innerText(), 'Skills')
  assert.equal(await skillButton.locator('.count-badge').innerText(), '2')
  await page.locator('#message').fill('Accepted local acknowledgement')
  await page.getByRole('button', { name: 'Send', exact: true }).click()
  await page.getByText('Accepted local acknowledgement', { exact: true }).waitFor()
  // The skills went with the message, which shows them; the pills are gone.
  assert.deepEqual(turnBodies.at(-1).skillIds, [skillId(3), skillId(2)])
  assert.equal(await pills.count(), 0)
  assert.deepEqual(await page.locator('.message-skills li').allInnerTexts(), ['Skill: Check a zebra archive', 'Skill: Rotate build logs'])
  checks.push('The chat box attaches up to three skills by search, filter and keyboard, sends them with the message and shows them on it')
  hold = true
  await emit('conversation-state', preAcknowledgement)
  await eventually(() => held !== null)
  await page.getByText('Accepted local acknowledgement', { exact: true }).waitFor()
  await held.fulfill({ json: messages }); held = null
  await idle()
  await page.getByText('Accepted local acknowledgement', { exact: true }).waitFor()
  fixtureRuns = [{ ...fixtureRuns[0], status: 'succeeded', completedAt: '2026-10-06T00:03:01Z' }]
  await emit('conversation-state', snapshot(true)); await idle()
  checks.push('Older complete durable frame cannot revoke a later accepted turn; canonical repair preserves it')
  // Establish a fresh lifecycle with three successful summary boundaries and
  // no immediate SSE: same-conversation Reload must retain the canonical rows.
  fixtureRuns = []; fixtureSessions = []
  fixtureCompactions = [0, 2, 5].map((index, ordinal) => ({ id: 'summary-' + ordinal, conversationId,
    parentCompactionId: ordinal === 0 ? null : 'summary-' + (ordinal - 1), triggerRunId: null,
    status: 'succeeded', cutoffKind: 'ordinary_turn', cutoffSourceId: messages[index].id,
    sourceUnitCount: 1, sourceUsage: 100, outputUsage: 20, contextUsageBefore: 150, contextUsageAfter: 70,
    contextUsageMaximum: 200, contextUsageUnit: 'tokens', archiveContent: 'Historical summary ' + ordinal,
    recentContent: 'Recent summary ' + ordinal, error: null, createdAt: new Date(Date.parse(stamp) + index * 1000 + 500).toISOString(),
    completedAt: new Date(Date.parse(stamp) + index * 1000 + 600).toISOString(),
    providerName: 'Fixture provider', providerModel: 'fixture-model', active: ordinal === 2 }))
  await emit('conversation-interactive-sessions', {})
  await page.getByRole('button', { name: 'Reload conversation', exact: true }).click()
  await page.locator('[data-transcript-key="message:accepted-local-message"]').waitFor()
  for (const ordinal of [0, 1, 2]) await page.locator(`[data-transcript-key="compaction:summary-${ordinal}"]`).waitFor()
  checks.push('Same-conversation Reload loads canonical history, every summary included, while the new SSE baseline is delayed')
  await emit('conversation-state', snapshot(false))
  await emit('conversation-history-invalidated', { conversationId })
  await idle()
  await page.locator('[data-transcript-key="compaction:summary-0"]').waitFor()
  await page.locator('[data-transcript-key="compaction:summary-1"]').waitFor()
  checks.push('Background reconciliation keeps earlier summaries that the live state leaves out')
  const retainedSummary = fixtureCompactions[0]
  fixtureCompactions = []
  await emit('conversation-state', snapshot(true)); await idle()
  // A runtime terminal heartbeat supersedes the running state in any buffered frame.
  fixtureRuns = [{ id: 'heartbeat-run', ownerUserId: owner, conversationId, status: 'running', createdAt: stamp,
    startedAt: stamp, completedAt: null, error: null, promptTokens: null, completionTokens: null,
    totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null,
    providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model', providerReasoningEffort: null }]
  const running = { sessionId: 'heartbeat-session', agentId, runId: 'heartbeat-run', command: 'bash', status: 'running',
    exitCode: null, outputBytes: 5, rows: 24, columns: 80, startedAt: stamp, completedAt: null, error: null }
  fixtureSessions = [running]
  hold = true
  await emit('conversation-history-invalidated', { conversationId })
  await eventually(() => held !== null)
  await emit('conversation-state', snapshot(false))
  fixtureSessions = [{ ...running, status: 'succeeded', exitCode: 0, completedAt: '2026-10-06T00:02:00Z' }]
  await emit('conversation-interactive-sessions', { conversationId, agentId, interactiveSessions: fixtureSessions })
  await page.getByRole('button', { name: /Runtime .*open inspector/ }).click()
  await page.getByRole('heading', { name: 'Interactive terminals · 0 active' }).waitFor()
  await held.fulfill({ json: messages }); held = null
  await idle()
  await page.getByRole('heading', { name: 'Interactive terminals · 0 active' }).waitFor()
  await emit('conversation-interactive-sessions', { conversationId, agentId, interactiveSessions: [{ ...running, runId: 'foreign-run' }] })
  await page.getByRole('alert').filter({ hasText: 'invalid response; reconnecting' }).waitFor()
  checks.push('Terminal heartbeat survives pending history; foreign-run heartbeat visibly reconnects')
  // Let the bounded invalid-response reconnect restore its conversation stream.
  await page.waitForFunction(() => window.__liveFixture.urls().some(url => url.includes('liveWindow=true')))
  await idle()
  // An invariant failure owns the lifecycle: a queued repair must not later
  // clear its diagnosis or start another automatic read after physical abort.
  hold = true
  await emit('conversation-history-invalidated', { conversationId })
  await eventually(() => held !== null)
  const beforeFatal = reads
  await emit('conversation-history-invalidated', { conversationId })
  fixtureCompactions = [{ ...retainedSummary, status: 'failed', archiveContent: null, recentContent: null,
    outputUsage: null, contextUsageAfter: null, error: 'Contradictory fixture receipt', active: false }]
  await emit('conversation-state', snapshot(false))
  await page.getByRole('alert').filter({ hasText: 'conflicting terminal outcomes' }).waitFor()
  await held.fulfill({ json: messages }).catch(() => {}); held = null
  await idle()
  assert.equal(reads, beforeFatal)
  await page.getByRole('alert').filter({ hasText: 'conflicting terminal outcomes' }).waitFor()
  assert.equal((await page.evaluate(() => window.__liveFixture.urls())).filter(url => url.includes('liveWindow=true')).length, 0)
  checks.push('Conflicting terminal receipt aborts and joins repair, suppresses queued retries and retains fatal diagnosis')
  fixtureCompactions = []
  await page.getByRole('button', { name: 'Reload conversation', exact: true }).click()
  await page.locator('[data-transcript-key="message:accepted-local-message"]').waitFor()
  await idle()
  hold = true
  await emit('conversation-history-invalidated', { conversationId })
  await eventually(() => held !== null)
  await page.getByRole('button', { name: /^Other fixture/ }).click()
  await held.fulfill({ json: [{ ...messages[0], content: 'Stale navigation result' }] }).catch(() => {})
  held = null
  assert.equal(await page.getByText('Stale navigation result', { exact: true }).count(), 0)
  checks.push('Conversation switch aborts pending history and rejects a late response')

  // A lifecycle can have authoritative terminal receipts from bounded live state
  // even when its full history has never succeeded. Further reads are repairs,
  // rather than a reason to drop those receipts or buffer healthy live updates.
  const fallbackSummary = { ...retainedSummary, id: 'fallback-summary', parentCompactionId: null,
    cutoffSourceId: messages.at(-1).id, archiveContent: 'Fallback known summary', recentContent: 'Fallback recent summary',
    createdAt: '2026-10-06T00:03:00.500Z', completedAt: '2026-10-06T00:03:00.600Z', active: true }
  const fallbackRun = { ...fixtureRuns[0], id: 'fallback-run', status: 'succeeded', completedAt: '2026-10-06T00:04:00Z' }
  fixtureCompactions = [fallbackSummary]; fixtureRuns = [fallbackRun]; fixtureSessions = []; fail = true
  // A page that has not shown this conversation yet: one it has keeps its rows (knownConversations.ts).
  await page.reload()
  await page.getByRole('button', { name: /^Live fixture/ }).click()
  await page.getByRole('alert').filter({ hasText: 'Fixture history read failed' }).waitFor()
  await idle()
  await emit('conversation-state', snapshot(false))
  const fallbackRow = page.locator('[data-transcript-key="compaction:fallback-summary"]')
  await fallbackRow.waitFor()
  await idle()
  hold = true
  await emit('conversation-history-invalidated', { conversationId })
  await eventually(() => held !== null)
  messages.push({ ...messages.at(-1), id: 'fallback-while-held', runId: null, runSequence: null,
    content: 'Healthy live row after failed bootstrap while repair waits', createdAt: '2026-10-06T00:04:01Z' })
  const oldPending = { ...fallbackSummary, status: 'pending', archiveContent: null, recentContent: null,
    outputUsage: null, contextUsageAfter: null, error: null, completedAt: null, active: false }
  await emit('conversation-state', { ...snapshot(false), compactions: [oldPending],
    runs: [{ ...fallbackRun, status: 'running', completedAt: null }] })
  await page.getByText('Healthy live row after failed bootstrap while repair waits', { exact: true }).waitFor()
  await held.fulfill({ status: 503, json: { error: 'Controlled repeated bootstrap history failure' } }); held = null
  await idle()
  // The live frame queued one follow-up; its current failure supersedes the
  // held read's transient diagnosis while preserving the bounded receipt.
  await page.getByRole('alert').filter({ hasText: 'Fixture history read failed' }).waitFor()
  assert.match(await fallbackRow.textContent(), /Context summarized/)
  assert.equal(await page.getByRole('button', { name: 'Stop', exact: true }).count(), 0)
  checks.push('Failed-bootstrap repair keeps live updates visible and preserves known terminal receipts after another failure')

  hold = true
  await emit('conversation-history-invalidated', { conversationId })
  await eventually(() => held !== null)
  const contradictorySummary = { ...fallbackSummary, status: 'failed', archiveContent: null, recentContent: null,
    outputUsage: null, contextUsageAfter: null, error: 'Contradictory fallback receipt', active: false }
  const fallbackFatalReads = reads
  await emit('conversation-history-invalidated', { conversationId })
  await emit('conversation-state', { ...snapshot(false), compactions: [contradictorySummary] })
  await page.getByRole('alert').filter({ hasText: 'conflicting terminal outcomes' }).waitFor()
  await held.fulfill({ status: 503, json: { error: 'Discarded failure after fatal receipt' } }).catch(() => {}); held = null
  await idle()
  assert.equal(reads, fallbackFatalReads)
  assert.match(await fallbackRow.textContent(), /Context summarized/)
  assert.equal((await page.evaluate(() => window.__liveFixture.urls())).filter(url => url.includes('liveWindow=true')).length, 0)
  await page.getByRole('alert').filter({ hasText: 'conflicting terminal outcomes' }).waitFor()
  checks.push('Conflicting live receipt after failed bootstrap stops and joins repair without replacing known bounded state')

  // The first successful REST batch must validate the bounded live receipts
  // established after an earlier failure, before publishing any returned fields.
  fixtureCompactions = [fallbackSummary]
  await page.getByRole('button', { name: 'Reload conversation', exact: true }).click()
  await page.getByRole('alert').filter({ hasText: 'Fixture history read failed' }).waitFor()
  await idle()
  await emit('conversation-state', snapshot(false))
  await fallbackRow.waitFor()
  await idle()
  fixtureCompactions = [contradictorySummary]; fail = false
  await emit('conversation-history-invalidated', { conversationId })
  await page.getByRole('alert').filter({ hasText: 'conflicting terminal outcomes' }).waitFor()
  await idle()
  assert.match(await fallbackRow.textContent(), /Context summarized/)
  assert.equal((await page.evaluate(() => window.__liveFixture.urls())).filter(url => url.includes('liveWindow=true')).length, 0)
  checks.push('First successful history repair rejects conflicting terminal receipts already known from bounded live state')

  // Same terminal phase still carries mutable payload/privacy fields. A row
  // outside the live window must refresh through REST without losing its slot;
  // a later live observation must then defeat an older captured REST payload.
  const prunableSummary = { ...fallbackSummary, id: 'prunable-summary', active: false,
    cutoffSourceId: messages.at(-1).id, createdAt: '2026-10-06T00:04:01.500Z', completedAt: '2026-10-06T00:04:01.600Z',
    archiveContent: 'Original archive before privacy pruning', recentContent: 'Original recent summary before pruning' }
  messages.push({ ...messages.at(-1), id: 'newest-summary-input', content: 'Newest summary input', createdAt: '2026-10-06T00:04:02Z' })
  const newerSummary = { ...fallbackSummary, id: 'newer-summary', parentCompactionId: prunableSummary.id,
    cutoffSourceId: messages.at(-1).id, createdAt: '2026-10-06T00:04:02.500Z', completedAt: '2026-10-06T00:04:02.600Z' }
  fixtureRuns = []; fixtureSessions = []; fixtureCompactions = [prunableSummary, newerSummary]
  await page.getByRole('button', { name: 'Reload conversation', exact: true }).click()
  await page.locator('[data-transcript-key="compaction:newer-summary"]').waitFor()
  await idle()
  const prunableRow = page.locator('[data-transcript-key="compaction:prunable-summary"]')
  await prunableRow.locator('summary').click()
  await prunableRow.getByText('Original archive before privacy pruning', { exact: true }).waitFor()
  await emit('conversation-state', snapshot(false)) // This frame contains only newer-summary.
  await idle()
  const prunedSummary = { ...prunableSummary, archiveContent: '', recentContent: '' }
  fixtureCompactions = [prunedSummary, newerSummary]
  await emit('conversation-history-invalidated', { conversationId })
  await idle()
  assert.doesNotMatch(await prunableRow.textContent(), /Original (archive|recent)/)
  assert.match(await prunableRow.textContent(), /The text of this summary was removed/, 'the pruned summary keeps its divider')

  const staleSummary = { ...prunableSummary, archiveContent: 'Stale payload from captured REST', recentContent: 'Stale recent payload' }
  fixtureCompactions = [staleSummary, newerSummary]
  await page.evaluate(() => {
    window.__staleCompactionObserved = false
    window.__compactionWatcher = new MutationObserver(() => {
      const row = document.querySelector('[data-transcript-key="compaction:prunable-summary"]')
      if (!row?.textContent?.includes('The text of this summary was removed')) window.__staleCompactionObserved = true
    })
    window.__compactionWatcher.observe(document.body, { childList: true, characterData: true, subtree: true })
  })
  const beforeVersionResponses = compactionResponses.length
  hold = true
  await emit('conversation-history-invalidated', { conversationId })
  await eventually(() => held !== null && compactionResponses.slice(beforeVersionResponses)
    .some(response => response.archives.includes('Stale payload from captured REST')))
  await emit('conversation-state', { ...snapshot(false), compactions: [prunedSummary, newerSummary],
    coverage: { ...coverage(false), compactionsComplete: false } })
  fixtureCompactions = [prunedSummary, newerSummary]
  await held.fulfill({ json: messages }); held = null
  await idle()
  assert.equal(await page.evaluate(() => {
    window.__compactionWatcher.disconnect()
    return window.__staleCompactionObserved
  }), false, 'no commit may restore the payload predating the newer live observation')
  assert.doesNotMatch(await prunableRow.textContent(), /Stale (payload|recent)/)
  checks.push('Historical same-phase pruning refreshes through REST and newer live payload defeats a captured stale repair')

  // All non-compaction collections are identical across this complete frame.
  // Initial REST captured empty compaction feeds before a new receipt appeared;
  // the missing new ID alone must trigger one canonical follow-up.
  fixtureCompactions = []
  const beforeBootstrapReads = reads, beforeCompactionResponses = compactionResponses.length
  hold = true
  await page.reload()
  // The page asks for these before the application has loaded and opened the conversation's event stream.
  await page.waitForFunction(() => window.__liveFixture?.urls().some(url => url.includes('/conversations/')))
  await eventually(() => held !== null && compactionResponses.length > beforeCompactionResponses)
  assert.ok(compactionResponses.slice(beforeCompactionResponses).every(response => response.ids.length === 0))
  const newBootstrapSummary = { ...newerSummary, id: 'new-bootstrap-summary', parentCompactionId: null,
    archiveContent: 'New compaction after captured bootstrap REST', recentContent: 'New bootstrap recent summary',
    createdAt: '2026-10-06T00:04:03Z', completedAt: '2026-10-06T00:04:04Z' }
  fixtureCompactions = [newBootstrapSummary]
  await emit('conversation-state', snapshot(true))
  await held.fulfill({ json: messages }); held = null
  await page.locator('[data-transcript-key="compaction:new-bootstrap-summary"]').waitFor()
  await idle()
  assert.equal(reads, beforeBootstrapReads + 2, 'the new explicit-complete compaction ID requires one follow-up')
  await page.locator('[data-transcript-key="compaction:new-bootstrap-summary"] summary').click()
  await page.getByText('New compaction after captured bootstrap REST', { exact: true }).waitFor()
  checks.push('Buffered complete frame with only a new terminal compaction ID repairs an older empty initial REST view')

  // Runtime receipts share their monotonic merge at both read boundaries. A
  // captured running response cannot reclaim a terminal job's confirmed lease.
  const capacity = { finiteRunning: 1, finiteLimit: 2, serviceRunning: 0, serviceLimit: 2,
    serviceOutstanding: 0, queued: 0, queuedLimit: 64, ownerOutstanding: 1, ownerLimit: 16 }
  const runningJob = { id: 'held-exec-job', command: 'sleep 1', status: 'running', createdAt: stamp, startedAt: stamp,
    completedAt: null, exitCode: null, error: null, stdoutBytes: 0, stderrBytes: 0, stdoutPath: null, stderrPath: null,
    scheduling: { lane: 'finite', state: 'dispatched', started: true, serviceReady: null,
      readiness: 'application_check_required', waitingReason: null, leaseHeld: true, settlement: 'pending', capacity } }
  fixtureExecJobs = [runningJob]
  await emit('conversation-state', snapshot(true))
  await page.getByRole('button', { name: /Runtime .*open inspector/ }).click()
  await page.locator('.job-list .job-status').filter({ hasText: /^running$/ }).waitFor()
  const beforeJobResponses = execJobResponses.length
  hold = true
  await emit('conversation-history-invalidated', { conversationId })
  await eventually(() => held !== null && execJobResponses.slice(beforeJobResponses).some(rows => rows.some(job => job.status === 'running')))
  const terminalJob = { ...runningJob, status: 'succeeded', completedAt: '2026-10-06T00:04:05Z', exitCode: 0,
    scheduling: { ...runningJob.scheduling, state: 'terminal', readiness: 'terminal', leaseHeld: false, settlement: 'confirmed',
      capacity: { ...capacity, finiteRunning: 0, ownerOutstanding: 0 } } }
  fixtureExecJobs = [terminalJob]
  await emit('conversation-state', snapshot(true))
  await page.locator('.job-list .job-status').filter({ hasText: /^succeeded$/ }).waitFor()
  await page.locator('.job-detail').getByText('confirmed', { exact: true }).waitFor()
  await page.evaluate(() => {
    window.__runningJobRestored = false
    window.__jobWatcher = new MutationObserver(() => {
      if (document.querySelector('.job-list .job-status')?.textContent === 'running') window.__runningJobRestored = true
    })
    window.__jobWatcher.observe(document.body, { childList: true, characterData: true, subtree: true })
  })
  await held.fulfill({ json: messages }); held = null
  await idle()
  assert.equal(await page.evaluate(() => { window.__jobWatcher.disconnect(); return window.__runningJobRestored }), false)
  await page.locator('.job-list .job-status').filter({ hasText: /^succeeded$/ }).waitFor()
  await page.locator('.job-detail').getByText('confirmed', { exact: true }).waitFor()
  assert.equal(await page.getByRole('button', { name: 'Confirm stopped processes', exact: true }).count(), 0)
  assert.equal(await page.locator('.job-detail').getByRole('button', { name: 'Cancel', exact: true }).count(), 0)
  checks.push('Captured running REST cannot reverse a live terminal job or reclaim its confirmed process lease')
  // A held cancellation cannot finish a later action when the same conversation is opened again.
  const jobWrites = []
  const actionRoot = `/api/conversations/${conversationId}/exec-jobs/`
  const actionJob = { ...runningJob, id: 'cancel-fixture', command: 'fixture cancellable' }
  const leaseJob = { ...terminalJob, id: 'lease-fixture', command: 'fixture unconfirmed',
    scheduling: { ...terminalJob.scheduling, leaseHeld: true, settlement: 'unconfirmed', capacity } }
  fixtureExecJobs = [terminalJob, actionJob, leaseJob]
  await page.route(url => url.pathname.startsWith(actionRoot), async route => {
    if (route.request().method() === 'POST') { jobWrites.push(route); return }
    const id = new URL(route.request().url()).pathname.slice(actionRoot.length)
    const job = fixtureExecJobs.find(item => item.id === id)
    if (!job) return route.fallback()
    return route.fulfill({ json: { ...job, stdoutTail: '', stderrTail: '', stdoutTruncated: false, stderrTruncated: false } })
  })
  await emit('conversation-state', snapshot(true))
  const selectJob = job => page.locator('.job-list-row').filter({ hasText: job.command }).click()
  const cancelButton = page.locator('.job-detail').getByRole('button', { name: 'Cancel', exact: true })
  await selectJob(actionJob)
  await cancelButton.click()
  await eventually(() => jobWrites.length === 1)
  await page.getByRole('button', { name: /^Other fixture/ }).click()
  await page.locator('#messages-title').filter({ hasText: 'Other fixture' }).waitFor()
  await page.getByRole('button', { name: /^Live fixture/ }).click()
  await selectJob(actionJob)
  await cancelButton.click()
  await eventually(() => jobWrites.length === 2)
  await jobWrites[0].fulfill({ status: 503, json: { error: 'Old cancellation failure' } })
  await page.waitForFunction(() => window.__liveFixture.pending() === 1)
  await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))))
  assert.equal(await page.locator('.job-detail').getByRole('button', { name: 'Cancelling…' }).isDisabled(), true)
  assert.equal(await page.getByText('Old cancellation failure').count(), 0)
  await selectJob(leaseJob)
  await jobWrites[1].fulfill({ status: 503, json: { error: 'Current cancellation failure' } })
  await idle()
  assert.equal(await page.getByText('Current cancellation failure').count(), 0)
  await selectJob(actionJob)
  await page.getByRole('alert').filter({ hasText: 'Current cancellation failure' }).waitFor()
  await selectJob(leaseJob)
  await page.getByRole('button', { name: 'Confirm stopped processes' }).click()
  await eventually(() => jobWrites.length === 3)
  const checking = page.getByRole('status').filter({ hasText: 'Checking that the command' })
  await checking.waitFor()
  await jobWrites[2].fulfill({ json: { jobId: actionJob.id, settlementConfirmed: true } })
  await page.getByRole('alert').filter({ hasText: 'without confirming that the processes stopped' }).waitFor()
  assert.equal(await checking.count(), 0)
  assert.deepEqual(jobWrites.map(route => new URL(route.request().url()).pathname.slice(actionRoot.length)),
    ['cancel-fixture/cancel', 'cancel-fixture/cancel', 'lease-fixture/settle'])
  checks.push('Returning to a conversation fences late cancellations, keeps failures with their jobs and retires settlement progress')
  // A command the agent waits for moves to the background on the user's click; its own row then follows its job.
  const buildRun = { id: 'build-run', ownerUserId: owner, conversationId, status: 'running', createdAt: '2026-10-06T00:05:00Z',
    startedAt: '2026-10-06T00:05:00Z', completedAt: null, error: null, promptTokens: null, completionTokens: null,
    totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null,
    providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model', providerReasoningEffort: null }
  const buildCall = (id, sequence, command) => ({ id, ownerUserId: owner, agentId, conversationId, runId: buildRun.id, sequence, runSequence: sequence,
    providerCallId: 'call-' + sequence, providerTurnId: 'build-turn', providerToolName: 'exec', command, status: 'running', stdout: '', stderr: '',
    error: null, exitCode: null, requestedAt: buildRun.startedAt, startedAt: buildRun.startedAt, completedAt: null })
  // A command on a device that has not started there yet, an MCP call, and a tool that never moves.
  const building = buildCall('build-call', 1, 'make all'), onDevice = buildCall('device-call', 2, 'device command'),
    exporting = { ...buildCall('mcp-call', 3, 'files__export'), providerToolName: 'files__export' },
    browsing = { ...buildCall('browser-call', 4, 'playwright_page'), providerToolName: 'playwright_page' }
  const moves = [], offers = []
  await page.route(url => url.pathname.startsWith(`/api/conversations/${conversationId}/tool-executions/`), async route => {
    const id = new URL(route.request().url()).pathname.split('/').at(-2)
    if (route.request().method() === 'POST') { moves.push(route); return }
    offers.push(id)
    return route.fulfill({ json: { available: id !== onDevice.id } })
  })
  messages = [...messages, { id: 'build-message', conversationId, runId: buildRun.id, runSequence: 0, role: 'user', content: 'Build it', createdAt: buildRun.createdAt }]
  fixtureRuns = [...fixtureRuns, buildRun]
  fixtureTools = [building, onDevice, exporting, browsing]
  await emit('conversation-state', snapshot(true))
  const line = page.getByRole('group', { name: 'Command make all' })
  const moveButton = line.getByRole('button', { name: 'Run in background', exact: true })
  assert.equal(await moveButton.count(), 0, 'The button is offered before the command has run for a while')
  await moveButton.waitFor()
  await page.getByRole('group', { name: 'Command files__export' }).getByRole('button', { name: 'Run in background', exact: true }).waitFor()
  await eventually(() => offers.includes(onDevice.id))
  assert.equal(await page.getByRole('button', { name: 'Run in background', exact: true }).count(), 2, 'A call that cannot move was offered the button')
  assert.equal(offers.includes(browsing.id), false, 'The page asked about a tool that never moves')
  fixtureTools = [building, onDevice]
  await emit('conversation-state', snapshot(true))
  await moveButton.click()
  await eventually(() => moves.length === 1)
  assert.equal(await line.getByRole('button', { name: 'Moving…' }).isDisabled(), true)
  await moves[0].fulfill({ status: 409, json: { error: 'This command stays in the foreground: fixture reason.' } })
  await line.getByRole('alert').filter({ hasText: 'fixture reason' }).waitFor()
  await moveButton.click()
  await eventually(() => moves.length === 2)
  await moves[1].fulfill({ json: { jobId: building.id } })
  const movedCall = { ...building, status: 'succeeded', stdout: '{"status":"running","background":true}', exitCode: 0, completedAt: '2026-10-06T00:05:09Z',
    background: { status: 'running', exitCode: null, completedAt: null } }
  const movedJob = { ...runningJob, id: building.id, command: building.command, createdAt: building.startedAt, startedAt: building.startedAt }
  fixtureTools = [movedCall, onDevice]; fixtureExecJobs = [...fixtureExecJobs, movedJob]
  await emit('conversation-state', snapshot(true))
  await line.getByText('Running in the background', { exact: true }).waitFor()
  assert.equal(await moveButton.count(), 0)
  if (process.env.HARNESS_TEST_SCREENSHOT_DIR) await page.screenshot({ path: process.env.HARNESS_TEST_SCREENSHOT_DIR + '/moved-command.png' })
  await line.getByRole('button', { name: 'Cancel', exact: true }).click()
  await eventually(() => jobWrites.length === 4)
  assert.equal(new URL(jobWrites[3].request().url()).pathname, actionRoot + building.id + '/cancel')
  await jobWrites[3].fulfill({ json: { jobId: building.id, status: 'cancelled' } })
  // Its end reaches the row through the job, although the call itself ended long ago.
  fixtureTools = [{ ...movedCall, background: { status: 'failed', exitCode: 2, completedAt: '2026-10-06T00:07:00Z' } }, onDevice]
  fixtureExecJobs = fixtureExecJobs.map(job => job.id === building.id ? { ...terminalJob, id: building.id, command: building.command,
    status: 'failed', exitCode: 2, startedAt: building.startedAt, completedAt: '2026-10-06T00:07:00Z' } : job)
  await emit('conversation-state', snapshot(true))
  await line.waitFor({ state: 'detached' })
  assert.match(await page.locator('#messages, .messages, main').first().textContent(), /failed in the background/)
  checks.push('A running command offers the background once it has run a while, says why it could not move, and its row follows its job')
  assert.deepEqual(errors, [])
  console.log(JSON.stringify({ checks, reads, browser: browser.version(), productionBuild: true }, null, 2))
} catch (error) { failures.push(error) } finally {
  const cleanup = await Promise.allSettled([browser?.close(), server ? new Promise((resolve, reject) => server.httpServer.close(error => error ? reject(error) : resolve())) : undefined,
    app.dispose()])
  for (const result of cleanup) if (result.status === 'rejected') failures.push(result.reason)
}
if (failures.length) throw new AggregateError(failures, 'Live snapshot checks failed.')
