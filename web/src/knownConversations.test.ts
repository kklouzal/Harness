import assert from 'node:assert/strict'
import test from 'node:test'
import type { Message, Run } from './appTypes.ts'
import { HISTORY_WINDOW_ITEMS } from './conversationPaths.ts'
import { createKnownConversations, KNOWN_CONVERSATIONS, type HeldHistory } from './knownConversations.ts'

/** `runs` runs of `perRun` messages each. */
function rows(runs: number, perRun = 1): HeldHistory {
  const run = Array.from({ length: runs }, (_, index) => ({ id: `r${index}`, status: 'succeeded',
    createdAt: new Date(Date.UTC(2026, 0, 1, 0, index)).toISOString() }) as Run)
  return { runs: run, reasoningMessages: [], toolExecutions: [], messages: run.flatMap((row) => Array.from({ length: perRun }, (_, sequence) =>
    ({ id: `${row.id}-${sequence}`, runId: row.id, runSequence: sequence, role: sequence === 0 ? 'user' : 'assistant', createdAt: row.createdAt }) as Message)) }
}

test('a conversation left is there again with what its page held, until it is forgotten', () => {
  const known = createKnownConversations<{ goal: string }>()
  assert.equal(known.find('a'), null)
  const held = rows(2)
  known.keep('a', held, null, { goal: 'one' })
  assert.deepEqual(known.find('a'), { ...held, floor: null, goal: 'one' })
  known.keep('a', rows(3), null, { goal: 'two' })
  assert.equal(known.find('a')!.goal, 'two')
  known.forget(['a', 'b'])
  assert.equal(known.find('a'), null)
})

test('only the conversations left last are kept', () => {
  const known = createKnownConversations<object>()
  for (let index = 0; index < KNOWN_CONVERSATIONS; index += 1) known.keep(`c${index}`, rows(1), null, {})
  known.keep('c0', rows(1), null, {})
  known.keep('another', rows(1), null, {})
  assert.equal(known.find('c1'), null)
  assert.ok(known.find('c0'))
  assert.ok(known.find('another'))
})

test('of a long conversation only its newest window is kept, and its floor says so', () => {
  const known = createKnownConversations<object>()
  known.keep('long', rows(60, 10), null, {})
  const kept = known.find('long')!
  assert.equal(kept.messages.length, HISTORY_WINDOW_ITEMS)
  assert.equal(kept.runs.length, 20)
  assert.equal(kept.floor?.runId, 'r40')
  assert.equal(kept.messages[0]!.runId, 'r40')
})
