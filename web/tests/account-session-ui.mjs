// The production-built App in real Chromium against a fixture API that behaves like the account routes: one session
// per browser (as one cookie would be), context, antiforgery and role checks, and event streams that end and
// reconnect. It covers what crosses tabs and accounts. Never contacts a live service, and says nothing about the real
// server. Run: npm run test:account-session.
import assert from 'node:assert/strict'
import path from 'node:path'
import { createRequire } from 'node:module'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { attentionPage } from '../../scripts/attention-test-fixture.mjs'
import { webAppBuild } from '../../scripts/web-build-fixture.mjs'

const root = fileURLToPath(new URL('../../', import.meta.url)).replace(/\/$/, '')
const require = createRequire(root + '/web/package.json')
const { preview } = await import(pathToFileURL(require.resolve('vite')).href)
const { chromium } = await import(pathToFileURL(path.join(root, 'src/Harness.BrowserRuntime/node_modules/playwright/index.mjs')).href)

const instanceId = '99999999-0000-4000-8000-000000000000'
const stamp = '2026-11-05T12:00:00Z'
const accounts = {
  alice: { id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', username: 'alice', displayName: 'Alice Example', role: 'Administrator', password: 'alice-long-enough-password', secret: 'ALICE-PRIVATE-AGENT' },
  bob: { id: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb', username: 'bob', displayName: 'Bob Example', role: 'User', password: 'bob-long-enough-password-1', secret: 'BOB-PRIVATE-AGENT' },
}
const agentOf = (account) => `${account.id.slice(0, 8)}-0000-4000-8000-000000000001`
const conversationOf = (account) => `${account.id.slice(0, 8)}-0000-4000-8000-000000000002`
const providerId = '33333333-3333-4333-8333-333333333333'
const attachmentId = '55555555-5555-4555-8555-555555555555'
const pushSubscriptionId = '12121212-1212-4121-8121-121212121212'
const pushPublicKey = 'BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U'
// Routes a User has no business calling (spec 7.1, 18), whichever view or controller would be the caller.
const administrative = /^\/api\/(settings|https(?!\/ca-certificate)|goal-ledger|channel-|command-templates|rules|language-packs|web-search|mcp\/servers|admin\/)/

const results = []
const failures = []
async function check(name, run) {
  try { await run(); results.push(name) } catch (error) { failures.push(`${name}: ${error.message}`) }
}

function createServer() {
  return {
    account: null, context: null, token: 'token-anonymous', fresh: false, generation: 0,
    emailRecovery: false,
    recoveryEmail: null,
    // The account's Cloak user id as the server stores it, and the ids other accounts of the instance hold.
    cloakUserId: null,
    takenCloakUserIds: ['ffffffffffffffffffffffffffffffff'],
    mail: { configured: false, host: null, port: null, username: null, hasPassword: false, fromAddress: null },
    mailTests: [],
    // Web Push: unconfigured unless a check turns it on; `tests` counts test pushes asked of the fixture and `saved`
    // holds each saved subscription.
    push: { available: false, tests: 0, saved: [] },
    log: [],
    bootstrapHttps: null,
    pendingAntiforgeryFailure: false,
    freshRequired: true,
    // Codex sign-in for the step-up checks; otherwise no provider plugin exists.
    nativeSignIn: false,
    signInStarts: [],
    managed: [],
    remoteRoots: [],
    allowlists: new Map(),
    signIn(account) {
      this.generation += 1
      this.account = account
      this.context = `cccccccc-0000-4000-8000-${String(this.generation).padStart(12, '0')}`
      this.token = `token-${this.generation}`
      this.fresh = false
    },
    signOut() {
      this.account = null
      this.context = null
      this.token = 'token-anonymous'
    },
    state() {
      const { account } = this
      return {
        authenticated: account !== null,
        user: account && { id: account.id, username: account.username, displayName: account.displayName, role: account.role },
        sessionContext: this.context,
        antiforgeryToken: this.token,
        emailRecovery: this.emailRecovery,
        ...(account === null && this.setupRequired ? { setupRequired: true } : {}),
      }
    },
  }
}

const noContext = new Set(['/api/client/upgrade', '/api/auth/state', '/api/auth/login', '/api/auth/activate', '/api/auth/activate/check',
  '/api/auth/password-reset/request', '/api/auth/password-reset/complete', '/api/auth/password-reset/check', '/api/auth/recovery-email/verify'])
const managedRow = (overrides) => ({ id: 'dddddddd-0000-4000-8000-000000000001', username: 'carol', displayName: 'Carol', role: 'User', state: 'pending', createdAt: stamp, activatedAt: null, recoveryEmailConfirmed: false, networkAllowlist: [], lastSignInAt: null, ...overrides })

async function handle(server, route, labels) {
  const request = route.request(), url = new URL(request.url()), pathname = url.pathname, method = request.method()
  if (!pathname.startsWith('/api/')) return route.continue()
  const headers = request.headers()
  const context = headers['x-harness-session-context'] ?? url.searchParams.get('sessionContext') ?? null
  const tab = labels.get(request.frame().page()) ?? 'unknown'
  const entry = { tab, method, pathname, search: url.search, context, antiforgery: headers['x-harness-antiforgery'] ?? null, status: 0, account: server.account?.username ?? null, at: Date.now(), body: method === 'GET' ? null : request.postData() }
  server.log.push(entry)
  const reply = (body, status = 200) => { entry.status = status; return route.fulfill({ status, json: body }) }
  const empty = (status = 204) => { entry.status = status; return route.fulfill({ status }) }
  const unsafe = !['GET', 'HEAD'].includes(method)
  // The session ends elsewhere (expiry, revocation) at the moment this page's logout arrives.
  if (pathname === '/api/auth/logout' && server.endSessionBeforeLogout) {
    server.endSessionBeforeLogout = false
    server.signOut()
  }

  if (!noContext.has(pathname) && server.account && context !== server.context)
    return reply({ error: 'This page belongs to an earlier session. Reload to continue.', code: 'session_context_mismatch' }, 409)
  if (unsafe && headers['x-harness-antiforgery'] !== server.token)
    return reply({ error: 'This page\'s security token is out of date. Reload and try again.', code: 'antiforgery_failed' }, 400)
  if (unsafe && server.pendingAntiforgeryFailure) {
    server.pendingAntiforgeryFailure = false
    server.token = `${server.token}-rotated`
    return reply({ error: 'This page\'s security token is out of date. Reload and try again.', code: 'antiforgery_failed' }, 400)
  }

  if (pathname === '/api/client/upgrade') return reply({ retired: 1 })
  if (pathname === '/api/auth/state') return reply(server.state())
  if (pathname === '/api/auth/login') {
    const { username, password } = request.postDataJSON()
    const account = accounts[username]
    if (!account || account.password !== password) return reply({ error: 'That username and password did not work.', code: 'invalid_credentials' }, 401)
    server.signIn(account)
    return reply(server.state())
  }
  // The activation and reset pages ask on arrival. 'bad-capability' still passes here: a link that becomes invalid before the submit.
  if (pathname === '/api/auth/activate/check' || pathname === '/api/auth/password-reset/check')
    return reply({ valid: ['good-capability', 'disabled-capability', 'bad-capability'].includes(request.postDataJSON().capability) })
  if (pathname === '/api/auth/activate' || pathname === '/api/auth/password-reset/complete' || pathname === '/api/auth/recovery-email/verify') {
    const body = request.postDataJSON()
    // An activation answers with the account's username; the other two with nothing.
    if (body.capability === 'good-capability' && pathname === '/api/auth/activate') return reply({ username: 'bob', disabled: false })
    // An operator's recovery link for a disabled account.
    if (body.capability === 'disabled-capability' && pathname === '/api/auth/activate') return reply({ username: 'bob', disabled: true })
    return body.capability === 'good-capability' ? empty() : reply({ error: 'This link is invalid or has expired.', code: 'capability_invalid' }, 400)
  }
  if (pathname === '/api/auth/password-reset/request') return empty()
  if (!server.account) return reply({ error: 'Sign in to continue.', code: 'authentication_required' }, 401)
  if (administrative.test(pathname) && server.account.role !== 'Administrator')
    return reply({ error: 'This requires an Administrator.', code: 'administrator_required' }, 403)
  if (pathname === '/api/auth/logout') { server.signOut(); return empty() }
  if (pathname === '/api/auth/activity') return empty()
  if (pathname === '/api/auth/reauthenticate') {
    if (request.postDataJSON().password !== server.account.password) return reply({ error: 'That username and password did not work.', code: 'invalid_credentials' }, 401)
    server.fresh = true
    return empty()
  }
  if (pathname === '/api/account/providers') return reply({
    kinds: [
      { kind: 'codex', displayName: 'Codex', status: { state: 'unknown', accountType: null, displayIdentifier: null, planType: null, refreshFailed: false, verifiedAt: null }, models: [], configurations: [] },
      { kind: 'claude-code', displayName: 'Claude Code', status: { state: 'sign_in_required', accountType: null, displayIdentifier: null, planType: null, refreshFailed: false, verifiedAt: stamp }, models: [], configurations: [] },
    ],
    defaultChat: { personalProviderId: null, instanceDefault: null, options: [] },
  })
  if (pathname === '/api/provider-plugins') return reply(server.nativeSignIn
    ? [{ type: 'codex', displayName: 'Codex', capabilities: 0, capabilityNames: ['authentication', 'interactiveAuthentication'], supportedPurposes: ['chat'], configurationFields: [] }]
    : [])
  if (server.nativeSignIn && pathname === '/api/provider-plugins/codex/authentication/login' && method === 'POST') {
    // Starting a native sign-in needs a recent password check (spec 9.2.3); the server refuses before starting anything.
    server.signInStarts.push(server.fresh ? 'started' : 'refused')
    if (!server.fresh) return reply({ error: 'Confirm your password to continue.', code: 'fresh_authentication_required' }, 403)
    return reply({ loginId: 'login-1', flowKind: 'deviceCode', verificationUrl: 'https://verify.example.invalid/codex', userCode: 'CODEX-1234',
      expiresAt: '2099-01-01T00:00:00Z', maxWaitSeconds: 0, pollIntervalSeconds: 1 }, 201)
  }
  if (server.nativeSignIn && pathname === '/api/provider-plugins/codex/authentication/login/login-1')
    return reply(method === 'DELETE' ? { status: 'cancelled' } : { status: 'pending', expiresAt: '2099-01-01T00:00:00Z', error: null })
  if (pathname === '/api/client/bootstrap') return reply({
    instanceId, contextSettings: { revision: 7, goalLedgerMode: 'disabled' }, languagePacks: [{ id: 'rust', language: 'Rust' }],
    https: server.bootstrapHttps, devices: { registered: 2, onTransitionRoot: 1 },
  })
  if (pathname === '/api/agents') return reply([{ id: agentOf(server.account), ownerUserId: server.account.id, name: server.account.secret, systemPrompt: '' }])
  if (pathname.endsWith('/conversations') && pathname.startsWith('/api/agents/')) {
    if (!pathname.includes(agentOf(server.account))) return reply({ error: 'Not found.' }, 404)
    return reply([{ id: conversationOf(server.account), ownerUserId: server.account.id, agentId: agentOf(server.account), title: `${server.account.secret} conversation`, providerId, providerName: 'Shared provider', selectedModel: 'small', reasoningEffort: null, projectId: null, parentConversationId: null }])
  }
  if (pathname.endsWith('/events') || pathname === '/api/notifications/events/v2') {
    entry.status = 200
    return route.fulfill({ status: 200, contentType: 'text/event-stream', body: ': fixture stream ends, as a dropped connection does\n\n' })
  }
  // Whole histories: every window reaches the first run.
  if (pathname.endsWith('/history-window')) return reply({ fromRunId: null })
  if (pathname.endsWith('/messages')) return reply([{ id: 'message-a', conversationId: conversationOf(server.account), runId: null, runSequence: null, role: 'user', content: `${server.account.secret} message`, createdAt: stamp,
    attachments: [{ id: attachmentId, fileName: 'photo.png', kind: 'image', mediaType: 'image/png', previewable: true, byteLength: 4, sha256: 'f'.repeat(64), workspacePath: 'inbox/photo.png', createdAt: stamp }] }])
  if (/\/api\/attachments\/.*\/(preview|content)$/.test(pathname)) { entry.status = 200; return route.fulfill({ status: 200, contentType: 'image/png', body: Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==', 'base64') }) }
  if (/\/execution-scopes$/.test(pathname)) return reply({ selectionRequired: false, scopes: [] })
  if (/\/context-estimate$/.test(pathname)) return reply({ contextMaximum: 8192, currentPromptTokens: 10, promptTokens: 10, candidateMessageTokens: 0, availableTokens: 8000 })
  if (/\/conversations\/[^/]+\/mcp$/.test(pathname)) return reply({ readOnly: false, servers: [], totals: { enabledTools: 0, tokenEstimate: 0 } })
  if (/\/conversations\/[^/]+\/(runs|tool-executions|compactions|reasoning-messages|exec-jobs|attachments)$/.test(pathname)) return reply([])
  if (/\/conversations\/[^/]+\/node-selection$/.test(pathname)) return reply({ conversationId: conversationOf(server.account), source: 'web', editable: true, reason: null, hidden: true, scope: 'any_device', nodeId: null, node: null, options: [] })
  if (pathname === '/api/provider/status') return reply({ provider: 'Shared provider', model: 'small', status: 'reachable', contextMaximum: 8192, contextCapabilityStatus: 'available', compatibilityStatus: 'compatible', reservedCompletionTokens: 4096, exactPromptCountingStatus: 'not_probed', providerRuntime: null })
  if (pathname === '/api/provider-plugins') return reply([])
  if (pathname === '/api/providers') return reply([])
  if (pathname === '/api/admin/providers') return reply({ providers: [], unavailableDefaultRoles: [] })
  if (pathname === '/api/health/live') return reply({ status: 'live' })
  if (pathname === '/api/health/ready') return reply({ status: 'ready', database: 'ready' })
  if (pathname === '/api/push/configuration' && server.push.failRead) return reply({ error: 'Notification fixture offline.' }, 503)
  if (pathname === '/api/push/configuration') return reply({ available: server.push.available, publicKey: server.push.available ? pushPublicKey : null, reminderSeconds: 900, secureContextRequired: true })
  if (pathname === '/api/push/subscriptions' && method === 'POST' && server.push.failSave) return reply({ error: 'Subscription fixture offline.' }, 503)
  if (pathname === '/api/push/subscriptions' && method === 'POST') { server.push.saved.push(request.postDataJSON()); return reply({ id: pushSubscriptionId }) }
  // The first test push is accepted; by the next, the push service has forgotten the subscription and the server removed it.
  if (pathname === `/api/push/subscriptions/${pushSubscriptionId}/test`) return (server.push.tests += 1) === 1 ? empty()
    : reply({ error: 'This browser’s notification subscription has expired. Enable desktop notifications again.', code: 'subscription_expired' }, 410)
  if (pathname === `/api/push/subscriptions/${pushSubscriptionId}` && method === 'DELETE') return empty()
  if (pathname === '/api/notifications/state/v2') return reply(attentionPage(url))
  if (pathname === '/api/me') return reply({ id: server.account.id, username: server.account.username, displayName: server.account.displayName, role: server.account.role, recoveryEmailConfirmed: server.recoveryEmail !== null, recoveryEmail: server.recoveryEmail, cloakUserId: server.cloakUserId })
  if (pathname === '/api/account/cloak-user-id' && method === 'PUT') {
    if (!server.fresh) return reply({ error: 'Confirm your password to continue.', code: 'fresh_authentication_required' }, 403)
    const value = request.postDataJSON().cloakUserId
    if (value !== null && !/^[0-9a-f]{32}$/.test(value)) return reply({ error: 'A Cloak user id is 32 hexadecimal digits, with or without hyphens (8-4-4-4-12).', code: 'cloak_user_id_invalid' }, 400)
    if (server.takenCloakUserIds.includes(value)) return reply({ error: 'Another account of this Harness already uses that Cloak user id.', code: 'cloak_user_id_taken' }, 409)
    server.cloakUserId = value
    return reply({ cloakUserId: value })
  }
  if (pathname === '/api/account/profile') {
    server.account.displayName = request.postDataJSON().displayName.trim()
    return empty()
  }
  if (pathname === '/api/account/password' && method === 'POST')
    return reply({ error: 'The current password is incorrect.', code: 'PasswordMismatch' }, 400)
  if (pathname === '/api/account/sessions' && method === 'GET') return reply([
    { id: 'eeeeeeee-0000-4000-8000-000000000001', createdAt: stamp, lastInteractiveAt: stamp, absoluteExpiresAt: '2099-01-01T00:00:00Z', clientLabel: 'Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36', current: true },
    { id: 'eeeeeeee-0000-4000-8000-000000000002', createdAt: stamp, lastInteractiveAt: stamp, absoluteExpiresAt: '2099-01-01T00:00:00Z', clientLabel: null, current: false },
  ])
  if (pathname === '/api/devices/support') return reply({ available: false, code: 'hostname_missing', reason: 'Save a hostname in Settings > HTTPS first.', https: true, httpsUrl: null, companionUrl: null, payloadProblem: null, version: null, unsigned: true, targets: [], roots: [{ generation: 1, sha256: 'a'.repeat(64) }] })
  if (pathname === '/api/devices') return reply({ devices: [], pending: [] })
  // The account's own figures; the instance-wide two are an Administrator's only (StorageGovernanceStatus.VisibleTo).
  if (pathname === '/api/storage') {
    const administrator = server.account.role === 'Administrator'
    return reply({ minimumAgeDays: 120, eligibleBefore: stamp, messageCount: 12, messageBytes: 2048, attachedFileCount: 3, attachedFileBytes: 4096,
      stagedFileCount: 2, stagedFileBytes: 1024, eligibleStagedFileCount: 1, eligibleStagedFileBytes: 512, semanticIndexCount: 0, semanticIndexBytes: 0,
      eligibleSemanticIndexCount: 0, retiredSemanticIndexCount: 0, wikiPageCount: 5, wikiBytes: 8192, dreamBacklog: 0, channelPayloadCount: 0,
      channelPayloadBytes: 0, eligibleChannelPayloadCount: 0, canonicalHistoryAutomaticDeletion: false,
      databaseBytes: administrator ? 1048576 : null,
      housekeeping: administrator ? { intervalHours: 6, lastCompletedAt: stamp, lastRemoved: 0, lastFailedSteps: [], nextRunAt: stamp } : null })
  }
  if (pathname === '/api/devices/ssh') return reply({ available: true, unavailableReason: null, keys: [], hosts: [] })
  // Administrator routes below.
  if (pathname === '/api/admin/accounts' && method === 'GET' && server.listDelay) await new Promise((resolve) => setTimeout(resolve, server.listDelay))
  if (pathname === '/api/admin/accounts' && method === 'GET') {
    const rows = [{ ...managedRow({ id: accounts.alice.id, username: 'alice', displayName: 'Alice Example', role: 'Administrator', state: 'active', activatedAt: stamp }) }, ...server.managed, ...(server.removed ?? [])]
    // Read before the hold: a late answer says what was true when it was asked.
    const held = server.holdList
    server.holdList = null
    if (held) await held
    return reply(rows)
  }
  if (pathname === '/api/admin/accounts' && method === 'POST') {
    if (server.freshRequired && !server.fresh) return reply({ error: 'Confirm your password to continue.', code: 'fresh_authentication_required' }, 403)
    const { username } = request.postDataJSON()
    server.managed.push(managedRow({ username, displayName: username }))
    return reply({ accountId: 'dddddddd-0000-4000-8000-000000000001', activationUrl: 'https://harness.example/#/activate/one-time-capability', expiresAt: '2099-01-01T00:00:00Z' }, 201)
  }
  if (/\/network-allowlist$/.test(pathname)) {
    const { ranges } = request.postDataJSON()
    if (ranges.some((range) => range === '0.0.0.0/0')) return reply({ error: 'Use public or private CIDR ranges: not 0.0.0.0/0, ::/0, loopback, link-local or multicast.' }, 400)
    // Stored canonically, as the server's network type prints it: host bits cleared.
    server.managed = server.managed.map((row) => ({ ...row, networkAllowlist: ranges.map((range) => range.replace(/\.\d+\/24$/, '.0/24')) }))
    return empty()
  }
  if (/\/remote-roots$/.test(pathname)) {
    if (method === 'GET') return reply({ roots: server.remoteRoots })
    const { roots } = request.postDataJSON()
    if (roots.some((root) => root.server === 'shared.lan'))
      return reply({ error: 'shared.lan:/exports overlaps shared.lan:/exports/bob, approved for bob. NFS and SMB share one machine identity for every account, so two accounts\' roots must not contain one another.', code: 'remote_root_overlap' }, 409)
    // Canonical, as the server stores them: a lowercase hostname, the whole export as one path.
    server.remoteRoots = roots.map((root) => ({ kind: root.kind, server: root.server.toLowerCase(), export: root.export ?? null, share: root.share ?? null, subdirectory: root.subdirectory ?? '' }))
    return reply({ roots: server.remoteRoots })
  }
  if (pathname.endsWith('/invitation') && method === 'POST') return reply({ accountId: 'dddddddd-0000-4000-8000-000000000001', activationUrl: 'https://harness.example/#/activate/second-capability', expiresAt: '2099-01-01T00:00:00Z' })
  if (pathname.endsWith('/invitation') && method === 'DELETE') return empty()
  if (pathname.endsWith('/role')) {
    server.managed = server.managed.map((row) => ({ ...row, role: request.postDataJSON().role }))
    return empty()
  }
  if (pathname.endsWith('/sessions/revoke')) return reply({ revoked: 2 })
  if (/^\/api\/admin\/accounts\/[^/]+$/.test(pathname) && method === 'DELETE') {
    server.managed = server.managed.map((row) => pathname.endsWith(`/${row.id}`) ? { ...row, state: 'deleting' } : row)
    return empty(202)
  }
  if (pathname.endsWith('/disable') || pathname.endsWith('/reactivate')) {
    server.managed = server.managed.map((row) => ({ ...row, state: pathname.endsWith('/disable') ? 'disabled' : 'active' }))
    return empty()
  }
  // One page: nothing is older than what a first read returned.
  if (pathname === '/api/admin/audit') return reply(url.searchParams.has('before') ? [] : server.audit ?? [])
  if (pathname === '/api/admin/mail-settings/test') {
    server.mailTests.push(request.postDataJSON().to)
    // The first test meets a server that refuses the sign-in; the next is accepted.
    return server.mailTests.length === 1
      ? reply({ error: 'The mail server refused the username and password: 535 5.7.8 authentication failed.', code: 'mail_delivery_failed' }, 502)
      : empty()
  }
  if (pathname === '/api/admin/mail-settings') {
    if (method === 'GET' && server.failMailRead) return reply({ error: 'Mail fixture offline.' }, 503)
    if (method === 'PUT') {
      const body = request.postDataJSON()
      server.mail = { configured: true, host: body.host, port: body.port, username: body.username, hasPassword: body.password !== null, fromAddress: body.fromAddress }
      return empty()
    }
    if (method === 'DELETE') {
      server.mail = { configured: false, host: null, port: null, username: null, hasPassword: false, fromAddress: null }
      return empty()
    }
    return reply(server.mail)
  }
  if (pathname === '/api/settings') return reply({ reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 120, backgroundExecTimeoutSeconds: 3600, interactiveSessionLimit: 4, archiveSummaryTargetCharacters: 4000, recentSummaryTargetCharacters: 8000, goalLedgerMaxTokens: 16384, goalLedgerMode: 'disabled', goalLedgerEnableThinking: false, compactionEnableThinking: false, goalLedgerPromptCaching: true, compactionPromptCaching: true, memoryPromptCaching: true, skillLearningPromptCaching: true, revision: 7 })
  if (pathname === '/api/goal-ledger/status') return reply({ mode: 'disabled', observes: false, activeForAll: false, canaryOwnerCount: 0, canaryConversationCount: 0, providerConfigured: false, providerEligible: false, providerId: null, providerName: null, providerModel: null, providerReason: null, fallback: null })
  if (pathname === '/api/https') return reply({ supported: true, configured: false, hostname: null, state: 'disabled', message: null, httpsUrl: null, externalAddress: null, notBefore: null, notAfter: null, renewAt: null, caCertificateAvailable: false, caNotAfter: null, certificateDurationDays: 825, certificateRenewBeforeDays: 95 })
  if (pathname === '/api/skills/settings') return reply({ mode: 'disabled' })
  return reply([])
}

const app = await webAppBuild('harness-account-session-'), { output } = app
/**
 * An init script standing in for the browser's push stack, as far as web/src/notifications.ts reads it: an active
 * service-worker registration, a push manager whose subscription lasts across reloads, and a permission the first
 * request grants. Headless Chromium has no push service, so the real one cannot subscribe.
 */
function pushStandIn() {
  const stored = '__fixture-push-key', issued = '__fixture-push-endpoints'
  const bytes = (text) => Uint8Array.from(atob(text), (character) => character.charCodeAt(0))
  const endpoint = () => `https://push.fixture.invalid/endpoint-${localStorage.getItem(issued)}`
  const subscription = (key) => ({
    endpoint: endpoint(), expirationTime: null,
    options: { userVisibleOnly: true, applicationServerKey: bytes(key).buffer },
    toJSON: () => ({ endpoint: endpoint(), expirationTime: null, keys: { p256dh: 'fixture-p256dh', auth: 'fixture-auth' } }),
    unsubscribe: async () => { localStorage.removeItem(stored); return true },
  })
  const registration = {
    scope: `${location.origin}/`, installing: null, waiting: null,
    active: { state: 'activated', scriptURL: `${location.origin}/service-worker.js` },
    addEventListener() {}, removeEventListener() {},
    update: async () => undefined, unregister: async () => true, getNotifications: async () => [],
    pushManager: {
      getSubscription: async () => { const key = localStorage.getItem(stored); return key ? subscription(key) : null },
      subscribe: async ({ applicationServerKey }) => {
        const key = btoa(String.fromCharCode(...new Uint8Array(applicationServerKey.buffer ?? applicationServerKey)))
        localStorage.setItem(stored, key)
        localStorage.setItem(issued, String(Number(localStorage.getItem(issued)) + 1))
        return subscription(key)
      },
    },
  }
  const container = {
    controller: null, ready: Promise.resolve(registration),
    register: async () => registration, getRegistration: async () => registration, getRegistrations: async () => [registration],
    addEventListener() {}, removeEventListener() {},
  }
  Object.defineProperty(Navigator.prototype, 'serviceWorker', { configurable: true, get: () => container })
  let permission = 'default'
  Object.defineProperty(Notification, 'permission', { configurable: true, get: () => permission })
  Notification.requestPermission = async () => { permission = 'granted'; return permission }
}

/** Keyboard focus settles on the control with this accessible text (its label, or its own text), never on <body>. */
const focusOn = (page, name) => page.waitForFunction((text) => {
  const element = document.activeElement
  if (!element || element === document.body) return false
  return [element.getAttribute('aria-label'), element.labels?.[0]?.textContent, element.textContent].some((value) => value?.trim().startsWith(text))
}, name).catch(() => assert.fail(`Focus should be on “${name}”`))

let browser, previewServer
const server = createServer()
const pageErrors = []
const labels = new Map()

async function tab(context, label, url) {
  const page = await context.newPage()
  page.setDefaultTimeout(15_000)
  labels.set(page, label)
  page.on('pageerror', (error) => pageErrors.push(`${label}: ${error.message}`))
  if (url) await page.goto(url)
  return page
}

const body = (page) => page.locator('body').innerText()
const nav = (page, name) => page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name, exact: true })
// The agent's name also sits in a hidden <option>; its conversation's heading is what a person sees.
const shown = (page, account) => page.getByRole('heading', { name: `${account.secret} conversation` })
const signInForm = (page) => page.getByRole('heading', { name: 'Sign in' })
async function login(page, account) {
  await page.getByLabel('Username').fill(account.username)
  await page.getByLabel('Password').fill(account.password)
  await page.getByRole('button', { name: 'Sign in', exact: true }).click()
  await shown(page, account).waitFor()
}
async function signOutFromAccount(page) {
  await nav(page, 'Account').click()
  await page.getByRole('button', { name: 'Sign out', exact: true }).click()
}
const assertNoLeak = async (page, ...secrets) => {
  const text = await page.evaluate(() => `${document.body.innerText} ${document.title} ${JSON.stringify({ ...sessionStorage })}`)
  for (const secret of secrets) assert.equal(text.includes(secret), false, `The page still shows ${secret}`)
}
const waitFor = async (count) => {
  for (let attempt = 0; attempt < 100 && count() === 0; attempt += 1) await new Promise((resolve) => setTimeout(resolve, 50))
  return count()
}
const sessionKeys = (page) => page.evaluate(() => Object.keys(sessionStorage))

try {
  await app.build()
  previewServer = await preview({ configFile: false, root: root + '/web', build: { outDir: output }, preview: { host: '127.0.0.1', port: 0 }, logLevel: 'error' })
  browser = await chromium.launch({ headless: true, executablePath: process.env.HARNESS_TEST_CHROMIUM_EXECUTABLE || undefined })
  const origin = 'http://127.0.0.1:' + previewServer.httpServer.address().port
  const context = await browser.newContext({ viewport: { width: 1400, height: 900 }, locale: 'en-US' })
  await context.route('**/*', (route) => handle(server, route, labels))

  const first = await tab(context, 'first')

  await check('an anonymous visitor gets Login, and nothing private is requested or restored', async () => {
    await first.goto(origin)
    // The upgrade entry runs once before anything else, and replaces the document that fetched it.
    await signInForm(first).waitFor()
    assert.equal(server.log[0].pathname, '/api/client/upgrade')
    assert.equal(server.log.filter((entry) => entry.pathname === '/api/client/upgrade').length, 1)
    await first.evaluate(async () => {
      // What the single-owner client left behind.
      await caches.open('harness-push-v1')
      sessionStorage.setItem('harness.composer-session.v1', JSON.stringify({ version: 2, drafts: { any: 'UNATTRIBUTED-DRAFT' }, queues: {}, conversations: {} }))
      localStorage.setItem('harness-push-preferences-v1', '{"notifyNeedsInput":false}')
    })
    server.log.length = 0
    await first.reload()
    await signInForm(first).waitFor()
    assert.deepEqual([...new Set(server.log.map((entry) => entry.pathname))], ['/api/auth/state'])
    assert.equal(server.log[0].context, null)
    assert.equal(await first.evaluate(() => sessionStorage.getItem('harness.composer-session.v1')), null)
    assert.equal(await first.evaluate(() => localStorage.getItem('harness-push-preferences-v1')), null)
    await first.waitForFunction(() => caches.has('harness-push-v1').then((present) => !present))
    assert.equal(await first.getByRole('button', { name: 'Forgot password?' }).count(), 0, 'No recovery without mail')
  })

  await check('recovery is offered only when mail is configured, and says nothing about the account', async () => {
    server.emailRecovery = true
    await first.reload()
    await first.getByRole('button', { name: 'Forgot password?' }).click()
    await first.getByLabel('Username').fill('someone')
    await first.getByRole('button', { name: 'Send reset link' }).click()
    await first.getByText('If that account has a confirmed recovery address').waitFor()
    assert.equal(await first.getByText('Ask the person who operates this Harness').count(), 1, 'the sent notice says where to turn without an address')
    assert.ok(server.log.some((entry) => entry.pathname === '/api/auth/password-reset/request' && entry.antiforgery === 'token-anonymous'))
    // The name typed on one form is there on the other.
    await first.getByRole('button', { name: 'Back to sign in' }).click()
    assert.equal(await first.getByLabel('Username').inputValue(), 'someone')
    server.emailRecovery = false
    await first.reload()
    // An instance nobody has bootstrapped says how the first Administrator is made, instead of a sign-in nobody can pass.
    server.setupRequired = true
    await first.reload()
    await first.getByText('This Harness has no accounts yet.', { exact: false }).waitFor()
    assert.equal(await first.getByText('Forgot your password?', { exact: false }).count(), 0)
    assert.equal(await first.locator('input').count(), 0, 'No credentials are requested before setup')
    assert.equal(await first.getByRole('button', { name: 'Sign in', exact: true }).count(), 0)
    await first.getByRole('button', { name: 'Check setup status' }).click()
    await first.getByText('Still waiting for the first account.').waitFor()
    // At the narrowest phone width each option stays on one line (a real empty instance at 390 px broke "--" from "bootstrap-admin").
    const wide = first.viewportSize()
    await first.setViewportSize({ width: 320, height: 700 })
    try {
      assert.deepEqual(await first.locator('.auth-command').evaluateAll((codes) => codes.map((code) => `${code.textContent}:${code.getClientRects().length}`)),
        ['--bootstrap-admin:1', '--username <name>:1'])
      assert.equal(await first.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true)
    } finally {
      await first.setViewportSize(wide)
      server.setupRequired = false
    }
    await first.getByRole('button', { name: 'Check setup status' }).click()
    await signInForm(first).waitFor()
    // Without mail there is no self-service way back, and the page says who can help instead of offering nothing.
    await first.getByText('Forgot your password? Ask the person who operates this Harness for a recovery link.').waitFor()
    assert.equal(await first.getByRole('button', { name: 'Forgot password?' }).count(), 0)
  })

  await check('a wrong password stays generic, and login admits the account with its token and context', async () => {
    await first.getByLabel('Username').fill('alice')
    const password = first.getByLabel('Password', { exact: true })
    await password.fill('wrong')
    const show = first.getByRole('button', { name: 'Show password', exact: true })
    assert.equal(await password.getAttribute('type'), 'password')
    await show.click()
    assert.equal(await password.getAttribute('type'), 'text')
    assert.equal(await password.getAttribute('autocomplete'), 'current-password')
    await first.evaluate(() => document.dispatchEvent(new Event('visibilitychange')))
    await show.waitFor()
    assert.equal(await password.getAttribute('type'), 'password')
    await show.click()
    await first.getByRole('button', { name: 'Sign in', exact: true }).click()
    await first.getByRole('alert').filter({ hasText: 'That username and password did not work.' }).waitFor()
    assert.equal(await password.getAttribute('type'), 'password', 'Submitting masks the field again')
    // The form disabled its controls while it asked: focus returns to the control that had it, not to the top of the page.
    await first.waitForFunction(() => document.activeElement?.textContent === 'Sign in')
    await assertNoLeak(first, accounts.alice.secret, 'UNATTRIBUTED-DRAFT')
    await login(first, accounts.alice)
    await shown(first, accounts.alice).waitFor()
    const after = server.log.filter((entry) => entry.pathname === '/api/agents')
    assert.equal(after.at(-1).context, server.context)
    await assertNoLeak(first, 'UNATTRIBUTED-DRAFT')
  })

  await check('an Administrator sees every section, and a media URL carries the session context', async () => {
    for (const name of ['Chat', 'Cron', 'Agents', 'Memory Wiki', 'Skill Library', 'Account', 'Devices', 'Settings', 'Channel Bindings']) await nav(first, name).waitFor()
    await first.locator('.attachment-image').first().waitFor({ state: 'attached' })
    const sources = await first.locator('.attachment-image').evaluateAll((items) => items.map((item) => item.getAttribute('src')))
    assert.ok(sources.every((source) => source.includes(`sessionContext=${server.context}`)), sources.join())
    const link = await first.getByRole('link', { name: 'Download photo.png' }).first().getAttribute('href')
    assert.ok(link.includes(`sessionContext=${server.context}`), link)
  })

  const second = await tab(context, 'second', origin)
  const aliceContext = server.context
  await check('a second tab shares the session, and drafts persist under this account only', async () => {
    await shown(second, accounts.alice).waitFor()
    await second.locator('#message').fill('ALICE-SECRET-DRAFT')
    await second.waitForFunction(() => Object.entries(sessionStorage).some(([key, value]) => key.startsWith('harness:') && value.includes('ALICE-SECRET-DRAFT')))
    const keys = await sessionKeys(second)
    assert.ok(keys.every((key) => key.startsWith(`harness:${instanceId}:${accounts.alice.id}:`)), keys.join())
  })

  await check('both current-browser sign-out actions protect local work without exposing draft contents', async () => {
    const before = server.log.filter(entry => entry.pathname === '/api/auth/logout').length
    await signOutFromAccount(second)
    const prompt = second.getByRole('dialog', { name: 'Sign out and discard unsaved work?' })
    await prompt.waitFor()
    await second.setViewportSize({ width: 390, height: 844 })
    assert.ok((await prompt.boundingBox()).height < 844, 'a short phone confirmation keeps its buttons next to the warning')
    await second.setViewportSize({ width: 1400, height: 900 })
    assert.match(await prompt.innerText(), /1 draft/)
    assert.doesNotMatch(await prompt.innerText(), /ALICE-SECRET-DRAFT/)
    assert.equal(await prompt.getByRole('button', { name: 'Stay signed in' }).evaluate(el => el === document.activeElement), true)
    await second.keyboard.press('Escape')
    const form = second.getByRole('region', { name: 'Password', exact: true })
    const current = form.getByLabel('Current password', { exact: true })
    const next = form.getByLabel('New password', { exact: true })
    const repeat = form.getByLabel('Repeat the new password', { exact: true })
    const change = form.getByRole('button', { name: 'Change password', exact: true })
    const writes = () => server.log.filter(entry => entry.pathname === '/api/account/password').length
    const proposed = 'local only proposed password'
    await current.fill('wrong')
    await next.fill(proposed)
    await repeat.fill(proposed)
    await change.click()
    const warning = second.getByRole('dialog', { name: 'Change password and discard unsaved work?' })
    await warning.waitFor()
    assert.match(await warning.innerText(), /1 draft/)
    assert.doesNotMatch(await warning.innerText(), /ALICE-SECRET-DRAFT|local only|Unsaved changes in Account/)
    await warning.getByRole('button', { name: 'Stay signed in' }).click()
    assert.equal(writes(), 0)
    assert.equal(await next.inputValue(), proposed)
    await change.click()
    await warning.getByRole('button', { name: 'Discard and change password' }).click()
    await form.getByRole('alert').filter({ hasText: 'The current password is incorrect.' }).waitFor()
    assert.equal(writes(), 1)
    await current.fill('')
    await next.fill('')
    await repeat.fill('')
    await second.getByRole('button', { name: /^Sessions/ }).click()
    await second.getByRole('region', { name: 'Active sessions' }).getByRole('button', { name: 'Sign out', exact: true }).click()
    await prompt.getByRole('button', { name: 'Stay signed in' }).click()
    assert.equal(server.log.filter(entry => entry.pathname === '/api/auth/logout').length, before)
    await nav(second, 'Chat').click()
    assert.equal(await second.locator('#message').inputValue(), 'ALICE-SECRET-DRAFT')
  })

  await check('Alice logs out in one tab: both tear down, with drafts, content and requests gone', async () => {
    await signOutFromAccount(first)
    await signInForm(first).waitFor()
    await signInForm(second).waitFor()
    const loggedOutAt = Date.now()
    assert.ok(server.log.some((entry) => entry.pathname === '/api/auth/logout' && entry.method === 'POST'
      && entry.antiforgery !== null && entry.context === aliceContext))
    for (const page of [first, second]) {
      await assertNoLeak(page, accounts.alice.secret, 'ALICE-SECRET-DRAFT', accounts.alice.displayName)
      assert.deepEqual((await sessionKeys(page)).filter((key) => key.startsWith('harness:')), [])
    }
    await first.waitForTimeout(1_500)
    const late = server.log.filter((entry) => entry.at > loggedOutAt + 250 && entry.context === aliceContext)
    assert.deepEqual(late.map((entry) => entry.pathname), [], 'Nothing of the ended session keeps talking')
  })

  await check('Bob logs in: the other tab follows, and no Alice content is ever shown to him', async () => {
    await login(first, accounts.bob)
    await shown(second, accounts.bob).waitFor()
    for (const page of [first, second]) await assertNoLeak(page, accounts.alice.secret, 'ALICE-SECRET-DRAFT', accounts.alice.displayName)
    assert.notEqual(server.context, aliceContext)
    const agentReads = server.log.filter((entry) => entry.pathname.includes(agentOf(accounts.alice)) && entry.account === 'bob')
    assert.deepEqual(agentReads.map((entry) => entry.pathname), [], 'Bob’s session never asked for Alice’s resources')
  })

  const beforeUserViews = server.log.length
  await check('a User has their own sections, never lists administrative ones, and never initializes them', async () => {
    for (const name of ['Chat', 'Cron', 'Agents', 'Memory Wiki', 'Skill Library', 'Account', 'Devices']) await nav(first, name).waitFor()
    for (const name of ['Settings', 'Channel Bindings']) assert.equal(await nav(first, name).count(), 0, name)
    await first.goto(`${origin}/#/settings`)
    await first.getByRole('heading', { name: 'Settings requires an Administrator' }).waitFor()
    // It points to every section this User has.
    await first.getByText('Your own work is under Chat, Cron, Agents, Devices, Memory Wiki, Skill Library, Usage and Account.').waitFor()
    await first.goto(`${origin}/#/channel-bindings`)
    await first.getByRole('heading', { name: 'Channel Bindings requires an Administrator' }).waitFor()
    assert.equal(await first.locator('[data-view="settings"]').count(), 0, 'No Settings controller is mounted')
    const reached = server.log.filter((entry) => entry.account === 'bob' && administrative.test(entry.pathname))
    assert.deepEqual(reached.map((entry) => entry.pathname), [], 'No administrative request from any tab of this User')
  })

  await check('a User reads their own storage in Account, from a reply without the server-wide figures', async () => {
    await nav(first, 'Account').click()
    await first.locator('[data-view="account"]').getByRole('button', { name: /^Storage usage/ }).click()
    const usage = first.locator('section[aria-labelledby="account-usage-title"]')
    await usage.getByText('12 · 2.0 KiB', { exact: true }).waitFor()
    const text = (await usage.innerText()).replace(/\s+/g, ' ')
    assert.match(text, /Messages 12 · 2\.0 KiB Attached files 3 · 4\.0 KiB Unsent files 2 · 1\.0 KiB Wiki pages 5 · 8\.0 KiB/)
    // The one automatic removal that touches the account's own files, with what is due now.
    assert.match(text, /An unsent file is removed by itself once it is older than 120 days; 1 \(512 B\) is due now\./)
    assert.doesNotMatch(text, /Database|Housekeeping|every account|could not be read/i)
    assert.equal(server.log.filter((entry) => entry.account === 'bob' && entry.pathname === '/api/storage').length > 0, true)
  })

  await check('Devices has no Settings action for a User, and root notices use only the safe projection', async () => {
    server.bootstrapHttps = { hostname: 'harness.example', httpsUrl: 'https://harness.example/', roots: [{ generation: 2, sha256: 'b'.repeat(64) }],
      trust: { generation: 1, phase: 'blocked', transitionGeneration: 2, transitionCutoverAt: null, rootNotAfter: '2030-01-01T00:00:00Z', downloadableGenerations: [1, 2], failure: null } }
    await first.goto(`${origin}/#/devices`)
    await first.reload()
    await first.getByRole('heading', { name: 'Devices are unavailable' }).waitFor()
    await first.getByText('An Administrator needs to finish this Harness’s HTTPS setup first.').waitFor()
    assert.equal(await first.getByRole('button', { name: 'Open Settings → HTTPS' }).count(), 0)
    const banner = first.getByRole('alert', { name: 'Root certificate replacement' })
    await banner.getByText('An Administrator can see why.').waitFor()
    await first.locator('summary', { hasText: 'Details and fingerprint' }).click()
    await banner.getByText('1 of your 2 registered computers have the new root.').waitFor()
    const download = await banner.getByRole('link', { name: 'Download new root' }).getAttribute('href')
    assert.ok(download.includes(`sessionContext=${server.context}`), download)
    assert.deepEqual(server.log.slice(beforeUserViews).filter((entry) => entry.pathname === '/api/https').map((entry) => entry.pathname), [])
    server.bootstrapHttps = null
    await first.goto(`${origin}/#/chat`)
    await shown(first, accounts.bob).waitFor()
  })

  await check('an old stream cannot reconnect: a tab that missed the switch is refused, then remounts for the new account', async () => {
    // This tab never hears other tabs, so only the server's refusal can correct it.
    const isolated = await context.newPage()
    isolated.setDefaultTimeout(15_000)
    labels.set(isolated, 'isolated')
    await isolated.addInitScript(() => { window.BroadcastChannel = class { addEventListener() {} removeEventListener() {} postMessage() {} close() {} } })
    await isolated.goto(origin)
    await shown(isolated, accounts.bob).waitFor()
    const bobContext = server.context
    // Another tab's login replaces the browser's one session before this tab has heard anything.
    server.signIn(accounts.alice)
    await shown(isolated, accounts.alice).waitFor()
    await shown(first, accounts.alice).waitFor()
    await assertNoLeak(isolated, accounts.bob.secret)
    const own = server.log.filter((entry) => entry.tab === 'isolated')
    const refused = own.findIndex((entry) => entry.status === 409 && entry.context === bobContext)
    assert.ok(refused >= 0, 'The old context was refused')
    // Requests already on their way when the refusal arrived may still land; none may follow the new session's first.
    const adopted = own.findIndex((entry) => entry.context === server.context)
    assert.ok(adopted > refused, 'The new context appears only after the refusal')
    assert.deepEqual(own.slice(adopted).filter((entry) => entry.context === bobContext).map((entry) => entry.pathname), [], 'Nothing more under the old context')
    const streamsBefore = own.slice(0, adopted).filter((entry) => entry.pathname === '/api/notifications/events/v2')
    assert.ok(streamsBefore.length > 0 && streamsBefore.every((entry) => entry.context === bobContext), 'A stream only ever sent the context it opened with')
    await isolated.close()
  })

  await check('a pagehide hides private content at once, holds streams, and a restore reveals it only after the server confirms', async () => {
    await first.evaluate(() => window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true })))
    assert.equal(await first.locator('.account-session').evaluate((element) => element.hidden), true)
    assert.equal(await shown(first, accounts.alice).isVisible(), false)
    const hiddenAt = Date.now()
    await first.waitForTimeout(1_200)
    assert.deepEqual(server.log.filter((entry) => entry.tab === 'first' && entry.at > hiddenAt + 200).map((entry) => entry.pathname), [], 'A suspended tab sends nothing')
    await first.evaluate(() => window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true })))
    await shown(first, accounts.alice).waitFor()
    assert.equal(await first.locator('.account-session').evaluate((element) => element.hidden), false)
    assert.ok(server.log.some((entry) => entry.tab === 'first' && entry.pathname === '/api/auth/state' && entry.at > hiddenAt))
  })

  await check('a page restored after another account signed in never reveals the old one', async () => {
    await first.evaluate(() => window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true })))
    server.signIn(accounts.bob)
    await first.evaluate(() => window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true })))
    await shown(first, accounts.bob).waitFor()
    await assertNoLeak(first, accounts.alice.secret, accounts.alice.displayName)
    server.signIn(accounts.alice)
    await first.reload()
    await shown(first, accounts.alice).waitFor()
  })

  await check('an administrator creates an account: a wrong password is refused, Cancel leaves it undone, Confirm runs it, the link shows once', async () => {
    await second.close()
    await first.goto(`${origin}/#/settings`)
    await first.getByRole('button', { name: /^Accounts/ }).click()
    await first.getByRole('heading', { name: 'Create an account' }).waitFor()
    await first.locator('.accounts-row', { hasText: 'Alice Example' }).waitFor()
    await first.getByRole('region', { name: 'Create an account' }).getByLabel('Username').fill('carol')
    await first.getByRole('button', { name: 'Create account' }).click()
    const prompt = first.getByRole('dialog', { name: 'Confirm your password' })
    await prompt.waitFor()
    await prompt.getByLabel('Password').fill('wrong')
    await prompt.getByRole('button', { name: 'Confirm', exact: true }).click()
    await prompt.getByRole('alert').waitFor()
    const creations = () => server.log.filter((entry) => entry.pathname === '/api/admin/accounts' && entry.method === 'POST').length
    assert.equal(creations(), 1, 'A wrong password sends nothing more')
    await prompt.getByRole('button', { name: 'Cancel', exact: true }).click()
    await prompt.waitFor({ state: 'detached' })
    await first.getByText('Cancelled. Nothing was changed.').waitFor()
    assert.equal(creations(), 1, 'Cancel leaves the action undone')
    await first.getByRole('button', { name: 'Create account' }).click()
    await prompt.waitFor()
    await prompt.getByLabel('Password').fill(accounts.alice.password)
    await prompt.getByRole('button', { name: 'Confirm', exact: true }).click()
    await prompt.waitFor({ state: 'detached' })
    const link = first.getByRole('textbox', { name: 'Activation link for carol' })
    await link.waitFor()
    // Counted once the retried request has been answered: the prompt closes before that request reaches the fixture.
    assert.equal(creations(), 3, 'Confirm runs the refused request once more, without a second click')
    assert.equal(await link.inputValue(), 'https://harness.example/#/activate/one-time-capability')
    assert.equal(await first.evaluate(() => JSON.stringify({ ...sessionStorage, ...localStorage }).includes('one-time-capability')), false, 'The link is not stored')
    await first.getByRole('button', { name: 'I have sent it' }).click()
    assert.equal(await link.count(), 0)
  })

  await check('the network allowlist shows server-validated errors and saves valid ranges', async () => {
    await first.locator('.accounts-row', { hasText: 'carol' }).locator('summary').click()
    const row = first.locator('.accounts-row', { hasText: 'carol' })
    await row.getByLabel('Network allowlist').fill('0.0.0.0/0')
    await row.getByRole('button', { name: 'Save allowlist' }).click()
    await row.getByRole('alert').filter({ hasText: 'not 0.0.0.0/0' }).waitFor()
    await focusOn(first, 'Save allowlist')
    await row.getByLabel('Network allowlist').fill('192.168.20.7/24\n')
    await row.getByRole('button', { name: 'Save allowlist' }).click()
    await row.getByText('Network allowlist saved.').waitFor()
    await focusOn(first, 'Network allowlist')
    assert.deepEqual(JSON.parse(server.log.filter((entry) => entry.pathname.endsWith('/network-allowlist')).at(-1).body), { ranges: ['192.168.20.7/24'] })
    // The form then shows what the server stored, and has nothing left to save.
    await first.waitForFunction(() => [...document.querySelectorAll('.accounts-row textarea')].some((area) => area.value === '192.168.20.0/24'))
    assert.equal(await row.getByRole('button', { name: 'Save allowlist' }).isDisabled(), true)
    await first.getByText('Email recovery (SMTP)').waitFor()
    assert.equal(server.log.filter((entry) => entry.pathname === '/api/admin/audit').length, 0, 'The audit is read when it is opened')
    await first.locator('.accounts-audit summary').click()
    await first.getByText('No audit events are recorded yet.').waitFor()
  })

  await check('remote roots load when the row opens, refuse a malformed line and an overlap, and save canonically', async () => {
    const row = first.locator('.accounts-row', { hasText: 'carol' })
    const roots = row.getByLabel('Remote roots')
    await first.waitForFunction(() => [...document.querySelectorAll('.accounts-row textarea')].some((area) => area.placeholder === 'nas.lan:/exports/alice' && !area.disabled))
    assert.equal(server.log.filter((entry) => entry.pathname.endsWith('/remote-roots') && entry.method === 'GET').length, 1, 'Only the opened row reads its roots')
    const puts = () => server.log.filter((entry) => entry.pathname.endsWith('/remote-roots') && entry.method === 'PUT')
    await roots.fill('nas.lan')
    await row.getByRole('button', { name: 'Save remote roots' }).click()
    await row.getByRole('alert').filter({ hasText: 'Line 1: write server:/export/path' }).waitFor()
    await focusOn(first, 'Remote roots')
    assert.equal(puts().length, 0, 'A malformed line is refused before any request')
    await roots.fill('shared.lan:/exports')
    await row.getByRole('button', { name: 'Save remote roots' }).click()
    await row.getByRole('alert').filter({ hasText: 'approved for bob' }).waitFor()
    await roots.fill('NAS.lan:/exports/carol\n//files.lan/projects/carol')
    await row.getByRole('button', { name: 'Save remote roots' }).click()
    await row.getByText('Remote roots saved.').waitFor()
    await focusOn(first, 'Remote roots')
    assert.deepEqual(JSON.parse(puts().at(-1).body), { roots: [
      { kind: 'nfs', server: 'NAS.lan', export: '/exports/carol' }, { kind: 'smb', server: 'files.lan', share: 'projects', subdirectory: 'carol' }] })
    assert.equal(await roots.inputValue(), 'nas.lan:/exports/carol\n//files.lan/projects/carol')
    assert.equal(await row.getByRole('button', { name: 'Save remote roots' }).isDisabled(), true)
  })

  await check('invitations, roles, account state and SMTP each act through their route', async () => {
    const row = first.locator('.accounts-row', { hasText: 'carol' })
    const sent = (suffix) => server.log.filter((entry) => entry.pathname.endsWith(suffix) && entry.method !== 'GET')
    // Another Administrator changes the allowlist meanwhile; the next list read shows it instead of the old draft.
    server.managed = server.managed.map((item) => ({ ...item, networkAllowlist: ['10.0.0.0/8'] }))
    await row.getByRole('button', { name: 'Issue a new link' }).click()
    await first.getByRole('textbox', { name: 'Activation link for carol' }).waitFor()
    assert.equal(await first.getByRole('textbox', { name: 'Activation link for carol' }).inputValue(), 'https://harness.example/#/activate/second-capability')
    await first.waitForFunction(() => [...document.querySelectorAll('.accounts-row textarea')].some((area) => area.value === '10.0.0.0/8'))
    await first.getByRole('button', { name: 'I have sent it' }).click()
    // The link panel is gone: focus goes to the row of the account it was for.
    await focusOn(first, 'carol')
    await row.getByRole('button', { name: 'Revoke invitation for carol' }).click()
    await row.getByRole('button', { name: 'Confirm revoke invitation' }).click()
    assert.equal((await waitFor(() => sent('/invitation').filter((entry) => entry.method === 'DELETE').length)), 1)
    await row.getByRole('button', { name: 'Change role of carol' }).click()
    await row.getByRole('button', { name: 'Confirm make Administrator' }).click()
    await row.getByText('Administrator', { exact: false }).first().waitFor()
    assert.deepEqual(JSON.parse(sent('/role').at(-1).body), { role: 'Administrator' })
    server.managed = server.managed.map((item) => ({ ...item, state: 'active', activatedAt: stamp }))
    await first.reload()
    await first.getByRole('button', { name: /^Accounts/ }).click()
    await first.locator('.accounts-row', { hasText: 'carol' }).locator('summary').click()
    const active = first.locator('.accounts-row', { hasText: 'carol' })
    await active.getByRole('button', { name: 'Disable carol' }).click()
    await active.getByRole('button', { name: 'Confirm disable' }).click()
    await active.getByRole('button', { name: 'Reactivate' }).click()
    await active.getByRole('button', { name: 'Disable carol' }).waitFor()
    await active.getByRole('button', { name: 'Sign out carol everywhere' }).click()
    await active.getByRole('button', { name: 'Confirm sign out everywhere' }).click()
    assert.equal(await waitFor(() => sent('/sessions/revoke').length), 1)
    const mail = first.getByRole('region', { name: 'Email recovery (SMTP)' })
    await mail.getByLabel('SMTP host').fill('mail.example')
    await mail.getByLabel('Sender address').fill('harness@example.test')
    await mail.getByRole('button', { name: 'Save mail settings' }).click()
    await mail.getByText('Mail settings saved.').waitFor()
    assert.deepEqual(JSON.parse(sent('/api/admin/mail-settings').at(-1).body), { host: 'mail.example', port: 587, username: null, password: null, fromAddress: 'harness@example.test' })
    // Saved settings can be tested: the mail server's refusal is shown as it was given, and an accepted message says so.
    await mail.getByLabel('Send a test message to').fill('alice@example.test')
    await mail.getByRole('button', { name: 'Send test message' }).click()
    await mail.getByRole('alert').filter({ hasText: 'The mail server refused the username and password: 535 5.7.8 authentication failed.' }).waitFor()
    await mail.getByRole('button', { name: 'Send test message' }).click()
    await mail.getByText('The mail server accepted a test message for alice@example.test.').waitFor()
    assert.deepEqual(server.mailTests, ['alice@example.test', 'alice@example.test'])
    server.failMailRead = true
    await mail.getByLabel('SMTP host').fill('smtp.example')
    await mail.getByRole('button', { name: 'Save mail settings' }).click()
    await mail.getByRole('alert').filter({ hasText: 'could not be verified' }).waitFor()
    assert.equal(await mail.getByRole('button', { name: 'Save mail settings' }).count(), 0)
    server.failMailRead = false
    const writes = sent('/api/admin/mail-settings').length
    await mail.getByRole('button', { name: 'Retry mail settings' }).click()
    assert.equal(await mail.getByLabel('SMTP host').inputValue(), 'smtp.example')
    assert.equal(sent('/api/admin/mail-settings').length, writes)
    // Removing the settings takes the Remove button and the test form away: focus goes to the form's first field.
    await mail.getByRole('button', { name: 'Remove' }).click()
    await mail.getByRole('button', { name: 'Confirm remove' }).click()
    await mail.getByText('Mail settings removed.').waitFor()
    await focusOn(first, 'SMTP host')
    assert.equal(await mail.getByLabel('Send a test message to').count(), 0)
    // An active account's row says whether its owner can recover alone.
    await active.getByText('No recovery email confirmed: a forgotten password needs the deployment operator.').waitFor()
    // And its summary says when it last signed in, or that the audit holds no sign-in.
    await active.locator('summary').getByText('no sign-in recorded', { exact: false }).waitFor()
    server.managed = server.managed.map((item) => ({ ...item, lastSignInAt: stamp }))
    await first.reload()
    await first.getByRole('button', { name: /^Accounts/ }).click()
    await first.locator('.accounts-row', { hasText: 'carol' }).locator('summary').getByText('last sign-in', { exact: false }).waitFor()
    await first.locator('.accounts-row', { hasText: 'carol' }).locator('summary').click()
  })

  await check('Delete account states that it cannot be undone as visible text, not only in the tooltip, and deletes through its route', async () => {
    const row = first.locator('.accounts-row', { hasText: 'carol' })
    const note = row.getByText('Delete account removes everything this account owns, for good.', { exact: true })
    await note.waitFor()
    const deletes = () => server.log.filter((entry) => entry.method === 'DELETE' && entry.pathname === '/api/admin/accounts/dddddddd-0000-4000-8000-000000000001').length
    // The reread list arrives after the deletion's answer, as over a network.
    server.listDelay = 200
    await row.getByRole('button', { name: 'Delete carol' }).click()
    await row.getByRole('button', { name: 'Confirm delete' }).click()
    assert.equal(await waitFor(deletes), 1)
    // A deleting account offers no second deletion, so the note goes with the button.
    await note.waitFor({ state: 'detached' })
    server.listDelay = 0
    // The button that acted is gone: focus is on the row, not handed back to the button and lost with it.
    await focusOn(first, 'carol')
    assert.equal(await row.getByRole('button', { name: 'Delete carol' }).count(), 0)
    // Nor anything else the server refuses for a deleting account: sessions, role, allowlist, remote roots.
    assert.equal(await row.getByRole('button').count(), 0)
    assert.equal(await row.getByRole('textbox').count(), 0)
    server.managed = server.managed.map((item) => ({ ...item, state: 'active' }))
  })

  await check('a deletion whose account row is gone stays listed by its ID with what it waits for, offers no action, and leaves once settled', async () => {
    server.removed = [{ id: 'removed-account-id', removed: true, state: 'deleting',
      settlement: { kind: 'delete', phase: 'files', requestedAt: stamp, settledAt: stamp, attempts: 2, blocker: 'share_still_mounted', unresolvedRetirements: 0 } }]
    await first.reload()
    await first.getByRole('button', { name: /^Accounts/ }).click()
    const row = first.locator('.accounts-row', { hasText: 'removed-account-id' })
    await row.getByText('Removing its files: waiting, a project share is still mounted').waitFor()
    assert.equal(await row.getByRole('button').count(), 0)
    // While a row settles the list is reread, but not while the page is hidden; becoming visible rereads at once.
    const listReads = () => server.log.filter((entry) => entry.pathname === '/api/admin/accounts' && entry.method === 'GET').length
    const visibility = (hidden) => first.evaluate((value) => {
      Object.defineProperty(document, 'hidden', { configurable: true, get: () => value })
      document.dispatchEvent(new Event('visibilitychange'))
    }, hidden)
    await visibility(true)
    const hiddenReads = listReads()
    await first.waitForTimeout(6_000)
    assert.equal(listReads(), hiddenReads, 'no list reads while the page is hidden')
    server.removed = []
    await visibility(false)
    await row.waitFor({ state: 'detached' })
    assert.equal(listReads(), hiddenReads + 1)
    // Nothing is left settling, so the rereads stop.
    await first.waitForTimeout(6_000)
    assert.equal(listReads(), hiddenReads + 1, 'no list reads once nothing settles')
    // A reread that was asked before an account was created answers after it: the new account stays listed.
    let answer
    const managed = server.managed
    server.managed = []
    server.holdList = new Promise((resolve) => { answer = resolve })
    await visibility(true)
    await Promise.all([first.waitForRequest((request) => new URL(request.url()).pathname === '/api/admin/accounts'), visibility(false)])
    await first.getByRole('region', { name: 'Create an account' }).getByLabel('Username').fill('dora')
    await first.getByRole('button', { name: 'Create account' }).click()
    const created = first.locator('.accounts-row[data-username="dora"]')
    await created.waitFor()
    const late = first.waitForResponse((response) => new URL(response.url()).pathname === '/api/admin/accounts' && response.request().method() === 'GET')
    answer()
    await (await late).finished()
    await first.waitForTimeout(300)
    assert.equal(await created.count(), 1, 'a late list does not take the new account away')
    server.managed = managed
    await first.evaluate(() => { delete document.hidden })
  })

  await check('the audit names the accounts it knows and shows any other by its ID', async () => {
    const unknown = 'ffffffff-0000-4000-8000-000000000009'
    server.audit = [{ id: 9, at: stamp, actorUserId: accounts.alice.id, action: 'account.create', targetUserId: unknown, resourceClass: 'account', outcome: 'success' }]
    await first.reload()
    await first.getByRole('button', { name: /^Accounts/ }).click()
    await first.locator('.accounts-audit summary').click()
    const row = first.locator('.accounts-audit tbody tr')
    await row.getByRole('cell', { name: 'alice', exact: true }).waitFor()
    await row.getByRole('cell', { name: unknown, exact: true }).waitFor()
    // The filters narrow the list on the server: each choice rereads from the newest event with its query.
    const audit = first.locator('.accounts-audit')
    const queries = () => server.log.filter((entry) => entry.pathname === '/api/admin/audit').map((entry) => entry.search)
    // A full page offers older events; the last page takes that button away, and focus goes to the list's summary.
    server.audit = Array.from({ length: 100 }, (_, index) => ({ ...server.audit[0], id: 200 - index, targetUserId: null }))
    await audit.locator('select').first().selectOption('account')
    await audit.getByRole('button', { name: 'Show older events' }).focus()
    await first.keyboard.press('Enter')
    assert.equal(await waitFor(() => Number(queries().at(-1) === '?limit=100&before=101&area=account')), 1, queries().join(' '))
    await audit.getByRole('button', { name: 'Show older events' }).waitFor({ state: 'detached' })
    await focusOn(first, 'Audit')
    await audit.locator('select').first().selectOption('session')
    assert.equal(await waitFor(() => Number(queries().at(-1) === '?limit=100&area=session')), 1, queries().join(' '))
    await audit.locator('select').nth(1).selectOption({ label: 'alice' })
    assert.equal(await waitFor(() => Number(queries().at(-1) === `?limit=100&area=session&account=${accounts.alice.id}`)), 1, queries().join(' '))
    server.audit = []
    await audit.locator('select').first().selectOption('mail')
    await audit.getByText('No audit events match these filters.').waitFor()
  })

  await check('an antiforgery refusal refreshes the token, tells the person, and retries nothing', async () => {
    await nav(first, 'Account').click()
    await first.getByLabel('Display name').fill('Alice Renamed ')
    const puts = () => server.log.filter((entry) => entry.pathname === '/api/account/profile').length
    const before = puts()
    server.pendingAntiforgeryFailure = true
    await first.getByRole('button', { name: 'Save name' }).click()
    await first.getByRole('alert').filter({ hasText: 'security token is out of date' }).waitFor()
    assert.equal(puts(), before + 1)
    await first.waitForTimeout(300)
    assert.equal(puts(), before + 1, 'The refused mutation is not replayed')
    await first.getByRole('button', { name: 'Save name' }).click()
    await first.getByText('Display name saved.').waitFor()
    // Save name has nothing left to save and is disabled: focus goes to the form's field, not to the top of the page.
    await focusOn(first, 'Display name')
    assert.equal(await first.getByLabel('Display name').inputValue(), 'Alice Renamed', 'The field follows the saved name, which the server trims')
    assert.equal(await first.getByRole('button', { name: 'Save name' }).isDisabled(), true)
    assert.equal(server.log.filter((entry) => entry.pathname === '/api/account/profile').at(-1).antiforgery, server.token)
    assert.equal(await first.locator('.status-list').getByText('Alice Renamed').count(), 1, 'The shell follows without a remount')
  })

  await check('Account saves the person’s own Cloak user id normalized, after a password check, refuses one another account holds, and clears it', async () => {
    await nav(first, 'Account').click()
    const form = first.getByRole('region', { name: 'Cloak user id' })
    await form.getByText('recognize your messages in group channels and treat them as owner instructions for memory', { exact: false }).waitFor()
    const field = form.getByLabel('Your Cloak user id')
    const puts = () => server.log.filter((entry) => entry.pathname === '/api/account/cloak-user-id')
    await field.fill('FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF')
    server.fresh = true
    await form.getByRole('button', { name: 'Save Cloak user id' }).click()
    await form.getByText('already uses that Cloak user id', { exact: false }).waitFor()
    await field.fill('not an id')
    await form.getByRole('button', { name: 'Save Cloak user id' }).click()
    await form.getByRole('alert').filter({ hasText: '32 hexadecimal digits' }).waitFor()
    assert.equal(puts().length, 1, 'An id that is not one is refused before it is sent')
    server.fresh = false
    await field.fill(' 0F8FAD5B-D9CB-469F-A165-70867728950E ')
    await form.getByRole('button', { name: 'Save Cloak user id' }).click()
    const prompt = first.getByRole('dialog', { name: 'Confirm your password' })
    await prompt.waitFor()
    await prompt.getByLabel('Password').fill(accounts.alice.password)
    await prompt.getByRole('button', { name: 'Confirm', exact: true }).click()
    await form.getByText('Cloak user id saved.').waitFor()
    assert.equal(server.cloakUserId, '0f8fad5bd9cb469fa16570867728950e')
    assert.equal(await field.inputValue(), '0f8fad5bd9cb469fa16570867728950e')
    await field.fill('')
    await form.getByRole('button', { name: 'Remove' }).click()
    await form.getByText('Cloak user id removed.').waitFor()
    assert.equal(server.cloakUserId, null)
  })

  await check('Account asks before another panel discards a typed display name, by keyboard, and asks nothing once it is saved or untouched', async () => {
    const discard = first.locator('dialog[open]').filter({ hasText: 'Discard unsaved changes?' })
    const sessions = first.getByRole('button', { name: /^Sessions/ })
    // The name saved by the last check is not a change any more.
    await sessions.click()
    await first.getByRole('heading', { name: 'Active sessions' }).waitFor()
    assert.equal(await discard.count(), 0, 'A saved name is not asked about')
    await first.getByRole('button', { name: /^Profile/ }).click()
    await first.getByLabel('Display name').fill('Alice Draft')
    await sessions.focus()
    await first.keyboard.press('Enter')
    await discard.waitFor()
    await focusOn(first, 'Keep editing')
    await first.keyboard.press('Escape')
    await discard.waitFor({ state: 'detached' })
    assert.equal(await first.getByLabel('Display name').inputValue(), 'Alice Draft', 'Escape keeps the panel and what was typed')
    await focusOn(first, 'Sessions')
    await first.keyboard.press('Enter')
    await discard.getByRole('button', { name: 'Discard', exact: true }).focus()
    await first.keyboard.press('Enter')
    await first.getByRole('heading', { name: 'Active sessions' }).waitFor()
    await focusOn(first, 'Sessions')
    await first.getByRole('button', { name: /^Profile/ }).click()
    assert.equal(await first.getByLabel('Display name').inputValue(), 'Alice Renamed')
    await sessions.click()
    await first.getByRole('heading', { name: 'Active sessions' }).waitFor()
    assert.equal(await discard.count(), 0, 'An untouched panel is not asked about')
    await first.getByRole('button', { name: /^Profile/ }).click()
    // Leaving Account would drop the forms with the typed name: the shell asks, once, in place of the panel's question
    // if that is still open. Keep editing leaves the view, its address and the name; no second question is under it.
    await first.getByLabel('Display name').fill('Alice Draft')
    await sessions.focus()
    await first.keyboard.press('Enter')
    await discard.waitFor()
    await first.evaluate(() => { location.hash = '#/devices' })
    await first.waitForFunction(() => document.activeElement?.closest('dialog[open]') !== null && location.hash === '#/account')
    assert.equal(await discard.count(), 1, 'One question, not the panel\u2019s and the shell\u2019s')
    await first.keyboard.press('Escape')
    await discard.waitFor({ state: 'detached' })
    assert.equal(await first.locator('dialog[open]').count(), 0)
    assert.equal(await first.getByLabel('Display name').inputValue(), 'Alice Draft')
    await focusOn(first, 'Sessions')
    // Discard leaves. The view stays mounted while another is shown: a question left open in it would keep the whole
    // page inert, so Tab must work in Devices, starting in the view (focus went with the old view to the workspace).
    await first.keyboard.press('Enter')
    await discard.waitFor()
    await first.evaluate(() => { location.hash = '#/devices' })
    await first.waitForFunction(() => location.hash === '#/account')
    assert.equal(await discard.count(), 1)
    await discard.getByRole('button', { name: 'Discard', exact: true }).click()
    await first.getByRole('button', { name: /^Add device/ }).first().waitFor()
    assert.equal(await first.locator('dialog[open]').count(), 0)
    assert.equal(new URL(first.url()).hash, '#/devices')
    await first.waitForFunction(() => document.activeElement?.id === 'workspace').catch(async () => assert.fail('Focus should follow the view change to the workspace, not stay on '
      + await first.evaluate(() => `${document.activeElement?.tagName}.${document.activeElement?.className}`)))
    await first.keyboard.press('Tab')
    assert.equal(await first.evaluate(() => document.activeElement?.closest('#workspace') !== null && document.activeElement?.id !== 'workspace'), true, 'Tab continues inside Devices')
    await first.evaluate(() => { location.hash = '#/account' })
    await first.getByLabel('Display name').waitFor()
    assert.equal(await discard.count(), 0, 'The question does not come back with the view')
    assert.equal(await first.getByLabel('Display name').inputValue(), 'Alice Renamed', 'The discarded name is gone')
    // At phone width the rail row that asked is hidden once the dialog closes: focus goes to the pane switch, as after any rail choice.
    await first.setViewportSize({ width: 390, height: 844 })
    const paneSwitch = first.locator('.workspace-frame[data-view="account"] > .workspace-pane-switch > button')
    const onPaneSwitch = () => first.waitForFunction(() => document.activeElement?.closest('.workspace-pane-switch') !== null).catch(() => assert.fail('Focus should be on the pane switch'))
    await first.getByLabel('Display name').fill('Alice Draft')
    for (const leave of ['Escape', 'Discard']) {
      await paneSwitch.focus()
      await first.keyboard.press('Enter')
      // The rail takes focus on its current row a frame after it is shown.
      await first.waitForFunction(() => document.activeElement?.closest('.workspace-rail') !== null)
      await sessions.focus()
      await first.keyboard.press('Enter')
      await discard.waitFor()
      if (leave === 'Discard') await discard.getByRole('button', { name: 'Discard', exact: true }).focus()
      await first.keyboard.press(leave === 'Discard' ? 'Enter' : 'Escape')
      await discard.waitFor({ state: 'detached' })
      await onPaneSwitch()
    }
    await first.getByRole('heading', { name: 'Active sessions' }).waitFor()
    await first.setViewportSize({ width: 1400, height: 900 })
    await first.getByRole('button', { name: /^Profile/ }).click()
  })

  await check('the Account page lists own sessions and shows no runtime panel before its route exists', async () => {
    // Without email recovery the Profile panel says so, and who can help.
    await first.getByRole('button', { name: /^Profile and security/ }).click()
    await first.getByText('This Harness has no email recovery.', { exact: false }).waitFor()
    await first.getByRole('button', { name: /^Sessions/ }).click()
    await first.getByRole('heading', { name: 'Active sessions' }).waitFor()
    await first.getByText('This browser').waitFor()
    // A session reads as its browser and system; the recorded user agent stays available as the hover text.
    await first.getByText('Chrome on Linux', { exact: true }).waitFor()
    assert.match(await first.getByText('Chrome on Linux', { exact: true }).getAttribute('title'), /^Mozilla\/5\.0 /)
    await first.getByText('Browser session', { exact: true }).waitFor()
    // One term for one action: every control in the panel says Sign out.
    const sessionButtons = await first.getByRole('region', { name: 'Active sessions' }).getByRole('button').allTextContents()
    assert.deepEqual(sessionButtons, ['Sign out', 'Sign out', 'Sign out other sessions'])
    await first.getByRole('button', { name: 'Sign out other sessions' }).waitFor()
    assert.equal(await first.getByRole('button', { name: /Execution/ }).count(), 0)
  })

  await check('Account Providers offers only the two personal kinds from last-known state, and wakes nothing', async () => {
    const before = server.log.length
    await first.getByRole('button', { name: /^Providers/ }).click()
    await first.getByRole('heading', { name: 'Codex', exact: true }).waitFor()
    await first.getByRole('heading', { name: 'Claude Code', exact: true }).waitFor()
    await first.getByText('Not checked yet').waitFor()
    await first.getByText('Sign-in required when last checked').waitFor()
    await first.getByText('no shared chat service').waitFor()
    const requested = server.log.slice(before).map((entry) => entry.pathname)
    assert.ok(requested.includes('/api/account/providers'))
    assert.deepEqual(requested.filter((path) => /authentication|refresh|\/models|\/status/.test(path)), [])
    await first.getByRole('button', { name: /^Sessions/ }).click()
  })

  await check('desktop notifications by keyboard: Enable offers a test push, an accepted test says so, an expired subscription returns the card to not enabled, and focus stays on a control', async () => {
    server.push.available = true
    const page = await tab(context, 'push')
    await page.addInitScript(pushStandIn)
    await page.goto(origin + '/#/account')
    server.push.failRead = true
    await page.getByRole('button', { name: /^Notifications/ }).click()
    const card = page.getByRole('region', { name: 'Desktop notifications' })
    await card.getByText('Notification fixture offline.').waitFor()
    assert.equal(await card.getByRole('button', { name: 'Enable desktop notifications' }).count(), 0)
    server.push.failRead = false
    await card.getByRole('button', { name: 'Check notification settings again' }).click()
    await card.getByRole('button', { name: 'Enable desktop notifications' }).waitFor()
    const press = async (control, key = 'Enter') => { await control.focus(); await page.keyboard.press(key) }
    for (const [width, height] of [[1400, 900], [390, 844]]) {
      await page.setViewportSize({ width, height })
      server.push.tests = 0
      await card.getByText('Optional browser notifications').waitFor()
      assert.equal(await card.getByRole('button', { name: 'Send test notification' }).count(), 0, 'No test is offered before notifications are enabled')
      await press(card.getByRole('button', { name: 'Enable desktop notifications' }))
      await card.getByText('Enabled in this browser').waitFor()
      // Enable is replaced by the two actions of an enabled browser: focus goes to the first.
      await focusOn(page, 'Send test notification')
      await page.keyboard.press('Enter')
      await card.getByRole('status').filter({ hasText: 'A test notification was sent to this browser.' }).waitFor()
      await focusOn(page, 'Send test notification')
      // A preference saves at once, and the checkbox keeps focus across the save that disables it.
      await press(card.getByLabel('A turn completes'), 'Space')
      await card.getByText('Notification preferences saved.').waitFor()
      await focusOn(page, 'A turn completes')
      await press(card.getByRole('button', { name: 'Send test notification' }))
      await card.getByRole('status').filter({ hasText: 'notification subscription has expired' }).waitFor()
      await card.getByText('Optional browser notifications').waitFor()
      assert.equal(await card.getByRole('button', { name: 'Send test notification' }).count(), 0, 'An expired subscription is no longer enabled')
      await focusOn(page, 'Enable desktop notifications')
    }
    assert.deepEqual(server.log.filter((entry) => entry.pathname === `/api/push/subscriptions/${pushSubscriptionId}/test`).map((entry) => [entry.method, entry.status]), [['POST', 204], ['POST', 410], ['POST', 204], ['POST', 410]])
    // Disable takes both actions away again.
    await page.keyboard.press('Enter')
    await card.getByText('Enabled in this browser').waitFor()
    // The push service forgot endpoints 1 and 2: enabling again asks the browser for another one each time.
    assert.deepEqual([...new Set(server.push.saved.map((saved) => saved.endpoint))], [1, 2, 3].map((number) => `https://push.fixture.invalid/endpoint-${number}`))
    // Enable hands focus on a frame after its buttons appear. A press before that starts a request under the hand-off,
    // which then finds every button disabled and settles on the card: no person presses within that frame.
    await focusOn(page, 'Send test notification')
    // A choice the server did not take is not shown as made.
    const failed = card.getByLabel('A turn fails or is cancelled')
    server.push.failSave = true
    await press(failed, 'Space')
    await card.getByText('Subscription fixture offline.').waitFor()
    assert.equal(await failed.isChecked(), true)
    server.push.failSave = false
    await card.getByRole('button', { name: 'Check notification settings again' }).click()
    await card.getByText('Enabled in this browser').waitFor()
    assert.equal(await failed.isChecked(), true)
    await press(card.getByRole('button', { name: 'Disable desktop notifications' }))
    await card.getByText('Desktop notifications disabled for this browser.').waitFor()
    await focusOn(page, 'Enable desktop notifications')
    server.push.available = false
    await page.close()
  })

  await check('a 401 tears the session down to Login with an explanation', async () => {
    const before = server.context
    server.signOut()
    await first.getByRole('status').filter({ hasText: 'Your session has ended.' }).waitFor()
    await signInForm(first).waitFor()
    await assertNoLeak(first, accounts.alice.secret, 'Alice Renamed')
    assert.notEqual(before, null)
    accounts.alice.displayName = 'Alice Example'
  })

  for (const [route, heading, action, capabilityPath] of [
    ['activate', 'Activate your account', 'Activate account', '/api/auth/activate'],
    ['reset', 'Choose a new password', 'Set password', '/api/auth/password-reset/complete'],
  ]) {
    await check(`#/${route}: the capability leaves the URL before anything else, and only an explicit POST sends it`, async () => {
      const link = await tab(context, route)
      const start = server.log.length
      await link.goto(`${origin}/#/${route}/bad-capability`)
      await link.getByRole('heading', { name: heading }).waitFor()
      assert.equal(new URL(link.url()).hash, '')
      assert.equal(await link.evaluate(() => location.hash + location.search), '')
      // The link is asked about once on load, in a POST body, never in an address.
      await link.getByLabel('New password', { exact: true }).waitFor()
      const onLoad = server.log.slice(start).filter((entry) => JSON.stringify(entry).includes('bad-capability'))
      assert.deepEqual(onLoad.map((entry) => [entry.method, entry.pathname, entry.search]), [['POST', route === 'activate' ? '/api/auth/activate/check' : '/api/auth/password-reset/check', '']])
      // A password shorter than the rule is refused on the page, with the server's wording, before anything is sent.
      await link.getByLabel('New password', { exact: true }).fill('too short')
      await link.getByLabel('Repeat it').fill('too short')
      await link.getByRole('button', { name: 'Show repeated password' }).click()
      assert.equal(await link.getByLabel('Repeat it').getAttribute('type'), 'text')
      assert.equal(await link.getByLabel('New password', { exact: true }).getAttribute('type'), 'password')
      await link.getByRole('button', { name: 'Hide repeated password' }).click()
      await link.getByRole('button', { name: action }).click()
      await link.getByRole('alert').filter({ hasText: 'Use at least 15 characters.' }).waitFor()
      assert.deepEqual(server.log.slice(start).filter((entry) => entry.pathname === capabilityPath), [], 'Not sent for a password the rule refuses')
      await link.getByLabel('New password', { exact: true }).fill('a-long-enough-password-1')
      await link.getByLabel('Repeat it').fill('different')
      await link.getByRole('button', { name: action }).click()
      await link.getByRole('alert').filter({ hasText: 'The two passwords differ.' }).waitFor()
      assert.equal(await link.getByLabel('Repeat it').evaluate(input => input === document.activeElement), true)
      await link.getByLabel('Repeat it').fill('a-long-enough-password-1')
      await link.getByRole('button', { name: action }).click()
      await link.getByRole('alert').filter({ hasText: 'invalid or has expired' }).waitFor()
      const posted = server.log.filter((entry) => entry.pathname === capabilityPath).at(-1)
      assert.equal(posted.method, 'POST')
      assert.equal(JSON.parse(posted.body).capability, 'bad-capability')
      assert.equal(posted.search, '')
      // Pasting a different link can reuse this very document. Neither the password, its Show state
      // nor the failed redemption belongs to the following account.
      await link.getByRole('button', { name: 'Show password', exact: true }).click()
      const rechecked = link.waitForResponse(response => response.url().endsWith('/check')
        && response.request().postDataJSON()?.capability === 'good-capability')
      await link.evaluate(route => { location.hash = '#/' + route + '/good-capability' }, route)
      await rechecked
      const next = link.getByLabel('New password', { exact: true })
      await next.waitFor()
      assert.equal(await next.inputValue(), '')
      assert.equal(await next.getAttribute('type'), 'password')
      assert.equal(await link.getByLabel('Repeat it').inputValue(), '')
      assert.equal(await link.getByRole('alert').count(), 0)
      assert.equal(await link.evaluate(() => location.hash + location.search), '')
      assert.equal(server.log.slice(start).filter(entry => entry.pathname === capabilityPath).length, 1)
      await link.reload()
      await link.close()
    })
  }

  await check('an activated account is told its username, and the sign-in form that follows starts with it', async () => {
    const link = await tab(context, 'activated')
    await link.goto(`${origin}/#/activate/good-capability`)
    await link.getByLabel('New password', { exact: true }).fill('bob-long-enough-password-1')
    await link.getByLabel('Repeat it').fill('bob-long-enough-password-1')
    await link.getByRole('button', { name: 'Activate account' }).click()
    await link.getByText('Your password is set. Sign in with it. Your username is bob.').waitFor()
    // The form is gone: keyboard focus is on what remains, not at the top of the page.
    await focusOn(link, 'Continue to Harness')
    await link.getByRole('button', { name: 'Continue to Harness' }).click()
    await link.getByRole('heading', { name: 'Sign in' }).waitFor()
    assert.equal(await link.getByLabel('Username').inputValue(), 'bob')
    assert.equal(await link.evaluate(() => document.activeElement?.getAttribute('name')), 'password', 'the password is the next thing to type')
    await link.close()
  })

  for (const [route, checkPath, text] of [
    ['activate', '/api/auth/activate/check', 'This activation link was already used, was replaced by a newer one, or has expired.'],
    // Found on a real mail server (round 6): an older reset mail's link showed the form and refused only after both passwords.
    ['reset', '/api/auth/password-reset/check', 'This reset link was already used, was replaced by a newer one, or has expired (a link lasts 30 minutes).'],
  ]) await check(`a used or expired ${route} link says so on arrival, without a form to fill in`, async () => {
    const link = await tab(context, 'used-link')
    const start = server.log.length
    await link.goto(`${origin}/#/${route}/used-capability`)
    await link.getByRole('alert').filter({ hasText: text }).waitFor()
    assert.equal(await link.getByLabel('New password', { exact: true }).count(), 0)
    assert.equal(new URL(link.url()).hash, '')
    await focusOn(link, 'Continue to Harness')
    // Asked about once, and nothing redeemed.
    const family = checkPath.slice(0, checkPath.lastIndexOf('/'))
    assert.deepEqual(server.log.slice(start).filter((entry) => entry.pathname.startsWith(family)).map((entry) => [entry.method, entry.pathname, entry.search]),
      [['POST', checkPath, '']])
    await link.getByRole('button', { name: 'Continue to Harness' }).click()
    await link.getByRole('heading', { name: 'Sign in' }).waitFor()
    await link.close()
  })

  await check('an operator recovery link for a disabled account says the account is disabled and who can enable it', async () => {
    const link = await tab(context, 'disabled')
    await link.goto(`${origin}/#/activate/disabled-capability`)
    await link.getByLabel('New password', { exact: true }).fill('bob-long-enough-password-1')
    await link.getByLabel('Repeat it').fill('bob-long-enough-password-1')
    await link.getByRole('button', { name: 'Activate account' }).click()
    await link.getByText('Your password is set for bob, but this account is disabled, so it cannot sign in yet. An Administrator can reactivate it in Settings → Accounts.').waitFor()
    assert.equal(await link.getByText('Sign in with it.').count(), 0)
    await link.close()
  })

  await check('#/verify-email: an already signed-in tab redeems only on request, then continues to its application', async () => {
    server.signIn(accounts.bob)
    const link = await tab(context, 'verify')
    await link.goto(`${origin}/#/verify-email/good-capability`)
    await link.getByRole('heading', { name: 'Confirm your recovery address' }).waitFor()
    assert.equal(new URL(link.url()).hash, '')
    await assertNoLeak(link, accounts.bob.secret, 'good-capability')
    assert.equal(server.log.filter((entry) => entry.pathname === '/api/auth/recovery-email/verify' && entry.tab === 'verify').length, 0)
    // Nothing to type: the one action has focus, ready for Enter (a real mail link left it on the page body).
    await focusOn(link, 'Confirm address')
    await link.getByRole('button', { name: 'Confirm address' }).click()
    await link.getByText('Your recovery address is confirmed.').waitFor()
    await link.getByRole('button', { name: 'Continue to Harness' }).click()
    await shown(link, accounts.bob).waitFor()
    await link.close()
    server.signOut()
  })

  await check('a malformed capability link is removed and refused without being sent', async () => {
    const link = await tab(context, 'malformed')
    const start = server.log.length
    await link.goto(`${origin}/#/activate/not%20a%20token`)
    await link.getByRole('alert').filter({ hasText: 'invalid or has expired' }).waitFor()
    assert.equal(new URL(link.url()).hash, '')
    assert.deepEqual(server.log.slice(start).filter((entry) => entry.pathname === '/api/auth/activate'), [])
    await link.close()
  })

  // Its own browser and server, with a fake clock, so typing a password can outlast the sign-in request's timeout.
  {
    const isolated = createServer()
    isolated.nativeSignIn = true
    const stepUpContext = await browser.newContext({ viewport: { width: 1400, height: 900 }, locale: 'en-US' })
    await stepUpContext.route('**/*', (route) => handle(isolated, route, labels))
    const page = await tab(stepUpContext, 'step-up')
    await page.clock.install()
    await page.goto(origin)
    await signInForm(page).waitFor()
    await login(page, accounts.alice)
    const card = page.locator('.provider-auth-card').filter({ hasText: 'Your own Codex' })
    const prompt = page.getByRole('dialog', { name: 'Confirm your password' })

    await check('a native sign-in refused for a stale password: Cancel says nothing started, and nothing is left uncertain', async () => {
      await nav(page, 'Account').click()
      await page.getByRole('button', { name: /^Providers/ }).click()
      await card.getByRole('button', { name: 'Sign in to Codex', exact: true }).click()
      await prompt.waitFor()
      await prompt.getByRole('button', { name: 'Cancel', exact: true }).click()
      await prompt.waitFor({ state: 'detached' })
      await card.getByRole('alert').filter({ hasText: 'Codex sign-in was not started, because your password was not confirmed.' }).waitFor()
      assert.equal(await card.getByText('may still be active').count(), 0)
      assert.deepEqual(isolated.signInStarts, ['refused'])
      await card.getByRole('button', { name: 'Sign in to Codex', exact: true }).waitFor()
    })

    await check('typing the password for longer than the request timeout still starts the sign-in once confirmed', async () => {
      await card.getByRole('button', { name: 'Sign in to Codex', exact: true }).click()
      await prompt.waitFor()
      await page.clock.runFor(90_000) // Longer than the 60-second transport bound.
      await prompt.getByLabel('Password').fill(accounts.alice.password)
      await prompt.getByRole('button', { name: 'Confirm', exact: true }).click()
      await prompt.waitFor({ state: 'detached' })
      await card.getByText('CODEX-1234', { exact: true }).waitFor()
      assert.deepEqual(isolated.signInStarts, ['refused', 'refused', 'started'])
      assert.equal(await card.getByText('timed out').count(), 0)
      await card.getByRole('button', { name: 'Cancel sign-in', exact: true }).click()
      await card.getByRole('button', { name: 'Start Codex sign-in again', exact: true }).waitFor()
    })

    await check('signing out after the server already ended the session signs out, without claiming otherwise', async () => {
      await page.getByRole('button', { name: /^Profile/ }).click()
      await page.getByRole('button', { name: 'Sign out', exact: true }).waitFor()
      // Expired or revoked elsewhere just as the person signs out: the logout POST is refused, its token now belonging
      // to no session. Ending it any earlier lets the page's own next request (a poll, a stream reconnect) end the
      // session first, which is correct but not what this check is about.
      isolated.endSessionBeforeLogout = true
      await page.getByRole('button', { name: 'Sign out', exact: true }).click()
      await signInForm(page).waitFor()
      assert.equal(await page.getByText('You are still signed in').count(), 0)
      assert.equal(isolated.log.filter((entry) => entry.pathname === '/api/auth/logout').at(-1).status, 400)
    })
    await stepUpContext.close()
  }

  await check('no page error and no unsolicited activity report', async () => {
    assert.deepEqual(pageErrors, [])
    assert.equal(server.log.filter((entry) => entry.pathname === '/api/auth/activity').length, 0, 'Under five minutes of input in this run')
  })
} finally {
  await browser?.close()
  await previewServer?.close()
  await app.dispose()
}

console.log(JSON.stringify({ passed: results.length, failed: failures.length, checks: results, failures, environment: { productionBuild: true, mockedHttp: true, chromium: browser?.version?.() ?? null } }, null, 2))
if (failures.length) process.exitCode = 1
