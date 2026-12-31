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

test('a turn on its way as the next turn is named to the page; one that goes to the queue is not', async () => {
  const sending: (string | null)[] = []
  const turn: QueuedTurn = { id: 'queued-9', content: 'next', phase: 'pending' }
  const idle = environment([turn], async () => ({}), { onSending: (turnId) => sending.push(turnId) })
  dispatchQueuedHead(idle.value)
  assert.deepEqual(sending, ['queued-9'], 'at once, before the server answers')
  assert.equal(idle.queue()[0]?.phase, 'dispatching')
  await settled()

  sending.length = 0
  const working = environment([turn], async () => ({ disposition: 'answered' }), { onSending: (turnId) => sending.push(turnId), activeRun, latestRun: activeRun, runs: [activeRun] })
  dispatchQueuedHead(working.value)
  await settled()
  assert.deepEqual(sending, [null])
})

const entry = (id: string, requestId: string, content: string) =>
  ({ id, requestId, queueVersion: 'a'.repeat(64), runId: 'run-active', content, attachments: [], createdAt: '2026-11-11T10:00:00.000Z' })
const activeRun = { id: 'run-active', status: 'running' } as NonNullable<QueuedTurnDispatchEnvironment['activeRun']>

test('a plain message sent during a run is posted to the server queue at once and listed from there', async () => {
  const turn: QueuedTurn = { id: 'queued-3', content: 'after this', attachmentIds: ['file-1'], phase: 'pending' }
  const listed: unknown[] = []
  const queued = environment([turn, { id: 'queued-4', content: 'and then', phase: 'pending' }],
    async () => ({ disposition: 'queued', entry: entry('entry-1', 'queued-3', 'after this') }),
    { activeRun, latestRun: activeRun, runs: [activeRun], onQueued: (conversation, accepted) => listed.push([conversation, accepted.id]) })
  dispatchQueuedHead(queued.value)
  await settled()
  assert.deepEqual(queued.requests, [{ path: `/api/conversations/${conversationId}/queue`,
    body: { content: 'after this', requestId: 'queued-3', attachmentIds: ['file-1'] } }])
  // The accepted head leaves this tab's queue; the next one keeps its place behind it.
  assert.deepEqual(queued.queue().map((item) => item.id), ['queued-4'])
  assert.deepEqual(listed, [[conversationId, 'entry-1']])
})

test('an answer given while the agent works goes to it at once and leaves this tab', async () => {
  const answered: string[] = []
  const answer = environment([{ id: 'queued-answer', content: 'Option A', answerToQuestionId: 'question-1', phase: 'pending' }],
    async () => ({ disposition: 'answered' }), { activeRun, latestRun: activeRun, runs: [activeRun],
      onQueued: () => assert.fail('an answer is not queued'), onQuestionAnswered: (question) => answered.push(question),
      setMessages: () => assert.fail('no turn began') })
  dispatchQueuedHead(answer.value)
  await settled()
  assert.deepEqual(answer.requests, [{ path: `/api/conversations/${conversationId}/queue`,
    body: { content: 'Option A', requestId: 'queued-answer', answerToQuestionId: 'question-1' } }])
  assert.deepEqual(answered, ['question-1'])
  assert.deepEqual(answer.queue(), [])
})

const runRow = (status: string) => ({ id: 'run-active', conversationId, ownerUserId: 'user', status, createdAt: '2026-11-11T10:00:00.000Z',
  startedAt: '2026-11-11T10:00:00.000Z', completedAt: status === 'running' ? null : '2026-11-11T10:01:00.000Z', error: null, promptTokens: null,
  completionTokens: null, totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null, providerId: 'provider-1',
  providerName: 'Provider', providerModel: 'model', providerReasoningEffort: null })

test('with no run active a message is sent as a turn; the queue answers with a turn when the run ended meanwhile', async () => {
  const turn = { message: { id: 'message-1' }, run: { id: 'run-1' } }
  const idle = environment([{ id: 'queued-5', content: 'now', phase: 'pending' }], async () => turn,
    { onQueued: () => assert.fail('nothing waits') })
  dispatchQueuedHead(idle.value)
  await settled()
  assert.deepEqual(idle.requests.map((request) => request.path), [`/api/conversations/${conversationId}/turns`])
  assert.deepEqual(idle.queue(), [])
  // The page still shows a run, the server has none: the queue route admits the message and returns the turn.
  const published: string[] = []
  const ended = environment([{ id: 'queued-5', content: 'now', phase: 'pending' }], async () => ({ disposition: 'turn', turn }),
    { activeRun, latestRun: activeRun, runs: [activeRun], onQueued: () => assert.fail('nothing waits'), setChannelError: () => published.push('turn') })
  dispatchQueuedHead(ended.value)
  await settled()
  assert.deepEqual(ended.requests.map((request) => request.path), [`/api/conversations/${conversationId}/queue`])
  assert.deepEqual(ended.queue(), [])
  assert.deepEqual(published, ['turn'])
  // The answer to a question takes the queue's route with no run too: one route, so a repeated request finds the first one.
  const answer = environment([{ id: 'queued-6', content: 'Yes', answerToQuestionId: 'question-1', phase: 'pending' }], async () => ({ disposition: 'turn', turn }))
  dispatchQueuedHead(answer.value)
  await settled()
  assert.equal(answer.requests[0]!.path, `/api/conversations/${conversationId}/queue`)
  assert.deepEqual(answer.queue(), [])
})

test('a turn refused because a run began elsewhere is queued behind that run, under the same request ID', async () => {
  const listed: string[] = []
  const raced = environment([{ id: 'queued-8', content: 'raced', phase: 'pending' }], async (path) => {
    if (path.endsWith('/turns')) throw new ApiError('This conversation already has a queued or running run.', 409, 'conversation_busy')
    if (path.endsWith('/queue')) return { disposition: 'queued', entry: entry('entry-8', 'queued-8', 'raced') }
    return [runRow('running')]
  }, { onQueued: (_conversation, accepted) => listed.push(accepted.id) })
  dispatchQueuedHead(raced.value)
  await settled()
  await settled()
  assert.deepEqual(raced.requests.filter((request) => request.body).map((request) => [request.path.split('/').at(-1), (request.body as { requestId: string }).requestId]),
    [['turns', 'queued-8'], ['queue', 'queued-8']])
  assert.deepEqual(raced.queue(), [])
  assert.deepEqual(listed, ['entry-8'])
})

test('a message the server cannot hold behind the running work waits here for that run, and a refusal stays retryable', async () => {
  const turn: QueuedTurn = { id: 'queued-7', content: 'later', phase: 'pending' }
  const unavailable = environment([turn], async (path) => {
    if (path.endsWith('/queue')) throw new ApiError('A message cannot be queued behind it.', 409, 'queue_unavailable')
    return [runRow('running')]
  }, { activeRun, latestRun: activeRun, runs: [activeRun] })
  dispatchQueuedHead(unavailable.value)
  await settled()
  await settled()
  assert.deepEqual(unavailable.queue(), [{ ...turn, phase: 'waiting-for-terminal', retryAfterRunId: 'run-active' }])
  // The server's bound is backpressure: the message waits here for the running work's end (which sends one of the
  // server's and makes room), without a failure to retry.
  const full = environment([turn], async (path) => {
    if (path.endsWith('/queue')) throw new ApiError('This conversation already has 20 queued messages.', 409, 'queue_full')
    return [runRow('running')]
  }, { activeRun, latestRun: activeRun, runs: [activeRun] })
  dispatchQueuedHead(full.value)
  await settled()
  await settled()
  assert.deepEqual(full.queue(), [{ ...turn, phase: 'waiting-for-terminal', retryAfterRunId: 'run-active' }])
  // With nothing running the full queue is a held one, which only the person can shorten: the refusal says so.
  const ended = { ...activeRun, status: 'succeeded' as const }
  const heldFull = environment([turn], async (path) => {
    if (path.endsWith('/queue')) throw new ApiError('This conversation already has 20 queued messages.', 409, 'queue_full')
    return [runRow('succeeded')]
  }, { activeRun, latestRun: activeRun, runs: [ended] })
  dispatchQueuedHead(heldFull.value)
  await settled()
  await settled()
  assert.equal(heldFull.queue()[0]!.phase === 'failed' ? heldFull.queue()[0]!.error : heldFull.queue()[0]!.phase, 'This conversation already has 20 queued messages.')
  // An acknowledgement that cannot be read keeps the message: Retry sends the same request ID again.
  const unreadable = environment([turn], async () => ({ disposition: 'queued' }), { activeRun, latestRun: activeRun, runs: [activeRun] })
  dispatchQueuedHead(unreadable.value)
  await settled()
  assert.equal(unreadable.queue()[0]!.phase, 'failed')
})
