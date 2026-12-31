import assert from 'node:assert/strict'
import test from 'node:test'
import { isConversationState } from './appState.ts'
import { waitingMessages, waitingText, withoutWaiting } from './pendingSteering.ts'

const request = (id: string, preview: string) => ({ id, requestId: `r-${id}`, preview, shortened: false, acceptedAt: '2026-11-11T10:00:00Z' })
const texts = (...args: Parameters<typeof waitingMessages>) => waitingMessages(...args).items.map((item) => item.content)

test('what waits comes from the live state, so a reload or another tab shows it, and can be taken back', () => {
  const skills = [{ id: 's', title: 'Deploy', origin: 'user' as const }]
  const many = { runId: 'run', count: 9, requests: [{ ...request('h', 'Earlier'), shortened: true, skills }, request('i', 'Also check the tests')] }
  const waiting = waitingMessages(many, null, 'run')
  assert.equal(waiting.unlisted, 7)
  assert.deepEqual(waiting.items[0], { requestId: 'r-h', content: 'Earlier', shortened: true, entryId: 'h', channel: false, sender: null, skills })
  // A channel's message waits in its inbox: no entry to take back.
  const channel = { runId: 'run', count: 1, requests: [{ ...request('c', 'From the channel'), channel: true, sender: 'Ada' }] }
  assert.deepEqual(waitingMessages(channel, null, 'run').items.map(({ entryId, channel, sender }) => ({ entryId, channel, sender })),
    [{ entryId: null, channel: true, sender: 'Ada' }])
  assert.match(waitingText(false, true), /after its current step.*starts the next turn/)
  assert.match(waitingText(false, false), /as its next turn when it finishes/)
  assert.match(waitingText(true, true), /provider answers again/)
})

test('the tab that sent a message shows it until the live state lists it, and nothing shows for another run', () => {
  const local = { runId: 'run', requestId: 'r-b', content: 'Use staging' }
  assert.deepEqual(texts(null, local, 'run'), ['Use staging'])
  assert.deepEqual(texts({ runId: 'run', count: 2, requests: [request('a', 'One'), request('b', 'Use staging')] }, local, 'run'), ['One', 'Use staging'])
  assert.deepEqual(texts(null, local, 'other'), [])
  assert.deepEqual(texts(null, local, null), [])
  const stale = { runId: 'ended', count: 1, requests: [request('a', 'One')] }
  assert.deepEqual(texts(stale, null, 'run'), [])
  assert.deepEqual(texts(stale, local, 'run'), ['Use staging'])
})

test('a message that was taken back leaves the list', () => {
  const two = { runId: 'run', count: 2, requests: [request('a', 'One'), request('b', 'Two')] }
  assert.deepEqual(withoutWaiting(two, 'a'), { runId: 'run', count: 1, requests: [two.requests[1]] })
  assert.equal(withoutWaiting({ ...two, count: 1, requests: [two.requests[0]!] }, 'a'), null)
  assert.equal(withoutWaiting(two, 'gone'), two)
})

test('the live state accepts an absent or valid pendingSteering and rejects a malformed one', () => {
  const state = (pendingSteering?: unknown) => ({
    conversationId: 'c', agentId: 'agent', messages: [], reasoningMessages: [], runs: [], toolExecutions: [], execJobs: [],
    interactiveSessions: [], compactions: [], taskLedger: null, ...(pendingSteering === undefined ? {} : { pendingSteering }),
  })
  assert.equal(isConversationState(state(), 'c'), true, 'an older server or fixture sends none')
  assert.equal(isConversationState(state({ runId: 'run', count: 1, requests: [request('a', 'Text')] }), 'c'), true)
  assert.equal(isConversationState(state({ runId: 'run', count: 12, requests: [request('a', 'Text'), request('b', '😀'.repeat(200))] }), 'c'), true)
  for (const invalid of [null, [], { runId: 'run', count: 0, requests: [] }, { runId: 'run', count: 1, requests: [] },
    { runId: '', count: 1, requests: [request('a', 'Text')] }, { runId: 'run', count: 1.5, requests: [request('a', 'Text')] },
    { runId: 'run', count: 1, requests: [request('a', 'Text'), request('b', 'More')] },
    { runId: 'run', count: 1, requests: [{ ...request('a', 'Text'), acceptedAt: 'soon' }] },
    { runId: 'run', count: 1, requests: [{ ...request('a', 'Text'), preview: 5 }] },
    { runId: 'run', count: 1, requests: [{ ...request('a', 'x'.repeat(4001)) }] },
    { runId: 'run', count: 1, requests: [{ ...request('a', 'Text'), shortened: 'no' }] },
    { runId: 'run', count: 40, requests: Array.from({ length: 9 }, (_, index) => request(`r${index}`, 'Text')) }])
    assert.equal(isConversationState(state(invalid), 'c'), false, JSON.stringify(invalid))
})
