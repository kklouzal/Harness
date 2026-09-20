import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { stripTypeScriptTypes } from 'node:module'
import test from 'node:test'
import { ApiError } from './appApi.ts'
import { createTurnRequest } from './composerSession.ts'
import { dispatchableHead, shouldWaitForTerminalAfterConflict, transitionQueuedTurn, updateQueuedTurn } from './composerQueue.ts'

// Execute the actual dispatch effect without loading React or a DOM. Its state
// setters/HTTP boundaries are controlled here; rendering is tested separately.
const app = readFileSync(new URL('./App.tsx', import.meta.url), 'utf8')
const anchor = app.indexOf('    dispatchingConversationIdsRef.current.add(conversationId)')
const start = app.lastIndexOf('  useEffect(() => {', anchor)
const end = app.indexOf('  function retryFailedQueuedTurn()', anchor)
assert.ok(start >= 0 && end > start)
const effect = stripTypeScriptTypes(app.slice(start, end), { mode: 'strip' })
const flush = () => new Promise<void>((resolve) => setImmediate(resolve))

for (const refreshFails of [false, true]) test(`dispatch guard covers asynchronous conflict recovery (${refreshFails})`, async () => {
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
  if (refreshFails) rejectRecover(new Error('Refresh failed'))
  else recover([])
  await flush()
  assert.deepEqual(guardDuringRecovery, [true])
  assert.equal(guards.size, 0)
  assert.equal(state.conversation[0].phase, 'failed')
})

test('composer pastes clipboard files through the shared attachment uploader', () => {
  assert.match(app, /onPaste=\{\(event: ClipboardEvent<HTMLTextAreaElement>\) => \{\n\s+const files = Array\.from\(event\.clipboardData\.files\)\n\s+if \(files\.length === 0\) return\n\s+event\.preventDefault\(\)\n\s+void uploadAttachments\(files\)/)
  assert.match(app, /async function uploadAttachments\(files: Iterable<File> \| null\)/)
  assert.match(app, /Up to 6 files, 25 MiB each, 150 MiB total\. Paste files into the message box to attach them\./)
})
