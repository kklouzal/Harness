import type { ChatMode, ChatSelection } from './workspaceNavigation.ts'

// The Chat page's two modes keep separate selections. A conversation belongs to exactly one
// mode (a coding conversation, which has a project, to Coding; every other to Conversation),
// the shown conversation always belongs to the shown mode, and switching modes restores the
// other mode's last selection or that mode's empty state.

export type ModeConversation = { id: string; projectId: string | null; parentConversationId?: string | null; lastActivityAt?: string | null }

/** Each mode's last settled selection; null until the mode has shown one. */
export type ChatModeSelections = Readonly<Record<ChatMode, ChatSelection | null>>

export function conversationMode(conversation: { projectId: string | null }): ChatMode {
  return conversation.projectId === null ? 'conversation' : 'coding'
}

export function otherChatMode(mode: ChatMode): ChatMode {
  return mode === 'coding' ? 'conversation' : 'coding'
}

/** The conversation a mode opens without an explicit choice (an agent change, or a restore whose
 * conversation is gone): Chat mode's ordinary conversation with the newest turn (the one the user most likely came
 * back for), or the first listed when none has a turn yet; none in Coding mode, whose conversations are chosen in
 * their project. */
export function defaultModeConversationId(conversations: readonly ModeConversation[], mode: ChatMode): string | null {
  if (mode === 'coding') return null
  const ordinary = conversations.filter((conversation) => conversationMode(conversation) === 'conversation'
    && !conversation.parentConversationId)
  let newest: ModeConversation | null = null
  for (const conversation of ordinary)
    if (conversation.lastActivityAt && (!newest || Date.parse(conversation.lastActivityAt) > Date.parse(newest.lastActivityAt!)))
      newest = conversation
  return (newest ?? ordinary[0])?.id ?? null
}

/** A subagent child is shown only inside its parent: navigating to it (a link, notification or restored selection)
 * opens the parent, in the parent's mode, with the child shown. Null when the parent is not listed. */
export function subagentNavigation<T extends ModeConversation>(conversations: readonly T[], target: T):
  { conversation: T; subagentConversationId: string | null } | null {
  if (!target.parentConversationId) return { conversation: target, subagentConversationId: null }
  const parent = conversations.find((conversation) => conversation.id === target.parentConversationId)
  return parent && !parent.parentConversationId ? { conversation: parent, subagentConversationId: target.id } : null
}

/** Both modes' selections from a restored navigation snapshot (validated when they are shown). */
export function restoredModeSelections(navigation: {
  chatMode: ChatMode
  agentId: string | null
  conversationId: string | null
  otherModeSelection: ChatSelection | null
} | null): ChatModeSelections {
  const selections: Record<ChatMode, ChatSelection | null> = { conversation: null, coding: null }
  if (!navigation) return selections
  selections[navigation.chatMode] = navigation.agentId
    ? { agentId: navigation.agentId, conversationId: navigation.conversationId } : null
  selections[otherChatMode(navigation.chatMode)] = navigation.otherModeSelection
  return selections
}

/**
 * Records the shown selection as its mode's last selection once it has settled: the agent's
 * conversation list is the reconciled one, and the conversation, if any, is in it and belongs to
 * the mode. Transient states (an agent's list loading, a navigation in flight) are not recorded,
 * so a navigation that carries the UI into the other mode keeps the mode it left as it was.
 * Returns `current` itself when nothing changes.
 */
export function recordShownSelection(current: ChatModeSelections, shown: {
  mode: ChatMode
  agentId: string | null
  conversationId: string | null
  reconciledAgentId: string | null
  conversations: readonly ModeConversation[]
}): ChatModeSelections {
  if (!shown.agentId || shown.reconciledAgentId !== shown.agentId) return current
  if (shown.conversationId !== null) {
    const conversation = shown.conversations.find((item) => item.id === shown.conversationId)
    if (!conversation || conversationMode(conversation) !== shown.mode) return current
  }
  const previous = current[shown.mode]
  if (previous?.agentId === shown.agentId && previous.conversationId === shown.conversationId) return current
  return { ...current, [shown.mode]: { agentId: shown.agentId, conversationId: shown.conversationId } }
}

export type ModeSwitchStep =
  /** Stay on the current agent and show this conversation of the mode, or its empty state. */
  | { navigate: false; conversationId: string | null }
  /** Load the agent's list, then show the conversation if it still exists in the mode (else the empty state). */
  | { navigate: true; agentId: string; conversationId: string | null }

/** What switching to `mode` shows: its last selection while that agent exists, else the mode's
 * empty state on the current agent. A known conversation must still be listed and of the mode.
 * Coding mode's empty state belongs to no agent (its rail lists every agent's projects), so it
 * never changes the agent; Chat mode's agent is its rail's agent choice. */
export function modeSwitchStep(saved: ChatSelection | null, mode: ChatMode, current: {
  agentIds: readonly string[]
  agentId: string | null
  reconciledAgentId: string | null
  conversations: readonly ModeConversation[]
}): ModeSwitchStep {
  if (!saved || !current.agentIds.includes(saved.agentId) || (mode === 'coding' && saved.conversationId === null))
    return { navigate: false, conversationId: null }
  if (saved.agentId === current.agentId) {
    if (saved.conversationId === null) return { navigate: false, conversationId: null }
    if (current.reconciledAgentId === current.agentId) {
      const conversation = current.conversations.find((item) => item.id === saved.conversationId)
      return { navigate: false, conversationId: conversation && conversationMode(conversation) === mode ? conversation.id : null }
    }
  }
  return { navigate: true, agentId: saved.agentId, conversationId: saved.conversationId }
}

/** Whether a resolved navigation target may be shown. A navigation that restores a mode's
 * selection names that mode and accepts only its conversations; any other (a notification,
 * unsent work, a created conversation) carries the UI into the target's own mode. */
export function acceptsNavigationTarget(conversation: { projectId: string | null }, expectedMode: ChatMode | undefined): boolean {
  return expectedMode === undefined || conversationMode(conversation) === expectedMode
}
