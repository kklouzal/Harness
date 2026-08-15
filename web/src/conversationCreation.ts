export type CreatedConversation = {
  id: string
  agentId: string
}

export type CreatedConversationNavigation = {
  agentId: string
  conversationId: string
  reloadCurrentAgent: boolean
}

export type ConversationCreationRequest = {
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
