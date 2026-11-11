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
 * The rail's order: conversations by their newest turn, newest first; ones without a turn yet (just created) lead,
 * by title. Equal times fall back to the title, then the id, so the order is stable.
 */
export function orderConversationsByActivity<T extends { id: string; title: string; lastActivityAt?: string | null }>(conversations: readonly T[]): T[] {
  const time = (conversation: T) => conversation.lastActivityAt ? Date.parse(conversation.lastActivityAt) : Number.POSITIVE_INFINITY
  return [...conversations].sort((left, right) => time(right) - time(left) || left.title.localeCompare(right.title)
    || (left.id < right.id ? -1 : left.id > right.id ? 1 : 0))
}
