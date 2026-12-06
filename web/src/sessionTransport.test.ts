import assert from 'node:assert/strict'
import test from 'node:test'
import { ReauthenticationCancelledError, RequestTimeoutError, SessionEndedError, SessionTransport, type SessionRefusal } from './sessionTransport.ts'

const alice = { sessionContext: 'aaaaaaaa-0000-4000-8000-000000000001', userId: 'alice' }
const bob = { sessionContext: 'bbbbbbbb-0000-4000-8000-000000000002', userId: 'bob' }

function fixture(reply: () => Response | Promise<Response> = () => Response.json({ ok: true })) {
  const requests: Array<{ path: string; init: RequestInit; headers: Headers }> = []
  const transport = new SessionTransport(() => (async (path: RequestInfo | URL, init: RequestInit = {}) => {
    requests.push({ path: String(path), init, headers: new Headers(init.headers) })
    return reply()
  }) as typeof fetch)
  const refused: Array<{ refusal: SessionRefusal; context: string | null }> = []
  transport.setRefusalListener((refusal, binding) => refused.push({ refusal, context: binding?.sessionContext ?? null }))
  return { transport, requests, refused }
}

const send = (transport: SessionTransport, path: string, init: RequestInit = {}, binding = transport.current()) =>
  transport.exchange(path, init, async (response) => response, binding)

test('every API request names its session, and an unsafe one its antiforgery token', async () => {
  const { transport, requests } = fixture()
  transport.setAntiforgeryToken('token-1')
  transport.bind(alice)
  await send(transport, '/api/agents')
  await send(transport, '/api/agents', { method: 'POST', body: '{}' })
  await send(transport, '/api/agents/1', { method: 'delete' })
  assert.equal(requests[0]!.headers.get('X-Harness-Session-Context'), alice.sessionContext)
  assert.equal(requests[0]!.headers.has('X-Harness-Antiforgery'), false)
  assert.equal(requests[1]!.headers.get('X-Harness-Antiforgery'), 'token-1')
  assert.equal(requests[1]!.headers.get('X-Harness-Session-Context'), alice.sessionContext)
  assert.equal(requests[2]!.headers.get('X-Harness-Antiforgery'), 'token-1')
})

test('bootstrap routes carry no session context, but logout, activity and reauthentication do', async () => {
  const { transport, requests } = fixture()
  transport.setAntiforgeryToken('token-1')
  transport.bind(alice)
  for (const path of ['/api/auth/state', '/api/auth/login', '/api/auth/activate', '/api/auth/activate/check',
    '/api/auth/password-reset/request', '/api/auth/password-reset/complete', '/api/auth/password-reset/check', '/api/auth/recovery-email/verify'])
    await send(transport, path, { method: 'POST' })
  for (const request of requests) {
    assert.equal(request.headers.has('X-Harness-Session-Context'), false, request.path)
    assert.equal(request.headers.get('X-Harness-Antiforgery'), 'token-1', request.path)
  }
  requests.length = 0
  await send(transport, '/api/auth/logout', { method: 'POST' })
  await send(transport, '/api/auth/activity', { method: 'POST' })
  await send(transport, '/api/auth/reauthenticate', { method: 'POST' })
  assert.deepEqual(requests.map((request) => request.headers.get('X-Harness-Session-Context')),
    [alice.sessionContext, alice.sessionContext, alice.sessionContext])
})

test('no session headers ever leave for anything but a same-origin API path', async () => {
  const { transport, requests } = fixture()
  transport.setAntiforgeryToken('token-1')
  transport.bind(alice)
  for (const path of ['https://elsewhere.example/api/agents', '//elsewhere.example/api/agents', '/fixture'])
    await send(transport, path, { method: 'POST' })
  for (const request of requests) assert.equal(request.init.headers, undefined, request.path)
})

test('a session-bound request without a session never reaches the network', async () => {
  const { transport, requests } = fixture()
  await assert.rejects(send(transport, '/api/agents'), SessionEndedError)
  assert.equal(requests.length, 0)
})

test('cookie-changing requests from different page transports wait for the prior response headers', async () => {
  let startLogout!: () => void
  const started = new Promise<void>((resolve) => { startLogout = resolve })
  let finishLogout!: (response: Response) => void
  const response = new Promise<Response>((resolve) => { finishLogout = resolve })
  const oldPage = fixture(() => { startLogout(); return response })
  const loginPage = fixture()
  oldPage.transport.bind(alice)
  const logout = send(oldPage.transport, '/api/auth/logout', { method: 'POST' })
  await started
  const login = send(loginPage.transport, '/api/auth/login', { method: 'POST' })
  const lockState = await navigator.locks.query()
  assert.equal(lockState.held?.some((lock) => lock.name === 'harness-session-cookie'), true)
  assert.equal(lockState.pending?.some((lock) => lock.name === 'harness-session-cookie'), true)
  assert.equal(loginPage.requests.length, 0)
  finishLogout(new Response(null, { status: 204 }))
  await Promise.all([logout, login])
  assert.equal(loginPage.requests.length, 1)
})

test('ending a session aborts its requests, and a reply that outlives it is discarded even when it succeeded', async () => {
  let deliver: (response: Response) => void = () => undefined
  const { transport, requests } = fixture(() => new Promise((resolve) => { deliver = resolve }))
  const binding = transport.bind(alice)
  const late = send(transport, '/api/agents')
  await new Promise((resolve) => setImmediate(resolve))
  transport.unbind()
  assert.equal(binding.signal.aborted, true)
  assert.equal(requests[0]!.init.signal!.aborted, true)
  // An independently owned transport ignores abort and still answers: nothing downstream may see it.
  deliver(Response.json({ private: 'Alice' }))
  await assert.rejects(late, SessionEndedError)
})

test('a refusal that finishes decoding after the session changes cannot prompt or notify the new account', async () => {
  for (const replayable of [true, false]) {
    let startDecoding!: () => void
    const decoding = new Promise<void>((resolve) => { startDecoding = resolve })
    let finishDecoding!: (body: unknown) => void
    const body = new Promise<unknown>((resolve) => { finishDecoding = resolve })
    const response = new Response(null, { status: 403 })
    response.clone = () => ({ json: () => { startDecoding(); return body } }) as Response
    const { transport, refused, requests } = fixture(() => response)
    let confirmations = 0
    if (replayable) transport.setReauthenticator(async () => { confirmations++; return true })
    transport.bind(alice)
    const request = send(transport, '/api/https', { method: 'DELETE' })
    await decoding
    transport.bind(bob)
    finishDecoding({ code: 'fresh_authentication_required' })
    await assert.rejects(request, SessionEndedError)
    assert.deepEqual(refused, [])
    assert.equal(confirmations, 0)
    assert.equal(requests.length, 1)
  }
})

test('a caller signal and the session both abort a request still being read, and neither keeps a listener after it', async () => {
  const { transport, requests } = fixture()
  const binding = transport.bind(alice)
  const added = { owner: 0, removed: 0 }
  const { addEventListener, removeEventListener } = binding.signal
  binding.signal.addEventListener = function (this: AbortSignal, ...args: Parameters<typeof addEventListener>) { added.owner += 1; return addEventListener.apply(this, args) } as typeof addEventListener
  binding.signal.removeEventListener = function (this: AbortSignal, ...args: Parameters<typeof removeEventListener>) { added.removed += 1; return removeEventListener.apply(this, args) } as typeof removeEventListener
  const caller = new AbortController()
  await transport.exchange('/api/agents', { signal: caller.signal }, async () => {
    assert.equal(requests[0]!.init.signal!.aborted, false)
    caller.abort()
    assert.equal(requests[0]!.init.signal!.aborted, true)
  })
  assert.equal(added.owner, 1)
  assert.equal(added.removed, 1)

  const second = new AbortController()
  await assert.rejects(transport.exchange('/api/agents', { signal: second.signal }, async () => {
    transport.unbind()
    assert.equal(requests[1]!.init.signal!.aborted, true)
  }), SessionEndedError)
})

test('a binding pinned by a stream is refused after another account is bound, without a request', async () => {
  const { transport, requests } = fixture()
  const pinned = transport.bind(alice)
  await send(transport, '/api/notifications/events/v2', {}, pinned)
  assert.equal(requests[0]!.headers.get('X-Harness-Session-Context'), alice.sessionContext)
  transport.bind(bob)
  await assert.rejects(send(transport, '/api/notifications/events/v2', {}, pinned), SessionEndedError)
  assert.equal(requests.length, 1)
})

test('the four session refusals reach the owner by their exact status and code', async () => {
  const cases: Array<[number, string, SessionRefusal | null]> = [
    [401, 'authentication_required', 'authentication_required'],
    [409, 'session_context_mismatch', 'session_context_mismatch'],
    [400, 'antiforgery_failed', 'antiforgery_failed'],
    [403, 'fresh_authentication_required', 'fresh_authentication_required'],
    // Same statuses, other meanings: a wrong password, a domain conflict and a plain role refusal.
    [401, 'invalid_credentials', null],
    [409, 'username_taken', null],
    [400, 'capability_invalid', null],
    [403, 'administrator_required', null],
  ]
  for (const [status, code, expected] of cases) {
    const { transport, refused } = fixture(() => Response.json({ error: 'Refused', code }, { status }))
    transport.bind(alice)
    const response = await send(transport, '/api/anything', { method: 'POST' })
    assert.equal(response.status, status)
    assert.equal(await response.json().then((body: { code: string }) => body.code), code, 'The caller can still read the refusal')
    assert.deepEqual(refused, expected ? [{ refusal: expected, context: alice.sessionContext }] : [], `${status} ${code}`)
  }
  const { transport, refused } = fixture(() => new Response('<html>', { status: 401 }))
  transport.bind(alice)
  await send(transport, '/api/anything')
  assert.deepEqual(refused, [])
})

test('a suspended page holds requests until the session is confirmed, and an ended one rejects them', async () => {
  const { transport, requests } = fixture()
  const binding = transport.bind(alice)
  let suspensions = 0
  const stop = transport.onSuspend(() => { suspensions += 1 })
  transport.suspend()
  transport.suspend()
  assert.equal(suspensions, 1)
  const held = send(transport, '/api/agents')
  await new Promise((resolve) => setImmediate(resolve))
  assert.equal(requests.length, 0)
  transport.resume()
  await held
  assert.equal(requests.length, 1)

  transport.suspend()
  const rejected = send(transport, '/api/agents')
  transport.unbind()
  await assert.rejects(rejected, SessionEndedError)
  await assert.rejects(transport.whenResumed(binding), SessionEndedError)
  stop()
})

test('a browser-driven URL gets the session context exactly once and stays well formed', () => {
  const { transport } = fixture()
  assert.equal(transport.resourceUrl('/api/attachments/1/preview'), '/api/attachments/1/preview')
  transport.bind(alice)
  assert.equal(transport.resourceUrl('/api/attachments/1/preview'), `/api/attachments/1/preview?sessionContext=${alice.sessionContext}`)
  assert.equal(transport.resourceUrl('/api/attachments/1/content?download=true'), `/api/attachments/1/content?download=true&sessionContext=${alice.sessionContext}`)
})

test('a stale-password refusal asks for the password, then sends the same request once more', async () => {
  const replies = [Response.json({ code: 'fresh_authentication_required' }, { status: 403 }), Response.json({ ok: true })]
  const { transport, requests, refused } = fixture(() => replies.shift()!)
  let asked = 0
  transport.setReauthenticator(async () => { asked++; return true })
  transport.bind(alice)
  const response = await send(transport, '/api/admin/accounts/x', { method: 'DELETE', body: '{"a":1}' })
  assert.equal(response.status, 200)
  assert.equal(asked, 1)
  assert.deepEqual(requests.map((request) => [request.init.method, request.init.body]), [['DELETE', '{"a":1}'], ['DELETE', '{"a":1}']])
  assert.deepEqual(refused, [], 'Confirmed in place, so the owner is not told')
})

test('cancelling the password confirmation sends nothing more and says nothing changed', async () => {
  const { transport, requests } = fixture(() => Response.json({ code: 'fresh_authentication_required' }, { status: 403 }))
  transport.setReauthenticator(async () => false)
  transport.bind(alice)
  await assert.rejects(send(transport, '/api/https', { method: 'DELETE' }), (error) => error instanceof ReauthenticationCancelledError
    && error.message === 'Cancelled. Nothing was changed.')
  assert.equal(requests.length, 1)
})

test('a second stale-password refusal is not confirmed again, and a body that cannot be resent is never retried', async () => {
  const twice = fixture(() => Response.json({ code: 'fresh_authentication_required' }, { status: 403 }))
  let asked = 0
  twice.transport.setReauthenticator(async () => { asked++; return true })
  twice.transport.bind(alice)
  assert.equal((await send(twice.transport, '/api/x', { method: 'POST' })).status, 403)
  assert.equal(asked, 1)
  assert.equal(twice.requests.length, 2)
  assert.deepEqual(twice.refused, [{ refusal: 'fresh_authentication_required', context: alice.sessionContext }])

  const stream = fixture(() => Response.json({ code: 'fresh_authentication_required' }, { status: 403 }))
  stream.transport.setReauthenticator(async () => { throw new Error('must not be asked') })
  stream.transport.bind(alice)
  const body = new ReadableStream({ start(controller) { controller.close() } })
  assert.equal((await send(stream.transport, '/api/x', { method: 'POST', body, duplex: 'half' } as RequestInit)).status, 403)
  assert.equal(stream.requests.length, 1)
  assert.deepEqual(stream.refused, [{ refusal: 'fresh_authentication_required', context: alice.sessionContext }])
})

test('a timeout bounds each exchange, not the password confirmation between them', async (context) => {
  context.mock.timers.enable({ apis: ['setTimeout'] })
  const replies = [Response.json({ code: 'fresh_authentication_required' }, { status: 403 }), Response.json({ ok: true })]
  const { transport, requests } = fixture(() => replies.shift()!)
  let confirm: (confirmed: boolean) => void = () => undefined
  const asked: (AbortSignal | null)[] = []
  transport.setReauthenticator((signal) => { asked.push(signal); return new Promise((resolve) => { confirm = resolve }) })
  transport.bind(alice)
  const caller = new AbortController()
  const sent = send(transport, '/api/provider-plugins/codex/authentication/login', { method: 'POST', signal: caller.signal, timeoutMilliseconds: 60_000 })
  while (asked.length === 0) await new Promise((resolve) => setImmediate(resolve))
  assert.equal(asked[0], caller.signal, 'the waiter watches the caller\'s own signal')
  context.mock.timers.tick(120_000) // The person types for two minutes.
  assert.equal(requests[0]!.init.signal!.aborted, false)
  confirm(true)
  assert.equal((await sent).status, 200)
  assert.equal(requests.length, 2)
  assert.equal(requests[1]!.init.signal!.aborted, false, 'the replay has its own full timeout')
  assert.equal('timeoutMilliseconds' in requests[1]!.init, false, 'fetch never sees the option')
})

test('an exchange that outlasts its timeout fails as a timeout, distinct from the caller cancelling', async (context) => {
  context.mock.timers.enable({ apis: ['setTimeout'] })
  const transport = new SessionTransport(() => ((_path: RequestInfo | URL, init: RequestInit = {}) => new Promise<Response>((_resolve, reject) => {
    init.signal!.addEventListener('abort', () => reject(new DOMException('Aborted', 'AbortError')), { once: true })
  })) as typeof fetch)
  transport.bind(alice)
  const timed = send(transport, '/api/x', { method: 'POST', timeoutMilliseconds: 60_000 })
  await new Promise((resolve) => setImmediate(resolve))
  context.mock.timers.tick(60_000)
  await assert.rejects(timed, RequestTimeoutError)
  const caller = new AbortController()
  const cancelled = send(transport, '/api/x', { method: 'POST', signal: caller.signal, timeoutMilliseconds: 60_000 })
  await new Promise((resolve) => setImmediate(resolve))
  caller.abort()
  await assert.rejects(cancelled, (error) => error instanceof DOMException && error.name === 'AbortError')
})
