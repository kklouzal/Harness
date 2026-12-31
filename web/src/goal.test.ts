import assert from 'node:assert/strict'
import test from 'node:test'
import { isConversationState } from './appState.ts'
import { autoConversationTitle } from './conversationCreation.ts'
import { goalFollowUpText, goalStatusText, isConversationGoal, isGoalText, type ConversationGoal } from './goal.ts'
import { harnessNoticeLabel } from './transcript.ts'

const goal = (extra: Partial<ConversationGoal> = {}): ConversationGoal => ({ text: 'All tests pass.', status: 'active', reason: null,
  followUps: 0, maximumFollowUps: 50, waiting: false, setAt: '2026-12-29T09:00:00.1234567Z', ...extra })

test('a snapshot has no goal field or a whole goal', () => {
  const snapshot = { conversationId: 'c', agentId: 'a', messages: [], reasoningMessages: [], runs: [], toolExecutions: [], execJobs: [],
    interactiveSessions: [], compactions: [], taskLedger: null }
  assert.equal(isConversationState(snapshot, 'c'), true)
  assert.equal(isConversationState({ ...snapshot, goal: goal() }, 'c'), true)
  assert.equal(isConversationState({ ...snapshot, goal: null }, 'c'), false)
  for (const status of ['active', 'paused', 'met', 'blocked'] as const)
    assert.equal(isConversationGoal(goal({ status, reason: 'Why.', text: 'x'.repeat(4_000) })), true)
  for (const change of [{ text: ' ' }, { text: 'x'.repeat(4_001) }, { status: 'stopped' }, { reason: undefined }, { followUps: -1 }, { followUps: 1.5 },
    { maximumFollowUps: '50' }, { waiting: null }, { setAt: 'today' }]) assert.equal(isConversationGoal({ ...goal(), ...change }), false, JSON.stringify(change))
})

test('a goal says where it stands', () => {
  assert.equal(goalStatusText(goal(), false, false), 'Active')
  assert.equal(goalStatusText(goal({ waiting: true }), true, true), 'Active')
  assert.equal(goalStatusText(goal({ waiting: true }), false, false), 'Waiting for background work')
  assert.equal(goalStatusText(goal({ waiting: true }), false, true), 'Waiting for your answer')
  assert.equal(goalStatusText(goal({ status: 'blocked' }), false, true), 'Needs you')
  assert.equal(goalFollowUpText(goal()), null)
  assert.equal(goalFollowUpText(goal({ followUps: 3 })), 'sent on 3 of 50 times')
  assert.equal(goalFollowUpText(goal({ status: 'met', followUps: 3 })), null)
})

test('the words of /goal are no goals', () => {
  assert.equal(isGoalText('Stop the leak'), true)
  for (const text of ['', '  ', 'stop', ' Pause ', 'resume', 'x'.repeat(4_001)]) assert.equal(isGoalText(text), false, text.slice(0, 20))
})

test('the transcript names a goal event, and a conversation is named after its goal', () => {
  assert.equal(harnessNoticeLabel({ role: 'user', runSequence: 0, content: '[Harness goal]\nThis is the user\'s current goal:' }, { wake: true }), 'Goal')
  assert.equal(autoConversationTitle('[Harness command /goal · built-in]\nAll tests pass.\n\nWork on this goal until it is met.'), 'All tests pass.')
})
