import { validGoalDelivery } from './goalGuidance.ts'
import { isQueueVersion } from './serverQueue.ts'
import { isSkillChips } from './skillChips.ts'
import { hasServerText, isRecord, isServerTrimmed, isUuid } from './jsonValues.ts'
import { compareText, sortByTimestampThenId } from './timestampOrder.ts'
import { hasGoalParentCycle, validGoalReferences } from './goalReferences.ts'
import type {
  Attachment as SnapshotAttachment,
  ConversationCompaction as SnapshotConversationCompaction,
  ConversationGoalLedger as SnapshotConversationGoalLedger,
  ExecJob as SnapshotExecJob,
  InteractiveSession as SnapshotInteractiveSession,
  Message as SnapshotMessage,
  ReasoningMessage as SnapshotReasoningMessage,
  Run as SnapshotRun,
  RunProviderWait,
  ToolExecution as SnapshotToolExecution,
} from './appTypes.ts'
import { isProviderMetrics } from './providerTelemetry.ts'
import { isExecJobBase, isExecJobScheduling } from './execJobScheduling.ts'
import { isMaintenanceFailures } from './maintenanceFailures.ts'
import { isCodingSnapshot } from './codingApi.ts'
import { isSubagentList } from './subagents.ts'
import { isDeviceConfirmationList } from './deviceProtections.ts'
import { isMcpElicitationList } from './mcp.ts'
import { MAX_TOOL_OUTPUT_BYTES, withKnownToolOutput } from './toolOutput.ts'

// steered: delivered into the active run. pending: Harness owns delivery (the
// run's next tool step, or the next turn if the run ends first). next_turn: it
// already became the conversation's next turn. restart: the run was cancelled
// and the client sends the message as the next turn itself.
type SteerRunResponse = { disposition: 'steered' | 'pending' | 'next_turn' | 'restart'; queueRetained?: boolean }

const steerDispositions = new Set(['steered', 'pending', 'next_turn', 'restart'])

// A successful HTTP response is not proof of any steering disposition.
// An invalid acknowledgement must retain the original request identity for
// deliberate reconciliation, never turn the possibly applied write into a send.
export function decodeSteerRunResponse(value: unknown, conditional = false): SteerRunResponse {
  if (!isRecord(value) || typeof value.disposition !== 'string' || !steerDispositions.has(value.disposition))
    throw new Error('Steering was acknowledged, but its disposition is invalid. Resolve this attempt before sending it as a new turn.')
  if (conditional && value.disposition === 'restart') {
    if (typeof value.queueRetained !== 'boolean')
      throw new Error('The server did not confirm who holds this message. Retry the same steering request to check.')
    return { disposition: 'restart', queueRetained: value.queueRetained }
  }
  return { disposition: value.disposition as SteerRunResponse['disposition'] }
}

export class RunProviderMetricsDecodeError extends Error {
  constructor(message = 'Provider call metrics are invalid.') {
    super(message)
    this.name = 'RunProviderMetricsDecodeError'
  }
}

// Validate the telemetry boundary without changing the existing run DTO shape.
export function decodeRunProviderMetrics(value: unknown): SnapshotRun {
  if (!isRecord(value)) throw new RunProviderMetricsDecodeError('Run telemetry returned an invalid response.')
  if ('providerMetrics' in value && value.providerMetrics !== null && !isProviderMetrics(value.providerMetrics))
    throw new RunProviderMetricsDecodeError()
  return value as SnapshotRun
}

export function decodeRunsProviderMetrics(value: unknown): SnapshotRun[] {
  if (!Array.isArray(value)) throw new RunProviderMetricsDecodeError('Run telemetry returned an invalid response.')
  for (const run of value) decodeRunProviderMetrics(run)
  return value as SnapshotRun[]
}

export type EditRevision = Readonly<{ id: string; revision: number }>

// The revision belongs to the fields loaded into the editor, not its live list.
export function captureEditRevision(resource: EditRevision): EditRevision {
  return { id: resource.id, revision: resource.revision }
}

export function latestRequestGuard(generation: { current: number }, signal?: AbortSignal): () => boolean {
  const started = ++generation.current
  return () => !signal?.aborted && generation.current === started
}

export type ErrorChannel = 'bootstrap' | 'conversation' | 'mutation'
export type ErrorScope = { agentId?: string; conversationId?: string }
type ScopedError = { message: string; scope?: ErrorScope }
export type ErrorChannels = Record<ErrorChannel, ScopedError | null>

export const emptyErrors = (): ErrorChannels => ({
  bootstrap: null,
  conversation: null,
  mutation: null,
})

/** A server status (`timed_out`) as words. */
export const statusWords = (status: string): string => status.replaceAll('_', ' ')

export const toolBubblePresentation = (tool: {
  status: string
  exitCode: number | null
  providerToolName: string | null
  command: string | null
  startedAt?: string | null
  completedAt?: string | null
}) => {
  const name = tool.providerToolName ?? 'exec'
  const duration = tool.startedAt && tool.completedAt ? toolDurationText(Date.parse(tool.completedAt) - Date.parse(tool.startedAt)) : null
  const displayName = name === 'exec_interactive'
    ? 'interactive terminal'
    : name === 'playwright_page' || name === 'playwright_act' || name === 'playwright_inspect' ? 'browser' : name
  const phase = tool.status === 'pending'
    ? 'queued'
    : tool.status === 'running'
      ? 'executing'
      : statusWords(tool.status)
  return {
    ariaLabel: `${displayName} tool ${statusWords(tool.status)}`,
    open: tool.status !== 'succeeded',
    phaseNote: tool.status === 'pending'
      ? 'Arguments received; waiting for Harness to start this tool.'
      : tool.status === 'running'
        ? name === 'exec_interactive'
          ? 'Exchanging input and output with the run-scoped terminal now…'
          : 'Executing in Harness now…'
        : tool.status === 'succeeded' && name === 'exec'
          ? 'Exec request completed. Check command or background-job results and test assertions before treating the work as verified.'
          : null,
    summary: `${displayName} · ${phase}${tool.exitCode !== null ? ` · exit ${tool.exitCode}` : ''}${duration ? ` · ${duration}` : ''}${
      tool.command && tool.command !== name ? ` · ${tool.command}` : ''
    }`,
  }
}

/** How long a finished tool call ran, for its summary line; null when the times are unusable. */
export function toolDurationText(milliseconds: number): string | null {
  if (!Number.isFinite(milliseconds) || milliseconds < 0) return null
  const seconds = milliseconds / 1000
  if (seconds < 10) return `${seconds.toFixed(1)} s`
  if (seconds < 60) return `${Math.round(seconds)} s`
  const whole = Math.round(seconds)
  if (whole < 3600) return `${Math.floor(whole / 60)} min ${String(whole % 60).padStart(2, '0')} s`
  return `${Math.floor(whole / 3600)} h ${String(Math.floor(whole % 3600 / 60)).padStart(2, '0')} min`
}

export const isTerminalToolStatus = (status: string): boolean =>
  status !== 'pending' && status !== 'running'

export function reconcileToolExecutions<T extends Pick<SnapshotToolExecution, 'id' | 'requestedAt' | 'status'> & {
  stdout?: string | undefined; stderr?: string | undefined; stdoutBytes?: number | undefined; stderrBytes?: number | undefined
}>(
  current: T[], updates: T[],
): T[] {
  const merged = new Map(current.map((tool) => [tool.id, tool]))
  const phase = (tool: T) => tool.status === 'pending' ? 0 : tool.status === 'running' ? 1 : 2
  for (const update of updates) {
    const existing = merged.get(update.id)
    // Buffered snapshots can predate REST completion. A tool execution never
    // moves backwards; equal phases still accept refreshed output/metadata.
    // An update listed without output keeps the output already known for it.
    if (!existing || phase(update) >= phase(existing)) merged.set(update.id, withKnownToolOutput(existing, update))
  }
  return sortByTimestampThenId(merged.values(), (tool) => tool.requestedAt, (tool) => tool.id)
}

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

/** Sets or clears a channel. A clear that names its conversation keeps an error another conversation reported meanwhile. */
export function setErrorChannel(
  current: ErrorChannels,
  channel: ErrorChannel,
  error: ScopedError | null,
  clearedScope?: ErrorScope,
): ErrorChannels {
  const shown = current[channel]
  if (shown === error) return current
  if (error === null && clearedScope?.conversationId !== undefined && shown?.scope?.conversationId !== undefined
      && shown.scope.conversationId !== clearedScope.conversationId) return current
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

export function shouldSubmitComposerKey(
  key: string,
  shiftKey: boolean,
  isComposing: boolean,
  keyCode: number,
): boolean {
  return key === 'Enter' && !shiftKey && !isComposing && keyCode !== 229
}

/**
 * Whether a paste into the composer attaches the clipboard's files instead of inserting text. Office applications put
 * a rendered picture beside the text of copied cells or paragraphs (plain text, HTML and an image): that is a text
 * paste. A copied image (HTML without plain text) or copied files (no HTML) are attached.
 */
export function composerPasteAttachesFiles(types: readonly string[], fileCount: number, plainText: string): boolean {
  if (fileCount === 0) return false
  return !(types.includes('text/html') && plainText.trim().length > 0)
}

/** The composer's message limit (server MaxMessageLength). */
export const COMPOSER_MAX_LENGTH = 20_000

/** The remaining-length note shown from 90 % of the limit, else null. The text box stops accepting input at the limit,
 * so a paste that reached it was cut. */
export function composerLengthNote(length: number, limit = COMPOSER_MAX_LENGTH): string | null {
  if (length < limit * 0.9) return null
  return length >= limit
    ? `${limit.toLocaleString('en-US')} character limit reached. Text beyond it was not added: attach long text as a file.`
    : `${length.toLocaleString('en-US')} / ${limit.toLocaleString('en-US')} characters`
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

type ConversationLoadState<T> = {
  initialRestPending: boolean
  pendingSnapshot: T | null
  restFailed: boolean
}

type ConversationLoadEvent<T> =
  | { type: 'snapshot'; snapshot: T }
  | { type: 'rest-succeeded' }
  | { type: 'rest-failed' }

type ConversationLoadTransition<T> = {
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

type ConversationResource = {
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
    // A single-conversation response carries no list-only fields (lastActivityAt): the listed row's are kept.
    ? current.map((item) => item.id === updated.id ? { ...item, ...updated } : item)
    : [...current, updated]
  return reconciled.sort(
    (left, right) => left.title.localeCompare(right.title) || left.id.localeCompare(right.id),
  )
}

type ConversationSelection = {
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

/** The conversation shown after deleting the shown one: its neighbour in the Chat rail
 * (ordinary conversations only); none for a coding conversation, so Coding mode shows its empty
 * state rather than a conversation of the other mode. */
export function adjacentConversationIdAfterDelete(
  conversations: readonly { id: string; projectId: string | null; parentConversationId?: string | null }[],
  deletedConversationId: string,
): string | null {
  const deleted = conversations.find(({ id }) => id === deletedConversationId)
  if (!deleted || deleted.projectId !== null) return null
  const listed = conversations.filter(({ projectId, parentConversationId }) => projectId === null && !parentConversationId)
  const deletedIndex = listed.indexOf(deleted)
  return listed[deletedIndex + 1]?.id ?? listed[deletedIndex - 1]?.id ?? null
}

export type LiveToolCallStart = {
  conversationId: string
  runId: string
  sequence: number
  providerCallId: string
  name: string
}
type ValidConversationState = {
  conversationId: string
  agentId: string
  messages: SnapshotMessage[]
  reasoningMessages: SnapshotReasoningMessage[]
  runs: SnapshotRun[]
  toolExecutions: SnapshotToolExecution[]
  execJobs: SnapshotExecJob[]
  interactiveSessions: SnapshotInteractiveSession[]
  compactions: SnapshotConversationCompaction[]
  goalLedger: SnapshotConversationGoalLedger | null
  maintenanceFailures?: import('./appTypes.ts').MaintenanceFailure[]
  coverage?: import('./appTypes.ts').ConversationLiveCoverage
  targetedHistoryInvalidation?: true
  /** Absent when no steering waits on the active run (and from a server that does not list it). */
  pendingSteering?: import('./appTypes.ts').PendingSteering
  /** Absent when no message waits in the conversation's queue. */
  queuedTurns?: import('./serverQueue.ts').ServerQueuedTurn[]
  /** Present while that queue is held with no run working. */
  queueHold?: import('./serverQueue.ts').QueueHold
}

const runStatuses = new Set(['queued', 'running', 'succeeded', 'failed', 'cancelled'])
const toolStatuses = new Set([
  'pending', 'running', 'succeeded', 'failed', 'timed_out', 'malformed_arguments', 'execution_failed',
])
const interactiveSessionStatuses = new Set([
  'running', 'succeeded', 'failed', 'terminated', 'timed_out',
  'output_limit_exceeded', 'execution_failed',
])
const compactionStatuses = new Set(['pending', 'succeeded', 'failed'])

export function isConversationCompaction(compaction: unknown, conversationId: string): compaction is SnapshotConversationCompaction {
  return isRecord(compaction) &&
    isId(compaction.id) && compaction.conversationId === conversationId &&
    (compaction.parentCompactionId === null || isId(compaction.parentCompactionId)) &&
    (compaction.triggerRunId === null || isId(compaction.triggerRunId)) &&
    typeof compaction.status === 'string' && compactionStatuses.has(compaction.status) &&
    (compaction.cutoffKind === 'ordinary_turn' || compaction.cutoffKind === 'run' || compaction.cutoffKind === 'provider_turn') &&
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
    (!compaction.active || compaction.status === 'succeeded')
}

const goalLedgerStatuses = new Set(['pending', 'succeeded', 'failed'])
const goalStates = new Set(['active', 'paused', 'satisfied', 'cancelled'])
const goalDetailKinds = new Set([
  'constraint', 'acceptance', 'progress', 'blocker', 'question', 'dependency',
])
const isId = (value: unknown): value is string => typeof value === 'string' && value.length > 0
const isNullableString = (value: unknown): value is string | null =>
  value === null || typeof value === 'string'
const isTimestamp = (value: unknown): value is string =>
  typeof value === 'string' && value.trim() !== '' && Number.isFinite(Date.parse(value))
const isNullableTimestamp = (value: unknown): value is string | null =>
  value === null || isTimestamp(value)
const isNullableInteger = (value: unknown): value is number | null =>
  value === null || (typeof value === 'number' && Number.isInteger(value))

const isBoundedTrimmedText = (value: unknown, maximum: number): value is string => {
  if (typeof value !== 'string' || !hasServerText(value) || !isServerTrimmed(value)) return false
  // Ledger schema limits count Unicode scalars, not UTF-16 code units.
  let characters = 0
  for (const _character of value) {
    if (++characters > maximum) return false
  }
  return true
}

const isGoalLedger = (value: unknown): value is SnapshotConversationGoalLedger | null => {
  if (value === null) return true
  if (!isRecord(value) || !validGoalDelivery(value.delivery) || !isId(value.updateId) ||
      !Number.isSafeInteger(value.attemptRevision) || (value.attemptRevision as number) < 1 ||
      typeof value.status !== 'string' || !goalLedgerStatuses.has(value.status) ||
      typeof value.isolated !== 'boolean' || !isId(value.attemptSourceMessageId) ||
      !isTimestamp(value.attemptSourceCreatedAt) || !isNullableString(value.error) ||
      !isTimestamp(value.startedAt) || !isNullableTimestamp(value.completedAt) ||
      !isNullableString(value.providerName) || !isNullableString(value.providerModel) ||
      !isNullableInteger(value.revision) || typeof value.catchUpPending !== 'boolean' ||
      typeof value.failureHeld !== 'boolean' ||
      !(value.processedThroughMessageId === null || isId(value.processedThroughMessageId)) ||
      !isNullableTimestamp(value.processedThroughCreatedAt) ||
      ((value.processedThroughMessageId === null) !==
        (value.processedThroughCreatedAt === null)) ||
      ((value.revision === null) !== (value.ledger === null))) return false
  if (value.failureHeld && !value.catchUpPending) return false
  if (value.status === 'pending' && (value.error !== null || value.completedAt !== null) ||
      value.status === 'failed' && (value.error === null || value.completedAt === null) ||
      value.status === 'succeeded' && (value.error !== null || value.completedAt === null)) return false
  if (value.ledger === null) return true
  if (isRecord(value.ledger) && value.ledger.version === 3) {
    const ledger = value.ledger
    const uuid = (id: unknown): id is string => isUuid(id) && id !== '00000000-0000-0000-0000-000000000000'
    if (!uuid(ledger.scopeId) || !isBoundedTrimmedText(ledger.focus, 1000) ||
        !(ledger.primaryGoalId == null || uuid(ledger.primaryGoalId)) ||
        !(ledger.historyAvailable === undefined || typeof ledger.historyAvailable === 'boolean') ||
        !Array.isArray(ledger.goals) || ledger.goals.length > 128 ||
        new TextEncoder().encode(JSON.stringify(ledger)).length > 1_048_576) return false
    const parents = new Map<string, string | null>()
    const detailIds = new Set<string>()
    for (const goal of ledger.goals) {
      if (!isRecord(goal) || !validGoalReferences(goal) || !uuid(goal.id) || parents.has(goal.id) ||
          !(goal.parentId == null || uuid(goal.parentId)) ||
          !(goal.supportPending === undefined || typeof goal.supportPending === 'boolean') ||
          !isBoundedTrimmedText(goal.outcome, 49_152) || typeof goal.state !== 'string' ||
          !goalStates.has(goal.state) || !Array.isArray(goal.details)) return false
      parents.set(goal.id, goal.parentId ?? null)
      for (const detail of goal.details) {
        if (!isRecord(detail) || !uuid(detail.id) || detailIds.has(detail.id) ||
            typeof detail.kind !== 'string' || !goalDetailKinds.has(detail.kind) ||
            !isBoundedTrimmedText(detail.text, 49_152)) return false
        detailIds.add(detail.id)
      }
    }
    if (hasGoalParentCycle(parents)) return false
    return true
  }
  if (isRecord(value.ledger) && value.ledger.version !== undefined && value.ledger.version !== 0) return false
  if (!isRecord(value.ledger) || !isBoundedTrimmedText(value.ledger.focus, 500) ||
      !Array.isArray(value.ledger.goals) || value.ledger.goals.length < 1 ||
      value.ledger.goals.length > 32) return false
  return value.ledger.goals.every((goal) => isRecord(goal) &&
    isBoundedTrimmedText(goal.outcome, 500) && typeof goal.state === 'string' &&
    goalStates.has(goal.state) && Array.isArray(goal.details) && goal.details.length <= 8 &&
    goal.details.every((detail) => isRecord(detail) && typeof detail.kind === 'string' &&
      goalDetailKinds.has(detail.kind) && isBoundedTrimmedText(detail.text, 500)))
}

const isUserQuestion = (value: unknown): boolean => {
  if (!isRecord(value) || !isId(value.id) || !isServerTrimmed(value.id) ||
      value.id.length > 50 ||
      typeof value.prompt !== 'string' || !isServerTrimmed(value.prompt) ||
      value.prompt.length === 0 || value.prompt.length > 2_000 ||
      !Array.isArray(value.choices) || value.choices.length < 2 || value.choices.length > 12 ||
      typeof value.allowMultiple !== 'boolean' ||
      typeof value.allowCustomResponse !== 'boolean') return false
  const ids = new Set<string>()
  return value.choices.every((choice) => {
    if (!isRecord(choice) || !isId(choice.id) || !isServerTrimmed(choice.id) ||
        choice.id.length > 50 || ids.has(choice.id) ||
        typeof choice.label !== 'string' || !isServerTrimmed(choice.label) ||
        choice.label.length === 0 || choice.label.length > 200 ||
        !(choice.description === null ||
          typeof choice.description === 'string' && isServerTrimmed(choice.description) &&
          choice.description.length > 0 && choice.description.length <= 500)) return false
    ids.add(choice.id)
    return true
  })
}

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
    left.sequence - right.sequence || compareText(left.providerCallId, right.providerCallId))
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

const isAttachment = (attachment: unknown): attachment is SnapshotAttachment => isRecord(attachment) &&
  isId(attachment.id) && typeof attachment.fileName === 'string' &&
  attachment.fileName.length > 0 && isNullableString(attachment.mediaType) &&
  ['file', 'image', 'video', 'audio'].includes(attachment.kind as string) &&
  typeof attachment.previewable === 'boolean' &&
  typeof attachment.byteLength === 'number' && Number.isSafeInteger(attachment.byteLength) &&
  attachment.byteLength >= 0 && typeof attachment.sha256 === 'string' &&
  /^[0-9a-f]{64}$/.test(attachment.sha256) &&
  typeof attachment.workspacePath === 'string' && attachment.workspacePath.length > 0 &&
  typeof attachment.createdAt === 'string' &&
  (attachment.sourceToolExecutionId === undefined || attachment.sourceToolExecutionId === null
    || isId(attachment.sourceToolExecutionId))

// The server writes `rewound` only as true; absence means visible.
const isRewoundFlag = (value: unknown) => value === undefined || value === true

const isMessage = (message: unknown, conversationId: string): message is SnapshotMessage => isRecord(message) &&
  isId(message.id) && message.conversationId === conversationId &&
  (message.runId === null || isId(message.runId)) &&
  isNullableInteger(message.runSequence) &&
  ((message.runId === null && message.runSequence === null) ||
    (message.runId !== null && typeof message.runSequence === 'number' && message.runSequence >= 0)) &&
  (message.role === 'user' || message.role === 'assistant') &&
  (message.completionTokens === undefined || message.completionTokens === null ||
    typeof message.completionTokens === 'number' && Number.isSafeInteger(message.completionTokens) &&
    message.completionTokens >= 0) &&
  typeof message.content === 'string' && typeof message.createdAt === 'string' &&
  isRewoundFlag(message.rewound) &&
  (message.attachments === undefined || Array.isArray(message.attachments) &&
    message.attachments.every(isAttachment)) &&
  (message.skills === undefined || isSkillChips(message.skills, 12))

/** A paused run's `providerWait` (RunProviderWait on the server); the server omits it when the run is not paused. */
const isRunProviderWait = (value: unknown): value is RunProviderWait => isRecord(value) &&
  isTimestamp(value.since) && typeof value.resuming === 'boolean' &&
  (value.executionCleanup === undefined || value.executionCleanup === 'pending' || value.executionCleanup === 'blocked') &&
  isNullableTimestamp(value.outageSince) && isNullableTimestamp(value.nextAttemptAt) &&
  isNullableString(value.failure) && isNullableString(value.partialContent) && isNullableString(value.partialReasoning)

const isRun = (run: unknown, conversationId: string): run is SnapshotRun => isRecord(run) && isId(run.id) &&
  isId(run.ownerUserId) && run.conversationId === conversationId &&
  typeof run.status === 'string' && runStatuses.has(run.status) &&
  typeof run.createdAt === 'string' && isNullableString(run.startedAt) &&
  isNullableString(run.completedAt) && isNullableString(run.error) &&
  isNullableInteger(run.promptTokens) && isNullableInteger(run.completionTokens) &&
  isNullableInteger(run.totalTokens) &&
  isNullableInteger(run.cachedPromptTokens) &&
  isNullableInteger(run.cacheWritePromptTokens) &&
  (!('providerMetrics' in run) || run.providerMetrics === null || isProviderMetrics(run.providerMetrics)) &&
  isId(run.providerId) && isId(run.providerName) && isId(run.providerModel) &&
  isNullableString(run.providerReasoningEffort) &&
  (run.stopReason === undefined || run.stopReason === null || run.stopReason === 'step_limit') &&
  (run.providerWait === undefined || isRunProviderWait(run.providerWait)) &&
  (run.wake === undefined || typeof run.wake === 'boolean') &&
  ((run.promptTokens === null && run.completionTokens === null && run.totalTokens === null) ||
    (typeof run.promptTokens === 'number' && run.promptTokens >= 0 &&
     typeof run.completionTokens === 'number' && run.completionTokens >= 0 &&
     run.totalTokens === run.promptTokens + run.completionTokens)) &&
  (run.cachedPromptTokens === null ||
    (typeof run.cachedPromptTokens === 'number' && run.cachedPromptTokens >= 0 &&
     typeof run.promptTokens === 'number' && run.cachedPromptTokens <= run.promptTokens)) &&
  (run.cacheWritePromptTokens === null ||
    (typeof run.cacheWritePromptTokens === 'number' && run.cacheWritePromptTokens >= 0 &&
     typeof run.promptTokens === 'number' && run.cacheWritePromptTokens <= run.promptTokens))

// Stored reasoning is 1..1 MiB of UTF-8 (reasoning_messages_content_check).
const MAX_REASONING_BYTES = 1_048_576

/** Exactly one of `content` (snapshot/full rows) or `contentBytes` (content-less list rows). */
const isReasoningMessage = (message: unknown, conversationId: string): message is SnapshotReasoningMessage =>
  isRecord(message) &&
  isId(message.id) && message.conversationId === conversationId && isId(message.runId) &&
  typeof message.runSequence === 'number' && Number.isInteger(message.runSequence) &&
  message.runSequence >= 0 && typeof message.createdAt === 'string' && isRewoundFlag(message.rewound) &&
  (message.contentBytes === undefined
    ? typeof message.content === 'string' && message.content.length > 0
    : message.content === undefined && typeof message.contentBytes === 'number' &&
      Number.isSafeInteger(message.contentBytes) && message.contentBytes >= 1 &&
      message.contentBytes <= MAX_REASONING_BYTES)

const isToolOutputBytes = (value: unknown) => typeof value === 'number' && Number.isSafeInteger(value) &&
  value >= 0 && value <= MAX_TOOL_OUTPUT_BYTES

// Row shape only; run ownership/linkage needs the runs of the same snapshot.
const isToolExecution = (tool: unknown, conversationId: string): tool is SnapshotToolExecution =>
  isRecord(tool) && isId(tool.id) && isId(tool.ownerUserId) &&
  isId(tool.agentId) && tool.conversationId === conversationId &&
  isId(tool.runId) &&
  typeof tool.sequence === 'number' && Number.isInteger(tool.sequence) &&
  typeof tool.runSequence === 'number' && Number.isInteger(tool.runSequence) && tool.runSequence >= 0 &&
  isId(tool.providerCallId) &&
  (tool.providerTurnId === null || isId(tool.providerTurnId)) &&
  (tool.providerToolName === null || isId(tool.providerToolName)) &&
  isNullableString(tool.command) &&
  typeof tool.status === 'string' && toolStatuses.has(tool.status) &&
  (tool.stdoutBytes === undefined && tool.stderrBytes === undefined
    ? typeof tool.stdout === 'string' && typeof tool.stderr === 'string'
    // Only succeeded rows are listed without output (ToolOutputColumns on the server).
    : tool.stdout === undefined && tool.stderr === undefined && tool.status === 'succeeded' &&
      isToolOutputBytes(tool.stdoutBytes) && isToolOutputBytes(tool.stderrBytes)) &&
  isNullableString(tool.error) && isNullableInteger(tool.exitCode) &&
  isTimestamp(tool.requestedAt) && isNullableTimestamp(tool.startedAt) &&
  isNullableTimestamp(tool.completedAt) &&
  (tool.question === null || isUserQuestion(tool.question)) &&
  (tool.question === null || tool.status === 'succeeded' && tool.providerToolName === 'ask_user') &&
  isRewoundFlag(tool.rewound)

const decodeRows = <T,>(value: unknown, isRow: (row: unknown) => row is T, label: string): T[] => {
  if (!Array.isArray(value) || !value.every(isRow))
    throw new Error(`Conversation ${label} returned an invalid response.`)
  return value
}

// The REST history reads return the same row DTOs as the live snapshot (ConversationReadModels).
export const decodeConversationMessages = (value: unknown, conversationId: string): SnapshotMessage[] =>
  decodeRows(value, (row): row is SnapshotMessage => isMessage(row, conversationId), 'messages')
export const decodeConversationReasoning = (value: unknown, conversationId: string): SnapshotReasoningMessage[] =>
  decodeRows(value, (row): row is SnapshotReasoningMessage => isReasoningMessage(row, conversationId), 'reasoning')
export const decodeConversationRuns = (value: unknown, conversationId: string): SnapshotRun[] =>
  decodeRows(value, (row): row is SnapshotRun => isRun(row, conversationId), 'runs')
export const decodeConversationToolExecutions = (value: unknown, conversationId: string): SnapshotToolExecution[] =>
  decodeRows(value, (row): row is SnapshotToolExecution => isToolExecution(row, conversationId), 'tool executions')
/** GET .../pending-question: the selected conversation's exact pending question receipt, or null.
 * A receipt for another conversation, or one that is not an answerable question, is invalid. The server
 * returns the conversation's current question, which can already be a newer one than the page named
 * (a new ask_user replaced it before the attention reread): that receipt is valid, and the caller shows
 * nothing for it (earlierPendingQuestion) until the page names it. */
export function decodePendingQuestionReceipt(value: unknown, conversationId: string): SnapshotToolExecution | null {
  if (!isRecord(value) || Object.keys(value).length !== 1 || !('question' in value))
    throw new Error('The pending question receipt returned an invalid response.')
  const question = value.question
  if (question === null) return null
  if (!isToolExecution(question, conversationId) || question.question === null || question.rewound === true)
    throw new Error('The pending question receipt returned an invalid response.')
  return question
}
export const decodeStagedAttachments = (value: unknown): SnapshotAttachment[] =>
  decodeRows(value, isAttachment, 'attachments')

/** POST .../turns after a 2xx: the turn is accepted, so each part is decoded on
 * its own and a malformed part is reported (never thrown into the send-failure
 * path, which would invite a retry). Run metrics are checked first so invalid
 * telemetry keeps its specific notice. */
export function decodeAcceptedTurn(value: unknown, conversationId: string): {
  message: SnapshotMessage | null
  run: SnapshotRun | null
  problem: string | null
} {
  const turn = isRecord(value) ? value : {}
  const message = isMessage(turn.message, conversationId) && turn.message.role === 'user' ? turn.message : null
  let run: SnapshotRun | null = null
  let problem: string | null = null
  try {
    const decoded = decodeRunProviderMetrics(turn.run)
    if (isRun(decoded, conversationId)) run = decoded
    else problem = 'Turn accepted, but the returned run is invalid; awaiting refreshed run state.'
  } catch (reason) {
    if (!(reason instanceof RunProviderMetricsDecodeError)) throw reason
    problem = 'Turn accepted, but returned provider metrics are invalid; awaiting refreshed run state.'
  }
  if (!message) problem ??= 'Turn accepted, but the returned message is invalid; awaiting refreshed conversation state.'
  return { message, run, problem }
}

export function isConversationInteractiveSessions(sessions: unknown, agentId: string): sessions is SnapshotInteractiveSession[] {
  if (!Array.isArray(sessions) || sessions.length > 32) return false
  return sessions.every((session) =>
    isRecord(session) && isId(session.sessionId) && session.agentId === agentId &&
    isId(session.runId) && typeof session.command === 'string' && hasServerText(session.command) &&
    typeof session.status === 'string' && interactiveSessionStatuses.has(session.status) &&
    isNullableInteger(session.exitCode) && typeof session.outputBytes === 'number' &&
    Number.isSafeInteger(session.outputBytes) && session.outputBytes >= 0 &&
    session.outputBytes <= 1_048_576 && typeof session.rows === 'number' &&
    Number.isInteger(session.rows) && session.rows >= 1 && session.rows <= 500 &&
    typeof session.columns === 'number' && Number.isInteger(session.columns) &&
    session.columns >= 1 && session.columns <= 500 && isTimestamp(session.startedAt) &&
    isNullableTimestamp(session.completedAt) && isNullableString(session.error) &&
    (session.status !== 'running' || session.completedAt === null))
}

export function isConversationLiveCoverage(value: unknown): value is import('./appTypes.ts').ConversationLiveCoverage {
  return isRecord(value) && typeof value.messagesComplete === 'boolean' &&
    typeof value.reasoningComplete === 'boolean' && typeof value.runsComplete === 'boolean' &&
    typeof value.toolsComplete === 'boolean' && typeof value.compactionsComplete === 'boolean' && typeof value.historyComplete === 'boolean' &&
    value.historyComplete === (value.messagesComplete && value.reasoningComplete && value.runsComplete && value.toolsComplete && value.compactionsComplete)
}

/** `pendingSteering` of the live state (RunSteeringStore.ReadPendingAsync): 1 to 8 requests, never more than counted. */
const isPendingSteering = (value: unknown): value is import('./appTypes.ts').PendingSteering => isRecord(value) &&
  isId(value.runId) && typeof value.count === 'number' && Number.isSafeInteger(value.count) &&
  Array.isArray(value.requests) && value.requests.length >= 1 && value.requests.length <= 8 &&
  value.count >= value.requests.length &&
  value.requests.every((request) => isRecord(request) && isId(request.id) && isId(request.requestId) &&
    // 200 characters as the database counts them: up to 400 UTF-16 units.
    typeof request.preview === 'string' && request.preview.length <= 400 && isTimestamp(request.acceptedAt))

/** One message of the server's queue (ConversationTurnQueueService): text as a turn's, at most six staged files. */
const isServerQueuedTurn = (value: unknown): value is import('./serverQueue.ts').ServerQueuedTurn => isRecord(value) &&
  isId(value.id) && isId(value.requestId) && isId(value.runId) && isQueueVersion(value.queueVersion) && typeof value.content === 'string' &&
  value.content.length > 0 && value.content.length <= COMPOSER_MAX_LENGTH && isTimestamp(value.createdAt) &&
  Array.isArray(value.attachments) && value.attachments.length <= 6 && value.attachments.every(isAttachment) &&
  (value.skills === undefined || isSkillChips(value.skills, 3))

/** `queuedTurns` of the live state: 1 to 20 entries, each once. */
const isServerQueue = (value: unknown): value is import('./serverQueue.ts').ServerQueuedTurn[] => Array.isArray(value) &&
  value.length >= 1 && value.length <= 20 && value.every(isServerQueuedTurn) &&
  new Set(value.map((entry) => entry.id)).size === value.length &&
  new Set(value.map((entry) => entry.requestId)).size === value.length

/** A queue route's entry (PUT /queue/{id}). */
export function decodeServerQueuedTurn(value: unknown): import('./serverQueue.ts').ServerQueuedTurn {
  if (!isServerQueuedTurn(value)) throw new Error('The queue accepted the change, but returned an invalid entry. Reload to see it.')
  return value
}

/** POST /queue: the message waits (`queued`) or is a turn (`turn`, decoded by decodeAcceptedTurn). */
export function decodeQueueResponse(value: unknown): import('./serverQueue.ts').QueueResponse {
  if (isRecord(value) && value.disposition === 'queued' && isServerQueuedTurn(value.entry))
    return { disposition: 'queued', entry: value.entry }
  if (isRecord(value) && value.disposition === 'turn' && isRecord(value.turn))
    return { disposition: 'turn', turn: value.turn }
  throw new Error('The server returned an invalid result for this message. Retry sends the same request again; it is never sent twice.')
}

/** DELETE /queue/{id}: the staged files the entry held. */
export function decodeQueueDeletion(value: unknown, expected: readonly string[]): string[] {
  if (!isRecord(value) || !Array.isArray(value.attachmentIds) || value.attachmentIds.length !== expected.length
    || !value.attachmentIds.every((id, index) => id === expected[index]))
    throw new Error('The queued message was removed, but the released files could not be verified. Review staged files before removing any.')
  return value.attachmentIds
}

export function isConversationState(
  value: unknown,
  conversationId: string,
): value is ValidConversationState {
  if (!isRecord(value) || value.conversationId !== conversationId || !isId(value.agentId) ||
      !Array.isArray(value.messages) || !Array.isArray(value.runs) ||
      !Array.isArray(value.reasoningMessages) || !Array.isArray(value.toolExecutions) ||
      !Array.isArray(value.execJobs) || !Array.isArray(value.interactiveSessions) ||
      !Array.isArray(value.compactions) || !isGoalLedger(value.goalLedger) ||
      ('maintenanceFailures' in value && !isMaintenanceFailures(value.maintenanceFailures)) ||
      ('coverage' in value && !isConversationLiveCoverage(value.coverage)) ||
      ('targetedHistoryInvalidation' in value && (value.targetedHistoryInvalidation !== true || !('coverage' in value))) ||
      ('coding' in value && !isCodingSnapshot(value.coding)) ||
      ('subagents' in value && !isSubagentList(value.subagents, conversationId)) ||
      ('mcpElicitations' in value && !isMcpElicitationList(value.mcpElicitations)) ||
      ('deviceConfirmations' in value && !isDeviceConfirmationList(value.deviceConfirmations)) ||
      ('pendingSteering' in value && !isPendingSteering(value.pendingSteering)) ||
      ('queuedTurns' in value && !isServerQueue(value.queuedTurns)) ||
      ('queueHold' in value && (!('queuedTurns' in value) || (value.queueHold !== 'question' && value.queueHold !== 'stopped')))) return false

  const messagesValid = value.messages.every((message) => isMessage(message, conversationId))
  const runsValid = value.runs.every((run) => isRun(run, conversationId))
  const reasoningValid = value.reasoningMessages.every((message) => isReasoningMessage(message, conversationId))
  const execJobsValid = value.execJobs.every((job) => isExecJobBase(job) &&
    (!('scheduling' in job) || job.scheduling === null || isExecJobScheduling(job.scheduling, job.status, job.startedAt)))
  const interactiveSessionsValid = isConversationInteractiveSessions(value.interactiveSessions, value.agentId)
  const compactionsValid = value.compactions.every((compaction) => isConversationCompaction(compaction, conversationId))
  if (!messagesValid || !reasoningValid || !runsValid || !execJobsValid ||
      !interactiveSessionsValid || !compactionsValid)
    return false

  const runs = value.runs as SnapshotRun[]
  if (new Set(runs.map((run) => run.ownerUserId)).size > 1) return false
  const runById = new Map(runs.map((run) => [run.id, run]))
  const toolsValid = value.toolExecutions.every((tool) => {
    if (!isToolExecution(tool, conversationId)) return false
    const run = runById.get(tool.runId)
    return Boolean(run && run.ownerUserId === tool.ownerUserId && tool.agentId === value.agentId)
  })
  if (!toolsValid) return false
  // Sessions are listed for the running run, but when that runtime read fails the server
  // reuses the previous listing, whose run may have finished since. Require the run to be
  // present, not still running: rejecting the snapshot would stop all live updates.
  return value.interactiveSessions.every((session) => runById.has(session.runId))
}


/** Filter a reconciled collection only when its incoming membership is authoritative.
 * State reconciliation happens first so buffered rows cannot reverse terminal status. */
export function retainCoveredMembership<T extends { id: string }>(reconciled: T[], updates: T[], complete: boolean,
  acknowledged?: Pick<ReadonlySet<string>, 'has'>): T[] {
  if (!complete) return reconciled
  const ids = new Set(updates.map(row => row.id))
  return reconciled.filter(row => ids.has(row.id) || acknowledged?.has(row.id) === true)
}


/** A full read attests only versions already known when it began. Immutable row
 * replacements or insertions observed while it was pending retain their newer
 * local receipt; later reads/snapshots reconcile their membership. */
export function reconcileReadMembership<T extends { id: string }>(
  reconciled: T[], current: T[], updates: T[], atStart: ReadonlyMap<string, T>,
): T[] {
  const currentIds = new Set(current.map(row => row.id))
  const changed = new Map(current.filter(row => atStart.get(row.id) !== row).map(row => [row.id, row]))
  return retainCoveredMembership(reconciled, updates, true, changed)
    .filter(row => !atStart.has(row.id) || currentIds.has(row.id))
    .map(row => {
      const observed = changed.get(row.id)
      if (!observed) return row
      // A changed local version never suppresses a stronger lifecycle receipt
      // already selected by the domain reconciler (queued/pending < running < terminal).
      if ('status' in row && 'status' in observed && typeof row.status === 'string' && typeof observed.status === 'string') {
        const phase = (status: string) => status === 'queued' || status === 'pending' ? 0 : status === 'running' ? 1 : 2
        if (phase(row.status) > phase(observed.status)) return row
      }
      return observed
    })
}


/** A bounded stream has no revision tying absent IDs to local acknowledgements.
 * When a complete window would remove known rows, canonical reads establish that
 * deletion; ordinary updates preserve union and monotonic lifecycle knowledge. */
export function snapshotNeedsHistoryReconciliation(
  current: Pick<ValidConversationState, 'messages' | 'reasoningMessages' | 'runs' | 'toolExecutions'>,
  snapshot: ValidConversationState,
): boolean {
  const missing = (known: { id: string }[], incoming: { id: string }[]) => {
    const ids = new Set(incoming.map(row => row.id))
    return known.some(row => !ids.has(row.id))
  }
  // A newly applied rewind can also hide known rows outside the bounded window.
  const newlyRewound = (known: { id: string; rewound?: boolean }[], incoming: { id: string; rewound?: boolean }[]) => {
    const byId = new Map(known.map(row => [row.id, row]))
    return incoming.some(row => row.rewound === true && byId.has(row.id) && byId.get(row.id)!.rewound !== true)
  }
  return snapshot.coverage !== undefined && (
    snapshot.coverage.messagesComplete && missing(current.messages, snapshot.messages) ||
    snapshot.coverage.reasoningComplete && missing(current.reasoningMessages, snapshot.reasoningMessages) ||
    snapshot.coverage.runsComplete && missing(current.runs, snapshot.runs) ||
    snapshot.coverage.toolsComplete && missing(current.toolExecutions, snapshot.toolExecutions) ||
    newlyRewound(current.messages, snapshot.messages) ||
    newlyRewound(current.reasoningMessages, snapshot.reasoningMessages) ||
    newlyRewound(current.toolExecutions, snapshot.toolExecutions))
}
