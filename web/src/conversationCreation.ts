export type CreatedConversation = {
  id: string
  agentId: string
}

export type CreatedConversationNavigation = {
  agentId: string
  conversationId: string
  reloadCurrentAgent: boolean
}

export function createdConversationNavigation(
  requestedAgentId: string,
  currentAgentId: string | null,
  created: CreatedConversation,
): CreatedConversationNavigation | null {
  if (created.agentId !== requestedAgentId) return null
  return {
    agentId: requestedAgentId,
    conversationId: created.id,
    reloadCurrentAgent: currentAgentId === requestedAgentId,
  }
}
