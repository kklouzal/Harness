import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { stripTypeScriptTypes } from 'node:module'
import test from 'node:test'
import { ApiError, mergeOrdered } from './appApi.ts'
import { decodeRunProviderMetrics, decodeRunsProviderMetrics, retainToolCallStartsForRun, RunProviderMetricsDecodeError } from './appState.ts'
import { retainPartialAssistantForRun } from './assistantDelta.ts'
import { createTurnRequest } from './composerSession.ts'
import { dispatchableHead, removeDispatchedHead, shouldWaitForTerminalAfterConflict, transitionQueuedTurn, updateQueuedTurn } from './composerQueue.ts'

// Execute the actual dispatch effect without loading React or a DOM. Its state
// setters/HTTP boundaries are controlled here; rendering is tested separately.
// The chat owner holds dispatch/upload logic; its memoized composer the markup.
const app = ['./ChatWorkspace.tsx', './ChatComposer.tsx']
  .map((file) => readFileSync(new URL(file, import.meta.url), 'utf8')).join('\n')
const anchor = app.indexOf('    dispatchingConversationIdsRef.current.add(conversationId)')
const start = app.lastIndexOf('  useEffect(() => {', anchor)
const end = app.indexOf('  function retryFailedQueuedTurn()', anchor)
assert.ok(start >= 0 && end > start)
const effect = stripTypeScriptTypes(app.slice(start, end), { mode: 'strip' })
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
  new Function(...Object.keys(bindings), effect)(...Object.values(bindings))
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
  const acceptedMessage = { id: 'message-accepted', createdAt: '2026-10-06T00:00:00Z', content: 'request' }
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
  const execute = () => new Function(...Object.keys(bindings), effect)(...Object.values(bindings))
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

test('composer pastes clipboard files through the shared attachment uploader', () => {
  assert.match(app, /onPaste=\{\(event: ClipboardEvent<HTMLTextAreaElement>\) => \{\n\s+const files = Array\.from\(event\.clipboardData\.files\)\n\s+if \(files\.length === 0\) return\n\s+event\.preventDefault\(\)\n\s+void uploadAttachments\(files\)/)
  assert.match(app, /async function uploadAttachments\(files: Iterable<File> \| null\)/)
  assert.match(app, /Up to 6 files, 25 MiB each, 150 MiB total\. Paste files into the message box to attach them\./)
})
