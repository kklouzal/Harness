// A conversation's team of subagents, carried by its conversation-state snapshot (`subagents`, SubagentStore.ReadListAsync
// on the server; docs/execution.md "Subagents"): every member of the whole team not yet retired, nested ones included.
// The Chat page lists them as a tree under the composer with Main first, shows a selected member's transcript read-only
// (SubagentViews.tsx), also after it retired, and the team's board and messages read-only (TeamMessages.tsx).
import { isRecord, isOneOf } from './jsonValues.ts'
import type { Run } from './appTypes.ts'

const subagentStatuses = ['queued', 'running', 'waiting', 'finished', 'failed', 'cancelled', 'retired'] as const
export type SubagentStatus = typeof subagentStatuses[number]
/** Main's status adds idle (no run yet); its waiting means no parent run is active while a child still works. */
export type MainStatus = SubagentStatus | 'idle'
/** What a waiting member waits for: a message answering its question, its own subagents' reports, or a command that moved to the
 * background. */
const waitingReasons = ['reply', 'children', 'command'] as const
type WaitingFor = typeof waitingReasons[number]
/** The deepest nesting the server allows (SubagentSettings maxDepth's maximum): 1 means created by Main. */
const MAX_SUBAGENT_DEPTH = 4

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
  /** The member that created it; null when the viewed conversation (Main) did. */
  parentHandle: string | null
  /** 1 (created by Main) to MAX_SUBAGENT_DEPTH. */
  depth: number
  /** Set exactly while its status is waiting. */
  waitingFor: WaitingFor | null
  /** An isolated (worktree) member's branch, its state (active; parked or deleted once it retired) and its work not yet
   * merged into the parent's branch; null (or absent) for a member sharing its parent's workspace. */
  branch?: string | null
  branchStatus?: BranchStatus | null
  unmerged?: UnmergedWork | null
}

export const branchStatuses = ['active', 'parked', 'abandoned', 'merged'] as const
export type BranchStatus = typeof branchStatuses[number]
export type UnmergedWork = { commits: number; files: number; insertions: number; deletions: number }

/** `teamMessagesVersion` changes exactly when the Team messages view's newest page would read differently
 * (SubagentStore.ReadListAsync): the view rereads on its change, not on every snapshot. */
export type SubagentList = { items: Subagent[]; truncated: boolean; teamMessagesVersion: string
  /** With a team token budget set: the members' tokens in the main conversation's current turn, and the budget. */
  teamTokens?: TeamTokenUse | null
  /** Main is quiet since it was stopped: no report starts it before the next message (docs/execution.md#after-a-stop). */
  mainStopped?: boolean }
export type TeamTokenUse = { used: number; budget: number }
const isTeamTokenUse = (value: unknown): value is TeamTokenUse => isRecord(value) && isCount(value.used) && isCount(value.budget) && value.budget > 0

/** The heading's budget text and whether it is used up (members are then stopped and creation refused). */
export function teamBudgetLabel(use: TeamTokenUse): { text: string; exhausted: boolean } {
  return { text: `turn budget ${tokenCountLabel(use.used)} / ${tokenCountLabel(use.budget)} tok`, exhausted: use.used >= use.budget }
}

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
export const isSubagentHandle = (value: unknown): value is string => typeof value === 'string' && HANDLE.test(value)
const isCount = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
/** The server's member branch shape (SubagentWorktrees.MemberBranchName). */
const MEMBER_BRANCH = /^harness\/sub\/[a-z0-9][a-z0-9-]{0,62}\/[a-z][a-z0-9-]{0,22}[0-9]$/
const isUnmerged = (value: unknown): value is UnmergedWork => isRecord(value) && isCount(value.commits) && isCount(value.files)
  && isCount(value.insertions) && isCount(value.deletions)
// The title column bounds Unicode characters (code points, as subagent create validates them), not UTF-16 units.
const codePoints = (value: string): number => [...value].length

function isSubagent(value: unknown, parentConversationId: string): value is Subagent {
  return isRecord(value) && isId(value.id) && isId(value.conversationId) && value.conversationId !== parentConversationId
    && isSubagentHandle(value.handle)
    && typeof value.title === 'string' && value.title.length > 0 && codePoints(value.title) <= MAX_TITLE_CHARACTERS
    && isOneOf(subagentStatuses, value.status) && isTimestamp(value.createdAt)
    && isNullableTimestamp(value.startedAt) && isNullableTimestamp(value.completedAt) && isNullableTimestamp(value.retiresAt)
    && isCount(value.promptTokens) && isCount(value.completionTokens)
    && (value.outputTokensPerSecond === null
      || (typeof value.outputTokensPerSecond === 'number' && Number.isFinite(value.outputTokensPerSecond) && value.outputTokensPerSecond >= 0))
    && (value.error === null || (typeof value.error === 'string' && value.error.length <= MAX_ERROR_CHARACTERS))
    && typeof value.depth === 'number' && Number.isInteger(value.depth) && value.depth >= 1 && value.depth <= MAX_SUBAGENT_DEPTH
    // Created by Main exactly at depth 1; a nested member names another member as its parent.
    && (value.depth === 1 ? value.parentHandle === null
      : isSubagentHandle(value.parentHandle) && value.parentHandle !== value.handle)
    && (value.status === 'waiting' ? isOneOf(waitingReasons, value.waitingFor) : value.waitingFor === null)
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

/** At most the server's bound of valid members, each member, conversation and handle once; a listed parent is one level up. */
function isSubagentItems(items: unknown, parentConversationId: string): items is Subagent[] {
  if (!Array.isArray(items) || items.length > MAX_LISTED_SUBAGENTS || !items.every(item => isSubagent(item, parentConversationId))
    || new Set(items.map(item => item.id)).size !== items.length
    || new Set(items.map(item => item.conversationId)).size !== items.length) return false
  const depths = new Map(items.map(item => [item.handle, item.depth]))
  return depths.size === items.length
    && items.every(item => item.parentHandle === null || !depths.has(item.parentHandle) || depths.get(item.parentHandle) === item.depth - 1)
}

/** The server's marker: opaque, compared only for change; bounded so a snapshot cannot carry an arbitrary string. */
const MAX_TEAM_MESSAGES_VERSION = 100

/** The snapshot's `subagents` section: bounded, newest first, each member once, none retired. */
export function isSubagentList(value: unknown, parentConversationId: string): value is SubagentList {
  if (!isRecord(value) || typeof value.truncated !== 'boolean' || !isSubagentItems(value.items, parentConversationId)
    || typeof value.teamMessagesVersion !== 'string' || value.teamMessagesVersion.length === 0
    || value.teamMessagesVersion.length > MAX_TEAM_MESSAGES_VERSION
    || value.items.length === 0 || value.items.some(item => item.status === 'retired')
    || !(value.teamTokens === undefined || value.teamTokens === null || isTeamTokenUse(value.teamTokens))
    || !(value.mainStopped === undefined || typeof value.mainStopped === 'boolean')) return false
  const items = value.items
  return items.every((item, index) => index === 0 || Date.parse(items[index - 1]!.createdAt) >= Date.parse(item.createdAt))
}

/** Queued or running: work that will report by itself (what Main waits for). */
export const isActiveSubagent = (status: MainStatus): boolean => status === 'queued' || status === 'running'

/** The server's active states (docs/execution.md "States"): queued, running and waiting. A waiting member has not ended;
 * it holds its place in the team until a reply or its own subagents' reports resume it. */
export const isLiveSubagent = (status: MainStatus): boolean => isActiveSubagent(status) || status === 'waiting'

/** At work, and not merely ending: one that was stopped or failed stays `running` until that is settled. */
export const isWorkingSubagent = (item: Pick<Subagent, 'status' | 'error'>): boolean =>
  isLiveSubagent(item.status) && !(item.status === 'running' && item.error !== null)

/**
 * Main's entry: the parent's active run, else waiting while a listed child still works (its report will resume the
 * parent, unless it was stopped), else the latest run's outcome, else idle.
 */
export function mainStatus(latestRun: Pick<Run, 'status'> | null, activeRun: Pick<Run, 'status'> | null,
  subagents: readonly Pick<Subagent, 'status'>[], stopped = false): MainStatus {
  if (activeRun) return activeRun.status === 'queued' ? 'queued' : 'running'
  if (!stopped && subagents.some(item => isActiveSubagent(item.status))) return 'waiting'
  return childRunStatus(latestRun) ?? 'idle'
}

/** What the page says while the subagents of a stopped main agent go on. */
export const stillWorkingText = (working: number): string =>
  `Stopped. ${working === 1 ? '1 subagent is' : `${working} subagents are`} still working; Stop all, below, stops ${working === 1 ? 'it' : 'them'} too.`

const statusLabels: Record<MainStatus, string> = {
  idle: 'Idle', queued: 'Queued', running: 'Running', waiting: 'Waiting', finished: 'Finished', failed: 'Failed', cancelled: 'Cancelled',
  retired: 'Retired',
}
export const subagentStatusLabel = (status: MainStatus): string => statusLabels[status]

/** How the listed members stand, for the closed list: the states that occur. Failures are not among them, because they have a button there. */
export function subagentCounts(subagents: readonly Pick<Subagent, 'status'>[]): { state: 'working' | 'waiting' | 'done' | 'stopped'; text: string }[] {
  const count = (...statuses: SubagentStatus[]) => subagents.filter(item => statuses.includes(item.status)).length
  return ([['working', count('running')], ['waiting', count('queued', 'waiting')], ['done', count('finished', 'retired')], ['stopped', count('cancelled')]] as const)
    .filter(([, number]) => number > 0).map(([state, number]) => ({ state, text: `${number} ${state}` }))
}

/** A member's place in the team tree: its nesting level as shown (orphans at the top) and, for an orphan, its unlisted parent. */
type SubagentTreeEntry = { subagent: Subagent; level: number; orphanOf: string | null }

/**
 * The listed team as a tree, flattened in display order: members Main created, and members whose parent is not listed
 * (retired, or beyond the list's bound), at the top level newest first, each followed by its own members newest first.
 * The decoder's depth invariant (a listed parent is one level up) keeps it acyclic.
 */
export function subagentTree(items: readonly Subagent[]): SubagentTreeEntry[] {
  const handles = new Set(items.map(item => item.handle))
  const children = new Map<string, Subagent[]>()
  for (const item of items) if (item.parentHandle !== null && handles.has(item.parentHandle))
    children.set(item.parentHandle, [...children.get(item.parentHandle) ?? [], item])
  const entries: SubagentTreeEntry[] = []
  const visit = (subagent: Subagent, level: number, orphanOf: string | null) => {
    entries.push({ subagent, level, orphanOf })
    for (const child of children.get(subagent.handle) ?? []) visit(child, level + 1, null)
  }
  for (const item of items) {
    if (item.parentHandle === null) visit(item, 1, null)
    else if (!handles.has(item.parentHandle)) visit(item, 1, item.parentHandle)
  }
  return entries
}

/**
 * Why an ended member stopped, in a few words for the team list, from the server's reason (SubagentStore: UserStoppedReason,
 * BudgetReason, the time limit, ParentCancelledReason, a stopped parent run). Null for any other error: the entry's title
 * and the member's banner carry the full text.
 */
export function subagentEndReason(item: Pick<Subagent, 'status' | 'error'>): string | null {
  if ((item.status !== 'cancelled' && item.status !== 'failed') || !item.error) return null
  if (item.error === 'Stopped by the user.') return 'stopped by you'
  if (item.error.startsWith("Stopped: the team's token budget")) return 'token budget used up'
  if (item.error === 'Subagent activation exceeded its time limit.') return 'time limit'
  if (item.error === 'Cancelled by its parent.') return 'by its parent'
  if (item.error.startsWith('Parent run failed, was cancelled')) return 'its parent stopped'
  return null
}

/** Waiting's short reason in the list: what the member waits for. */
export const waitingForLabel = (waitingFor: WaitingFor): string =>
  waitingFor === 'reply' ? 'reply' : waitingFor === 'command' ? 'a command' : 'its subagents'

/**
 * What waiting means for each kind of entry (shown as the status's title): Main (member null) waits for reports; a member
 * for its parent's reply, its own subagents' reports or its command; one shown outside the list (its reason unknown) for any.
 */
export function subagentStatusDescription(status: MainStatus, member: Pick<Subagent, 'parentHandle' | 'waitingFor'> | 'unknown' | null): string | undefined {
  if (status !== 'waiting') return undefined
  if (member === null) return 'Waiting for subagent reports; they resume the main conversation automatically.'
  if (member === 'unknown') return 'Waits for a reply to its question, for its own subagents’ reports, or for a command that runs in the background.'
  if (member.waitingFor === 'children') return 'Waits for the reports of its own subagents.'
  if (member.waitingFor === 'command') return 'Waits for a command that runs in the background.'
  return `Asked ${member.parentHandle ?? 'the main conversation'} a question and waits for its reply.`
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
    /\[Harness (?:subagent result|event part \d+ of \d+)\]\r?\nSubagent: ([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[a-z][a-z0-9-]{0,22}[0-9])$/gim)]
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
