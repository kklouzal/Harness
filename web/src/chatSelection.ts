import { inListOrder, listPlace } from './listOrder.ts'

// Chat has one conversation list. What a conversation is decides where it is listed and how it opens: a chat in Chats,
// a coding conversation (it has a project) under its project, a subagent's inside its parent and a scheduled job's in
// Cron. The open conversation alone decides whether the page shows the coding controls.

export type ListedConversation = {
  id: string
  projectId: string | null
  parentConversationId?: string | null
  /** The scheduled job this conversation belongs to; known only from a read by ID. */
  cronJobId?: string | null
  lastActivityAt?: string | null
  createdAt?: string | null
  /** Its place in the person's own order of the chats (listOrder.ts). */
  position?: number | null
}

export function conversationKind(conversation: Pick<ListedConversation, 'projectId' | 'parentConversationId' | 'cronJobId'>): 'chat' | 'coding' | 'subagent' | 'scheduled' {
  return conversation.parentConversationId ? 'subagent' : conversation.cronJobId ? 'scheduled' : conversation.projectId ? 'coding' : 'chat'
}

/** Whether a chat lies within the loaded pages, which reach back to the place `reachesBackTo` (null: every chat is loaded). */
export const withinLoadedPages = (conversation: ListedConversation, reachesBackTo: number | null, ownOrder = false): boolean =>
  reachesBackTo === null || (listPlace(conversation, ownOrder) ?? Number.NEGATIVE_INFINITY) >= reachesBackTo

/**
 * The Chats section: every held chat within the loaded pages, newest activity first or in the person's own order
 * (listOrder.ts), and the open chat wherever it is.
 * An older chat that is held only because it was opened or has a draft is not shown between chats that are not loaded.
 */
export function listedChats<T extends ListedConversation>(conversations: readonly T[], reachesBackTo: number | null, openConversationId: string | null,
  ownOrder = false): T[] {
  return inListOrder(conversations.filter((conversation) => conversationKind(conversation) === 'chat'
    && (conversation.id === openConversationId || withinLoadedPages(conversation, reachesBackTo, ownOrder))), ownOrder, (conversation) => conversation.id)
}

/** A subagent child is shown only inside its parent: navigating to it (a link or a notification) opens the parent with
 * the child shown. Null when the parent is not held. */
export function subagentNavigation<T extends ListedConversation>(conversations: readonly T[], target: T):
  { conversation: T; subagentConversationId: string | null } | null {
  if (!target.parentConversationId) return { conversation: target, subagentConversationId: null }
  const parent = conversations.find((conversation) => conversation.id === target.parentConversationId)
  return parent && !parent.parentConversationId ? { conversation: parent, subagentConversationId: target.id } : null
}

/** The chat shown after the open one was deleted: the next in the list, else the one before it. Null when no other is
 * listed, and for a conversation that is no chat: a coding conversation has no neighbour of its kind. */
export function chatAfterDelete<T extends { id: string }>(chats: readonly T[], deletedConversationId: string): T | null {
  const index = chats.findIndex((chat) => chat.id === deletedConversationId)
  return index < 0 ? null : chats[index + 1] ?? chats[index - 1] ?? null
}
