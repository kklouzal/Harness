import assert from 'node:assert/strict'
import test from 'node:test'
import { isConversationState } from './appState.ts'
import { isTaskLedger, taskLedgerLine, taskLedgerPartStates, taskLedgerProgress, type TaskLedger, type TaskLedgerPart } from './taskLedger.ts'
import { taskLedgerContinuationText, taskLedgerCorrectionText, taskLedgerPartLabel } from './taskLedgerText.ts'

const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`
const part = (id: string, extra: Partial<TaskLedgerPart> = {}): TaskLedgerPart =>
  ({ id, title: `Part ${id}`, doneWhen: null, after: [], note: null, state: 'ready', agents: [], messages: [], ...extra })
const ledger = (extra: Partial<TaskLedger> = {}): TaskLedger => ({
  revision: 4, kind: 'lead', earlier: 0, earlierDone: 0, goal: 'Move the importer to streams; done when its tests pass.', updatedAt: '2026-12-01T09:00:00.1234567Z',
  continuations: 0, maximumContinuations: 3,
  parts: [part('parser', { state: 'done', doneWhen: 'Its tests pass', agents: ['scout1', 'code-writer2'] }), part('writer', { after: ['parser'] })], ...extra })

test('the task ledger field is null or a whole ledger', () => {
  assert.equal(isTaskLedger(null), true)
  assert.equal(isTaskLedger(ledger()), true)
  assert.equal(isTaskLedger(ledger({ parts: [] })), true)
  // However much is open, the whole of it is shown.
  assert.equal(isTaskLedger(ledger({ kind: 'chat', goal: null, earlier: 12, earlierDone: 12, continuations: 30, maximumContinuations: 0,
    parts: Array.from({ length: 300 }, (_, index) => part(`p${index}`, { state: 'open', title: 't'.repeat(300), doneWhen: 'd'.repeat(300), note: 'n'.repeat(300),
      messages: Array.from({ length: 8 }, (_, message) => id(message)) })) })), true)
  for (const state of taskLedgerPartStates) assert.equal(isTaskLedger(ledger({ parts: [part('a', { state })] })), true, state)
})

test('a malformed task ledger is refused', () => {
  const bad: unknown[] = [undefined, [], 'ledger', {},
    ...[{ revision: 0 }, { revision: 1.5 }, { goal: '' }, { goal: ' ' }, { goal: undefined }, { kind: 'plan' }, { kind: undefined }, { earlier: -1 }, { earlier: null }, { earlierDone: undefined }, { earlierDone: 1 }, { updatedAt: 'today' }, { updatedAt: 1 },
      { continuations: -1 }, { continuations: '1' }, { maximumContinuations: 21 }, { maximumContinuations: null }, { parts: null },
      { parts: [part('a'), part('a')] }].map((change) => ({ ...ledger(), ...change })),
    ...[{ id: 'Parser' }, { id: '-a' }, { id: 'a'.repeat(25) }, { title: '' }, { title: 't'.repeat(301) }, { doneWhen: undefined }, { doneWhen: '' },
      { doneWhen: 'd'.repeat(301) }, { note: 7 }, { note: 'n'.repeat(301) }, { after: 'b' }, { after: ['a'] }, { after: ['missing'] }, { after: ['b', 'b'] },
      { state: 'later' }, { state: null }, { messages: undefined }, { messages: ['m31'] }, { messages: [id(1), id(1)] },
      { messages: Array.from({ length: 9 }, (_, message) => id(message)) }, { agents: null }, { agents: ['Not a handle'] }, { agents: ['scout1', 'scout1'] }]
      .map((change) => ({ ...ledger(), parts: [{ ...part('a'), ...change }, part('b')] }))]
  for (const value of bad) assert.equal(isTaskLedger(value), false, JSON.stringify(value)?.slice(0, 200))
})

test('a conversation snapshot has no ledger or a whole one, and the field of the release before is ignored', () => {
  const snapshot = { conversationId: 'c', agentId: 'a', messages: [], reasoningMessages: [], runs: [], toolExecutions: [], execJobs: [],
    interactiveSessions: [], compactions: [] }
  assert.equal(isConversationState(snapshot, 'c'), true)
  assert.equal(isConversationState({ ...snapshot, taskLedger: null, ledger: null }, 'c'), true)
  assert.equal(isConversationState({ ...snapshot, taskLedger: null, ledger: ledger() }, 'c'), true)
  assert.equal(isConversationState({ ...snapshot, taskLedger: null, ledger: ledger({ revision: 0 }) }, 'c'), false)
})

test('the closed line of a lead counts what is done of the wanted parts, then what matters most urgent first, and last the rules', () => {
  const parts = [part('a', { state: 'done' }), part('b', { state: 'dropped' }), part('c'), part('d'), part('e', { state: 'ended' }),
    part('f', { state: 'unmerged' }), part('g', { state: 'working' }), part('h', { state: 'blocked' }), part('i', { state: 'waiting', after: ['c'] })]
  const line = (...of: TaskLedgerPart[]) => taskLedgerLine({ kind: 'lead', parts: of, earlierDone: 0 }).map((item) => item.text)
  assert.deepEqual(line(...parts), ['1 of 8 done', '1 needs you', '1 working', '1 not merged', '1 to check', '2 ready'])
  assert.deepEqual(line(...parts.slice(0, 1), part('r', { state: 'rule' }), part('s', { state: 'rule' })), ['1 of 1 done', '2 rules'])
  assert.deepEqual(line(part('a', { state: 'blocked' }), part('b', { state: 'blocked' })), ['0 of 2 done', '2 need you'])
  assert.deepEqual(line(part('r', { state: 'rule' })), ['1 rule'])
  assert.equal(taskLedgerProgress({ parts: [part('b', { state: 'dropped' })], earlierDone: 0 }), 'no parts left')
  // Parts that are no longer listed still count, as the agent reads it.
  assert.equal(taskLedgerProgress({ parts: parts.slice(0, 4), earlierDone: 50 }), '51 of 53 done')
  assert.equal(taskLedgerProgress({ parts: [], earlierDone: 2 }), '2 of 2 done')
})

test('the closed line of a chat counts what is to do, what waits and the rules', () => {
  const line = (...states: TaskLedgerPart['state'][]) => taskLedgerLine({ kind: 'chat', earlierDone: 0, parts: states.map((state, index) => part(`p${index}`, { state })) })
  assert.deepEqual(line('rule', 'open', 'blocked', 'open', 'done', 'dropped'),
    [{ state: 'open', text: '2 to do' }, { state: 'blocked', text: '1 waiting' }, { state: 'rule', text: '1 rule' }])
  // What was closed can still be looked at.
  assert.deepEqual(line('done', 'rule', 'rule'), [{ state: null, text: 'nothing to do' }, { state: 'rule', text: '2 rules' }])
  assert.deepEqual(line('rule'), [{ state: 'rule', text: '1 rule' }])
  assert.deepEqual(line(), [])
})

test('Correct quotes the line of the entry', () => {
  assert.equal(taskLedgerCorrectionText(part('hotel', { title: 'Book the hotel' })), 'About the task ledger, "Book the hotel": ')
})

test('a waiting part names the unfinished parts it waits for by their place', () => {
  const parts = [part('a'), part('b', { state: 'done' }), part('c', { state: 'dropped' }), part('d', { state: 'working' }), part('e', { state: 'blocked' })]
  const label = (...after: string[]) => taskLedgerPartLabel(part('z', { state: 'waiting', after }), parts)
  assert.equal(label('a'), 'Waiting for part 1')
  assert.equal(label('d', 'b', 'a'), 'Waiting for parts 1 and 4')
  assert.equal(label('a', 'c', 'd', 'e'), 'Waiting for parts 1, 4 and 5')
  assert.equal(label('b'), 'Waiting')
  assert.deepEqual(taskLedgerPartStates.filter((state) => state !== 'waiting').map((state) => taskLedgerPartLabel(part('z', { state }), parts)),
    ['Done', 'Dropped', 'Needs you', 'Rule', 'To do', 'Working', 'Not merged', 'Needs checking', 'Ready'])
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
