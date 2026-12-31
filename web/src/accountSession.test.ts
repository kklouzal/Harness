import assert from 'node:assert/strict'
import test from 'node:test'
import { AccountSessionController, createActivityReporter, decodeAuthState, isSessionChange, sessionKey, type SessionChange, type SessionControllerEnvironment } from './accountSession.ts'
import { scopedStorageKey } from './accountStorage.ts'
import { COMPOSER_SESSION_KEY } from './composerSession.ts'
import { ApiError } from './appApi.ts'
import { SessionTransport } from './sessionTransport.ts'
import { administrativeViewIds, visibleWorkspaceViewIds, workspaceViewIds } from './viewArchitecture.ts'

const instanceId = '99999999-0000-4000-8000-000000000000'
const user = (name: string, role = 'User') => ({ id: `${name}-id`, username: name, displayName: name.toUpperCase(), role })
const signedIn = (name: string, context: string, role = 'User') => ({
  authenticated: true, user: user(name, role), sessionContext: context, antiforgeryToken: `token-${context}`, emailRecovery: false,
})
const signedOut = (emailRecovery = false) => ({ authenticated: false, user: null, sessionContext: null, antiforgeryToken: 'anonymous-token', emailRecovery })
const bootstrap = {
  instanceId, contextSettings: { revision: 3 }, languagePacks: [],
  https: null, devices: { registered: 0, onTransitionRoot: 0 },
}

function browserStorage() {
  const entries = new Map<string, string>()
  return { entries, get length() { return entries.size }, key: (index: number) => [...entries.keys()][index] ?? null, removeItem: (key: string) => { entries.delete(key) } }
}

function fixture(initial: unknown = signedOut(), overrides: Partial<SessionControllerEnvironment> = {}) {
  const log: string[] = []
  const posted: SessionChange[] = []
  const bound: string[] = []
  let receive: (change: SessionChange) => void = () => undefined
  const state = { current: initial as unknown }
  const transport = new SessionTransport(() => (async () => Response.json({})) as typeof fetch)
  const storage = browserStorage()
  const controller = new AccountSessionController({
    transport,
    readState: async () => { log.push('state'); if (state.current instanceof Error) throw state.current; return state.current },
    readBootstrap: async () => { log.push(`bootstrap:${transport.current()?.sessionContext}`); return bootstrap },
    sessionBound: (userId) => { bound.push(`${userId}:${transport.current()?.sessionContext}`) },
    postLogout: async () => { log.push('logout') },
    channel: { post: (change) => posted.push(change), subscribe: (listener) => { receive = listener } },
    privateStorage: () => storage,
    clearApplicationRoute: () => { log.push('route-cleared') },
    commitNow: (update) => { update(); log.push('committed') },
    retirePushDelivery: async () => { log.push('retire-push') },
    closeNotifications: async () => { log.push('close-notifications') },
    ...overrides,
  }, null)
  return { controller, transport, state, log, posted, bound, storage, otherTab: (change: SessionChange) => receive(change) }
}

const view = (controller: AccountSessionController) => controller.getSnapshot().view
const contextOf = (controller: AccountSessionController) => {
  const shown = view(controller)
  return shown.phase === 'signed-in' ? shown.session.sessionContext : null
}
const settle = () => new Promise((resolve) => setImmediate(resolve))
const suspended = (transport: SessionTransport) => (transport as unknown as { suspended: unknown }).suspended !== null

test('nothing private exists until the server names a session, and the state read comes first', async () => {
  const { controller, log, transport } = fixture(signedIn('alice', 'c1'))
  assert.equal(view(controller).phase, 'loading')
  assert.equal(transport.current(), null)
  await controller.start()
  assert.deepEqual(log, ['state', 'bootstrap:c1'])
  assert.equal(contextOf(controller), 'c1')
})

test('what the application reads first may be asked for beside the bootstrap, once the session is bound', async () => {
  let readBootstrap: (value: unknown) => void = () => undefined
  const { controller, bound } = fixture(signedIn('alice', 'c1'), { readBootstrap: () => new Promise((resolve) => { readBootstrap = resolve }) })
  assert.deepEqual(bound, [])
  const started = controller.start()
  await new Promise((resolve) => setImmediate(resolve))
  assert.deepEqual(bound, ['alice-id:c1'])
  assert.equal(view(controller).phase, 'loading')
  readBootstrap(bootstrap)
  await started
  assert.equal(contextOf(controller), 'c1')

  const away = fixture(signedOut(true))
  await away.controller.start()
  assert.deepEqual(away.bound, [], 'nobody is signed in')
})

test('signed out, the page offers login and carries a token, without binding a session', async () => {
  const { controller, transport } = fixture(signedOut(true))
  const tokens: string[] = []
  const setToken = transport.setAntiforgeryToken.bind(transport)
  transport.setAntiforgeryToken = (token) => { tokens.push(token); setToken(token) }
  await controller.start()
  assert.deepEqual(view(controller), { phase: 'signed-out', emailRecovery: true, notice: null })
  assert.equal(transport.current(), null)
  assert.deepEqual(tokens, ['anonymous-token'])
})

test('the application key changes with user, context and role: any of them is a remount', async () => {
  const { controller, state } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const first = view(controller)
  assert.equal(first.phase, 'signed-in')
  const key = sessionKey((first as { session: Parameters<typeof sessionKey>[0] }).session)
  assert.match(key, new RegExp(`^${instanceId}:alice-id:c1:User$`))
  state.current = signedIn('alice', 'c2')
  await controller.revalidate()
  const second = view(controller) as { session: Parameters<typeof sessionKey>[0] }
  assert.notEqual(sessionKey(second.session), key)
})

test('the same session stays mounted and picks up a changed display name', async () => {
  const { controller, state, log } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const before = view(controller) as { session: Parameters<typeof sessionKey>[0] }
  state.current = { ...signedIn('alice', 'c1'), user: { ...user('alice'), displayName: 'Renamed' } }
  await controller.revalidate()
  const after = view(controller) as { session: { user: { displayName: string } } & Parameters<typeof sessionKey>[0] }
  assert.equal(sessionKey(after.session), sessionKey(before.session))
  assert.equal(after.session.user.displayName, 'Renamed')
  assert.equal(log.filter((entry) => entry.startsWith('bootstrap')).length, 1)
})

test('a 401 ends the session: requests abort, the app unmounts before drafts go, and other tabs hear', async () => {
  const { controller, transport, state, log, posted, storage } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const binding = transport.current()!
  const draftKey = scopedStorageKey({ instanceId, userId: 'alice-id' }, COMPOSER_SESSION_KEY)
  storage.entries.set(draftKey, 'private draft')
  state.current = signedOut()
  await controllerRefuses(transport, 'authentication_required', 401)
  await settle()
  assert.equal(binding.signal.aborted, true)
  assert.equal(transport.current(), null)
  assert.equal(storage.entries.has(draftKey), false)
  assert.ok(log.includes('committed'))
  assert.deepEqual(posted.at(-1), { type: 'harness-session-change', event: 'ended', sessionContext: 'c1' })
  const shown = view(controller)
  assert.equal(shown.phase, 'signed-out')
  assert.match((shown as { notice: string }).notice, /session has ended/)
})

async function controllerRefuses(transport: SessionTransport, code: string, status: number): Promise<void> {
  const refused = new SessionTransport(() => (async () => Response.json({ code }, { status })) as typeof fetch)
  // The refusal path is exercised through the real classifier, bound to the same session the controller holds.
  const binding = transport.current()!
  refused.setRefusalListener((refusal) => (transport as unknown as { listener: (r: string, b: unknown) => void }).listener(refusal, binding))
  refused.bind({ sessionContext: binding.sessionContext, userId: binding.userId })
  await refused.exchange('/api/anything', { method: 'POST' }, async (response) => response)
}

test('a context mismatch re-bootstraps into the new session without replaying anything', async () => {
  const { controller, transport, state, log, posted } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const old = transport.current()!
  state.current = signedIn('bob', 'c2')
  await controllerRefuses(transport, 'session_context_mismatch', 409)
  await settle()
  assert.equal(old.signal.aborted, true)
  assert.equal(contextOf(controller), 'c2')
  assert.equal(transport.current()!.userId, 'bob-id')
  assert.deepEqual(log.filter((entry) => entry.startsWith('bootstrap')), ['bootstrap:c1', 'bootstrap:c2'])
  assert.ok(log.includes('close-notifications'), 'A different account does not inherit notifications')
  assert.equal(posted.length, 0)
})

test('a server that refuses a context it also reports stops at a retry instead of looping', async () => {
  const { controller, transport, log } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  await controllerRefuses(transport, 'session_context_mismatch', 409)
  await settle()
  assert.equal(view(controller).phase, 'failed')
  assert.equal(log.filter((entry) => entry.startsWith('bootstrap')).length, 1)
})

test('an antiforgery refusal refreshes the token for the same session, keeping the page and retrying nothing', async () => {
  const { controller, transport, state, log } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const binding = transport.current()!
  state.current = { ...signedIn('alice', 'c1'), antiforgeryToken: 'fresh-token' }
  transport.setAntiforgeryToken('stale-token')
  await controllerRefuses(transport, 'antiforgery_failed', 400)
  await settle()
  assert.equal(transport.current(), binding)
  assert.equal(contextOf(controller), 'c1')
  assert.deepEqual(log.filter((entry) => entry === 'state').length, 2)
  assert.equal((transport as unknown as { antiforgeryToken: string }).antiforgeryToken, 'fresh-token')
})

test('an antiforgery refusal that finds another account ends the session instead of retrying under it', async () => {
  const { controller, transport, state } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const old = transport.current()!
  state.current = signedIn('bob', 'c2')
  await controllerRefuses(transport, 'antiforgery_failed', 400)
  await settle()
  assert.equal(old.signal.aborted, true)
  assert.equal(transport.current()!.userId, 'bob-id')
})

test('a failed token refresh leaves a visible session in place', async () => {
  const { controller, transport, state } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const binding = transport.current()!
  state.current = new Error('offline')
  await controllerRefuses(transport, 'antiforgery_failed', 400)
  await settle()
  assert.equal(transport.current(), binding)
  assert.equal(contextOf(controller), 'c1')
})

test('fresh-authentication refusal raises the prompt and nothing else', async () => {
  const { controller, transport, log } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const before = log.length
  await controllerRefuses(transport, 'fresh_authentication_required', 403)
  assert.equal(controller.getSnapshot().reauthentication, true)
  assert.equal(log.length, before)
  controller.dismissReauthentication()
  assert.equal(controller.getSnapshot().reauthentication, false)
})

test('actions waiting on a password share one prompt, and confirming, cancelling or ending the session answers them all', async () => {
  const { controller, transport } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const ask = () => (transport as unknown as { reauthenticator: () => Promise<boolean> }).reauthenticator()
  const first = [ask(), ask()]
  assert.equal(controller.getSnapshot().reauthentication, true)
  controller.completeReauthentication()
  assert.deepEqual(await Promise.all(first), [true, true])
  assert.equal(controller.getSnapshot().reauthentication, false)
  const second = ask()
  controller.dismissReauthentication()
  assert.equal(await second, false)
  const third = ask()
  await controller.signOut()
  assert.equal(await third, false)
})

test('an action whose own signal aborts stops waiting on the password, and the prompt closes when nothing waits', async () => {
  const { controller, transport } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const ask = (signal: AbortSignal | null) => (transport as unknown as { reauthenticator: (signal: AbortSignal | null) => Promise<boolean> }).reauthenticator(signal)
  const first = new AbortController(), second = new AbortController()
  const waiting = [ask(first.signal), ask(second.signal)]
  assert.equal(controller.getSnapshot().reauthentication, true)
  first.abort()
  await assert.rejects(waiting[0]!, (error) => error instanceof DOMException && error.name === 'AbortError')
  assert.equal(controller.getSnapshot().reauthentication, true, 'another action still waits')
  second.abort()
  await assert.rejects(waiting[1]!, (error) => error instanceof DOMException && error.name === 'AbortError')
  assert.equal(controller.getSnapshot().reauthentication, false)
  const aborted = new AbortController()
  aborted.abort()
  await assert.rejects(ask(aborted.signal))
  assert.equal(controller.getSnapshot().reauthentication, false, 'an already-aborted action never opens the prompt')
  const confirmed = ask(new AbortController().signal)
  controller.completeReauthentication()
  assert.equal(await confirmed, true)
})

test('signing out after the server already ended the session completes the sign-out', async () => {
  for (const refusal of [new ApiError('Sign in to continue.', 401, 'authentication_required'),
    new ApiError('This page\'s security token is out of date. Reload and try again.', 400, 'antiforgery_failed')]) {
    const { controller, transport, state, posted } = fixture(signedIn('alice', 'c1'), { postLogout: async () => { throw refusal } })
    await controller.start()
    const binding = transport.current()!
    state.current = signedOut()
    await controller.signOut()
    assert.equal(binding.signal.aborted, true, refusal.code!)
    assert.equal(view(controller).phase, 'signed-out')
    assert.deepEqual(posted, [{ type: 'harness-session-change', event: 'ended', sessionContext: 'c1' }])
  }
  // A refusal while the server still holds the session leaves it up, and says so by rejecting.
  const refused = fixture(signedIn('alice', 'c1'), { postLogout: async () => { throw new ApiError('Busy', 503) } })
  await refused.controller.start()
  await assert.rejects(refused.controller.signOut(), ApiError)
  assert.equal(contextOf(refused.controller), 'c1')
  assert.deepEqual(refused.posted, [])
})

test('sign-out retires delivery while authenticated, then ends everything and tells other tabs', async () => {
  const { controller, transport, state, log, posted, storage } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const binding = transport.current()!
  const draftKey = scopedStorageKey({ instanceId, userId: 'alice-id' }, COMPOSER_SESSION_KEY)
  storage.entries.set(draftKey, 'draft')
  state.current = signedOut()
  log.length = 0
  await controller.signOut()
  assert.deepEqual(log.slice(0, 3), ['retire-push', 'close-notifications', 'logout'])
  assert.equal(binding.signal.aborted, true)
  assert.equal(storage.entries.has(draftKey), false)
  assert.ok(log.includes('route-cleared'), 'The next account does not land on this one’s view')
  assert.deepEqual(posted, [{ type: 'harness-session-change', event: 'ended', sessionContext: 'c1' }])
  assert.equal(view(controller).phase, 'signed-out')
})

test('sign-out never sends when another account takes over during browser cleanup', async () => {
  let finishCleanup!: () => void
  const cleanup = new Promise<void>((resolve) => { finishCleanup = resolve })
  const { controller, state, log, posted } = fixture(signedIn('alice', 'c1'), { retirePushDelivery: () => cleanup })
  await controller.start()
  const signOut = controller.signOut()
  state.current = signedIn('bob', 'c2')
  await controller.revalidate()
  finishCleanup()
  await signOut
  assert.equal(contextOf(controller), 'c2')
  assert.equal(log.includes('logout'), false)
  assert.deepEqual(posted, [])
})

test('a sign-out reply still ends its session after that session was refreshed', async () => {
  let finishLogout!: () => void
  const response = new Promise<void>((resolve) => { finishLogout = resolve })
  const { controller, state, transport, posted } = fixture(signedIn('alice', 'c1'), {
    postLogout: (binding) => {
      assert.equal(binding.sessionContext, 'c1')
      return response
    },
  })
  await controller.start()
  const binding = transport.current()!
  const signOut = controller.signOut()
  await settle()
  await controller.revalidate()
  state.current = signedOut()
  finishLogout()
  await signOut
  assert.equal(binding.signal.aborted, true)
  assert.equal(view(controller).phase, 'signed-out')
  assert.deepEqual(posted, [{ type: 'harness-session-change', event: 'ended', sessionContext: 'c1' }])
})

test('a logout notification from another tab preserves a replacement session', async () => {
  const { controller, transport, otherTab } = fixture(signedIn('bob', 'c2'))
  await controller.start()
  const binding = transport.current()
  otherTab({ type: 'harness-session-change', event: 'ended', sessionContext: 'c1' })
  assert.equal(transport.current(), binding)
  assert.equal(contextOf(controller), 'c2')
})

test('a completed password change ends only the session that made it', async () => {
  const { controller, transport, state, posted } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const original = transport.current()!
  state.current = signedIn('bob', 'c2')
  await controller.revalidate()
  const replacement = transport.current()!
  await controller.sessionEndedByServer(original, 'Alice changed her password.')
  assert.equal(transport.current(), replacement)
  assert.deepEqual(posted, [])
  state.current = signedOut()
  await controller.sessionEndedByServer(replacement, 'Bob changed his password.')
  assert.deepEqual(view(controller), { phase: 'signed-out', emailRecovery: false, notice: 'Bob changed his password.' })
  assert.deepEqual(posted, [{ type: 'harness-session-change', event: 'ended', sessionContext: 'c2' }])
})

test('a logout the server did not take leaves the session up, and says so by rejecting', async () => {
  const failure = new Error('offline')
  const { controller, transport, posted } = fixture(signedIn('alice', 'c1'), { postLogout: async () => { throw failure } })
  await controller.start()
  const binding = transport.current()
  await assert.rejects(controller.signOut(), (error) => error === failure)
  assert.equal(transport.current(), binding)
  assert.equal(contextOf(controller), 'c1')
  assert.deepEqual(posted, [])
})

test('another tab’s sign-out tears this tab down immediately, before the server has answered', async () => {
  let answer: (value: unknown) => void = () => undefined
  const { controller, transport, otherTab, log } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const binding = transport.current()!
  ;(controller as unknown as { environment: SessionControllerEnvironment }).environment.readState =
    () => new Promise((resolve) => { answer = resolve })
  otherTab({ type: 'harness-session-change', event: 'ended', sessionContext: null })
  assert.equal(binding.signal.aborted, true)
  assert.equal(view(controller).phase, 'loading')
  assert.ok(log.includes('committed'))
  answer(signedOut())
  await settle()
  assert.equal(view(controller).phase, 'signed-out')
})

test('another tab’s login moves this tab to that account, with no Alice state surviving', async () => {
  const { controller, transport, state, otherTab } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const alice = transport.current()!
  state.current = signedIn('bob', 'c2')
  otherTab({ type: 'harness-session-change', event: 'started', sessionContext: 'c2' })
  await settle()
  await settle()
  assert.equal(alice.signal.aborted, true)
  assert.equal(contextOf(controller), 'c2')
})

test('a login in another tab that kept this session changes nothing here', async () => {
  const { controller, transport, otherTab, log } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const binding = transport.current()
  const before = log.length
  otherTab({ type: 'harness-session-change', event: 'started', sessionContext: 'c1' })
  await settle()
  assert.equal(transport.current(), binding)
  assert.equal(log.length, before)
})

test('a login tab mounts when another tab signs in', async () => {
  const { controller, state, otherTab } = fixture(signedOut())
  await controller.start()
  assert.equal(view(controller).phase, 'signed-out')
  state.current = signedIn('bob', 'c2')
  otherTab({ type: 'harness-session-change', event: 'started', sessionContext: 'c2' })
  await settle()
  await settle()
  assert.equal(contextOf(controller), 'c2')
})

test('channel messages are validated: a malformed one is not a session change', () => {
  assert.equal(isSessionChange({ type: 'harness-session-change', event: 'ended', sessionContext: null }), true)
  for (const value of [null, 'ended', { type: 'other', event: 'ended', sessionContext: null },
    { type: 'harness-session-change', event: 'hijack', sessionContext: null }, { type: 'harness-session-change', event: 'started', sessionContext: 1 }])
    assert.equal(isSessionChange(value), false, JSON.stringify(value))
})

test('pagehide hides private UI at once and holds traffic; a restore reveals only after revalidation', async () => {
  const { controller, transport, log } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  controller.suspend()
  assert.deepEqual((view(controller) as { suspended: boolean }).suspended, true)
  assert.equal(suspended(transport), true)
  assert.ok(log.includes('committed'))
  log.length = 0
  let answer: (value: unknown) => void = () => undefined
  ;(controller as unknown as { environment: SessionControllerEnvironment }).environment.readState =
    () => new Promise((resolve) => { answer = resolve })
  controller.resume()
  await settle()
  assert.equal((view(controller) as { suspended: boolean }).suspended, true, 'Still hidden until the server answers')
  assert.equal(suspended(transport), true)
  answer(signedIn('alice', 'c1'))
  await settle()
  assert.equal((view(controller) as { suspended: boolean }).suspended, false)
  assert.equal(suspended(transport), false)
})

test('a page restored after someone else signed in never reveals the old account', async () => {
  const { controller, transport, state } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const old = transport.current()!
  controller.suspend()
  state.current = signedIn('bob', 'c2')
  controller.resume()
  await settle()
  await settle()
  assert.equal(old.signal.aborted, true)
  assert.equal(contextOf(controller), 'c2')
})

test('a restore that cannot reach the server shows no private content, and a retry finding the same session restores it', async () => {
  const { controller, transport, state, storage } = fixture(signedIn('alice', 'c1'))
  await controller.start()
  const draftKey = scopedStorageKey({ instanceId, userId: 'alice-id' }, COMPOSER_SESSION_KEY)
  storage.entries.set(draftKey, 'draft')
  controller.suspend()
  state.current = new Error('offline')
  controller.resume()
  await settle()
  assert.equal(view(controller).phase, 'failed')
  assert.equal(storage.entries.has(draftKey), true)
  state.current = signedIn('alice', 'c1')
  await controller.revalidate()
  assert.equal(contextOf(controller), 'c1')
  assert.equal(suspended(transport), false)
})

test('an older revalidation that lost to a newer one changes nothing', async () => {
  const answers: Array<(value: unknown) => void> = []
  const { controller } = fixture(signedOut(), { readState: () => new Promise((resolve) => { answers.push(resolve) }) })
  const older = controller.revalidate()
  const newer = controller.revalidate()
  answers[1]!(signedOut(true))
  await newer
  answers[0]!(signedIn('alice', 'c1'))
  await older
  assert.deepEqual(view(controller), { phase: 'signed-out', emailRecovery: true, notice: null })
})

test('a bootstrap failure offers a retry and leaves no session bound', async () => {
  const { controller, transport } = fixture(signedIn('alice', 'c1'), { readBootstrap: async () => { throw new Error('unavailable') } })
  await controller.start()
  assert.equal(view(controller).phase, 'failed')
  assert.equal(transport.current(), null)
})

test('an invalid state or bootstrap response is a failure, never an implicit identity', async () => {
  for (const state of [null, {}, { authenticated: true, antiforgeryToken: 't', emailRecovery: false, user: { id: 'x' }, sessionContext: 'c' },
    { ...signedIn('alice', 'c1'), user: user('alice', 'Owner') }, { ...signedIn('alice', 'c1'), sessionContext: null }])
    assert.throws(() => decodeAuthState(state), /invalid session/, JSON.stringify(state))
  const { controller, transport } = fixture(signedIn('alice', 'c1'), { readBootstrap: async () => ({ instanceId: 'not-a-uuid' }) })
  await controller.start()
  assert.equal(view(controller).phase, 'failed')
  assert.equal(transport.current(), null)
})

test('activity comes from trusted input on a visible page, at most once per interval', () => {
  let clock = 1_000_000
  let visible = true
  let sent = 0
  const report = createActivityReporter({ send: () => { sent += 1 }, now: () => clock, visible: () => visible, intervalMilliseconds: 300_000 })
  report({ isTrusted: true })
  assert.equal(sent, 0, 'Sign-in itself just counted')
  clock += 300_000
  report({ isTrusted: false })
  assert.equal(sent, 0, 'A scripted event is not a person')
  visible = false
  report({ isTrusted: true })
  assert.equal(sent, 0, 'A background tab is not activity')
  visible = true
  report({ isTrusted: true })
  report({ isTrusted: true })
  assert.equal(sent, 1)
  clock += 299_999
  report({ isTrusted: true })
  assert.equal(sent, 1)
  clock += 1
  report({ isTrusted: true })
  assert.equal(sent, 2)
})

test('navigation follows the role: Users never list administrative views, and every account has its own sections', () => {
  const user = visibleWorkspaceViewIds('User')
  const administrator = visibleWorkspaceViewIds('Administrator')
  for (const view of ['chat', 'cron', 'agents', 'memory-wiki', 'skill-library', 'account', 'devices'] as const) {
    assert.ok(user.includes(view), view)
    assert.ok(administrator.includes(view), view)
  }
  assert.deepEqual([...administrativeViewIds].sort(), ['channel-bindings', 'settings'])
  for (const view of administrativeViewIds) {
    assert.equal(user.includes(view), false, view)
    assert.equal(administrator.includes(view), true, view)
  }
  assert.deepEqual(administrator, workspaceViewIds)
})

test('a redeemed link suggests its username to the next sign-in form, and a new session clears it', async () => {
  const { controller, state } = fixture(signedOut())
  await controller.start()
  assert.equal(controller.getSnapshot().suggestedUsername, null)
  controller.openCapability({ kind: 'activate', capability: 'good' })
  controller.dismissCapability('carol')
  assert.equal(controller.getSnapshot().capability, null)
  assert.equal(controller.getSnapshot().suggestedUsername, 'carol')
  // A link that names nobody (a reset, a confirmed address) suggests nothing.
  controller.dismissCapability()
  assert.equal(controller.getSnapshot().suggestedUsername, null)
  controller.dismissCapability('carol')
  state.current = signedIn('carol', 'c9')
  await controller.completeLogin()
  assert.equal(view(controller).phase, 'signed-in')
  assert.equal(controller.getSnapshot().suggestedUsername, null, 'the form after a later sign-out starts empty')
})
