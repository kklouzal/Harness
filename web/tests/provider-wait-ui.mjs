// Pause on provider outage (docs/providers.md#provider-outages) in the production-built App, in real Chromium, against
// an isolated HTTP/EventSource fixture: a paused run's status row and kept partial output, the System status menu's
// outage list, and the hand-over to resumed live deltas. Never contacts a live service. Run: npm run test:provider-wait.
import assert from 'node:assert/strict'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { isConversationState } from '../src/appState.ts'
import { conversationList } from '../../scripts/conversation-list-fixture.mjs'
import { installFetchEventStreams, installSessionRoutes } from '../../scripts/session-test-fixture.mjs'
import { webAppBuild } from '../../scripts/web-build-fixture.mjs'

const root = fileURLToPath(new URL('../../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const app = await webAppBuild('harness-provider-wait-'), { output } = app
const failures = [], checks = []
let browser, server
try {
  await app.build()
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const page = await browser.newPage({ viewport: { width: 1400, height: 1000 } })
  page.setDefaultTimeout(15000)
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const errors = []
  page.on('pageerror', error => errors.push(error.message))
  await page.addInitScript(installFetchEventStreams)
  await page.addInitScript(() => {
    const sources = []
    window.EventSource = class extends EventTarget {
      static CONNECTING = 0; static OPEN = 1; static CLOSED = 2
      constructor(url) { super(); this.url = url; this.readyState = 1; sources.push(this); queueMicrotask(() => this.onopen?.(new Event('open'))) }
      close() { this.readyState = 2 }
    }
    window.__liveFixture = {
      emit(type, value) { let delivered = 0; for (const source of sources) if (source.readyState === 1 && source.url.includes('/conversations/')) {
        source.dispatchEvent(new MessageEvent(type, { data: JSON.stringify(value) })); delivered++
      } return delivered },
    }
  })

  const owner = 'fixture-user', agentId = '11111111-1111-4111-8111-111111111111'
  const conversationId = '22222222-2222-4222-8222-222222222222'
  const agent = { id: agentId, ownerUserId: owner, name: 'Fixture agent', systemPrompt: '' }
  const conversation = { id: conversationId, ownerUserId: owner, agentId, title: 'Paused fixture', providerId: 'provider-a',
    providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null, projectId: null, parentConversationId: null }
  const provider = { id: 'provider-a', name: 'Fixture provider', type: 'tensorfold', baseUrl: 'http://fixture/v1', model: 'fixture-model',
    requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: { baseUrl: 'http://fixture/v1' },
    isDefaultChat: true, isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false,
    isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false,
    isDefaultSkillLearning: false, credential: { configured: false, kind: 'none', username: null } }
  const settings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600,
    interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000,
    compactionEnableThinking: false,
    taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 }
  const messages = [{ id: 'message-0', conversationId, runId: 'paused-run', runSequence: 0, role: 'user',
    content: 'Question before the outage', createdAt: '2026-11-08T10:00:00Z' }]
  const outageStart = new Date(Date.now() - 135_000).toISOString()
  const nextAttemptAt = new Date(Date.now() + 60_000).toISOString()
  const pausedRun = { id: 'paused-run', ownerUserId: owner, conversationId, status: 'running', createdAt: '2026-11-08T10:00:00Z',
    startedAt: '2026-11-08T10:00:00Z', completedAt: null, error: null, promptTokens: null, completionTokens: null,
    totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null,
    providerId: 'provider-a', providerName: 'Fixture provider', providerModel: 'fixture-model', providerReasoningEffort: null,
    providerWait: { since: outageStart, resuming: false, outageSince: outageStart, nextAttemptAt, failure: 'HTTP 503',
      partialContent: 'Kept partial reply before the outage', partialReasoning: 'Kept reasoning before the outage' } }
  let fixtureRuns = [pausedRun], fixtureOutages = [], outageReads = 0
  const snapshot = () => ({ conversationId, agentId, messages, runs: fixtureRuns, reasoningMessages: [], toolExecutions: [],
    execJobs: [], interactiveSessions: [], compactions: [], taskLedger: null,
    coverage: { messagesComplete: true, reasoningComplete: true, runsComplete: true, toolsComplete: true,
      compactionsComplete: true, historyComplete: true } })
  const emit = async (type, value) => {
    // Every frame is one the strict snapshot validator accepts.
    if (type === 'conversation-state') assert.equal(isConversationState(value, conversationId), true)
    assert.ok(await page.evaluate(([type, value]) => window.__liveFixture.emit(type, value), [type, value]) > 0)
  }

  await page.route('**/*', async route => {
    const url = new URL(route.request().url()), pathname = url.pathname
    if (url.origin !== origin) { errors.push('Unexpected external request'); return route.abort() }
    if (!pathname.startsWith('/api/')) return route.continue()
    if (pathname === '/api/agents') return route.fulfill({ json: [agent] })
    if (pathname === '/api/projects') return route.fulfill({ json: [] })
    if (pathname === '/api/conversations') return route.fulfill({ json: conversationList(url, [conversation]) })
    if (pathname.endsWith('/history-window')) return route.fulfill({ json: { fromRunId: null } })
    if (pathname === `/api/conversations/${conversationId}/messages`) return route.fulfill({ json: messages })
    if (pathname === `/api/conversations/${conversationId}/runs`) return route.fulfill({ json: fixtureRuns })
    if (pathname.startsWith('/api/runs/')) return route.fulfill({ json: fixtureRuns[0] })
    if (pathname.endsWith('/execution-scopes')) return route.fulfill({ json: { selectionRequired: false, scopes: [] } })
    if (pathname.endsWith('/context-estimate')) return route.fulfill({ status: 503, json: { error: 'No selected provider' } })
    if (pathname === '/api/providers') return route.fulfill({ json: [{ ...provider, scope: 'instance' }] })
    if (pathname === '/api/admin/providers') return route.fulfill({ json: { providers: [provider], unavailableDefaultRoles: [] } })
    if (pathname === '/api/provider-plugins') return route.fulfill({ json: [{ type: 'tensorfold', displayName: 'TensorFold', capabilities: 1,
      capabilityNames: ['health'], supportedPurposes: ['chat'], configurationFields: [
        { key: 'baseUrl', label: 'Base URL', kind: 'httpUrl', required: true, helpText: null,
          minimum: null, maximum: null, maximumLength: 2000, projectionName: 'baseUrl' },
      ] }] })
    if (pathname === '/api/runtime-settings') return route.fulfill({ json: settings })
    if (pathname === '/api/me') return route.fulfill({ json: { id: owner, displayName: 'Fixture user' } })
    if (pathname === '/api/provider-outages') { outageReads++; return route.fulfill({ json: fixtureOutages }) }
    if (pathname === '/api/providers/provider-a/models') return route.fulfill({ json: { providerId: 'provider-a', providerType: 'tensorfold',
      availability: 'available', error: null, models: [{ id: 'fixture-model', name: null, displayName: null, description: null,
        contextMaximum: 8192, supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text'], isDefault: true }] } })
    return route.fulfill({ json: [] })
  })
  await installSessionRoutes(page)
  await page.goto(origin)
  await page.getByText('Question before the outage', { exact: true }).waitFor()
  await emit('conversation-state', snapshot())

  // The row: provider, failure, down time from the outage's start and the countdown, ticking each second.
  const waitRow = page.locator('.messages article.provider-wait')
  await waitRow.getByRole('status').filter({ hasText: 'Fixture provider is not responding (HTTP 503)' }).waitFor()
  assert.match(await waitRow.textContent(), /down 2 min 1\d s · next attempt in \d+ s/)
  const firstReading = await waitRow.textContent()
  await page.waitForFunction(first => document.querySelector('.messages article.provider-wait')?.textContent !== first, firstReading)
  // The kept partial output renders where the live reply does; the row replaces the working indicator.
  await page.locator('.partial-assistant').filter({ hasText: 'Kept partial reply before the outage' }).waitFor()
  await page.locator('.partial-reasoning').waitFor()
  assert.equal(await page.getByRole('status', { name: 'Fixture agent working' }).count(), 0)
  checks.push('A paused run shows its outage row (provider, failure, ticking down time and countdown) and its kept partial output')

  const recoveredWait = { ...pausedRun.providerWait, resuming: true, outageSince: null, nextAttemptAt: null, failure: null }
  fixtureRuns = [{ ...pausedRun, providerWait: { ...recoveredWait, executionCleanup: 'pending' } }]
  await emit('conversation-state', snapshot())
  await waitRow.getByRole('status').filter({ hasText: 'Fixture provider answered. Execution cleanup is in progress.' }).waitFor()
  assert.match(await waitRow.textContent(), /The reply will resume when cleanup finishes/)
  assert.equal(await waitRow.evaluate(row => row.classList.contains('resuming')), false)

  fixtureRuns = [{ ...pausedRun, providerWait: { ...recoveredWait, executionCleanup: 'blocked' } }]
  await emit('conversation-state', snapshot())
  await waitRow.getByRole('status').filter({ hasText: 'Fixture provider answered. Execution cleanup is blocked.' }).waitFor()
  assert.match(await waitRow.textContent(), /Harness is recovering the execution environment/)
  assert.equal(await waitRow.evaluate(row => row.classList.contains('resuming')), false)

  // Settlement proof removes the execution hold. Now the run can wait for a worker.
  fixtureRuns = [{ ...pausedRun, providerWait: recoveredWait }]
  await emit('conversation-state', snapshot())
  await waitRow.getByRole('status').getByText('Fixture provider answered', { exact: true }).waitFor()
  assert.match(await waitRow.textContent(), /paused 2 min 1\d s · resuming the reply…/)
  fixtureRuns = [pausedRun]
  await emit('conversation-state', snapshot())
  await waitRow.getByRole('status').filter({ hasText: 'Fixture provider is not responding' }).waitFor()
  checks.push('Provider recovery displays pending and blocked execution cleanup until the reply can resume')

  // Each opening of the System status menu reads the outages and lists them.
  const statusSummary = page.locator('.system-status summary')
  const outageRows = page.locator('.status-list .status-outage')
  const readsBefore = outageReads
  await statusSummary.click()
  await page.waitForFunction(() => document.querySelector('.system-status')?.open === true)
  await expectEventually(() => outageReads > readsBefore)
  assert.equal(await outageRows.count(), 0, 'no outage, no row')
  await statusSummary.click()
  fixtureOutages = [{ providerId: 'provider-a', providerName: 'Fixture provider', since: outageStart, nextAttemptAt,
    failedAttempts: 2, failure: 'HTTP 503', pausedConversationIds: [conversationId] }]
  await statusSummary.click()
  await outageRows.filter({ hasText: 'Provider outage · Fixture provider' }).waitFor()
  assert.match(await outageRows.textContent(), /HTTP 503 · down since .+ · next attempt .+ · 1 of your conversations paused/)
  await statusSummary.click()
  checks.push('Opening the System status menu reads and lists the current provider outages')

  // Resume: the live stream re-publishes the partial and continues; it owns the run, so the partial shows once,
  // and the row clears when the next snapshot carries no providerWait.
  await emit('assistant-delta', { conversationId, runId: pausedRun.id, sequence: 0,
    text: 'Kept partial reply before the outage and its continuation', reset: true, complete: false })
  await page.locator('.partial-assistant').filter({ hasText: 'and its continuation' }).waitFor()
  const { providerWait: _cleared, ...resumedRun } = pausedRun
  fixtureRuns = [resumedRun]
  await emit('conversation-state', snapshot())
  await waitRow.waitFor({ state: 'detached' })
  assert.equal(await page.evaluate(() =>
    document.querySelector('.messages').innerText.split('Kept partial reply before the outage').length - 1), 1)
  checks.push('Resumed deltas take the kept partial over and the outage row clears with providerWait')
  assert.deepEqual(errors, [])
  console.log(JSON.stringify({ checks, browser: browser.version(), productionBuild: true }, null, 2))
} catch (error) { failures.push(error) } finally {
  const cleanup = await Promise.allSettled([browser?.close(), server ? new Promise((resolve, reject) => server.httpServer.close(error => error ? reject(error) : resolve())) : undefined,
    app.dispose()])
  for (const result of cleanup) if (result.status === 'rejected') failures.push(result.reason)
}
if (failures.length) throw new AggregateError(failures, 'Provider wait checks failed.')

async function expectEventually(predicate) {
  for (let i = 0; i < 150; i++) { if (predicate()) return; await new Promise(resolve => setTimeout(resolve, 20)) }
  assert.fail('Fixture condition did not settle')
}
