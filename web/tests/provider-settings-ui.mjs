// Settings → providers and runtime, and Account → Providers, in the production App against a localhost fixture of the
// routes they call. It contacts no provider and no real server: every check is about what the page shows and sends.
import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { attentionPage } from '../../scripts/attention-test-fixture.mjs'
import { authState, installSessionRoutes } from '../../scripts/session-test-fixture.mjs'
import { webAppBuild } from '../../scripts/web-build-fixture.mjs'

const root = fileURLToPath(new URL('../../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')

const field = (key, label, kind, extra = {}) => ({ key, label, kind, required: false, helpText: null, minimum: null, maximum: null,
  maximumLength: null, projectionName: null, options: null, ...extra })
const baseUrl = field('baseUrl', 'Base URL', 'httpUrl', { required: true, helpText: 'The server address.', maximumLength: 2000, projectionName: 'baseUrl' })
const useFor = field('useFor', 'Use for', 'choices', { projectionName: 'useFor', helpText: 'What Harness may use this provider for.', options: [
  { value: 'conversations', label: 'Conversations' }, { value: 'embeddings', label: 'Embeddings' }, { value: 'reranking', label: 'Reranking' }] })
const purposeModel = (key, label, purpose) => field(key, label, 'string', { projectionName: key, maximumLength: 500,
  helpText: `The model this server uses for ${purpose}. Leave empty to use the same as Model.` })
const chatPurposes = ['chat', 'skillLearning', 'compaction', 'memoryCurator', 'feedbackCuration']
const plugins = [
  { type: 'vllm', displayName: 'vLLM', capabilities: 1, capabilityNames: ['chat', 'health', 'modelCatalog'], supportedPurposes: [...chatPurposes, 'embedding', 'reranking'], configurationFields: [
    baseUrl,
    useFor, purposeModel('embeddingModel', 'Embedding model', 'embeddings'), purposeModel('rerankingModel', 'Reranking model', 'reranking'),
    field('thinkingKeyword', 'Thinking control override', 'string', { helpText: 'Optional override.', maximumLength: 64 }),
    field('thinkingTopLevel', 'Send thinking override at request top level', 'boolean', { helpText: 'Otherwise sent in chat_template_kwargs.' }),
    field('mediaLimitBytes', 'Media size limit (bytes)', 'integer', { minimum: 1, maximum: 1000 }),
  ] },
  { type: 'openai-speech-to-text', displayName: 'OpenAI-compatible speech to text', capabilities: 1, capabilityNames: ['health', 'speechToText'], supportedPurposes: ['speechToText'], configurationFields: [baseUrl] },
  { type: 'openai-text-to-speech', displayName: 'OpenAI-compatible text to speech', capabilities: 1, capabilityNames: ['health', 'textToSpeech'], supportedPurposes: ['textToSpeech'], configurationFields: [baseUrl,
    field('defaultVoice', 'Default voice', 'string', { required: true, maximumLength: 100 })] },
  { type: 'codex', displayName: 'Codex', capabilities: 1, capabilityNames: ['chat', 'authentication', 'interactiveAuthentication', 'modelCatalog'], supportedPurposes: ['chat'], configurationFields: [] },
]
const id = (n) => `11111111-0000-4000-8000-${String(n).padStart(12, '0')}`
const provider = (n, name, type, model, extra = {}) => ({ id: id(n), name, type, scope: 'instance', baseUrl: `http://192.168.1.50:${8000 + n}`, model,
  requestTimeoutSeconds: 900, enabled: true, displayOrder: n, embeddingDimensions: null, configuration: { baseUrl: `http://192.168.1.50:${8000 + n}` }, useFor: null,
  isDefaultChat: false, isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false,
  isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultMusicGeneration: false, isDefaultSoundEffectGeneration: false,
  isDefaultReranking: false, isDefaultFeedbackCuration: false, leavesNetwork: false, isDefaultSkillLearning: false,
  credential: { configured: false, kind: 'none', username: null }, ...extra })
const vllm = (n, name, extra = {}) => provider(n, name, 'vllm', 'qwen', { useFor: ['conversations'], ...extra,
  configuration: { baseUrl: `http://192.168.1.50:${8000 + n}`, useFor: extra.useFor ?? ['conversations'], thinkingTopLevel: false, ...extra.configuration } })

const app = await webAppBuild('harness-provider-settings-')
let server, browser
const checks = [], failures = []
try {
  await app.build()
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: app.output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port

  /** One isolated page with its own fixture state. */
  async function open({ viewport = { width: 1440, height: 900 } } = {}) {
    const context = await browser.newContext({ viewport })
    const page = await context.newPage()
    page.setDefaultTimeout(15000)
    const state = {
      errors: [], writes: [], reads: [], personalDefault: null, noChatProvider: false,
      providers: [
        vllm(1, 'Main chat', { isDefaultChat: true }),
        vllm(2, 'Tuned chat', { configuration: { thinkingKeyword: 'enable_thinking' } }),
        provider(3, 'Parakeet', 'openai-speech-to-text', 'parakeet', { isDefaultSpeechToText: true }),
        provider(4, 'Whisper', 'openai-speech-to-text', 'whisper'),
        provider(5, 'Kokoro', 'openai-text-to-speech', 'kokoro', { configuration: { baseUrl: 'http://192.168.1.50:8005', defaultVoice: 'af_heart' }, isDefaultTextToSpeech: true }),
      ],
      unavailableDefaultRoles: ['skill_learning'],
      status: { status: 'reachable', metadata: { capability: { status: 'available', contextMaximum: 131072 }, compatibility: { status: 'incompatible', detail: 'The chat template has no tool role.' } } },
      settings: { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 900, backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 3,
        archiveSummaryTargetCharacters: 4096, recentSummaryTargetCharacters: 8192,
        compactionEnableThinking: false, taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true,
        deviceCaptureRetentionDays: 7, revision: 7 },
      outages: [], windows: { [id(1)]: 131072, [id(2)]: 32768 },
      models: [{ id: 'gpt-codex', displayName: 'GPT Codex' }, { id: 'gpt-mini', displayName: null }],
      configurations: [{ id: id(21), name: 'Codex main', model: 'gpt-codex', requestTimeoutSeconds: 120, enabled: true, displayOrder: 0, isPersonalDefaultChat: false }],
    }
    page.on('pageerror', (error) => state.errors.push(error.message))
    const flags = { 'feedback-curation': 'isDefaultFeedbackCuration', compaction: 'isDefaultCompaction', 'speech-to-text': 'isDefaultSpeechToText', 'text-to-speech': 'isDefaultTextToSpeech', 'skill-learning': 'isDefaultSkillLearning', chat: 'isDefaultChat',
      embedding: 'isDefaultEmbedding', reranking: 'isDefaultReranking' }
    await page.route('**/*', async (route) => {
      const request = route.request(), url = new URL(request.url()), path = url.pathname, method = request.method()
      if (url.origin !== origin) { state.errors.push('External request: ' + url.origin); return route.abort() }
      if (!path.startsWith('/api/')) return route.continue()
      const json = (value, status = 200) => route.fulfill({ status, json: value })
      if (path === state.pausePath) await state.pause
      if (method !== 'GET') state.writes.push({ method, path, body: request.postData() ? request.postDataJSON() : null })
      if (method === 'GET') state.reads.push(path)
      // The account's own preference (Account → Providers), not the instance's Chat default.
      const personal = /^\/api\/providers\/default-chat(?:\/([0-9a-f-]{36}))?$/.exec(path)
      if (personal && method !== 'GET') {
        if (state.rejectDefault) return json({ error: 'Preference service unavailable.' }, 503)
        state.personalDefault = method === 'PUT' ? personal[1] : null
        return route.fulfill({ status: 204 })
      }
      const role = /^\/api\/(?:admin\/)?providers\/default-([a-z-]+?)(?:\/([0-9a-f-]{36}))?$/.exec(path)
      if (role && flags[role[1]] && method !== 'GET') {
        if (role[1] === 'feedback-curation' && state.destinationConflict) {
          state.providers[0].name = 'Changed provider'
          return json({ code: 'feedback_destination_changed', error: 'Destination changed.' }, 409)
        }
        // The server asks before it makes a provider the embedding default.
        if (role[1] === 'embedding' && state.embeddingRefusal) return json({ error: state.embeddingRefusal }, 409)
        for (const item of state.providers) item[flags[role[1]]] = method === 'PUT' && item.id === role[2]
        state.unavailableDefaultRoles = state.unavailableDefaultRoles.filter((name) => name !== role[1].replaceAll('-', '_'))
        return route.fulfill({ status: 204 })
      }
      if (path === '/api/providers/reorder' && method === 'PUT') {
        const { providerIds } = request.postDataJSON()
        state.providers = providerIds.map((providerId, index) => ({
          ...state.providers.find(item => item.id === providerId), displayOrder: index,
        }))
        return route.fulfill({ status: 204 })
      }
      if (path === '/api/providers' && method === 'POST') {
        const body = request.postDataJSON()
        if (body.type === 'codex') {
          state.configurations.push({ id: id(22), name: body.name, model: body.model, requestTimeoutSeconds: body.requestTimeoutSeconds, enabled: true, displayOrder: 1, isPersonalDefaultChat: false })
          return json({ id: id(22) }, 201)
        }
        const created = provider(9, body.name, body.type, body.model, { baseUrl: body.configuration.baseUrl, configuration: body.configuration, useFor: body.configuration.useFor ?? null })
        state.providers.push(created)
        return json(created, 201)
      }
      const single = /^\/api\/providers\/([0-9a-f-]{36})$/.exec(path)
      if (single && method === 'PUT') {
        const body = request.postDataJSON()
        const shared = state.providers.find(item => item.id === single[1])
        const saved = body.expectedFeedbackCuration
        if (shared && (saved?.assigned !== shared.isDefaultFeedbackCuration
            || (saved.assigned && (saved.baseUrl !== shared.baseUrl || saved.model !== shared.model))))
          return json({ code: 'feedback_destination_changed', error: 'Assignment changed.' }, 409)
        if (shared) Object.assign(shared, { name: body.name, model: body.model, configuration: body.configuration, useFor: body.configuration.useFor ?? null,
          baseUrl: body.configuration.baseUrl, requestTimeoutSeconds: body.requestTimeoutSeconds })
        const configuration = state.configurations.find((item) => item.id === single[1])
        if (configuration) Object.assign(configuration, { name: body.name, model: body.model, requestTimeoutSeconds: body.requestTimeoutSeconds, enabled: body.enabled })
        return route.fulfill({ status: 204 })
      }
      if (path === '/api/admin/providers') return json({ providers: state.providers, unavailableDefaultRoles: state.unavailableDefaultRoles })
      if (path === '/api/providers') return json(state.providers.map((item) => ({ ...item, baseUrl: null, configuration: {}, credential: undefined, isDefaultFeedbackCuration: undefined, leavesNetwork: undefined })))
      if (path === '/api/provider-plugins') return json(plugins)
      if (/^\/api\/providers\/[^/]+\/status$/.test(path)) {
        const providerId = path.split('/')[3], window = state.windows[providerId]
        // The check of the purposes stores the dimensions it finds, as the server's does.
        const checked = state.providers.find((item) => item.id === providerId)
        const purposes = (state.purposes ?? []).filter((item) => checked?.useFor?.includes(item.purpose === 'embedding' ? 'embeddings' : 'reranking'))
        for (const { dimensions } of purposes) if (dimensions && dimensions !== checked.embeddingDimensions)
          Object.assign(checked, { embeddingDimensions: dimensions, embeddingPreviousDimensions: checked.embeddingDimensions,
            embeddingSpaceChangedAt: checked.embeddingDimensions ? '2026-12-31T10:00:00Z' : null })
        return json({ providerId, ...state.status, purposes, ...(window ? { metadata: { ...state.status.metadata, capability: { status: 'available', contextMaximum: window } } } : {}) })
      }
      if (path === '/api/providers/model-catalog') return json({ providerId: id(99), providerType: request.postDataJSON().type, availability: 'available', error: null, connectionStatus: 'reachable',
        models: ['qwen', 'embed-large', 'score-small'].map((model) => ({ id: model, displayName: null, contextMaximum: null, isDefault: null, supportedReasoningEfforts: null, defaultReasoningEffort: null,
          name: null, description: null, inputModalities: null })) })
      if (path === '/api/provider-outages') return json(state.outages)
      if (path === '/api/settings') {
        if (method === 'PUT') { const { expectedRevision, ...values } = request.postDataJSON(); state.settings = { ...state.settings, ...values, revision: expectedRevision + 1 } }
        return json(state.settings)
      }
      if (path === '/api/settings/subagents') return json({ activeChildrenPerAgent: 4, creationsPerRun: 32, activationMinutes: 60, retirementMinutes: 60, waitTimeoutMinutes: 60,
        maxDepth: 1, activeMembersPerTeam: 8, messagesPerTurn: 200, messagesPerActivation: 20, teamTokenBudget: 0, revision: 3 })
      if (path === '/api/provider/status' && state.noChatProvider && !state.personalDefault)
        return json({ error: 'No provider is set up for new conversations yet.', code: 'no_chat_provider' }, 503)
      if (path === '/api/provider/status') return json({ provider: 'Main chat', model: 'qwen', status: 'reachable', contextMaximum: 131072, contextCapabilityStatus: 'available',
        compatibilityStatus: 'compatible', reservedCompletionTokens: state.settings.reservedCompletionTokens, exactPromptCountingStatus: 'not_probed' })
      if (path === '/api/account/providers/codex/refresh') return route.fulfill({ status: 204 })
      if (path === '/api/account/providers') return json({ kinds: [{ kind: 'codex', displayName: 'Codex',
        status: { state: 'signed_in', accountType: 'chatgpt', displayIdentifier: 'owner@example.net', planType: 'pro', refreshFailed: false, verifiedAt: '2026-11-01T00:00:00Z' },
        models: state.models, configurations: state.configurations }],
        defaultChat: { personalProviderId: state.personalDefault, instanceDefault: state.noChatProvider ? null : { id: id(1), name: 'Main chat', model: 'qwen', type: 'vllm', scope: 'instance' },
          options: state.configurations.map((item) => ({ id: item.id, name: item.name, model: item.model, type: 'codex', scope: 'personal' })) } })
      if (path === '/api/rules') return json({ rules: [{ id: id(31), scope: 'project', projectId: id(41), agentId: null, kind: 'tool', effect: 'deny', access: null, pattern: 'web_fetch', note: '',
        enabled: true, position: 1, defaultKey: null, source: 'settings', revision: 1, createdAt: null, updatedAt: null, validationError: null }], canEditGlobal: true, parser: { available: true, error: null }, knownTools: ['web_fetch'] })
      if (path === '/api/projects') return json([{ id: id(41), name: 'Harness repo', state: 'ready' }])
      if (path === '/api/web-search/settings') return json({ settings: { revision: '10000000-0000-0000-0000-000000000001', enabled: false, keyConfigured: true, safeSearch: 'moderate',
        country: 'US', language: 'en', countries: ['US', 'DE'], languages: ['en', 'de'] }, availability: { state: 'disabled', checkedAt: null, detail: null, retryAt: null } })
      if (path === '/api/health/live') return json({ status: 'live' })
      if (path === '/api/health/ready') return json({ status: 'ready', database: 'ready' })
      if (path === '/api/me') return json({ id: 'fixture-user', displayName: 'Fixture user' })
      if (['/api/agents', '/api/channel-plugins', '/api/channel-accounts', '/api/channel-bindings'].includes(path)) return json([])
      if (path === '/api/conversations') return json({ conversations: [], nextCursor: null })
      if (path === '/api/push/configuration') return json({ available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true })
      if (path === '/api/notifications/state/v2') return json(attentionPage(url))
      if (path === '/api/notifications/events/v2') return route.fulfill({ contentType: 'text/event-stream', body: ': isolated fixture\n\n' })
      if (path === '/api/https') return json({ error: 'HTTPS is outside this fixture.' }, 503)
      if (path === '/api/storage') return json({ error: 'Storage is outside this fixture.' }, 503)
      if (path === '/api/skills/settings') return json({ mode: 'shadow' })
      state.errors.push('Unexpected API request: ' + method + ' ' + path)
      return json({ error: 'Unexpected fixture route' }, 404)
    })
    await installSessionRoutes(page, { auth: () => authState() })
    await page.goto(origin)
    currentPage = page
    return { context, page, state }
  }
  async function whilePending(state, path, run) {
    const { promise, resolve } = Promise.withResolvers()
    state.pause = promise
    state.pausePath = path
    try { await run() }
    finally { state.pausePath = null; resolve() }
  }
  let currentPage = null
  const check = async (name, run) => {
    try { await run(); checks.push(name) } catch (error) {
      failures.push(`${name}: ${error.message}`)
      // HARNESS_PROVIDER_SETTINGS_SCREENSHOTS=<dir> keeps the page a failed check left.
      if (process.env.HARNESS_PROVIDER_SETTINGS_SCREENSHOTS && currentPage)
        await currentPage.screenshot({ path: `${process.env.HARNESS_PROVIDER_SETTINGS_SCREENSHOTS}/failed-${failures.length}.png`, fullPage: true }).catch(() => {})
    }
  }
  const openSettings = async (page) => {
    await page.getByRole('banner').getByRole('button', { name: 'Settings', exact: true }).click()
    await page.getByRole('heading', { name: 'Default providers' }).waitFor()
  }
  // HARNESS_PROVIDER_SETTINGS_SCREENSHOTS=<dir> also keeps how the form looks, in both themes.
  const shoot = async (page, name) => {
    if (!process.env.HARNESS_PROVIDER_SETTINGS_SCREENSHOTS) return
    const size = page.viewportSize()
    await page.setViewportSize({ width: size.width, height: 1700 })
    for (const theme of ['light', 'dark']) {
      await page.evaluate((value) => { document.documentElement.dataset.theme = value }, theme)
      await page.waitForTimeout(500)
      await page.screenshot({ path: `${process.env.HARNESS_PROVIDER_SETTINGS_SCREENSHOTS}/${name}-${theme}.png` })
    }
    await page.setViewportSize(size)
  }
  const railCard = (page, name) => page.locator('.provider-rail-card', { hasText: name })

  {
    const { context, page, state } = await open()
    state.unavailableDefaultRoles = ['compaction']
    const remote = state.providers[0]
    remote.baseUrl = remote.configuration.baseUrl = 'https://remote.example/v1'
    remote.leavesNetwork = true
    await openSettings(page)
    const roles = page.getByRole('region', { name: 'Default providers' })
    await check('blocked compaction can explicitly return to fallback without a provider assignment', async () => {
      const compaction = roles.getByLabel('Compaction and summaries', { exact: true })
      await roles.getByText(/Compaction is unavailable/).waitFor()
      assert.equal(await compaction.locator('option:checked').textContent(), 'Unavailable')
      await roles.getByRole('button', { name: 'Use shared chat default' }).click()
      await page.getByRole('status').filter({ hasText: 'Compaction and summaries default cleared.' }).waitFor()
      assert.equal(await compaction.locator('option:checked').textContent(), 'Use shared chat default')
      assert.deepEqual(state.writes, [{ method: 'DELETE', path: '/api/providers/default-compaction', body: null }])
    })
    await check('outside feedback destinations need confirmation, stale approval refreshes once without replay', async () => {
      const feedback = roles.getByLabel('Feedback curation', { exact: true })
      const review = page.getByRole('dialog', { name: 'Send feedback outside your network?' })
      const writes = () => state.writes.filter(write => write.path.includes('default-feedback-curation'))
      await feedback.selectOption(id(1))
      await review.getByText('https://remote.example/v1', { exact: true }).waitFor()
      assert.equal(await feedback.inputValue(), '')
      await page.keyboard.press('Escape')
      await review.waitFor({ state: 'hidden' })
      assert.equal(writes().length, 0)
      state.destinationConflict = true
      const reads = () => state.reads.filter(path => path === '/api/admin/providers').length
      const before = reads()
      await feedback.selectOption(id(1))
      await review.getByRole('button', { name: 'Confirm provider' }).click()
      await page.getByRole('alert').filter({ hasText: 'The feedback destination changed.' }).waitFor()
      assert.equal(reads(), before + 1)
      assert.equal(await feedback.inputValue(), '')
      assert.deepEqual(writes(), [{ method: 'PUT', path: `/api/providers/default-feedback-curation/${id(1)}`,
        body: { name: 'Main chat', type: 'vllm', model: 'qwen', baseUrl: 'https://remote.example/v1', leavesNetwork: true } }])
      state.destinationConflict = false
      await feedback.selectOption(id(2))
      await page.getByRole('status').filter({ hasText: 'Feedback curation: Tuned chat.' }).waitFor()
      assert.deepEqual(writes().at(-1).body, { name: 'Tuned chat', type: 'vllm', model: 'qwen', baseUrl: 'http://192.168.1.50:8002', leavesNetwork: false })
      await feedback.selectOption('')
      await page.getByRole('status').filter({ hasText: 'Feedback curation: no provider.' }).waitFor()
      assert.deepEqual(writes().at(-1), { method: 'DELETE', path: '/api/providers/default-feedback-curation', body: null })
    })
    assert.deepEqual(state.errors, [])
    await context.close()
  }

  {
    const { context, page, state } = await open()
    state.providers[0].isDefaultFeedbackCuration = true
    await openSettings(page)
    const form = page.getByRole('form', { name: 'Edit provider' })
    const review = page.getByRole('dialog', { name: 'Change the feedback destination?' })
    const save = form.getByRole('button', { name: 'Save provider', exact: true })
    const base = form.getByLabel('Base URL')
    const model = form.getByLabel('Model', { exact: true })
    await check('curator changes validate before review, cancel preserves edits and Enter cannot bypass confirmation', async () => {
      await railCard(page, 'Main chat').locator('.provider-card-select').click()
      await base.fill('https://invalid:example@host.test')
      await save.click()
      await form.getByText(/without credentials, query, or fragment/).waitFor()
      assert.equal(await review.count(), 0)
      await base.fill('https://outside.example.test')
      await base.press('Enter')
      await review.getByText('https://outside.example.test', { exact: true }).waitFor()
      await review.getByText(/text and screenshots/).waitFor()
      await review.getByRole('button', { name: 'Cancel' }).click()
      assert.equal(await base.inputValue(), 'https://outside.example.test')
      assert.equal(state.writes.length, 0)
      await base.fill(state.providers[0].baseUrl)
      await model.fill('other-model')
      await save.click()
      await review.getByText('other-model', { exact: true }).waitFor()
      assert.equal(state.writes.length, 0)
      await review.getByRole('button', { name: 'Confirm and save' }).click()
      await page.getByRole('status').filter({ hasText: 'Provider saved.' }).waitFor()
      assert.equal(state.writes.length, 1)
      assert.deepEqual(state.writes[0].body.expectedFeedbackCuration,
        { assigned: true, baseUrl: state.providers[0].baseUrl, model: 'qwen' })
      assert.equal(state.writes[0].body.model, 'other-model')
    })
    await check('non-destination edits save directly and stale assignment changes are never replayed', async () => {
      await railCard(page, 'Main chat').locator('.provider-card-select').click()
      await form.locator('#provider-timeout').fill('600')
      await save.click()
      await page.getByRole('status').filter({ hasText: 'Provider saved.' }).waitFor()
      assert.equal(state.writes.length, 2)
      assert.deepEqual(state.writes[1].body.expectedFeedbackCuration,
        { assigned: true, baseUrl: state.providers[0].baseUrl, model: 'other-model' })
      await railCard(page, 'Tuned chat').locator('.provider-card-select').click()
      await model.fill('late-change')
      state.providers[0].isDefaultFeedbackCuration = false
      state.providers[1].isDefaultFeedbackCuration = true
      await save.click()
      await page.getByRole('alert').filter({ hasText: 'The feedback role or destination changed.' }).waitFor()
      assert.equal(state.writes.length, 3)
      assert.deepEqual(state.writes[2].body.expectedFeedbackCuration, { assigned: false })
      assert.equal(await model.inputValue(), 'late-change')
      await save.click()
      await review.waitFor()
      await page.keyboard.press('Escape')
      assert.equal(state.writes.length, 3)
    })
    await check('a timeout edit cannot restore a stale destination on the same curator', async () => {
      const current = state.providers[1]
      await model.fill(current.model)
      await form.locator('#provider-timeout').fill('750')
      current.baseUrl = current.configuration.baseUrl = 'https://current.example.test'
      await Promise.all([page.waitForResponse('**/api/admin/providers'), save.click()])
      await page.getByRole('alert').filter({ hasText: 'The feedback role or destination changed.' }).waitFor()
      assert.equal(state.writes.length, 4)
      assert.equal(current.requestTimeoutSeconds, 900)
      assert.equal(await form.locator('#provider-timeout').inputValue(), '750')
      await save.click()
      await review.getByText(current.baseUrl, { exact: true }).waitFor()
      await review.getByText('http://192.168.1.50:8002', { exact: true }).waitFor()
      await page.keyboard.press('Escape')
      assert.equal(state.writes.length, 4)
    })
    assert.deepEqual(state.errors, [])
    await context.close()
  }

  {
    const { context, page, state } = await open()
    await openSettings(page)
    await check('settings search matches section keywords and provider models without changing configuration', async () => {
      const search = page.getByRole('searchbox', { name: 'Find settings and providers' })
      const results = page.getByRole('navigation', { name: 'Settings sections' })
      await search.fill('TIMEOUTS')
      await results.getByRole('button', { name: /^Runtime/ }).waitFor()
      await search.fill('qwen main')
      await results.getByRole('button', { name: /^Main chat/ }).waitFor()
      assert.equal(await results.getByRole('button').count(), 1)
      assert.equal(await page.getByRole('button', { name: /^Move .+ (up|down)$/ }).count(), 0)
      await search.fill('nonexistent setting')
      await page.getByRole('status').filter({ hasText: 'No results.' }).waitFor()
      await search.fill('')
      await railCard(page, 'Main chat').waitFor()
      assert.equal(state.writes.length, 0)
    })
    await check('the provider rail names each type and every default role, speech included', async () => {
      assert.deepEqual(await railCard(page, 'Parakeet').locator('.provider-badges span').allTextContents(), ['OpenAI-compatible speech to text', 'Speech-to-text default'])
      assert.deepEqual(await railCard(page, 'Kokoro').locator('.provider-badges span').allTextContents(), ['OpenAI-compatible text to speech', 'Text-to-speech default'])
      assert.deepEqual(await railCard(page, 'Main chat').locator('.provider-badges span').allTextContents(), ['vLLM', 'Chat default'])
    })
    await check('an order change only reorders providers and never dismisses a dirty provider form', async () => {
      await railCard(page, 'Main chat').locator('.provider-card-select').click()
      const form = page.getByRole('form', { name: 'Edit provider' })
      const name = form.getByLabel('Name', { exact: true })
      await name.fill('Local edit')
      await whilePending(state, '/api/providers/reorder', async () => {
        await page.getByRole('button', { name: 'Move Main chat down' }).click()
        assert.equal(await form.getByRole('button', { name: 'Save provider' }).isDisabled(), true)
        await form.getByRole('button', { name: 'Cancel', exact: true }).click()
        await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Keep editing' }).click()
      })
      await page.getByRole('status').filter({ hasText: 'Provider order saved.' }).waitFor()
      assert.equal(await name.inputValue(), 'Local edit')
      assert.deepEqual(state.writes.at(-1), { method: 'PUT', path: '/api/providers/reorder', body: { providerIds: [2, 1, 3, 4, 5].map(id) } })
      await form.getByRole('button', { name: 'Cancel', exact: true }).click()
      await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Discard', exact: true }).click()
    })
    await check('Default providers lists every role, offers only providers that can do it and changes a role in place', async () => {
      const card = page.getByRole('region', { name: 'Default providers' })
      assert.equal(await card.locator('.provider-roles-list li').count(), 12)
      const speech = card.getByLabel('Speech to text', { exact: true })
      assert.deepEqual(await speech.locator('option').allTextContents(), ['None', 'Parakeet · parakeet', 'Whisper · whisper'])
      assert.equal(await speech.inputValue(), id(3))
      await speech.selectOption(id(4))
      await page.getByRole('status').filter({ hasText: 'Speech to text: Whisper.' }).waitFor()
      assert.deepEqual(state.writes.at(-1), { method: 'PUT', path: `/api/providers/default-speech-to-text/${id(4)}`, body: null })
      assert.deepEqual(await railCard(page, 'Whisper').locator('.provider-badges span').allTextContents(), ['OpenAI-compatible speech to text', 'Speech-to-text default'])
      await card.getByLabel('Speech to text', { exact: true }).selectOption('')
      await page.getByRole('status').filter({ hasText: 'Speech to text: no provider.' }).waitFor()
      assert.deepEqual(state.writes.at(-1), { method: 'DELETE', path: '/api/providers/default-speech-to-text', body: null })
      // The embedding default cannot be cleared, and no provider here is used for embeddings: nothing to choose.
      assert.equal(await card.getByLabel('Embeddings (memory search)', { exact: true }).isDisabled(), true)
      // The instance Chat default goes through its administrative route.
      await card.getByLabel('New conversations', { exact: true }).selectOption(id(2))
      await page.getByRole('status').filter({ hasText: 'New conversations: Tuned chat.' }).waitFor()
      assert.equal(state.writes.at(-1).path, `/api/admin/providers/default-chat/${id(2)}`)
    })
    await check('a role whose former provider is gone says so until one is chosen', async () => {
      const card = page.getByRole('region', { name: 'Default providers' })
      const warning = card.locator('#provider-role-skill-learning-note')
      assert.match(await warning.textContent(), /former provider is no longer available/)
      await card.getByLabel('Skill learning', { exact: true }).selectOption(id(1))
      await page.getByRole('status').filter({ hasText: 'Skill learning: Main chat.' }).waitFor()
      assert.equal(await card.locator('#provider-role-skill-learning-note').count(), 0)
    })
    await check('optional fields stay under Advanced settings until one is set, and an invalid one opens them', async () => {
      await railCard(page, 'Main chat').locator('.provider-card-select').click()
      const form = page.getByRole('form', { name: 'Edit provider' })
      const advanced = form.locator('details.provider-advanced')
      assert.equal(await advanced.evaluate((element) => element.open), false)
      assert.match(await advanced.locator('summary').textContent(), /3 optional, none set/)
      assert.equal(await form.getByLabel('Base URL').isVisible(), true)
      assert.equal(await form.getByRole('group', { name: 'Use for' }).isVisible(), true)
      assert.equal(await form.getByLabel('Thinking control override').isVisible(), false)
      await advanced.locator('summary').click()
      await form.getByLabel('Media size limit (bytes)').fill('5000')
      await advanced.locator('summary').click()
      assert.equal(await advanced.evaluate((element) => element.open), false)
      await form.getByRole('button', { name: 'Save provider' }).click()
      await form.locator('#provider-configuration-mediaLimitBytes-error').waitFor()
      assert.equal(await advanced.evaluate((element) => element.open), true)
      assert.equal(state.writes.some((write) => write.path === `/api/providers/${id(1)}`), false)
      await form.getByRole('button', { name: 'Cancel', exact: true }).click()
      // The form holds an edit, so closing it asks first.
      await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Discard', exact: true }).click()
      // A provider that already uses an optional field opens with them shown.
      await railCard(page, 'Tuned chat').locator('.provider-card-select').click()
      assert.equal(await page.locator('details.provider-advanced').evaluate((element) => element.open), true)
      assert.match(await page.locator('details.provider-advanced summary').textContent(), /1 of 3 set/)
      // The switch has its label beside it and its help beneath, not squeezed into one row.
      const toggle = page.locator('.provider-boolean-field', { hasText: 'Send thinking override at request top level' })
      assert.equal(await toggle.locator('label.provider-checkbox small').count(), 0)
      assert.equal(await toggle.locator(':scope > small').textContent(), 'Otherwise sent in chat_template_kwargs.')
    })
    await check('live status is said in words with the reason a template is incompatible', async () => {
      const status = page.locator('.provider-live-status')
      await status.getByText('Reachable · context window 32,768 tokens · prompt template incompatible', { exact: true }).waitFor()
      await status.getByText('The chat template has no tool role.', { exact: true }).waitFor()
    })
    await check('model discovery is offered only for a type that lists models', async () => {
      assert.equal(await page.getByRole('button', { name: 'Discover models' }).count(), 1)
      await railCard(page, 'Parakeet').locator('.provider-card-select').click()
      await page.getByRole('form', { name: 'Edit provider' }).getByLabel('Model').waitFor()
      assert.equal(await page.getByRole('button', { name: 'Discover models' }).count(), 0)
      await page.getByText('This type cannot list its models.', { exact: false }).waitFor()
      // Removing a provider that serves no conversations does not promise to move conversations.
      assert.equal(await page.getByText('Its conversations move to the chat default', { exact: false }).count(), 0)
    })
    await check('provider defaults are pristine and a timeout edit alone requires confirmation', async () => {
      const add = page.getByRole('button', { name: /^Add provider/ })
      const form = page.getByRole('form', { name: 'Add provider' })
      await add.click()
      await form.getByRole('button', { name: 'Cancel', exact: true }).click()
      await form.waitFor({ state: 'hidden' })
      await add.click()
      await form.locator('#provider-timeout').fill('200')
      await form.getByRole('button', { name: 'Cancel', exact: true }).click()
      await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Discard', exact: true }).click()
    })
    await check('a provider just added stays open with its status and role buttons', async () => {
      await page.getByRole('button', { name: /^Add provider/ }).click()
      const form = page.getByRole('form', { name: 'Add provider' })
      await form.getByLabel('Name', { exact: true }).fill('New speech')
      // A conversation type starts at the 900 s timeout; a speech type at 120 s, unless a value was typed.
      assert.equal(await form.locator('#provider-timeout').inputValue(), '900')
      await form.getByLabel('Type').selectOption('openai-speech-to-text')
      assert.equal(await form.locator('#provider-timeout').inputValue(), '120')
      await form.getByLabel('Base URL').fill('http://192.168.1.50:9100')
      await form.getByLabel('Model', { exact: true }).fill('parakeet-v3')
      await form.getByRole('button', { name: 'Save provider' }).click()
      await page.getByRole('status').filter({ hasText: 'Provider added.' }).waitFor()
      await page.getByRole('heading', { name: 'New speech', exact: true }).waitFor()
      await page.getByRole('button', { name: 'Set STT default', exact: true }).waitFor()
      assert.equal(await page.getByRole('form', { name: 'Edit provider' }).getByLabel('Name', { exact: true }).inputValue(), 'New speech')
      assert.equal(await railCard(page, 'New speech').getAttribute('class'), 'provider-rail-card selected')
    })
    await check('a role button and the order arrows keep the keyboard focus across their request', async () => {
      const focused = () => page.evaluate(() => document.activeElement?.getAttribute('aria-label') ?? document.activeElement?.textContent)
      await page.getByRole('button', { name: 'Set STT default', exact: true }).focus()
      await page.keyboard.press('Enter')
      await page.getByRole('button', { name: 'Clear STT default', exact: true }).waitFor()
      await page.waitForFunction(() => document.activeElement?.textContent === 'Clear STT default')
      const up = page.getByRole('button', { name: 'Move New speech up', exact: true })
      await up.focus()
      await page.keyboard.press('Enter')
      await page.getByRole('status').filter({ hasText: 'Provider order saved.' }).waitFor()
      await page.waitForFunction(() => document.activeElement !== document.body)
      assert.equal(await focused(), 'Move New speech up')
    })
    assert.deepEqual(state.errors, [])
    await context.close()
  }

  {
    const { context, page, state } = await open()
    await openSettings(page)
    await page.getByRole('button', { name: 'Runtime Context and command limits', exact: true }).click()
    const save = page.getByRole('button', { name: 'Save runtime settings', exact: true })
    // The subagent limits form on the same page has its own Discard changes.
    const discard = save.locator('xpath=..').getByRole('button', { name: 'Discard changes', exact: true })
    const days = page.locator('#settings-device-capture-retention-days')
    await check('runtime settings save only a change, and Discard changes restores the saved values', async () => {
      await days.waitFor()
      assert.equal(await save.isDisabled(), true)
      assert.equal(await discard.isDisabled(), true)
      await page.locator('#settings-foreground-exec-seconds').fill('30')
      assert.equal(await save.isDisabled(), false)
      const field = await page.locator('#settings-foreground-exec-seconds').elementHandle()
      await discard.click()
      await page.waitForFunction(() => document.querySelector('#settings-foreground-exec-seconds')?.value === '900')
      assert.equal(await field.evaluate(element => element.isConnected), true, 'the form stays shown while the saved values are read')
      assert.equal(await save.isDisabled(), true)
      await page.waitForFunction(() => document.activeElement?.id === 'runtime-actions')
      assert.equal(state.writes.length, 0)
    })
    await check('device capture retention is a runtime setting with its range', async () => {
      assert.equal(await days.inputValue(), '7')
      await days.fill('400')
      await save.click()
      await page.getByRole('alert').filter({ hasText: 'from 1 to 365' }).waitFor()
      assert.equal(state.writes.length, 0)
      await days.fill('30')
      await save.click()
      await page.getByRole('status').filter({ hasText: 'Saved. New provider calls' }).waitFor()
      assert.equal(state.writes.at(-1).body.deviceCaptureRetentionDays, 30)
      assert.equal(state.settings.deviceCaptureRetentionDays, 30)
      await page.waitForFunction(() => document.activeElement?.id === 'runtime-actions')
    })
    await check('a section switch asks before it drops a form’s edits, and only then', async () => {
      const section = (name) => page.getByRole('navigation', { name: 'Settings sections' }).getByRole('button', { name })
      const question = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      await section(/^Web Search/).click()
      await page.locator('#web-search-country').selectOption('DE')
      await section(/^Web Search/).click()
      assert.equal(await question.count(), 0, 'reselecting the same section preserves its draft')
      await page.getByRole('button', { name: 'Reload settings', exact: true }).click()
      await page.getByRole('button', { name: 'Confirm discard and reload' }).waitFor()
      await page.keyboard.press('Escape')
      assert.equal(await page.locator('#web-search-country').inputValue(), 'DE')
      await section(/^Storage/).click()
      await question.getByRole('button', { name: 'Keep editing', exact: true }).click()
      assert.equal(await page.locator('#web-search-country').inputValue(), 'DE')
      await section(/^Storage/).click()
      await question.getByRole('button', { name: 'Discard', exact: true }).click()
      await page.locator('#settings-content-title', { hasText: 'Storage' }).waitFor()
      // An editor that was opened and not touched holds nothing: no question.
      await section(/^Rules/).click()
      await page.getByRole('button', { name: 'Add rule', exact: true }).click()
      await page.getByRole('group', { name: 'New rule' }).waitFor()
      await section(/^Storage/).click()
      await page.locator('#settings-content-title', { hasText: 'Storage' }).waitFor()
      assert.equal(await question.count(), 0)
      // The runtime draft is kept across sections, so it is not asked about either.
      await section(/^Runtime/).click()
      await page.locator('#settings-foreground-exec-seconds').fill('31')
      await section(/^Storage/).click()
      await page.locator('#settings-content-title', { hasText: 'Storage' }).waitFor()
      await section(/^Runtime/).click()
      assert.equal(await page.locator('#settings-foreground-exec-seconds').inputValue(), '31')
      await page.getByRole('form', { name: 'Runtime settings' }).getByRole('button', { name: 'Discard changes', exact: true }).click()
    })
    await check('rules name a project scope instead of showing its ID', async () => {
      await page.getByRole('button', { name: 'Rules Tool, shell and path deny rules', exact: true }).click()
      await page.getByRole('heading', { name: /^Project: Harness repo/ }).waitFor()
      await page.getByText('A Global rule applies to every account on this Harness.', { exact: false }).waitFor()
      await page.getByRole('button', { name: 'Add rule', exact: true }).click()
      await page.getByRole('combobox', { name: 'Scope', exact: true }).selectOption('project')
      assert.deepEqual(await page.getByRole('combobox', { name: 'Project', exact: true }).locator('option').allTextContents(), ['Choose a project', 'Harness repo'])
    })
    assert.deepEqual(state.errors, [])
    await context.close()
  }

  {
    const { context, page, state } = await open()
    // The instance Chat default is "Tuned chat" (32,768 tokens); the shell's own status reports 131,072.
    for (const item of state.providers) item.isDefaultChat = item.id === id(2)
    state.outages = [{ providerId: id(4), providerName: 'Whisper', since: '2026-11-10T10:00:00Z', nextAttemptAt: '2026-11-10T10:01:30Z', failedAttempts: 3,
      failure: 'Connection refused', pausedConversationIds: ['c1'] }]
    await page.reload()
    await openSettings(page)
    await check('a provider that is down says so on its card and on its page', async () => {
      await railCard(page, 'Whisper').locator('.status-chip', { hasText: 'not responding' }).waitFor()
      assert.equal(await railCard(page, 'Parakeet').locator('.status-chip').textContent(), 'enabled')
      await railCard(page, 'Whisper').locator('.provider-card-select').click()
      const notice = page.locator('.provider-detail-card').getByRole('status').filter({ hasText: 'Not responding since' })
      await notice.waitFor()
      assert.match(await notice.textContent(), /Connection refused\. Work that needs\s+this provider is paused.*1 of your conversations is waiting/s)
    })
    await check('context headroom is checked against the instance Chat default, as the server does', async () => {
      await page.getByRole('button', { name: 'Runtime Context and command limits', exact: true }).click()
      await page.getByText('of 32,768', { exact: false }).waitFor()
      assert.equal(await page.locator('#settings-reserve-percentage').inputValue(), '12.5')
      await page.locator('#settings-reserve-tokens').fill('40000')
      await page.getByText('Context headroom must be less than the live context maximum of 32,768 tokens.', { exact: true }).waitFor()
    })
    assert.deepEqual(state.errors, [])
    await context.close()
  }

  {
    const { context, page, state } = await open()
    await page.getByRole('banner').getByRole('button', { name: 'Account', exact: true }).click()
    await page.getByRole('button', { name: /^Providers/ }).click()
    const card = page.locator('.provider-auth-card')
    await check('a native configuration can be edited: name, model, timeout and whether it is enabled', async () => {
      const row = card.locator('.provider-list li', { hasText: 'Codex main' })
      await row.getByText('GPT Codex · timeout 2 minutes', { exact: false }).waitFor()
      await row.getByRole('button', { name: 'Edit Codex main', exact: true }).click()
      const editor = card.getByRole('form', { name: 'Edit Codex main' })
      await editor.getByLabel('Name', { exact: true }).fill('Codex deep')
      await editor.locator('select').selectOption('gpt-mini')
      await editor.getByLabel('Timeout (seconds)', { exact: true }).fill('86401')
      assert.equal(await editor.getByRole('button', { name: 'Save configuration' }).isDisabled(), true)
      await editor.getByLabel('Timeout (seconds)', { exact: true }).fill('600')
      await editor.getByLabel('Enabled', { exact: true }).uncheck()
      await whilePending(state, `/api/providers/${id(21)}`, async () => {
        await editor.getByRole('button', { name: 'Save configuration' }).click()
        assert.equal(await editor.getByLabel('Name', { exact: true }).isDisabled(), true)
        assert.equal(await editor.getByRole('button', { name: 'Cancel' }).isDisabled(), true)
      })
      await card.locator('.provider-list li', { hasText: 'Codex deep' }).getByText('gpt-mini · timeout 10 minutes · disabled', { exact: false }).waitFor()
      assert.deepEqual(state.writes.at(-1), { method: 'PUT', path: `/api/providers/${id(21)}`, body: { name: 'Codex deep', type: 'codex', model: 'gpt-mini',
        requestTimeoutSeconds: 600, enabled: false, displayOrder: 0, configuration: {} } })
    })
    await check('a new configuration never submits a model that disappeared on refresh', async () => {
      const form = card.getByRole('form', { name: 'Add a Codex configuration' })
      await form.getByLabel('Model').selectOption('gpt-mini')
      await form.getByLabel('Name').fill('Extra')
      state.models = state.models.filter(model => model.id !== 'gpt-mini')
      await card.getByRole('button', { name: 'Check now' }).click()
      await form.getByRole('alert').filter({ hasText: 'no longer available' }).waitFor()
      const submit = form.getByRole('button', { name: 'Add configuration' })
      assert.equal(await submit.isDisabled(), true)
      assert.equal(await form.getByLabel('Model').inputValue(), 'gpt-mini')
      await form.getByLabel('Model').selectOption('gpt-codex')
      await whilePending(state, '/api/providers', async () => {
        await submit.click()
        assert.equal(await form.getByLabel('Name').isDisabled(), true)
      })
      await card.getByRole('button', { name: 'Edit Extra' }).waitFor()
      await card.getByRole('button', { name: 'Choose default for new chats' }).click()
      assert.equal(await page.evaluate(() => document.activeElement.id), 'personal-provider-default')
      assert.equal(state.personalDefault, null)
      assert.equal(state.writes.at(-1).body.model, 'gpt-codex')
    })
    await check('a configuration removed elsewhere while it is edited leaves the others editable', async () => {
      await card.getByRole('button', { name: 'Edit Extra' }).click()
      await card.getByRole('form', { name: 'Edit Extra' }).getByLabel('Name', { exact: true }).fill('Unsaved')
      state.configurations = state.configurations.filter((item) => item.name !== 'Extra')
      await card.getByRole('button', { name: 'Check now' }).click()
      await card.getByRole('form', { name: 'Edit Extra' }).waitFor({ state: 'detached' })
      assert.equal(await card.getByRole('button', { name: 'Edit Codex deep' }).isEnabled(), true)
    })
    await check('sign-out names retained feedback and provider drafts without showing their contents', async () => {
      const writes = state.writes.length
      const name = card.getByRole('form', { name: 'Add a Codex configuration' }).getByLabel('Name')
      await name.fill('PRIVATE-CONFIG-DRAFT')
      await page.getByRole('banner').getByRole('button', { name: 'Feedback', exact: true }).click()
      const feedback = page.locator('dialog.feedback-dialog')
      await feedback.getByLabel('Your feedback').fill('PRIVATE-FEEDBACK-DRAFT')
      await feedback.getByRole('button', { name: 'Close', exact: true }).click()
      await page.getByRole('button', { name: /^Profile and security/ }).click()
      await page.getByRole('button', { name: 'Sign out', exact: true }).click()
      const confirmation = page.getByRole('dialog', { name: 'Sign out and discard unsaved work?' })
      const warning = await confirmation.innerText()
      assert.match(warning, /Account → Providers/)
      assert.match(warning, /Feedback/)
      assert.doesNotMatch(warning, /PRIVATE-/)
      await confirmation.getByRole('button', { name: 'Stay signed in' }).click()
      await page.getByRole('button', { name: /^Providers/ }).click()
      assert.equal(await name.inputValue(), 'PRIVATE-CONFIG-DRAFT')
      assert.equal(state.writes.length, writes)
    })
    await check('signing in comes before erasing the account on the card', async () => {
      const erase = card.getByRole('button', { name: 'Erase Codex account', exact: true })
      assert.equal(await erase.count(), 0)
      await card.getByText('Remove saved Codex sign-in', { exact: true }).click()
      await erase.waitFor()
      const order = await card.evaluate((element) => {
        const position = (label) => [...element.querySelectorAll('button')].findIndex((button) => button.textContent.trim() === label)
        return [position('Reconnect Codex'), position('Add configuration'), position('Erase account')]
      })
      assert.ok(order[0] >= 0 && order[0] < order[1] && order[1] < order[2], JSON.stringify(order))
    })
    assert.deepEqual(state.errors, [])
    await context.close()
  }

  {
    // One provider for conversations, embeddings and reranking (providers.md#one-provider-for-several-purposes).
    const { context, page, state } = await open()
    const embedding = (extra) => ({ purpose: 'embedding', model: 'embed-large', status: 'ready', detail: null, dimensions: 1024, ...extra })
    const reranking = (extra) => ({ purpose: 'reranking', model: 'score-small', status: 'ready', detail: null, dimensions: null, ...extra })
    const shot = (name) => shoot(page, name)
    await openSettings(page)
    const form = page.getByRole('form', { name: /(Add|Edit) provider/ })
    const uses = form.getByRole('group', { name: 'Use for' })
    const use = (name) => uses.getByRole('checkbox', { name, exact: true })
    const embeddingModel = form.getByLabel('Embedding model', { exact: true }), rerankingModel = form.getByLabel('Reranking model', { exact: true })
    await check('a purpose beside another one gets its own model field, by keyboard too, and at least one purpose is required', async () => {
      await page.getByRole('button', { name: /^Add provider/ }).click()
      await form.getByLabel('Name', { exact: true }).fill('Everything server')
      await form.getByLabel('Base URL').fill('http://192.168.1.50:9200')
      await form.getByLabel('Model', { exact: true }).fill('qwen')
      assert.deepEqual([await use('Conversations').isChecked(), await use('Embeddings').isChecked(), await use('Reranking').isChecked()], [true, false, false])
      assert.deepEqual([await embeddingModel.count(), await rerankingModel.count()], [0, 0])
      await shot('one-purpose')
      await use('Conversations').press('Space')
      await form.getByRole('button', { name: 'Save provider' }).click()
      await uses.getByText('Choose at least one.', { exact: true }).waitFor()
      await page.waitForFunction(() => document.activeElement?.id === 'provider-configuration-useFor')
      assert.equal(state.writes.length, 0)
      await use('Embeddings').check()
      assert.equal(await embeddingModel.count(), 0)
      await use('Conversations').check()
      assert.equal(await embeddingModel.inputValue(), '')
      await shot('two-purposes')
      await use('Reranking').check()
      assert.equal(await rerankingModel.count(), 1)
    })
    await check('Discover models fills every model field, and an empty one stays the main model', async () => {
      await form.getByRole('button', { name: 'Discover models' }).click()
      await form.getByText('Connection verified.').waitFor()
      assert.deepEqual(await embeddingModel.locator('option').allTextContents(), ['Same as Model', 'qwen', 'embed-large', 'score-small'])
      assert.equal(await embeddingModel.inputValue(), '')
      await embeddingModel.selectOption('embed-large')
      await rerankingModel.selectOption('score-small')
      await shot('three-purposes')
      state.purposes = [embedding(), reranking({ status: 'refused', detail: 'The server has no /v1/rerank route, or does not know the model “score-small” (HTTP 404).' })]
      await form.getByRole('button', { name: 'Save provider' }).click()
      await page.getByRole('status').filter({ hasText: 'Provider added.' }).waitFor()
      assert.deepEqual(state.writes.find((write) => write.path === '/api/providers').body.configuration, { baseUrl: 'http://192.168.1.50:9200',
        useFor: ['conversations', 'embeddings', 'reranking'], embeddingModel: 'embed-large', rerankingModel: 'score-small', thinkingTopLevel: false })
    })
    await check('live status says which purposes work, the dimensions found and why one does not', async () => {
      const status = page.locator('.provider-live-status')
      await status.getByText('Embeddings: 1,024 dimensions, found automatically', { exact: true }).waitFor()
      await status.getByText('Reranking does not work.', { exact: true }).waitFor()
      await status.getByText(/has no \/v1\/rerank route/).waitFor()
      await shot('three-purposes-status')
    })
    await check('one provider takes the conversation, embedding and reranking roles, and a refused embedding default says why', async () => {
      state.embeddingRefusal = 'This provider was not made the default for embeddings. The server could not be reached.'
      await page.getByRole('button', { name: 'Set embedding default', exact: true }).click()
      await page.getByRole('alert').filter({ hasText: 'The server could not be reached.' }).waitFor()
      state.embeddingRefusal = null
      await page.getByRole('button', { name: 'Set embedding default', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Default embedding provider saved.' }).waitFor()
      await page.getByRole('button', { name: 'Set reranking default', exact: true }).click()
      await page.getByRole('status').filter({ hasText: 'Default reranking provider saved.' }).waitFor()
      await form.getByRole('button', { name: 'Cancel', exact: true }).click()
      const roles = page.getByRole('region', { name: 'Default providers' })
      const chosen = (label) => roles.getByLabel(label, { exact: true }).locator('option:checked').textContent()
      assert.equal(await chosen('Embeddings (memory search)'), 'Everything server · embed-large')
      assert.equal(await chosen('Reranking (active memory, memory search)'), 'Everything server · score-small')
    })
    await check('saving an edit reports a purpose the server refuses, and another model behind the same name is explained', async () => {
      const card = railCard(page, 'Everything server')
      await card.locator('.provider-card-select').click()
      assert.equal(await embeddingModel.inputValue(), 'embed-large')
      await rerankingModel.fill('')
      await form.getByRole('button', { name: 'Save provider' }).click()
      await page.getByRole('alert').filter({ hasText: '“Everything server” is saved. Reranking does not work. The server has no /v1/rerank route' }).waitFor()
      assert.equal('rerankingModel' in state.writes.at(-1).body.configuration, false)
      state.purposes = [embedding({ dimensions: 768 }), reranking()]
      await card.locator('.provider-card-select').click()
      await page.locator('.provider-live-status').getByText('Reranking: works', { exact: true }).waitFor()
      await page.getByRole('note').filter({ hasText: 'Another embedding model answers under the same settings (1,024 dimensions before, 768 now).' }).waitFor()
      await shot('embedding-model-changed')
    })
    assert.deepEqual(state.errors, [])
    await context.close()
  }

  {
    // No provider chosen for new conversations: Chat's hint leads to Account → Providers itself, and a default chosen
    // there reaches the system status and the provider pickers without a return to Chat or a reload.
    const { context, page, state } = await open()
    state.noChatProvider = true
    for (const item of state.providers) item.isDefaultChat = false
    await page.reload()
    await check('the first-run hint opens Account → Providers, and a default chosen there reaches the rest of the page', async () => {
      const content = page.locator('.workspace-content')
      await content.getByRole('heading', { name: 'Choose a provider for new conversations', exact: true }).waitFor()
      await content.getByRole('button', { name: 'Open Account', exact: true }).click()
      await page.getByRole('heading', { name: 'Default for new chats', exact: true }).waitFor()
      const summary = page.locator('.system-status summary')
      assert.match(await summary.innerText(), /No provider/)
      const listReads = state.reads.filter((path) => path === '/api/providers').length
      const picker = page.locator('section[aria-labelledby="account-default-chat-title"] select')
      state.rejectDefault = true
      await picker.selectOption(id(21))
      await page.getByRole('alert').filter({ hasText: 'Preference service unavailable.' }).waitFor()
      assert.equal(await picker.inputValue(), '')
      assert.equal(await picker.isEnabled(), true)
      assert.equal(state.personalDefault, null)
      state.rejectDefault = false
      await whilePending(state, `/api/providers/default-chat/${id(21)}`, async () => {
        await picker.selectOption(id(21))
        assert.equal(await picker.isDisabled(), true)
        assert.equal(await picker.inputValue(), id(21))
      })
      await page.waitForFunction(() => !/No provider/.test(document.querySelector('.system-status summary')?.textContent ?? ''))
      assert.equal(await page.getByText('Choose a default provider below to start new conversations.').count(), 0)
      assert.equal(await picker.inputValue(), id(21))
      assert.ok(state.reads.filter((path) => path === '/api/providers').length > listReads, 'the visible provider list is read again')
      assert.deepEqual(state.writes.at(-1), { method: 'PUT', path: `/api/providers/default-chat/${id(21)}`, body: null })
    })
    assert.deepEqual(state.errors, [])
    await context.close()
  }

  {
    const { context, page, state } = await open({ viewport: { width: 390, height: 844 } })
    await check('the provider views fit a phone-width viewport without horizontal scrolling', async () => {
      await page.locator('header button', { hasText: 'Chat' }).first().click()
      await page.getByRole('menuitem', { name: 'Settings' }).or(page.getByRole('button', { name: 'Settings', exact: true })).last().click()
      await page.getByRole('heading', { name: 'Default providers' }).waitFor()
      await page.getByRole('button', { name: 'Add provider', exact: true }).waitFor()
      const fits = () => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)
      assert.equal(await fits(), true)
      // One picker per row, so a provider's name and model are readable.
      const columns = await page.locator('.provider-roles-list li').evaluateAll((items) => new Set(items.map((item) => Math.round(item.getBoundingClientRect().left))).size)
      assert.equal(columns, 1)
      await page.getByRole('button', { name: 'Settings', exact: true }).last().click()
      await page.getByRole('button', { name: 'Jump to providers, channels and MCP servers' }).click()
      assert.equal(await page.evaluate(() => document.activeElement.closest('nav')?.getAttribute('aria-label')), 'Settings registries')
      await railCard(page, 'Tuned chat').waitFor()
      await railCard(page, 'Tuned chat').locator('.provider-card-select').click()
      await page.getByRole('form', { name: 'Edit provider' }).waitFor()
      assert.equal(await fits(), true)
      // Three purposes, whose names and models stay readable and in reach of a finger.
      for (const name of ['Embeddings', 'Reranking']) await page.getByRole('checkbox', { name, exact: true }).check()
      await page.getByLabel('Reranking model', { exact: true }).waitFor()
      assert.equal(await fits(), true)
      await shoot(page, 'phone-three-purposes')
    })
    assert.deepEqual(state.errors, [])
    await context.close()
  }
} catch (error) {
  failures.push(error.stack ?? String(error))
} finally {
  await browser?.close()
  await server?.close()
  await app.dispose()
}
for (const name of checks) console.log('ok - ' + name)
for (const failure of failures) console.error('not ok - ' + failure)
console.log(`${checks.length} passed, ${failures.length} failed`)
if (failures.length > 0) process.exitCode = 1
