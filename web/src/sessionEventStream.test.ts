import assert from 'node:assert/strict'
import test from 'node:test'
import { openReconnectingEventSource } from './reconnectingEventSource.ts'
import { createEventStreamParser, sessionEventSource, streamRefusal } from './sessionEventStream.ts'
import { SessionTransport } from './sessionTransport.ts'

const alice = { sessionContext: 'aaaaaaaa-0000-4000-8000-000000000001', userId: 'alice' }
const bob = { sessionContext: 'bbbbbbbb-0000-4000-8000-000000000002', userId: 'bob' }
const encoder = new TextEncoder()
const backoff = { initialMilliseconds: 1, maximumMilliseconds: 1, random: () => 0 }
const settle = () => new Promise((resolve) => setTimeout(resolve, 5))
const until = async (reached: () => boolean) => {
  for (let attempt = 0; attempt < 400 && !reached(); attempt += 1) await settle()
  assert.ok(reached(), 'The expected connection activity did not happen.')
}

test('the parser follows the event-stream rules across any chunking', () => {
  const stream = ': comment\nevent: first\ndata: one\ndata: two\n\ndata:no space\r\n\r\nevent: named\rdata: cr\r\rid: 7\ndata: last\n\nevent: dropped\n\ndata: unterminated'
  const expected = [
    { type: 'first', data: 'one\ntwo', lastEventId: '' },
    { type: 'message', data: 'no space', lastEventId: '' },
    { type: 'named', data: 'cr', lastEventId: '' },
    { type: 'message', data: 'last', lastEventId: '7' },
  ]
  for (const size of [1, 2, 3, 7, stream.length]) {
    const events: unknown[] = []
    const feed = createEventStreamParser((event) => events.push(event))
    for (let index = 0; index < stream.length; index += size) feed(stream.slice(index, index + size))
    assert.deepEqual(events, expected, `chunks of ${size}`)
  }
})

test('one oversized event ends the connection instead of growing without bound', () => {
  const feed = createEventStreamParser(() => assert.fail('nothing completes'), 16)
  assert.throws(() => feed(`data: ${'x'.repeat(32)}`), /exceeded/)
  const lines = createEventStreamParser(() => assert.fail('nothing completes'), 16)
  assert.throws(() => { for (let index = 0; index < 8; index += 1) lines('data: xxxx\n') }, /exceeded/)
  const pieces = createEventStreamParser(() => assert.fail('nothing completes'), 16)
  assert.throws(() => { for (const character of `data: ${'x'.repeat(32)}`) pieces(character) }, /exceeded/)
})

test('a line that arrives over many chunks is one line, whatever ends it', () => {
  const value = 'x'.repeat(5_000)
  for (const end of ['\n', '\r', '\r\n']) {
    const events: Array<{ data: string }> = []
    const feed = createEventStreamParser((event) => events.push(event))
    const stream = `event: snapshot${end}data: ${value}${end}${end}data: next${end}${end}`
    for (let index = 0; index < stream.length; index += 97) feed(stream.slice(index, index + 97))
    assert.deepEqual(events.map((event) => event.data), [value, 'next'], JSON.stringify(end))
  }
})

/** The window that onPageReturn listens to. */
function pageStandIn() {
  const listeners = new Map<() => void, string>()
  const target = {
    addEventListener: (type: string, listener: () => void) => { listeners.set(listener, type) },
    removeEventListener: (_type: string, listener: () => void) => { listeners.delete(listener) },
  }
  const document = { hidden: false, ...target }
  const fire = (type: string) => { for (const [listener, of] of [...listeners]) if (of === type) listener() }
  Object.assign(globalThis, { window: { ...target, document } })
  return {
    show: (hidden: boolean) => { document.hidden = hidden; fire('visibilitychange') },
    goOnline: () => fire('online'),
    listeners: () => listeners.size,
    remove: () => { delete (globalThis as { window?: unknown }).window },
  }
}

function stream() {
  let control!: ReadableStreamDefaultController<Uint8Array>
  const body = new ReadableStream<Uint8Array>({ start(controller) { control = controller } })
  return {
    response: new Response(body, { headers: { 'Content-Type': 'text/event-stream; charset=utf-8' } }),
    // As a browser's fetch does: aborting the request errors a body still being read.
    following(signal: AbortSignal) {
      signal.addEventListener('abort', () => control.error(new DOMException('Aborted', 'AbortError')), { once: true })
      return this.response
    },
    send: (text: string) => control.enqueue(encoder.encode(text)),
    end: () => control.close(),
  }
}

function fixture(replies: Array<(signal: AbortSignal) => Response>) {
  const requests: Array<{ path: string; context: string | null; accept: string | null; signal: AbortSignal }> = []
  const transport = new SessionTransport(() => (async (path: RequestInfo | URL, init: RequestInit = {}) => {
    const headers = new Headers(init.headers)
    requests.push({ path: String(path), context: headers.get('X-Harness-Session-Context'), accept: headers.get('Accept'), signal: init.signal! })
    const reply = replies.shift()
    if (!reply) throw new Error('No further connection is expected.')
    return reply(init.signal!)
  }) as typeof fetch)
  return { transport, requests }
}

test('a stream sends the session context, delivers named events, and reconnects after the connection ends', async () => {
  const first = stream(), second = stream()
  const { transport, requests } = fixture([() => first.response, () => second.response])
  transport.bind(alice)
  const events: string[] = []
  const lifecycle: string[] = []
  const stop = openReconnectingEventSource(
    sessionEventSource('/api/notifications/events/v2', transport),
    (connection) => connection.addEventListener('notification', (event) => events.push((event as MessageEvent).data)),
    () => lifecycle.push('open'),
    () => lifecycle.push('disconnect'),
    backoff,
  )
  await until(() => lifecycle.length === 1)
  assert.deepEqual(lifecycle, ['open'])
  assert.equal(requests[0]!.context, alice.sessionContext)
  assert.equal(requests[0]!.accept, 'text/event-stream')
  first.send('event: notification\ndata: {"id":1}\n\n')
  await until(() => events.length === 1)
  assert.deepEqual(events, ['{"id":1}'])
  first.end()
  await until(() => lifecycle.length === 3)
  assert.deepEqual(lifecycle, ['open', 'disconnect', 'open'])
  assert.equal(requests[1]!.context, alice.sessionContext)
  stop()
  assert.equal(requests[1]!.signal.aborted, true)
})

test('a connection that went silent without closing is replaced; a quiet one that still sends comments is kept', async () => {
  const silent = stream(), quiet = stream()
  const { transport, requests } = fixture([(signal) => silent.following(signal), (signal) => quiet.following(signal)])
  transport.bind(alice)
  const lifecycle: string[] = []
  const stop = openReconnectingEventSource(
    sessionEventSource('/api/notifications/events/v2', transport, { checkMilliseconds: 40, checks: 3, returnMilliseconds: 10 }),
    () => undefined, () => lifecycle.push('open'), () => { lifecycle.push('disconnect') }, backoff)
  await until(() => lifecycle.length === 3)
  assert.deepEqual(lifecycle, ['open', 'disconnect', 'open'])
  assert.equal(requests[0]!.signal.aborted, true)
  for (let beat = 0; beat < 20; beat += 1) {
    quiet.send(': heartbeat\n\n')
    await new Promise((resolve) => setTimeout(resolve, 15))
  }
  assert.deepEqual(lifecycle, ['open', 'disconnect', 'open'])
  stop()
})

test('on return of the page a connection without its next comment is replaced at once; one that still speaks is kept', async () => {
  const page = pageStandIn()
  const dead = stream(), alive = stream()
  const { transport, requests } = fixture([(signal) => dead.following(signal), (signal) => alive.following(signal)])
  transport.bind(alice)
  const lifecycle: string[] = []
  // Without the return, the silence would take 100 s to notice.
  const stop = openReconnectingEventSource(
    sessionEventSource('/api/notifications/events/v2', transport, { checkMilliseconds: 50, checks: 2_000, returnMilliseconds: 30 }),
    () => undefined, () => lifecycle.push('open'), () => { lifecycle.push('disconnect') }, backoff)
  try {
    await until(() => lifecycle.length === 1)
    page.show(true)
    await new Promise((resolve) => setTimeout(resolve, 120))
    assert.deepEqual(lifecycle, ['open'], 'a hidden page asks nothing')
    page.show(false)
    await until(() => lifecycle.length === 3)
    assert.equal(requests[0]!.signal.aborted, true)
    page.goOnline()
    alive.send(': heartbeat\n\n')
    await new Promise((resolve) => setTimeout(resolve, 120))
    assert.deepEqual(lifecycle, ['open', 'disconnect', 'open'])
  } finally {
    stop()
    page.remove()
  }
  assert.equal(page.listeners(), 0)
})

test('an old stream never reconnects under whoever is signed in now', async () => {
  const first = stream()
  const { transport, requests } = fixture([() => first.response])
  transport.bind(alice)
  const lifecycle: string[] = []
  // The owner's stop never runs here: only the pinned session keeps this from rebinding.
  openReconnectingEventSource(sessionEventSource('/api/notifications/events/v2', transport),
    () => undefined, () => lifecycle.push('open'), () => lifecycle.push('disconnect'), backoff)
  await until(() => lifecycle.length === 1)
  transport.bind(bob)
  first.end()
  await settle()
  assert.equal(requests.length, 1, 'No request under Bob')
  assert.equal(requests[0]!.context, alice.sessionContext)
})

test('a refused or wrong response is a failure for the owner, not an open stream', async () => {
  const good = stream()
  const { transport } = fixture([
    () => Response.json({ error: 'Not found' }, { status: 404 }),
    () => new Response('<html>', { headers: { 'Content-Type': 'text/html' } }),
    () => good.response,
  ])
  transport.bind(alice)
  const lifecycle: string[] = []
  const stop = openReconnectingEventSource(sessionEventSource('/api/conversations/1/events', transport),
    () => undefined, () => lifecycle.push('open'), () => lifecycle.push('disconnect'), backoff)
  await until(() => lifecycle.length === 3)
  assert.deepEqual(lifecycle, ['disconnect', 'disconnect', 'open'])
  stop()
})

test('a permanent refusal is told apart, and an owner that ends on it is never reconnected', async () => {
  let requests = 0
  const { transport } = fixture([
    () => { requests += 1; return new Response('<html>', { headers: { 'Content-Type': 'text/html' } }) },
    () => { requests += 1; return Response.json({ error: 'The terminal session was not found.' }, { status: 404 }) },
    () => { requests += 1; return stream().response },
  ])
  transport.bind(alice)
  const refusals: (number | null)[] = []
  // As a terminal view does: any other failure reconnects, a refusal for good ends the stream.
  openReconnectingEventSource(sessionEventSource('/api/conversations/1/terminals/2/events', transport), () => undefined, () => undefined,
    (event) => { refusals.push(streamRefusal(event)); return streamRefusal(event) === null ? undefined : false }, backoff)
  await until(() => refusals.length === 2)
  await new Promise((resolve) => setTimeout(resolve, 20))
  assert.deepEqual(refusals, [null, 404])
  assert.equal(requests, 2, 'the stream was requested again after the refusal')
})

test('a suspension closes the stream, and it reopens only after the session is confirmed', async () => {
  const first = stream(), second = stream()
  const { transport, requests } = fixture([(signal) => first.following(signal), () => second.response])
  transport.bind(alice)
  const lifecycle: string[] = []
  const stop = openReconnectingEventSource(sessionEventSource('/api/notifications/events/v2', transport),
    () => undefined, () => lifecycle.push('open'), () => lifecycle.push('disconnect'), backoff)
  await until(() => lifecycle.length === 1)
  transport.suspend()
  await settle()
  assert.equal(requests[0]!.signal.aborted, true)
  assert.equal(requests.length, 1, 'Nothing reconnects while suspended')
  transport.resume()
  await until(() => lifecycle.length === 3)
  assert.equal(requests.length, 2)
  assert.deepEqual(lifecycle, ['open', 'disconnect', 'open'])
  stop()
})

test('a path function is read at each connection, as a resuming terminal cursor needs', async () => {
  const first = stream(), second = stream()
  const { transport, requests } = fixture([() => first.response, () => second.response])
  transport.bind(alice)
  let cursor = 1
  const stop = openReconnectingEventSource(sessionEventSource(() => `/api/terminal/events?cursor=${cursor}`, transport),
    () => undefined, () => undefined, () => undefined, backoff)
  await until(() => requests.length === 1)
  await settle()
  cursor = 9
  first.end()
  await until(() => requests.length === 2)
  assert.deepEqual(requests.map((request) => request.path), ['/api/terminal/events?cursor=1', '/api/terminal/events?cursor=9'])
  stop()
})
