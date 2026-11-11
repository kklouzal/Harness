import assert from 'node:assert/strict'
import test from 'node:test'
import { describeGoalRevision, goalRevisionsPath, loadGoalRevisions, type GoalRevision } from './goalRevisions.ts'

const scopeId = '10000000-0000-0000-0000-000000000001', goalId = '10000000-0000-0000-0000-000000000002'
const detail = (id: string, text: string, retracted = false, kind = 'progress') => ({ id, alias: 1, kind, text, retracted, revision: 1, evidenceRefs: [] })
const stored = (revision: string, state: string, details: unknown[] = [], outcome = 'Ship the release') => ({
  revision, changedAt: '2026-11-10T08:00:00Z', observationId: null,
  goal: { id: goalId, alias: 1, parentId: null, outcome, state, revision: Number(revision), details, constraintRefs: [], origin: 'user_explicit' },
})
const page = (revisions: unknown[], nextCursor: string | null = null) => ({ scopeId, goalId, revisions, nextCursor })
const signal = new AbortController().signal
const load = (value: unknown) => loadGoalRevisions('/history', scopeId, goalId, signal, async () => value)

test('the revisions path names the goal and carries an opaque cursor', () => {
  const url = new URL(goalRevisionsPath('conversation', goalId, '+cursor=/'), 'http://harness.test')
  assert.equal(url.pathname, `/api/conversations/conversation/goals/${goalId}/history`)
  assert.equal(url.searchParams.get('limit'), '50')
  assert.equal(url.searchParams.get('after'), '+cursor=/')
  assert.equal(new URL(goalRevisionsPath('conversation', goalId), 'http://harness.test').searchParams.has('after'), false)
})

test('a page keeps only what a person reads and rejects another scope, goal or shape', async () => {
  const loaded = await load(page([stored('3', 'active', [detail('d', 'Build is green')])], 'next'))
  assert.deepEqual(loaded, { nextCursor: 'next', revisions: [{ revision: '3', changedAt: '2026-11-10T08:00:00Z', outcome: 'Ship the release',
    state: 'active', details: [{ id: 'd', kind: 'progress', text: 'Build is green', retracted: false }] }] })
  for (const bad of [{ ...page([]), scopeId: 'other' }, { ...page([]), goalId: 'other' }, page([stored('0', 'active')]),
    page([stored('1', 'done')]), page([{ ...stored('1', 'active'), changedAt: 'never' }]), page([stored('1', 'active', [{ id: 'd' }])]),
    page([], 'x'.repeat(513)), page(Array.from({ length: 51 }, (_, index) => stored(String(index + 1), 'active')))])
    await assert.rejects(load(bad), /invalid page/)
  const controller = new AbortController()
  controller.abort()
  await assert.rejects(loadGoalRevisions('/history', scopeId, goalId, controller.signal, async () => page([])), { name: 'AbortError' })
})

test('each revision is described by what changed since the one before it', () => {
  const at = (state: string, details: ReturnType<typeof detail>[], outcome = 'Ship the release'): GoalRevision =>
    ({ revision: '1', changedAt: '2026-11-10T08:00:00Z', outcome, state, details })
  const first = at('active', [detail('a', 'No downtime', false, 'constraint')])
  assert.deepEqual(describeGoalRevision(null, first), ['active: Ship the release'])
  assert.deepEqual(describeGoalRevision(first, at('satisfied', [detail('a', 'No downtime', true, 'constraint'), detail('b', 'Build is green')], 'Ship release 2.4')),
    ['State: active → satisfied', 'Outcome reworded: Ship release 2.4', 'Withdrew constraint: No downtime', 'Added progress: Build is green'])
  assert.deepEqual(describeGoalRevision(first, at('active', [detail('a', 'No downtime before 6 pm', false, 'constraint')])),
    ['Changed constraint: No downtime before 6 pm'])
  // A detail that was withdrawn and returns (reopening) reads as added; one that stays withdrawn is no change.
  const withdrawn = at('active', [detail('a', 'No downtime', true, 'constraint')])
  assert.deepEqual(describeGoalRevision(withdrawn, first), ['Added constraint: No downtime'])
  assert.deepEqual(describeGoalRevision(withdrawn, withdrawn), ['Supporting evidence or references changed; the goal reads the same.'])
})
