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

export function contextEstimateDurableSubjectMatches(
  estimateIdentity: ContextEstimateIdentity | null,
  conversationId: string | null,
  durableRevision: string,
): boolean {
  return estimateIdentity !== null
    && estimateIdentity.conversationId === conversationId
    && estimateIdentity.durableRevision === durableRevision
}

export function formatCurrentContextEstimate(estimate: ContextEstimate): string {
  const rawAvailable = Math.max(0, estimate.contextMaximum - estimate.currentPromptTokens)
  return `Current: ${estimate.currentPromptTokens.toLocaleString()} / ${estimate.contextMaximum.toLocaleString()} prompt tokens · ${rawAvailable.toLocaleString()} raw available`
}

export function contextEstimateText(
  estimate: ContextEstimate | null,
  queuedTurnCount: number,
): string | null {
  if (queuedTurnCount > 0) return 'Current exact context paused: unsent queued turns are excluded'
  if (!estimate) return null
  return formatCurrentContextEstimate(estimate)
}

export function candidateMessageLabel(
  hasCandidate: boolean,
  readyForCurrentDraft: boolean,
  estimate: ContextEstimate | null,
): string {
  if (!hasCandidate || !readyForCurrentDraft || !estimate) return 'New user message'
  return `New user message (${estimate.candidateMessageTokens.toLocaleString()} tokens)`
}
