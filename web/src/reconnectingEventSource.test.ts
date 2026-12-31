import assert from 'node:assert/strict'
import test from 'node:test'
import {
  DEFAULT_RECONNECT_BACKOFF,
  openReconnectingEventSource,
  reconnectDelay,
  type EventSourceConnection,
} from './reconnectingEventSource.ts'

class FakeEventSource implements EventSourceConnection {
  closed = false
  configured = false
  onerror: ((event: Event) => void) | null = null
  onopen: ((event: Event) => void) | null = null

  addEventListener(): void {}
  close(): void { this.closed = true }
}

const nextTimer = () => new Promise((resolve) => setTimeout(resolve, 5))

test('recreates a fatally closed event source without duplicating retries', async () => {
  const connections: FakeEventSource[] = []
  let opens = 0
  let disconnects = 0
  const stop = openReconnectingEventSource(
    () => {
      const connection = new FakeEventSource()
      connections.push(connection)
      return connection
    },
    (connection) => { (connection as FakeEventSource).configured = true },
    () => { opens += 1 },
    () => { disconnects += 1 },
    { initialMilliseconds: 0, maximumMilliseconds: 0, random: () => 0 },
  )

  assert.equal(connections.length, 1)
  assert.equal(connections[0]!.configured, true)
  connections[0]!.onerror?.(new Event('error'))
  connections[0]!.onerror?.(new Event('error'))
  assert.equal(connections[0]!.closed, true)
  assert.equal(disconnects, 1)

  await nextTimer()
  assert.equal(connections.length, 2)
  connections[1]!.onopen?.(new Event('open'))
  assert.equal(opens, 1)

  stop()
  assert.equal(connections[1]!.closed, true)
  connections[1]!.onerror?.(new Event('error'))
  await nextTimer()
  assert.equal(connections.length, 2)
})

test('stopping during backoff prevents a replacement connection', async () => {
  const connections: FakeEventSource[] = []
  const stop = openReconnectingEventSource(
    () => {
      const connection = new FakeEventSource()
      connections.push(connection)
      return connection
    },
    () => {},
    () => {},
    () => {},
    { initialMilliseconds: 0, maximumMilliseconds: 0, random: () => 0 },
  )

  connections[0]!.onerror?.(new Event('error'))
  stop()
  await nextTimer()
  assert.equal(connections.length, 1)
})

test('reconnect delays double from 1 s to a 30 s cap with full jitter', () => {
  const at = (random: number) => ({ ...DEFAULT_RECONNECT_BACKOFF, random: () => random })
  assert.deepEqual([1, 2, 3, 4, 5, 6, 7, 12].map(failures => reconnectDelay(failures, at(0.999999))),
    [999, 1_999, 3_999, 7_999, 15_999, 29_999, 29_999, 29_999])
  assert.deepEqual([1, 6, 40].map(failures => reconnectDelay(failures, at(0))), [0, 0, 0])
  assert.equal(reconnectDelay(3, at(0.5)), 2_000)
})

test('consecutive failures back off, a successful open resets, and stop cancels the pending reconnect', (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const connections: FakeEventSource[] = []
  let opens = 0
  const stop = openReconnectingEventSource(
    () => { const connection = new FakeEventSource(); connections.push(connection); return connection },
    () => {},
    () => { opens += 1 },
    () => {},
    { ...DEFAULT_RECONNECT_BACKOFF, random: () => 0.5 },
  )
  const failAndWait = (expected: number) => {
    const before = connections.length
    connections.at(-1)!.onerror?.(new Event('error'))
    t.mock.timers.tick(expected - 1)
    assert.equal(connections.length, before, `no reconnect before ${expected} ms`)
    t.mock.timers.tick(1)
    assert.equal(connections.length, before + 1, `reconnected after ${expected} ms`)
  }
  for (const delay of [500, 1_000, 2_000, 4_000, 8_000, 15_000, 15_000]) failAndWait(delay)
  connections.at(-1)!.onopen?.(new Event('open'))
  assert.equal(opens, 1)
  failAndWait(500)

  connections.at(-1)!.onerror?.(new Event('error'))
  const count = connections.length
  stop()
  t.mock.timers.tick(60_000)
  assert.equal(connections.length, count)
})

test('a returning page retries at once, and only while a retry waits', (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const connections: FakeEventSource[] = []
  let returned = () => {}
  let listening = false
  const stop = openReconnectingEventSource(
    () => { const connection = new FakeEventSource(); connections.push(connection); return connection },
    () => {}, () => {}, () => {}, { ...DEFAULT_RECONNECT_BACKOFF, random: () => 0.5 },
    (listener) => { returned = listener; listening = true; return () => { listening = false } },
  )
  returned()
  assert.equal(connections.length, 1, 'a connection that is open stays')
  for (let failure = 0; failure < 5; failure += 1) connections.at(-1)!.onerror?.(new Event('error')), t.mock.timers.tick(30_000)
  assert.equal(connections.length, 6)
  connections.at(-1)!.onerror?.(new Event('error'))
  returned()
  returned()
  assert.equal(connections.length, 7)
  t.mock.timers.tick(60_000)
  assert.equal(connections.length, 7, 'the replaced retry does not run as well')
  stop()
  assert.equal(listening, false)
})

test('a stale connection\'s late open does not reset the backoff', (t) => {
  t.mock.timers.enable({ apis: ['setTimeout'] })
  const connections: FakeEventSource[] = []
  const stop = openReconnectingEventSource(
    () => { const connection = new FakeEventSource(); connections.push(connection); return connection },
    () => {}, () => {}, () => {},
    { ...DEFAULT_RECONNECT_BACKOFF, random: () => 0.5 },
  )
  connections[0]!.onerror?.(new Event('error'))
  t.mock.timers.tick(500)
  connections[1]!.onerror?.(new Event('error'))
  connections[0]!.onopen?.(new Event('open'))
  t.mock.timers.tick(999)
  assert.equal(connections.length, 2, 'the second retry still waits 1 s')
  t.mock.timers.tick(1)
  assert.equal(connections.length, 3)
  stop()
})
