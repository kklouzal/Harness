import assert from 'node:assert/strict'
import test from 'node:test'
import {
  interactiveTerminalEventIsComplete,
  interactiveTerminalEventsPath,
  isInteractiveTerminalEvent,
  maxInteractiveTerminalOutputBytes,
} from './interactiveTerminal.ts'

const event = (overrides: Record<string, unknown> = {}) => ({
  sessionId: 'session-a',
  status: 'running',
  exitCode: null,
  output: 'prompt> ',
  startOffset: 0,
  nextOffset: 8,
  outputBytes: 8,
  hasMore: false,
  rows: 24,
  columns: 80,
  startedAt: '2026-08-29T12:00:00Z',
  completedAt: null,
  error: null,
  ...overrides,
})

test('terminal event validation enforces session, cursor, bounds, and lifecycle', () => {
  assert.equal(isInteractiveTerminalEvent(event(), 'session-a', 0), true)
  assert.equal(isInteractiveTerminalEvent(event({ sessionId: 'session-b' }), 'session-a', 0), false)
  assert.equal(isInteractiveTerminalEvent(event({ startOffset: 1 }), 'session-a', 0), false)
  assert.equal(isInteractiveTerminalEvent(event({ nextOffset: 9 }), 'session-a', 0), false)
  assert.equal(isInteractiveTerminalEvent(event({ output: '' }), 'session-a', 0), false)
  assert.equal(isInteractiveTerminalEvent(event({ hasMore: true }), 'session-a', 0), false)
  assert.equal(isInteractiveTerminalEvent(event({ outputBytes: maxInteractiveTerminalOutputBytes + 1 }), 'session-a', 0), false)
  assert.equal(isInteractiveTerminalEvent(event({ status: 'unknown' }), 'session-a', 0), false)
  assert.equal(isInteractiveTerminalEvent(event({ status: 'succeeded' }), 'session-a', 0), true)
  assert.equal(isInteractiveTerminalEvent(event({
    status: 'running',
    completedAt: '2026-08-29T12:00:01Z',
  }), 'session-a', 0), false)
  assert.equal(isInteractiveTerminalEvent(event({
    status: 'succeeded',
    exitCode: 0,
    completedAt: '2026-08-29T12:00:01Z',
  }), 'session-a', 0), true)
})

test('a windowed terminal frame may skip dropped output and exceed the bounded stream size', () => {
  const skipped = event({ startOffset: 2_000_000, nextOffset: 2_000_008, outputBytes: 2_000_008 })
  assert.equal(isInteractiveTerminalEvent(skipped, 'session-a', 1_500_000, true), true)
  assert.equal(isInteractiveTerminalEvent(skipped, 'session-a', 1_500_000), false, 'bounded sessions never skip')
  assert.equal(isInteractiveTerminalEvent(event({ outputBytes: maxInteractiveTerminalOutputBytes + 1, nextOffset: 8, hasMore: true }),
    'session-a', 0, true), true)
  assert.equal(isInteractiveTerminalEvent(event({ startOffset: 4, nextOffset: 12, outputBytes: 12 }), 'session-a', 8, true), false,
    'a frame never starts before the cursor')
  assert.equal(isInteractiveTerminalEvent(event({ outputBytes: Number.MAX_SAFE_INTEGER + 2 }), 'session-a', 0, true), false)
})

test('terminal completion waits until all retained output has been delivered', () => {
  const terminal = event({
    status: 'succeeded',
    exitCode: 0,
    completedAt: '2026-08-29T12:00:01Z',
  })
  assert.equal(interactiveTerminalEventIsComplete(terminal), true)
  assert.equal(interactiveTerminalEventIsComplete({
    ...terminal,
    nextOffset: 8,
    outputBytes: 16,
    hasMore: true,
  }), false)
})

test('terminal SSE path is scoped and reconnects from the current output cursor', () => {
  assert.equal(
    interactiveTerminalEventsPath('conversation/a', 'run b', 'session-c', 42),
    '/api/conversations/conversation%2Fa/runs/run%20b/interactive-sessions/session-c/events?offset=42',
  )
})
