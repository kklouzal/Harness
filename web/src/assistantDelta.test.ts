import assert from 'node:assert/strict'
import test from 'node:test'
import {
  applyAssistantDelta,
  isAssistantDelta,
  reconcilePartialAssistant,
  visiblePartialText,
  retainPartialAssistantForRun,
  type AssistantDelta,
  type PartialAssistant,
} from './assistantDelta.ts'

const event = (sequence: number, text: string | null, reset = false, complete = false): AssistantDelta => ({
  conversationId: 'conversation',
  runId: 'run',
  sequence,
  text,
  reset,
  complete,
})

test('assistant delta validation rejects malformed and contradictory live events', () => {
  assert.equal(isAssistantDelta(event(0, null, true), 'conversation'), true)
  assert.equal(isAssistantDelta({ ...event(1, 'text'), reasoning: true }, 'conversation'), true)
  assert.equal(isAssistantDelta(null, 'conversation'), false)
  assert.equal(isAssistantDelta({ ...event(1, 'text'), runId: '' }, 'conversation'), false)
  assert.equal(isAssistantDelta({ ...event(1, 'text'), sequence: 1.5 }, 'conversation'), false)
  assert.equal(isAssistantDelta({ ...event(1, 'text'), complete: true }, 'conversation'), false)
  assert.equal(isAssistantDelta({ ...event(1, 'text'), reasoning: 'yes' }, 'conversation'), false)
})

test('a fast partial survives the later creation response for its run only', () => {
  const partial: PartialAssistant = {
    runId: 'run-new', sequence: 1, content: 'working', suppressed: false,
  }
  assert.strictEqual(retainPartialAssistantForRun(partial, 'run-new'), partial)
  assert.equal(retainPartialAssistantForRun(partial, 'run-other'), null)
  assert.equal(retainPartialAssistantForRun(null, 'run-new'), null)
})

test('a mid-run reset suppresses later suffixes', () => {
  let partial = applyAssistantDelta(null, event(7, null, true), true)
  assert.deepEqual(partial, { runId: 'run', sequence: 7, content: '', suppressed: true })
  const suppressed = partial
  partial = applyAssistantDelta(partial, event(8, 'misleading suffix'))
  assert.strictEqual(partial, suppressed)
  assert.deepEqual(partial, { runId: 'run', sequence: 7, content: '', suppressed: true })
})

test('authoritative reconnect snapshots restore both streams and append without duplication', () => {
  let assistant = applyAssistantDelta(null, event(2, 'first answer + second answer', true), true)
  assistant = applyAssistantDelta(assistant, event(3, ' + later answer'))
  assert.deepEqual(assistant, {
    runId: 'run', sequence: 3, content: 'first answer + second answer + later answer', suppressed: false,
  })

  const reasoningSnapshot = { ...event(2, 'first thought + second thought', true), reasoning: true }
  const reasoningSuffix = { ...event(3, ' + later thought'), reasoning: true }
  let reasoning = applyAssistantDelta(null, reasoningSnapshot, true)
  reasoning = applyAssistantDelta(reasoning, reasoningSuffix)
  assert.deepEqual(reasoning, {
    runId: 'run', sequence: 3, content: 'first thought + second thought + later thought', suppressed: false,
  })
})

test('a sequence-zero reset permits complete ordered accumulation', () => {
  let partial = applyAssistantDelta(null, event(0, null, true), true)
  partial = applyAssistantDelta(partial, event(1, 'complete '))
  partial = applyAssistantDelta(partial, event(2, 'response'))
  assert.deepEqual(partial, {
    runId: 'run', sequence: 2, content: 'complete response', suppressed: false,
  })
})

test('completion retains the final delta until durable state replaces it', () => {
  let partial = applyAssistantDelta(null, event(0, null, true), true)
  partial = applyAssistantDelta(partial, event(1, 'final response'))
  const streamed = partial

  partial = applyAssistantDelta(partial, event(2, null, true, true), true)
  assert.strictEqual(partial, streamed)
  assert.deepEqual(partial, {
    runId: 'run', sequence: 1, content: 'final response', suppressed: false,
  })

  // App's terminal conversation-state handler removes the partial in the same
  // React update that applies the durable messages.
  partial = null
  assert.strictEqual(partial, null)
})

test('a gapped completion suppresses an incomplete streamed response', () => {
  let partial = applyAssistantDelta(null, event(0, null, true), true)
  partial = applyAssistantDelta(partial, event(1, 'incomplete'))
  partial = applyAssistantDelta(partial, event(3, null, true, true), true)
  assert.deepEqual(partial, { runId: 'run', sequence: 3, content: '', suppressed: true })
})

test('completion cannot revive a suppressed or unrelated stream', () => {
  const suppressed = { runId: 'run', sequence: 7, content: '', suppressed: true }
  assert.strictEqual(applyAssistantDelta(suppressed, event(8, null, true, true), true), suppressed)
  assert.strictEqual(applyAssistantDelta(null, event(8, null, true, true), true), null)
  assert.strictEqual(applyAssistantDelta(
    { runId: 'other-run', sequence: 7, content: 'stale', suppressed: false },
    event(8, null, true, true),
    true,
  ), null)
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

const completedPartial: PartialAssistant = {
  runId: 'run', sequence: 2, content: 'complete response', suppressed: false,
}

test('a completed stream remains visible until its matching durable message arrives', () => {
  assert.strictEqual(reconcilePartialAssistant(completedPartial, [], [
    { id: 'run', status: 'succeeded' },
  ]), completedPartial)
  assert.strictEqual(reconcilePartialAssistant(completedPartial, [
    { role: 'assistant', runId: 'other-run' },
  ], [{ id: 'run', status: 'succeeded' }]), completedPartial)
})

test('the matching durable assistant atomically suppresses the streamed partial', () => {
  assert.strictEqual(reconcilePartialAssistant(completedPartial, [
    { role: 'assistant', runId: 'run' },
  ], [{ id: 'run', status: 'succeeded' }]), null)
})

test('a matching durable record from an earlier provider turn preserves fresh running assistant and reasoning partials', () => {
  const freshAssistant = { ...completedPartial, sequence: 1, content: 'fresh follow-up' }
  const freshReasoning = { ...completedPartial, sequence: 1, content: 'fresh thought' }
  const durableEarlierTurn = [{ role: 'assistant' as const, runId: 'run' }]

  for (const status of ['queued', 'running'] as const) {
    const run = [{ id: 'run', status }]
    assert.strictEqual(reconcilePartialAssistant(freshAssistant, durableEarlierTurn, run), freshAssistant)
    assert.strictEqual(reconcilePartialAssistant(freshReasoning, durableEarlierTurn, run), freshReasoning)
  }
})

test('a partial survives briefly absent run data even when an earlier turn is durable', () => {
  assert.strictEqual(reconcilePartialAssistant(completedPartial, [
    { role: 'assistant', runId: 'run' },
  ], []), completedPartial)
})

test('a matching failed or cancelled run clears assistant and reasoning partials', () => {
  const durableEarlierTurn = [{ role: 'assistant' as const, runId: 'run' }]
  for (const status of ['failed', 'cancelled'] as const) {
    assert.strictEqual(reconcilePartialAssistant(completedPartial, [], [
      { id: 'run', status },
    ]), null)
    assert.strictEqual(reconcilePartialAssistant(
      { ...completedPartial, content: 'ephemeral reasoning' },
      durableEarlierTurn,
      [{ id: 'run', status }],
    ), null)
  }
})

test('a failed run with durable assistant and reasoning records suppresses ephemeral output', () => {
  const failedRun = [{ id: 'run', status: 'failed' as const }]
  const durableAssistant = { role: 'assistant' as const, runId: 'run', content: 'saved answer' }
  const durableReasoning = { role: 'assistant' as const, runId: 'run', content: 'saved thought' }
  const ephemeralAssistant = { ...completedPartial, content: 'saved answer plus stale suffix' }
  const ephemeralReasoning = { ...completedPartial, content: 'saved thought plus stale suffix' }

  assert.strictEqual(reconcilePartialAssistant(ephemeralAssistant, [durableAssistant], failedRun), null)
  assert.strictEqual(reconcilePartialAssistant(ephemeralReasoning, [durableReasoning], failedRun), null)
  assert.deepEqual(
    [durableReasoning.content, durableAssistant.content],
    ['saved thought', 'saved answer'],
  )
})

test('an overflow completion reset carries the full snapshot and replaces the partial', () => {
  // AssistantDeltaBroadcaster sends a slow subscriber reset:true, complete:true, text:<snapshot>.
  const completion = { ...event(9, 'whole answer', true, true) }
  assert.equal(isAssistantDelta(completion, 'conversation'), true)
  const stale: PartialAssistant = { runId: 'run', sequence: 3, content: 'whole', suppressed: false }
  assert.deepEqual(applyAssistantDelta(stale, completion, true), {
    runId: 'run', sequence: 9, content: 'whole answer', suppressed: false,
  })
  assert.equal(isAssistantDelta({ ...event(9, null, false, true) }, 'conversation'), false)
})

test('the live tail shows only reconciled, unsuppressed, non-blank partial text', () => {
  const running = [{ id: 'run', status: 'running' as const }]
  assert.equal(visiblePartialText(completedPartial, [], running), 'complete response')
  assert.equal(visiblePartialText(null, [], running), null)
  assert.equal(visiblePartialText({ ...completedPartial, suppressed: true }, [], running), null)
  assert.equal(visiblePartialText({ ...completedPartial, content: ' \n' }, [], running), null)
  assert.equal(visiblePartialText(completedPartial, [{ role: 'assistant', runId: 'run' }], [{ id: 'run', status: 'succeeded' }]), null)
})
