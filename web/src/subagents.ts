// A conversation's team of subagents, carried by its conversation-state snapshot (`subagents`, SubagentStore.ReadListAsync
// on the server; docs/execution.md "Subagents"): every member not yet retired. The Chat page lists them under the composer
// with Main first and shows a selected member's transcript read-only (SubagentViews.tsx), also after it retired.
import { isRecord, isOneOf } from './jsonValues.ts'
import type { Run } from './appTypes.ts'

export const subagentStatuses = ['queued', 'running', 'waiting', 'finished', 'failed', 'cancelled', 'retired'] as const
export type SubagentStatus = typeof subagentStatuses[number]
/** Main's status adds idle (no run yet); its waiting means no parent run is active while a child still works. */
export type MainStatus = SubagentStatus | 'idle'

export type Subagent = {
  /** The member's ID. */
  id: string
  /** The member's conversation: its transcript and live stream. */
  conversationId: string
  /** Its name in the team, as the agents address it and its reports name it (e.g. parser-audit-2). */
  handle: string
  title: string
  status: SubagentStatus
  createdAt: string
  /** Its first activation's start, and its latest activation's end. */
  startedAt: string | null
  completedAt: string | null
  /** When an ended member retires if nothing wakes it first; null while it is active or retired. */
  retiresAt: string | null
  /** Provider tokens of all its activations. */
  promptTokens: number
  completionTokens: number
  /** Derived output phase average of its latest provider call; null when unknown. */
  outputTokensPerSecond: number | null
  error: string | null
  /** An isolated (worktree) member's branch, its state (active; parked or deleted once it retired) and its work not yet
   * merged into the parent's branch; null (or absent) for a member sharing its parent's workspace. */
  branch?: string | null
  branchStatus?: BranchStatus | null
  unmerged?: UnmergedWork | null
}

export const branchStatuses = ['active', 'parked', 'abandoned', 'merged'] as const
export type BranchStatus = typeof branchStatuses[number]
export type UnmergedWork = { commits: number; files: number; insertions: number; deletions: number }

export type SubagentList = { items: Subagent[]; truncated: boolean }

/** The server's bounds (SubagentStore.MaximumListed, MaximumListedErrorCharacters, the title column). */
export const MAX_LISTED_SUBAGENTS = 32
const MAX_ERROR_CHARACTERS = 500
const MAX_TITLE_CHARACTERS = 100

const isTimestamp = (value: unknown): value is string =>
  typeof value === 'string' && value.length <= 40 && Number.isFinite(Date.parse(value))
const isNullableTimestamp = (value: unknown): value is string | null => value === null || isTimestamp(value)
const isId = (value: unknown): value is string => typeof value === 'string' && value.length > 0
/** The server's handle shape (SubagentTools.IsHandle): a lowercase slug ending in the team's number. */
const HANDLE = /^[a-z][a-z0-9-]{0,22}[0-9]$/
const isCount = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
/** The server's member branch shape (SubagentWorktrees.MemberBranchName). */
const MEMBER_BRANCH = /^harness\/sub\/[a-z0-9][a-z0-9-]{0,62}\/[a-z][a-z0-9-]{0,22}[0-9]$/
const isUnmerged = (value: unknown): value is UnmergedWork => isRecord(value) && isCount(value.commits) && isCount(value.files)
  && isCount(value.insertions) && isCount(value.deletions)
// The title column bounds Unicode characters (code points, as subagent_create validates them), not UTF-16 units.
const codePoints = (value: string): number => [...value].length

function isSubagent(value: unknown, parentConversationId: string): value is Subagent {
  return isRecord(value) && isId(value.id) && isId(value.conversationId) && value.conversationId !== parentConversationId
    && typeof value.handle === 'string' && HANDLE.test(value.handle)
    && typeof value.title === 'string' && value.title.length > 0 && codePoints(value.title) <= MAX_TITLE_CHARACTERS
    && isOneOf(subagentStatuses, value.status) && isTimestamp(value.createdAt)
    && isNullableTimestamp(value.startedAt) && isNullableTimestamp(value.completedAt) && isNullableTimestamp(value.retiresAt)
    && isCount(value.promptTokens) && isCount(value.completionTokens)
    && (value.outputTokensPerSecond === null
      || (typeof value.outputTokensPerSecond === 'number' && Number.isFinite(value.outputTokensPerSecond) && value.outputTokensPerSecond >= 0))
    && (value.error === null || (typeof value.error === 'string' && value.error.length <= MAX_ERROR_CHARACTERS))
    && (value.branch === undefined || value.branch === null || (typeof value.branch === 'string' && MEMBER_BRANCH.test(value.branch)))
    && (value.branchStatus === undefined || value.branchStatus === null || isOneOf(branchStatuses, value.branchStatus))
    && (value.unmerged === undefined || value.unmerged === null || isUnmerged(value.unmerged))
}

/** An isolated member's branch state for the team list: its unmerged work, parked, or nothing left to merge. */
export function subagentBranchLabel(item: Pick<Subagent, 'branch' | 'branchStatus' | 'unmerged'>): string | null {
  if (!item.branch) return null
  if (item.branchStatus === 'parked') return 'branch parked'
  if (item.branchStatus === 'abandoned' || item.branchStatus === 'merged') return 'branch deleted'
  if (!item.unmerged) return 'nothing to merge'
  return `${item.unmerged.files} ${item.unmerged.files === 1 ? 'file' : 'files'} unmerged`
}

/** At most the server's bound of valid members, each member, conversation and handle once. */
function isSubagentItems(items: unknown, parentConversationId: string): items is Subagent[] {
  return Array.isArray(items) && items.length <= MAX_LISTED_SUBAGENTS && items.every(item => isSubagent(item, parentConversationId))
    && new Set(items.map(item => item.id)).size === items.length
    && new Set(items.map(item => item.conversationId)).size === items.length
    && new Set(items.map(item => item.handle)).size === items.length
}

/** The snapshot's `subagents` section: bounded, newest first, each member once, none retired. */
export function isSubagentList(value: unknown, parentConversationId: string): value is SubagentList {
  if (!isRecord(value) || typeof value.truncated !== 'boolean' || !isSubagentItems(value.items, parentConversationId)
    || value.items.length === 0 || value.items.some(item => item.status === 'retired')) return false
  const items = value.items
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
  return childRunStatus(latestRun) ?? 'idle'
}

const statusLabels: Record<MainStatus, string> = {
  idle: 'Idle', queued: 'Queued', running: 'Running', waiting: 'Waiting', finished: 'Finished', failed: 'Failed', cancelled: 'Cancelled',
  retired: 'Retired',
}
export const subagentStatusLabel = (status: MainStatus): string => statusLabels[status]

/** What waiting means for each kind of entry (shown as the status's title). */
export function subagentStatusDescription(status: MainStatus, main: boolean): string | undefined {
  if (status !== 'waiting') return undefined
  return main ? 'Waiting for subagent reports; they resume the main conversation automatically.'
    : 'Asked the main conversation a question and waits for its reply.'
}

/** The children one transcript row refers to (GET /api/conversations/{id}/subagents): any status, newest first. */
export function decodeLinkedSubagents(value: unknown, parentConversationId: string): Subagent[] {
  if (!isRecord(value) || !isSubagentItems(value.items, parentConversationId))
    throw new Error('The subagent lookup returned an invalid response.')
  return value.items
}

/** The team tools whose succeeded rows refer to members (SubagentStore.ReadLinkedAsync), and those of older transcripts. */
const subagentToolNames = ['subagent', 'team', 'subagent_create', 'subagent_status', 'subagent_cancel', 'subagent_wait'] as const
export const isSubagentTool = (name: string | null): name is typeof subagentToolNames[number] => isOneOf(subagentToolNames, name)

/** The members whose reports a parent message carries: Harness writes each as "[Harness subagent result]\nSubagent: <handle>"
 * (SubagentStore.ReconcileAsync; older reports name a UUID); several can share a wake turn. */
export function subagentReportIds(content: string): string[] {
  const ids = [...content.matchAll(
    /\[Harness subagent result\]\r?\nSubagent: ([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[a-z][a-z0-9-]{0,22}[0-9])$/gim)]
    .map(match => match[1]!.toLowerCase())
  return [...new Set(ids)]
}

/** A compact token count for the team list: 950, 12.3k, 1.25M. */
export function tokenCountLabel(value: number): string {
  if (value < 1_000) return String(value)
  if (value < 1_000_000) return `${Number((value / 1_000).toFixed(1))}k`
  return `${Number((value / 1_000_000).toFixed(2))}M`
}

/** A child conversation's title without the "[Subagent] " prefix its creation gives it. */
export const subagentConversationTitle = (title: string): string => title.replace(/^\[Subagent\] /, '')

/** A member's status from its own latest run when no list or lookup supplied one: the run's outcome. */
export function childRunStatus(run: Pick<Run, 'status'> | null): SubagentStatus | null {
  if (!run) return null
  return run.status === 'succeeded' ? 'finished' : run.status
}
