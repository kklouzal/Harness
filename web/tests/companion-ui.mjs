// The production-built App in Chromium against a mocked API: Devices page, conversation Node
// dropdown, binding and cron node options, Settings -> HTTPS, root transition banner, composer
// limits. Fixtures follow docs/api.md. Never contacts a live service, and says nothing about the
// real server or real devices. Run: npm run test:companion (screenshots go to $COMPANION_UI_SHOTS).
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import os from 'node:os'
import path from 'node:path'
import { createRequire } from 'node:module'
import { fileURLToPath } from 'node:url'
import { attentionPage } from '../../scripts/attention-test-fixture.mjs'
import { clientBootstrap, fixtureSessionContext, installSessionRoutes, installFetchEventStreams } from '../../scripts/session-test-fixture.mjs'

const withContext = (path) => `${path}${path.includes('?') ? '&' : '?'}sessionContext=${fixtureSessionContext}`

const root = fileURLToPath(new URL('../../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { build, preview } = await import(require.resolve('vite'))
const { chromium } = await import(root + '/src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')
const shots = process.env.COMPANION_UI_SHOTS || null
if (shots) await fs.mkdir(shots, { recursive: true })

const stamp = '2026-11-02T18:00:00Z'
const owner = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'
const agentId = '11111111-1111-4111-8111-111111111111'
const conversationId = '22222222-2222-4222-8222-222222222222'
const providerId = '33333333-3333-4333-8333-333333333333'
const deviceId = '44444444-4444-4444-8444-444444444444'
const offlineId = '44444444-4444-4444-8444-444444444445'
const pendingDeviceId = '44444444-4444-4444-8444-444444444446'
const enrollmentId = '55555555-5555-4555-8555-555555555555'
const bindingAccountId = '66666666-6666-4666-8666-666666666666'
const digest = 'd'.repeat(64)
const rootPrint = 'a1'.repeat(32)
const newRootPrint = 'b2'.repeat(32)

const harnessNode = { id: null, kind: 'harness', label: 'Harness', state: 'active', online: true, agentStopped: false, updating: false, removed: false, lastSeenAt: null, platform: null, capabilities: [], desktop: null }
const nodeOf = (id, label, overrides = {}) => ({ id, kind: 'device', label, state: 'active', online: true, agentStopped: false, updating: false, removed: false, lastSeenAt: stamp, platform: 'linux', capabilities: ['exec'], desktop: { ready: true, backend: 'x11', reason: null }, ...overrides })
const devRow = (overrides = {}) => ({
  id: deviceId, state: 'active', name: 'dev-01', nodeLabel: 'dev-01', platform: 'linux', osVersion: 'Ubuntu 26.04.1', architecture: 'x86_64', version: '0.1.0+abc', offeredVersion: '0.1.0+abc',
  online: true, lastSeenAt: stamp, registeredAt: '2026-11-01T10:00:00Z', revokedAt: null, agentStopped: false, desktop: { ready: true, backend: 'x11', reason: null }, capabilities: ['exec', 'desktop'],
  certificate: { serial: '0a1b2c', notAfter: '2027-02-01T00:00:00Z', generation: 1 }, trust: { generation: 1, successorRootInstalled: null, successorCredentialInUse: null, error: null },
  serverCertificate: { serial: '3d4e5f', notAfter: '2029-01-01T00:00:00Z' }, companionUrlAcknowledged: 'https://harness-companion.example.internal', companionUrlError: null,
  update: { state: 'idle', version: null, error: null }, ...overrides,
})
const pendingRow = (overrides = {}) => ({ enrollmentId, deviceId: pendingDeviceId, platform: 'windows', architecture: 'x86_64', delivery: 'installer', state: 'pending', createdAt: stamp, expiresAt: '2099-01-01T00:00:00Z', setupSha256: null, setupFileName: null, setupDownloadedAt: null, bound: false, ...overrides })
const windowsTarget = { platform: 'windows', architecture: 'x86_64', format: 'executable', fileName: 'HarnessCompanionSetup-0.1.0-x64.exe', genericInstallerPath: '/api/devices/installers/windows/x86_64', genericInstallerFileName: 'HarnessCompanionSetup-0.1.0-x64-generic.exe', size: 31_000_000, sha256: 'c'.repeat(64), osMinimum: 'Windows 11', desktopBackends: ['windows'], browsers: ['Edge', 'Chrome'] }
const linuxTarget = { platform: 'linux', architecture: 'x86_64', format: 'executable', fileName: 'harness-companion-setup-0.1.0-x86_64', genericInstallerPath: '/api/devices/installers/linux/x86_64', genericInstallerFileName: 'harness-companion-setup-0.1.0-x86_64-generic', size: 29_000_000, sha256: 'e'.repeat(64), osMinimum: 'Ubuntu 26.04', desktopBackends: ['KDE Plasma X11', 'KDE Plasma Wayland'], browsers: ['Chrome'] }
const supportOk = { available: true, code: null, reason: null, https: true, httpsUrl: 'https://harness.example.internal/', companionUrl: 'https://harness-companion.example.internal', payloadProblem: null, version: '0.1.0+abc', unsigned: true, targets: [windowsTarget, linuxTarget], roots: [{ generation: 1, sha256: rootPrint }] }
const companionStatus = { hostname: 'harness-companion.example.internal', previousHostname: null, url: 'https://harness-companion.example.internal', state: 'ready', message: null, externalAddress: '172.16.8.19', notAfter: '2029-01-01T00:00:00Z', deviceCaReady: true, deviceCaNotAfter: '2036-01-01T00:00:00Z', proxyCertificateStale: false }
const trustStable = { generation: 1, phase: 'stable', transitionGeneration: null, transitionStartedAt: null, transitionCutoverAt: null, failure: null, rotatorFailure: null, rotatorLastRunAt: stamp, rootNotAfter: '2046-09-01T00:00:00Z', rootExpiryWarning: false, downloadableGenerations: [1] }
const httpsBase = { supported: true, configured: true, hostname: 'harness.example.internal', state: 'ready', message: null, httpsUrl: 'https://harness.example.internal/', externalAddress: '172.16.8.17', notBefore: null, notAfter: '2029-01-01T00:00:00Z', renewAt: null, caCertificateAvailable: true, caNotAfter: '2046-09-01T00:00:00Z', certificateDurationDays: 825, certificateRenewBeforeDays: 95, companion: companionStatus, trust: trustStable }
const MiB = 1024 * 1024
const mediaLimits = { ceilingBytes: 256 * MiB, fileBytes: 25 * MiB, defaultBytes: 25 * MiB, maxFiles: 6, turnBytes: 512 * MiB, previewBytes: 25 * MiB, mediaTypes: ['image/png', 'image/jpeg', 'image/webp', 'video/mp4', 'video/webm', 'video/x-matroska', 'audio/wav'] }
const catalog = { providerId, providerType: 'tensorfold', availability: 'available', error: null, connectionStatus: 'reachable', media: mediaLimits, models: [
  { id: 'small', name: null, displayName: 'Small limit', description: null, contextMaximum: 8192, supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text', 'image', 'video'], isDefault: true, mediaLimits: { sendableBytes: 200 * MiB, imageBytes: 25 * MiB, videoBytes: MiB, audioBytes: 25 * MiB, source: 'adapter' } },
  { id: 'large', name: null, displayName: 'Large limit', description: null, contextMaximum: 8192, supportedReasoningEfforts: null, defaultReasoningEffort: null, inputModalities: ['text', 'image', 'video'], isDefault: false, mediaLimits: { sendableBytes: 200 * MiB, imageBytes: 25 * MiB, videoBytes: 100 * MiB, audioBytes: 25 * MiB, source: 'override' } },
] }

const plugin = { type: 'tensorfold', displayName: 'TensorFold', capabilities: 1, capabilityNames: ['health'], supportedPurposes: ['chat'], configurationFields: [{ key: 'baseUrl', label: 'Base URL', kind: 'httpUrl', required: true, helpText: null, minimum: null, maximum: null, maximumLength: 2000, projectionName: 'baseUrl' }] }
const provider = { id: providerId, ownerUserId: owner, name: 'Fixture provider', type: 'tensorfold', baseUrl: 'http://fixture/v1', model: 'small', requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: { baseUrl: 'http://fixture/v1' }, isDefaultChat: true, isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultGoalLedger: false, isDefaultSkillLearning: false }
const settings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000, goalLedgerMaxTokens: 16384, goalLedgerMode: 'disabled', goalLedgerEnableThinking: false, compactionEnableThinking: false, goalLedgerPromptCaching: true, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 }
const cronJob = (overrides = {}) => ({ id: '77777777-7777-4777-8777-777777777777', ownerUserId: owner, agentId, prompt: 'Check the system', intervalSeconds: 3600, maxRunDurationSeconds: 600, isolated: false, oneShot: false, nextRunAt: '2099-01-01T00:00:00Z', pending: false, revision: 1, createdAt: stamp, updatedAt: stamp, providerId, providerName: 'Fixture provider', selectedModel: 'small', reasoningEffort: null, lastRun: null, nodeId: null, node: harnessNode, ...overrides })
const channelField = (label) => ({ label, helpText: `${label} help.`, placeholder: null, required: true })
const channelPlugin = { type: 'cloak', displayName: 'Cloak', capabilityNames: ['inboundText', 'inboundGroupMessages'], configurationFields: [], bindingPresentation: { helpText: 'Bind a channel.', displayName: channelField('Display name'), allowedUsers: channelField('Allowed users'), direct: null, group: { label: 'Channel', helpText: 'A channel.', conversationId: channelField('Channel ID'), scopeId: null, threadId: null, subconversations: null }, discoverTopology: false } }

function state() {
  return {
    support: { ...supportOk }, list: { devices: [devRow()], pending: [] }, https: { ...httpsBase, companion: { ...companionStatus }, trust: { ...trustStable } },
    selection: { conversationId, source: 'web', editable: true, reason: null, hidden: false, scope: 'any_device', nodeId: null, node: harnessNode, options: [harnessNode, nodeOf(deviceId, 'dev-01'), nodeOf(offlineId, 'laptop', { online: false, desktop: null })] },
    nodes: [harnessNode, nodeOf(deviceId, 'dev-01')], jobs: [cronJob()], binding: null, writes: [], selectedModel: 'small', uploadRefusal: null, uploads: 0,
    run: 'succeeded', errors: [],
  }
}

// A poll already waiting when the Add pane opens keeps its 15 s list delay, as long as the default timeout.
const AFTER_NEXT_POLL_MS = 20_000

async function open(browser, origin, width, height, s) {
  const context = await browser.newContext({ viewport: { width, height }, locale: 'en-US', acceptDownloads: false })
  const page = await context.newPage()
  page.setDefaultTimeout(15_000)
  page.on('pageerror', (error) => s.errors.push(error.message))
  page.on('console', (message) => { if (message.type() === 'error' && /React|Warning/.test(message.text())) s.errors.push(message.text()) })
  await page.addInitScript(installFetchEventStreams)
  await page.addInitScript(() => {
    window.EventSource = class extends EventTarget {
      static CONNECTING = 0; static OPEN = 1; static CLOSED = 2
      constructor(url) { super(); this.url = url; this.readyState = 1; queueMicrotask(() => { this.onopen?.(new Event('open')); this.dispatchEvent(new Event('open')) }) }
      close() { this.readyState = 2 }
    }
  })
  await page.route('**/*', async (route) => {
    const request = route.request(), url = new URL(request.url()), pathname = url.pathname, method = request.method()
    if (url.origin !== origin) { s.errors.push('external request ' + url); return route.abort() }
    if (!pathname.startsWith('/api/')) return route.continue()
    const json = (body, status = 200) => route.fulfill({ status, json: body })
    if (method !== 'GET' && !/\/context-estimate$/.test(pathname)) s.writes.push({ method, pathname, body: request.headers()['content-type']?.includes('json') ? request.postDataJSON() : null })
    if (pathname === '/api/devices/support') return json(s.support)
    if (pathname === '/api/devices' && method === 'GET') return json(s.list)
    if (pathname === '/api/devices/enrollments' && method === 'POST') {
      const body = request.postDataJSON()
      if (!s.support.https) return json({ error: 'Setup material contains a secret, so it is generated only over HTTPS.', code: 'https_required', httpsUrl: s.support.httpsUrl }, 403)
      s.list = { ...s.list, pending: [pendingRow({ platform: body.platform, architecture: body.architecture, delivery: body.delivery })] }
      return json({ enrollmentId, deviceId: pendingDeviceId, platform: body.platform, architecture: body.architecture, delivery: body.delivery, expiresAt: '2099-01-01T00:00:00Z', setupPath: `/api/devices/enrollments/${enrollmentId}/setup`, registrationPath: `/api/devices/enrollments/${enrollmentId}/registration`, fileName: body.delivery === 'installer' ? windowsTarget.fileName : null, unsigned: true }, 201)
    }
    if (pathname.startsWith('/api/devices/') && method === 'DELETE') {
      const id = pathname.split('/').at(-1)
      s.list = { devices: s.list.devices.filter((row) => row.id !== id), pending: s.list.pending.filter((row) => row.deviceId !== id) }
      return route.fulfill({ status: 204 })
    }
    if (pathname === '/api/nodes') return json({ nodes: s.nodes, hasActiveDevice: s.nodes.length > 1 })
    if (pathname === `/api/conversations/${conversationId}/node-selection`) {
      if (method === 'PUT') {
        const { nodeId } = request.postDataJSON()
        s.selection = { ...s.selection, nodeId, node: s.selection.options.find((node) => node.id === nodeId) }
      }
      return json(s.selection)
    }
    if (pathname === '/api/https/ca-certificate') return route.fulfill({ status: 200, contentType: 'application/x-pem-file', body: 'fixture' })
    if (pathname === '/api/https') {
      if (method === 'PUT') {
        const body = request.postDataJSON()
        s.https = { ...s.https, hostname: body.hostname }
        if ('companionHostname' in body) s.https = { ...s.https, companion: { ...s.https.companion, hostname: body.companionHostname, state: body.companionHostname ? 'provisioning' : 'disabled' } }
      }
      return json(s.https)
    }
    if (pathname === '/api/agents') return json([{ id: agentId, ownerUserId: owner, name: 'Fixture agent', systemPrompt: 'Prompt', stepLimit: null }])
    if (pathname === `/api/agents/${agentId}/conversations`) return json([{ id: conversationId, ownerUserId: owner, agentId, title: 'Fixture conversation', providerId, providerName: 'Fixture provider', selectedModel: s.selectedModel, reasoningEffort: null, projectId: null, parentConversationId: null }])
    if (pathname === `/api/conversations/${conversationId}/provider-selection`) {
      s.selectedModel = request.postDataJSON().model
      return json({ id: conversationId, ownerUserId: owner, agentId, title: 'Fixture conversation', providerId, providerName: 'Fixture provider', selectedModel: s.selectedModel, reasoningEffort: null, projectId: null, parentConversationId: null })
    }
    if (pathname === `/api/conversations/${conversationId}/runs`) return json(s.run === 'running' ? [{ id: '88888888-8888-4888-8888-888888888888', ownerUserId: owner, conversationId, status: 'running', createdAt: stamp, startedAt: stamp, completedAt: null, error: null, goalLedgerError: null, promptTokens: null, completionTokens: null, totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null, providerId, providerName: 'Fixture provider', providerModel: 'small', providerReasoningEffort: null }] : [])
    if (['messages', 'tool-executions', 'compactions', 'reasoning-messages', 'exec-jobs'].some((end) => pathname === `/api/conversations/${conversationId}/${end}`)) return json([])
    if (pathname === `/api/conversations/${conversationId}/execution-scopes`) return json({ selectionRequired: false, scopes: [] })
    if (pathname === `/api/conversations/${conversationId}/context-estimate`) return json({ contextMaximum: 8192, currentPromptTokens: 10, promptTokens: 10, candidateMessageTokens: 0, availableTokens: 8000 })
    if (pathname === `/api/conversations/${conversationId}/mcp`) return json({ readOnly: false, servers: [], totals: { enabledTools: 0, tokenEstimate: 0 } })
    if (pathname === `/api/conversations/${conversationId}/attachments`) {
      if (method === 'POST') {
        s.uploads += 1
        if (s.uploadRefusal) return json(s.uploadRefusal, 413)
        const id = '99999999-9999-4999-8999-999999999999'
        const buffer = request.postDataBuffer()
        const name = /filename="([^"]+)"/.exec(buffer.subarray(0, 512).toString('latin1'))?.[1] ?? 'file'
        const attachment = { id, fileName: name, kind: 'video', mediaType: 'video/mp4', previewable: false, byteLength: 2 * MiB, sha256: 'f'.repeat(64), workspacePath: `inbox/${id}/${name}`, createdAt: stamp }
        return route.fulfill({ status: 201, headers: { Location: `/api/conversations/${conversationId}/attachments/${id}` }, json: attachment })
      }
      return json([])
    }
    if (pathname === `/api/providers/${providerId}/models`) return json(catalog)
    if (pathname === '/api/providers') return json([{ ...provider, scope: 'instance' }])
    if (pathname === '/api/admin/providers') return json({ providers: [provider], unavailableDefaultRoles: [] })
    if (pathname === '/api/provider-plugins') return json([plugin])
    if (pathname === '/api/settings') return json(settings)
    if (pathname === '/api/goal-ledger/status') return json({ mode: 'disabled', observes: false, activeForAll: false, canaryOwnerCount: 0, canaryConversationCount: 0, providerConfigured: false, providerEligible: false, providerId: null, providerName: null, providerModel: null, providerReason: null, fallback: null })
    if (pathname === '/api/provider/status') return json({ provider: 'Fixture', model: 'small', status: 'reachable', contextMaximum: 8192, contextCapabilityStatus: 'available', compatibilityStatus: 'compatible', reservedCompletionTokens: 4096, exactPromptCountingStatus: 'not_probed', providerRuntime: null })
    if (pathname === `/api/providers/${providerId}/status`) return json({ providerId, status: 'reachable', metadata: null })
    if (pathname === '/api/health/live') return json({ status: 'live' })
    if (pathname === '/api/health/ready') return json({ status: 'ready', database: 'ready' })
    if (pathname === '/api/me') return json({ id: owner, displayName: 'Fixture user' })
    if (pathname === '/api/push/configuration') return json({ available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true })
    if (pathname === '/api/notifications/state/v2') return json(attentionPage(url))
    if (pathname === '/api/skills/settings') return json({ mode: 'disabled' })
    if (pathname === '/api/storage') return route.fulfill({ status: 503, json: { error: 'Not part of this fixture.' } })
    if (pathname === `/api/agents/${agentId}/cron-jobs`) {
      if (method === 'POST') { s.jobs = [...s.jobs, cronJob({ id: '77777777-7777-4777-8777-777777777778', revision: 0, ...request.postDataJSON() })]; return route.fulfill({ status: 201, headers: { Location: '/api/cron-jobs/77777777-7777-4777-8777-777777777778' }, json: s.jobs.at(-1) }) }
      return json(s.jobs)
    }
    if (pathname.startsWith('/api/cron-jobs/') && method === 'PUT') {
      const body = request.postDataJSON()
      s.jobs = s.jobs.map((job) => ({ ...job, revision: job.revision + 1, ...('nodeId' in body ? { nodeId: body.nodeId, node: s.nodes.find((node) => node.id === body.nodeId) } : {}) }))
      return json(s.jobs[0])
    }
    if (pathname === '/api/channel-plugins') return json([channelPlugin])
    if (pathname === '/api/channel-accounts') return json([{ id: bindingAccountId, name: 'Fixture account', type: 'cloak', configuration: {}, authenticationState: 'notRequired', authenticationDisplayName: null, voiceFollowTargetUserId: null, enabled: true, revision: 1, createdAt: stamp, updatedAt: stamp, bindingCount: 0 }])
    if (pathname === '/api/channel-bindings') return json(s.binding ? [s.binding] : [])
    if (pathname === '/api/projects') return json([])
    return json({ error: `No fixture for ${method} ${pathname}` }, 404)
  })
  await installSessionRoutes(page, { bootstrap: () => clientBootstrap({ https: { hostname: s.https.hostname, httpsUrl: s.https.httpsUrl, trust: s.https.trust, roots: s.support.roots } }) })
  return { page, context }
}

const results = []
const failures = []
async function check(name, run) {
  try { await run(); results.push(name) } catch (error) { failures.push(`${name}: ${error.message}`) }
}
const go = async (page, origin, view) => { await page.goto(`${origin}/#/${view}`); }
const noPageOverflow = (page) => page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1)
const shot = async (page, name) => { if (shots) await page.screenshot({ path: path.join(shots, `${name}.png`), fullPage: false }) }

const output = await fs.mkdtemp(path.join(os.tmpdir(), 'harness-companion-ui-'))
let browser, server
try {
  await build({ configFile: false, root: root + '/web', logLevel: 'error', build: { outDir: output, emptyOutDir: false } })
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port

  for (const [label, width, height] of [['desktop', 1400, 1000], ['phone', 390, 844]]) {
    const phone = label === 'phone'
    const openRail = async (page) => { if (phone) await page.locator('.workspace-pane-switch button').click() }

    await check(`${label}: device list shows every required column, online state, and problems`, async () => {
      const s = state()
      s.list.devices = [devRow(), devRow({ id: offlineId, name: 'laptop', nodeLabel: 'laptop', platform: 'windows', online: false, lastSeenAt: null, desktop: null, capabilities: null, agentStopped: false, offeredVersion: '0.2.0+def', version: '0.1.0+abc', update: { state: 'failed', version: '0.2.0+def', error: 'New version did not start' } })]
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      const table = page.getByRole('table', { name: 'Registered devices' })
      await table.waitFor()
      for (const text of ['dev-01', 'laptop', 'Online', 'Offline', 'Never connected', 'Linux', 'Windows', '0.1.0+abc · up to date', '0.1.0+abc · update failed', 'Update: New version did not start'])
        assert.ok(await table.getByText(text, { exact: false }).count() > 0, `shows ${text}`)
      assert.equal(await noPageOverflow(page), true, 'no horizontal page scroll')
      await shot(page, `${label}-devices-list`)
      await context.close()
      assert.deepEqual(s.errors, [])
    })

    await check(`${label}: removal names the computer, needs one confirmation, and calls DELETE`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await page.getByRole('button', { name: 'Remove dev-01', exact: true }).click()
      await page.getByText(/Remove dev-01\? It can no longer connect/).waitFor()
      await shot(page, `${label}-devices-remove-confirm`)
      assert.equal(s.writes.length, 0, 'nothing happens before confirmation')
      await page.getByRole('button', { name: 'Confirm remove dev-01' }).click()
      await page.getByText('No devices registered').waitFor()
      assert.deepEqual(s.writes.map((write) => `${write.method} ${write.pathname}`), [`DELETE /api/devices/${deviceId}`])
      await context.close()
      assert.deepEqual(s.errors, [])
    })

    await check(`${label}: details show architecture, certificate state and the stable ID`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await page.getByRole('button', { name: 'dev-01', exact: true }).first().click()
      await page.getByRole('heading', { name: 'Diagnostics' }).waitFor()
      for (const text of [deviceId, '0a1b2c', 'Linux x64', 'Ubuntu 26.04.1']) assert.ok(await page.getByText(text, { exact: false }).count() > 0, text)
      await shot(page, `${label}-devices-details`)
      await context.close()
    })

    await check(`${label}: Add device states the consequences, the matrix, unsigned state, then the file, digest and fingerprint`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await openRail(page)
      await page.getByRole('button', { name: /Add device/ }).click()
      await page.getByRole('heading', { name: 'What adding a computer means' }).waitFor()
      for (const text of ['Your Harness account can run commands on it', 'A command running on it can reach Harness', 'Its screen contents leave it', 'It will trust the Harness root', 'Keep it on your LAN', 'unsigned package', 'Windows 11', 'KDE Plasma X11', 'Edge, Chrome', rootPrint])
        assert.ok(await page.getByText(text, { exact: false }).count() > 0, text)
      await shot(page, `${label}-devices-add`)
      await page.getByRole('button', { name: 'Generate installer' }).click()
      const download = page.getByRole('link', { name: /Download HarnessCompanionSetup/ })
      await download.waitFor()
      assert.equal(await download.getAttribute('href'), withContext(`/api/devices/enrollments/${enrollmentId}/setup`))
      assert.deepEqual(s.writes.find((write) => write.pathname === '/api/devices/enrollments')?.body, { platform: 'windows', architecture: 'x86_64', delivery: 'installer' })
      await page.getByText(/SmartScreen warns/).waitFor()
      assert.match(await page.locator('.devices-created').innerText(), /does not verify it/)
      assert.match(await page.locator('.devices-created').innerText(), /It is not cryptographic proof/)
      await page.getByText('Shown after the download starts.').waitFor()
      // The server records the digest when the file is served; the list reports it.
      s.list = { ...s.list, pending: [pendingRow({ setupSha256: digest, setupFileName: windowsTarget.fileName, setupDownloadedAt: stamp })] }
      await page.getByText(digest).waitFor({ timeout: AFTER_NEXT_POLL_MS })
      await page.getByRole('link', { name: /Download again/ }).waitFor()
      await shot(page, `${label}-devices-created`)
      await context.close()
      assert.deepEqual(s.errors, [])
    })

    await check(`${label}: Linux gets the exact command; a registration file comes from the same flow`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await openRail(page)
      await page.getByRole('button', { name: /Add device/ }).click()
      await page.getByRole('radio', { name: 'Linux x64' }).check()
      const generic = page.getByRole('link', { name: linuxTarget.genericInstallerFileName })
      assert.equal(await generic.getAttribute('href'), withContext(linuxTarget.genericInstallerPath))
      await page.getByRole('button', { name: 'Already installed? Download registration file' }).click()
      const file = page.locator('.devices-download')
      await file.waitFor()
      assert.equal(await file.getAttribute('href'), withContext(`/api/devices/enrollments/${enrollmentId}/registration`))
      assert.deepEqual(s.writes.find((write) => write.pathname === '/api/devices/enrollments')?.body, { platform: 'linux', architecture: 'x86_64', delivery: 'registration' })
      s.list = { ...s.list, pending: [] }
      await page.getByText(/no longer waiting/).waitFor({ timeout: AFTER_NEXT_POLL_MS })
      await page.getByRole('button', { name: 'Generate installer' }).click()
      await page.locator('.devices-commands').filter({ hasText: 'chmod +x' }).waitFor()
      await context.close()
    })

    await check(`${label}: plain HTTP explains, links to HTTPS, still offers the root, and generates nothing`, async () => {
      const s = state()
      s.support = { ...supportOk, https: false }
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await openRail(page)
      await page.getByRole('button', { name: /Add device/ }).click()
      await page.getByRole('heading', { name: 'Open this page over HTTPS' }).waitFor()
      assert.equal(await page.getByRole('link', { name: 'Open https://harness.example.internal/' }).getAttribute('href'), 'https://harness.example.internal/')
      assert.equal(await page.getByRole('link', { name: 'Download root certificate' }).first().getAttribute('href'), withContext('/api/https/ca-certificate?generation=1'))
      await page.getByText(rootPrint, { exact: false }).first().waitFor()
      assert.equal(await page.getByRole('button', { name: 'Generate installer' }).isDisabled(), true)
      assert.equal(await page.getByRole('button', { name: 'Already installed? Download registration file' }).isDisabled(), true)
      await shot(page, `${label}-devices-http`)
      await context.close()
    })

    await check(`${label}: no companion hostname: unavailable, devices unreachable, and a way to Settings`, async () => {
      const s = state()
      s.support = { ...supportOk, available: false, code: 'companion_hostname_missing', reason: 'Save a companion hostname in Settings > HTTPS first.', targets: [] }
      s.list.devices = [devRow({ online: false })]
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await page.getByRole('heading', { name: 'Devices are unavailable' }).waitFor()
      await page.getByText('Save a companion hostname in Settings > HTTPS first.').waitFor()
      await page.getByRole('table', { name: 'Registered devices' }).getByText('Unreachable').waitFor()
      await shot(page, `${label}-devices-unavailable`)
      await page.getByRole('button', { name: 'Open Settings → HTTPS' }).click()
      await page.getByLabel('Companion hostname').waitFor()
      await context.close()
    })

    await check(`${label}: pending setups stay out of the device list and can be discarded`, async () => {
      const s = state()
      s.list = { devices: [], pending: [pendingRow({ setupSha256: digest, setupDownloadedAt: stamp })] }
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await page.getByText('No devices registered').waitFor()
      await openRail(page)
      await page.getByRole('button', { name: /Add device/ }).click()
      await page.getByRole('heading', { name: 'Unused setups' }).waitFor()
      await page.getByRole('button', { name: 'Discard Windows x64 setup' }).click()
      await page.getByRole('button', { name: 'Confirm discard' }).click()
      await page.waitForFunction(() => !document.body.innerText.includes('Unused setups'))
      assert.ok(s.writes.some((write) => write.method === 'DELETE' && write.pathname === `/api/devices/${pendingDeviceId}`))
      await context.close()
    })

    await check(`${label}: conversation Node dropdown saves, shows offline and removed, and locks during a run`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      await page.goto(origin)
      await page.getByRole('heading', { name: 'Fixture conversation' }).waitFor()
      const node = page.locator('#conversation-node')
      await node.waitFor()
      assert.deepEqual(await node.locator('option').allTextContents(), ['Harness', 'dev-01 (online)', 'laptop (offline)'])
      assert.equal(await node.inputValue(), '')
      assert.equal(await noPageOverflow(page), true)
      await shot(page, `${label}-chat-node`)
      await node.selectOption(offlineId)
      await page.getByText(/laptop is offline.*nothing falls back to Harness/).waitFor()
      assert.deepEqual(s.writes.find((write) => write.pathname.endsWith('/node-selection'))?.body, { nodeId: offlineId })
      await context.close()

      const removed = state()
      const gone = nodeOf(offlineId, 'laptop', { state: 'revoked', removed: true, online: false, desktop: null })
      removed.selection = { ...removed.selection, nodeId: offlineId, node: gone, options: [harnessNode, gone] }
      const second = await open(browser, origin, width, height, removed)
      await second.page.goto(origin)
      await second.page.locator('#conversation-node').waitFor()
      assert.equal(await second.page.locator('#conversation-node option:checked').textContent(), 'laptop (removed)')
      assert.equal(await second.page.locator('#conversation-node').isDisabled(), false, 'a removed selection can always be changed')
      await second.page.getByText(/laptop was removed.*nothing runs anywhere else/).waitFor()
      await second.context.close()

      const running = state()
      running.run = 'running'
      const third = await open(browser, origin, width, height, running)
      await third.page.goto(origin)
      await third.page.locator('#conversation-node').waitFor()
      await third.page.waitForFunction(() => document.querySelector('#conversation-node')?.disabled === true)
      await third.context.close()
    })

    const forcePoll = (page) => page.evaluate(() => {
      const setHidden = (hidden) => { Object.defineProperty(document, 'hidden', { configurable: true, get: () => hidden }); document.dispatchEvent(new Event('visibilitychange')) }
      setHidden(true)
      setHidden(false)
    })

    await check(`${label}: a read during a save neither drops the save's answer nor brings the old node back`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      let release
      const held = new Promise((resolve) => { release = resolve })
      await page.route(`**/api/conversations/${conversationId}/node-selection`, async (route) => {
        if (route.request().method() === 'PUT') await held
        await route.fallback()
      })
      await page.goto(origin)
      const node = page.locator('#conversation-node')
      await node.waitFor()
      await node.selectOption(offlineId)
      await page.waitForFunction(() => document.querySelector('#conversation-node')?.disabled === true)
      await forcePoll(page)
      await page.waitForTimeout(150)
      release()
      await page.waitForFunction(() => document.querySelector('#conversation-node')?.disabled === false)
      await page.waitForTimeout(150)
      assert.equal(await node.inputValue(), offlineId)
      await context.close()
    })

    await check(`${label}: a selection the page can no longer reread says so`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      await page.goto(origin)
      const node = page.locator('#conversation-node')
      await node.waitFor()
      await page.route(`**/api/conversations/${conversationId}/node-selection`, (route) => route.fulfill({ status: 503, json: { error: 'Node state unavailable.' } }))
      await forcePoll(page)
      await page.getByText(/may be out of date.*Node state unavailable\./).waitFor()
      await page.unroute(`**/api/conversations/${conversationId}/node-selection`)
      await forcePoll(page)
      await page.getByText(/may be out of date/).waitFor({ state: 'detached' })
      await context.close()
    })

    await check(`${label}: a fixed conversation is read-only with its reason; none is shown when hidden`, async () => {
      const s = state()
      s.selection = { ...s.selection, source: 'binding', editable: false, reason: 'Change it in this binding’s settings.', scope: 'fixed', nodeId: deviceId, node: nodeOf(deviceId, 'dev-01'), options: [nodeOf(deviceId, 'dev-01')] }
      const { page, context } = await open(browser, origin, width, height, s)
      await page.goto(origin)
      await page.locator('#conversation-node').waitFor()
      assert.equal(await page.locator('#conversation-node').isDisabled(), true)
      await page.getByText('Change it in this binding’s settings.').waitFor()
      await context.close()

      const hidden = state()
      hidden.selection = { ...hidden.selection, hidden: true, options: [harnessNode] }
      const second = await open(browser, origin, width, height, hidden)
      const read = second.page.waitForResponse((response) => response.url().endsWith('/node-selection'))
      await second.page.goto(origin)
      await second.page.getByRole('heading', { name: 'Fixture conversation' }).waitFor()
      await read
      await second.page.waitForTimeout(100)
      assert.equal(await second.page.locator('#conversation-node').count(), 0)
      await second.context.close()
    })

    await check(`${label}: a node list that cannot be read keeps the saved node and is not a form error`, async () => {
      const s = state()
      const gone = nodeOf(deviceId, 'dev-01')
      s.jobs = [cronJob({ nodeId: deviceId, node: gone })]
      const { page, context } = await open(browser, origin, width, height, s)
      await page.route('**/api/nodes*', (route) => route.fulfill({ status: 503, json: { error: 'Node list unavailable.', code: 'unavailable' } }))
      await go(page, origin, 'cron')
      await openRail(page)
      await page.locator('.cron-job-row').first().click()
      await page.getByText('Node list unavailable.').waitFor()
      assert.equal(await page.locator('#cron-node').inputValue(), deviceId)
      assert.equal(await page.locator('#cron-node option:checked').textContent(), 'dev-01 (online)')
      assert.equal(await page.locator('.cron-editor .field-error').count(), 0)
      await context.close()
    })

    await check(`${label}: cron form writes its node only when changed, and shows a removed node`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'cron')
      await openRail(page)
      await page.locator('.cron-job-row').first().click()
      const node = page.locator('#cron-node')
      await node.waitFor()
      await page.locator('#cron-node option', { hasText: 'dev-01 (online)' }).waitFor({ state: 'attached' })
      await shot(page, `${label}-cron-node`)
      await page.getByRole('button', { name: 'Save job' }).click()
      await page.getByText('Scheduled job updated.').waitFor()
      assert.equal('nodeId' in s.writes.find((write) => write.method === 'PUT').body, false, 'an unrelated save omits the node')
      s.writes.length = 0
      await node.selectOption(deviceId)
      await page.getByRole('button', { name: 'Save job' }).click()
      await page.waitForFunction(() => document.body.innerText.includes('Scheduled job updated.'))
      await page.waitForTimeout(100)
      assert.equal(s.writes.find((write) => write.method === 'PUT').body.nodeId, deviceId)
      await context.close()
      assert.deepEqual(s.errors, [])

      const removed = state()
      const gone = nodeOf(offlineId, 'laptop', { state: 'revoked', removed: true, online: false, desktop: null })
      removed.jobs = [cronJob({ nodeId: offlineId, node: gone })]
      removed.nodes = [harnessNode, gone]
      const second = await open(browser, origin, width, height, removed)
      await go(second.page, origin, 'cron')
      await openRail(second.page)
      assert.match(await second.page.locator('.cron-job-row').first().innerText(), /on laptop \(removed\)/, 'the list says a job cannot run')
      await second.page.locator('.cron-job-row').first().click()
      await second.page.locator('#cron-node option', { hasText: 'laptop (removed)' }).waitFor({ state: 'attached' })
      assert.equal(await second.page.locator('#cron-node').inputValue(), offlineId)
      await second.page.getByText(/laptop was removed/).waitFor()
      await second.context.close()
    })

    await check(`${label}: Settings has the companion hostname, its DNS hint, trust status, and clears only on purpose`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'settings')
      const field = page.getByLabel('Companion hostname')
      await field.waitFor()
      assert.equal(await field.inputValue(), 'harness-companion.example.internal')
      await page.getByText('172.16.8.19').waitFor()
      await page.getByText(/Generation 1 · Stable/).waitFor()
      await shot(page, `${label}-settings-https`)
      await page.getByRole('button', { name: 'Update hostname' }).click()
      await page.waitForFunction(() => document.body.innerText.includes('Managed HTTPS is ready.'))
      assert.deepEqual(s.writes.find((write) => write.method === 'PUT').body, { hostname: 'harness.example.internal' }, 'an unchanged companion hostname is omitted')
      s.writes.length = 0
      await field.fill('')
      await page.getByText(/clears the companion hostname/).waitFor()
      await page.getByRole('button', { name: 'Update hostname' }).click()
      await page.waitForFunction(() => document.querySelector('.https-settings .workspace-success'))
      assert.deepEqual(s.writes.find((write) => write.method === 'PUT').body, { hostname: 'harness.example.internal', companionHostname: null })
      await context.close()
      assert.deepEqual(s.errors, [])
    })

    await check(`${label}: a root transition shows the banner everywhere, with the new root and fingerprint`, async () => {
      const s = state()
      s.https.trust = { ...trustStable, phase: 'staging', transitionGeneration: 2, transitionStartedAt: stamp, transitionCutoverAt: '2027-11-02T00:00:00Z', downloadableGenerations: [1, 2] }
      s.support = { ...supportOk, roots: [{ generation: 1, sha256: rootPrint }, { generation: 2, sha256: newRootPrint }] }
      const { page, context } = await open(browser, origin, width, height, s)
      await page.goto(origin)
      const banner = page.locator('.root-transition-banner')
      await banner.waitFor()
      assert.match(await banner.innerText(), /Browsers and phones without a companion need the new root by hand/)
      assert.equal(await banner.getByRole('link', { name: 'Download new root' }).getAttribute('href'), withContext('/api/https/ca-certificate?generation=2'))
      await banner.getByText('Details and fingerprint').click()
      await banner.getByText(newRootPrint).waitFor()
      assert.match(await banner.innerText(), /Computers with a companion follow on their own/)
      assert.equal(await noPageOverflow(page), true)
      await shot(page, `${label}-banner-staging`)
      if (phone) assert.ok((await page.getByText('Details and fingerprint').boundingBox()) !== null)
      await context.close()
      assert.deepEqual(s.errors, [])

      const blocked = state()
      blocked.https.trust = { ...trustStable, phase: 'blocked', transitionGeneration: 2, failure: 'Certificate harness-tls did not become ready.', rotatorFailure: 'Job failed.', downloadableGenerations: [1, 2] }
      blocked.support = s.support
      const second = await open(browser, origin, width, height, blocked)
      await second.page.goto(origin)
      const alert = second.page.locator('.root-transition-banner')
      await alert.getByText(/blocked.*Certificate harness-tls did not become ready/).waitFor()
      await go(second.page, origin, 'settings')
      await second.page.locator('.https-settings').getByText(/The root replacement is blocked/).waitFor()
      await second.page.getByText(/root rotator’s last run failed: Job failed/).waitFor()
      await second.page.getByRole('link', { name: 'Download root generation 2' }).waitFor()
      await second.context.close()

      const stable = state()
      const third = await open(browser, origin, width, height, stable)
      await third.page.goto(origin)
      await third.page.getByRole('heading', { name: 'Fixture conversation' }).waitFor()
      assert.equal(await third.page.locator('.root-transition-banner').count(), 0)
      await third.context.close()
    })

    await check(`${label}: composer limits follow the catalog, the notice follows the model, and a 413 is shown`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      await page.goto(origin)
      await page.getByText('256 MiB each for images, video and WAV audio').waitFor({ state: 'attached' })
      const input = page.locator('.attachment-controls input[type="file"]')
      // Playwright's in-memory file limit keeps this small: sizes above it are covered by the unit tests.
      await input.setInputFiles({ name: 'clip.mp4', mimeType: 'video/mp4', buffer: Buffer.alloc(2 * MiB) })
      const notice = page.locator('.attachment-notice')
      await notice.filter({ hasText: /clip\.mp4 is over this model’s 1 MiB limit for video.*compressed when the model views it/ }).waitFor()
      await shot(page, `${label}-composer-notice`)
      await page.locator('#conversation-model').selectOption('large')
      await page.waitForFunction(() => document.querySelectorAll('.attachment-notice').length === 0)
      await page.getByRole('button', { name: 'Remove clip.mp4', exact: true }).waitFor()
      await context.close()

      const refused = state()
      refused.uploadRefusal = { error: 'report.bin is a 30 MiB document. Files that are not model media may be at most 25 MiB.', code: 'file_too_large' }
      const second = await open(browser, origin, width, height, refused)
      await second.page.goto(origin)
      await second.page.getByText('256 MiB each for images, video and WAV audio').waitFor({ state: 'attached' })
      await second.page.locator('.attachment-controls input[type="file"]').setInputFiles({ name: 'mislabelled.mp4', mimeType: 'video/mp4', buffer: Buffer.alloc(1024) })
      await second.page.getByRole('alert').filter({ hasText: /mislabelled\.mp4 was refused: report\.bin is a 30 MiB document/ }).waitFor()
      assert.equal(refused.uploads, 1, 'a refused file is not sent again')
      assert.equal(await second.page.getByText(/not confirmed|outcome is unknown/).count(), 0, 'a definite refusal is not reported as an unknown outcome')
      await shot(second.page, `${label}-composer-refused`)
      await second.context.close()
    })
  }

  for (const width of [1280, 1400, 1600]) {
    await check(`${width}px: every primary navigation label fits without scrolling`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, 900, s)
      await page.goto(origin)
      await page.getByRole('heading', { name: 'Fixture conversation' }).waitFor()
      const fits = await page.locator('.primary-navigation').evaluate((nav) => nav.scrollWidth <= nav.clientWidth + 1)
      assert.equal(fits, true)
      await shot(page, `width-${width}-navigation`)
      await context.close()
    })
  }

  await check('desktop: a multi-user binding on a device warns who can then run commands', async () => {
    const s = state()
    const { page, context } = await open(browser, origin, 1400, 1000, s)
    await go(page, origin, 'channel-bindings')
    await page.getByRole('button', { name: /Add binding|New binding/ }).first().click()
    const node = page.locator('#channel-binding-node')
    await node.waitFor()
    await page.locator('#channel-binding-node option', { hasText: 'dev-01 (online)' }).waitFor({ state: 'attached' })
    assert.equal(await node.inputValue(), '', 'defaults to Harness')
    assert.equal(await page.getByText(/Everyone allowed on this binding/).count(), 0)
    await node.selectOption(deviceId)
    await page.getByRole('checkbox', { name: 'Multi-user channel' }).check()
    await page.getByText(/Everyone allowed on this binding can then run commands on dev-01/).waitFor()
    await shot(page, 'desktop-binding-node')
    assert.equal(await page.locator('#channel-binding-node').locator('..').locator('.field-error').count(), 0)
    const restrict = page.getByRole('checkbox', { name: 'Restrict to this node only' })
    assert.equal(await restrict.isChecked(), true, 'restricted unless the owner says otherwise')
    const selectBox = await node.boundingBox()
    const restrictBox = await restrict.boundingBox()
    assert.ok(restrictBox.y > selectBox.y + selectBox.height - 1, 'the checkbox sits below the dropdown')
    await restrict.uncheck()
    await page.getByText(/Everyone allowed on this binding can then run commands on every device/).waitFor()
    await page.getByText(/unless the agent names another/).waitFor()
    assert.equal(await page.getByText(/can then run commands on dev-01/).count(), 0)
    await shot(page, 'desktop-binding-node-unrestricted')
    await context.close()
  })
} finally {
  await browser?.close()
  await server?.close()
  await fs.rm(output, { recursive: true, force: true })
}
console.log(JSON.stringify({ passed: results, failed: failures }, null, 2))
if (failures.length) process.exitCode = 1
