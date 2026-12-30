import { isRecord, isUuid } from './jsonValues.ts'

export type ConversationDirectoryStatus = 'ready' | 'missing-creation' | 'unavailable'

/** A 201 Location identifies the new row. Never resolve or fetch a URL supplied by a response. */
export function createdConversationId(location: string | null): string | null {
  const prefix = '/api/conversations/'
  if (!location?.startsWith(prefix)) return null
  const id = location.slice(prefix.length)
  return isUuid(id) && id !== '00000000-0000-0000-0000-000000000000' ? id.toLowerCase() : null
}

/** An interrupted body can still name a different conversation or agent.
 * Only use Location for a missing identity, never to override a contradiction. */
export function conflictsWithChatCreation(value: unknown, agentId: string, locationId: string | null): boolean {
  if (!isRecord(value)) return false
  return (locationId !== null && 'id' in value && value.id !== locationId)
    || ('agentId' in value && value.agentId !== agentId)
    || ('projectId' in value && value.projectId !== null)
    || ('parentConversationId' in value && value.parentConversationId !== null)
}

type CreatedConversation = {
  id: string
  agentId: string
}

type CreatedConversationNavigation = {
  agentId: string
  conversationId: string
  reloadCurrentAgent: boolean
}

type ConversationCreationRequest = {
  agentId: string
  explicitNavigationGeneration: number
}

export function createdConversationNavigation(
  request: ConversationCreationRequest,
  currentAgentId: string | null,
  currentExplicitNavigationGeneration: number,
  created: CreatedConversation,
): CreatedConversationNavigation | null {
  if (created.agentId !== request.agentId ||
      currentExplicitNavigationGeneration !== request.explicitNavigationGeneration) return null
  return {
    agentId: request.agentId,
    conversationId: created.id,
    reloadCurrentAgent: currentAgentId === request.agentId,
  }
}

/** The title a conversation gets when none is typed (the server's `/new` uses the same). The first message replaces it. */
export const DEFAULT_CONVERSATION_TITLE = 'New conversation'

const AUTO_TITLE_LENGTH = 60

/**
 * A title for an untitled conversation from its first message: the first line, cut at a word. A command turn is
 * titled by its command (its text opens with a `[Harness command /name · source]` header), and one that sets a goal by
 * the goal. Null when the message has no usable text.
 */
export function autoConversationTitle(firstMessage: string): string | null {
  const command = /^\[Harness command (\/[a-z0-9][a-z0-9_-]*)/.exec(firstMessage)
  if (command && command[1] !== '/goal') return command[1]!
  const line = firstMessage.split(/\r?\n/).slice(command ? 1 : 0).map((part) => part.replace(/\s+/g, ' ').trim()).find((part) => part.length > 0)
  if (!line) return null
  if (line.length <= AUTO_TITLE_LENGTH) return line
  // Never half of a surrogate pair (an emoji at the cut): the server refuses text it cannot store.
  const cut = line.slice(0, AUTO_TITLE_LENGTH).replace(/[\uD800-\uDBFF]$/, '')
  const space = cut.lastIndexOf(' ')
  return `${(space >= AUTO_TITLE_LENGTH / 2 ? cut.slice(0, space) : cut).replace(/[\s.,;:!?-]+$/, '')}…`
}

/** When a conversation was last active (its newest turn, else its creation), in milliseconds; null when the server
 * knows neither: a conversation without a turn that predates creation times. */
export function conversationActivityTime(conversation: { lastActivityAt?: string | null; createdAt?: string | null }): number | null {
  const time = Date.parse(conversation.lastActivityAt ?? conversation.createdAt ?? '')
  return Number.isFinite(time) ? time : null
}

/**
 * The rail's order: conversations by when they were last active (their newest turn, else their creation), newest
 * first, so one just created leads. Conversations without any time go last. Conversations with equal times keep the
 * order they were listed in (the server lists by title).
 */
export function orderConversationsByActivity<T extends { lastActivityAt?: string | null; createdAt?: string | null }>(conversations: readonly T[]): T[] {
  const time = (conversation: T) => conversationActivityTime(conversation) ?? Number.NEGATIVE_INFINITY
  return [...conversations].sort((left, right) => {
    const newer = time(right), older = time(left)
    return newer === older ? 0 : newer > older ? 1 : -1
  })
}

/** One hit of `GET /api/conversations/search`: a conversation of any of the caller's agents whose title matches. */
export type ConversationSearchHit = { id: string; agentId: string; agentName: string; title: string; projectId: string | null; lastActivityAt: string | null; createdAt: string | null }

export const conversationSearchPath = (query: string, limit = 20) =>
  `/api/conversations/search?q=${encodeURIComponent(query.trim())}&limit=${limit}`

export function decodeConversationSearch(value: unknown): ConversationSearchHit[] {
  if (!Array.isArray(value)) throw new Error('Conversation search returned invalid data.')
  return value.map((item: unknown) => {
    const hit = item as Record<string, unknown> | null
    const text = (candidate: unknown): candidate is string => typeof candidate === 'string' && candidate.length > 0
    if (typeof hit !== 'object' || hit === null || !text(hit.id) || !text(hit.agentId) || !text(hit.agentName) || !text(hit.title)
        || !(hit.projectId === null || hit.projectId === undefined || text(hit.projectId))
        || !(hit.lastActivityAt === null || hit.lastActivityAt === undefined || text(hit.lastActivityAt))
        || !(hit.createdAt === null || hit.createdAt === undefined || text(hit.createdAt)))
      throw new Error('Conversation search returned invalid data.')
    return { id: hit.id, agentId: hit.agentId, agentName: hit.agentName, title: hit.title,
      projectId: typeof hit.projectId === 'string' ? hit.projectId : null,
      lastActivityAt: typeof hit.lastActivityAt === 'string' ? hit.lastActivityAt : null,
      createdAt: typeof hit.createdAt === 'string' ? hit.createdAt : null }
  })
}

/** One hit of `GET /api/conversations/message-search`: a message whose text holds every searched word. */
export type MessageSearchHit = { conversationId: string; agentId: string; agentName: string; title: string; projectId: string | null
  messageId: string
  /** The message's run: the history position its conversation is read from to show it (null: a message without a run). */
  runId: string | null
  role: string; createdAt: string; snippet: string }

export const messageSearchPath = (query: string, limit = 20) =>
  `/api/conversations/message-search?q=${encodeURIComponent(query.trim())}&limit=${limit}`

export function decodeMessageSearch(value: unknown): MessageSearchHit[] {
  if (!Array.isArray(value)) throw new Error('Message search returned invalid data.')
  return value.map((item: unknown) => {
    const hit = item as Record<string, unknown> | null
    const text = (candidate: unknown): candidate is string => typeof candidate === 'string' && candidate.length > 0
    if (typeof hit !== 'object' || hit === null || !text(hit.conversationId) || !text(hit.agentId) || !text(hit.agentName) || !text(hit.title)
        || !text(hit.messageId) || !text(hit.role) || !text(hit.createdAt) || Number.isNaN(Date.parse(hit.createdAt)) || typeof hit.snippet !== 'string'
        || !(hit.projectId === null || hit.projectId === undefined || text(hit.projectId))
        || !(hit.runId === null || hit.runId === undefined || text(hit.runId)))
      throw new Error('Message search returned invalid data.')
    return { conversationId: hit.conversationId, agentId: hit.agentId, agentName: hit.agentName, title: hit.title,
      projectId: typeof hit.projectId === 'string' ? hit.projectId : null, messageId: hit.messageId, runId: typeof hit.runId === 'string' ? hit.runId : null, role: hit.role,
      createdAt: hit.createdAt, snippet: hit.snippet }
  })
}
