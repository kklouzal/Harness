// Render the production App with isolated HTTP fixtures; never contact a provider.
import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { companionFixtureBody } from './companion-test-fixture.mjs'
import { attentionPage } from './attention-test-fixture.mjs'
import { conversationList } from './conversation-list-fixture.mjs'
import { fixtureStorageKey, installSessionRoutes } from './session-test-fixture.mjs'
import { COMPOSER_SESSION_KEY } from '../web/src/composerSession.ts'
import { webAppBuild } from './web-build-fixture.mjs'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const app = await webAppBuild('harness-provider-telemetry-'), { output } = app
const failures = [], checks = []
let browser, server
try {
  await app.build()
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const page = await browser.newPage({ viewport: { width: 1400, height: 1000 }, locale: 'en-US' })
  page.setDefaultTimeout(15000)
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const errors = []
  page.on('pageerror', error => errors.push(error.message))
  const agentId = '11111111-1111-4111-8111-111111111111'
  const conversationId = '22222222-2222-4222-8222-222222222222'
  const stamp = '2026-10-06T00:00:00Z'
  const emptyMetrics = {
    inputTokens: null, cachedInputTokens: null, outputTokens: null,
    timeToFirstTokenMilliseconds: null, queueTimeMilliseconds: null,
    inputProcessingMilliseconds: null, generationMilliseconds: null,
    meanInterTokenLatencyMilliseconds: null, inputTokensPerSecond: null,
    outputTokensPerSecond: null, overallOutputTokensPerSecond: null,
  }
  let metrics = { ...emptyMetrics, timeToFirstTokenMilliseconds: 10, outputTokensPerSecond: 19 }
  let malformedRestMetrics = false
  let runStatus = 'succeeded'
  let mcpServers = []
  let cancellationCount = 0
  let turnCount = 0
  let acceptedRun = null
  let maintenanceFailures
  let maintenanceDismissCount = 0
  let execJobs = []
  let jobCancellationCount = 0
  let jobSettlementCount = 0
  let failJobRefresh = false
  let jobOutputAvailability = {}
  let indexRecoveryCount = 0
  let failIndexRefresh = false
  let indexStatus = { pending: 0, running: 0, retrying: 0, quarantined: 1, maxAttempts: 8,
    failures: [{ sourceMessageId: '44444444-4444-4444-8444-444444444444', attempts: 8, historicalAttempts: 7048,
      failureKind: 'permanent', errorCode: 'context_exceeded', error: 'Embedding input exceeded served context.', updatedAt: stamp }] }
  const run = () => ({
    id: 'run-a', ownerUserId: 'fixture-user', conversationId,
    status: runStatus, createdAt: stamp, startedAt: stamp, completedAt: runStatus === 'running' ? null : stamp,
    error: null, promptTokens: 100000, completionTokens: 90000, totalTokens: 190000,
    cachedPromptTokens: 50000, cacheWritePromptTokens: null, providerMetrics: metrics,
    providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model',
    providerReasoningEffort: null,
  })
  const currentRuns = () => acceptedRun ? [run(), acceptedRun] : [run()]
  const messages = [{ id: 'message-a', conversationId, runId: 'run-a', runSequence: 0,
    role: 'assistant', content: 'Completed fixture work.', createdAt: stamp }]
  const settings = {
    reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120,
    backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 4,
    archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000,
    compactionEnableThinking: false, taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50,
    compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true,
    revision: 7,
  }
  await page.route('**/*', async route => {
    const request = route.request(), url = new URL(request.url()), pathname = url.pathname
    if (url.origin !== origin) { errors.push('Unexpected external request'); return route.abort() }
    if (!pathname.startsWith('/api/')) return route.continue()
    if (pathname === '/api/agents') return route.fulfill({ json: [{ id: agentId, ownerUserId: 'fixture-user', name: 'Fixture agent', systemPrompt: '' }] })
    if (pathname === '/api/projects') return route.fulfill({ json: [] })
    if (pathname === '/api/conversations') return route.fulfill({ json: conversationList(url, [{
      id: conversationId, ownerUserId: 'fixture-user', agentId, title: 'Fixture conversation',
      providerId: 'provider-a', providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null,
      projectId: null,
      parentConversationId: null,
    }]) })
    if (pathname === `/api/conversations/${conversationId}/events`) return route.fulfill({ contentType: 'text/event-stream', body:
      'event: conversation-state\ndata: ' + JSON.stringify({ conversationId, agentId, messages,
        runs: currentRuns(), reasoningMessages: [], toolExecutions: [], execJobs,
        interactiveSessions: [], compactions: [], taskLedger: null, maintenanceFailures }) + '\n\n' })
    if (pathname === `/api/conversations/${conversationId}/exec-jobs`) return route.fulfill({ json: execJobs })
    if (pathname === `/api/conversations/${conversationId}/exec-jobs/job-fixture/cancel`) {
      assert.equal(request.method(), 'POST')
      jobCancellationCount++
      const previous = execJobs[0]
      execJobs = [{ ...previous, status: 'cancelled', completedAt: stamp,
        scheduling: { ...previous.scheduling, state: 'terminal', readiness: 'terminal', waitingReason: null,
          capacity: { ...previous.scheduling.capacity, queued: 0 } } }]
      return route.fulfill({ json: { ...execJobs[0], scheduling: { ...execJobs[0].scheduling,
        capacity: { ...execJobs[0].scheduling.capacity, queued: -1 } } } })
    }
    if (pathname === `/api/conversations/${conversationId}/exec-jobs/job-fixture/settle`) {
      assert.equal(request.method(), 'POST')
      jobSettlementCount++
      failJobRefresh = true
      execJobs = execJobs.map(job => ({ ...job, scheduling: { ...job.scheduling, leaseHeld: false, settlement: 'confirmed' } }))
      return route.fulfill({ json: { jobId: 'job-fixture', settlementConfirmed: true } })
    }
    if (pathname === `/api/conversations/${conversationId}/exec-jobs/job-fixture` && failJobRefresh)
      return route.fulfill({ status: 503, json: { error: 'Controlled process state refresh failure' } })
    if (pathname === `/api/conversations/${conversationId}/exec-jobs/job-fixture`) return route.fulfill({ json: {
      ...execJobs[0], stdoutTail: '', stderrTail: '', stdoutTruncated: false, stderrTruncated: false,
      ...jobOutputAvailability,
    } })
    if (pathname === `/api/agents/${agentId}/memory-index/retry`) {
      assert.equal(request.method(), 'POST')
      assert.deepEqual(request.postDataJSON(), { sourceMessageIds: ['44444444-4444-4444-8444-444444444444'] })
      indexRecoveryCount++
      failIndexRefresh = true
      indexStatus = { ...indexStatus, pending: 1, quarantined: 0, failures: [] }
      return route.fulfill({ json: { retried: 1 } })
    }
    if (pathname === `/api/agents/${agentId}/memory-index`) return failIndexRefresh
      ? route.fulfill({ status: 503, json: { error: 'Controlled index refresh failure' } })
      : route.fulfill({ json: indexStatus })
    if (pathname === `/api/agents/${agentId}/memory-wiki/maintenance`) return route.fulfill({ status: 503, json: { error: 'Wiki curation is separate from the index fixture.' } })
    if (pathname === `/api/agents/${agentId}/memory-wiki/edits`) return route.fulfill({ json: { edits: [] } })
    if (pathname === `/api/agents/${agentId}/memory-wiki/history`) return route.fulfill({ json: { entries: [], nextCursor: null, retentionDays: 30, withdrawnRetentionDays: 7 } })
    if (pathname === `/api/agents/${agentId}/memory-wiki/changes`) return route.fulfill({ json: { changes: [] } })
    if (pathname === `/api/agents/${agentId}/memory-wiki/directory`) return route.fulfill({ json: { pages: [], hasMore: false, nextCursor: null } })
    // Whole histories: every window reaches the first run.
    if (pathname === `/api/conversations/${conversationId}/history-window`) return route.fulfill({ json: { fromRunId: null } })
    if (pathname === `/api/conversations/${conversationId}/messages`) return route.fulfill({ json: messages })
    if (pathname === `/api/conversations/${conversationId}/runs`) return route.fulfill({ json: malformedRestMetrics ? [{
      ...run(), providerMetrics: {
        ...emptyMetrics, inputTokens: 100, cachedInputTokens: 20, outputTokens: 40,
        inputProcessingMilliseconds: 400, generationMilliseconds: 2000,
        derivedInputTokensPerSecond: 999, derivedOutputTokensPerSecond: 20,
      },
    }] : currentRuns() })
    if (pathname === `/api/conversations/${conversationId}/turns`) {
      assert.equal(request.method(), 'POST')
      turnCount++
      const message = { id: 'message-accepted', conversationId, runId: null, runSequence: null,
        role: 'user', content: request.postDataJSON().content, createdAt: '2026-10-06T00:00:01Z' }
      messages.push(message)
      acceptedRun = { ...run(), id: 'run-b', status: 'queued', createdAt: '2026-10-06T00:00:01Z',
        startedAt: null, completedAt: null, promptTokens: null, completionTokens: null,
        totalTokens: null, cachedPromptTokens: null, providerMetrics: null }
      return route.fulfill({ json: { message, run: { ...acceptedRun,
        providerMetrics: { ...emptyMetrics, outputTokens: 40, generationMilliseconds: 2000,
          derivedOutputTokensPerSecond: 999 } } } })
    }
    if (pathname === '/api/runs/run-a/cancel') {
      assert.equal(request.method(), 'POST')
      cancellationCount++
      return route.fulfill({ json: { ...run(), status: 'cancelled', completedAt: stamp,
        providerMetrics: { ...emptyMetrics, outputTokens: 40, generationMilliseconds: 2000,
          derivedOutputTokensPerSecond: 999 } } })
    }
    if (pathname === `/api/conversations/${conversationId}/execution-scopes`) return route.fulfill({ json: {
      selectionRequired: false, scopes: [{ resumeRunId: '50000000-0000-4000-8000-000000000001', createdAt: stamp, kind: 'ordinary' }],
    } })
    if (pathname === '/api/providers/provider-a/models') return route.fulfill({ json: {
      providerId: 'provider-a', providerType: 'tensorfold', availability: 'available', error: null,
      models: [{ id: 'fixture-model', name: null, displayName: null, description: null,
        contextMaximum: 262144, supportedReasoningEfforts: null, defaultReasoningEffort: null,
        inputModalities: ['text'], isDefault: true }],
    } })
    if (pathname === `/api/conversations/${conversationId}/context-estimate`) return route.fulfill({ json: {
      contextMaximum: 262144, promptTokens: 100, currentPromptTokens: 100,
      candidateMessageTokens: 0, availableTokens: 262044,
    } })
    if (pathname === `/api/conversations/${conversationId}/compactions`) return route.fulfill({ json: [] })
    if (['reasoning-messages', 'tool-executions', 'exec-jobs', 'attachments'].some(endpoint => pathname === `/api/conversations/${conversationId}/${endpoint}`)) return route.fulfill({ json: [] })
    if (pathname === '/api/settings') return route.fulfill({ json: settings })
    if (pathname === '/api/provider/status') return route.fulfill({ json: {
      provider: 'Fixture', model: 'fixture-model', status: 'reachable', contextMaximum: 262144,
      contextCapabilityStatus: 'available', compatibilityStatus: 'compatible',
      reservedCompletionTokens: 4096, exactPromptCountingStatus: 'not_probed',
    } })
    if (pathname === '/api/health/live') return route.fulfill({ json: { status: 'live' } })
    if (pathname === '/api/health/ready') return route.fulfill({ json: { status: 'ready', database: 'ready' } })
    if (pathname === '/api/me') return route.fulfill({ json: { id: 'fixture-user', displayName: 'Fixture user' } })
    if (pathname === '/api/admin/providers') return route.fulfill({ json: { providers: [], unavailableDefaultRoles: [] } })
    if (['/api/providers', '/api/provider-plugins', '/api/channel-plugins', '/api/channel-accounts', '/api/channel-bindings'].includes(pathname)) return route.fulfill({ json: [] })
    if (pathname === '/api/push/configuration') return route.fulfill({ json: { available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true } })
    if (pathname === '/api/notifications/state/v2') return route.fulfill({ json: attentionPage(url) })
    if (pathname === '/api/notifications/events/v2') return route.fulfill({ contentType: 'text/event-stream', body: ': isolated fixture\n\n' })
    if (pathname === '/api/https') return route.fulfill({ json: { supported: false, configured: false, state: 'unavailable', hostname: null } })
    if (pathname === '/api/storage') return route.fulfill({ status: 503, json: { error: 'Storage is outside this isolated fixture.' } })
    if (pathname === '/api/skills/settings') return route.fulfill({ json: { mode: 'disabled' } })
    // The conversation header's MCP control reads the selection.
    if (/^\/api\/conversations\/[^/]+\/mcp$/.test(pathname) && request.method() === 'GET')
      return route.fulfill({ json: { readOnly: false, servers: mcpServers, totals: { enabledTools: 0, tokenEstimate: 0 } } })
    if (/^\/api\/conversations\/[^/]+\/maintenance-failures\/[^/]+\/conversation$/.test(pathname) && request.method() === 'DELETE') {
      maintenanceDismissCount++
      maintenanceFailures = maintenanceFailures.filter(row => row.kind !== 'conversation')
      return route.fulfill({ status: 204, body: '' })
    }
    // The conversation header's node control, for a Harness with no devices.
    const companion = companionFixtureBody(pathname, request.method())
    if (companion) return route.fulfill({ json: companion })
    errors.push('Unexpected API request: ' + request.method() + ' ' + pathname)
    return route.fulfill({ status: 404, json: { error: 'Unexpected fixture route' } })
  })
  await installSessionRoutes(page)
  // No conversation here waits on a timer (pendingWake.ts).
  await page.route('**/api/conversations/*/pending-wake', (route) => route.fulfill({ json: { wake: null } }))
  const label = page.locator('.provider-metrics-status')
  const reload = async expected => {
    await page.goto(origin, { waitUntil: 'domcontentloaded' })
    await page.waitForFunction(expected => document.querySelector('.provider-metrics-status')?.textContent === expected, expected)
    assert.equal(await label.textContent(), expected)
  }
  await reload('output 19 tok/s')
  checks.push('The production App accepts an older metrics DTO with no client/derived fields')

  metrics = { ...emptyMetrics, clientTimeToFirstTokenMilliseconds: 0 }
  await reload('TTFT 0 ms')
  checks.push('Client-only telemetry renders when every older native field is null')

  metrics = { ...emptyMetrics, inputTokens: 100, cachedInputTokens: 20, outputTokens: 40,
    timeToFirstTokenMilliseconds: 10, clientTimeToFirstTokenMilliseconds: 25,
    inputProcessingMilliseconds: 400, generationMilliseconds: 2000,
    inputTokensPerSecond: 17, outputTokensPerSecond: 19,
    derivedInputTokensPerSecond: 200, derivedOutputTokensPerSecond: 20 }
  await reload('input 100 tokens · cached 20 tokens · output 40 tokens · TTFT 25 ms · input 400 ms · generation 2 s · input 17 tok/s · output 19 tok/s · input phase average 200 tok/s · output phase average 20 tok/s')
  assert.doesNotMatch(await label.textContent(), /100,000|50,000|90,000/)
  assert.match(await label.getAttribute('title'), /request dispatch.*first meaningful text, reasoning, or tool-call output/)
  assert.match(await label.getAttribute('title'), /same call.*excludes cached tokens/)
  checks.push('Same-call counts and native/client/derived metrics render independently of conflicting run totals')

  metrics = { ...emptyMetrics, inputTokens: 100, cachedInputTokens: 20, outputTokens: 40,
    inputProcessingMilliseconds: 35.5, generationMilliseconds: 230.7,
    derivedInputTokensPerSecond: 80000 / 35.5, derivedOutputTokensPerSecond: 40000 / 230.7 }
  await reload('input 100 tokens · cached 20 tokens · output 40 tokens · input 36 ms · generation 231 ms · input phase average 2,253.5 tok/s · output phase average 173.4 tok/s')
  checks.push('Fractional phase durations and serialized double rates survive the actual App boundary and rendering')

  metrics = { ...emptyMetrics, inputTokens: 0, cachedInputTokens: 0, outputTokens: 0,
    clientTimeToFirstTokenMilliseconds: 0, inputProcessingMilliseconds: 1, generationMilliseconds: 1,
    derivedInputTokensPerSecond: 0, derivedOutputTokensPerSecond: 0 }
  await reload('input 0 tokens · cached 0 tokens · output 0 tokens · TTFT 0 ms · input 1 ms · generation 1 ms · input phase average 0 tok/s · output phase average 0 tok/s')
  checks.push('Valid zero counts, client duration, and derived rates remain visible')

  metrics = { ...emptyMetrics, outputTokensPerSecond: 19, clientTimeToFirstTokenMilliseconds: null,
    derivedInputTokensPerSecond: null, derivedOutputTokensPerSecond: null }
  await reload('output 19 tok/s')
  checks.push('Explicit null optional metrics are omitted without inventing zero or deriving from run totals')

  // Usage and the conversation controls can be put away for room to chat, each remembered on its own.
  metrics = { ...emptyMetrics, inputTokens: 100, cachedInputTokens: 20, outputTokens: 40, inputProcessingMilliseconds: 400, generationMilliseconds: 2000 }
  const usageText = 'input 100 tokens · cached 20 tokens · output 40 tokens · input 400 ms · generation 2 s'
  await reload(usageText)
  const usage = page.getByRole('button', { name: 'Usage', exact: true }).and(page.locator('.usage-toggle'))
  const cache = page.locator('.cache-status'), status = page.locator('.composer-status-text')
  assert.equal(await usage.getAttribute('aria-expanded'), 'true')
  assert.match(await cache.textContent(), /Prompt cache · 50,000 cached tokens/)
  await usage.click()
  assert.deepEqual([await label.count(), await cache.count(), await usage.getAttribute('aria-expanded')], [0, 0, 'false'])
  assert.match(await status.textContent(), /^Ready · /)
  await page.reload({ waitUntil: 'domcontentloaded' })
  await usage.waitFor()
  assert.deepEqual([await label.count(), await cache.count()], [0, 0])
  // A refused message says why on the status line, so that line is then shown whole.
  const refusal = 'The fixture refuses this message, and says why at such length that one line cannot hold it. '.repeat(3).trim()
  const refuse = route => route.fulfill({ status: 409, json: { error: refusal } })
  await page.route(`**/api/conversations/${conversationId}/turns`, refuse)
  await page.locator('#message').fill('A refused message')
  await page.getByRole('button', { name: 'Send', exact: true }).click()
  await status.filter({ hasText: refusal }).waitFor()
  assert.equal(await status.evaluate(element => element.scrollWidth <= element.clientWidth && getComputedStyle(element).whiteSpace !== 'nowrap'), true)
  await page.unroute(`**/api/conversations/${conversationId}/turns`, refuse)
  await page.getByRole('button', { name: 'Delete queued turn 1' }).click()
  await page.getByRole('button', { name: 'Delete message' }).click()
  await usage.click()
  assert.equal(await label.textContent(), usageText)
  checks.push('The usage hides and shows on request, stays as chosen after a reload, and never takes the reason of a refused message with it')

  runStatus = 'running'
  await reload(usageText)
  const controls = page.getByRole('button', { name: 'Conversation controls' })
  const header = page.locator('[data-view="chat"] .workspace-content > .workspace-header')
  const stop = page.getByRole('button', { name: 'Stop', exact: true })
  // Nothing in the header covers anything else or leaves it.
  const headerFits = () => header.evaluate(element => {
    const outer = element.getBoundingClientRect()
    const boxes = [...element.querySelectorAll('h2, button, select')].map(item => [item.id || item.className, item.getBoundingClientRect()]).filter(([, box]) => box.width > 1)
    return boxes.flatMap(([name, a], index) => [
      ...(a.left < outer.left - 1 || a.right > outer.right + 1 || a.top < outer.top - 1 || a.bottom > outer.bottom + 1 ? [`${name} leaves the header`] : []),
      ...boxes.slice(index + 1).filter(([, b]) => a.left < b.right - 1 && b.left < a.right - 1 && a.top < b.bottom - 1 && b.top < a.bottom - 1).map(([other]) => `${name} covers ${other}`),
    ])
  })
  for (const [width, height] of [[1700, 900], [1100, 800], [800, 900], [721, 900], [390, 844], [320, 700], [390, 420], [320, 420], [800, 390], [1100, 500], [1700, 600]]) {
    await page.setViewportSize({ width, height })
    const size = `${width}x${height}`
    await page.waitForFunction(short => document.documentElement.hasAttribute('data-viewport-short') === short, height <= 620)
    assert.equal(await controls.getAttribute('aria-expanded'), 'true')
    assert.deepEqual(await headerFits(), [], `open at ${size}`)
    const open = await header.evaluate(element => element.offsetHeight)
    await controls.click()
    assert.deepEqual([await controls.getAttribute('aria-expanded'), await stop.isVisible()], ['false', true], size)
    assert.ok(await header.locator('h2').evaluate(element => element.clientWidth) >= 32, `the title keeps room, put away at ${size}`)
    assert.equal(await page.locator('.conversation-selection-field, .conversation-settings-toggle, .conversation-mcp-button, .selection-locked').filter({ visible: true }).count(), 0, size)
    assert.deepEqual(await headerFits(), [], `put away at ${size}`)
    const height2 = await header.evaluate(element => element.offsetHeight)
    assert.ok(height2 <= 48 && height2 <= open, `one row at ${size}: ${height2} of ${open}`)
    assert.equal(await controls.evaluate(element => element === document.activeElement), true, 'the button keeps the focus')
    await controls.click()
  }
  await controls.click()
  // The MCP control stays in that row while a server needs attention, and leaves the title and Stop their room.
  mcpServers = [{ serverId: '55555555-5555-4555-8555-555555555555', name: 'linear', status: 'sign_in_required', lastError: null, enabled: true,
    capabilities: null, offerPrompts: false, credentialMode: 'shared', ownCredential: null, ownCredentialKind: null, tools: [] }]
  await page.reload({ waitUntil: 'domcontentloaded' })
  const mcp = page.getByRole('button', { name: /^MCP .*Sign-in required$/ })
  await mcp.waitFor()
  for (const [width, height] of [[1100, 800], [800, 900], [390, 844], [320, 700], [390, 420], [320, 420]]) {
    await page.setViewportSize({ width, height })
    const size = `with an MCP server that needs attention at ${width}x${height}`
    await page.waitForFunction(short => document.documentElement.hasAttribute('data-viewport-short') === short, height <= 620)
    assert.deepEqual(await headerFits(), [], size)
    for (const button of [mcp, stop]) assert.equal(await button.evaluate(element => element.scrollWidth <= element.clientWidth), true, `${size}: ${await button.textContent()} fits its button`)
  }
  mcpServers = []
  // A channel's conversation still says that typing there does not post to the channel.
  const channelRoute = route => route.fulfill({ json: { conversations: [{ conversationId, bindingId: '66666666-6666-4666-8666-666666666666',
    bindingName: 'general', channelType: 'cloak', channelMode: 'text', kind: 'channel' }] } })
  await page.route('**/api/channel-bindings/conversations', channelRoute)
  await page.setViewportSize({ width: 390, height: 844 })
  await page.reload({ waitUntil: 'domcontentloaded' })
  const note = page.getByText('What you type here is answered only here, not in the channel.')
  for (const [width, height] of [[390, 844], [800, 900], [1400, 1000]]) {
    await page.setViewportSize({ width, height })
    await note.waitFor()
    assert.deepEqual([await controls.getAttribute('aria-expanded'), await headerFits()], ['false', []], `with a channel's note at ${width}x${height}`)
  }
  await page.unroute('**/api/channel-bindings/conversations', channelRoute)
  await page.reload({ waitUntil: 'domcontentloaded' })
  await label.waitFor()
  assert.deepEqual([await controls.getAttribute('aria-expanded'), await page.locator('#conversation-model').isVisible(), await stop.isVisible()], ['false', false, true])
  // Beside Stop the pickers stand in the header's one row where they fit; in a narrower pane one button opens them.
  await controls.click()
  await page.locator('.conversation-settings-toggle').waitFor()
  assert.equal(await page.locator('#conversation-model').isVisible(), false)
  await page.setViewportSize({ width: 2560, height: 1000 })
  await page.locator('#conversation-model').waitFor()
  await page.setViewportSize({ width: 1400, height: 1000 })
  runStatus = 'succeeded'
  checks.push('The conversation controls go away and come back at every width without covering Stop, and stay as chosen after a reload')

  malformedRestMetrics = true
  metrics = null
  await page.goto(origin, { waitUntil: 'domcontentloaded' })
  await page.getByRole('alert').filter({ hasText: 'Provider call metrics are invalid.' }).waitFor()
  assert.equal(await label.count(), 0)
  checks.push('Malformed REST call metrics surface a load error and never render a fraudulent rate')

  malformedRestMetrics = false
  metrics = { ...emptyMetrics, outputTokensPerSecond: 19 }
  runStatus = 'running'
  await reload('output 19 tok/s')
  await page.getByRole('button', { name: 'Stop', exact: true }).click()
  await page.getByRole('alert').filter({ hasText: 'Cancellation accepted, but returned provider metrics are invalid; awaiting refreshed run state.' }).waitFor()
  assert.equal(cancellationCount, 1)
  assert.equal(await label.textContent(), 'output 19 tok/s')
  runStatus = 'cancelled'
  await reload('output 19 tok/s')
  assert.equal(await page.getByRole('button', { name: 'Stop', exact: true }).count(), 0)
  assert.equal(cancellationCount, 1)
  checks.push('Accepted cancellation with invalid metrics reports acknowledgement, waits for refreshed state, and sends exactly one POST')

  const acceptedContent = 'Accepted telemetry fixture turn'
  await page.locator('#message').fill(acceptedContent)
  await page.getByRole('button', { name: 'Send', exact: true }).click()
  await page.getByRole('alert').filter({ hasText: 'Turn accepted, but returned provider metrics are invalid; awaiting refreshed run state.' }).waitFor()
  assert.equal(turnCount, 1)
  assert.equal(await page.locator('.messages').getByText(acceptedContent, { exact: true }).count(), 1)
  assert.doesNotMatch((await label.allTextContents()).join(' '), /999/)
  await page.reload({ waitUntil: 'domcontentloaded' })
  await page.locator('.messages').getByText(acceptedContent, { exact: true }).waitFor()
  assert.equal(turnCount, 1)
  assert.doesNotMatch((await label.allTextContents()).join(' '), /999/)
  checks.push('Accepted turn with invalid nested metrics retains its receipt and sends one POST without replay after reload')

  await page.getByRole('button', { name: 'Help', exact: true }).click()
  const help = page.locator('#tensorfold-launch')
  await help.waitFor({ state: 'visible' })
  assert.match(await help.innerText(), /shared checkpoints keyed by exact token prefixes/)
  assert.match(await help.innerText(), /--max-snapshots.*configure MLX only/)
  assert.match(await help.innerText(), /--checkpoint-slots does not configure the Flash-Next CUDA checkpoint cache/)
  assert.match(await page.locator('#telemetry').innerText(), /decode_tps is optional/)
  assert.match(await page.locator('#telemetry').innerText(), /TTFT is observed by Harness.*first meaningful/)
  assert.match(await page.locator('#telemetry').innerText(), /input and output phase averages are backend-computed/)
  checks.push('Rendered Help separates MLX-only cache controls, CUDA checkpoint limits, and telemetry provenance')

  acceptedRun = null
  runStatus = 'succeeded'
  maintenanceFailures = [{ executionScopeId: 'scope-fixture', kind: 'conversation', state: 'failed', phase: 'measurement',
    providerId: 'provider-a', providerName: 'TensorFold', providerModel: 'fixture-model', failureCount: 18,
    diagnostic: 'Native prompt measurement was rejected; original context was retained.', firstFailedAt: stamp, lastFailedAt: stamp, resolvedAt: null }]
  execJobs = [{ id: 'job-fixture', command: 'python3 -m http.server 8731', status: 'queued', createdAt: stamp,
    startedAt: null, completedAt: null, exitCode: null, error: null, stdoutBytes: 0, stderrBytes: 0, stdoutPath: null, stderrPath: null,
    scheduling: { lane: 'finite', state: 'queued', started: false, serviceReady: null, readiness: 'not_started', waitingReason: 'finite_capacity',
      capacity: { finiteRunning: 2, finiteLimit: 2, serviceRunning: 2, serviceLimit: 2, serviceOutstanding: 2,
        queued: 1, queuedLimit: 64, ownerOutstanding: 5, ownerLimit: 16 } } }]
  await page.goto(origin, { waitUntil: 'domcontentloaded' })
  await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
  await page.getByRole('alert', { name: 'Context maintenance failure' }).waitFor()
  assert.match(await page.getByRole('alert', { name: 'Context maintenance failure' }).innerText(), /18 failures/)
  await page.getByRole('button', { name: /^Runtime \d+ activity items, open inspector$/ }).click()
  const inspector = page.getByRole('complementary', { name: 'Runtime activity' })
  await inspector.getByText(/Queued; not started/).waitFor()
  assert.match(await inspector.innerText(), /2 \/ 2 running/)
  checks.push('Actual App shows pre-summary maintenance failure and honest queued/readiness/capacity metadata')
  await inspector.getByText('stdout tail availability was not reported.', { exact: true }).waitFor()
  assert.equal(await inspector.getByText('No stdout output.', { exact: true }).count(), 0)
  jobOutputAvailability = { stdoutTailAvailable: false, stderrTailAvailable: true,
    stdoutTailError: 'Owned output file could not be read.', stderrTailError: null }
  await page.reload({ waitUntil: 'domcontentloaded' })
  await page.getByRole('button', { name: /^Runtime \d+ activity items, open inspector$/ }).click()
  await inspector.getByRole('alert').filter({ hasText: 'stdout tail unavailable.' }).waitFor()
  assert.equal(await inspector.getByText('No stdout output.', { exact: true }).count(), 0)
  await inspector.getByText('No stderr output.', { exact: true }).waitFor()
  checks.push('Unreadable output tails warn without fabricating empty output; legacy availability stays unknown')
  await inspector.getByRole('button', { name: 'Cancel', exact: true }).click()
  await inspector.getByRole('status').filter({ hasText: 'The cancellation was accepted. The command was not run again.' }).waitFor()
  assert.equal(jobCancellationCount, 1)
  assert.equal(await inspector.getByRole('button', { name: 'Cancel', exact: true }).count(), 0)
  checks.push('Background cancellation retains its acknowledged terminal receipt despite invalid optional metadata and sends one POST')
  maintenanceFailures = maintenanceFailures.map(row => ({ ...row, state: 'resolved', resolvedAt: stamp }))
  await page.reload({ waitUntil: 'domcontentloaded' })
  await page.getByText('Conversation compaction issue resolved', { exact: true }).waitFor()
  assert.equal(await page.getByRole('alert', { name: 'Context maintenance failure' }).count(), 0)
  checks.push('A resolved maintenance episode is visible without remaining an active error')
  await page.getByRole('button', { name: 'Dismiss conversation compaction issue resolved notice', exact: true }).click()
  await page.getByText('Conversation compaction issue resolved', { exact: true }).waitFor({ state: 'detached' })
  assert.equal(maintenanceDismissCount, 1)
  checks.push('Dismiss removes a resolved maintenance notice with one DELETE')
  await page.getByRole('button', { name: 'Memory Wiki', exact: true }).click()
  await page.getByRole('button', { name: /^Memory status/ }).click()
  const index = page.getByRole('region', { name: 'Conversation search index' })
  await index.getByRole('checkbox').first().waitFor()
  assert.match(await index.innerText(), /7,048 in total/)
  await index.getByRole('list', { name: 'Messages that need attention' }).getByRole('checkbox').check()
  await index.getByRole('button', { name: 'Retry selected (1)', exact: true }).click()
  await index.getByRole('status').filter({ hasText: 'Retry scheduled for 1 message' }).waitFor()
  await index.getByRole('alert').filter({ hasText: 'Controlled index refresh failure' }).waitFor()
  assert.equal(indexRecoveryCount, 1)
  assert.match(await index.innerText(), /Indexing runs in the background/)
  failIndexRefresh = false
  await index.getByRole('button', { name: 'Refresh', exact: true }).click()
  await index.getByText('Everything is indexed.', { exact: false }).or(index.getByText(/Indexing continues in the background/)).waitFor()
  assert.equal(indexRecoveryCount, 1)
  checks.push('Scoped index recovery acknowledges its write before a failed refresh, never claims indexing completion or replays POST')
  execJobs = execJobs.map(job => ({ ...job, startedAt: stamp,
    scheduling: { ...job.scheduling, started: true, leaseHeld: true, settlement: 'unconfirmed' } }))
  await page.getByRole('banner').getByRole('button', { name: 'Chat', exact: true }).click()
  await page.reload({ waitUntil: 'domcontentloaded' })
  await page.getByRole('button', { name: /^Runtime \d+ activity items, open inspector$/ }).click()
  const settlementInspector = page.getByRole('complementary', { name: 'Runtime activity' })
  await settlementInspector.getByRole('button', { name: 'Confirm stopped processes', exact: true }).click()
  await settlementInspector.getByRole('status').filter({ hasText: 'Process settlement confirmed' }).waitFor()
  // The panel also reads the settled job again by itself, which fails with an alert of its own.
  await settlementInspector.getByRole('alert').filter({ hasText: /^The processes are confirmed stopped, but .*Controlled process state refresh failure/ }).waitFor()
  assert.equal(jobSettlementCount, 1)
  failJobRefresh = false
  await page.reload({ waitUntil: 'domcontentloaded' })
  await page.getByRole('button', { name: /^Runtime \d+ activity items, open inspector$/ }).click()
  await page.getByRole('complementary', { name: 'Runtime activity' }).getByText('confirmed', { exact: true }).waitFor()
  assert.equal(jobSettlementCount, 1)
  assert.equal(await page.getByRole('button', { name: 'Confirm stopped processes', exact: true }).count(), 0)
  checks.push('Process cleanup acknowledgment survives a failed canonical refresh; reload confirms released lease without command or POST replay')
  await page.evaluate(({ conversationId, composerKey }) => {
    const recovered = JSON.parse('{"version":2,"drafts":{},"queues":{"constructor":[{"id":"orphan-a","content":"Retain first orphan","phase":"failed"}],"__proto__":[{"id":"orphan-b","content":"Retain second orphan","phase":"failed"}]},"conversations":{}}')
    recovered.drafts[conversationId] = 'Preserved sibling draft after recovery'
    sessionStorage.setItem(composerKey, JSON.stringify(recovered))
  }, { conversationId, composerKey: fixtureStorageKey(COMPOSER_SESSION_KEY) })
  await page.reload({ waitUntil: 'domcontentloaded' })
  await page.getByRole('navigation', { name: 'Unsent work in other conversations' }).waitFor()
  assert.equal(await page.locator('#message').inputValue(), 'Preserved sibling draft after recovery')
  assert.equal(await page.getByRole('button', { name: 'Remove orphaned unsent work for Unavailable conversation', exact: true }).count(), 2)
  assert.equal(turnCount, 1)
  checks.push('Prototype-named recovered orphan queues render without losing sibling draft or replaying a turn')
  assert.deepEqual(errors, [])
  console.log(JSON.stringify({ environment: { node: process.version, chromium: browser.version(),
    productionBuild: true, mockedHttp: true }, checks }, null, 2))
} catch (error) { failures.push(error) }
finally {
  try { await browser?.close() } catch (error) { failures.push(error) }
  try { if (server) await new Promise((resolve, reject) => server.httpServer.close(error => error ? reject(error) : resolve())) } catch (error) { failures.push(error) }
  try { await app.dispose() } catch (error) { failures.push(error) }
}
if (failures.length) throw new AggregateError(failures, 'Provider telemetry browser verification failed')
