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

export function formatContextEstimate(estimate: ContextEstimate): string {
  return `${estimate.promptTokens.toLocaleString()} / ${estimate.contextMaximum.toLocaleString()} prompt tokens · ${estimate.availableTokens.toLocaleString()} raw available`
}

export function contextEstimateText(
  estimate: ContextEstimate | null,
  queuedTurnCount: number,
  hasCandidate: boolean,
): string | null {
  if (queuedTurnCount > 0) return 'Exact estimate paused: unsent queued turns are excluded'
  if (!estimate) return null
  return `${hasCandidate ? 'With draft' : 'Current'}: ${formatContextEstimate(estimate)}`
}
