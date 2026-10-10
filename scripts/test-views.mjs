// Standalone view components in Chromium (development React, StrictMode) with
// isolated HTTP fixtures. Never contacts a live service. Each check reports
// separately so a regression run names every failed contract.
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import { createRequire } from 'node:module'
import { randomUUID } from 'node:crypto'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { createServer } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const htmlName = `.views-check-${randomUUID()}.html`
const htmlPath = root + '/web/' + htmlName
const html = `<!doctype html><html><head><meta charset="utf-8"><link rel="stylesheet" href="/src/styles.css"></head><body>
<main id="root"></main>
<script type="module">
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
import { UserQuestionCard } from '/src/AppPrimitives.tsx'
import { MaintenanceFailureNotices } from '/src/MaintenanceFailureNotices.tsx'
const fixture = window.viewFixture
function Wiki() {
  const [selected, setSelected] = useState(fixture.selected)
  return h('div', null,
    fixture.pages.map((page) => h('button', { key: page.id, className: 'external-select', type: 'button', onClick: () => setSelected(page.id) }, 'Open ' + page.id)),
    h('nav', { 'aria-label': 'Wiki topics' }, h(WikiTopicTree, { pages: fixture.pages, selected, select: setSelected })))
}
const views = {
  wiki: () => h(Wiki),
  channels: () => h(ChannelSettings, { active: true, agents: fixture.agents, providers: fixture.providers, providerPlugins: fixture.providerPlugins,
    request: api, onSelectAccount() {}, onOpenConversation() {} }, (view) => h('div', null,
      h('h2', { id: 'channel-title' }, view.title), h('p', { id: 'channel-description' }, view.description),
      h('aside', { 'aria-label': 'Channel accounts' }, view.rail), h('div', { id: 'channel-actions' }, view.actions),
      h('section', { 'aria-label': 'Channel detail' }, view.detail))),
  cron: () => h(CronJobsView, { agent: fixture.agent, providers: fixture.providers, providerPlugins: fixture.providerPlugins, request: api, onOpenAgents() {} }),
  'memory-index': () => h(MemoryIndexPanel, { agentId: fixture.agentId, request: api }),
  'skill-library': () => h(SkillLibraryView),
  'skill-mode': () => h(SkillModeSettings),
  help: () => h(HelpView),
  'web-search': () => h(WebSearchSettings),
  question: () => h('div', null, h(UserQuestionCard, { tool: fixture.tool, interaction: 'active', onAnswer: (id, content) => { window.answers.push([id, content]); return true } }),
    h(MaintenanceFailureNotices, { failures: fixture.failures })),
}
window.answers = []
createRoot(document.getElementById('root')).render(h(StrictMode, null, views[fixture.view]()))
window.ready = true
</script></body></html>`

const stamp = '2026-10-01T12:00:00Z'
const agentId = '11111111-1111-4111-8111-111111111111'
const providerId = '22222222-2222-4222-8222-222222222222'
const provider = { id: providerId, name: 'Fixture provider', type: 'fixture', baseUrl: null, model: 'fixture-model', requestTimeoutSeconds: 60,
  enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: {}, isDefaultChat: true, isDefaultCompaction: false,
  isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false, isDefaultTextToSpeech: false,
  isDefaultImageGeneration: false, isDefaultGoalLedger: false, isDefaultSkillLearning: false }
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

async function scenario(name, view, fixture, routes, body) {
  const page = await browser.newPage({ viewport: { width: 1280, height: 900 } })
  page.setDefaultTimeout(10_000)
  const problems = []
  page.on('pageerror', (error) => problems.push('page error: ' + error.message))
  page.on('console', (message) => {
    if (message.type() === 'error' && !/Failed to load resource/.test(message.text())) problems.push('console error: ' + message.text())
  })
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port
  const requests = []
  await page.route('**/*', async (route) => {
    const request = route.request(), url = new URL(request.url())
    if (url.origin !== origin) { problems.push('external request: ' + url.origin); return route.abort() }
    if (!url.pathname.startsWith('/api/')) return route.continue()
    const entry = { method: request.method(), path: url.pathname, search: url.search }
    requests.push(entry)
    const response = await routes(entry, request)
    if (response) return route.fulfill(response).catch(() => {})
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
    catch (error) { results.push({ check: `${name}: ${label}`, passed: false, error: error.message.split('\n')[0] }) }
  }
  try { await body({ page, requests, check }) }
  finally {
    await check('no page errors, React errors, or unexpected requests', () => assert.deepEqual(problems, []))
    for (const release of [...held]) release()
    await page.close()
  }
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
      assert.equal(await page.getByRole('button', { name: /^Replica/ }).getAttribute('aria-current'), 'page')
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
    nativeScopeId: 'server-1', nativeConversationId: 'voice-1', nativeThreadId: null, routingMode: 'single', channelMode: 'voice', showThinking: true, showTokenUsage: true,
    enabled: true, nativeAvailable: true, nativeAvailabilityReason: null, nativeObservedAt: null, revision: 1, createdAt: stamp, updatedAt: stamp, allowedUsers: [] }
  await scenario('Channel settings', 'channels', { agents: [{ id: agentId, name: 'Fixture agent' }], providers: [provider], providerPlugins: [providerPlugin] }, (request, raw) => {
    if (request.path === '/api/channel-plugins') return { json: [channelPlugin] }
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
    })
    await check('failed runtime and voice polls are reported in their own sections, not as the page error', async () => {
      await page.getByText('Runtime fixture outage', { exact: false }).waitFor()
      await page.getByText('Voice session status could not be refreshed: Voice fixture outage', { exact: true }).waitFor()
      assert.equal(await page.getByRole('heading', { name: 'Adapter runtime' }).locator('xpath=..').locator('small').textContent(), 'Runtime status unavailable')
      assert.equal(await pageAlert.count(), 0)
      await page.getByText('status unavailable', { exact: true }).waitFor()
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

  await scenario('Cron jobs with an unavailable model catalog', 'cron', { agent: { id: agentId, name: 'Fixture agent' }, providers: [provider], providerPlugins: [providerPlugin] }, (request) => {
    if (request.path === `/api/agents/${agentId}/cron-jobs`) return { json: [] }
    if (request.path === `/api/providers/${providerId}/models`) return { status: 503, json: { error: 'Catalog fixture outage' } }
    return null
  }, async ({ page, check }) => {
    await check('a model catalog failure is shown once, at the provider fields', async () => {
      await page.getByText('No cron jobs yet.', { exact: true }).waitFor()
      await page.getByRole('button', { name: /Add cron job/ }).click()
      await page.locator('#cron-provider-error').filter({ hasText: 'Catalog fixture outage' }).waitFor()
      assert.equal(await page.locator('.workspace-feedback.error').count(), 0)
      assert.equal(await page.locator('#cron-provider').getAttribute('aria-invalid'), 'true')
      assert.notEqual(await page.locator('#cron-thinking').getAttribute('aria-invalid'), 'true')
    })
  })

  const sourceId = '77777777-7777-4777-8777-777777777777'
  await scenario('Memory index panel', 'memory-index', { agentId }, (request) => request.path === `/api/agents/${agentId}/memory-index`
    ? { json: { pending: 0, running: 0, retrying: 0, quarantined: 1, maxAttempts: 8, failures: [{ sourceMessageId: sourceId, attempts: 1,
      historicalAttempts: 1, failureKind: 'permanent', errorCode: 'invalid_input', error: 'Fixture extraction failed', updatedAt: stamp }] } } : null,
  async ({ page, check }) => {
    await page.locator('summary').click()
    await check('the refresh button name is its visible text', async () => {
      const button = page.getByRole('button', { name: /Refresh/ })
      assert.equal(await accessibleName(button), (await button.textContent()).trim())
    })
    await check('single attempts are singular', async () => {
      await page.getByText(/Fixture extraction failed/).waitFor()
      assert.match(await page.getByText(/Fixture extraction failed/).textContent(), /1 classified attempt; 1 historical attempt\)/)
    })
  })

  const skillId = '88888888-8888-4888-8888-888888888888'
  const skillState = { mode: 'shadow', putHeld: null, mineResponse: { queued: 2 } }
  await scenario('Skill Library', 'skill-library', {}, async (request, raw) => {
    if (request.path === '/api/skills/settings') {
      if (request.method === 'PUT') { if (skillState.putHeld) await skillState.putHeld.promise; skillState.mode = raw.postDataJSON().mode }
      return { json: { mode: skillState.mode } }
    }
    if (request.path === '/api/skills/mining') return { json: { pending: 0, completed: 0, failed: 0, stale: 0, calls: 1, promptTokens: null, completionTokens: null, unknownUsageCalls: 1 } }
    if (request.path === '/api/skills/mine') return { json: skillState.mineResponse }
    if (request.path === '/api/skills') return { json: { skills: [{ id: skillId, title: 'Fixture procedure', status: 'shadow', revision: 1, retirementReason: null,
      originAgentId: agentId, originAgentName: 'Fixture agent' }], hasMore: false, nextCursor: null } }
    if (request.path === `/api/skills/${skillId}`) return { json: { id: skillId, revision: 1, status: 'shadow', body: 'FIXTURE_SKILL_BODY', validation: 'evidence_reviewed',
      originAgentId: agentId, originAgentName: 'Fixture agent' } }
    return null
  }, async ({ page, requests, check }) => {
    const select = page.getByLabel('Skill use across all agents')
    await page.getByText('Fixture procedure', { exact: true }).waitFor()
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
      page.once('dialog', (dialog) => dialog.accept())
      await page.getByRole('button', { name: 'Mine past conversations', exact: true }).click()
      await page.getByRole('alert').filter({ hasText: 'Invalid Skill Library mining response.' }).waitFor()
      assert.equal(await page.getByText(/object Object/).count(), 0)
    })
    await check('single counts are singular', async () => {
      skillState.mineResponse = 1
      page.once('dialog', (dialog) => dialog.accept())
      await page.getByRole('button', { name: 'Mine past conversations', exact: true }).click()
      await page.getByText('1 conversation scope queued for mining. Refresh to check progress.', { exact: true }).waitFor()
      await page.getByText(/Usage unavailable for 1 call\./).waitFor()
    })
    await check('an open skill can be hidden without another read', async () => {
      await page.getByRole('button', { name: 'Read skill', exact: true }).click()
      await page.getByText('FIXTURE_SKILL_BODY', { exact: true }).waitFor()
      const reads = requests.filter((request) => request.path === `/api/skills/${skillId}`).length
      const hide = page.getByRole('button', { name: 'Hide skill', exact: true })
      assert.equal(await hide.getAttribute('aria-expanded'), 'true')
      await hide.click()
      assert.equal(await page.getByText('FIXTURE_SKILL_BODY', { exact: true }).count(), 0)
      assert.equal(await page.getByRole('button', { name: 'Read skill', exact: true }).getAttribute('aria-expanded'), 'false')
      assert.equal(requests.filter((request) => request.path === `/api/skills/${skillId}`).length, reads)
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

  const activeJob = { id: '99999999-9999-4999-8999-999999999999', ownerUserId: 'fixture-user', agentId, prompt: 'Summarize the fixture inbox.', intervalSeconds: 3600,
    maxRunDurationSeconds: 600, isolated: false, oneShot: false, nextRunAt: stamp, pending: false, revision: 1, createdAt: stamp, updatedAt: stamp, providerId,
    providerName: 'Fixture provider', selectedModel: 'fixture-model', reasoningEffort: null,
    lastRun: { id: 'run-1', status: 'running', createdAt: stamp, scheduledFor: stamp, startedAt: stamp, completedAt: null, error: null, cancellationRequestedAt: null, timedOutAt: null } }
  await scenario('Cron jobs without a chat provider', 'cron', { agent: { id: agentId, name: 'Fixture agent' }, providers: [], providerPlugins: [providerPlugin] }, (request) => {
    if (request.path === `/api/agents/${agentId}/cron-jobs`) return { json: [activeJob] }
    if (request.path === `/api/providers/${providerId}/models`) return { json: catalog }
    return null
  }, async ({ page, check }) => {
    await check('a disabled Add action says why it is unavailable', async () => {
      const add = page.getByRole('button', { name: /Add cron job/ })
      assert.equal(await add.isDisabled(), true)
      assert.match(await add.evaluate((element) => document.getElementById(element.getAttribute('aria-describedby'))?.textContent ?? ''), /chat-capable provider/)
    })
    await check('a running job explains why it cannot be saved', async () => {
      await page.getByRole('button', { name: /Summarize the fixture inbox/ }).click()
      const save = page.getByRole('button', { name: 'Save job', exact: true })
      assert.equal(await save.isDisabled(), true)
      assert.match(await save.evaluate((element) => document.getElementById(element.getAttribute('aria-describedby'))?.textContent ?? ''), /queued or in progress/)
    })
  })

  const question = { id: 'question-1', prompt: 'Which fixture should run?', allowMultiple: false, allowCustomResponse: true,
    choices: [{ id: 'a', label: 'Alpha', description: 'First fixture' }, { id: 'b', label: 'Beta', description: null }] }
  const failure = { executionScopeId: 'scope-1', kind: 'toolPair', state: 'failed', phase: 'measurement', providerId: null, providerName: null, providerModel: null,
    diagnostic: 'Fixture measurement failed.', firstFailedAt: stamp, lastFailedAt: stamp, failureCount: 1, resolvedAt: null }
  await scenario('Transcript notices', 'question', { tool: { id: 'tool-1', question }, failures: [failure] }, () => null, async ({ page, check }) => {
    await check('the answer group is described by its question', async () => {
      const group = page.getByRole('group', { name: 'Select one option' })
      assert.equal(await group.evaluate((element) => document.getElementById(element.getAttribute('aria-describedby'))?.textContent), 'Which fixture should run?')
    })
    await check('a keyboard submission keeps focus on the question and announces the queued state', async () => {
      await page.getByRole('radio', { name: /Alpha/ }).check()
      await page.getByRole('button', { name: 'Submit response', exact: true }).focus()
      await page.keyboard.press('Enter')
      await page.getByRole('status').filter({ hasText: 'Response queued' }).waitFor()
      assert.deepEqual(await page.evaluate(() => window.answers), [['tool-1', 'Alpha']])
      assert.equal(await page.evaluate(() => document.activeElement?.getAttribute('aria-label')), 'Assistant question')
    })
    await check('maintenance failures name their phase', async () => {
      assert.equal(await page.getByRole('alert', { name: 'Context maintenance failure' }).locator('.message-header span').textContent(), 'measurement phase')
    })
  })

  await scenario('Help', 'help', {}, () => null, async ({ page, check }) => {
    await check('every Help section is reachable from Help topics', async () => {
      const sections = await page.locator('.help-content section[id]').evaluateAll((elements) => elements.map((element) => element.id))
      const links = await page.getByRole('navigation', { name: 'Help topics' }).getByRole('link').evaluateAll((elements) => elements.map((element) => element.getAttribute('href')))
      assert.ok(sections.length >= 7)
      assert.deepEqual(links, sections.map((id) => '#' + id))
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
