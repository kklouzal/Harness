import assert from 'node:assert/strict'
import test from 'node:test'
import { AMBIGUOUS_DISPATCH_ERROR, createQueueItemId, decodeComposerSession, encodeComposerSession } from './composerSession.ts'

test('queue item IDs prefer randomUUID when available', () => {
  assert.equal(createQueueItemId({ crypto: { randomUUID: () => 'preferred-id' } }), 'preferred-id')
})

test('queue item IDs remain nonblank and distinct without randomUUID', () => {
  const dependencies = { crypto: null, now: () => 123, random: () => 0.5 }
  const first = createQueueItemId(dependencies)
  const second = createQueueItemId(dependencies)
  assert.ok(first.length > 0)
  assert.ok(second.length > 0)
  assert.notEqual(first, second)
})

const state = {
  drafts: { c1: 'draft' },
  queues: { c1: [
    { id: 'one', content: 'first', phase: 'pending' as const },
    { id: 'two', content: 'second', phase: 'waiting-for-terminal' as const, retryAfterRunId: 'run-1' },
    { id: 'three', content: 'third', phase: 'failed' as const, error: 'failed before reload' },
  ] },
}

test('composer session round-trips drafts, FIFO identity, phases, and retry target', () => {
  assert.deepEqual(decodeComposerSession(encodeComposerSession(state)), state)
})

test('corrupt and unsupported records fail closed', () => {
  assert.deepEqual(decodeComposerSession('{'), { drafts: {}, queues: {} })
  assert.deepEqual(decodeComposerSession('{"version":2,"drafts":{"c":"lost"}}'), { drafts: {}, queues: {} })
})

test('invalid entries and phases are ignored without discarding valid siblings', () => {
  const oversized = 'x'.repeat(20_001)
  const decoded = decodeComposerSession(JSON.stringify({ version: 1,
    drafts: { ok: 'draft', tooLong: oversized, wrong: 7 },
    queues: { ok: [
      { id: 'bad-phase', content: 'x', phase: 'unknown' },
      { id: 'blank', content: '  ', phase: 'pending' },
      { id: 'long', content: oversized, phase: 'pending' },
      { id: 'valid', content: 'keep', phase: 'pending' },
    ] },
  }))
  assert.deepEqual(decoded, { drafts: { ok: 'draft' }, queues: { ok: [{ id: 'valid', content: 'keep', phase: 'pending' }] } })
})

test('ambiguous dispatching head becomes explicit failure and preserves FIFO', () => {
  const decoded = decodeComposerSession(JSON.stringify({ version: 1, drafts: {}, queues: { c1: [
    { id: 'stable-one', content: 'possibly sent', phase: 'dispatching' },
    { id: 'stable-two', content: 'next', phase: 'pending' },
  ] } }))
  assert.deepEqual(decoded.queues.c1.map(({ id, content, phase }) => ({ id, content, phase })), [
    { id: 'stable-one', content: 'possibly sent', phase: 'failed' },
    { id: 'stable-two', content: 'next', phase: 'pending' },
  ])
  assert.equal(decoded.queues.c1[0].error, AMBIGUOUS_DISPATCH_ERROR)
})
