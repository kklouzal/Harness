// Actual App in Chromium with loopback-only HTTP/SSE fixtures. Held write
// receipts verify newer drafts and accepted identities/revisions independently.
import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const ids = Object.fromEntries(['agent', 'provider', 'account', 'binding', 'conversation', 'cron', 'newBinding', 'newCron'].map((key, index) =>
  [key, `10000000-0000-4000-8000-${String(index + 1).padStart(12, '0')}`]))
const stamp = '2026-10-25T12:00:00Z'
const field = label => ({ label, helpText: `${label} help.`, placeholder: null, required: true })
const provider = { id: ids.provider, name: 'Fixture provider', type: 'fixture', baseUrl: null, model: 'fixture-model',
  requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: {},
  isDefaultChat: true, isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false,
  isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false,
  isDefaultGoalLedger: false, isDefaultSkillLearning: false }
const providerPlugin = { type: 'fixture', displayName: 'Fixture', capabilities: 0, capabilityNames: ['chat'],
  supportedPurposes: ['chat'], configurationFields: [] }
const catalog = { providerId: ids.provider, providerType: 'fixture', availability: 'available', error: null,
  models: [{ id: 'fixture-model', name: null, displayName: 'Fixture model', description: null,
    contextMaximum: 131072, supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: null, isDefault: true }] }
const channelPlugin = { type: 'fixture-chat', displayName: 'Fixture Chat',
  capabilityNames: ['inboundText', 'inboundGroupMessages'], configurationFields: [],
  bindingPresentation: { helpText: 'Exact fixture routing.', displayName: field('Display name'), allowedUsers: field('Allowed users'),
    direct: null, group: { label: 'Channel', helpText: 'Fixture channel.', conversationId: field('Channel ID'),
      scopeId: field('Server ID'), threadId: null, subconversations: null }, discoverTopology: false } }
const initialBinding = { id: ids.binding, accountId: ids.account, accountName: 'Fixture account', channelType: 'fixture-chat',
  agentId: ids.agent, agentName: 'Fixture agent', conversationId: ids.conversation, providerId: ids.provider,
  providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, displayName: 'Original binding',
  conversationKind: 'group', nativeScopeId: 'server-1', nativeConversationId: 'channel-1', nativeThreadId: null,
  routingMode: 'single', channelMode: 'text', requireAgentName: false, showThinking: true, showTokenUsage: true,
  enabled: true, nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: null, revision: 1,
  createdAt: stamp, updatedAt: stamp, allowedUsers: [{ id: 'access-entry-1', nativeUserId: 'user-1', displayName: null,
    enabled: true, createdAt: stamp, updatedAt: stamp }] }
const initialCron = { id: ids.cron, ownerUserId: 'fixture-user', agentId: ids.agent, prompt: 'Original cron prompt',
  intervalSeconds: 3600, maxRunDurationSeconds: 600, isolated: false, oneShot: false, nextRunAt: stamp,
  pending: false, revision: 1, createdAt: stamp, updatedAt: stamp, providerId: ids.provider,
  providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, lastRun: null }
const initialSettings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120,
  backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000,
  recentSummaryTargetCharacters: 8000, goalLedgerMaxTokens: 16384, goalLedgerMode: 'shadow',
  goalLedgerEnableThinking: false, compactionEnableThinking: false, goalLedgerPromptCaching: true,
  compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 }
let server, browser
const results = [], held = new Set()
function gate() {
  let release
  const promise = new Promise(resolve => { release = resolve })
  const entry = { promise, release: () => { held.delete(entry); release() } }; held.add(entry)
  return entry
}

async function scenario(name, view, body) {
  const page = await browser.newPage({ viewport: { width: 1400, height: 1000 } })
  page.setDefaultTimeout(12_000)
  const errors = [], writes = []
  const state = { bindings: [structuredClone(initialBinding)], jobs: [structuredClone(initialCron)],
    settings: structuredClone(initialSettings), conversationTitle: 'Original conversation', nextWrite: null }
  const origin = `http://127.0.0.1:${server.httpServer.address().port}`
  page.on('pageerror', error => errors.push(error.message))
  await page.addInitScript(() => {
    // This audit targets HTTP editor ownership, not live event transport.
    window.EventSource = class extends EventTarget {
      constructor() { super(); this.closed = false; queueMicrotask(() => { if (!this.closed) this.onopen?.(new Event('open')) }) }
      close() { this.closed = true }
    }
  })
  await page.route('**/*', async route => {
    const request = route.request(), url = new URL(request.url()), p = url.pathname, method = request.method()
    if (url.origin !== origin) { errors.push(`External request ${url.origin}`); return route.abort() }
    if (!p.startsWith('/api/')) return route.continue()
    const json = (value, status = 200) => route.fulfill({ status, json: value })
    if (method !== 'GET') {
      writes.push({ path: p, method, body: request.postDataJSON() })
      const pending = state.nextWrite; state.nextWrite = null
      if (pending) await pending.promise
    }
    if (p === '/api/health/live') return json({ status: 'live' })
    if (p === '/api/health/ready') return json({ status: 'ready', database: 'ready' })
    if (p === '/api/me') return json({ id: 'fixture-user', displayName: 'Fixture user' })
    if (p === '/api/provider/status') return json({ provider: 'Fixture', model: 'fixture-model', status: 'reachable',
      contextMaximum: 131072, contextCapabilityStatus: 'available', compatibilityStatus: 'compatible',
      reservedCompletionTokens: state.settings.reservedCompletionTokens, exactPromptCountingStatus: 'not_probed' })
    if (p === '/api/providers') return json([provider])
    if (p === '/api/provider-plugins') return json([providerPlugin])
    if (p === `/api/providers/${ids.provider}/models`) return json(catalog)
    if (p === '/api/agents') return json([{ id: ids.agent, ownerUserId: 'fixture-user', name: 'Fixture agent', systemPrompt: '' }])
    if (p === '/api/notifications/state') return json({ pendingQuestions: [] })
    if (p === '/api/push/configuration') return json({ available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true })
    if (p === '/api/https') return json({ supported: false, configured: false, state: 'unavailable', hostname: null })
    if (p === '/api/storage') return json({ error: 'Storage outside this fixture.' }, 503)
    if (p === '/api/skills/settings') return json({ mode: 'shadow' })
    if (p === '/api/goal-ledger/status') return json({ mode: 'shadow', observes: true, activeForAll: false,
      canaryConversationCount: 0, canaryOwnerCount: 0, providerConfigured: false, providerEligible: false,
      providerId: null, providerName: null, providerModel: null })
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
      selectedModel: 'fixture-model', reasoningEffort: null })
    if (p === `/api/agents/${ids.agent}/conversations`) return json(view === 'chat' ? [conversation()] : [])
    if (p === `/api/conversations/${ids.conversation}` && method === 'PUT') {
      state.conversationTitle = request.postDataJSON().title
      return json(conversation())
    }
    if (p.startsWith(`/api/conversations/${ids.conversation}/`)) {
      const tail = p.split('/').at(-1)
      if (['messages', 'reasoning-messages', 'runs', 'tool-executions', 'exec-jobs', 'attachments', 'compactions'].includes(tail)) return json([])
      if (tail === 'execution-scopes') return json({ selectionRequired: false, scopes: [] })
      if (tail === 'context-estimate') return json({ contextMaximum: 131072, promptTokens: 100,
        currentPromptTokens: 100, candidateMessageTokens: 0, availableTokens: 130972 })
      if (tail === 'goals') return json({ goals: [], nextCursor: null, scopeId: ids.conversation })
    }
    if (p === '/api/channel-plugins') return json([channelPlugin])
    if (p === `/api/channel-accounts/${ids.account}/runtime`) return json({ accountId: ids.account, status: 'ready',
      botId: null, botDisplayName: null, lastError: null, connectedAt: null, updatedAt: null,
      pendingInbound: 0, failedInbound: 0, queuedOutbound: 0, failedOutbound: 0,
      indeterminateOutbound: 0, pendingMaintenance: 0, failedMaintenance: 0 })
    if (p === '/api/channel-accounts') return json([{ id: ids.account, name: 'Fixture account', type: 'fixture-chat',
      configuration: {}, authenticationState: 'authenticated', authenticationDisplayName: null, voiceFollowTargetUserId: null,
      enabled: true, revision: 1, createdAt: stamp, updatedAt: stamp, bindingCount: state.bindings.length }])
    if (p === '/api/channel-bindings' && method === 'GET') return json(state.bindings)
    if (p === '/api/channel-bindings' && method === 'POST' || p.startsWith('/api/channel-bindings/') && method === 'PUT') {
      const values = request.postDataJSON(), current = state.bindings.find(binding => binding.id === p.split('/').at(-1))
      if (method === 'PUT') assert.equal(values.expectedRevision, current.revision)
      const saved = { ...initialBinding, ...values, id: method === 'POST' ? ids.newBinding : current.id, selectedModel: values.model,
        allowedUsers: values.allowedUsers.map((user, index) => ({ ...user, id: `access-entry-${index + 1}`, createdAt: stamp, updatedAt: stamp })),
        revision: method === 'PUT' ? current.revision + 1 : 1 }
      state.bindings = [...state.bindings.filter(binding => binding.id !== saved.id), saved]; return json(saved, method === 'POST' ? 201 : 200)
    }
    if (p === `/api/agents/${ids.agent}/cron-jobs` && method === 'GET') return json(state.jobs)
    if (p === `/api/agents/${ids.agent}/cron-jobs` && method === 'POST' || p.startsWith('/api/cron-jobs/') && method === 'PUT') {
      const values = request.postDataJSON(), current = state.jobs.find(job => job.id === p.split('/').at(-1))
      if (method === 'PUT') assert.equal(values.expectedRevision, current.revision)
      const saved = { ...initialCron, ...values, id: method === 'POST' ? ids.newCron : current.id, selectedModel: values.model, revision: method === 'PUT' ? current.revision + 1 : 1 }
      state.jobs = [...state.jobs.filter(job => job.id !== saved.id), saved]; return json(saved, method === 'POST' ? 201 : 200)
    }
    errors.push(`Unexpected API ${method} ${p}`)
    return json({ error: 'Unexpected fixture route.' }, 404)
  })
  const holdNext = () => { const pending = gate(); state.nextWrite = pending; return pending }
  const submit = async button => {
    const dispatched = page.waitForRequest(request => request.method() !== 'GET' && new URL(request.url()).pathname.startsWith('/api/'))
    await button.click(); await dispatched
  }
  const release = async pending => {
    const response = page.waitForResponse(response => response.request().method() !== 'GET' && new URL(response.url()).pathname.startsWith('/api/'))
    pending.release(); await response
    await page.waitForFunction(() => !document.body.textContent.includes('Saving…'))
  }
  try {
    await page.goto(`${origin}/#/${view}`)
    await body({ page, state, writes, holdNext, release, submit })
    assert.deepEqual(errors, [])
    results.push({ check: name, passed: true })
  } catch (error) { results.push({ check: name, passed: false, error: error.stack, writes, errors,
    rendered: (await page.locator('body').textContent()).slice(0, 5000) }) }
  finally { for (const pending of [...held]) pending.release(); await page.close() }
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
        await page.getByLabel('Channel ID', { exact: false }).fill('channel-1')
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
      assert.equal(writes[1].body.expectedRevision, creating ? 1 : 2)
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
      await page.getByRole('button', { name: 'Save job', exact: true }).click()
      await page.locator('#cron-prompt').fill('Newer cron draft')
      await page.locator('#cron-cadence-minutes').fill('17')
      await release(pending)
      await page.getByRole('status').filter({ hasText: /Newer edits remain unsaved/ }).waitFor()
      assert.equal(state.jobs.find(job => job.id === (creating ? ids.newCron : ids.cron)).prompt, 'Submitted cron prompt')
      assert.equal(await page.locator('#cron-prompt').inputValue(), 'Newer cron draft')
      assert.equal(await page.locator('#cron-cadence-minutes').inputValue(), '17')
      await page.getByRole('button', { name: 'Save job', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Scheduled job updated.' }).waitFor()
      assert.deepEqual(writes.map(write => write.method), [creating ? 'POST' : 'PUT', 'PUT'])
      assert.equal(writes[1].body.expectedRevision, creating ? 1 : 2)
      assert.equal(state.jobs.find(job => job.id === (creating ? ids.newCron : ids.cron)).prompt, 'Newer cron draft')
      assert.equal(writes[1].path, `/api/cron-jobs/${creating ? ids.newCron : ids.cron}`)
      if (creating) assert.deepEqual(state.jobs.find(job => job.id === ids.cron), initialCron)
    })
  }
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
} finally {
  for (const pending of [...held]) pending.release()
  await browser?.close(); await server?.close()
}
console.log(JSON.stringify({ chromium: browser?.version(), results, passed: results.filter(result => result.passed).length,
  failed: results.filter(result => !result.passed).length }, null, 2))
if (results.some(result => !result.passed)) process.exitCode = 1
