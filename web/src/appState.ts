import { isProviderMetrics, type ProviderMetrics } from './providerTelemetry.ts'

export type ErrorChannel = 'bootstrap' | 'conversation' | 'mutation'
export type ErrorScope = { agentId?: string; conversationId?: string }
export type ScopedError = { message: string; scope?: ErrorScope }
export type ErrorChannels = Record<ErrorChannel, ScopedError | null>

export const emptyErrors = (): ErrorChannels => ({
  bootstrap: null,
  conversation: null,
  mutation: null,
})

export const toolBubblePresentation = (tool: {
  status: string
  exitCode: number | null
  providerToolName: string | null
  command: string | null
}) => {
  const name = tool.providerToolName ?? 'exec'
  const displayName = name === 'exec_interactive' ? 'interactive terminal' : name
  const phase = tool.status === 'pending'
    ? 'queued'
    : tool.status === 'running'
      ? 'executing'
      : tool.status
  return {
    ariaLabel: `${displayName} tool ${tool.status}`,
    open: tool.status !== 'succeeded',
    phaseNote: tool.status === 'pending'
      ? 'Arguments received; waiting for Harness to start this tool.'
      : tool.status === 'running'
        ? name === 'exec_interactive'
          ? 'Exchanging input and output with the run-scoped terminal now…'
          : 'Executing in Harness now…'
        : null,
    summary: `${displayName} · ${phase}${tool.exitCode !== null ? ` · exit ${tool.exitCode}` : ''}${
      tool.command && tool.command !== name ? ` · ${tool.command}` : ''
    }`,
  }
}

export const isTerminalToolStatus = (status: string): boolean =>
  status !== 'pending' && status !== 'running'

export const toolGroupPresentation = (tools: readonly { status: string }[]) => {
  const count = tools.length
  const requests = `${count} tool request${count === 1 ? '' : 's'}`
  const processing = tools.some((tool) => !isTerminalToolStatus(tool.status))
  const hasErrors = tools.some((tool) =>
    isTerminalToolStatus(tool.status) && tool.status !== 'succeeded')
  const summary = processing
    ? `Processing ${requests}…`
    : hasErrors
      ? `${requests} completed with errors`
      : `${requests} completed`
  return {
    ariaLabel: summary.replace(/…$/, ''),
    hasErrors,
    processing,
    summary,
  }
}

export const isRecentToolCompletion = (
  completedAt: string | null,
  nowMilliseconds: number,
  recentMilliseconds = 30_000,
): boolean => {
  if (!completedAt) return false
  const completedMilliseconds = Date.parse(completedAt)
  const age = nowMilliseconds - completedMilliseconds
  return Number.isFinite(completedMilliseconds) && age >= 0 && age <= recentMilliseconds
}

export function setErrorChannel(
  current: ErrorChannels,
  channel: ErrorChannel,
  error: ScopedError | null,
): ErrorChannels {
  if (current[channel] === error) return current
  return { ...current, [channel]: error }
}

export function relevantError(
  error: ScopedError | null,
  selectedAgentId: string | null,
  selectedConversationId: string | null,
): string | null {
  if (!error) return null
  if (error.scope?.agentId !== undefined && error.scope.agentId !== selectedAgentId) return null
  if (error.scope?.conversationId !== undefined &&
      error.scope.conversationId !== selectedConversationId) return null
  return error.message
}

export function selectionMatches(targetId: string, selectedId: string | null): boolean {
  return targetId === selectedId
}

export function shouldSubmitComposerKey(
  key: string,
  shiftKey: boolean,
  isComposing: boolean,
  keyCode: number,
): boolean {
  return key === 'Enter' && !shiftKey && !isComposing && keyCode !== 229
}

export type RequestGuard = ReadonlySet<string>

export function acquireRequest(current: RequestGuard, resourceId: string): RequestGuard {
  if (current.has(resourceId)) return current
  const next = new Set(current)
  next.add(resourceId)
  return next
}

export function releaseRequest(current: RequestGuard, resourceId: string): RequestGuard {
  if (!current.has(resourceId)) return current
  const next = new Set(current)
  next.delete(resourceId)
  return next
}

export type ConversationLoadState<T> = {
  initialRestPending: boolean
  pendingSnapshot: T | null
  restFailed: boolean
}

export type ConversationLoadEvent<T> =
  | { type: 'snapshot'; snapshot: T }
  | { type: 'rest-succeeded' }
  | { type: 'rest-failed' }

export type ConversationLoadTransition<T> = {
  state: ConversationLoadState<T>
  snapshotToApply: T | null
}

export function initialConversationLoad<T>(): ConversationLoadState<T> {
  return { initialRestPending: true, pendingSnapshot: null, restFailed: false }
}

export function transitionConversationLoad<T>(
  current: ConversationLoadState<T>,
  event: ConversationLoadEvent<T>,
): ConversationLoadTransition<T> {
  if (event.type === 'snapshot') {
    if (current.initialRestPending) {
      return {
        state: { ...current, pendingSnapshot: event.snapshot },
        snapshotToApply: null,
      }
    }
    return { state: current, snapshotToApply: event.snapshot }
  }

  return {
    state: {
      initialRestPending: false,
      pendingSnapshot: null,
      restFailed: event.type === 'rest-failed',
    },
    snapshotToApply: current.pendingSnapshot,
  }
}

export type ConversationResource = {
  id: string
  ownerUserId: string
  agentId: string
  title: string
}

export function reconcileConversationResource<T extends ConversationResource>(
  current: T[],
  updated: T,
  listedAgentId: string | null,
): T[] {
  if (updated.agentId !== listedAgentId) return current
  const reconciled = current.some((item) => item.id === updated.id)
    ? current.map((item) => item.id === updated.id ? updated : item)
    : [...current, updated]
  return reconciled.sort(
    (left, right) => left.title.localeCompare(right.title) || left.id.localeCompare(right.id),
  )
}

export type ConversationSelection = {
  agentId: string | null
  conversationId: string | null
  version: number
}

export function conversationSelectionMatches(
  request: ConversationSelection,
  current: ConversationSelection,
): boolean {
  return request.version === current.version && request.agentId === current.agentId &&
    request.conversationId === current.conversationId
}

export type ConversationDeletionConfirmation = {
  agentId: string
  conversationId: string
}

export type ConversationDeletionTransition = {
  confirmation: ConversationDeletionConfirmation | null
  shouldDelete: boolean
}

export function conversationDeletionConfirmationMatches(
  confirmation: ConversationDeletionConfirmation | null,
  selection: ConversationDeletionConfirmation | null,
): boolean {
  return Boolean(confirmation && selection && confirmation.agentId === selection.agentId &&
    confirmation.conversationId === selection.conversationId)
}

export function transitionConversationDeletion(
  confirmation: ConversationDeletionConfirmation | null,
  selection: ConversationDeletionConfirmation | null,
  eligible: boolean,
): ConversationDeletionTransition {
  if (!selection || !eligible) return { confirmation: null, shouldDelete: false }
  if (conversationDeletionConfirmationMatches(confirmation, selection)) {
    return { confirmation: null, shouldDelete: true }
  }
  return { confirmation: selection, shouldDelete: false }
}

export function adjacentConversationIdAfterDelete(
  conversations: readonly { id: string }[],
  deletedConversationId: string,
): string | null {
  const deletedIndex = conversations.findIndex(({ id }) => id === deletedConversationId)
  if (deletedIndex < 0) return null
  return conversations[deletedIndex + 1]?.id ?? conversations[deletedIndex - 1]?.id ?? null
}

export type SnapshotMessage = {
  id: string
  conversationId: string
  runId: string | null
  runSequence: number | null
  role: 'user' | 'assistant'
  content: string
  createdAt: string
  attachments?: SnapshotAttachment[]
}
export type SnapshotAttachment = {
  id: string
  fileName: string
  kind: 'file' | 'image' | 'video' | 'audio'
  mediaType: string | null
  previewable: boolean
  byteLength: number
  sha256: string
  workspacePath: string
  createdAt: string
}
export type SnapshotRun = {
  id: string
  ownerUserId: string
  conversationId: string
  status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled'
  createdAt: string
  startedAt: string | null
  completedAt: string | null
  error: string | null
  promptTokens: number | null
  completionTokens: number | null
  totalTokens: number | null
  cachedPromptTokens: number | null
  cacheWritePromptTokens: number | null
  providerMetrics: ProviderMetrics | null
  providerId: string
  providerName: string
  providerModel: string
  providerReasoningEffort: string | null
}
export type SnapshotReasoningMessage = {
  id: string
  conversationId: string
  runId: string
  runSequence: number
  content: string
  createdAt: string
}
export type SnapshotToolExecution = {
  id: string
  ownerUserId: string
  agentId: string
  conversationId: string
  runId: string
  sequence: number
  runSequence: number
  providerCallId: string
  providerTurnId: string | null
  providerToolName: string | null
  command: string | null
  status: 'pending' | 'running' | 'succeeded' | 'failed' | 'timed_out' | 'malformed_arguments' | 'execution_failed'
  stdout: string
  stderr: string
  error: string | null
  exitCode: number | null
  requestedAt: string
  startedAt: string | null
  completedAt: string | null
}
export type LiveToolCallStart = {
  conversationId: string
  runId: string
  sequence: number
  providerCallId: string
  name: string
}
export type SnapshotExecJob = {
  id: string
  command: string
  status: 'queued' | 'running' | 'succeeded' | 'failed' | 'timed_out' | 'cancelled' | 'execution_failed' | 'interrupted'
  createdAt: string
  startedAt: string | null
  completedAt: string | null
  exitCode: number | null
  error: string | null
  stdoutBytes: number
  stderrBytes: number
  stdoutPath: string | null
  stderrPath: string | null
}
export type SnapshotInteractiveSession = {
  sessionId: string
  agentId: string
  runId: string
  command: string
  status: 'running' | 'succeeded' | 'failed' | 'terminated' | 'timed_out' | 'output_limit_exceeded' | 'execution_failed'
  exitCode: number | null
  outputBytes: number
  rows: number
  columns: number
  startedAt: string
  completedAt: string | null
  error: string | null
}
export type SnapshotConversationCompaction = {
  id: string
  conversationId: string
  parentCompactionId: string | null
  triggerRunId: string | null
  status: 'pending' | 'succeeded' | 'failed'
  cutoffKind: 'ordinary_turn' | 'run'
  cutoffSourceId: string
  sourceUnitCount: number
  sourceUsage: number
  outputUsage: number | null
  contextUsageBefore: number | null
  contextUsageAfter: number | null
  contextUsageMaximum: number | null
  contextUsageUnit: 'tokens' | 'utf8_bytes'
  archiveContent: string | null
  recentContent: string | null
  error: string | null
  createdAt: string
  completedAt: string | null
  providerName: string
  providerModel: string
  active: boolean
}
export type ValidConversationState = {
  conversationId: string
  agentId: string
  messages: SnapshotMessage[]
  reasoningMessages: SnapshotReasoningMessage[]
  runs: SnapshotRun[]
  toolExecutions: SnapshotToolExecution[]
  execJobs: SnapshotExecJob[]
  interactiveSessions: SnapshotInteractiveSession[]
  compactions: SnapshotConversationCompaction[]
}

const runStatuses = new Set(['queued', 'running', 'succeeded', 'failed', 'cancelled'])
const toolStatuses = new Set([
  'pending', 'running', 'succeeded', 'failed', 'timed_out', 'malformed_arguments', 'execution_failed',
])
const execJobStatuses = new Set([
  'queued', 'running', 'succeeded', 'failed', 'timed_out', 'cancelled', 'execution_failed', 'interrupted',
])
const interactiveSessionStatuses = new Set([
  'running', 'succeeded', 'failed', 'terminated', 'timed_out',
  'output_limit_exceeded', 'execution_failed',
])
const compactionStatuses = new Set(['pending', 'succeeded', 'failed'])
const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value)
const isId = (value: unknown): value is string => typeof value === 'string' && value.length > 0
const isNullableString = (value: unknown): value is string | null =>
  value === null || typeof value === 'string'
const isTimestamp = (value: unknown): value is string =>
  typeof value === 'string' && value.trim() !== '' && Number.isFinite(Date.parse(value))
const isNullableTimestamp = (value: unknown): value is string | null =>
  value === null || isTimestamp(value)
const isNullableInteger = (value: unknown): value is number | null =>
  value === null || (typeof value === 'number' && Number.isInteger(value))

export function isToolCallStart(
  value: unknown,
  conversationId: string,
): value is LiveToolCallStart {
  return isRecord(value) && value.conversationId === conversationId &&
    isId(value.runId) && typeof value.sequence === 'number' &&
    Number.isSafeInteger(value.sequence) && value.sequence > 0 &&
    isId(value.providerCallId) && isId(value.name)
}

export function applyToolCallStart(
  current: LiveToolCallStart[],
  started: LiveToolCallStart,
): LiveToolCallStart[] {
  const existing = current.find((item) =>
    item.runId === started.runId && item.providerCallId === started.providerCallId)
  if (existing) return current
  return [...current, started].sort((left, right) =>
    left.sequence - right.sequence ||
    left.providerCallId.localeCompare(right.providerCallId))
}

export function retainToolCallStartsForRun(
  current: readonly LiveToolCallStart[],
  runId: string,
): LiveToolCallStart[] {
  return current.filter((started) => started.runId === runId)
}

export function reconcileToolCallStarts(
  current: readonly LiveToolCallStart[],
  tools: readonly Pick<SnapshotToolExecution, 'runId' | 'providerCallId'>[],
  runs: readonly Pick<SnapshotRun, 'id' | 'status'>[],
): LiveToolCallStart[] {
  const durable = new Set(tools.map((tool) => `${tool.runId}\0${tool.providerCallId}`))
  const activeRuns = new Set(runs
    .filter((run) => run.status === 'queued' || run.status === 'running')
    .map((run) => run.id))
  return current.filter((started) =>
    activeRuns.has(started.runId) &&
    !durable.has(`${started.runId}\0${started.providerCallId}`))
}

export function isConversationState(
  value: unknown,
  conversationId: string,
): value is ValidConversationState {
  if (!isRecord(value) || value.conversationId !== conversationId || !isId(value.agentId) ||
      !Array.isArray(value.messages) || !Array.isArray(value.runs) ||
      !Array.isArray(value.reasoningMessages) || !Array.isArray(value.toolExecutions) ||
      !Array.isArray(value.execJobs) || !Array.isArray(value.interactiveSessions) ||
      !Array.isArray(value.compactions)) return false

  const messagesValid = value.messages.every((message) => isRecord(message) &&
    isId(message.id) && message.conversationId === conversationId &&
    (message.runId === null || isId(message.runId)) &&
    isNullableInteger(message.runSequence) &&
    ((message.runId === null && message.runSequence === null) ||
      (message.runId !== null && typeof message.runSequence === 'number' && message.runSequence >= 0)) &&
    (message.role === 'user' || message.role === 'assistant') &&
    typeof message.content === 'string' && typeof message.createdAt === 'string' &&
    (message.attachments === undefined || Array.isArray(message.attachments) &&
      message.attachments.every((attachment) => isRecord(attachment) &&
        isId(attachment.id) && typeof attachment.fileName === 'string' &&
        attachment.fileName.length > 0 && isNullableString(attachment.mediaType) &&
        ['file', 'image', 'video', 'audio'].includes(attachment.kind as string) &&
        typeof attachment.previewable === 'boolean' &&
        typeof attachment.byteLength === 'number' && Number.isSafeInteger(attachment.byteLength) &&
        attachment.byteLength >= 0 && typeof attachment.sha256 === 'string' &&
        /^[0-9a-f]{64}$/.test(attachment.sha256) &&
        typeof attachment.workspacePath === 'string' && attachment.workspacePath.length > 0 &&
        typeof attachment.createdAt === 'string')))
  const runsValid = value.runs.every((run) => isRecord(run) && isId(run.id) &&
    isId(run.ownerUserId) && run.conversationId === conversationId &&
    typeof run.status === 'string' && runStatuses.has(run.status) &&
    typeof run.createdAt === 'string' && isNullableString(run.startedAt) &&
    isNullableString(run.completedAt) && isNullableString(run.error) &&
    isNullableInteger(run.promptTokens) && isNullableInteger(run.completionTokens) &&
    isNullableInteger(run.totalTokens) &&
    isNullableInteger(run.cachedPromptTokens) &&
    isNullableInteger(run.cacheWritePromptTokens) &&
    (run.providerMetrics === null || isProviderMetrics(run.providerMetrics)) &&
    isId(run.providerId) && isId(run.providerName) && isId(run.providerModel) &&
    isNullableString(run.providerReasoningEffort) &&
    ((run.promptTokens === null && run.completionTokens === null && run.totalTokens === null) ||
      (typeof run.promptTokens === 'number' && run.promptTokens >= 0 &&
       typeof run.completionTokens === 'number' && run.completionTokens >= 0 &&
       run.totalTokens === run.promptTokens + run.completionTokens)) &&
    (run.cachedPromptTokens === null ||
      (typeof run.cachedPromptTokens === 'number' && run.cachedPromptTokens >= 0 &&
       typeof run.promptTokens === 'number' && run.cachedPromptTokens <= run.promptTokens)) &&
    (run.cacheWritePromptTokens === null ||
      (typeof run.cacheWritePromptTokens === 'number' && run.cacheWritePromptTokens >= 0 &&
       typeof run.promptTokens === 'number' && run.cacheWritePromptTokens <= run.promptTokens)))
  const reasoningValid = value.reasoningMessages.every((message) => isRecord(message) &&
    isId(message.id) && message.conversationId === conversationId && isId(message.runId) &&
    typeof message.runSequence === 'number' && Number.isInteger(message.runSequence) &&
    message.runSequence >= 0 && typeof message.content === 'string' &&
    message.content.length > 0 && typeof message.createdAt === 'string')
  const execJobsValid = value.execJobs.every((job) => isRecord(job) && isId(job.id) &&
    typeof job.command === 'string' && typeof job.status === 'string' && execJobStatuses.has(job.status) &&
    isTimestamp(job.createdAt) && isNullableTimestamp(job.startedAt) &&
    isNullableTimestamp(job.completedAt) && isNullableInteger(job.exitCode) &&
    isNullableString(job.error) && typeof job.stdoutBytes === 'number' &&
    Number.isSafeInteger(job.stdoutBytes) && job.stdoutBytes >= 0 &&
    typeof job.stderrBytes === 'number' && Number.isSafeInteger(job.stderrBytes) &&
    job.stderrBytes >= 0 && isNullableString(job.stdoutPath) && isNullableString(job.stderrPath))
  const interactiveSessionsValid = value.interactiveSessions.every((session) =>
    isRecord(session) && isId(session.sessionId) && session.agentId === value.agentId &&
    isId(session.runId) && typeof session.command === 'string' && session.command.trim() !== '' &&
    typeof session.status === 'string' && interactiveSessionStatuses.has(session.status) &&
    isNullableInteger(session.exitCode) && typeof session.outputBytes === 'number' &&
    Number.isSafeInteger(session.outputBytes) && session.outputBytes >= 0 &&
    session.outputBytes <= 1_048_576 && typeof session.rows === 'number' &&
    Number.isInteger(session.rows) && session.rows >= 1 && session.rows <= 500 &&
    typeof session.columns === 'number' && Number.isInteger(session.columns) &&
    session.columns >= 1 && session.columns <= 500 && isTimestamp(session.startedAt) &&
    isNullableTimestamp(session.completedAt) && isNullableString(session.error) &&
    (session.status !== 'running' || session.completedAt === null))
  const compactionsValid = value.compactions.every((compaction) => isRecord(compaction) &&
    isId(compaction.id) && compaction.conversationId === conversationId &&
    (compaction.parentCompactionId === null || isId(compaction.parentCompactionId)) &&
    (compaction.triggerRunId === null || isId(compaction.triggerRunId)) &&
    typeof compaction.status === 'string' && compactionStatuses.has(compaction.status) &&
    (compaction.cutoffKind === 'ordinary_turn' || compaction.cutoffKind === 'run') &&
    isId(compaction.cutoffSourceId) &&
    typeof compaction.sourceUnitCount === 'number' &&
    Number.isSafeInteger(compaction.sourceUnitCount) && compaction.sourceUnitCount > 0 &&
    typeof compaction.sourceUsage === 'number' &&
    Number.isSafeInteger(compaction.sourceUsage) && compaction.sourceUsage >= 0 &&
    isNullableInteger(compaction.outputUsage) &&
    isNullableInteger(compaction.contextUsageBefore) &&
    isNullableInteger(compaction.contextUsageAfter) &&
    isNullableInteger(compaction.contextUsageMaximum) &&
    (compaction.contextUsageUnit === 'tokens' || compaction.contextUsageUnit === 'utf8_bytes') &&
    isNullableString(compaction.archiveContent) && isNullableString(compaction.recentContent) &&
    isNullableString(compaction.error) &&
    isTimestamp(compaction.createdAt) && isNullableTimestamp(compaction.completedAt) &&
    isId(compaction.providerName) && isId(compaction.providerModel) &&
    typeof compaction.active === 'boolean' &&
    (compaction.outputUsage === null || compaction.outputUsage >= 0) &&
    (compaction.contextUsageBefore === null || compaction.contextUsageBefore >= 0) &&
    (compaction.contextUsageAfter === null || compaction.contextUsageAfter >= 0) &&
    (compaction.contextUsageAfter === null ||
      (compaction.contextUsageBefore !== null &&
       compaction.contextUsageAfter < compaction.contextUsageBefore)) &&
    (compaction.contextUsageMaximum === null || compaction.contextUsageMaximum > 0) &&
    (compaction.status !== 'pending' ||
      (compaction.archiveContent === null && compaction.recentContent === null &&
       compaction.error === null && compaction.completedAt === null &&
       compaction.contextUsageAfter === null && !compaction.active)) &&
    (compaction.status !== 'succeeded' ||
      (typeof compaction.archiveContent === 'string' && typeof compaction.recentContent === 'string' &&
       compaction.error === null && isTimestamp(compaction.completedAt))) &&
    (compaction.status !== 'failed' ||
      (compaction.archiveContent === null && compaction.recentContent === null &&
       typeof compaction.error === 'string' &&
       compaction.error.length > 0 && isTimestamp(compaction.completedAt) && !compaction.active)) &&
    (!compaction.active || compaction.status === 'succeeded'))
  if (!messagesValid || !reasoningValid || !runsValid || !execJobsValid ||
      !interactiveSessionsValid || !compactionsValid)
    return false

  const runs = value.runs as SnapshotRun[]
  if (new Set(runs.map((run) => run.ownerUserId)).size > 1) return false
  const runById = new Map(runs.map((run) => [run.id, run]))
  const toolsValid = value.toolExecutions.every((tool) => {
    if (!isRecord(tool) || !isId(tool.id) || !isId(tool.ownerUserId) ||
        !isId(tool.agentId) || tool.conversationId !== conversationId ||
        !isId(tool.runId) ||
        typeof tool.sequence !== 'number' || !Number.isInteger(tool.sequence) ||
        typeof tool.runSequence !== 'number' || !Number.isInteger(tool.runSequence) || tool.runSequence < 0 ||
        !isId(tool.providerCallId) ||
        !(tool.providerTurnId === null || isId(tool.providerTurnId)) ||
        !(tool.providerToolName === null || isId(tool.providerToolName)) ||
        !isNullableString(tool.command) ||
        typeof tool.status !== 'string' || !toolStatuses.has(tool.status) ||
        typeof tool.stdout !== 'string' || typeof tool.stderr !== 'string' ||
        !isNullableString(tool.error) || !isNullableInteger(tool.exitCode) ||
        !isTimestamp(tool.requestedAt) || !isNullableTimestamp(tool.startedAt) ||
        !isNullableTimestamp(tool.completedAt)) return false

    const run = runById.get(tool.runId)
    return Boolean(run && run.ownerUserId === tool.ownerUserId && tool.agentId === value.agentId)
  })
  if (!toolsValid) return false
  return value.interactiveSessions.every((session) =>
    (runs as SnapshotRun[]).some((run) => run.id === session.runId && run.status === 'running'))
}
