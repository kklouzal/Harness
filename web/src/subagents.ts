// A conversation's subagents, carried by its conversation-state snapshot (`subagents`, SubagentStore.ReadListAsync on
// the server; docs/execution.md "Subagents" defines which children are listed). The Chat page lists them under the
// composer with Main first and shows a selected child's transcript read-only (SubagentViews.tsx).
import { isRecord, isOneOf } from './jsonValues.ts'
import { tokensPerSecondLabel } from './providerTelemetry.ts'
import type { Run } from './appTypes.ts'

export const subagentStatuses = ['queued', 'running', 'waiting', 'completed', 'failed', 'cancelled'] as const
export type SubagentStatus = typeof subagentStatuses[number]
/** Main's status adds idle (no run yet); its waiting means no parent run is active while a child still works. */
export type MainStatus = SubagentStatus | 'idle'

export type Subagent = {
  /** The delegation's ID, which is also the child's run ID. */
  id: string
  /** The child conversation: its transcript and live stream. */
  conversationId: string
  title: string
  status: SubagentStatus
  createdAt: string
  startedAt: string | null
  completedAt: string | null
  /** Derived output phase average of the child's latest provider call; null when unknown. */
  outputTokensPerSecond: number | null
  error: string | null
}

export type SubagentList = { items: Subagent[]; truncated: boolean }

/** The server's bounds (SubagentStore.MaximumListed, MaximumListedErrorCharacters, the title column). */
export const MAX_LISTED_SUBAGENTS = 32
const MAX_ERROR_CHARACTERS = 500
const MAX_TITLE_CHARACTERS = 100

const isTimestamp = (value: unknown): value is string =>
  typeof value === 'string' && value.length <= 40 && Number.isFinite(Date.parse(value))
const isNullableTimestamp = (value: unknown): value is string | null => value === null || isTimestamp(value)
const isId = (value: unknown): value is string => typeof value === 'string' && value.length > 0
// The title column bounds Unicode characters (code points, as subagent_create validates them), not UTF-16 units.
const codePoints = (value: string): number => [...value].length

function isSubagent(value: unknown, parentConversationId: string): value is Subagent {
  return isRecord(value) && isId(value.id) && isId(value.conversationId) && value.conversationId !== parentConversationId
    && typeof value.title === 'string' && value.title.length > 0 && codePoints(value.title) <= MAX_TITLE_CHARACTERS
    && isOneOf(subagentStatuses, value.status) && isTimestamp(value.createdAt)
    && isNullableTimestamp(value.startedAt) && isNullableTimestamp(value.completedAt)
    && (value.outputTokensPerSecond === null
      || (typeof value.outputTokensPerSecond === 'number' && Number.isFinite(value.outputTokensPerSecond) && value.outputTokensPerSecond >= 0))
    && (value.error === null || (typeof value.error === 'string' && value.error.length <= MAX_ERROR_CHARACTERS))
}

/** The snapshot's `subagents` section: bounded, newest first, each child once. */
export function isSubagentList(value: unknown, parentConversationId: string): value is SubagentList {
  if (!isRecord(value) || typeof value.truncated !== 'boolean' || !Array.isArray(value.items)
    || value.items.length === 0 || value.items.length > MAX_LISTED_SUBAGENTS
    || !value.items.every(item => isSubagent(item, parentConversationId))) return false
  const items = value.items as Subagent[]
  if (new Set(items.map(item => item.id)).size !== items.length
    || new Set(items.map(item => item.conversationId)).size !== items.length) return false
  return items.every((item, index) => index === 0 || Date.parse(items[index - 1]!.createdAt) >= Date.parse(item.createdAt))
}

export const isActiveSubagent = (status: MainStatus): boolean => status === 'queued' || status === 'running'

/**
 * Main's entry: the parent's active run, else waiting while a listed child still works (its report will resume the
 * parent), else the latest run's outcome, else idle.
 */
export function mainStatus(latestRun: Pick<Run, 'status'> | null, activeRun: Pick<Run, 'status'> | null,
  subagents: readonly Pick<Subagent, 'status'>[]): MainStatus {
  if (activeRun) return activeRun.status === 'queued' ? 'queued' : 'running'
  if (subagents.some(item => isActiveSubagent(item.status))) return 'waiting'
  if (!latestRun) return 'idle'
  return latestRun.status === 'succeeded' ? 'completed' : latestRun.status === 'failed' ? 'failed'
    : latestRun.status === 'cancelled' ? 'cancelled' : latestRun.status
}

const statusLabels: Record<MainStatus, string> = {
  idle: 'Idle', queued: 'Queued', running: 'Running', waiting: 'Waiting', completed: 'Completed', failed: 'Failed', cancelled: 'Cancelled',
}
export const subagentStatusLabel = (status: MainStatus): string => statusLabels[status]

/** What waiting means for each kind of entry (shown as the status's title). */
export function subagentStatusDescription(status: MainStatus, main: boolean): string | undefined {
  if (status !== 'waiting') return undefined
  return main ? 'Waiting for subagent reports; they resume the main conversation automatically.'
    : 'Finished by asking the main conversation a question; the main conversation decides how to continue.'
}

/** The entry's rate: the latest provider call's derived output phase average, or an em dash when unknown. */
export const subagentRateLabel = (rate: number | null | undefined): string => rate == null ? '—' : tokensPerSecondLabel(rate)

/** The children one transcript row refers to (GET /api/conversations/{id}/subagents): any status, newest first. */
export function decodeLinkedSubagents(value: unknown, parentConversationId: string): Subagent[] {
  if (!isRecord(value) || !Array.isArray(value.items) || value.items.length > MAX_LISTED_SUBAGENTS
    || !value.items.every(item => isSubagent(item, parentConversationId))
    || new Set((value.items as Subagent[]).map(item => item.id)).size !== value.items.length)
    throw new Error('The subagent lookup returned an invalid response.')
  return value.items as Subagent[]
}

/** The subagent controls whose succeeded rows refer to children (SubagentStore.ReadLinkedAsync). */
export const subagentToolNames = ['subagent_create', 'subagent_status', 'subagent_cancel', 'subagent_wait'] as const
export const isSubagentTool = (name: string | null): name is typeof subagentToolNames[number] => isOneOf(subagentToolNames, name)

/** The delegations whose reports a parent message carries: Harness writes each as
 * "[Harness subagent result]\nSubagent: <id>" (SubagentStore.ReconcileAsync); several can share a wake turn. */
export function subagentReportIds(content: string): string[] {
  const ids = [...content.matchAll(/\[Harness subagent result\]\r?\nSubagent: ([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})/gi)]
    .map(match => match[1]!.toLowerCase())
  return [...new Set(ids)]
}

/** A child conversation's title without the "[Subagent] " prefix its creation gives it. */
export const subagentConversationTitle = (title: string): string => title.replace(/^\[Subagent\] /, '')

/** A child's status from its own run when the parent no longer lists it: the run's outcome, waiting when it
 * ended by asking the parent a question (its last succeeded tool is a projected question). */
export function childRunStatus(run: Pick<Run, 'id' | 'status'> | null, askedQuestion: boolean): SubagentStatus | null {
  if (!run) return null
  if (run.status === 'succeeded') return askedQuestion ? 'waiting' : 'completed'
  return run.status
}
