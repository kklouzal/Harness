import assert from 'node:assert/strict'
import test from 'node:test'
import type { ToolExecution } from './appTypes.ts'
import {
  acquireRequest,
  decodeAcceptedTurn,
  captureEditRevision,
  latestRequestGuard,
  adjacentConversationIdAfterDelete,
  applyToolCallStart,
  conversationSelectionMatches,
  decodeRunProviderMetrics,
  decodeRunsProviderMetrics,
  decodeSteerRunResponse,
  emptyErrors,
  initialConversationLoad,
  isConversationState,
  isConversationLiveCoverage,
  isConversationInteractiveSessions,
  retainCoveredMembership,
  isToolCallStart,
  reconcileToolCallStarts,
  reconcileToolExecutions,
  retainToolCallStartsForRun,
  reconcileConversationResource,
  releaseRequest,
  relevantError,
  RunProviderMetricsDecodeError,
  setErrorChannel,
  shouldSubmitComposerKey,
  toolBubblePresentation,
  toolGroupPresentation,
  isRecentToolCompletion,
  transitionConversationLoad,
} from './appState.ts'
import { reconcileRuns } from './runStatus.ts'
import { dispatchableHead, transitionQueuedTurn, type QueuedTurn } from './composerQueue.ts'

test('only closed steering acknowledgements can choose a new-turn disposition', () => {
  assert.deepEqual(decodeSteerRunResponse({ disposition: 'steered' }), { disposition: 'steered' })
  assert.deepEqual(decodeSteerRunResponse({ disposition: 'restart' }), { disposition: 'restart' })
  for (const queueRetained of [true, false])
    assert.deepEqual(decodeSteerRunResponse({ disposition: 'restart', queueRetained }, true), { disposition: 'restart', queueRetained })
  for (const queueRetained of [undefined, null, 'yes', 1])
    assert.throws(() => decodeSteerRunResponse({ disposition: 'restart', queueRetained }, true), /did not confirm/)
  // Harness-owned boundary delivery and its next-turn promotion are closed values too.
  assert.deepEqual(decodeSteerRunResponse({ disposition: 'pending' }), { disposition: 'pending' })
  assert.deepEqual(decodeSteerRunResponse({ disposition: 'next_turn', runId: 'r2' }), { disposition: 'next_turn' })
  for (const response of [null, {}, [], { disposition: null }, { disposition: 'queued' }, { disposition: 'Pending' },
    { disposition: true }]) {
    assert.throws(() => decodeSteerRunResponse(response), /disposition is invalid/)
    const request: QueuedTurn = { id: 'original-request', content: 'steer once', phase: 'dispatching', steerRunId: 'original-run' }
    // This is the App failure transition: an unproved 2xx is ambiguous, not
    // a definite run_terminal/transcript_limit rejection that permits sending.
    const retained = transitionQueuedTurn(request, 'failed', undefined, 'Invalid acknowledgement', request.steerRunId)
    assert.equal(retained.id, 'original-request')
    assert.equal(retained.steerRunId, 'original-run')
    assert.equal(dispatchableHead([retained], { activeRun: false, latestRun: null, runs: [] }), null)
  }
})

test('latest-request guards reject stale success, errors and cleanup after mutation refresh', async () => {
  const generation = { current: 0 }
  const effects: string[] = []
  let finishOld!: () => void
  const delayed = new Promise<void>((resolve) => { finishOld = resolve })
  const oldIsCurrent = latestRequestGuard(generation)
  const oldRequest = delayed.then(() => {
    if (oldIsCurrent()) effects.push('old snapshot')
    throw new Error('old failure')
  }).catch(() => {
    if (oldIsCurrent()) effects.push('old error')
  }).finally(() => {
    if (oldIsCurrent()) effects.push('old cleanup')
  })
  generation.current += 1 // Mutation admission invalidates any earlier reads.
  assert.equal(oldIsCurrent(), false)
  const freshIsCurrent = latestRequestGuard(generation)
  if (freshIsCurrent()) effects.push('fresh snapshot')
  finishOld()
  await oldRequest
  assert.deepEqual(effects, ['fresh snapshot'])
  const controller = new AbortController()
  const abortedIsCurrent = latestRequestGuard(generation, controller.signal)
  assert.equal(freshIsCurrent(), false)
  assert.equal(abortedIsCurrent(), true)
  controller.abort()
  assert.equal(abortedIsCurrent(), false)
})

test('an editor retains its loaded revision when background lists refresh', () => {
  const loaded = { id: 'resource', revision: 1, prompt: 'Original' }
  const editing = captureEditRevision(loaded)
  const refreshed = { ...loaded, revision: 2, prompt: 'Changed elsewhere' }
  // Saving the original draft must conflict with the newer stored revision.
  assert.notEqual(editing.revision, refreshed.revision)
  loaded.revision = 3
  assert.equal(editing.revision, 1)
  assert.deepEqual(captureEditRevision(refreshed), { id: 'resource', revision: 2 })
})

test('late tool snapshots cannot resurrect finished work or erase its output', () => {
  const completed = { id: 'tool-a', requestedAt: '2026-09-05T12:00:00Z', status: 'succeeded' as const, stdout: 'done' }
  for (const status of ['pending', 'running'] as const) {
    assert.deepEqual(reconcileToolExecutions([completed], [{ ...completed, status, stdout: '' }]), [completed])
  }
  const running = { ...completed, status: 'running' as const, stdout: '' }
  assert.deepEqual(reconcileToolExecutions([running], [{ ...running, status: 'pending' }]), [running])
  const refreshed = { ...completed, stdout: 'full result' }
  assert.deepEqual(reconcileToolExecutions([completed], [refreshed]), [refreshed])
  assert.deepEqual(reconcileToolExecutions([running], [completed]), [completed])
  const later = { ...completed, id: 'tool-b', requestedAt: '2026-09-05T12:01:00Z' }
  assert.deepEqual(reconcileToolExecutions([later], [completed]), [completed, later])
})

test('live attention invalidates a delayed initial snapshot without suppressing an initial-only load', async () => {
  for (const liveArrivesFirst of [false, true]) {
    const generation = { current: 0 }
    const controller = new AbortController()
    const initialIsCurrent = latestRequestGuard(generation, controller.signal)
    let displayed = 'loading'
    let finishInitial!: () => void
    const initial = new Promise<void>((resolve) => { finishInitial = resolve }).then(() => {
      if (initialIsCurrent()) displayed = 'old pending question'
    })
    if (liveArrivesFirst) {
      generation.current += 1
      displayed = 'question already answered'
    }
    finishInitial()
    await initial
    assert.equal(displayed, liveArrivesFirst ? 'question already answered' : 'old pending question')
    controller.abort()
    assert.equal(initialIsCurrent(), false)
  }
})

test('composer plain Enter submits', () => {
  assert.equal(shouldSubmitComposerKey('Enter', false, false, 13), true)
})

test('composer Shift+Enter preserves newline insertion', () => {
  assert.equal(shouldSubmitComposerKey('Enter', true, false, 13), false)
})

test('composer composition Enter does not submit', () => {
  assert.equal(shouldSubmitComposerKey('Enter', false, true, 13), false)
  assert.equal(shouldSubmitComposerKey('Enter', false, false, 229), false)
})

test('request guard rejects a duplicate submit until the first request releases', () => {
  const empty = new Set<string>()
  const acquired = acquireRequest(empty, 'agent-a')
  assert.notStrictEqual(acquired, empty)
  assert.strictEqual(acquireRequest(acquired, 'agent-a'), acquired)
  assert.equal(acquired.has('agent-a'), true)
  assert.equal(releaseRequest(acquired, 'agent-a').has('agent-a'), false)
})

test('pending SSE snapshot recovers a failed initial REST read and later snapshots still apply', () => {
  const pending = transitionConversationLoad(initialConversationLoad<number>(), {
    type: 'snapshot',
    snapshot: 1,
  })
  assert.equal(pending.snapshotToApply, null)
  assert.deepEqual(pending.state, {
    initialRestPending: true,
    pendingSnapshot: 1,
    restFailed: false,
  })

  const recovered = transitionConversationLoad(pending.state, { type: 'rest-failed' })
  assert.equal(recovered.snapshotToApply, 1)
  assert.deepEqual(recovered.state, {
    initialRestPending: false,
    pendingSnapshot: null,
    restFailed: true,
  })

  const later = transitionConversationLoad(recovered.state, { type: 'snapshot', snapshot: 2 })
  assert.equal(later.snapshotToApply, 2)
  assert.equal(later.state.restFailed, true)
})

test('successful agent load does not clear a bootstrap identity error', () => {
  let errors = setErrorChannel(emptyErrors(), 'bootstrap', {
    message: 'Current user is unavailable.',
  })
  errors = setErrorChannel(errors, 'conversation', null)
  assert.equal(errors.bootstrap?.message, 'Current user is unavailable.')
})

test('unrelated mutation success does not clear a conversation stream error', () => {
  let errors = setErrorChannel(emptyErrors(), 'conversation', {
    message: 'Live updates are unavailable.',
  })
  errors = setErrorChannel(errors, 'mutation', null)
  assert.equal(errors.conversation?.message, 'Live updates are unavailable.')
})

test('a late success clears its own conversation’s error, not one another conversation reported meanwhile', () => {
  const reported = (conversationId: string) => setErrorChannel(emptyErrors(), 'mutation', { message: 'Refused.', scope: { conversationId } })
  // Steering finished in A after the person went on to B and was refused something there.
  assert.equal(setErrorChannel(reported('b'), 'mutation', null, { conversationId: 'a' }).mutation?.message, 'Refused.')
  assert.equal(setErrorChannel(reported('a'), 'mutation', null, { conversationId: 'a' }).mutation, null)
  // A clear without a scope (a new action begins) and an error that names no conversation go as before.
  assert.equal(setErrorChannel(reported('b'), 'mutation', null).mutation, null)
  const unscoped = setErrorChannel(emptyErrors(), 'mutation', { message: 'Not created.' })
  assert.equal(setErrorChannel(unscoped, 'mutation', null, { conversationId: 'a' }).mutation, null)
})

test('save and delete share one same-resource mutation guard', () => {
  const agentMutation = acquireRequest(new Set<string>(), 'agent-a')
  const conversationMutation = acquireRequest(new Set<string>(), 'conversation-a')
  assert.strictEqual(acquireRequest(agentMutation, 'agent-a'), agentMutation)
  assert.strictEqual(acquireRequest(conversationMutation, 'conversation-a'), conversationMutation)
})

const listed = (...ids: string[]) => ids.map((id) => ({ id, projectId: id.startsWith('coding') ? 'project' : null }))

test('post-delete selection prefers the following displayed conversation', () => {
  const conversations = listed('first', 'target', 'following', 'last')
  assert.equal(adjacentConversationIdAfterDelete(conversations, 'target'), 'following')
  assert.equal(adjacentConversationIdAfterDelete(conversations, 'first'), 'target')
})

test('post-delete selection falls back to preceding only when no following item remains', () => {
  assert.equal(adjacentConversationIdAfterDelete(listed('first', 'middle', 'last'), 'last'), 'middle')
  assert.equal(adjacentConversationIdAfterDelete(listed('only'), 'only'), null)
  assert.equal(adjacentConversationIdAfterDelete(listed('preserve'), 'missing'), null)
})

test('post-delete selection stays within the deleted conversation’s Chat page mode', () => {
  // The Conversation rail skips coding conversations; deleting a coding conversation shows Coding's empty state.
  assert.equal(adjacentConversationIdAfterDelete(listed('target', 'coding-next', 'following'), 'target'), 'following')
  assert.equal(adjacentConversationIdAfterDelete(listed('previous', 'target', 'coding-next'), 'target'), 'previous')
  assert.equal(adjacentConversationIdAfterDelete(listed('target', 'coding-only'), 'target'), null)
  assert.equal(adjacentConversationIdAfterDelete(listed('plain', 'coding-target', 'coding-next'), 'coding-target'), null)
})

test('resource-scoped mutation error is hidden after switching while bootstrap remains', () => {
  const mutation = { message: 'Rename failed.', scope: { conversationId: 'conversation-a' } }
  const bootstrap = { message: 'Provider status unavailable.' }
  assert.equal(relevantError(mutation, 'agent-a', 'conversation-a'), 'Rename failed.')
  assert.equal(relevantError(mutation, 'agent-a', 'conversation-b'), null)
  assert.equal(relevantError(bootstrap, 'agent-b', 'conversation-b'), 'Provider status unavailable.')
})

const representativeConversationState = () => ({
  conversationId: 'conversation-a',
  agentId: 'agent-a',
  messages: [{
    id: 'message-a',
    conversationId: 'conversation-a',
    runId: 'run-a',
    runSequence: 0,
    role: 'assistant',
    content: 'Done.',
    createdAt: '2026-01-01T00:00:00Z',
  }],
  reasoningMessages: [],
  runs: [{
    id: 'run-a',
    ownerUserId: 'owner-a',
    conversationId: 'conversation-a',
    status: 'succeeded',
    createdAt: '2026-01-01T00:00:00Z',
    startedAt: '2026-01-01T00:00:01Z',
    completedAt: '2026-01-01T00:00:02Z',
    error: null,
    promptTokens: 10,
    completionTokens: 2,
    totalTokens: 12,
    cachedPromptTokens: 4,
    cacheWritePromptTokens: 2,
    providerMetrics: null,
    providerId: 'provider-a',
    providerName: 'Provider A',
    providerModel: 'model-a',
    providerReasoningEffort: 'high',
  }],
  toolExecutions: [{
    id: 'tool-a',
    ownerUserId: 'owner-a',
    agentId: 'agent-a',
    conversationId: 'conversation-a',
    runId: 'run-a',
    sequence: 0,
    runSequence: 1,
    providerCallId: 'call-a',
    providerTurnId: 'turn-a',
    providerToolName: 'exec',
    command: 'printf ok',
    status: 'succeeded',
    stdout: 'ok',
    stderr: '',
    error: null,
    exitCode: 0,
    requestedAt: '2026-01-01T00:00:01Z',
    startedAt: '2026-01-01T00:00:01Z',
    completedAt: '2026-01-01T00:00:02Z',
    question: null as ToolExecution['question'],
  }],
  execJobs: [{
    id: 'job-a',
    command: 'sleep 1',
    status: 'running',
    createdAt: '2026-01-01T00:00:01Z',
    startedAt: '2026-01-01T00:00:01Z',
    completedAt: null,
    exitCode: null,
    error: null,
    stdoutBytes: 3,
    stderrBytes: 0,
    stdoutPath: '/tmp/job-a.stdout',
    stderrPath: '/tmp/job-a.stderr',
  }],
  interactiveSessions: [],
  compactions: [],
  goalLedger: null,
})

test('REST run telemetry decoding preserves null, missing, and legacy metrics without changing DTOs', () => {
  const run = representativeConversationState().runs[0]
  assert.equal(decodeRunProviderMetrics(run), run)
  const { providerMetrics, ...legacy } = run
  assert.equal(providerMetrics, null)
  assert.equal(decodeRunProviderMetrics(legacy), legacy)
  assert.equal('providerMetrics' in decodeRunProviderMetrics(legacy), false)
  const reported = { ...run, providerMetrics: {
    inputTokens: 100, cachedInputTokens: 20, outputTokens: 40,
    timeToFirstTokenMilliseconds: 10, queueTimeMilliseconds: null,
    inputProcessingMilliseconds: 400, generationMilliseconds: 2000,
    meanInterTokenLatencyMilliseconds: null, inputTokensPerSecond: null,
    outputTokensPerSecond: 19, overallOutputTokensPerSecond: null,
  } }
  assert.equal(decodeRunProviderMetrics(reported), reported)
  const rows = [run, legacy, reported]
  assert.equal(decodeRunsProviderMetrics(rows), rows)
  assert.equal(isConversationState({ ...representativeConversationState(), runs: [legacy] }, 'conversation-a'), true)
})

test('REST run telemetry decoding rejects malformed same-call rates and present invalid metrics', () => {
  const run = representativeConversationState().runs[0]
  const reported = {
    inputTokens: 100, cachedInputTokens: 20, outputTokens: 40,
    timeToFirstTokenMilliseconds: null, queueTimeMilliseconds: null,
    inputProcessingMilliseconds: 400, generationMilliseconds: 2000,
    meanInterTokenLatencyMilliseconds: null, inputTokensPerSecond: null,
    outputTokensPerSecond: null, overallOutputTokensPerSecond: null,
    derivedInputTokensPerSecond: 200, derivedOutputTokensPerSecond: 20,
  }
  assert.doesNotThrow(() => decodeRunProviderMetrics({ ...run, providerMetrics: reported }))
  for (const invalid of [undefined, {}, { ...reported, derivedInputTokensPerSecond: 999 },
    { ...reported, derivedOutputTokensPerSecond: 999 }, { ...reported, clientTimeToFirstTokenMilliseconds: undefined }]) {
    const malformed = { ...run, providerMetrics: invalid }
    assert.throws(() => decodeRunProviderMetrics(malformed), RunProviderMetricsDecodeError)
    assert.throws(() => decodeRunsProviderMetrics([run, malformed]), RunProviderMetricsDecodeError)
  }
  assert.throws(() => decodeRunsProviderMetrics(null), RunProviderMetricsDecodeError)
  assert.throws(() => decodeRunProviderMetrics(null), RunProviderMetricsDecodeError)
})

const withMessage = (field: string, value: unknown) => {
  const state = representativeConversationState()
  return { ...state, messages: [{ ...state.messages[0], [field]: value }] }
}
const withRun = (field: string, value: unknown) => {
  const state = representativeConversationState()
  return { ...state, runs: [{ ...state.runs[0], [field]: value }] }
}
const withTool = (field: string, value: unknown) => {
  const state = representativeConversationState()
  return { ...state, toolExecutions: [{ ...state.toolExecutions[0], [field]: value }] }
}
const withExecJob = (field: string, value: unknown) => {
  const state = representativeConversationState()
  return { ...state, execJobs: [{ ...state.execJobs[0], [field]: value }] }
}

test('conversation-state validation accepts a complete representative payload', () => {
  assert.equal(isConversationState(representativeConversationState(), 'conversation-a'), true)
})

test('persistent goal projection accepts empty state and rejects duplicate identities or cycles', () => {
  const id = (n: number) => `10000000-0000-0000-0000-${n.toString().padStart(12, '0')}`
  const base = {
    updateId: 'update', attemptRevision: 1, status: 'succeeded', isolated: false,
    attemptSourceMessageId: 'message', attemptSourceCreatedAt: '2026-01-01T00:00:00Z',
    error: null, startedAt: '2026-01-01T00:00:01Z', completedAt: '2026-01-01T00:00:02Z',
    providerName: null, providerModel: null, revision: 1,
    processedThroughMessageId: 'message', processedThroughCreatedAt: '2026-01-01T00:00:00Z',
    catchUpPending: false, failureHeld: false,
  }
  const accepts = (ledger: unknown) => isConversationState({ ...representativeConversationState(),
    goalLedger: { ...base, ledger } }, 'conversation-a')
  const empty = { version: 3, scopeId: id(1), focus: 'No pending goals', goals: [] }
  assert.equal(accepts(empty), true)
  const goals = Array.from({ length: 128 }, (_, i) => ({
    id: id(i + 2), outcome: `Goal ${i}`, state: 'paused', details: [],
  }))
  assert.equal(accepts({ ...empty, goals }), true)
  // Token-admitted projections can exceed the old 48 KiB JSON bound.
  assert.equal(accepts({ ...empty, goals: goals.map(goal => ({ ...goal, outcome: 'x'.repeat(500) })) }), true)
  assert.equal(accepts({ ...empty, goals: goals.map(goal => ({ ...goal, outcome: 'x'.repeat(9000) })) }), false)
  assert.equal(accepts({ ...empty, goals: [...goals, { ...goals[0], id: id(999) }] }), false)
  assert.equal(accepts({ ...empty, goals: [goals[0], goals[0]] }), false)
  assert.equal(accepts({ ...empty, goals: [
    { ...goals[0], parentId: goals[1]!.id }, { ...goals[1], parentId: goals[0]!.id },
  ] }), false)
  assert.equal(accepts({ ...empty, scopeId: 'unvalidated-scope' }), false)
  assert.equal(accepts({ ...empty, version: 99 }), false)
})

test('conversation-state validation accepts a complete sparse goal ledger', () => {
  const state = { ...representativeConversationState(), goalLedger: {
    updateId: 'ledger-update-a',
    attemptRevision: 4,
    status: 'succeeded',
    isolated: false,
    attemptSourceMessageId: 'message-a',
    attemptSourceCreatedAt: '2026-01-01T00:00:00Z',
    error: null,
    startedAt: '2026-01-01T00:00:01Z',
    completedAt: '2026-01-01T00:00:02Z',
    providerName: 'Observer',
    providerModel: 'gemma',
    revision: 4,
    processedThroughMessageId: 'message-a',
    processedThroughCreatedAt: '2026-01-01T00:00:00Z',
    catchUpPending: false,
    failureHeld: false,
    ledger: {
      focus: 'Finish the feature',
      goals: [{
        outcome: 'Ship it', state: 'active',
        details: [{ kind: 'constraint', text: 'Keep it simple' }],
      }],
    },
  } }
  assert.equal(isConversationState(state, 'conversation-a'), true)
  for (const field of ['focus', 'outcome', 'detail'] as const) {
    const withText = (text: string) => ({
      ...state,
      goalLedger: { ...state.goalLedger, ledger: {
        focus: field === 'focus' ? text : 'Continue work',
        goals: [{
          outcome: field === 'outcome' ? text : 'Complete task', state: 'active',
          details: [{ kind: 'constraint', text: field === 'detail' ? text : 'Keep it simple' }],
        }],
      } },
    })
    assert.equal(isConversationState(withText('🚀'.repeat(251)), 'conversation-a'), true, field)
    assert.equal(isConversationState(withText('a'.repeat(501)), 'conversation-a'), false, field)
  }
  const expandedGoals = Array.from({ length: 32 }, (_, index) => ({
    outcome: `Goal ${index + 1}`, state: 'paused', details: [],
  }))
  const expanded = {
    ...state,
    goalLedger: { ...state.goalLedger, ledger: { focus: 'Keep pending work', goals: expandedGoals } },
  }
  assert.equal(isConversationState(expanded, 'conversation-a'), true)
  assert.equal(isConversationState({
    ...expanded,
    goalLedger: { ...expanded.goalLedger, ledger: {
      ...expanded.goalLedger.ledger,
      goals: [...expandedGoals, { outcome: 'One too many', state: 'paused', details: [] }],
    } },
  }, 'conversation-a'), false)
})

test('conversation-state validation rejects empty or contradictory goal ledgers', () => {
  const state = representativeConversationState()
  const goalLedger = {
    updateId: 'ledger-update-a', attemptRevision: 1, status: 'succeeded', isolated: false,
    attemptSourceMessageId: 'message-a',
    attemptSourceCreatedAt: '2026-01-01T00:00:00Z', error: null,
    startedAt: '2026-01-01T00:00:01Z', completedAt: '2026-01-01T00:00:02Z',
    providerName: 'Observer', providerModel: 'gemma', revision: 1,
    processedThroughMessageId: 'message-a',
    processedThroughCreatedAt: '2026-01-01T00:00:00Z',
    catchUpPending: false,
    failureHeld: false,
    ledger: { focus: 'Focus', goals: [] },
  }
  assert.equal(isConversationState({ ...state, goalLedger }, 'conversation-a'), false)
  assert.equal(isConversationState({
    ...state,
    goalLedger: { ...goalLedger, status: 'failed', error: 'failed' },
  }, 'conversation-a'), false)
})

test('conversation-state validation accepts a bounded run-scoped interactive session', () => {
  const state = representativeConversationState()
  state.runs[0].status = 'running'
  state.runs[0].completedAt = null
  state.interactiveSessions = [{
    sessionId: 'session-a',
    agentId: 'agent-a',
    runId: 'run-a',
    command: 'python3',
    status: 'running',
    exitCode: null,
    outputBytes: 128,
    rows: 24,
    columns: 80,
    startedAt: '2026-01-01T00:00:01Z',
    completedAt: null,
    error: null,
  }, {
    sessionId: 'session-b',
    agentId: 'agent-a',
    runId: 'run-a',
    command: 'bash',
    status: 'running',
    exitCode: null,
    outputBytes: 64,
    rows: 40,
    columns: 120,
    startedAt: '2026-01-01T00:00:02Z',
    completedAt: null,
    error: null,
  }]
  assert.equal(isConversationState(state, 'conversation-a'), true)
  assert.equal(isConversationState({
    ...state,
    interactiveSessions: [{ ...state.interactiveSessions[0], agentId: 'other-agent' }],
  }, 'conversation-a'), false)
  assert.equal(isConversationState({
    ...state,
    interactiveSessions: [{ ...state.interactiveSessions[0], outputBytes: 1_048_577 }],
  }, 'conversation-a'), false)
})

test('conversation-state validation accepts coherent pending and completed compactions', () => {
  const state = representativeConversationState()
  state.compactions = [{
    id: 'compaction-a',
    conversationId: 'conversation-a',
    parentCompactionId: null,
    triggerRunId: 'run-a',
    status: 'succeeded',
    cutoffKind: 'run',
    cutoffSourceId: 'run-a',
    sourceUnitCount: 2,
    sourceUsage: 8_000,
    outputUsage: 500,
    contextUsageBefore: 10_000,
    contextUsageAfter: 2_500,
    contextUsageMaximum: 12_000,
    contextUsageUnit: 'tokens',
    archiveContent: 'Durable archive',
    recentContent: 'Durable recent summary',
    error: null,
    createdAt: '2026-01-01T00:00:01Z',
    completedAt: '2026-01-01T00:00:02Z',
    providerName: 'Provider A',
    providerModel: 'model-a',
    active: true,
  }]
  assert.equal(isConversationState(state, 'conversation-a'), true)
  state.compactions[0] = { ...state.compactions[0], cutoffKind: 'provider_turn', cutoffSourceId: 'turn-a' }
  assert.equal(isConversationState(state, 'conversation-a'), true)

  state.compactions[0] = {
    ...state.compactions[0],
    status: 'pending',
    outputUsage: null,
    contextUsageAfter: null,
    archiveContent: null,
    recentContent: null,
    completedAt: null,
    active: false,
  }
  assert.equal(isConversationState(state, 'conversation-a'), true)

  state.compactions[0] = {
    ...state.compactions[0],
    status: 'succeeded',
    outputUsage: 500,
    contextUsageAfter: 2_500,
    contextUsageMaximum: 1_048_576,
    contextUsageUnit: 'utf8_bytes',
    archiveContent: 'Durable archive',
    recentContent: 'Durable recent summary',
    completedAt: '2026-01-01T00:00:02Z',
    active: true,
  }
  assert.equal(isConversationState(state, 'conversation-a'), true)
})

test('conversation-state validation rejects contradictory compaction lifecycle state', () => {
  const state = representativeConversationState()
  state.compactions = [{
    id: 'compaction-a', conversationId: 'conversation-a', parentCompactionId: null,
    triggerRunId: 'run-a', status: 'pending', cutoffKind: 'run', cutoffSourceId: 'run-a',
    sourceUnitCount: 1, sourceUsage: 10, outputUsage: null,
    contextUsageBefore: 10, contextUsageAfter: null, contextUsageMaximum: 100,
    contextUsageUnit: 'tokens',
    archiveContent: 'impossible pending summary', recentContent: null, error: null,
    createdAt: '2026-01-01T00:00:01Z', completedAt: null,
    providerName: 'Provider A', providerModel: 'model-a', active: false,
  }]
  assert.equal(isConversationState(state, 'conversation-a'), false)

  state.compactions[0] = {
    ...state.compactions[0],
    status: 'succeeded',
    outputUsage: 1,
    contextUsageAfter: 10,
    archiveContent: '',
    recentContent: 'summary',
    completedAt: '2026-01-01T00:00:02Z',
    active: true,
  }
  assert.equal(isConversationState(state, 'conversation-a'), false)
})

test('conversation-state validation rejects malformed exec job metadata', () => {
  assert.equal(isConversationState(withExecJob('status', 'unknown'), 'conversation-a'), false)
  assert.equal(isConversationState(withExecJob('stdoutBytes', -1), 'conversation-a'), false)
  assert.equal(isConversationState(withExecJob('createdAt', 'not-a-timestamp'), 'conversation-a'), false)
})

test('conversation-state validates optional scheduler and maintenance contracts without requiring them on legacy snapshots', () => {
  const state = representativeConversationState()
  const scheduling = { lane: 'finite', state: 'dispatched', started: true, serviceReady: null,
    readiness: 'application_check_required', waitingReason: null, leaseHeld: true, settlement: 'pending',
    capacity: { finiteRunning: 1, finiteLimit: 2, serviceRunning: 0, serviceLimit: 2, serviceOutstanding: 0,
      queued: 0, queuedLimit: 64, ownerOutstanding: 1, ownerLimit: 16,
      finiteOccupied: 1, serviceOccupied: 0, finiteQuarantined: 0, serviceQuarantined: 0 } }
  const maintenanceFailures = [{ executionScopeId: 'scope-a', kind: 'conversation', state: 'failed', phase: 'measurement',
    providerId: null, providerName: null, providerModel: null, diagnostic: 'Native count rejected.', failureCount: 18,
    firstFailedAt: '2026-01-01T00:00:01Z', lastFailedAt: '2026-01-01T00:00:02Z', resolvedAt: null }]
  const expanded = { ...state, execJobs: [{ ...state.execJobs[0], scheduling }], maintenanceFailures }
  assert.equal(isConversationState(state, 'conversation-a'), true)
  assert.equal(isConversationState(expanded, 'conversation-a'), true)
  assert.equal(isConversationState({ ...expanded, execJobs: [{ ...expanded.execJobs[0],
    scheduling: { ...scheduling, serviceReady: true } }] }, 'conversation-a'), false)
  assert.equal(isConversationState({ ...expanded, maintenanceFailures: maintenanceFailures.map(row => ({ ...row, failureCount: -1 })) }, 'conversation-a'), false)
  assert.equal(isConversationState({ ...expanded, maintenanceFailures: [...maintenanceFailures, ...maintenanceFailures] }, 'conversation-a'), false)
})

test('conversation-state validation accepts tool executions from prior included runs', () => {
  const state = representativeConversationState()
  state.runs.unshift({ ...state.runs[0], id: 'run-older', createdAt: '2025-12-31T23:59:00Z' })
  state.toolExecutions.unshift({ ...state.toolExecutions[0], id: 'tool-older', runId: 'run-older' })
  assert.equal(isConversationState(state, 'conversation-a'), true)
})

test('conversation-state validation accepts a pending tool with a request time but no start time', () => {
  const state = representativeConversationState()
  state.toolExecutions[0] = {
    ...state.toolExecutions[0],
    status: 'pending',
    exitCode: null,
    requestedAt: '2026-01-01T00:00:01Z',
    startedAt: null,
    completedAt: null,
  }

  assert.equal(isConversationState(state, 'conversation-a'), true)
})

test('conversation-state validation accepts a bounded provider-neutral user question', () => {
  const state = representativeConversationState()
  state.toolExecutions[0].providerToolName = 'ask_user'
  state.toolExecutions[0].question = {
    id: 'question-a',
    prompt: 'Where should this deploy?',
    choices: [
      { id: '1', label: 'Staging', description: 'Deploy for verification.' },
      { id: '2', label: 'Production', description: null },
    ],
    allowMultiple: false,
    allowCustomResponse: true,
  }
  assert.equal(isConversationState(state, 'conversation-a'), true)

  state.toolExecutions[0].question.choices[1] = {
    ...state.toolExecutions[0].question.choices[1], id: '1',
  }
  assert.equal(isConversationState(state, 'conversation-a'), false)
})

test('a pending-question receipt decodes the conversation\'s current question, whichever it is', async () => {
  const { decodePendingQuestionReceipt } = await import('./appState.ts')
  const state = representativeConversationState()
  const row = { ...state.toolExecutions[0], providerToolName: 'ask_user', status: 'succeeded', exitCode: 0, question: {
    id: 'question-a', prompt: 'Deploy?', choices: [{ id: '1', label: 'Yes', description: null }, { id: '2', label: 'No', description: null }],
    allowMultiple: false, allowCustomResponse: false } }
  assert.equal(decodePendingQuestionReceipt({ question: null }, 'conversation-a'), null)
  // A newer question than the attention page named is still a valid receipt; the caller shows nothing for it.
  assert.deepEqual(decodePendingQuestionReceipt({ question: row }, 'conversation-a'), row)
  for (const value of [{}, { question: row, extra: true }, { question: { ...row, question: null } },
    { question: { ...row, rewound: true } }, { question: { ...row, status: 'done' } }])
    assert.throws(() => decodePendingQuestionReceipt(value, 'conversation-a'), /pending question receipt returned an invalid response/)
  assert.throws(() => decodePendingQuestionReceipt({ question: row }, 'conversation-b'), /invalid response/)
})

test('conversation-state validation rejects malformed user-question controls', () => {
  const question = {
    id: 'question-a', prompt: 'Choose.',
    choices: [
      { id: '1', label: 'One', description: null },
      { id: '2', label: 'Two', description: null },
    ],
    allowMultiple: false, allowCustomResponse: false,
  }
  assert.equal(isConversationState(withTool('question', { ...question, prompt: ' Choose. ' }), 'conversation-a'), false)
  assert.equal(isConversationState(withTool('question', { ...question, id: ' question-a' }), 'conversation-a'), false)
  assert.equal(isConversationState(withTool('question', { ...question, choices: question.choices.slice(0, 1) }), 'conversation-a'), false)
  assert.equal(isConversationState(withTool('question', { ...question, allowMultiple: 'yes' }), 'conversation-a'), false)
  const incoherent = representativeConversationState()
  incoherent.toolExecutions[0].question = question
  assert.equal(isConversationState(incoherent, 'conversation-a'), false)
})

test('tool bubble presentation retains provider-neutral names across durable lifecycle states', () => {
  assert.deepEqual(toolBubblePresentation({
    status: 'pending', exitCode: null, providerToolName: 'file_read', command: 'notes.md',
  }), {
    ariaLabel: 'file_read tool pending',
    open: true,
    phaseNote: 'Arguments received; waiting for Harness to start this tool.',
    summary: 'file_read · queued · notes.md',
  })
  assert.deepEqual(toolBubblePresentation({
    status: 'running', exitCode: null, providerToolName: 'exec', command: 'pwd',
  }), {
    ariaLabel: 'exec tool running',
    open: true,
    phaseNote: 'Executing in Harness now…',
    summary: 'exec · executing · pwd',
  })
  assert.deepEqual(toolBubblePresentation({
    status: 'succeeded', exitCode: 0, providerToolName: 'playwright_page', command: 'playwright find',
  }), {
    ariaLabel: 'browser tool succeeded',
    open: false,
    phaseNote: null,
    summary: 'browser · succeeded · exit 0 · playwright find',
  })
  for (const providerToolName of ['playwright_act', 'playwright_inspect'])
    assert.equal(toolBubblePresentation({
      status: 'succeeded', exitCode: 0, providerToolName, command: 'playwright click',
    }).ariaLabel, 'browser tool succeeded')
  assert.deepEqual(toolBubblePresentation({
    status: 'failed', exitCode: 7, providerToolName: null, command: 'exit 7',
  }), {
    ariaLabel: 'exec tool failed',
    open: true,
    phaseNote: null,
    summary: 'exec · failed · exit 7 · exit 7',
  })
  assert.deepEqual(toolBubblePresentation({
    status: 'timed_out', exitCode: null, providerToolName: 'exec_interactive', command: 'exec_interactive',
  }), {
    ariaLabel: 'interactive terminal tool timed out',
    open: true,
    phaseNote: null,
    summary: 'interactive terminal · timed out',
  })
})

test('recent tool completions open on arrival without expanding historical successes', () => {
  const now = Date.parse('2026-01-01T00:01:00Z')
  assert.equal(isRecentToolCompletion('2026-01-01T00:00:45Z', now), true)
  assert.equal(isRecentToolCompletion('2026-01-01T00:00:20Z', now), false)
  assert.equal(isRecentToolCompletion('invalid', now), false)
  assert.equal(isRecentToolCompletion(null, now), false)
})

test('tool group presentation describes processing and terminal outcomes', () => {
  assert.deepEqual(toolGroupPresentation([
    { status: 'running' }, { status: 'pending' },
  ]), {
    ariaLabel: 'Processing 2 tool requests',
    hasErrors: false,
    processing: true,
    summary: 'Processing 2 tool requests…',
  })
  assert.equal(
    toolGroupPresentation([{ status: 'succeeded' }]).summary,
    '1 tool request completed',
  )
  assert.deepEqual(toolGroupPresentation([
    { status: 'succeeded' }, { status: 'execution_failed' },
  ]), {
    ariaLabel: '2 tool requests completed with errors',
    hasErrors: true,
    processing: false,
    summary: '2 tool requests completed with errors',
  })
})

test('tool-call start events validate, deduplicate, and remain in provider order', () => {
  const second = {
    conversationId: 'conversation-a', runId: 'run-a', sequence: 2,
    providerCallId: 'call-b', name: 'file_read',
  }
  const first = {
    conversationId: 'conversation-a', runId: 'run-a', sequence: 1,
    providerCallId: 'call-a', name: 'exec',
  }
  assert.equal(isToolCallStart(first, 'conversation-a'), true)
  assert.equal(isToolCallStart({ ...first, sequence: 0 }, 'conversation-a'), false)
  assert.equal(isToolCallStart({ ...first, sequence: 1.5 }, 'conversation-a'), false)
  assert.equal(isToolCallStart({ ...first, name: '' }, 'conversation-a'), false)

  let starts = applyToolCallStart([], second)
  starts = applyToolCallStart(starts, first)
  const deduplicated = applyToolCallStart(starts, { ...first, name: 'ignored duplicate' })
  assert.strictEqual(deduplicated, starts)
  assert.deepEqual(starts.map((item) => item.providerCallId), ['call-a', 'call-b'])
})

test('durable tool state replaces its provisional bubble and terminal runs clear stale starts', () => {
  const starts = [{
    conversationId: 'conversation-a', runId: 'run-a', sequence: 1,
    providerCallId: 'call-a', name: 'exec',
  }, {
    conversationId: 'conversation-a', runId: 'run-a', sequence: 2,
    providerCallId: 'call-b', name: 'file_read',
  }]
  assert.deepEqual(reconcileToolCallStarts(
    starts,
    [{ runId: 'run-a', providerCallId: 'call-a' }],
    [{ id: 'run-a', status: 'running' }],
  ).map((item) => item.providerCallId), ['call-b'])
  assert.deepEqual(reconcileToolCallStarts(
    starts,
    [],
    [{ id: 'run-a', status: 'succeeded' }],
  ), [])
})

test('a fast tool start survives the later creation response for its run only', () => {
  const starts = [{
    conversationId: 'conversation-a', runId: 'run-new', sequence: 1,
    providerCallId: 'call-new', name: 'file_read',
  }, {
    conversationId: 'conversation-a', runId: 'run-stale', sequence: 1,
    providerCallId: 'call-stale', name: 'exec',
  }]
  assert.deepEqual(
    retainToolCallStartsForRun(starts, 'run-new'),
    [starts[0]],
  )
})

test('conversation-state validation rejects malformed rendered message fields', () => {
  assert.equal(isConversationState(withMessage('content', { text: 'unsafe' }), 'conversation-a'), false)
  assert.equal(isConversationState(withMessage('role', ['assistant']), 'conversation-a'), false)
  assert.equal(isConversationState(withMessage('role', 'system'), 'conversation-a'), false)
  assert.equal(isConversationState(withMessage('runId', 42), 'conversation-a'), false)
  assert.equal(isConversationState(withMessage('runSequence', -1), 'conversation-a'), false)
})

test('conversation-state validation accepts bounded media metadata and rejects unsafe shapes', () => {
  const attachment = {
    id: 'attachment-a', fileName: 'photo.png', kind: 'image', mediaType: 'image/png',
    previewable: true, byteLength: 12, sha256: 'a'.repeat(64),
    workspacePath: 'inbox/attachment-a/photo.png', createdAt: '2026-01-01T00:00:00Z',
  }
  assert.equal(isConversationState(
    withMessage('attachments', [attachment]), 'conversation-a'), true)
  assert.equal(isConversationState(
    withMessage('attachments', [{ ...attachment, kind: 'executable' }]), 'conversation-a'), false)
  assert.equal(isConversationState(
    withMessage('attachments', [{ ...attachment, previewable: 'yes' }]), 'conversation-a'), false)
  assert.equal(isConversationState(
    withMessage('attachments', [{ ...attachment, sha256: 'not-a-hash' }]), 'conversation-a'), false)
})

test('conversation-state validation rejects malformed run status and error fields', () => {
  assert.equal(isConversationState(withRun('status', 'unknown'), 'conversation-a'), false)
  assert.equal(isConversationState(withRun('status', { value: 'running' }), 'conversation-a'), false)
  assert.equal(isConversationState(withRun('error', ['failure']), 'conversation-a'), false)
  assert.equal(isConversationState(withRun('providerModel', null), 'conversation-a'), false)
  assert.equal(isConversationState(withRun('providerReasoningEffort', ['high']), 'conversation-a'), false)
  assert.equal(isConversationState(withRun('providerMetrics', {}), 'conversation-a'), false)
  assert.equal(isConversationState(withRun('cacheWritePromptTokens', -1), 'conversation-a'), false)
  assert.equal(isConversationState(withRun('cacheWritePromptTokens', 11), 'conversation-a'), false)
  assert.equal(isConversationState(withRun('cacheWritePromptTokens', '2'), 'conversation-a'), false)
  assert.equal(isConversationState(withRun('providerMetrics', {
    inputTokens: null,
    cachedInputTokens: 1,
    outputTokens: null,
    timeToFirstTokenMilliseconds: null,
    queueTimeMilliseconds: null,
    inputProcessingMilliseconds: null,
    generationMilliseconds: null,
    meanInterTokenLatencyMilliseconds: null,
    inputTokensPerSecond: null,
    outputTokensPerSecond: null,
    overallOutputTokensPerSecond: null,
  }), 'conversation-a'), false)
})

test('conversation-state validation rejects malformed rendered tool fields', () => {
  assert.equal(isConversationState(withTool('runSequence', -1), 'conversation-a'), false)
  assert.equal(isConversationState(withTool('providerTurnId', ''), 'conversation-a'), false)
  assert.equal(isConversationState(withTool('providerTurnId', 42), 'conversation-a'), false)
  assert.equal(isConversationState(withTool('providerToolName', ''), 'conversation-a'), false)
  assert.equal(isConversationState(withTool('providerToolName', { value: 'exec' }), 'conversation-a'), false)
  assert.equal(isConversationState(withTool('requestedAt', undefined), 'conversation-a'), false)
  assert.equal(isConversationState(withTool('requestedAt', 'not-a-date'), 'conversation-a'), false)
  assert.equal(isConversationState(withTool('startedAt', 42), 'conversation-a'), false)
  for (const field of ['command', 'stdout', 'stderr', 'error']) {
    assert.equal(isConversationState(withTool(field, { value: 'unsafe' }), 'conversation-a'), false)
  }
})

test('conversation-state validation rejects broken ownership and resource linkage', () => {
  assert.equal(isConversationState(withMessage('conversationId', 'conversation-b'), 'conversation-a'), false)
  assert.equal(isConversationState(withRun('conversationId', 'conversation-b'), 'conversation-a'), false)
  assert.equal(isConversationState(withTool('runId', 'run-b'), 'conversation-a'), false)
  assert.equal(isConversationState(withTool('ownerUserId', 'owner-b'), 'conversation-a'), false)

  const mixedOwners = representativeConversationState()
  mixedOwners.runs.push({ ...mixedOwners.runs[0], id: 'run-b', ownerUserId: 'owner-b' })
  assert.equal(isConversationState(mixedOwners, 'conversation-a'), false)
})

test('rename result reconciles A after A to B to A without applying stale edit effects', () => {
  const conversations = [
    { id: 'conversation-a', ownerUserId: 'owner-a', agentId: 'agent-a', title: 'A' },
    { id: 'conversation-b', ownerUserId: 'owner-a', agentId: 'agent-a', title: 'B' },
  ]
  const request = { agentId: 'agent-a', conversationId: 'conversation-a', version: 1 }
  const afterReturnToA = { agentId: 'agent-a', conversationId: 'conversation-a', version: 3 }
  const updated = { ...conversations[0], title: 'Renamed A' }

  assert.deepEqual(
    reconcileConversationResource(conversations, updated, 'agent-a')
      .find((conversation) => conversation.id === 'conversation-a'),
    updated,
  )
  assert.equal(conversationSelectionMatches(request, afterReturnToA), false)
  assert.equal(conversationSelectionMatches(request, {
    agentId: 'agent-a',
    conversationId: 'conversation-b',
    version: 2,
  }), false)
})


test('successful exec receipts describe process completion without certifying tests', () => {
  const result = toolBubblePresentation({ status: 'succeeded', exitCode: 0, providerToolName: 'exec', command: 'false; echo OK' })
  assert.match(result.phaseNote!, /Check command or background-job results and test assertions/)
  assert.match(result.summary, /exit 0/)
  assert.equal(result.open, false)
})

test('interactive receipts show an exit code only when the process reports one', () => {
  for (const exitCode of [null, 0, 143]) {
    const result = toolBubblePresentation({ status: 'succeeded', exitCode, providerToolName: 'exec_interactive', command: null })
    if (exitCode === null) assert.doesNotMatch(result.summary, /exit /)
    else assert.ok(result.summary.includes(`exit ${exitCode}`))
  }
})


test('queued background exec success does not claim the command exited', () => {
  const result = toolBubblePresentation({ status: 'succeeded', exitCode: 0, providerToolName: 'exec', command: 'python3 -m http.server' })
  assert.match(result.phaseNote!, /background-job results/)
  assert.doesNotMatch(result.phaseNote!, /exited successfully/)
})

test('conversation-state validates persisted assistant interval token counts', () => {
  for (const value of [undefined, null, 0, 215]) {
    assert.equal(isConversationState(withMessage('completionTokens', value), 'conversation-a'), true)
  }
  for (const value of [-1, 1.5, '215', Number.MAX_SAFE_INTEGER + 1, {}, NaN, Infinity]) {
    assert.equal(isConversationState(withMessage('completionTokens', value), 'conversation-a'), false)
  }
})

test('server-trimmed text keeps the server whitespace definition (U+FEFF kept, U+0085 trimmed)', () => {
  // AskUserTool normalizes and GoalLedger validates with .NET Trim(), which keeps U+FEFF.
  const question = {
    id: 'question-a', prompt: '﻿Choose.',
    choices: [
      { id: '1', label: 'One﻿', description: '﻿First' },
      { id: '2', label: 'Two', description: null },
    ],
    allowMultiple: false, allowCustomResponse: false,
  }
  const asked = representativeConversationState()
  asked.toolExecutions[0].providerToolName = 'ask_user'
  asked.toolExecutions[0].question = question
  assert.equal(isConversationState(asked, 'conversation-a'), true)
  asked.toolExecutions[0].question = { ...question, prompt: 'Choose.\u0085' }
  assert.equal(isConversationState(asked, 'conversation-a'), false)

  const ledgerState = (text: string) => ({ ...representativeConversationState(), goalLedger: {
    updateId: 'ledger-update-a', attemptRevision: 1, status: 'succeeded', isolated: false,
    attemptSourceMessageId: 'message-a', attemptSourceCreatedAt: '2026-01-01T00:00:00Z', error: null,
    startedAt: '2026-01-01T00:00:01Z', completedAt: '2026-01-01T00:00:02Z', providerName: 'Observer',
    providerModel: 'gemma', revision: 1, processedThroughMessageId: 'message-a',
    processedThroughCreatedAt: '2026-01-01T00:00:00Z', catchUpPending: false, failureHeld: false,
    ledger: { focus: text, goals: [{ outcome: text, state: 'active', details: [{ kind: 'progress', text }] }] },
  } })
  assert.equal(isConversationState(ledgerState('﻿Ship it'), 'conversation-a'), true)
  assert.equal(isConversationState(ledgerState('Ship it '), 'conversation-a'), false)
  assert.equal(isConversationState(ledgerState(' '), 'conversation-a'), false)
})

test('interactive sessions may outlive their run in a reused listing but must reference a snapshot run', () => {
  // When listing the running run's sessions fails, the server reuses the previous listing,
  // whose run can have completed in the new snapshot.
  const state = representativeConversationState()
  state.interactiveSessions = [{
    sessionId: 'session-a', agentId: 'agent-a', runId: 'run-a', command: 'python3', status: 'running',
    exitCode: null, outputBytes: 128, rows: 24, columns: 80,
    startedAt: '2026-01-01T00:00:01Z', completedAt: null, error: null,
  }]
  assert.equal(state.runs[0].status, 'succeeded')
  assert.equal(isConversationState(state, 'conversation-a'), true)
  assert.equal(isConversationState({
    ...state, interactiveSessions: [{ ...state.interactiveSessions[0], runId: 'run-missing' }],
  }, 'conversation-a'), false)
})

test('REST history reads use the same row contracts as the live snapshot', async () => {
  const {
    decodeConversationMessages, decodeConversationReasoning, decodeConversationRuns,
    decodeConversationToolExecutions, decodeStagedAttachments,
  } = await import('./appState.ts')
  const state = representativeConversationState()
  const attachment = {
    id: 'attachment-a', fileName: 'report.txt', kind: 'file', mediaType: 'text/plain', previewable: false,
    byteLength: 12, sha256: 'a'.repeat(64), workspacePath: 'uploads/report.txt', createdAt: '2026-01-01T00:00:00Z',
  }
  const reasoning = { id: 'reasoning-a', conversationId: 'conversation-a', runId: 'run-a', runSequence: 1, content: 'Thinking.', createdAt: '2026-01-01T00:00:01Z' }
  const messages = [{ ...state.messages[0], attachments: [attachment] }]
  assert.equal(decodeConversationMessages(messages, 'conversation-a'), messages)
  assert.deepEqual(decodeConversationReasoning([reasoning], 'conversation-a'), [reasoning])
  // includeContent=false rows carry the UTF-8 size instead of the text (1..1 MiB).
  const { content: _content, ...metadata } = reasoning
  const listed = { ...metadata, contentBytes: 9 }
  assert.deepEqual(decodeConversationReasoning([listed, { ...listed, id: 'reasoning-b', contentBytes: 1_048_576 }], 'conversation-a'),
    [listed, { ...listed, id: 'reasoning-b', contentBytes: 1_048_576 }])
  assert.deepEqual(decodeConversationRuns(state.runs, 'conversation-a'), state.runs)
  const stepLimited = [{ ...state.runs[0], stopReason: 'step_limit' }, { ...state.runs[0], id: 'run-b', stopReason: null }]
  assert.deepEqual(decodeConversationRuns(stepLimited, 'conversation-a'), stepLimited)
  assert.deepEqual(decodeConversationToolExecutions(state.toolExecutions, 'conversation-a'), state.toolExecutions)
  assert.deepEqual(decodeStagedAttachments([attachment]), [attachment])
  for (const [decode, value] of [
    [() => decodeConversationMessages({}, 'conversation-a'), 'messages'],
    [() => decodeConversationMessages([{ ...messages[0], content: null }], 'conversation-a'), 'messages'],
    [() => decodeConversationMessages(messages, 'conversation-b'), 'messages'],
    [() => decodeConversationReasoning([{ ...reasoning, content: '' }], 'conversation-a'), 'reasoning'],
    [() => decodeConversationReasoning([{ ...reasoning, contentBytes: 9 }], 'conversation-a'), 'reasoning'],
    [() => decodeConversationReasoning([{ ...listed, contentBytes: 0 }], 'conversation-a'), 'reasoning'],
    [() => decodeConversationReasoning([{ ...listed, contentBytes: 1_048_577 }], 'conversation-a'), 'reasoning'],
    [() => decodeConversationReasoning([{ ...listed, contentBytes: 1.5 }], 'conversation-a'), 'reasoning'],
    [() => decodeConversationReasoning([{ ...listed, contentBytes: null }], 'conversation-a'), 'reasoning'],
    [() => decodeConversationReasoning([{ ...listed, contentBytes: undefined }], 'conversation-a'), 'reasoning'],
    [() => decodeConversationRuns([{ ...state.runs[0], totalTokens: 13 }], 'conversation-a'), 'runs'],
    [() => decodeConversationRuns([{ ...state.runs[0], stopReason: 'tired' }], 'conversation-a'), 'runs'],
    [() => decodeConversationToolExecutions([{ ...state.toolExecutions[0], status: 'done' }], 'conversation-a'), 'tool executions'],
    [() => decodeStagedAttachments([{ ...attachment, sha256: 'not-a-digest' }]), 'attachments'],
  ] as const) assert.throws(decode, new RegExp(`Conversation ${value} returned an invalid response`))
})

test('an accepted turn decodes its message and run separately and names the malformed part', () => {
  const state = representativeConversationState()
  const message = { ...state.messages[0], role: 'user', runId: null, runSequence: null }
  const run = state.runs[0]
  assert.deepEqual(decodeAcceptedTurn({ message, run }, 'conversation-a'), { message, run, problem: null })
  assert.deepEqual(decodeAcceptedTurn({ message, run: { ...run, providerMetrics: {} } }, 'conversation-a'),
    { message, run: null, problem: 'Turn accepted, but returned provider metrics are invalid; awaiting refreshed run state.' })
  assert.deepEqual(decodeAcceptedTurn({ message, run: { ...run, conversationId: 'conversation-b' } }, 'conversation-a'),
    { message, run: null, problem: 'Turn accepted, but the returned run is invalid; awaiting refreshed run state.' })
  // The created message is the user's own; an assistant row is not this turn's receipt.
  assert.deepEqual(decodeAcceptedTurn({ message: state.messages[0], run }, 'conversation-a'),
    { message: null, run, problem: 'Turn accepted, but the returned message is invalid; awaiting refreshed conversation state.' })
  assert.equal(decodeAcceptedTurn(null, 'conversation-a').problem,
    'Turn accepted, but returned provider metrics are invalid; awaiting refreshed run state.')
})

test('a paused run carries a well-formed providerWait in snapshots, run lists and run reads; absence stays valid', async () => {
  const { decodeConversationRuns } = await import('./appState.ts')
  const state = representativeConversationState()
  const running = { ...state.runs[0], status: 'running', completedAt: null }
  const paused = { ...running, providerWait: { since: '2026-11-08T10:00:05Z', resuming: false,
    outageSince: '2026-11-08T10:00:00Z', nextAttemptAt: '2026-11-08T10:01:30Z', failure: 'HTTP 503',
    partialContent: 'Partial reply', partialReasoning: null } }
  const resuming = { ...running, id: 'run-b', providerWait: { since: '2026-11-08T10:00:05Z', resuming: true,
    outageSince: null, nextAttemptAt: null, failure: null, partialContent: null, partialReasoning: 'Thinking' } }
  assert.deepEqual(decodeConversationRuns([paused, resuming], 'conversation-a'), [paused, resuming])
  assert.equal(isConversationState({ ...state, runs: [paused] }, 'conversation-a'), true)
  // Older servers omit the field.
  assert.equal(isConversationState({ ...state, runs: [running] }, 'conversation-a'), true)
  const wait = paused.providerWait
  for (const providerWait of [
    null, 'paused', {},
    { ...wait, since: null }, { ...wait, since: 'yesterday' }, { ...wait, resuming: 'false' },
    { ...wait, outageSince: 'soon' }, { ...wait, nextAttemptAt: 0 }, { ...wait, failure: 503 },
    { ...wait, partialContent: ['text'] }, { ...wait, partialReasoning: undefined },
  ]) {
    assert.equal(isConversationState({ ...state, runs: [{ ...running, providerWait }] }, 'conversation-a'), false,
      JSON.stringify(providerWait))
    assert.throws(() => decodeConversationRuns([{ ...running, providerWait }], 'conversation-a'),
      /Conversation runs returned an invalid response/)
  }
})

test('tool rows decode with inline output or, for succeeded rows only, with output sizes', async () => {
  const { decodeConversationToolExecutions } = await import('./appState.ts')
  const state = representativeConversationState()
  const { stdout: _stdout, stderr: _stderr, ...base } = { ...state.toolExecutions[0], status: 'succeeded', exitCode: 0 } as Record<string, unknown>
  const listed = { ...base, stdoutBytes: 12, stderrBytes: 0 }
  assert.deepEqual(decodeConversationToolExecutions([listed], 'conversation-a'), [listed])
  assert.deepEqual(decodeConversationToolExecutions([{ ...listed, stdoutBytes: 65_536 }], 'conversation-a'), [{ ...listed, stdoutBytes: 65_536 }])
  for (const row of [
    { ...listed, status: 'failed', exitCode: 1 }, // every other status keeps output inline
    { ...listed, stdoutBytes: -1 }, { ...listed, stdoutBytes: 65_537 }, { ...listed, stderrBytes: 1.5 },
    { ...listed, stderrBytes: undefined }, { ...listed, stdout: 'both shapes' }, { ...base },
  ]) assert.throws(() => decodeConversationToolExecutions([row], 'conversation-a'), /tool executions returned an invalid response/, JSON.stringify(row))
})

test('a snapshot row listed without output keeps the output already known for that row', () => {
  const known = { id: 'tool-a', requestedAt: '2026-09-05T12:00:00Z', status: 'succeeded' as const, stdout: 'done', stderr: '' }
  const listed = { id: 'tool-a', requestedAt: '2026-09-05T12:00:00Z', status: 'succeeded' as const, stdoutBytes: 4, stderrBytes: 0 }
  assert.deepEqual(reconcileToolExecutions([known], [listed]).map((tool) => [tool.stdout, tool.stdoutBytes]), [['done', undefined]])
  // Different sizes mean different output: the listed row stands and its output is read again.
  assert.deepEqual(reconcileToolExecutions([known], [{ ...listed, stdoutBytes: 0 }]), [{ ...listed, stdoutBytes: 0 }])
})


test('live coverage proves completeness only when every declared collection is complete', () => {
  const complete = { messagesComplete: true, reasoningComplete: true, runsComplete: true,
    toolsComplete: true, compactionsComplete: true, historyComplete: true }
  assert.equal(isConversationLiveCoverage(complete), true)
  assert.equal(isConversationLiveCoverage({ ...complete, toolsComplete: false }), false)
  assert.equal(isConversationLiveCoverage({ ...complete, toolsComplete: false, historyComplete: false }), true)
  for (const bad of [null, {}, { ...complete, toolsComplete: 1 }, { ...complete, historyComplete: false }])
    assert.equal(isConversationLiveCoverage(bad), false)
})

test('targeted history invalidation must be explicitly advertised by a bounded snapshot', () => {
  const state = representativeConversationState()
  const coverage = { messagesComplete: false, reasoningComplete: true, runsComplete: true,
    toolsComplete: true, compactionsComplete: true, historyComplete: false }
  assert.equal(isConversationState({ ...state, coverage, targetedHistoryInvalidation: true }, 'conversation-a'), true)
  assert.equal(isConversationState({ ...state, targetedHistoryInvalidation: true }, 'conversation-a'), false)
  for (const invalid of [false, 'true', null, undefined])
    assert.equal(isConversationState({ ...state, coverage, targetedHistoryInvalidation: invalid }, 'conversation-a'), false)
})

test('interactive-only live frames retain ownership and runtime capacity validation', () => {
  assert.equal(isConversationInteractiveSessions([], 'agent'), true)
  assert.equal(isConversationInteractiveSessions(null, 'agent'), false)
  const session = { sessionId: 'session', agentId: 'agent', runId: 'run', command: 'bash', status: 'running',
    exitCode: null, outputBytes: 5, rows: 24, columns: 80, startedAt: '2026-01-01T00:00:00Z', completedAt: null, error: null }
  assert.equal(isConversationInteractiveSessions([session], 'agent'), true)
  assert.equal(isConversationInteractiveSessions([session], 'other'), false)
  assert.equal(isConversationInteractiveSessions(Array(33).fill(session), 'agent'), false)
  assert.equal(isConversationInteractiveSessions([{ ...session, outputBytes: 1048577 }], 'agent'), false)
})


test('complete snapshot membership removes deleted rows after monotonic run/tool reconciliation', () => {
  const currentRun = { id: 'run', status: 'succeeded', createdAt: '2026-01-01T00:00:00Z' }
  const deletedRun = { ...currentRun, id: 'deleted-run' }
  const bufferedRuns = [{ ...currentRun, status: 'running' }]
  assert.deepEqual(retainCoveredMembership(reconcileRuns([currentRun, deletedRun], bufferedRuns), bufferedRuns, true), [currentRun])
  const tool = { id: 'tool', requestedAt: '2026-01-01T00:00:00Z', status: 'succeeded', stdout: 'retained output', stderr: '' }
  const deletedTool = { ...tool, id: 'deleted-tool' }
  const bufferedTools = [{ ...tool, status: 'running', stdout: '', stderr: '' }]
  assert.deepEqual(retainCoveredMembership(reconcileToolExecutions([tool, deletedTool], bufferedTools), bufferedTools, true), [tool])
  // Buffered membership while a full REST read was running is not authoritative;
  // preserve its newer REST-only IDs until the coalesced reconciliation completes.
  assert.deepEqual(retainCoveredMembership(reconcileRuns([currentRun, deletedRun], bufferedRuns), bufferedRuns, false), [deletedRun, currentRun])
})

test('a paste attaches files unless it is rich text that merely carries a rendered picture', async () => {
  const { composerPasteAttachesFiles } = await import('./appState.ts')
  assert.equal(composerPasteAttachesFiles(['text/plain'], 0, 'hello'), false)
  // A screenshot or a copied image: no plain text.
  assert.equal(composerPasteAttachesFiles(['Files'], 1, ''), true)
  assert.equal(composerPasteAttachesFiles(['text/html', 'Files'], 1, ''), true)
  // Files copied in a file manager can carry their paths as plain text, without HTML.
  assert.equal(composerPasteAttachesFiles(['text/plain', 'Files'], 2, '/home/a.txt\n/home/b.txt'), true)
  // Spreadsheet cells or word-processor text: text, HTML and a picture of them. The text is what was copied.
  assert.equal(composerPasteAttachesFiles(['text/plain', 'text/html', 'text/rtf', 'Files'], 1, 'A1\tB1'), false)
})

test('the composer says how close the text is to its limit and that a paste was cut at it', async () => {
  const { composerLengthNote, COMPOSER_MAX_LENGTH } = await import('./appState.ts')
  assert.equal(COMPOSER_MAX_LENGTH, 20_000)
  assert.equal(composerLengthNote(0), null)
  assert.equal(composerLengthNote(17_999), null)
  assert.equal(composerLengthNote(18_000), '18,000 / 20,000 characters')
  assert.match(composerLengthNote(20_000)!, /20,000 character limit reached\. Text beyond it was not added/)
})

test('a finished tool call shows how long it ran', async () => {
  const { toolBubblePresentation, toolDurationText } = await import('./appState.ts')
  assert.equal(toolDurationText(0), '0.0 s')
  assert.equal(toolDurationText(1234), '1.2 s')
  assert.equal(toolDurationText(12_600), '13 s')
  assert.equal(toolDurationText(125_000), '2 min 05 s')
  assert.equal(toolDurationText(3_725_000), '1 h 02 min')
  assert.equal(toolDurationText(-5), null)
  assert.equal(toolDurationText(Number.NaN), null)
  const tool = { status: 'failed', exitCode: 7, providerToolName: 'exec', command: 'curl example.com' }
  assert.equal(toolBubblePresentation({ ...tool, startedAt: '2026-11-10T10:00:00Z', completedAt: '2026-11-10T10:00:02.500Z' }).summary,
    'exec · failed · exit 7 · 2.5 s · curl example.com')
  // Still running, or times unknown: no duration.
  assert.equal(toolBubblePresentation({ ...tool, startedAt: '2026-11-10T10:00:00Z', completedAt: null }).summary, 'exec · failed · exit 7 · curl example.com')
  assert.equal(toolBubblePresentation(tool).summary, 'exec · failed · exit 7 · curl example.com')
})
