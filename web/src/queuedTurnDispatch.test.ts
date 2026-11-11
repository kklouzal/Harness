import assert from 'node:assert/strict'
import test from 'node:test'
import { ApiError } from './appApi.ts'
import type { QueuedTurn } from './composerQueue.ts'
import { dispatchQueuedHead, STALE_QUESTION_ERROR, type QueuedTurnDispatchEnvironment } from './queuedTurnDispatch.ts'

const conversationId = 'conversation-1'

function environment(queue: QueuedTurn[], api: (path: string, init?: RequestInit) => Promise<unknown>, extra: Partial<QueuedTurnDispatchEnvironment> = {}) {
  let queues: Record<string, QueuedTurn[]> = { [conversationId]: queue }
  const requests: { path: string; body: unknown }[] = []
  const noop = () => {}
  const value: QueuedTurnDispatchEnvironment = {
    selectedConversationId: conversationId, loadingMessages: false, activeRun: null, latestRun: null, runs: [], queuedTurns: queue,
    dispatchingConversationIdsRef: { current: new Set<string>() }, selectedConversationIdRef: { current: conversationId },
    api: ((path: string, init?: RequestInit) => { requests.push({ path, body: init?.body ? JSON.parse(String(init.body)) : null }); return api(path, init) }) as QueuedTurnDispatchEnvironment['api'],
    forceMessagesScrollToBottom: noop,
    setQueuedTurnsByConversation: (update) => { queues = typeof update === 'function' ? update(queues) : update },
    setMessages: noop, setRuns: noop, setPartialAssistant: noop, setPartialReasoning: noop, setToolCallStarts: noop, setProviderProgress: noop,
    setChannelError: noop, ...extra,
  }
  return { value, requests, queue: () => queues[conversationId] ?? [] }
}
const settled = () => new Promise((resolve) => setTimeout(resolve, 0))

test('a queued turn waits for a pending compaction instead of being refused by it', async () => {
  const turn: QueuedTurn = { id: 'queued-1', content: 'next', phase: 'pending' }
  const waiting = environment([turn], async () => { throw new Error('must not be sent') }, { pendingCompaction: true })
  dispatchQueuedHead(waiting.value)
  await settled()
  assert.equal(waiting.requests.length, 0)
  assert.deepEqual(waiting.queue(), [turn])
})

test('an answer to a question that is no longer pending lets go of the question, so Retry sends it as a message', async () => {
  const answer: QueuedTurn = { id: 'queued-2', content: 'Option A', answerToQuestionId: 'question-1', phase: 'pending' }
  const stale = environment([answer], async () => { throw new ApiError('This question is no longer pending.', 409, 'stale_question') })
  dispatchQueuedHead(stale.value)
  await settled()
  assert.deepEqual(stale.requests.map((request) => request.body), [{ content: 'Option A', requestId: 'queued-2', answerToQuestionId: 'question-1' }])
  assert.deepEqual(stale.queue(), [{ id: 'queued-2', content: 'Option A', phase: 'failed', error: STALE_QUESTION_ERROR }])
  // Any other refusal keeps the binding and the server's text.
  const other = environment([answer], async () => { throw new ApiError('The selected provider is disabled.', 409) })
  dispatchQueuedHead(other.value)
  await settled()
  assert.deepEqual(other.queue(), [{ ...answer, phase: 'failed', error: 'The selected provider is disabled.' }])
})
