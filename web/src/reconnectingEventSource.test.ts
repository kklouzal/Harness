import assert from 'node:assert/strict'
import test from 'node:test'
import {
  openReconnectingEventSource,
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
    0,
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
    0,
  )

  connections[0]!.onerror?.(new Event('error'))
  stop()
  await nextTimer()
  assert.equal(connections.length, 1)
})
