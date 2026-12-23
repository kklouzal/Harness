import assert from 'node:assert/strict'
import test from 'node:test'
import { isConversationState } from './appState.ts'
import { isTaskLedger, taskLedgerContinuationText, taskLedgerHighlights, taskLedgerPartLabel, taskLedgerPartStates, taskLedgerProgress,
  type TaskLedger, type TaskLedgerPart } from './taskLedger.ts'

const part = (id: string, extra: Partial<TaskLedgerPart> = {}): TaskLedgerPart =>
  ({ id, title: `Part ${id}`, doneWhen: null, after: [], note: null, state: 'ready', agents: [], ...extra })
const ledger = (extra: Partial<TaskLedger> = {}): TaskLedger => ({
  revision: 4, goal: 'Move the importer to streams; done when its tests pass.', updatedAt: '2026-12-01T09:00:00.1234567Z',
  continuations: 0, maximumContinuations: 3,
  parts: [part('parser', { state: 'done', doneWhen: 'Its tests pass', agents: ['scout1', 'code-writer2'] }), part('writer', { after: ['parser'] })], ...extra })

test('the task ledger field is null or a whole ledger', () => {
  assert.equal(isTaskLedger(null), true)
  assert.equal(isTaskLedger(ledger()), true)
  assert.equal(isTaskLedger(ledger({ parts: [] })), true)
  assert.equal(isTaskLedger(ledger({ goal: 'x'.repeat(600), continuations: 30, maximumContinuations: 0,
    parts: Array.from({ length: 40 }, (_, index) => part(`p${index}`, { title: 't'.repeat(100), doneWhen: 'd'.repeat(200), note: 'n'.repeat(200) })) })), true)
  for (const state of taskLedgerPartStates) assert.equal(isTaskLedger(ledger({ parts: [part('a', { state })] })), true, state)
})

test('a malformed task ledger is refused', () => {
  const bad: unknown[] = [undefined, [], 'ledger', {},
    ...[{ revision: 0 }, { revision: 1.5 }, { goal: '' }, { goal: ' ' }, { goal: 'x'.repeat(601) }, { updatedAt: 'today' }, { updatedAt: 1 },
      { continuations: -1 }, { continuations: '1' }, { maximumContinuations: 21 }, { maximumContinuations: null }, { parts: null },
      { parts: Array.from({ length: 41 }, (_, index) => part(`p${index}`)) }, { parts: [part('a'), part('a')] }].map((change) => ({ ...ledger(), ...change })),
    ...[{ id: 'Parser' }, { id: '-a' }, { id: 'a'.repeat(25) }, { title: '' }, { title: 't'.repeat(101) }, { doneWhen: undefined }, { doneWhen: '' },
      { doneWhen: 'd'.repeat(201) }, { note: 7 }, { note: 'n'.repeat(201) }, { after: 'b' }, { after: ['a'] }, { after: ['missing'] }, { after: ['b', 'b'] },
      { state: 'open' }, { state: null }, { agents: null }, { agents: ['Not a handle'] }, { agents: ['scout1', 'scout1'] }]
      .map((change) => ({ ...ledger(), parts: [{ ...part('a'), ...change }, part('b')] }))]
  for (const value of bad) assert.equal(isTaskLedger(value), false, JSON.stringify(value)?.slice(0, 200))
})

test('a conversation snapshot needs a valid task ledger field', () => {
  const snapshot = { conversationId: 'c', agentId: 'a', messages: [], reasoningMessages: [], runs: [], toolExecutions: [], execJobs: [],
    interactiveSessions: [], compactions: [] }
  assert.equal(isConversationState({ ...snapshot, taskLedger: null }, 'c'), true)
  assert.equal(isConversationState({ ...snapshot, taskLedger: ledger() }, 'c'), true)
  assert.equal(isConversationState(snapshot, 'c'), false)
  assert.equal(isConversationState({ ...snapshot, taskLedger: ledger({ revision: 0 }) }, 'c'), false)
})

test('the closed line counts what is done of the wanted parts, then what matters most urgent first', () => {
  const parts = [part('a', { state: 'done' }), part('b', { state: 'dropped' }), part('c'), part('d'), part('e', { state: 'ended' }),
    part('f', { state: 'unmerged' }), part('g', { state: 'working' }), part('h', { state: 'blocked' }), part('i', { state: 'waiting', after: ['c'] })]
  assert.equal(taskLedgerProgress(parts), '1 of 8 done')
  assert.deepEqual(taskLedgerHighlights(parts).map((item) => item.text), ['1 needs you', '1 working', '1 not merged', '1 to check', '2 ready'])
  assert.deepEqual(taskLedgerHighlights([part('a', { state: 'blocked' }), part('b', { state: 'blocked' })]), [{ state: 'blocked', text: '2 need you' }])
  assert.deepEqual(taskLedgerHighlights([part('a', { state: 'done' })]), [])
  assert.equal(taskLedgerProgress([part('b', { state: 'dropped' })]), 'no parts left')
})

test('a waiting part names the unfinished parts it waits for by their place', () => {
  const parts = [part('a'), part('b', { state: 'done' }), part('c', { state: 'dropped' }), part('d', { state: 'working' }), part('e', { state: 'blocked' })]
  const label = (...after: string[]) => taskLedgerPartLabel(part('z', { state: 'waiting', after }), parts)
  assert.equal(label('a'), 'Waiting for part 1')
  assert.equal(label('d', 'b', 'a'), 'Waiting for parts 1 and 4')
  assert.equal(label('a', 'c', 'd', 'e'), 'Waiting for parts 1, 4 and 5')
  assert.equal(label('b'), 'Waiting')
  assert.deepEqual(taskLedgerPartStates.filter((state) => state !== 'waiting').map((state) => taskLedgerPartLabel(part('z', { state }), parts)),
    ['Done', 'Dropped', 'Needs you', 'Working', 'Not merged', 'Needs checking', 'Ready'])
})

test('the follow-ups in a row are said with their limit, and that they end at it', () => {
  const text = (continuations: number, maximumContinuations: number) => taskLedgerContinuationText({ continuations, maximumContinuations })
  assert.equal(text(0, 3), null)
  assert.equal(text(1, 3), 'Harness sent the agent back to work once, of at most 3 times in a row.')
  assert.equal(text(2, 3), 'Harness sent the agent back to work 2 times in a row, of at most 3.')
  assert.equal(text(3, 3), 'Harness sent the agent back to work 3 times in a row, of at most 3. It will not do so again until a part is finished or you write.')
  assert.equal(text(1, 1), 'Harness sent the agent back to work once, of at most 1. It will not do so again until a part is finished or you write.')
  // A limit lowered since, or set to never: then no part and no message brings it back.
  assert.equal(text(4, 2), 'Harness sent the agent back to work 4 times in a row. It will not do so again until a part is finished or you write.')
  assert.equal(text(2, 0), 'Harness sent the agent back to work 2 times in a row.')
})
