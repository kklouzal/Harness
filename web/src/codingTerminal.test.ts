import assert from 'node:assert/strict'
import test from 'node:test'
import { MAX_TERMINAL_INPUT_BYTES } from './codingApi.ts'
import {
  MAX_TERMINAL_PENDING_BYTES, TERMINAL_FOCUS_ESCAPE_MILLISECONDS, TerminalInputQueue, terminalBinaryBytes, terminalStatusText,
  TERMINAL_GONE_AFTER_REFUSALS, terminalStreamGone, terminalTabLeavesFocus, terminalTextBytes,
} from './codingTerminal.ts'

test('queued input leaves in typing order, in batches no larger than one request', () => {
  const queue = new TerminalInputQueue()
  assert.equal(queue.take(), null)
  assert.equal(queue.push(terminalTextBytes('ls')), true)
  assert.equal(queue.push(terminalTextBytes(' -la\r')), true)
  assert.deepEqual(new TextDecoder().decode(queue.take()!), 'ls -la\r')
  assert.equal(queue.take(), null)

  const paste = new Uint8Array(MAX_TERMINAL_INPUT_BYTES * 2 + 5).map((_, index) => index % 251)
  assert.equal(queue.push(paste), true)
  const batches = [queue.take()!, queue.take()!, queue.take()!]
  assert.deepEqual(batches.map(batch => batch.length), [MAX_TERMINAL_INPUT_BYTES, MAX_TERMINAL_INPUT_BYTES, 5])
  assert.deepEqual(Uint8Array.from(batches.flatMap(batch => [...batch])), paste)
  assert.equal(queue.pendingBytes, 0)
})

test('a paste past the backlog bound is refused whole and nothing is truncated', () => {
  const queue = new TerminalInputQueue()
  assert.equal(queue.push(new Uint8Array(MAX_TERMINAL_PENDING_BYTES - 1)), true)
  assert.equal(queue.push(new Uint8Array(2)), false)
  assert.equal(queue.pendingBytes, MAX_TERMINAL_PENDING_BYTES - 1)
  assert.equal(queue.push(new Uint8Array(1)), true)
  queue.clear()
  assert.equal(queue.pendingBytes, 0)
  assert.equal(queue.push(new Uint8Array(MAX_TERMINAL_PENDING_BYTES + 1)), false)
})

test('typed text is UTF-8 and binary reports keep one byte per character', () => {
  assert.deepEqual([...terminalTextBytes('é€\x03')], [0xc3, 0xa9, 0xe2, 0x82, 0xac, 0x03])
  assert.deepEqual([...terminalBinaryBytes('\x1b[M\xff')], [0x1b, 0x5b, 0x4d, 0xff])
})

test('Escape then Tab leaves the terminal only within the window', () => {
  assert.equal(terminalTabLeavesFocus(null, 1000), false)
  assert.equal(terminalTabLeavesFocus(1000, 1000 + TERMINAL_FOCUS_ESCAPE_MILLISECONDS), true)
  assert.equal(terminalTabLeavesFocus(1000, 1001 + TERMINAL_FOCUS_ESCAPE_MILLISECONDS), false)
  assert.equal(terminalTabLeavesFocus(1000, 999), false)
})

test('the status line says whether the worktree is writable and why a terminal ended', () => {
  assert.equal(terminalStatusText('live', false, null), 'Connected · worktree writable')
  assert.equal(terminalStatusText('live', true, null), 'Connected · read-only worktree (started in Plan mode)')
  assert.equal(terminalStatusText('ended', false, { status: 'failed', exitCode: 7 }), 'Shell exited with code 7')
  assert.equal(terminalStatusText('ended', false, { status: 'timed_out', exitCode: null }), 'Closed: terminals last at most one hour')
  assert.equal(terminalStatusText('ended', false, { status: 'terminated', exitCode: null }), 'Terminal closed')
  assert.equal(terminalStatusText('reconnecting', false, null), 'Reconnecting…')
})

test('a terminal is taken as gone at once on a lost cursor, and on "not found" only when it repeats', () => {
  assert.equal(terminalStreamGone(409, 1), true)
  assert.equal(terminalStreamGone(400, 1), true)
  // Right after a server restart the session may not be held again yet: a few refusals keep reconnecting.
  for (let refusals = 1; refusals < TERMINAL_GONE_AFTER_REFUSALS; refusals += 1) assert.equal(terminalStreamGone(404, refusals), false, String(refusals))
  assert.equal(terminalStreamGone(404, TERMINAL_GONE_AFTER_REFUSALS), true)
  assert.equal(terminalStreamGone(410, TERMINAL_GONE_AFTER_REFUSALS), true)
})
