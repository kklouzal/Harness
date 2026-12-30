// The production-built App in Chromium against a mocked API: Devices page, conversation Node
// dropdown, binding and cron node options, Settings -> HTTPS, root transition banner, composer
// limits, the Devices SSH section, and the binding Tools section. Fixtures follow docs/api.md and
// docs/design/ssh-implementation.md. Never contacts a live service, and says nothing about the
// real server or real devices. Run: npm run test:companion (screenshots go to $COMPANION_UI_SHOTS).
import assert from 'node:assert/strict'
import fs from 'node:fs/promises'
import path from 'node:path'
import { createRequire } from 'node:module'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { attentionPage } from '../../scripts/attention-test-fixture.mjs'
import { bindingToolCatalog } from '../../scripts/companion-test-fixture.mjs'
import { conversationList } from '../../scripts/conversation-list-fixture.mjs'
import { authState, clientBootstrap, fixtureSessionContext, installSessionRoutes, installFetchEventStreams } from '../../scripts/session-test-fixture.mjs'
import { webAppBuild } from '../../scripts/web-build-fixture.mjs'
import { sectionPool } from '../../scripts/smoke-pool-fixture.mjs'

const withContext = (path) => `${path}${path.includes('?') ? '&' : '?'}sessionContext=${fixtureSessionContext}`

const root = fileURLToPath(new URL('../../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { preview } = await import(pathToFileURL(require.resolve('vite')).href)
const { chromium } = await import(pathToFileURL(path.join(root, 'src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')).href)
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
const voiceDeviceId = '66666666-6666-4666-8666-666666666667'
const voiceRevision = '66666666-6666-4666-8666-666666666668'
const laterVoiceRevision = '66666666-6666-4666-8666-666666666669'
const sshKeyId = 'abababab-0000-4000-8000-000000000001'
const sshHostId = 'cdcdcdcd-0000-4000-8000-000000000001'
const sshHost2Id = 'cdcdcdcd-0000-4000-8000-000000000002'
const hostPrint = `SHA256:${'h'.repeat(43)}`
const otherPrint = `SHA256:${'m'.repeat(43)}`
const sshPublicKey = 'ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFixtureKey'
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
const windowsTarget = { platform: 'windows', architecture: 'x86_64', format: 'executable', fileName: 'HarnessCompanionSetup-0.1.0-x64.exe', genericInstallerPath: '/api/devices/installers/windows/x86_64', genericInstallerFileName: 'HarnessCompanionSetup-0.1.0-x64-generic.exe', size: 31_000_000, sha256: 'c'.repeat(64), osMinimum: 'Windows 11', desktopBackends: ['windows-interactive'], browsers: ['edge', 'chrome'] }
const linuxTarget = { platform: 'linux', architecture: 'x86_64', format: 'executable', fileName: 'harness-companion-setup-0.1.0-x86_64', genericInstallerPath: '/api/devices/installers/linux/x86_64', genericInstallerFileName: 'harness-companion-setup-0.1.0-x86_64-generic', size: 29_000_000, sha256: 'e'.repeat(64), osMinimum: 'Ubuntu 26.04 or an up-to-date Arch Linux', desktopBackends: ['kde-plasma-x11', 'kde-plasma-wayland', 'gnome-wayland', 'hyprland', 'sway'], browsers: ['chrome', 'chromium'] }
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
const provider = { id: providerId, ownerUserId: owner, name: 'Fixture provider', type: 'tensorfold', baseUrl: 'http://fixture/v1', model: 'small', requestTimeoutSeconds: 60, enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: { baseUrl: 'http://fixture/v1' }, isDefaultChat: true, isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false, isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultSkillLearning: false, credential: { configured: false, kind: 'none', username: null } }
const settings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000, compactionEnableThinking: false, taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 }
const cronJob = (overrides = {}) => ({ id: '77777777-7777-4777-8777-777777777777', ownerUserId: owner, agentId, prompt: 'Check the system', intervalSeconds: 3600, maxRunDurationSeconds: 600, isolated: false, oneShot: false, nextRunAt: '2099-01-01T00:00:00Z', pending: false, revision: 1, createdAt: stamp, updatedAt: stamp, providerId, providerName: 'Fixture provider', selectedModel: 'small', reasoningEffort: null, lastRun: null, nodeId: null, node: harnessNode, ...overrides })
const channelField = (label) => ({ label, helpText: `${label} help.`, placeholder: null, required: true })
const channelPlugin = { type: 'cloak', displayName: 'Cloak', capabilityNames: ['inboundText', 'inboundGroupMessages'], configurationFields: [], bindingPresentation: { helpText: 'Bind a channel.', displayName: channelField('Display name'), allowedUsers: channelField('Allowed users'), direct: null, group: { label: 'Channel', helpText: 'A channel.', conversationId: channelField('Channel ID'), scopeId: null, threadId: null, subconversations: null }, discoverTopology: false } }

const sshKeyRow = (overrides = {}) => ({ id: sshKeyId, name: 'homelab', algorithm: 'ssh-ed25519', publicKey: sshPublicKey, fingerprint: `SHA256:${'k'.repeat(43)}`, origin: 'generated', createdAt: stamp, hosts: [], ...overrides })
const sshHostRow = (overrides = {}) => ({ id: sshHostId, name: 'core', address: '172.16.8.1', port: 22, username: 'admin', keyId: sshKeyId, keyName: 'homelab', platform: 'linux', tags: ['lab'], notes: '', enabled: true,
  hostKey: null, mismatch: null, lastStatus: null, lastCheckedAt: null, revision: 1, createdAt: stamp, updatedAt: stamp, ...overrides })
const pinned = (fingerprint = hostPrint) => ({ algorithm: 'ssh-ed25519', fingerprint, pinnedAt: stamp })
// What the server derives: each key's host names, each host's key name and state.
const sshKeyView = (s, key) => ({ ...key, hosts: s.ssh.hosts.filter((host) => host.keyId === key.id).map((host) => host.name).sort() })
const sshHostView = (s, host) => ({ ...host, keyName: s.ssh.keys.find((key) => key.id === host.keyId)?.name ?? host.keyName, state: !host.enabled ? 'disabled' : host.hostKey ? 'ready' : 'not_pinned' })
const sshRefusal = (error, code, field = null, detail = null) => ({ error, code, field, detail })

function state() {
  return {
    support: { ...supportOk }, list: { devices: [devRow()], pending: [] }, https: { ...httpsBase, companion: { ...companionStatus }, trust: { ...trustStable } },
    selection: { conversationId, source: 'web', editable: true, reason: null, hidden: false, scope: 'any_device', nodeId: null, node: harnessNode, options: [harnessNode, nodeOf(deviceId, 'dev-01'), nodeOf(offlineId, 'laptop', { online: false, desktop: null })] },
    nodes: [harnessNode, nodeOf(deviceId, 'dev-01')], jobs: [cronJob()], binding: null, writes: [], selectedModel: 'small', uploadRefusal: null, uploads: 0,
    run: 'succeeded', errors: [], voiceDevices: [],
    ssh: { available: true, unavailableReason: null, keys: [], hosts: [] }, sshPresented: hostPrint, sshAuth: 'ok', sshTests: [],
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
    if (pathname === '/api/devices/voice' && method === 'GET') return json({ devices: s.voiceDevices })
    if (pathname === '/api/devices/voice/conversations' && method === 'GET') {
      const available = url.searchParams.get('agentId') === agentId &&
        s.voiceDevices.every(item => item.conversationId !== conversationId || item.id === url.searchParams.get('deviceId'))
      return json(available ? [{ id: conversationId, title: 'Fixture conversation' }] : [])
    }
    if (pathname === '/api/devices/voice/tools') return json(bindingToolCatalog)
    if (pathname === '/api/devices/voice' && method === 'POST') {
      const { encryptionKey, ...fields } = request.postDataJSON()
      const row = { id: voiceDeviceId, revision: voiceRevision, ...fields, hasEncryptionKey: Boolean(encryptionKey), status: 'ready', lastError: null }
      s.voiceDevices.push(row)
      return json(row, 201)
    }
    if (pathname === `/api/devices/voice/${voiceDeviceId}` && method === 'PUT') {
      const { expectedRevision, ...fields } = request.postDataJSON()
      const current = s.voiceDevices[0]
      if (expectedRevision !== current.revision) return json({ error: 'The voice binding changed.' }, 409)
      const row = { ...current, ...fields, status: fields.continuousListening ? 'listening' : 'ready' }
      s.voiceDevices[0] = row
      return json(row)
    }
    if (pathname === `/api/devices/voice/${voiceDeviceId}` && method === 'DELETE') {
      if (url.searchParams.get('expectedRevision') !== s.voiceDevices[0]?.revision) return json({ error: 'The voice binding changed.' }, 409)
      s.voiceDevices = []
      return route.fulfill({ status: 204 })
    }
    if (pathname === '/api/devices/enrollments' && method === 'POST') {
      const body = request.postDataJSON()
      if (!s.support.https) return json({ error: 'Setup material contains a secret, so it is generated only over HTTPS.', code: 'https_required', httpsUrl: s.support.httpsUrl }, 403)
      s.list = { ...s.list, pending: [pendingRow({ platform: body.platform, architecture: body.architecture, delivery: body.delivery })] }
      return json({ enrollmentId, deviceId: pendingDeviceId, platform: body.platform, architecture: body.architecture, delivery: body.delivery, expiresAt: '2099-01-01T00:00:00Z', setupPath: `/api/devices/enrollments/${enrollmentId}/setup`, registrationPath: `/api/devices/enrollments/${enrollmentId}/registration`, fileName: body.delivery === 'installer' ? windowsTarget.fileName : null, unsigned: true }, 201)
    }
    if (pathname === '/api/devices/ssh' && method === 'GET') return json({ available: s.ssh.available, unavailableReason: s.ssh.unavailableReason, keys: s.ssh.keys.map((key) => sshKeyView(s, key)), hosts: s.ssh.hosts.map((host) => sshHostView(s, host)) })
    if (pathname === '/api/devices/ssh/keys' && method === 'POST') {
      const body = request.postDataJSON()
      if (s.ssh.keys.some((key) => key.name.toLowerCase() === body.name.trim().toLowerCase())) return json(sshRefusal('Another key already has this name.', 'name_taken', 'name'), 409)
      if (body.import?.privateKey.includes('ENCRYPTED') && !body.import.passphrase) return json(sshRefusal('This key is encrypted. Enter its passphrase.', 'key_passphrase_required', 'passphrase'), 400)
      const rsa = body.generate?.algorithm === 'rsa'
      const key = sshKeyRow({ id: `abababab-0000-4000-8000-${String(s.ssh.keys.length + 10).padStart(12, '0')}`, name: body.name.trim(), algorithm: rsa ? 'ssh-rsa' : 'ssh-ed25519',
        publicKey: rsa ? 'ssh-rsa AAAAB3NzaC1yc2EFixture' : 'ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAINewKey', origin: body.import ? 'imported' : 'generated' })
      s.ssh.keys.push(key)
      return json(sshKeyView(s, key), 201)
    }
    const sshKeyPath = /^\/api\/devices\/ssh\/keys\/([^/]+)$/.exec(pathname)
    if (sshKeyPath && method === 'PATCH') {
      const key = s.ssh.keys.find((item) => item.id === sshKeyPath[1])
      key.name = request.postDataJSON().name.trim()
      return json(sshKeyView(s, key))
    }
    if (sshKeyPath && method === 'DELETE') {
      const users = s.ssh.hosts.filter((host) => host.keyId === sshKeyPath[1]).map((host) => host.name)
      if (users.length > 0) return json(sshRefusal(`Hosts use this key: ${users.join(', ')}. Give them another key first.`, 'key_in_use', null, { hosts: users }), 409)
      s.ssh.keys = s.ssh.keys.filter((key) => key.id !== sshKeyPath[1])
      return route.fulfill({ status: 204 })
    }
    if (pathname === '/api/devices/ssh/hosts' && method === 'POST') {
      const body = request.postDataJSON()
      if (s.ssh.hosts.some((host) => host.name === body.name)) return json(sshRefusal('Another host already has this name.', 'name_taken', 'name'), 409)
      const host = sshHostRow({ ...body, id: sshHost2Id, revision: 1 })
      s.ssh.hosts.push(host)
      return json(sshHostView(s, host), 201)
    }
    const sshHostPath = /^\/api\/devices\/ssh\/hosts\/([^/]+)(\/test)?$/.exec(pathname)
    const sshHost = sshHostPath && s.ssh.hosts.find((host) => host.id === sshHostPath[1])
    if (sshHostPath && !sshHost) return json(sshRefusal('That SSH host does not exist.', 'not_found'), 404)
    if (sshHostPath && !sshHostPath[2] && method === 'PUT') {
      const { expectedRevision, ...body } = request.postDataJSON()
      if (expectedRevision !== sshHost.revision) return json(sshRefusal('This host changed since it was loaded. Reload and try again.', 'revision_conflict', null, { revision: sshHost.revision }), 409)
      if (body.address !== sshHost.address || body.port !== sshHost.port) sshHost.hostKey = null
      Object.assign(sshHost, body, { revision: sshHost.revision + 1 })
      return json(sshHostView(s, sshHost))
    }
    if (sshHostPath && !sshHostPath[2] && method === 'DELETE') {
      s.ssh.hosts = s.ssh.hosts.filter((host) => host.id !== sshHost.id)
      return route.fulfill({ status: 204 })
    }
    if (sshHostPath?.[2] && method === 'POST') {
      // Section 4: an unconfirmed key ends the test before authentication; a matching acceptFingerprint pins it first.
      const accept = request.postData() ? request.postDataJSON().acceptFingerprint : null
      s.sshTests.push(accept ?? null)
      const presented = { algorithm: 'ssh-ed25519', fingerprint: s.sshPresented }
      if (sshHost.hostKey?.fingerprint !== presented.fingerprint && accept !== presented.fingerprint)
        return json({ status: 'host_key_unconfirmed', hostKey: presented, pinned: sshHost.hostKey !== null, matches: false, auth: null, error: null, host: sshHostView(s, sshHost) })
      if (accept === presented.fingerprint) Object.assign(sshHost, { hostKey: pinned(presented.fingerprint), mismatch: null, revision: sshHost.revision + 1 })
      const ok = s.sshAuth === 'ok'
      Object.assign(sshHost, { lastStatus: ok ? 'ok' : 'auth_refused', lastCheckedAt: stamp })
      return json({ status: ok ? 'ok' : 'auth_refused', hostKey: presented, pinned: true, matches: true, auth: ok ? 'ok' : 'refused',
        error: ok ? null : 'The host refused key homelab. Install its public key for admin.', host: sshHostView(s, sshHost) })
    }
    // Devices → device → Used by.
    if (/^\/api\/devices\/[^/]+\/usage$/.test(pathname) && method === 'GET') return json(s.usage ?? {
      conversations: { count: 0, items: [] }, bindings: { count: 0, items: [] }, cronJobs: { count: 0, items: [] } })
    // Device protections: the details pane reads the device's approved folders (scripts/test-device-confirmations.mjs edits them).
    if (/^\/api\/devices\/[^/]+\/approved-folders$/.test(pathname) && method === 'GET') return json({ deviceId: pathname.split('/')[3], os: 'linux', home: '/home/me',
      folders: [{ path: '/home/me/Harness', createdBy: 'default', createdAt: stamp }], defaults: ['/home/me/Harness', '/tmp', '/var/tmp'], maxFolders: 64, revision: 1 })
    const discard = /^\/api\/devices\/([^/]+)\/enrollments\/([^/]+)$/.exec(pathname)
    if (discard && method === 'DELETE') {
      const pending = s.list.pending.find(row => row.deviceId === discard[1] && row.enrollmentId === discard[2])
      if (!pending) return json({ error: 'This setup is no longer pending.' }, 404)
      s.list = { ...s.list, pending: s.list.pending.filter(row => row !== pending) }
      return route.fulfill({ status: 204 })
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
    if (pathname === '/api/agents') return json([{ id: agentId, ownerUserId: owner, name: 'Fixture agent', systemPrompt: 'Prompt', stepLimit: null, gender: null }])
    if (pathname === '/api/conversations') return json(conversationList(url, [{ id: conversationId, ownerUserId: owner, agentId, title: 'Fixture conversation', providerId, providerName: 'Fixture provider', selectedModel: s.selectedModel, reasoningEffort: null, projectId: null, parentConversationId: null }]))
    if (pathname === `/api/conversations/${conversationId}/provider-selection`) {
      s.selectedModel = request.postDataJSON().model
      return json({ id: conversationId, ownerUserId: owner, agentId, title: 'Fixture conversation', providerId, providerName: 'Fixture provider', selectedModel: s.selectedModel, reasoningEffort: null, projectId: null, parentConversationId: null })
    }
    if (pathname === `/api/conversations/${conversationId}/runs`) return json(s.run === 'running' ? [{ id: '88888888-8888-4888-8888-888888888888', ownerUserId: owner, conversationId, status: 'running', createdAt: stamp, startedAt: stamp, completedAt: null, error: null, promptTokens: null, completionTokens: null, totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null, providerId, providerName: 'Fixture provider', providerModel: 'small', providerReasoningEffort: null }] : [])
    if (pathname === `/api/conversations/${conversationId}/history-window`) return json({ fromRunId: null })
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
    if (pathname === '/api/provider/status') return json({ provider: 'Fixture', model: 'small', status: 'reachable', contextMaximum: 8192, contextCapabilityStatus: 'available', compatibilityStatus: 'compatible', reservedCompletionTokens: 4096, exactPromptCountingStatus: 'not_probed', providerRuntime: null })
    if (pathname === `/api/providers/${providerId}/status`) return json({ providerId, status: 'reachable', metadata: null })
    if (pathname === '/api/health/live') return json({ status: 'live' })
    if (pathname === '/api/health/ready') return json({ status: 'ready', database: 'ready' })
    if (pathname === '/api/me') return json({ id: owner, displayName: 'Fixture user' })
    if (pathname === '/api/push/configuration') return json({ available: false, publicKey: null, reminderSeconds: 900, secureContextRequired: true })
    if (pathname === '/api/notifications/state/v2') return json(attentionPage(url))
    if (pathname === '/api/skills/settings') return json({ mode: 'disabled' })
    if (pathname === '/api/storage') return route.fulfill({ status: 503, json: { error: 'Not part of this fixture.' } })
    if (pathname === `/api/agents/${agentId}/cron-delivery-channels`) return json({ items: [] })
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
    if (pathname === '/api/channel-bindings/tools') return json(bindingToolCatalog)
    if (pathname === '/api/projects') return json([])
    return json({ error: `No fixture for ${method} ${pathname}` }, 404)
  })
  await installSessionRoutes(page, {
    auth: () => {
      const session = authState()
      return s.role ? { ...session, user: { ...session.user, role: s.role } } : session
    },
    bootstrap: () => clientBootstrap({ https: { hostname: s.https.hostname, httpsUrl: s.https.httpsUrl, trust: s.https.trust, roots: s.support.roots } }),
  })
  return { page, context }
}

const results = []
const failures = []
// Each check opens its own context with its own fixture state, so the checks run concurrently
// (scripts/smoke-pool-fixture.mjs); `check` only adds one to the pool, which the run settles before it closes the browser.
const checks = sectionPool()
function check(name, run) {
  checks.add(async () => { try { await run(); results.push(name) } catch (error) { failures.push(`${name}: ${error.message}`) } })
}
const go = async (page, origin, view) => { await page.goto(`${origin}/#/${view}`); }
const noPageOverflow = (page) => page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1)
const shot = async (page, name) => { if (shots) await page.screenshot({ path: path.join(shots, `${name}.png`), fullPage: false }) }

const app = await webAppBuild('harness-companion-ui-'), { output } = app
let browser, server
try {
  await app.build()
  server = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const origin = 'http://127.0.0.1:' + server.httpServer.address().port

  for (const [label, width, height] of [['desktop', 1400, 1000], ['phone', 390, 844]]) {
    const phone = label === 'phone'
    // On a phone the conversation's node sits in a sheet behind one button, with its provider, model and thinking.
    const openConversationSettings = async (page) => { if (phone) await page.locator('.conversation-settings-toggle').click() }
    // A phone shows one pane: its switch reveals the rail, unless the view already opened on it (nothing selected yet).
    const openRail = async (page) => {
      if (!phone) return
      const pane = page.locator('.workspace-pane-switch > button')
      await pane.waitFor()
      if (!/^Hide /.test((await pane.textContent()) ?? '')) await pane.click()
    }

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
      // The removed row's button is gone: focus goes to the rail's All devices row, or at phone width to the pane.
      await page.waitForFunction((phone) => phone ? document.activeElement?.getAttribute('aria-labelledby') === 'devices-content-title' : document.activeElement?.hasAttribute('data-devices-all'), phone)
        .catch(() => assert.fail('focus is kept after a removal'))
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
      // Nothing is set to the device yet, and the page says how something comes to be.
      const usedBy = page.getByRole('region', { name: 'Used by' })
      await usedBy.getByText('Nothing is set to this device.').waitFor()
      await context.close()
    })

    await check(`${label}: Used by lists what is set to the device, and removing it says what is left behind`, async () => {
      const s = state()
      s.usage = {
        conversations: { count: 22, items: [{ id: conversationId, agentId, title: 'Nightly backups' }] },
        bindings: { count: 1, items: [{ id: '77777777-7777-4777-8777-777777777777', name: 'Ops room' }] },
        cronJobs: { count: 2, items: [{ id: '88888888-8888-4888-8888-888888888881', conversationTitle: 'Disk report', prompt: 'Report free space' },
          { id: '88888888-8888-4888-8888-888888888882', conversationTitle: 'Updates', prompt: 'List pending updates' }] },
      }
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await page.getByRole('button', { name: 'dev-01', exact: true }).first().click()
      const usedBy = page.getByRole('region', { name: 'Used by' })
      await usedBy.getByRole('button', { name: 'Nightly backups' }).waitFor()
      await usedBy.getByText('and 21 more').waitFor()
      await usedBy.getByText('Ops room').waitFor()
      await usedBy.getByText('Report free space').waitFor()
      assert.equal(await usedBy.getByRole('link', { name: 'Open Channel Bindings' }).getAttribute('href'), '#/channel-bindings')
      assert.equal(await usedBy.getByRole('link', { name: 'Open Cron' }).getAttribute('href'), '#/cron')
      await page.getByText('Still set to it: 22 conversations, 1 channel binding and 2 cron jobs (listed under Used by); they fail until changed.').waitFor()
      await usedBy.scrollIntoViewIfNeeded()
      await shot(page, `${label}-devices-used-by`)
      // Following a link leaves Devices, and the link with it: focus goes to the view it opened, not to the page top.
      await usedBy.getByRole('link', { name: 'Open Cron' }).focus()
      await page.keyboard.press('Enter')
      await page.locator('[data-view="cron"]').waitFor()
      await page.waitForFunction(() => document.activeElement?.id === 'workspace').catch(() => assert.fail('Focus should follow the link to the workspace'))
      await context.close()
    })

    await check(`${label}: Add device states the consequences, the matrix, unsigned state, then the file, digest and fingerprint`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await openRail(page)
      await page.getByRole('button', { name: /Add device/ }).click()
      await page.getByRole('heading', { name: 'What adding a computer means' }).waitFor()
      for (const text of ['Your Harness account can run commands on it', 'A command running on it can reach Harness', 'Its screen contents leave it', 'It will trust the Harness root', 'Keep it on your LAN', 'unsigned package', 'Windows 11', 'KDE Plasma on X11 (Ubuntu)', 'Sway (Arch)', 'Edge, Chrome', rootPrint])
        assert.ok(await page.getByText(text, { exact: false }).count() > 0, text)
      assert.equal(await page.locator('.devices-generic-installer').evaluate(element => element.scrollWidth <= element.clientWidth), true,
        'the installer name and checksum fit the setup panel')
      await shot(page, `${label}-devices-add`)
      const delayedList = Promise.withResolvers()
      await page.route('**/api/devices', async route => {
        await delayedList.promise
        await route.fallback()
      })
      try {
        await page.getByRole('button', { name: 'Generate installer' }).click()
        await page.getByText('Checking the new setup…').waitFor()
        assert.equal(await page.getByText(/no longer pending|used or discarded/).count(), 0)
      } finally { delayedList.resolve() }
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
      // The setup became a registered computer since the last list. Never fall back to device removal.
      await page.route(`**/api/devices/${pendingDeviceId}/enrollments/${enrollmentId}`, async route => {
        s.list = { devices: [devRow({ id: pendingDeviceId })], pending: [] }
        await route.fallback()
      })
      await page.getByRole('button', { name: 'Discard Windows x64 setup' }).click()
      await page.getByRole('button', { name: 'Confirm discard' }).click({ delay: 550 })
      const refused = page.getByRole('alert').filter({ hasText: 'This setup is no longer pending.' })
      await refused.waitFor()
      assert.equal(await refused.evaluate(element => {
        const rect = element.getBoundingClientRect()
        return rect.top >= 0 && rect.bottom <= innerHeight && element.contains(document.elementFromPoint(rect.x + rect.width / 2, rect.y + rect.height / 2))
      }), true, 'the refusal is visible without scrolling back up through setup')
      await refused.getByRole('button', { name: 'Dismiss' }).click()
      await refused.waitFor({ state: 'detached' })
      assert.deepEqual(s.writes.filter(write => write.method === 'DELETE').map(write => write.pathname),
        [`/api/devices/${pendingDeviceId}/enrollments/${enrollmentId}`])
      assert.equal(s.list.devices.length, 1)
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
      await page.getByText('On Arch Linux, do this first').click()
      await page.getByText('hl.on("hyprland.start"', { exact: false }).waitFor()
      const created = page.locator('.devices-created')
      assert.match(await created.innerText(), /only after someone at that computer turns on Direct control/)
      assert.equal(await created.evaluate(element => element.scrollWidth <= element.clientWidth), true, 'the commands scroll inside their own boxes')
      await shot(page, `${label}-devices-arch-steps`)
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

    await check(`${label}: SSH and voice are reachable from an empty companion inventory`, async () => {
      const s = state()
      s.list.devices = []
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await page.getByRole('button', { name: 'Add device', exact: true }).waitFor()
      await page.getByRole('button', { name: 'Manage SSH keys' }).click()
      await page.getByRole('heading', { name: 'Your SSH keys' }).waitFor()
      await openRail(page)
      await page.getByRole('button', { name: /^All devices/ }).click()
      await page.getByRole('button', { name: 'Manage voice satellites' }).click()
      await page.getByRole('button', { name: 'Set up a satellite' }).click()
      await page.getByRole('heading', { name: 'New private voice binding' }).waitFor()
      assert.deepEqual(s.writes, [])
      await context.close()
      assert.deepEqual(s.errors, [])
    })

    await check(`${label}: an unsupported deployment explains the restriction without prompting setup`, async () => {
      const s = state()
      s.list.devices = []
      s.support = { ...supportOk, available: false, code: 'kubernetes_required', reason: 'Devices require the Kubernetes deployment.' }
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await page.getByText('Devices require the Kubernetes deployment.').waitFor()
      await page.getByRole('button', { name: 'Manage voice satellites' }).waitFor()
      await page.getByRole('button', { name: 'Manage SSH keys' }).waitFor()
      assert.equal(await page.getByText('No devices registered').count(), 0)
      assert.equal(await page.getByRole('button', { name: 'Add device', exact: true }).count(), 0)
      await openRail(page)
      await page.getByRole('button', { name: /Add device.*Setup unavailable/ }).click()
      await page.getByRole('table', { name: 'Supported platforms' }).waitFor()
      assert.equal(await page.getByRole('button', { name: 'Generate installer' }).isDisabled(), true)
      await context.close()
      assert.deepEqual(s.errors, [])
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
      await page.getByRole('button', { name: 'Add device', exact: true }).click()
      await page.getByRole('heading', { name: 'Unused setups' }).waitFor()
      await page.getByRole('button', { name: 'Discard Windows x64 setup' }).click()
      await page.getByRole('button', { name: 'Confirm discard' }).click({ delay: 550 })
      await page.waitForFunction(() => !document.body.innerText.includes('Unused setups'))
      assert.ok(s.writes.some((write) => write.method === 'DELETE' && write.pathname === `/api/devices/${pendingDeviceId}/enrollments/${enrollmentId}`))
      await context.close()
    })

    await check(`${label}: the SSH group lists keys and hosts, and the keys pane shows each key with its install steps`, async () => {
      const s = state()
      s.ssh.keys = [sshKeyRow()]
      s.ssh.hosts = [sshHostRow({ hostKey: pinned(), mismatch: { fingerprint: otherPrint, at: stamp }, lastStatus: 'host_key_changed', lastCheckedAt: stamp }),
        sshHostRow({ id: sshHost2Id, name: 'shed', platform: 'routeros', address: '172.16.9.4' })]
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await openRail(page)
      const group = page.getByRole('group', { name: 'SSH', exact: true })
      await group.getByRole('button', { name: /^core/ }).waitFor()
      assert.match(await group.getByRole('button', { name: /^core/ }).innerText(), /Host key changed/)
      assert.match(await group.getByRole('button', { name: /^shed/ }).innerText(), /Host key not confirmed · RouterOS/)
      await group.getByRole('button', { name: /^SSH keys/ }).click()
      await page.getByRole('heading', { name: 'Your SSH keys' }).waitFor()
      for (const text of [`SHA256:${'k'.repeat(43)}`, 'Ed25519 · generated by Harness']) assert.ok(await page.getByText(text, { exact: false }).count() > 0, text)
      assert.equal(await page.getByRole('textbox', { name: 'Public key for homelab' }).inputValue(), `${sshPublicKey} harness:homelab`)
      await page.getByText('Install it on a host').click()
      const help = await page.locator('.ssh-install').innerText()
      assert.match(help, /echo 'restrict,pty ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIFixtureKey harness:homelab' >> ~\/\.ssh\/authorized_keys/)
      assert.match(help, /\/user ssh-keys import public-key-file=harness-homelab\.pub user=<user>/)
      assert.match(help, /administrators_authorized_keys/)
      assert.equal(await page.getByRole('link', { name: 'Download harness-homelab.pub' }).getAttribute('download'), 'harness-homelab.pub')
      assert.equal(await noPageOverflow(page), true, 'no horizontal page scroll')
      await shot(page, `${label}-ssh-keys`)
      await page.getByRole('button', { name: 'core', exact: true }).click()
      await page.getByRole('heading', { name: 'Test' }).waitFor()
      await page.getByRole('alert').filter({ hasText: 'The host presented a different key.' }).filter({ hasText: otherPrint }).waitFor()
      assert.equal(await noPageOverflow(page), true, 'no horizontal page scroll on the host page')
      await shot(page, `${label}-ssh-host-mismatch`)
      await context.close()
      assert.deepEqual(s.errors, [])
    })

    if (!phone) await check(`${label}: simultaneous SSH key drafts independently guard navigation`, async () => {
      const s = state()
      s.ssh.keys = [sshKeyRow()]
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      const rail = page.getByRole('group', { name: 'SSH', exact: true })
      await rail.getByRole('button', { name: /^SSH keys/ }).click()
      const generate = page.getByRole('region', { name: 'Generate a key' })
      const importing = page.getByRole('region', { name: 'Import a key' })
      const tryLeaving = async () => {
        await rail.getByRole('button', { name: /Add SSH host/ }).click()
        await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Keep editing' }).click()
      }
      await generate.getByLabel('Key name').fill('one')
      await tryLeaving()
      await importing.getByLabel('Private key', { exact: true }).fill('fixture draft')
      await generate.getByLabel('Key name').fill('')
      await tryLeaving()
      assert.equal(await importing.getByLabel('Private key', { exact: true }).inputValue(), 'fixture draft')
      await page.getByRole('button', { name: 'Rename homelab' }).click()
      await page.getByLabel('New name').fill('updated')
      await importing.getByLabel('Private key', { exact: true }).fill('')
      await tryLeaving()
      await page.getByLabel('New name').press('Escape')
      await rail.getByRole('button', { name: /Add SSH host/ }).click()
      await page.getByRole('button', { name: 'Add host' }).waitFor()
      assert.deepEqual(s.writes, [])
      await context.close()
      assert.deepEqual(s.errors, [])
    })

    if (!phone) await check(`${label}: SSH keys are generated, imported (passphrase asked for), renamed, and deleted unless a host uses them`, async () => {
      const s = state()
      s.ssh.keys = [sshKeyRow()]
      s.ssh.hosts = [sshHostRow()]
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await page.getByRole('group', { name: 'SSH', exact: true }).getByRole('button', { name: /^SSH keys/ }).click()
      const generate = page.getByRole('region', { name: 'Generate a key' })
      await generate.getByLabel('Key name').fill('old-router')
      await generate.getByLabel('Type').selectOption('rsa')
      await generate.getByRole('button', { name: 'Generate key' }).click()
      await page.getByText('Key old-router generated.', { exact: false }).waitFor()
      assert.deepEqual(s.writes.at(-1), { method: 'POST', pathname: '/api/devices/ssh/keys', body: { name: 'old-router', generate: { algorithm: 'rsa' } } })
      await page.getByText('RSA · generated by Harness', { exact: false }).waitFor()

      const importing = page.getByRole('region', { name: 'Import a key' })
      assert.match(await importing.innerText(), /never shows either again/)
      await importing.getByLabel('Key name').fill('laptop')
      await importing.getByLabel('Private key', { exact: true }).fill('-----BEGIN OPENSSH PRIVATE KEY-----\nENCRYPTED\n-----END OPENSSH PRIVATE KEY-----')
      await importing.getByRole('button', { name: 'Import key' }).click()
      await importing.locator('.field-error', { hasText: 'Enter its passphrase.' }).waitFor()
      assert.equal(await importing.getByLabel(/Passphrase/).getAttribute('aria-invalid'), 'true')
      // The field the server named takes focus.
      await page.waitForFunction(() => document.activeElement?.getAttribute('type') === 'password' && document.activeElement.getAttribute('aria-invalid') === 'true').catch(() => assert.fail('focus moves to the passphrase'))
      assert.equal(await importing.getByLabel('Private key', { exact: true }).inputValue() !== '', true, 'a refused import keeps what was pasted')
      await importing.getByLabel(/Passphrase/).fill('correct horse')
      await importing.getByRole('button', { name: 'Import key' }).click()
      await importing.getByText(/Key laptop imported/).waitFor()
      // Import key was disabled while it worked: focus is back on it.
      await page.waitForFunction(() => document.activeElement?.textContent === 'Import key').catch(() => assert.fail('focus returns to Import key'))
      assert.deepEqual(s.writes.at(-1).body.import, { privateKey: '-----BEGIN OPENSSH PRIVATE KEY-----\nENCRYPTED\n-----END OPENSSH PRIVATE KEY-----', passphrase: 'correct horse' })
      assert.equal(await importing.getByLabel('Private key', { exact: true }).inputValue(), '', 'the private key leaves the page once imported')
      assert.equal(await importing.getByLabel(/Passphrase/).inputValue(), '')

      const file = importing.getByLabel('PuTTY private key file')
      const beforeFileImport = s.writes.length
      const picker = page.waitForEvent('filechooser')
      await importing.getByRole('button', { name: 'Import .ppk file' }).click()
      await (await picker).setFiles({ name: 'large.ppk', mimeType: 'text/plain', buffer: Buffer.alloc(50_000) })
      await importing.getByText('The .ppk file is too large to import.').waitFor()
      assert.equal(s.writes.length, beforeFileImport)
      const ppkText = 'PuTTY-User-Key-File-3: ssh-ed25519\r\nEncryption: aes256-cbc\r\nComment: ENCRYPTED fixture\r\n'
      await file.setInputFiles({ name: 'putty-laptop.ppk', mimeType: 'text/plain', buffer: Buffer.from(ppkText) })
      assert.equal(await importing.getByLabel('Key name').inputValue(), 'putty-laptop')
      await importing.getByText('putty-laptop.ppk', { exact: true }).waitFor()
      assert.ok(!(await importing.innerText()).includes('ENCRYPTED fixture'))
      await file.setInputFiles({ name: 'oversize.ppk', mimeType: 'text/plain', buffer: Buffer.alloc(50_000) })
      await importing.getByText('The .ppk file is too large to import.').waitFor()
      await importing.getByText('putty-laptop.ppk', { exact: true }).waitFor()
      assert.equal(await importing.getByRole('button', { name: 'Import key', exact: true }).isDisabled(), true)
      await importing.getByRole('button', { name: 'Keep selected file' }).click()
      assert.equal(s.writes.length, beforeFileImport)
      await importing.getByRole('button', { name: 'Import key', exact: true }).click()
      await importing.locator('.field-error', { hasText: 'Enter its passphrase.' }).waitFor()
      await importing.getByLabel(/Passphrase/).fill('fixture passphrase')
      await importing.getByRole('button', { name: 'Import key', exact: true }).click()
      await importing.getByText(/Key putty-laptop imported/).waitFor()
      assert.deepEqual(s.writes.at(-1).body, { name: 'putty-laptop', import: { privateKey: ppkText, passphrase: 'fixture passphrase' } })
      assert.equal(await importing.getByText('putty-laptop.ppk', { exact: true }).count(), 0)
      assert.equal(await importing.getByLabel(/Passphrase/).inputValue(), '')

      await page.getByRole('button', { name: 'Rename laptop', exact: true }).click()
      // The inline form opens with the cursor in it, and Escape closes it back to its button.
      await page.waitForFunction(() => document.activeElement?.tagName === 'INPUT' && document.activeElement.value === 'laptop')
      await page.keyboard.press('Escape')
      await page.waitForFunction(() => document.activeElement?.getAttribute('aria-label') === 'Rename laptop')
      assert.equal(await page.getByLabel('New name').count(), 0)
      await page.keyboard.press('Enter')
      await page.getByLabel('New name').fill('laptop-2')
      await page.getByRole('button', { name: 'Save name' }).click()
      await page.getByRole('button', { name: 'Rename laptop-2', exact: true }).waitFor()
      assert.deepEqual(s.writes.at(-1).body, { name: 'laptop-2' })
      assert.equal(s.writes.at(-1).method, 'PATCH')

      await page.getByRole('button', { name: 'Delete homelab', exact: true }).click()
      await page.getByRole('button', { name: 'Confirm delete homelab' }).click()
      await page.getByRole('alert').filter({ hasText: 'homelab is still used by core. Give that host another key first.' }).waitFor()
      await page.getByRole('button', { name: 'Delete laptop-2', exact: true }).click()
      await page.getByRole('button', { name: 'Confirm delete laptop-2' }).click()
      await page.getByText('Key laptop-2 deleted.').waitFor()
      await page.getByRole('button', { name: 'Rename laptop-2', exact: true }).waitFor({ state: 'detached' })
      await shot(page, `${label}-ssh-keys-managed`)
      await context.close()
      assert.deepEqual(s.errors, [])
    })

    if (!phone) await check(`${label}: Add SSH host needs a key, checks the name first, and posts the normalized host`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await page.getByRole('button', { name: /Add SSH host/ }).click()
      await page.getByText('Create or import a key first.').waitFor()
      assert.equal(await page.getByRole('button', { name: 'Add host' }).isDisabled(), true)
      await page.getByRole('button', { name: 'Open SSH keys' }).click()
      await page.getByRole('heading', { name: 'Your SSH keys' }).waitFor()
      await context.close()

      const withKey = state()
      withKey.ssh.keys = [sshKeyRow()]
      withKey.ssh.hosts = [sshHostRow({ id: sshHostId, name: 'taken' })]
      const second = await open(browser, origin, width, height, withKey)
      await go(second.page, origin, 'devices')
      await second.page.getByRole('button', { name: /Add SSH host/ }).click()
      const form = second.page.locator('.ssh-host-form')
      await form.getByLabel('Name', { exact: true }).fill('Core Router!')
      await form.getByRole('button', { name: 'Add host' }).click()
      await form.locator('.field-error', { hasText: /lowercase letters/ }).waitFor()
      assert.equal(withKey.writes.length, 0, 'nothing is sent before the form is valid')
      // The first field with an error takes focus.
      await second.page.waitForFunction(() => document.activeElement?.getAttribute('aria-invalid') === 'true')
      assert.equal(await second.page.evaluate(() => document.activeElement === document.querySelector('.ssh-host-form [aria-invalid="true"]')), true)
      assert.match(await form.innerText(), /The agent sees these notes/)
      await form.getByLabel('Name', { exact: true }).fill('taken')
      await form.getByLabel('Address').fill('172.16.8.1')
      await form.getByLabel('User name').fill('admin')
      await form.getByLabel('Platform').selectOption('routeros')
      await form.getByLabel('Tags').fill('Mikrotik, core core')
      await form.getByLabel('Notes').fill('Main router')
      await form.getByRole('button', { name: 'Add host' }).click()
      await form.locator('.field-error', { hasText: 'Another host already has this name.' }).waitFor()
      await form.getByLabel('Name', { exact: true }).fill('core')
      await form.getByRole('button', { name: 'Add host' }).click()
      await second.page.getByRole('heading', { name: 'Test' }).waitFor()
      assert.deepEqual(withKey.writes.at(-1), { method: 'POST', pathname: '/api/devices/ssh/hosts', body: { name: 'core', address: '172.16.8.1', port: 22, username: 'admin', keyId: sshKeyId, platform: 'routeros', tags: ['mikrotik', 'core'], notes: 'Main router', enabled: true } })
      await second.page.getByText('Not confirmed. Use Test to confirm it before anything can run.').waitFor()
      assert.match(await second.page.getByRole('group', { name: 'SSH', exact: true }).getByRole('button', { name: /^core/ }).innerText(), /Host key not confirmed/)
      await shot(second.page, `${label}-ssh-host-added`)
      await second.context.close()
      assert.deepEqual(withKey.errors, [])
    })

    if (!phone) await check(`${label}: a late SSH add updates the list without displacing a new unsaved host edit`, async () => {
      const s = state()
      s.ssh.keys = [sshKeyRow()]
      s.ssh.hosts = [sshHostRow()]
      const { page, context } = await open(browser, origin, width, height, s)
      const gate = Promise.withResolvers()
      await page.route('**/api/devices/ssh/hosts', async route => {
        await gate.promise
        await route.fallback()
      })
      try {
        await go(page, origin, 'devices')
        const rail = page.getByRole('group', { name: 'SSH', exact: true })
        await rail.getByRole('button', { name: /Add SSH host/ }).click()
        const form = page.locator('.ssh-host-form')
        await form.getByLabel('Name', { exact: true }).fill('spare')
        await form.getByLabel('Address').fill('spare.lan')
        await form.getByLabel('User name').fill('admin')
        await form.getByRole('button', { name: 'Add host' }).click()
        await form.getByRole('button', { name: 'Saving…' }).waitFor()
        assert.equal(await form.getByLabel('Address').isDisabled(), true)
        await rail.getByRole('button', { name: /^core/ }).click()
        const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
        await discard.getByRole('button', { name: 'Discard' }).click()
        await page.getByRole('button', { name: 'Save host' }).waitFor()
        await form.getByLabel('Notes').fill('New host draft')
        gate.resolve()
        await rail.getByRole('button', { name: /^spare/ }).waitFor()
        await rail.getByRole('button', { name: /^SSH keys/ }).click()
        await discard.getByRole('button', { name: 'Keep editing' }).click()
        assert.equal(await form.getByLabel('Notes').inputValue(), 'New host draft')
      } finally {
        gate.resolve()
        await context.close()
      }
      assert.deepEqual(s.errors, [])
    })

    if (!phone) await check(`${label}: Test asks to confirm the host key, trusts it on request, then reports the sign-in`, async () => {
      const s = state()
      s.ssh.keys = [sshKeyRow()]
      s.ssh.hosts = [sshHostRow()]
      s.sshAuth = 'refused'
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await page.getByRole('group', { name: 'SSH', exact: true }).getByRole('button', { name: /^core/ }).click()
      await page.getByRole('button', { name: 'Test connection' }).click()
      const outcome = page.locator('.ssh-test-outcome')
      await outcome.getByRole('heading', { name: 'Confirm the host key' }).waitFor()
      assert.match(await outcome.innerText(), new RegExp(`${hostPrint}[\\s\\S]*ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key\\.pub`))
      assert.deepEqual(s.sshTests, [null], 'the first test sends no fingerprint')
      await shot(page, `${label}-ssh-test-confirm`)
      await outcome.getByRole('button', { name: 'Trust this key' }).click()
      await page.getByText(/core refused the key homelab/).waitFor()
      assert.deepEqual(s.sshTests, [null, hostPrint])
      assert.deepEqual(s.writes.at(-1).body, { acceptFingerprint: hostPrint })
      assert.equal(await page.getByRole('textbox', { name: 'Public key for homelab' }).inputValue(), `${sshPublicKey} harness:homelab`)
      await page.locator('.https-certificate-details').getByText(hostPrint).waitFor()
      // Pinned, but the key was refused: neither the status nor the rail calls the host Ready.
      const sshStatus = page.getByRole('region', { name: 'Status' }).locator('.status-chip')
      assert.equal(await sshStatus.innerText(), 'Key refused')
      const sshRailRow = page.getByRole('group', { name: 'SSH', exact: true }).getByRole('button', { name: /^core/ })
      assert.match(await sshRailRow.evaluate((row) => row.textContent), /Key refused/)
      s.sshAuth = 'ok'
      await page.getByRole('button', { name: 'Test connection' }).click()
      await page.getByText('Connected and authenticated as admin@172.16.8.1:22.').waitFor()
      await sshStatus.filter({ hasText: 'Ready' }).waitFor()
      assert.deepEqual(s.sshTests, [null, hostPrint, null])
      // Unsaved edits to the host are asked about before another pane replaces them; Keep editing leaves both as they were.
      await page.locator('.ssh-host-form').getByLabel('Notes').fill('Half-written note')
      await sshRailRow.click()
      assert.equal(await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).count(), 0)
      await page.getByRole('group', { name: 'SSH', exact: true }).getByRole('button', { name: /^SSH keys/ }).click()
      const discard = page.getByRole('dialog', { name: 'Discard unsaved changes?' })
      await discard.getByRole('button', { name: 'Keep editing' }).click()
      assert.equal(await page.locator('.ssh-host-form').getByLabel('Notes').inputValue(), 'Half-written note')
      // Leaving Devices for another view would drop the form with the view: the shell asks the same question, whichever
      // way the view changes (navigation, Go to, Back), and Keep editing leaves the view, its address and the edit alone.
      const viewButton = (name) => page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name, exact: true })
      await viewButton('Help').click()
      await discard.getByRole('button', { name: 'Keep editing' }).click()
      assert.equal(new URL(page.url()).hash, '#/devices')
      assert.equal(await page.locator('.ssh-host-form').getByLabel('Notes').inputValue(), 'Half-written note')
      await page.keyboard.press('Control+k')
      await page.getByRole('dialog', { name: 'Go to' }).getByRole('combobox').fill('help')
      await page.keyboard.press('Enter')
      await discard.getByRole('button', { name: 'Discard' }).click()
      await page.locator('[data-view="help"]').waitFor()
      assert.equal(new URL(page.url()).hash, '#/help')
      // Back in Devices the pane starts over; a clean view is left without a question.
      await viewButton('Devices').click()
      await page.getByRole('group', { name: 'SSH', exact: true }).getByRole('button', { name: /^core/ }).click()
      await page.getByRole('button', { name: 'Test connection' }).waitFor()
      await viewButton('Help').click()
      await page.locator('[data-view="help"]').waitFor()
      assert.equal(await discard.count(), 0)
      await viewButton('Devices').click()
      await page.getByRole('group', { name: 'SSH', exact: true }).getByRole('button', { name: /^core/ }).click()
      await page.locator('.ssh-host-form').getByLabel('Notes').fill('Half-written note')
      // Back would leave for Help: the address is put back while the question is open.
      await page.goBack()
      await discard.getByRole('button', { name: 'Keep editing' }).click()
      assert.equal(new URL(page.url()).hash, '#/devices')
      assert.equal(await page.locator('.ssh-host-form').getByLabel('Notes').inputValue(), 'Half-written note')
      await page.getByRole('group', { name: 'SSH', exact: true }).getByRole('button', { name: /^SSH keys/ }).click()
      await discard.getByRole('button', { name: 'Discard' }).click()
      await page.getByRole('heading', { name: 'Your SSH keys' }).waitFor()
      // A clean form asks nothing.
      await page.getByRole('group', { name: 'SSH', exact: true }).getByRole('button', { name: /^core/ }).click()
      await page.getByRole('button', { name: 'Test connection' }).waitFor()
      assert.equal(await discard.count(), 0)
      // A pinned host presenting another key: the old pin is named beside the new one.
      s.sshPresented = otherPrint
      await page.getByRole('button', { name: 'Test connection' }).click()
      await outcome.getByRole('alert').filter({ hasText: hostPrint }).filter({ hasText: 'This is not the key confirmed on' }).waitFor()
      await outcome.getByText(otherPrint).waitFor()
      // The pin bumped the revision; an untouched settings form follows it and saves without a conflict.
      await page.locator('.ssh-host-form').getByLabel('Notes').fill('Pinned now')
      await page.getByRole('button', { name: 'Save host' }).click()
      await page.getByText('Host saved.').waitFor()
      assert.equal(s.writes.at(-1).body.expectedRevision, 2)
      // The outcome was for the address it used: a host saved with another address has not been tested.
      await outcome.waitFor()
      await page.locator('.ssh-host-form').getByLabel('Address').fill('172.16.8.9')
      await page.getByRole('button', { name: 'Save host' }).click()
      await outcome.waitFor({ state: 'detached' })
      await page.getByText('Host saved.').waitFor()
      assert.equal(s.writes.at(-1).body.address, '172.16.8.9')
      await context.close()
      assert.deepEqual(s.errors, [])
    })

    if (!phone) await check(`${label}: host edits warn before forgetting the pin, report a conflict with Reload, and delete after confirmation`, async () => {
      const s = state()
      s.ssh.keys = [sshKeyRow()]
      s.ssh.hosts = [sshHostRow({ hostKey: pinned() })]
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await page.getByRole('group', { name: 'SSH', exact: true }).getByRole('button', { name: /^core/ }).click()
      const form = page.locator('.ssh-host-form')
      await form.getByLabel('Port').fill('2222')
      await form.getByText(/forgets the confirmed host key/).waitFor()
      await form.getByLabel('Port').fill('22')
      await form.getByText(/forgets the confirmed host key/).waitFor({ state: 'detached' })
      await form.getByLabel('Notes').fill('Edge router')
      await page.getByRole('button', { name: 'Save host' }).click()
      await page.getByText('Host saved.').waitFor()
      assert.deepEqual(s.writes.at(-1), { method: 'PUT', pathname: `/api/devices/ssh/hosts/${sshHostId}`, body: { name: 'core', address: '172.16.8.1', port: 22, username: 'admin', keyId: sshKeyId, platform: 'linux', tags: ['lab'], notes: 'Edge router', enabled: true, expectedRevision: 1 } })
      // Someone else changes it before the next save.
      Object.assign(s.ssh.hosts[0], { notes: 'Changed elsewhere', revision: 7 })
      await form.getByLabel('Tags').fill('lab edge')
      await page.getByRole('button', { name: 'Save host' }).click()
      const conflict = page.getByRole('alert').filter({ hasText: 'This host changed since you opened it.' })
      await conflict.waitFor()
      const failInventory = route => route.fulfill({ status: 503, json: { error: 'Inventory unavailable' } })
      await page.route('**/api/devices/ssh', failInventory)
      await conflict.getByRole('button', { name: 'Reload' }).click()
      await conflict.getByRole('button', { name: 'Confirm host reload' }).click({ delay: 550 })
      await page.getByRole('alert').filter({ hasText: 'Inventory unavailable' }).waitFor()
      assert.equal(await form.getByLabel('Tags').inputValue(), 'lab edge')
      await page.unroute('**/api/devices/ssh', failInventory)
      await conflict.getByRole('button', { name: 'Reload' }).click()
      await conflict.getByRole('button', { name: 'Confirm host reload' }).click({ delay: 550 })
      await page.waitForFunction(() => document.querySelector('.ssh-host-form textarea')?.value === 'Changed elsewhere')
      assert.equal(await form.getByLabel('Tags').inputValue(), 'lab')
      await page.getByRole('button', { name: 'Delete core', exact: true }).click()
      assert.equal(s.writes.filter((write) => write.method === 'DELETE').length, 0, 'nothing happens before confirmation')
      await page.getByRole('button', { name: 'Confirm delete core' }).click()
      await page.getByRole('heading', { name: 'Your SSH keys' }).waitFor()
      assert.deepEqual(s.writes.at(-1), { method: 'DELETE', pathname: `/api/devices/ssh/hosts/${sshHostId}`, body: null })
      await page.waitForFunction(() => document.activeElement?.getAttribute('aria-labelledby') === 'ssh-keys-title').catch(() => assert.fail('focus goes to the keys section after a host is deleted'))
      await page.getByRole('group', { name: 'SSH', exact: true }).getByRole('button', { name: /^core/ }).waitFor({ state: 'detached' })
      await context.close()
      assert.deepEqual(s.errors, [])
    })

    if (!phone) await check(`${label}: without SSH support the reason is shown, keys and tests are disabled, and hosts stay editable`, async () => {
      const s = state()
      s.ssh = { available: false, unavailableReason: 'Harness opens SSH connections from an account\'s execution environment. This server has no execution environments, as with Docker Compose.', keys: [sshKeyRow()], hosts: [sshHostRow()] }
      const { page, context } = await open(browser, origin, width, height, s)
      await go(page, origin, 'devices')
      await page.getByRole('group', { name: 'SSH', exact: true }).getByRole('button', { name: /^SSH keys/ }).click()
      await page.getByRole('heading', { name: 'SSH connections are unavailable' }).waitFor()
      await page.getByText(/as with Docker Compose/).waitFor()
      assert.equal(await page.getByRole('button', { name: 'Generate key' }).isDisabled(), true)
      assert.equal(await page.getByRole('button', { name: 'Import key' }).isDisabled(), true)
      assert.equal(await page.getByRole('textbox', { name: 'Public key for homelab' }).inputValue(), `${sshPublicKey} harness:homelab`, 'keys are still listed')
      await page.getByRole('group', { name: 'SSH', exact: true }).getByRole('button', { name: /^core/ }).click()
      assert.equal(await page.getByRole('button', { name: 'Test connection' }).isDisabled(), true)
      assert.equal(await page.getByRole('button', { name: 'Save host' }).isDisabled(), false)
      await shot(page, `${label}-ssh-unavailable`)
      await context.close()
      assert.deepEqual(s.errors, [])
    })

    await check(`${label}: conversation Node dropdown saves, shows offline and removed, and can be changed during a run`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      await page.goto(origin)
      await page.getByRole('heading', { name: 'Fixture conversation' }).waitFor()
      const node = page.locator('#conversation-node')
      await openConversationSettings(page)
      await node.waitFor()
      assert.deepEqual(await node.locator('option').allTextContents(), ['Harness', 'dev-01 (online)', 'laptop (offline)'])
      assert.equal(await node.inputValue(), '')
      assert.equal(await noPageOverflow(page), true)
      await shot(page, `${label}-chat-node`)
      await node.focus()
      await node.selectOption(offlineId)
      await page.getByText(/laptop is offline.*nothing falls back to Harness/).waitFor()
      // The field is disabled while its choice is saved, and has focus again afterwards.
      await page.waitForFunction(() => document.activeElement?.id === 'conversation-node').catch(() => assert.fail('focus returns to the Node field'))
      assert.deepEqual(s.writes.find((write) => write.pathname.endsWith('/node-selection'))?.body, { nodeId: offlineId })
      await context.close()

      const removed = state()
      const gone = nodeOf(offlineId, 'laptop', { state: 'revoked', removed: true, online: false, desktop: null })
      removed.selection = { ...removed.selection, nodeId: offlineId, node: gone, options: [harnessNode, gone] }
      const second = await open(browser, origin, width, height, removed)
      await second.page.goto(origin)
      await openConversationSettings(second.page)
      await second.page.locator('#conversation-node').waitFor()
      assert.equal(await second.page.locator('#conversation-node option:checked').textContent(), 'laptop (removed)')
      assert.equal(await second.page.locator('#conversation-node').isDisabled(), false, 'a removed selection can always be changed')
      await second.page.getByText(/laptop was removed.*nothing runs anywhere else/).waitFor()
      await second.context.close()

      const running = state()
      running.run = 'running'
      const third = await open(browser, origin, width, height, running)
      await third.page.goto(origin)
      await openConversationSettings(third.page)
      await third.page.locator('#conversation-node').waitFor()
      // The turn keeps the node it started with, so a choice made now waits for the next one, and says so.
      await third.page.waitForFunction(() => document.querySelector('#conversation-model')?.disabled === true)
      assert.equal(await third.page.locator('#conversation-node').isDisabled(), false)
      await third.page.locator('#conversation-node').selectOption(deviceId)
      await third.page.getByText(/The turn in progress keeps what it started with/).waitFor()
      assert.deepEqual(running.writes.find((write) => write.pathname.endsWith('/node-selection'))?.body, { nodeId: deviceId })
      await third.context.close()
    })

    await check(`${label}: a coding conversation chooses the device used beside its project`, async () => {
      const s = state()
      s.selection = { ...s.selection, source: 'coding', scope: 'project' }
      const { page, context } = await open(browser, origin, width, height, s)
      await page.goto(origin)
      const node = page.locator('#conversation-node')
      await openConversationSettings(page)
      await node.waitFor()
      assert.equal(await page.locator('label[for="conversation-node"] > span').textContent(), 'Device')
      assert.deepEqual(await node.locator('option').allTextContents(), ['None', 'dev-01 (online)', 'laptop (offline)'])
      await node.selectOption(deviceId)
      await page.getByText(/files, commands and git stay on Harness\. The agent uses dev-01 for everything else/).waitFor()
      assert.equal(await noPageOverflow(page), true)
      await shot(page, `${label}-coding-device`)
      await node.selectOption(offlineId)
      await page.getByText(/laptop is offline.*work on the project goes on/).waitFor()
      await context.close()
      assert.deepEqual(s.errors, [])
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
      await openConversationSettings(page)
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
      await openConversationSettings(page)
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
      await openConversationSettings(page)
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
      s.nodes.push(nodeOf(offlineId, 'laptop', { online: false, desktop: null }))
      await page.unroute('**/api/nodes*')
      await page.getByRole('button', { name: 'Retry nodes' }).click()
      await page.locator(`#cron-node option[value="${offlineId}"]`).waitFor({ state: 'attached' })
      assert.equal(await page.locator('#cron-node').inputValue(), deviceId)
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
      const staged = { ...supportOk, roots: [{ generation: 1, sha256: rootPrint }, { generation: 2, sha256: newRootPrint }] }
      s.support = staged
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
      // A bootstrap can be successful even if its bounded HTTPS read timed out.
      // Keep the notice, never the old download or fingerprint, until fresh facts arrive.
      await page.route('**/api/client/bootstrap', route => route.fulfill({ json: clientBootstrap({ https: null }) }), { times: 1 })
      await forcePoll(page)
      await banner.getByText(/previously reported a root certificate change/).waitFor()
      assert.equal(await banner.getByRole('link').count(), 0)
      assert.doesNotMatch(await banner.innerText(), new RegExp(newRootPrint))
      s.support = { ...s.support, roots: [{ generation: 1, sha256: rootPrint }] }
      const retry = banner.getByRole('button', { name: 'Check certificate status' })
      await retry.click()
      await banner.getByText(/not available together/).waitFor()
      assert.equal(await banner.getByRole('link').count(), 0)
      s.support = staged
      s.https.trust = { ...s.https.trust, phase: 'cutover', generation: 2 }
      await retry.click()
      await banner.getByText(/Harness has moved to a new root certificate/).waitFor()
      assert.equal(await retry.count(), 0)
      assert.equal(await banner.getByRole('link', { name: 'Download new root' }).getAttribute('href'), withContext('/api/https/ca-certificate?generation=2'))
      s.https.trust = { ...trustStable, generation: 2, downloadableGenerations: [2] }
      await forcePoll(page)
      await banner.waitFor({ state: 'detached' })
      await context.close()
      assert.deepEqual(s.errors, [])

      const blocked = state()
      blocked.https.trust = { ...trustStable, phase: 'blocked', transitionGeneration: 2, failure: 'Certificate harness-tls did not become ready.', rotatorFailure: 'Job failed.', downloadableGenerations: [1, 2] }
      blocked.support = staged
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

    // The composer uses a direct dialog on desktop. On a phone the disclosure
    // shares the Context dialog. Exercise the visible controls in both layouts.
    const verifyFileLimits = async (page) => {
      const opener = page.getByRole('button', { name: phone ? 'Context' : 'File limits', exact: true })
      await opener.click()
      const dialog = page.getByRole('dialog', { name: phone ? 'Conversation context' : 'File limits', exact: true })
      if (phone) await dialog.locator('summary').filter({ hasText: 'File limits' }).click()
      await dialog.getByText('Up to 6 files, 512 MiB total: 256 MiB each for images, video and WAV audio, 25 MiB for anything else.', { exact: true }).waitFor()
      await dialog.getByRole('button', { name: 'Close dialog' }).click()
      await dialog.waitFor({ state: 'detached' })
      assert.ok(await opener.evaluate(button => document.activeElement === button), 'closing file limits restores the opener')
    }

    await check(`${label}: composer limits follow the catalog, the notice follows the model, and a 413 is shown`, async () => {
      const s = state()
      const { page, context } = await open(browser, origin, width, height, s)
      await page.goto(origin)
      await verifyFileLimits(page)
      const input = page.locator('.attachment-controls input[type="file"]')
      // Playwright's in-memory file limit keeps this small: sizes above it are covered by the unit tests.
      await input.setInputFiles({ name: 'clip.mp4', mimeType: 'video/mp4', buffer: Buffer.alloc(2 * MiB) })
      const notice = page.locator('.attachment-notice')
      await notice.filter({ hasText: /clip\.mp4 is over this model’s 1 MiB limit for video.*compressed when the model views it/ }).waitFor()
      await shot(page, `${label}-composer-notice`)
      // At both widths the model is behind the button named after it.
      await page.locator('.conversation-settings-toggle').click()
      await page.locator('#conversation-model').selectOption('large')
      await page.waitForFunction(() => document.querySelectorAll('.attachment-notice').length === 0)
      await page.getByRole('button', { name: 'Remove clip.mp4', exact: true }).waitFor()
      await context.close()

      const refused = state()
      refused.uploadRefusal = { error: 'report.bin is a 30 MiB document. Files that are not model media may be at most 25 MiB.', code: 'file_too_large' }
      const second = await open(browser, origin, width, height, refused)
      await second.page.goto(origin)
      await verifyFileLimits(second.page)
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
    const tools = page.locator('.channel-binding-tools')
    await tools.getByText('6 of 6 tools on', { exact: true }).waitFor()
    await tools.getByRole('checkbox', { name: 'SSH hosts' }).uncheck()
    await tools.getByText('5 of 6 tools on', { exact: true }).waitFor()
    await tools.scrollIntoViewIfNeeded()
    await shot(page, 'desktop-binding-tools')
    await context.close()
  })
  await check('a User adds a private voice satellite and opts in to continuous listening only on save', async () => {
    const s = state()
    s.role = 'User'
    const { page, context } = await open(browser, origin, 1400, 1000, s)
    try {
      await go(page, origin, 'devices')
      await page.getByRole('button', { name: /Add voice satellite/ }).click()
      const form = page.getByRole('region', { name: 'Voice binding settings' })
      const continuous = form.getByRole('switch', { name: 'Continuous listening' })
      const agentName = form.getByRole('checkbox', { name: 'Only respond when addressed by name' })
      const endSilence = form.getByRole('spinbutton', { name: 'End-of-speech silence (seconds)' })
      const voiceWrites = () => s.writes.filter(write => write.pathname.startsWith('/api/devices/voice')).length
      assert.equal(await continuous.isChecked(), false)
      assert.equal(await agentName.count(), 0)
      assert.equal(await endSilence.inputValue(), '2.0')
      await form.getByText(/streams room audio to Harness.*transcription provider.*Server-side wake/).waitFor()
      await form.getByLabel('Name', { exact: true }).fill('Kitchen Echo')
      await form.getByLabel('IPv4 address').fill('192.168.1.50')
      const encryptionKey = Buffer.alloc(32, 42).toString('base64')
      await form.getByLabel('ESPHome encryption key').fill(encryptionKey)
      await form.getByLabel('Agent', { exact: true }).selectOption(agentId)
      await form.getByLabel('Private conversation').selectOption(conversationId)
      const tools = form.locator('.channel-binding-tools')
      await tools.getByText('0 of 6 tools on', { exact: true }).waitFor()
      await tools.getByRole('checkbox', { name: /Read files/ }).check()
      await form.getByLabel('Binding enabled').check()
      await endSilence.fill('2.05')
      assert.equal(await endSilence.evaluate((input) => input.validity.stepMismatch), true)
      await form.getByRole('button', { name: 'Save binding' }).click()
      assert.equal(voiceWrites(), 0)
      await endSilence.fill('2.0')
      await form.getByRole('button', { name: 'Save binding' }).click()
      await page.getByRole('region', { name: 'Voice satellite status' }).getByText('Ready').waitFor()
      assert.deepEqual(s.writes.find(write => write.pathname === '/api/devices/voice')?.body, {
        name: 'Kitchen Echo', host: '192.168.1.50', port: 6053, agentId, conversationId, enabled: true,
        continuousListening: false, requireAgentName: false, endSilenceMs: 2000,
        disabledTools: bindingToolCatalog.tools.filter(tool => tool.name !== 'file_read').map(tool => tool.name),
        activeMemory: false, activeMemorySummarize: 'agent', stopPhrases: ['stop'], encryptionKey,
      })
      assert.equal(await form.getByLabel('ESPHome encryption key').inputValue(), '')
      s.voiceDevices[0] = { ...s.voiceDevices[0], name: 'Updated elsewhere', revision: laterVoiceRevision, endSilenceMs: 1800 }
      await form.getByLabel('Name', { exact: true }).fill('Stale edit')
      await form.getByRole('button', { name: 'Save binding' }).click()
      await form.getByText('The saved binding changed.', { exact: false }).waitFor()
      assert.equal(await form.getByRole('button', { name: 'Save binding' }).isDisabled(), true)
      assert.equal(await form.getByLabel('Name', { exact: true }).inputValue(), 'Stale edit')
      await form.getByRole('button', { name: 'Reload binding', exact: true }).click()
      await form.getByRole('button', { name: 'Confirm binding reload' }).click({ delay: 550 })
      assert.equal(await form.getByLabel('Name', { exact: true }).inputValue(), 'Updated elsewhere')
      assert.equal(await endSilence.inputValue(), '1.8')
      await form.getByLabel('Name', { exact: true }).fill('Library Echo')
      const writesBeforeOptIn = voiceWrites()
      await continuous.check()
      assert.equal(await agentName.isChecked(), false)
      await agentName.check()
      await endSilence.fill('2.3')
      assert.equal(voiceWrites(), writesBeforeOptIn)
      assert.equal(s.voiceDevices[0].continuousListening, false)
      await form.getByRole('button', { name: 'Save binding' }).click()
      const list = page.getByRole('table', { name: 'Voice satellites and their bindings' })
      const libraryEcho = list.getByRole('row', { name: /Library Echo/ })
      await libraryEcho.getByText('Listening', { exact: true }).waitFor()
      const update = s.writes.findLast(write => write.pathname === `/api/devices/voice/${voiceDeviceId}` && write.method === 'PUT')
      assert.equal(update?.body.expectedRevision, laterVoiceRevision)
      assert.equal(update.body.continuousListening, true)
      assert.equal(update.body.requireAgentName, true)
      assert.equal(update.body.endSilenceMs, 2300)
      assert.equal(Object.hasOwn(update.body, 'encryptionKey'), false)

      await libraryEcho.getByRole('button', { name: 'Library Echo' }).click()
      assert.equal(await continuous.isChecked(), true)
      assert.equal(await agentName.isChecked(), true)
      assert.equal(await endSilence.inputValue(), '2.3')
      await continuous.uncheck()
      assert.equal(await agentName.count(), 0)
      assert.equal(await endSilence.inputValue(), '2.3')
      let releaseSave
      const holdSave = new Promise(resolve => { releaseSave = resolve })
      await page.route(`**/api/devices/voice/${voiceDeviceId}`, async (route) => {
        if (route.request().method() === 'PUT') await holdSave
        await route.fallback()
      })
      try {
        await form.getByLabel('Name', { exact: true }).fill('Saved while leaving')
        await form.getByRole('button', { name: 'Save binding' }).click()
        await form.getByRole('button', { name: 'Saving…' }).waitFor()
        assert.equal(await continuous.isDisabled(), true)
        assert.equal(await endSilence.isDisabled(), true)
        assert.equal(await form.getByLabel('Stop word 1', { exact: true }).isDisabled(), true)
        assert.equal(await form.getByRole('checkbox', { name: /Read files/ }).isDisabled(), true)
        await page.getByRole('button', { name: /Add voice satellite/ }).click()
        await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Discard' }).click()
        await form.getByRole('heading', { name: 'New private voice binding' }).waitFor()
        await form.getByLabel('Name', { exact: true }).fill('Another satellite')
        const response = page.waitForResponse(response => response.request().method() === 'PUT' && new URL(response.url()).pathname === `/api/devices/voice/${voiceDeviceId}`)
        releaseSave()
        await response
        const disabled = s.writes.findLast(write => write.pathname === `/api/devices/voice/${voiceDeviceId}` && write.method === 'PUT')
        assert.equal(disabled?.body.continuousListening, false)
        assert.equal(disabled?.body.requireAgentName, false)
        assert.equal(disabled?.body.endSilenceMs, 2300)
        await form.getByRole('button', { name: 'Cancel' }).click()
        await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Keep editing' }).click()
        assert.equal(await form.getByLabel('Name', { exact: true }).inputValue(), 'Another satellite')
      } finally {
        releaseSave()
      }
      // The only private conversation is already assigned. The add form must not offer it again.
      await form.getByLabel('Agent', { exact: true }).selectOption(agentId)
      await form.getByText('This agent has no available private conversations. Create one in Chat.').waitFor()
      assert.equal(await form.getByLabel('Private conversation').locator('option').count(), 1)
      await form.getByRole('button', { name: 'Cancel' }).click()
      await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Discard' }).click()
      await page.getByRole('table', { name: 'Voice satellites and their bindings' }).getByRole('button', { name: 'Saved while leaving' }).click()
      await form.getByLabel('Name', { exact: true }).fill('Keep my draft')
      await page.getByRole('button', { name: 'Open voice transcript' }).click()
      await page.getByRole('dialog', { name: 'Discard unsaved changes?' }).getByRole('button', { name: 'Keep editing' }).click()
      assert.equal(await form.getByLabel('Name', { exact: true }).inputValue(), 'Keep my draft')
      // A new revision between reading the device and confirming removal survives a stale request.
      await form.getByRole('button', { name: 'Remove Saved while leaving' }).click()
      s.voiceDevices[0] = { ...s.voiceDevices[0], revision: voiceRevision }
      await form.getByRole('button', { name: 'Confirm remove Saved while leaving' }).click({ delay: 550 })
      await form.getByText('The saved binding changed.', { exact: false }).waitFor()
      assert.equal(await form.getByRole('button', { name: 'Remove Saved while leaving' }).isDisabled(), true)
      await form.getByRole('button', { name: 'Reload binding', exact: true }).click()
      await form.getByRole('button', { name: 'Confirm binding reload' }).click({ delay: 550 })
      await form.getByRole('button', { name: 'Remove Saved while leaving' }).click()
      await form.getByRole('button', { name: 'Confirm remove Saved while leaving' }).click({ delay: 550 })
      await page.getByText('No voice satellites', { exact: true }).waitFor()
      assert.equal(await noPageOverflow(page), true)
      assert.deepEqual(s.errors, [])
    } finally {
      await context.close()
    }
  })
  await check('a disabled satellite with a retired destination can be repaired', async () => {
    const s = state()
    s.role = 'User'
    const oldConversation = '22222222-2222-4222-8222-222222222223'
    s.voiceDevices.push({ id: voiceDeviceId, revision: voiceRevision, name: 'Legacy Echo', host: '192.168.1.12', port: 6053,
      agentId, conversationId: oldConversation, enabled: false, disabledTools: [], activeMemory: false, activeMemorySummarize: 'agent',
      stopPhrases: ['stop'], hasEncryptionKey: true, status: 'disabled', lastError: 'Choose a private Chat conversation before enabling this satellite.' })
    const { page, context } = await open(browser, origin, 1400, 1000, s)
    try {
      await go(page, origin, 'devices')
      await page.getByRole('button', { name: /Voice satellites.*Private voice bindings/ }).click()
      const table = page.getByRole('table', { name: 'Voice satellites and their bindings' })
      await table.getByRole('button', { name: 'Legacy Echo' }).click()
      const form = page.getByRole('region', { name: 'Voice binding settings' })
      await form.getByRole('option', { name: 'Saved conversation (unavailable)' }).waitFor({ state: 'attached' })
      await form.getByLabel('Name', { exact: true }).fill('Repaired Echo')
      await form.getByRole('button', { name: 'Save binding' }).click()
      await table.getByRole('button', { name: 'Repaired Echo' }).click()
      assert.equal(s.writes.findLast(write => write.method === 'PUT').body.conversationId, oldConversation)
      await form.getByLabel('Binding enabled').check()
      assert.equal(await form.getByRole('button', { name: 'Save binding' }).isDisabled(), true)
      await form.getByLabel('Private conversation').selectOption(conversationId)
      await form.getByRole('button', { name: 'Save binding' }).click()
      await table.getByRole('button', { name: 'Repaired Echo' }).waitFor()
      assert.equal(s.voiceDevices[0].enabled, true)
      assert.equal(s.voiceDevices[0].conversationId, conversationId)
      assert.deepEqual(s.errors, [])
    } finally {
      await context.close()
    }
  })
  await checks.settle()
} finally {
  await checks.settle().catch(() => {})
  await browser?.close()
  await server?.close()
  await app.dispose()
}
console.log(JSON.stringify({ passed: results, failed: failures }, null, 2))
if (failures.length) process.exitCode = 1
