import assert from 'node:assert/strict'
import test from 'node:test'
import {
  acquireRequest,
  adjacentConversationIdAfterDelete,
  conversationDeletionConfirmationMatches,
  conversationSelectionMatches,
  emptyErrors,
  initialConversationLoad,
  isConversationState,
  reconcileConversationResource,
  releaseRequest,
  relevantError,
  selectionMatches,
  setErrorChannel,
  shouldSubmitComposerKey,
  transitionConversationDeletion,
  transitionConversationLoad,
} from './appState.ts'

test('conversation creation completion is accepted only for the still-selected agent', () => {
  assert.equal(selectionMatches('agent-a', 'agent-a'), true)
  assert.equal(selectionMatches('agent-a', 'agent-b'), false)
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

test('save and delete share one same-resource mutation guard', () => {
  const agentMutation = acquireRequest(new Set<string>(), 'agent-a')
  const conversationMutation = acquireRequest(new Set<string>(), 'conversation-a')
  assert.strictEqual(acquireRequest(agentMutation, 'agent-a'), agentMutation)
  assert.strictEqual(acquireRequest(conversationMutation, 'conversation-a'), conversationMutation)
})

test('conversation deletion first click arms only and second click requests deletion', () => {
  const selection = { agentId: 'agent-a', conversationId: 'conversation-a' }
  const armed = transitionConversationDeletion(null, selection, true)
  assert.deepEqual(armed, { confirmation: selection, shouldDelete: false })

  const confirmed = transitionConversationDeletion(armed.confirmation, selection, true)
  assert.deepEqual(confirmed, { confirmation: null, shouldDelete: true })
})

test('conversation deletion confirmation is scoped and resets when ineligible', () => {
  const armed = { agentId: 'agent-a', conversationId: 'conversation-a' }
  assert.equal(conversationDeletionConfirmationMatches(armed, armed), true)
  assert.equal(conversationDeletionConfirmationMatches(armed, {
    agentId: 'agent-a', conversationId: 'conversation-b',
  }), false)
  assert.equal(conversationDeletionConfirmationMatches(armed, {
    agentId: 'agent-b', conversationId: 'conversation-a',
  }), false)
  assert.deepEqual(
    transitionConversationDeletion(armed, {
      agentId: 'agent-a', conversationId: 'conversation-b',
    }, true),
    {
      confirmation: { agentId: 'agent-a', conversationId: 'conversation-b' },
      shouldDelete: false,
    },
  )
  assert.deepEqual(transitionConversationDeletion(armed, armed, false), {
    confirmation: null,
    shouldDelete: false,
  })
  assert.deepEqual(transitionConversationDeletion(armed, null, true), {
    confirmation: null,
    shouldDelete: false,
  })
})

test('post-delete selection prefers the following displayed conversation', () => {
  const conversations = [{ id: 'first' }, { id: 'target' }, { id: 'following' }, { id: 'last' }]
  assert.equal(adjacentConversationIdAfterDelete(conversations, 'target'), 'following')
  assert.equal(adjacentConversationIdAfterDelete(conversations, 'first'), 'target')
})

test('post-delete selection falls back to preceding only when no following item remains', () => {
  assert.equal(adjacentConversationIdAfterDelete(
    [{ id: 'first' }, { id: 'middle' }, { id: 'last' }],
    'last',
  ), 'middle')
  assert.equal(adjacentConversationIdAfterDelete([{ id: 'only' }], 'only'), null)
  assert.equal(adjacentConversationIdAfterDelete([{ id: 'preserve' }], 'missing'), null)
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
    command: 'printf ok',
    status: 'succeeded',
    stdout: 'ok',
    stderr: '',
    error: null,
    exitCode: 0,
    startedAt: '2026-01-01T00:00:01Z',
    completedAt: '2026-01-01T00:00:02Z',
  }],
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

test('conversation-state validation accepts a complete representative payload', () => {
  assert.equal(isConversationState(representativeConversationState(), 'conversation-a'), true)
})

test('conversation-state validation accepts tool executions from prior included runs', () => {
  const state = representativeConversationState()
  state.runs.unshift({ ...state.runs[0], id: 'run-older', createdAt: '2025-12-31T23:59:00Z' })
  state.toolExecutions.unshift({ ...state.toolExecutions[0], id: 'tool-older', runId: 'run-older' })
  assert.equal(isConversationState(state, 'conversation-a'), true)
})

test('conversation-state validation rejects malformed rendered message fields', () => {
  assert.equal(isConversationState(withMessage('content', { text: 'unsafe' }), 'conversation-a'), false)
  assert.equal(isConversationState(withMessage('role', ['assistant']), 'conversation-a'), false)
  assert.equal(isConversationState(withMessage('role', 'system'), 'conversation-a'), false)
  assert.equal(isConversationState(withMessage('runId', 42), 'conversation-a'), false)
  assert.equal(isConversationState(withMessage('runSequence', -1), 'conversation-a'), false)
})

test('conversation-state validation rejects malformed run status and error fields', () => {
  assert.equal(isConversationState(withRun('status', 'unknown'), 'conversation-a'), false)
  assert.equal(isConversationState(withRun('status', { value: 'running' }), 'conversation-a'), false)
  assert.equal(isConversationState(withRun('error', ['failure']), 'conversation-a'), false)
})

test('conversation-state validation rejects malformed rendered tool fields', () => {
  assert.equal(isConversationState(withTool('runSequence', -1), 'conversation-a'), false)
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
