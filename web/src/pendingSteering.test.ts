import assert from 'node:assert/strict'
import test from 'node:test'
import { isConversationState } from './appState.ts'
import { pendingSteeringNotice } from './pendingSteering.ts'

const request = (id: string, preview: string) => ({ id, requestId: `r-${id}`, preview, acceptedAt: '2026-11-11T10:00:00Z' })

test('the pending-steering notice comes from the live state, so a reload or another tab shows it', () => {
  const one = { runId: 'run', count: 1, requests: [request('a', 'Also check the tests')] }
  assert.equal(pendingSteeringNotice(one, null, 'run', false),
    'Steering “Also check the tests” reaches this run after its current tool step; if the run finishes first, it becomes the next turn.')
  assert.equal(pendingSteeringNotice(one, null, 'run', true),
    'Steering “Also check the tests” reaches this run at its next tool step after the provider answers again; if the run finishes first, it becomes the next turn.')
  // Several: the count and the newest request's text (the list is in acceptance order; the server may list fewer than it counts).
  const many = { runId: 'run', count: 9, requests: [request('h', 'Earlier'), request('i', `And   update\nthe docs ${'x'.repeat(200)}`)] }
  const notice = pendingSteeringNotice(many, { runId: 'run', preview: 'local text' }, 'run', false)!
  assert.match(notice, /^9 steering messages \(newest: “And update the docs x+…”\) reach this run after its current tool step; if the run finishes first, they become the next turn\.$/)
  assert.ok(notice.length < 220)
})

test('the tab that sent a request shows it until the live state lists it, and nothing shows for another run', () => {
  const local = { runId: 'run', preview: 'Use staging' }
  assert.equal(pendingSteeringNotice(null, local, 'run', false),
    'Steering “Use staging” reaches this run after its current tool step; if the run finishes first, it becomes the next turn.')
  assert.equal(pendingSteeringNotice(null, local, 'other', false), null)
  assert.equal(pendingSteeringNotice(null, local, null, false), null)
  const stale = { runId: 'ended', count: 2, requests: [request('a', 'One'), request('b', 'Two')] }
  assert.equal(pendingSteeringNotice(stale, null, 'run', false), null)
  assert.equal(pendingSteeringNotice(stale, local, 'run', false)?.startsWith('Steering “Use staging”'), true)
  assert.equal(pendingSteeringNotice(null, null, 'run', false), null)
})

test('the live state accepts an absent or valid pendingSteering and rejects a malformed one', () => {
  const state = (pendingSteering?: unknown) => ({
    conversationId: 'c', agentId: 'agent', messages: [], reasoningMessages: [], runs: [], toolExecutions: [], execJobs: [],
    interactiveSessions: [], compactions: [], goalLedger: null, ...(pendingSteering === undefined ? {} : { pendingSteering }),
  })
  assert.equal(isConversationState(state(), 'c'), true, 'an older server or fixture sends none')
  assert.equal(isConversationState(state({ runId: 'run', count: 1, requests: [request('a', 'Text')] }), 'c'), true)
  assert.equal(isConversationState(state({ runId: 'run', count: 12, requests: [request('a', 'Text'), request('b', '😀'.repeat(200))] }), 'c'), true)
  for (const invalid of [null, [], { runId: 'run', count: 0, requests: [] }, { runId: 'run', count: 1, requests: [] },
    { runId: '', count: 1, requests: [request('a', 'Text')] }, { runId: 'run', count: 1.5, requests: [request('a', 'Text')] },
    { runId: 'run', count: 1, requests: [request('a', 'Text'), request('b', 'More')] },
    { runId: 'run', count: 1, requests: [{ ...request('a', 'Text'), acceptedAt: 'soon' }] },
    { runId: 'run', count: 1, requests: [{ ...request('a', 'Text'), preview: 5 }] },
    { runId: 'run', count: 1, requests: [{ ...request('a', 'x'.repeat(401)) }] },
    { runId: 'run', count: 40, requests: Array.from({ length: 9 }, (_, index) => request(`r${index}`, 'Text')) }])
    assert.equal(isConversationState(state(invalid), 'c'), false, JSON.stringify(invalid))
})
