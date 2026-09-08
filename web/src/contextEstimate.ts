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
  resumeRunId?: string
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
    && request.resumeRunId === current.resumeRunId
}

export function contextEstimateSubjectMatches(
  estimateIdentity: ContextEstimateIdentity | null,
  conversationId: string | null,
  candidateMessage: string | null,
  durableRevision: string,
  resumeRunId?: string,
): boolean {
  return estimateIdentity !== null
    && estimateIdentity.conversationId === conversationId
    && estimateIdentity.candidateMessage === candidateMessage
    && estimateIdentity.durableRevision === durableRevision
    && estimateIdentity.resumeRunId === resumeRunId
}

export function contextEstimateDurableSubjectMatches(
  estimateIdentity: ContextEstimateIdentity | null,
  conversationId: string | null,
  durableRevision: string,
  resumeRunId?: string,
): boolean {
  return estimateIdentity !== null
    && estimateIdentity.conversationId === conversationId
    && estimateIdentity.durableRevision === durableRevision
    && estimateIdentity.resumeRunId === resumeRunId
}

export function formatContextPercentage(currentPromptTokens: number, contextMaximum: number): string {
  if (currentPromptTokens === 0 || contextMaximum <= 0) return '0%'
  const percentage = currentPromptTokens / contextMaximum * 100
  if (percentage < 0.1) return '<0.1%'
  if (percentage === 100) return '100%'
  return `${percentage.toLocaleString(undefined, { maximumFractionDigits: 1, minimumFractionDigits: 1 })}%`
}

export function formatCurrentContextEstimate(estimate: ContextEstimate): string {
  return `Stored context ${estimate.currentPromptTokens.toLocaleString()} / ${estimate.contextMaximum.toLocaleString()} tokens (${formatContextPercentage(estimate.currentPromptTokens, estimate.contextMaximum)})`
}

type ContextEstimateStatus = 'pending' | 'loading' | 'unavailable'

export function composerContextStatus(
  estimate: ContextEstimate | null,
  estimateMatchesDurableContext: boolean,
  status: ContextEstimateStatus,
  queuedTurnCount: number,
  queueError: string | null,
): string {
  const readiness = queueError
    ? `${queuedTurnCount} queued · send failed: ${queueError}`
    : queuedTurnCount > 0
      ? `${queuedTurnCount} queued`
      : 'Ready'
  if (estimate && estimateMatchesDurableContext) {
    const exclusion = queuedTurnCount > 0 ? '; queued turns excluded' : ''
    return `${readiness} · ${formatCurrentContextEstimate(estimate)}${exclusion}`
  }
  if (queuedTurnCount > 0) return `${readiness} · Stored context pending; queued turns excluded`
  if (status === 'loading') return `${readiness} · Stored context loading…`
  if (status === 'unavailable') return `${readiness} · Stored context unavailable`
  return `${readiness} · Stored context pending…`
}

export function candidateMessageLabel(
  hasCandidate: boolean,
  readyForCurrentDraft: boolean,
  estimate: ContextEstimate | null,
): string {
  if (!hasCandidate || !readyForCurrentDraft || !estimate) return 'New user message'
  return `New user message (${estimate.candidateMessageTokens.toLocaleString()} tokens)`
}
