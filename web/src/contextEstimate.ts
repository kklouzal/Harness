export type ContextEstimate = {
  contextMaximum: number
  promptTokens: number
  currentPromptTokens: number
  candidateMessageTokens: number
  availableTokens: number
}

export type ContextEstimateIdentity = {
  sequence: number
  conversationId: string
  candidateMessage: string | null
  durableRevision: string
}

export function normalizeCandidateMessage(draft: string): string | null {
  return draft.trim().length === 0 ? null : draft
}

export function contextEstimateIdentityMatches(
  request: ContextEstimateIdentity,
  current: ContextEstimateIdentity,
): boolean {
  return request.sequence === current.sequence
    && request.conversationId === current.conversationId
    && request.candidateMessage === current.candidateMessage
    && request.durableRevision === current.durableRevision
}

export function contextEstimateSubjectMatches(
  estimateIdentity: ContextEstimateIdentity | null,
  conversationId: string | null,
  candidateMessage: string | null,
  durableRevision: string,
): boolean {
  return estimateIdentity !== null
    && estimateIdentity.conversationId === conversationId
    && estimateIdentity.candidateMessage === candidateMessage
    && estimateIdentity.durableRevision === durableRevision
}

export function candidateMessageLabel(
  hasCandidate: boolean,
  readyForCurrentDraft: boolean,
  estimate: ContextEstimate | null,
): string {
  if (!hasCandidate || !readyForCurrentDraft || !estimate) return 'New user message'
  return `New user message (${estimate.candidateMessageTokens.toLocaleString()} tokens)`
}
