import assert from 'node:assert/strict'
import test from 'node:test'
import { ApiError, mergeOrdered } from './appApi.ts'
import { decodeRunProviderMetrics, decodeRunsProviderMetrics, retainToolCallStartsForRun, RunProviderMetricsDecodeError } from './appState.ts'
import { retainPartialAssistantForRun } from './assistantDelta.ts'
import { createTurnRequest } from './composerSession.ts'
import { dispatchableHead, removeDispatchedHead, shouldWaitForTerminalAfterConflict, transitionQueuedTurn, updateQueuedTurn } from './composerQueue.ts'

import { dispatchQueuedHead } from './queuedTurnDispatch.ts'

// Execute the chat owner's actual dispatch step without React or a DOM. Its
// state setters/HTTP boundaries are controlled here; rendering is tested in
// the Chromium smokes (scripts/test-app-shell.mjs covers composer paste upload).
const flush = () => new Promise<void>((resolve) => setImmediate(resolve))

for (const refreshFails of [false, true, 'invalid-metrics']) test(`dispatch guard covers asynchronous conflict recovery (${refreshFails})`, async () => {
  let recover!: (value: unknown) => void
  let rejectRecover!: (reason: unknown) => void
  const recovery = new Promise((resolve, reject) => { recover = resolve; rejectRecover = reject })
  const guards = new Set<string>()
  const queue = [{ id: 'q', content: 'request', phase: 'pending' as const }]
  let state = { conversation: queue }
  let requestCount = 0
  const guardDuringRecovery: boolean[] = []
  const bindings = {
    useEffect: (run: () => void) => run(), selectedConversationId: 'conversation', loadingMessages: false,
    dispatchingConversationIdsRef: { current: guards }, activeRun: false, latestRun: null, runs: [], queuedTurns: queue,
    dispatchableHead, updateQueuedTurn, transitionQueuedTurn, shouldWaitForTerminalAfterConflict, createTurnRequest,
    decodeRunProviderMetrics, decodeRunsProviderMetrics, RunProviderMetricsDecodeError,
    selectedConversationIdRef: { current: 'conversation' }, ApiError,
    api: async () => {
      requestCount += 1
      if (requestCount === 1) throw new ApiError('busy', 409, 'conversation_busy')
      return recovery
    },
    jsonRequest: () => ({}),
    setQueuedTurnsByConversation: (update: (current: typeof state) => typeof state) => {
      if (requestCount > 1) guardDuringRecovery.push(guards.has('conversation'))
      state = update(state)
    },
    setRuns: () => {}, setChannelError: () => {}, reconcileRuns: (_current: unknown, incoming: unknown) => incoming,
  }
  dispatchQueuedHead(bindings as never)
  await flush()
  assert.equal(requestCount, 2)
  assert.equal(guards.has('conversation'), true)
  if (refreshFails === 'invalid-metrics') recover([{ providerMetrics: {} }])
  else if (refreshFails) rejectRecover(new Error('Refresh failed'))
  else recover([])
  await flush()
  assert.deepEqual(guardDuringRecovery, [true])
  assert.equal(guards.size, 0)
  assert.equal(state.conversation[0].phase, 'failed')
})

for (const malformedRun of [{ id: 'run-accepted', providerMetrics: {} }, null])
test(`accepted turn with invalid run telemetry retains its receipt without replay (${malformedRun === null ? 'null run' : 'invalid metrics'})`, async () => {
  const guards = new Set<string>()
  const queue = [{ id: 'q', content: 'request', phase: 'pending' as const }]
  let state = { conversation: queue }
  let requestCount = 0
  let messages: { id: string; createdAt: string; content: string }[] = []
  const notices: (string | null)[] = []
  let runUpdates = 0
  const acceptedMessage = { id: 'message-accepted', conversationId: 'conversation', runId: null, runSequence: null,
    role: 'user', createdAt: '2026-10-06T00:00:00Z', content: 'request' }
  const bindings = {
    useEffect: (run: () => void) => run(), selectedConversationId: 'conversation', loadingMessages: false,
    dispatchingConversationIdsRef: { current: guards }, activeRun: false, latestRun: null, runs: [], queuedTurns: queue,
    dispatchableHead, updateQueuedTurn, transitionQueuedTurn, shouldWaitForTerminalAfterConflict, createTurnRequest,
    decodeRunProviderMetrics, decodeRunsProviderMetrics, RunProviderMetricsDecodeError, removeDispatchedHead,
    retainPartialAssistantForRun, retainToolCallStartsForRun, mergeOrdered,
    selectedConversationIdRef: { current: 'conversation' }, ApiError,
    api: async () => {
      requestCount++
      return { message: acceptedMessage, run: malformedRun }
    },
    jsonRequest: () => ({}), forceMessagesScrollToBottom: () => {},
    setQueuedTurnsByConversation: (update: (current: typeof state) => typeof state) => { state = update(state) },
    setPartialAssistant: (update: (current: null) => unknown) => update(null),
    setPartialReasoning: (update: (current: null) => unknown) => update(null),
    setToolCallStarts: (update: (current: unknown[]) => unknown) => update([]),
    setProviderProgress: (update: (current: null) => unknown) => update(null),
    setMessages: (update: (current: typeof messages) => typeof messages) => { messages = update(messages) },
    setRuns: () => { runUpdates++ },
    setChannelError: (_channel: string, message: string | null) => notices.push(message),
    reconcileRuns: (_current: unknown, incoming: unknown) => incoming,
  }
  const execute = () => dispatchQueuedHead(bindings as never)
  execute()
  await flush()
  assert.equal(requestCount, 1)
  assert.deepEqual(state.conversation, [])
  assert.deepEqual(messages, [acceptedMessage])
  assert.equal(runUpdates, 0)
  assert.deepEqual(notices, ['Turn accepted, but returned provider metrics are invalid; awaiting refreshed run state.'])
  assert.equal(guards.size, 0)
  bindings.queuedTurns = state.conversation
  execute()
  await flush()
  assert.equal(requestCount, 1)
})

test('an accepted turn with a malformed message keeps its valid run and reports, without replay', async () => {
  const guards = new Set<string>()
  const queue = [{ id: 'q', content: 'request', phase: 'pending' as const }]
  let state = { conversation: queue }
  let requests = 0
  const notices: (string | null)[] = []
  const runs: unknown[] = []
  let merged = 0
  const run = { id: 'run-accepted', ownerUserId: 'owner', conversationId: 'conversation', status: 'queued',
    createdAt: '2026-10-06T00:00:00Z', startedAt: null, completedAt: null, error: null, promptTokens: null,
    completionTokens: null, totalTokens: null, cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null,
    providerId: 'provider', providerName: 'Provider', providerModel: 'model', providerReasoningEffort: null }
  dispatchQueuedHead({
    selectedConversationId: 'conversation', loadingMessages: false, activeRun: null, latestRun: null, runs: [],
    queuedTurns: queue, dispatchingConversationIdsRef: { current: guards }, selectedConversationIdRef: { current: 'conversation' },
    api: (async () => { requests++; return { message: { id: 'message-accepted', content: 'no conversation' }, run } }) as never,
    forceMessagesScrollToBottom: () => {},
    setQueuedTurnsByConversation: ((update: (current: typeof state) => typeof state) => { state = update(state) }) as never,
    setMessages: (() => { merged++ }) as never, setRuns: ((update: (current: unknown[]) => unknown[]) => { runs.push(...update([])) }) as never,
    setPartialAssistant: (() => {}) as never, setPartialReasoning: (() => {}) as never, setToolCallStarts: (() => {}) as never,
    setProviderProgress: (() => {}) as never, setChannelError: (_channel: string, message: string | null) => { notices.push(message) },
  })
  await flush()
  assert.equal(requests, 1)
  assert.deepEqual(state.conversation, [])
  assert.equal(merged, 0)
  assert.deepEqual(runs.map((item) => (item as { id: string }).id), ['run-accepted'])
  assert.deepEqual(notices, ['Turn accepted, but the returned message is invalid; awaiting refreshed conversation state.'])
  assert.equal(guards.size, 0)
})
