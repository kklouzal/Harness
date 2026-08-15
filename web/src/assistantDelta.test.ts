import assert from 'node:assert/strict'
import test from 'node:test'
import { applyAssistantDelta, type AssistantDelta } from './assistantDelta.ts'

const event = (sequence: number, text: string | null, reset = false, complete = false): AssistantDelta => ({
  conversationId: 'conversation',
  runId: 'run',
  sequence,
  text,
  reset,
  complete,
})

test('a mid-run reset suppresses later suffixes', () => {
  let partial = applyAssistantDelta(null, event(7, null, true), true)
  assert.deepEqual(partial, { runId: 'run', sequence: 7, content: '', suppressed: true })
  const suppressed = partial
  partial = applyAssistantDelta(partial, event(8, 'misleading suffix'))
  assert.strictEqual(partial, suppressed)
  assert.deepEqual(partial, { runId: 'run', sequence: 7, content: '', suppressed: true })
})

test('a sequence-zero reset permits complete ordered accumulation', () => {
  let partial = applyAssistantDelta(null, event(0, null, true), true)
  partial = applyAssistantDelta(partial, event(1, 'complete '))
  partial = applyAssistantDelta(partial, event(2, 'response'))
  assert.deepEqual(partial, {
    runId: 'run', sequence: 2, content: 'complete response', suppressed: false,
  })
})

test('a sequence gap discards the partial and suppresses later suffixes', () => {
  let partial = applyAssistantDelta(
    { runId: 'run', sequence: 0, content: '', suppressed: false },
    event(1, 'start'),
  )
  partial = applyAssistantDelta(partial, event(3, 'gap'))
  assert.deepEqual(partial, { runId: 'run', sequence: 3, content: '', suppressed: true })
  const suppressed = partial
  partial = applyAssistantDelta(partial, event(4, 'suffix'))
  assert.strictEqual(partial, suppressed)
  assert.deepEqual(partial, { runId: 'run', sequence: 3, content: '', suppressed: true })
})

test('a delta without a fresh sequence-zero reset cannot start a partial', () => {
  let partial = applyAssistantDelta(null, event(1, 'suffix'))
  assert.deepEqual(partial, { runId: 'run', sequence: 1, content: '', suppressed: true })
  const suppressed = partial
  partial = applyAssistantDelta(partial, event(2, 'more suffix'))
  assert.strictEqual(partial, suppressed)
  assert.deepEqual(partial, { runId: 'run', sequence: 1, content: '', suppressed: true })
})
