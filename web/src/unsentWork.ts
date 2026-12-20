import {
  AMBIGUOUS_DISPATCH_ERROR,
  composerWorkIds,
  hasComposerDraft,
  normalizeComposerSession,
  type ComposerConversationMetadata,
  type ComposerSessionState,
} from './composerSession.ts'
import { compactByteCount } from './byteCount.ts'
import type { ChatMode } from './workspaceNavigation.ts'

type UnsentRouteStatus = 'routable' | 'unresolved' | 'missing'

type UnsentWorkItem = {
  conversationId: string
  agentId: string | null
  title: string
  draft: boolean
  queuedCount: number
  headStatus: 'ready' | 'failed' | 'ambiguous'
  routeStatus: UnsentRouteStatus
  orphan: boolean
}

type KnownConversation = { id: string; agentId: string; title: string }

/** Tab-local upload work only. File/Blob references never enter this metadata
 * or the serializable composer session. At most one batch owns it. */
export type PendingAttachmentWork = Readonly<{
  agentId: string
  conversationId: string
  title: string
  fileCount: number
  byteLength: number
}>

type LocalUnsentWorkSummary = {
  conversationCount: number
  draftCount: number
  queuedTurnCount: number
  deliveryUnknownCount: number
  pendingFileCount: number
  pendingFileBytes: number
}

/** A navigation that opens an agent's conversation once its list has loaded (unsent work,
 * notifications, created conversations, a Chat page mode switch). A mode switch names its `mode`,
 * accepts only that mode's conversation, and may name none (that mode's empty state). */
export type UnsentNavigationRequest = {
  generation: number
  agentId: string
  conversationId: string | null
  mode?: ChatMode
  /** The conversation just created must be a root in this project (null for ordinary chat).
   * Only then may navigation place the cursor in its composer. */
  createdProjectId?: string | null
}

type UnsentConversationLoadIdentity = {
  generation: number
  agentId: string
  navigationGeneration: number | null
}

type ConversationDeletionPolicy = {
  selectedAgentId: string | null
  selectedConversationId: string | null
  activeRun: boolean
  conversationMutationInFlight: boolean
  agentMutationInFlight: boolean
  deletionInProgress: boolean
  localQueuedTurnCount: number
  /** Messages the server holds behind the active run (serverQueue.ts). */
  serverQueuedTurnCount: number
}

const emptySummary = (): LocalUnsentWorkSummary => ({
  conversationCount: 0,
  draftCount: 0,
  queuedTurnCount: 0,
  deliveryUnknownCount: 0,
  pendingFileCount: 0,
  pendingFileBytes: 0,
})

/**
 * A working conversation is stopped before it is deleted. With messages queued on the server Stop cannot make it idle
 * (the next message follows the stopped run), so its deletion is offered and takes the run and the queue along
 * (DELETE …?discardQueue=true; the confirmation says so: conversationQueueDeletionNote). The queue is discarded only
 * by the deletion itself: one that is refused leaves every message waiting.
 */
export function canDeleteConversation(policy: ConversationDeletionPolicy): boolean {
  return Boolean(policy.selectedAgentId && policy.selectedConversationId)
    && (!policy.activeRun || policy.serverQueuedTurnCount > 0)
    && !policy.conversationMutationInFlight
    && !policy.agentMutationInFlight
    && !policy.deletionInProgress
}

/**
 * What the deletion confirmation adds for a conversation with messages queued on the server; empty for none. A held
 * queue has no work in progress to stop.
 */
export function conversationQueueDeletionNote(serverQueuedTurnCount: number, activeRun = true): string {
  if (serverQueuedTurnCount <= 0) return ''
  const messages = serverQueuedTurnCount === 1 ? 'its 1 queued message' : `its ${serverQueuedTurnCount} queued messages`
  return activeRun
    ? ` The work in progress will be stopped and ${messages} discarded without being sent.`
    : ` ${messages[0]!.toUpperCase()}${messages.slice(1)} will be discarded without being sent.`
}

function summarizeConversationIds(state: ComposerSessionState, conversationIds: string[], pendingAttachments: PendingAttachmentWork | null): LocalUnsentWorkSummary {
  const summary = emptySummary()
  for (const conversationId of conversationIds) {
    const draft = hasComposerDraft(state, conversationId)
    const queue = Object.hasOwn(state.queues, conversationId) ? state.queues[conversationId]! : []
    const pending = pendingAttachments?.conversationId === conversationId ? pendingAttachments : null
    if (!draft && queue.length === 0 && !pending?.fileCount) continue
    summary.conversationCount += 1
    if (draft) summary.draftCount += 1
    summary.queuedTurnCount += queue.length
    summary.deliveryUnknownCount += queue.filter((turn) =>
      turn.phase === 'dispatching' || turn.error === AMBIGUOUS_DISPATCH_ERROR,
    ).length
    summary.pendingFileCount += pending?.fileCount ?? 0
    summary.pendingFileBytes += pending?.byteLength ?? 0
  }
  return summary
}

export function knownConversationIdsForAgent(
  state: ComposerSessionState,
  agentId: string,
  knownConversations: KnownConversation[] = [],
): string[] {
  const ids = new Set(
    knownConversations.filter((conversation) => conversation.agentId === agentId)
      .map((conversation) => conversation.id),
  )
  for (const [conversationId, metadata] of Object.entries(state.conversations))
    if (metadata.agentId === agentId) ids.add(conversationId)
  return [...ids].sort()
}

export function summarizeAgentUnsentWork(
  state: ComposerSessionState,
  agentId: string,
  knownConversations: KnownConversation[] = [],
  pendingAttachments: PendingAttachmentWork | null = null,
): LocalUnsentWorkSummary {
  const pending = pendingAttachments?.agentId === agentId ? pendingAttachments : null
  const ids = knownConversationIdsForAgent(state, agentId, knownConversations)
  if (pending && !ids.includes(pending.conversationId)) ids.push(pending.conversationId)
  return summarizeConversationIds(state, ids, pending)
}

export function summarizeConversationUnsentWork(
  state: ComposerSessionState,
  conversationId: string,
  pendingAttachments: PendingAttachmentWork | null = null,
): LocalUnsentWorkSummary {
  return summarizeConversationIds(state, [conversationId], pendingAttachments)
}

/** Include orphaned drafts and files that do not yet have a conversation entry. */
export function summarizeSessionUnsentWork(state: ComposerSessionState, pending: PendingAttachmentWork | null): LocalUnsentWorkSummary {
  const ids = composerWorkIds(state)
  if (pending) ids.add(pending.conversationId)
  return summarizeConversationIds(state, [...ids], pending)
}

/** What a removal would lose, in counts only (never message text): "1 draft and 2 queued turns. …". */
export function describeLocalUnsentWork(summary: LocalUnsentWorkSummary): string {
  const count = (n: number, one: string) => `${n.toLocaleString()} ${n === 1 ? one : `${one}s`}`
  const kept = [
    ...(summary.draftCount > 0 ? [count(summary.draftCount, 'draft')] : []),
    ...(summary.queuedTurnCount > 0 ? [count(summary.queuedTurnCount, 'queued turn')] : []),
  ]
  const sentences = [
    ...(kept.length > 0 ? [`${kept.join(' and ')}.`] : []),
    ...(summary.deliveryUnknownCount > 0
      ? [`Delivery may be unknown for ${count(summary.deliveryUnknownCount, 'queued turn')}.`] : []),
    ...(summary.pendingFileCount > 0
      ? [`${count(summary.pendingFileCount, 'selected file')} (${compactByteCount(summary.pendingFileBytes)}) ${summary.pendingFileCount === 1 ? 'is' : 'are'} still uploading or being checked.`] : []),
  ]
  return sentences.join(' ')
}

export function removeConversationsFromComposerSession(
  state: ComposerSessionState,
  conversationIds: Iterable<string>,
): ComposerSessionState {
  const removed = new Set(conversationIds)
  const drafts = Object.fromEntries(Object.entries(state.drafts).filter(([id]) => !removed.has(id)))
  const queues = Object.fromEntries(Object.entries(state.queues).filter(([id]) => !removed.has(id)))
  const conversations = Object.fromEntries(Object.entries(state.conversations).filter(([id]) => !removed.has(id)))
  const skills = Object.fromEntries(Object.entries(state.skills ?? {}).filter(([id]) => !removed.has(id)))
  return normalizeComposerSession({ drafts, queues, conversations, skills,
    ...(state.sentEdit && !removed.has(state.sentEdit.conversationId) ? { sentEdit: state.sentEdit } : {}),
    ...(state.serverEdit && !removed.has(state.serverEdit.conversationId) ? { serverEdit: state.serverEdit } : {}) })
}

export function removeAgentFromComposerSession(
  state: ComposerSessionState,
  agentId: string,
  knownConversations: KnownConversation[] = [],
): ComposerSessionState {
  return removeConversationsFromComposerSession(
    state,
    knownConversationIdsForAgent(state, agentId, knownConversations),
  )
}

export function summarizeUnsentWork(
  state: ComposerSessionState,
  selectedConversationId: string | null,
  knownConversations: KnownConversation[] = [],
  reconciledAgentId: string | null = null,
): UnsentWorkItem[] {
  const known = new Map(knownConversations.map((conversation) => [conversation.id, conversation]))
  const ids = composerWorkIds(state)
  const items: UnsentWorkItem[] = []
  for (const conversationId of ids) {
    if (conversationId === selectedConversationId) continue
    const draft = hasComposerDraft(state, conversationId)
    const queue = Object.hasOwn(state.queues, conversationId) ? state.queues[conversationId]! : []
    if (!draft && queue.length === 0) continue

    const stored = Object.hasOwn(state.conversations, conversationId) ? state.conversations[conversationId] : undefined
    const current = known.get(conversationId)
    const liveMatch = current && current.agentId === reconciledAgentId
      && (!stored || stored.agentId === current.agentId) ? current : undefined
    const metadata: ComposerConversationMetadata | undefined = liveMatch ?? stored
    const agentId = metadata?.agentId ?? null
    const routeStatus: UnsentRouteStatus = liveMatch
      ? 'routable'
      : agentId && agentId === reconciledAgentId ? 'missing' : 'unresolved'
    const head = queue[0]
    items.push({
      conversationId,
      agentId,
      title: metadata?.title ?? 'Unavailable conversation',
      draft,
      queuedCount: queue.length,
      headStatus: head?.phase !== 'failed' ? 'ready'
        : head.error === AMBIGUOUS_DISPATCH_ERROR ? 'ambiguous' : 'failed',
      routeStatus,
      orphan: routeStatus !== 'routable',
    })
  }
  return items.sort((left, right) => left.title.localeCompare(right.title) || left.conversationId.localeCompare(right.conversationId))
}

export function safeUnsentRoute(
  item: Pick<UnsentWorkItem, 'agentId' | 'conversationId'>,
  agents: { id: string }[],
  conversations: KnownConversation[],
  reconciledAgentId: string | null,
): { agentId: string; conversationId: string } | null {
  if (!item.agentId || item.agentId !== reconciledAgentId
    || !agents.some((agent) => agent.id === item.agentId)) return null
  const conversation = conversations.find((candidate) => candidate.id === item.conversationId)
  if (!conversation || conversation.agentId !== item.agentId) return null
  return { agentId: item.agentId, conversationId: item.conversationId }
}

export function unsentNavigationMatchesLoad(
  request: UnsentNavigationRequest | null,
  load: UnsentConversationLoadIdentity,
  currentLoadGeneration: number,
): request is UnsentNavigationRequest {
  return Boolean(request && load.generation === currentLoadGeneration
    && load.navigationGeneration === request.generation
    && load.agentId === request.agentId)
}

export function resolveUnsentNavigation(
  request: UnsentNavigationRequest | null,
  load: UnsentConversationLoadIdentity,
  currentLoadGeneration: number,
  conversations: KnownConversation[],
): { agentId: string; conversationId: string } | null {
  if (!unsentNavigationMatchesLoad(request, load, currentLoadGeneration) || request.conversationId === null) return null
  return safeUnsentRoute({ agentId: request.agentId, conversationId: request.conversationId }, [{ id: load.agentId }], conversations, load.agentId)
}

/**
 * Whether closing or leaving the page now would lose work the user already committed to: queued messages (kept only for
 * a reload of this tab, and sent only by this tab) and files chosen but not yet uploaded (held in memory). A draft
 * alone does not ask: it is restored by a reload, and a prompt on every typed character's worth of text would be noise.
 */
export function leavingLosesUnsentWork(queues: Readonly<Record<string, readonly unknown[]>>, pendingFiles: PendingAttachmentWork | null): boolean {
  return (pendingFiles !== null && pendingFiles.fileCount > 0) || Object.values(queues).some((queue) => queue.length > 0)
}
