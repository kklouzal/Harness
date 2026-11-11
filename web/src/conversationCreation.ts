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
 * titled by its command (its text opens with a `[Harness command /name · source]` header). Null when the message has
 * no usable text.
 */
export function autoConversationTitle(firstMessage: string): string | null {
  const command = /^\[Harness command (\/[a-z0-9][a-z0-9_-]*)/.exec(firstMessage)
  if (command) return command[1]!
  const line = firstMessage.split(/\r?\n/).map((part) => part.replace(/\s+/g, ' ').trim()).find((part) => part.length > 0)
  if (!line) return null
  if (line.length <= AUTO_TITLE_LENGTH) return line
  const cut = line.slice(0, AUTO_TITLE_LENGTH)
  const space = cut.lastIndexOf(' ')
  return `${(space >= AUTO_TITLE_LENGTH / 2 ? cut.slice(0, space) : cut).replace(/[\s.,;:!?-]+$/, '')}…`
}

/**
 * The rail's order: conversations by their newest turn, newest first; ones without a turn yet (just created) lead.
 * Conversations with equal times keep the order they were listed in (the server lists by title).
 */
export function orderConversationsByActivity<T extends { lastActivityAt?: string | null }>(conversations: readonly T[]): T[] {
  const time = (conversation: T) => conversation.lastActivityAt ? Date.parse(conversation.lastActivityAt) : Number.POSITIVE_INFINITY
  return [...conversations].sort((left, right) => {
    const newer = time(right), older = time(left)
    return newer === older ? 0 : newer > older ? 1 : -1
  })
}

/** One hit of `GET /api/conversations/search`: a conversation of any of the caller's agents whose title matches. */
export type ConversationSearchHit = { id: string; agentId: string; agentName: string; title: string; projectId: string | null; lastActivityAt: string | null }

export const conversationSearchPath = (query: string, limit = 20) =>
  `/api/conversations/search?q=${encodeURIComponent(query.trim())}&limit=${limit}`

export function decodeConversationSearch(value: unknown): ConversationSearchHit[] {
  if (!Array.isArray(value)) throw new Error('Conversation search returned invalid data.')
  return value.map((item: unknown) => {
    const hit = item as Record<string, unknown> | null
    const text = (candidate: unknown): candidate is string => typeof candidate === 'string' && candidate.length > 0
    if (typeof hit !== 'object' || hit === null || !text(hit.id) || !text(hit.agentId) || !text(hit.agentName) || !text(hit.title)
        || !(hit.projectId === null || hit.projectId === undefined || text(hit.projectId))
        || !(hit.lastActivityAt === null || hit.lastActivityAt === undefined || text(hit.lastActivityAt)))
      throw new Error('Conversation search returned invalid data.')
    return { id: hit.id, agentId: hit.agentId, agentName: hit.agentName, title: hit.title,
      projectId: typeof hit.projectId === 'string' ? hit.projectId : null,
      lastActivityAt: typeof hit.lastActivityAt === 'string' ? hit.lastActivityAt : null }
  })
}
