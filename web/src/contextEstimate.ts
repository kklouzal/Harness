import type { Agent, Conversation, ConversationCompaction, ConversationGoalLedger, Message, Run, RuntimeSettings, ToolExecution } from './appTypes.ts'
import type { ProviderRecord } from './providerRegistry.ts'
import { toolOutputBytes } from './toolOutput.ts'

/** The settings a context estimate depends on; the safe bootstrap carries them for every account. */
export type ContextSettings = Pick<RuntimeSettings, 'revision' | 'goalLedgerMode'>

type SourceValue = string | number | boolean | null | readonly SourceValue[]
export type ContextEstimateSource = readonly SourceValue[]

// This is an immutable witness of the inputs visible in this tab, not a server
// revision or proof of invisible skill-delivery / other-tab changes. Copy only
// durable source/control values: token deltas and telemetry do not cause counts.
export function captureContextEstimateSource(input: {
  agent: Agent | null
  conversation: Conversation | null
  provider: ProviderRecord | null
  settings: ContextSettings | null
  messages: readonly Message[]
  tools: readonly ToolExecution[]
  runs: readonly Run[]
  compactions: readonly ConversationCompaction[]
  goals: ConversationGoalLedger | null
  acknowledgedControlRevision?: number
}): ContextEstimateSource {
  const { agent, conversation, provider, settings, messages, tools, runs, compactions, goals } = input
  return [
    input.acknowledgedControlRevision ?? 0,
    agent ? [agent.id, agent.systemPrompt] : null,
    conversation ? [conversation.id, conversation.agentId, conversation.providerId, conversation.selectedModel, conversation.reasoningEffort] : null,
    provider ? [provider.id, provider.type, provider.baseUrl, provider.model, provider.enabled, provider.requestTimeoutSeconds,
      Object.entries(provider.configuration).sort(([a], [b]) => a < b ? -1 : a > b ? 1 : 0).map(([key, value]) => [key, value])] : null,
    settings ? [settings.revision, settings.goalLedgerMode] : null,
    messages.map((message) => [message.id, message.runId, message.runSequence, message.role, message.content, message.createdAt,
      (message.attachments ?? []).map((attachment) => [attachment.id, attachment.fileName, attachment.kind, attachment.mediaType,
        attachment.byteLength, attachment.sha256, attachment.workspacePath])]),
    // Output by UTF-8 size: the same for a row listed with its output and without it.
    tools.map((tool) => {
      const { stdoutBytes, stderrBytes } = toolOutputBytes(tool)
      return [tool.id, tool.runId, tool.runSequence, tool.providerCallId, tool.providerTurnId,
        tool.providerToolName, tool.command, tool.status, stdoutBytes, stderrBytes, tool.error, tool.exitCode,
        tool.requestedAt, tool.completedAt]
    }),
    runs.map((run) => [run.id, run.status]),
    compactions.map((compaction) => [compaction.id, compaction.status, compaction.active, compaction.activeKnown ?? true,
      compaction.parentCompactionId, compaction.cutoffKind, compaction.cutoffSourceId,
      compaction.archiveContent, compaction.recentContent, compaction.completedAt]),
    goals?.delivery && goals.delivery.retainedBytes > 0
      ? [goals.delivery.windowId, goals.delivery.deliveredRevision, goals.delivery.retainedBytes, goals.delivery.retentionUnknown]
      : goals?.ledger ? [goals.ledger.scopeId ?? null, goals.ledger.version ?? null,
      goals.ledger.primaryGoalId ?? null, goals.ledger.focus, goals.ledger.goals.map((goal) => [
        goal.id ?? null, goal.goalRef ?? null, goal.parentId ?? null, goal.parentRef ?? null,
        goal.constraintRefs?.slice() ?? [], goal.outcome, goal.state, goal.supportPending ?? false,
        goal.details.map((detail) => [detail.id ?? null, detail.detailRef ?? null, detail.relatedGoalRef ?? null,
          detail.kind, detail.text, detail.supportPending ?? false]),
      ])] : null,
  ]
}

export function contextEstimateSourcesEqual(left: ContextEstimateSource | null, right: ContextEstimateSource | null): boolean {
  if (left === right) return true
  if (left === null || right === null || left.length !== right.length) return false
  for (let i = 0; i < left.length; i++) {
    const a = left[i], b = right[i]
    if (Array.isArray(a) || Array.isArray(b)) {
      if (!Array.isArray(a) || !Array.isArray(b) || !contextEstimateSourcesEqual(a, b)) return false
    } else if (a !== b) return false
  }
  return true
}

export type ContextEstimate = {
  contextMaximum: number
  promptTokens: number
  currentPromptTokens: number
  candidateMessageTokens: number
  availableTokens: number
}

export function decodeContextEstimate(value: unknown): ContextEstimate {
  if (value === null || typeof value !== 'object' || Array.isArray(value)) throw new Error('Context estimate is invalid.')
  const record = value as Record<string, unknown>
  const fields = ['contextMaximum', 'promptTokens', 'currentPromptTokens', 'candidateMessageTokens', 'availableTokens'] as const
  if (fields.some((field) => !Number.isSafeInteger(record[field])
      || (record[field] as number) < -2_147_483_648 || (record[field] as number) > 2_147_483_647))
    throw new Error('Context estimate is invalid.')
  const estimate = record as ContextEstimate
  if (estimate.contextMaximum <= 0 || estimate.promptTokens < 0 || estimate.currentPromptTokens < 0
      || estimate.availableTokens !== Math.max(0, estimate.contextMaximum - estimate.promptTokens)
      || estimate.candidateMessageTokens !== estimate.promptTokens - estimate.currentPromptTokens)
    throw new Error('Context estimate is inconsistent.')
  return { contextMaximum: estimate.contextMaximum, promptTokens: estimate.promptTokens,
    currentPromptTokens: estimate.currentPromptTokens, candidateMessageTokens: estimate.candidateMessageTokens,
    availableTokens: estimate.availableTokens }
}

export type ContextEstimateIdentity = {
  sequence: number
  conversationId: string
  candidateMessage: string | null
  source: ContextEstimateSource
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
    && contextEstimateSourcesEqual(request.source, current.source)
    && request.resumeRunId === current.resumeRunId
}

export function contextEstimateSubjectMatches(
  estimateIdentity: ContextEstimateIdentity | null,
  conversationId: string | null,
  candidateMessage: string | null,
  source: ContextEstimateSource,
  resumeRunId?: string,
): boolean {
  return estimateIdentity !== null
    && estimateIdentity.conversationId === conversationId
    && estimateIdentity.candidateMessage === candidateMessage
    && contextEstimateSourcesEqual(estimateIdentity.source, source)
    && estimateIdentity.resumeRunId === resumeRunId
}

export function contextEstimateDurableSubjectMatches(
  estimateIdentity: ContextEstimateIdentity | null,
  conversationId: string | null,
  source: ContextEstimateSource,
  resumeRunId?: string,
): boolean {
  return estimateIdentity !== null
    && estimateIdentity.conversationId === conversationId
    && contextEstimateSourcesEqual(estimateIdentity.source, source)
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
  return `Stored context snapshot ${estimate.currentPromptTokens.toLocaleString()} / ${estimate.contextMaximum.toLocaleString()} tokens (${formatContextPercentage(estimate.currentPromptTokens, estimate.contextMaximum)})`
}

type ContextEstimateStatus = 'pending' | 'loading' | 'unavailable'

export function composerContextStatus(
  estimate: ContextEstimate | null,
  estimateMatchesDurableContext: boolean,
  status: ContextEstimateStatus,
  queuedTurnCount: number,
  queueError: string | null,
  /** What the conversation is doing instead of being ready for a turn (a run, a pause, a compaction), or null. */
  activity: string | null = null,
  /** The server's reason for an unavailable estimate, when it gave one. */
  unavailableReason: string | null = null,
): string {
  const readiness = queueError
    ? `${queuedTurnCount} queued · send failed: ${queueError}`
    : queuedTurnCount > 0
      ? `${activity ? `${activity} · ` : ''}${queuedTurnCount} queued`
      : activity ?? 'Ready'
  if (estimate && estimateMatchesDurableContext) {
    const exclusion = queuedTurnCount > 0 ? '; queued turns excluded' : ''
    return `${readiness} · ${formatCurrentContextEstimate(estimate)}${exclusion}`
  }
  if (queuedTurnCount > 0) return `${readiness} · Stored context pending; queued turns excluded`
  if (status === 'loading') return `${readiness} · Stored context loading…`
  if (status === 'unavailable') return `${readiness} · Stored context unavailable${unavailableReason ? `: ${unavailableReason}` : ''}`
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
