import assert from 'node:assert/strict'
import test from 'node:test'
import { AMBIGUOUS_DISPATCH_ERROR, decodeComposerSession, encodeComposerSession, normalizeComposerSession } from './composerSession.ts'
import {
  canDeleteConversation,
  conversationQueueDeletionNote,
  describeLocalUnsentWork,
  removeAgentFromComposerSession,
  removeConversationsFromComposerSession,
  resolveUnsentNavigation,
  safeUnsentRoute,
  summarizeAgentUnsentWork,
  summarizeConversationUnsentWork,
  summarizeSessionUnsentWork,
  summarizeUnsentWork,
  unsentNavigationMatchesLoad,
} from './unsentWork.ts'

const deletionPolicy = {
  selectedAgentId: 'a',
  selectedConversationId: 'conversation',
  activeRun: false,
  conversationMutationInFlight: false,
  agentMutationInFlight: false,
  deletionInProgress: false,
  localQueuedTurnCount: 0,
  serverQueuedTurnCount: 0,
}

const state = {
  drafts: { selected: 'here', blank: '  ', draft: 'text', both: 'text', orphan: 'text' },
  queues: {
    both: [{ id: 'q', content: 'secret', phase: 'failed' as const, error: AMBIGUOUS_DISPATCH_ERROR }],
    failed: [{ id: 'f', content: 'secret', phase: 'failed' as const, error: 'network' }],
  },
  conversations: {
    selected: { agentId: 'a', title: 'Selected' }, draft: { agentId: 'a', title: 'Draft only' },
    both: { agentId: 'b', title: 'Both' }, failed: { agentId: 'a', title: 'Failed' },
  },
}
const knownA = [
  { id: 'selected', agentId: 'a', title: 'Selected current' },
  { id: 'draft', agentId: 'a', title: 'Draft current' },
  { id: 'failed', agentId: 'a', title: 'Failed current' },
]
const knownB = [{ id: 'both', agentId: 'b', title: 'Both current' }]

test('sign-out counts drafts, ambiguous queues and pending files once, including unknown conversations', () => {
  const pending = { agentId: 'a', conversationId: 'files-only', title: 'Do not reveal this', fileCount: 3, byteLength: 512 }
  const summary = summarizeSessionUnsentWork(state, pending)
  assert.deepEqual(summary, {
    conversationCount: 6, draftCount: 4, queuedTurnCount: 2, deliveryUnknownCount: 1, pendingFileCount: 3, pendingFileBytes: 512,
  })
  assert.doesNotMatch(describeLocalUnsentWork(summary), /secret|Do not reveal this/)
  assert.equal(summarizeSessionUnsentWork(state, { ...pending, conversationId: 'both' }).conversationCount, 5)
  assert.equal(summarizeSessionUnsentWork({ drafts: { blank: ' ' }, queues: {}, conversations: {} }, null).conversationCount, 0)
})

test('recovered prototype-named queues summarize without inherited drafts or metadata', () => {
  const recovered = decodeComposerSession('{"version":2,"drafts":{"keep":"draft"},"queues":{"constructor":[{"id":"queued","content":"work","phase":"failed"}],"__proto__":[{"id":"other","content":"more","phase":"failed"}]},"conversations":{}}')
  const items = summarizeUnsentWork(recovered, 'keep')
  assert.equal(items.length, 2)
  assert.ok(items.every(item => !item.draft && item.queuedCount === 1 && item.agentId === null && item.title === 'Unavailable conversation'))
  assert.equal(summarizeConversationUnsentWork(recovered, 'constructor').queuedTurnCount, 1)
  assert.equal(summarizeConversationUnsentWork(recovered, 'toString').conversationCount, 0)
})

test('summary exposes no message bodies and distinguishes exact, unresolved, and stale targets', () => {
  const items = summarizeUnsentWork(state, 'selected', knownA, 'a')
  assert.deepEqual(items.map(({ title, draft, queuedCount, headStatus, routeStatus, orphan }) => (
    { title, draft, queuedCount, headStatus, routeStatus, orphan }
  )), [
    { title: 'Both', draft: true, queuedCount: 1, headStatus: 'ambiguous', routeStatus: 'unresolved', orphan: true },
    { title: 'Draft current', draft: true, queuedCount: 0, headStatus: 'ready', routeStatus: 'routable', orphan: false },
    { title: 'Failed current', draft: false, queuedCount: 1, headStatus: 'failed', routeStatus: 'routable', orphan: false },
    { title: 'Unavailable conversation', draft: true, queuedCount: 0, headStatus: 'ready', routeStatus: 'unresolved', orphan: true },
  ])
  assert.equal(JSON.stringify(items).includes('secret'), false)

  const missing = summarizeUnsentWork(state, 'selected', knownA.filter(({ id }) => id !== 'draft'), 'a')
    .find(({ conversationId }) => conversationId === 'draft')
  assert.equal(missing?.routeStatus, 'missing')
  assert.equal(missing?.orphan, true)
})

test('skill selections alone keep one routable draft and retire with the right agent', () => {
  const chip = { id: '00112233-0000-4000-8000-111122223333', title: 'Private skill title', origin: 'user' as const }
  const saved = normalizeComposerSession({
    drafts: {}, queues: {}, conversations: {}, skills: { draft: [chip], selected: [] },
  }, knownA)
  const restored = decodeComposerSession(encodeComposerSession(saved))
  assert.deepEqual(restored.conversations, { draft: { agentId: 'a', title: 'Draft current' } })
  const summary = summarizeSessionUnsentWork(restored, null)
  assert.equal(summary.draftCount, 1)
  assert.equal(summary.conversationCount, 1)
  const items = summarizeUnsentWork(restored, 'both', knownB, 'b')
  assert.equal(items.length, 1)
  assert.equal(items[0]?.agentId, 'a')
  assert.equal(items[0]?.draft, true)
  assert.equal(JSON.stringify(items).includes(chip.title), false)
  assert.deepEqual(removeAgentFromComposerSession(restored, 'b').skills, restored.skills)
  assert.equal(removeAgentFromComposerSession(restored, 'a').skills, undefined)
  assert.equal(removeConversationsFromComposerSession(restored, ['draft']).skills, undefined)
})

test('safe routing requires an exact live agent and conversation reconciliation', () => {
  const agents = [{ id: 'a' }, { id: 'b' }]
  assert.deepEqual(safeUnsentRoute({ agentId: 'b', conversationId: 'both' }, agents, knownB, 'b'),
    { agentId: 'b', conversationId: 'both' })
  assert.equal(safeUnsentRoute({ agentId: 'b', conversationId: 'both' }, agents, knownA, 'a'), null)
  assert.equal(safeUnsentRoute({ agentId: 'a', conversationId: 'both' }, agents, knownB, 'b'), null)
  assert.equal(safeUnsentRoute({ agentId: null, conversationId: 'orphan' }, agents, knownA, 'a'), null)
})

test('navigation consumes only the exact request generation and intended agent load', () => {
  const first = { generation: 1, agentId: 'a', conversationId: 'draft' }
  const latest = { generation: 2, agentId: 'b', conversationId: 'both' }

  const staleAgentLoad = { generation: 10, agentId: 'a', navigationGeneration: first.generation }
  const supersededLoad = { generation: 11, agentId: 'b', navigationGeneration: latest.generation }
  const wrongRequestLoad = { generation: 12, agentId: 'b', navigationGeneration: first.generation }
  const matchingLoad = { generation: 12, agentId: 'b', navigationGeneration: latest.generation }
  assert.equal(unsentNavigationMatchesLoad(latest, staleAgentLoad, 10), false)
  assert.equal(unsentNavigationMatchesLoad(latest, supersededLoad, 12), false)
  assert.equal(unsentNavigationMatchesLoad(latest, wrongRequestLoad, 12), false)
  assert.equal(unsentNavigationMatchesLoad(latest, matchingLoad, 12), true)
  assert.equal(resolveUnsentNavigation(latest, staleAgentLoad, 10, knownA), null)
  assert.equal(resolveUnsentNavigation(latest, supersededLoad, 12, knownB), null)
  assert.equal(resolveUnsentNavigation(latest, wrongRequestLoad, 12, knownB), null)
  assert.deepEqual(resolveUnsentNavigation(latest, matchingLoad, 12, knownB),
    { agentId: 'b', conversationId: 'both' })
})

test('a mode-switch navigation that names no conversation consumes its load without a target', () => {
  // Restoring a Chat page mode whose last selection had no conversation: the load is matched (so no
  // default conversation is chosen) but nothing is opened.
  const request = { generation: 4, agentId: 'b', conversationId: null, mode: 'coding' as const }
  const load = { generation: 21, agentId: 'b', navigationGeneration: request.generation }
  assert.equal(unsentNavigationMatchesLoad(request, load, 21), true)
  assert.equal(resolveUnsentNavigation(request, load, 21, knownB), null)
})

test('same-agent absence does not fall back and a moved target is removable', () => {
  const request = { generation: 3, agentId: 'a', conversationId: 'draft' }
  const moved = [{ id: 'draft', agentId: 'b', title: 'Moved' }]
  assert.equal(resolveUnsentNavigation(request,
    { generation: 20, agentId: 'a', navigationGeneration: request.generation }, 20, []), null)
  assert.equal(resolveUnsentNavigation(request,
    { generation: 20, agentId: 'a', navigationGeneration: request.generation }, 20, moved), null)

  const item = summarizeUnsentWork(state, 'selected', moved, 'a')
    .find(({ conversationId }) => conversationId === 'draft')
  assert.equal(item?.routeStatus, 'missing')
  assert.equal(item?.orphan, true)
})

test('local removal description reports counts and ambiguous delivery without message bodies', () => {
  const summary = summarizeConversationUnsentWork(state, 'both')
  const description = describeLocalUnsentWork(summary)
  assert.deepEqual(summary, {
    conversationCount: 1,
    draftCount: 1,
    queuedTurnCount: 1,
    deliveryUnknownCount: 1,
    pendingFileCount: 0,
    pendingFileBytes: 0,
  })
  assert.equal(description, '1 draft and 1 queued turn. Delivery may be unknown for 1 queued turn.')
  assert.equal(description.includes('secret'), false)
})

test('conversation deletion allows queued local work but retains server and mutation guards', () => {
  assert.equal(canDeleteConversation({ ...deletionPolicy, localQueuedTurnCount: 2 }), true)
  assert.equal(canDeleteConversation({ ...deletionPolicy, selectedAgentId: null }), false)
  assert.equal(canDeleteConversation({ ...deletionPolicy, selectedConversationId: null }), false)
  assert.equal(canDeleteConversation({ ...deletionPolicy, activeRun: true }), false)
  // Stop cannot empty a server queue (the next message follows), so the deletion is offered and says what it discards.
  assert.equal(canDeleteConversation({ ...deletionPolicy, activeRun: true, serverQueuedTurnCount: 2 }), true)
  assert.equal(canDeleteConversation({ ...deletionPolicy, activeRun: true, serverQueuedTurnCount: 2, deletionInProgress: true }), false)
  assert.equal(conversationQueueDeletionNote(0), '')
  assert.equal(conversationQueueDeletionNote(1), ' The work in progress will be stopped and its 1 queued message discarded without being sent.')
  assert.equal(conversationQueueDeletionNote(3), ' The work in progress will be stopped and its 3 queued messages discarded without being sent.')
  // A held queue (an open question, or a run already stopped): nothing is working.
  assert.equal(conversationQueueDeletionNote(1, false), ' Its 1 queued message will be discarded without being sent.')
  assert.equal(conversationQueueDeletionNote(2, false), ' Its 2 queued messages will be discarded without being sent.')
  assert.equal(conversationQueueDeletionNote(0, false), '')
  assert.equal(canDeleteConversation({ ...deletionPolicy, conversationMutationInFlight: true }), false)
  assert.equal(canDeleteConversation({ ...deletionPolicy, agentMutationInFlight: true }), false)
  assert.equal(canDeleteConversation({ ...deletionPolicy, deletionInProgress: true }), false)
})

test('agent cleanup and summary use only live or stored ownership evidence', () => {
  const withUnknownOrphan = {
    ...state,
    drafts: { ...state.drafts, unknown: 'preserve', liveOnly: 'remove' },
  }
  const known = [...knownA, { id: 'liveOnly', agentId: 'a', title: 'Live only' }]
  const summary = summarizeAgentUnsentWork(withUnknownOrphan, 'a', known)
  assert.deepEqual(summary, {
    conversationCount: 4,
    draftCount: 3,
    queuedTurnCount: 1,
    deliveryUnknownCount: 0,
    pendingFileCount: 0,
    pendingFileBytes: 0,
  })

  const cleaned = removeAgentFromComposerSession(withUnknownOrphan, 'a', known)
  assert.equal(cleaned.drafts.draft, undefined)
  assert.equal(cleaned.drafts.liveOnly, undefined)
  assert.equal(cleaned.queues.failed, undefined)
  assert.equal(cleaned.drafts.unknown, 'preserve')
  assert.equal(cleaned.drafts.orphan, 'text')
  assert.deepEqual(cleaned.conversations, { both: { agentId: 'b', title: 'Both' } })
})

test('modeled successful deletion counts failed and ambiguous work, then removes all composer state', () => {
  const deletionState = {
    drafts: { preserve: 'keep', target: 'draft' },
    queues: {
      preserve: [{ id: 'p', content: 'keep', phase: 'pending' as const }],
      target: [
        { id: 'f', content: 'failed', phase: 'failed' as const, error: 'network' },
        { id: 'a', content: 'ambiguous', phase: 'failed' as const, error: AMBIGUOUS_DISPATCH_ERROR },
      ],
    },
    conversations: {
      preserve: { agentId: 'a', title: 'Preserve' },
      target: { agentId: 'a', title: 'Target' },
    },
  }
  const summary = summarizeConversationUnsentWork(deletionState, 'target')
  assert.deepEqual(summary, {
    conversationCount: 1,
    draftCount: 1,
    queuedTurnCount: 2,
    deliveryUnknownCount: 1,
    pendingFileCount: 0,
    pendingFileBytes: 0,
  })
  assert.equal(describeLocalUnsentWork(summary),
    '1 draft and 2 queued turns. Delivery may be unknown for 1 queued turn.')

  const cleaned = removeConversationsFromComposerSession(deletionState, ['target'])
  assert.equal(cleaned.drafts.target, undefined)
  assert.equal(cleaned.queues.target, undefined)
  assert.equal(cleaned.conversations.target, undefined)
  assert.equal(cleaned.drafts.preserve, 'keep')
  assert.equal(cleaned.queues.preserve?.length, 1)
  assert.deepEqual(cleaned.conversations.preserve, { agentId: 'a', title: 'Preserve' })
})

test('pending upload metadata prevents deletion warnings from claiming no local work without serializing files', () => {
  const empty = decodeComposerSession(null)
  const pending = { agentId: 'a', conversationId: 'new-conversation', title: 'Pending scope', fileCount: 2, byteLength: 25 }
  const summary = summarizeAgentUnsentWork(empty, 'a', [], pending)
  assert.equal(summary.conversationCount, 1)
  assert.equal(summary.pendingFileCount, 2)
  assert.equal(summary.pendingFileBytes, 25)
  // Sizes read as sizes, and nothing is said about drafts or turns that do not exist.
  assert.match(describeLocalUnsentWork(summary), /2 selected files \(25 B\) are still uploading or being checked\./)
  assert.doesNotMatch(describeLocalUnsentWork(summary), /No draft|bytes\)/)
  assert.equal(describeLocalUnsentWork({ ...summary, draftCount: 0, queuedTurnCount: 0, deliveryUnknownCount: 0, pendingFileCount: 1, pendingFileBytes: 26_214_400 }),
    '1 selected file (25.0 MiB) is still uploading or being checked.')
  assert.equal(summarizeAgentUnsentWork(empty, 'b', [], pending).pendingFileCount, 0)
  assert.equal(summarizeConversationUnsentWork(empty, 'other', pending).pendingFileCount, 0)
  assert.deepEqual(empty, decodeComposerSession(null))
  assert.equal(JSON.stringify(empty).includes('Pending scope'), false)
})

test('leaving asks only while queued messages or unsent files would be lost', async () => {
  const { leavingLosesUnsentWork } = await import('./unsentWork.ts')
  assert.equal(leavingLosesUnsentWork({}, null), false)
  assert.equal(leavingLosesUnsentWork({ a: [] }, null), false)
  assert.equal(leavingLosesUnsentWork({ a: [], b: [{}] }, null), true)
  const files = { agentId: 'agent', conversationId: 'a', title: 'A', fileCount: 2, byteLength: 10 }
  assert.equal(leavingLosesUnsentWork({}, files), true)
  assert.equal(leavingLosesUnsentWork({}, { ...files, fileCount: 0 }), false)
})

test('a cleared server queue edit stays routable until its own conversation is removed', () => {
  const serverEdit = { conversationId: 'edit', original: { id: 'request', content: 'text', phase: 'pending' as const,
    serverEntryId: 'entry', queueVersion: 'a'.repeat(64) } }
  const session = { drafts: {}, queues: {}, conversations: { edit: { agentId: 'a', title: 'Editing' } }, serverEdit }
  assert.equal(summarizeSessionUnsentWork(session, null).draftCount, 1)
  assert.equal(summarizeUnsentWork(session, null)[0]?.draft, true)
  assert.deepEqual(removeConversationsFromComposerSession(session, ['other']), session)
  assert.equal(removeAgentFromComposerSession(session, 'a').serverEdit, undefined)
})

test('a cleared sent edit still owns the previous draft and skills until removal', () => {
  const sentEdit = { conversationId: 'edit', messageId: 'message', requestId: 'request', runId: 'run',
    createdAt: '2026-10-26T10:00:00Z', hiddenTurns: 1, attachments: 0, coding: false, previousDraft: 'kept',
    previousSkills: [{ id: '10000000-0000-4000-8000-000000000001', title: 'Private', origin: 'user' as const }] }
  const session = { drafts: {}, queues: {}, conversations: { edit: { agentId: 'a', title: 'Editing' } }, sentEdit }
  assert.equal(summarizeSessionUnsentWork(session, null).draftCount, 1)
  const [item] = summarizeUnsentWork(session, null)
  assert.equal(item?.draft, true)
  assert.doesNotMatch(JSON.stringify(item), /kept|Private/)
  assert.deepEqual(removeConversationsFromComposerSession(session, ['elsewhere']), session)
  assert.equal(removeConversationsFromComposerSession(session, ['edit']).sentEdit, undefined)
  assert.equal(removeAgentFromComposerSession(session, 'a').sentEdit, undefined)
})
