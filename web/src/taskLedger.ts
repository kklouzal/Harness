// The Task Ledger of a conversation (docs/coding.md#the-task-ledger): what the user asked for and has not got yet, and the rules
// they set, as the agent keeps them; for the lead of a coding conversation the parts of its task, with what Harness knows of
// the subagents that work on them. This module owns the strict decoder of the snapshot's `ledger` field and the words of the
// closed panel. Those of the opened one are in taskLedgerText.ts, which is loaded with it.
import { hasServerText, isOneOf, isRecord, isUuid } from './jsonValues.ts'
import { isSubagentHandle } from './subagents.ts'

/** The agent sets done, dropped, blocked and rule. An open part is `open` in a chat; for a lead's, Harness derives the others at each read. */
export const taskLedgerPartStates = ['done', 'dropped', 'blocked', 'rule', 'open', 'working', 'unmerged', 'ended', 'ready', 'waiting'] as const
export type TaskLedgerPartState = (typeof taskLedgerPartStates)[number]

export type TaskLedgerPart = {
  id: string
  title: string
  doneWhen: string | null
  /** Ids of the parts that must be done first. */
  after: string[]
  note: string | null
  state: TaskLedgerPartState
  /** Handles of the subagents given this part, oldest first; retired ones included. */
  agents: string[]
  /** Ids of the user's messages in this conversation that it comes from, oldest first. */
  messages: string[]
}

export type TaskLedger = {
  revision: number
  kind: 'chat' | 'lead'
  /** The lead's own goal; null without one, and while the user's /goal (goal.ts) stands in its place. */
  goal: string | null
  updatedAt: string
  /** Times in a row Harness sent the lead on without progress since. */
  continuations: number
  /** The setting; 0 never sends it on. */
  maximumContinuations: number
  /** Parts done or dropped that are no longer listed, and how many of them were done. */
  earlier: number
  earlierDone: number
  /** First what is not closed, in the agent's order and however many, then what is, in the order it was closed. */
  parts: TaskLedgerPart[]
}

/** The highest "times in a row" the setting takes (TaskLedgerStore.HighestMaximumContinuations). */
export const MAXIMUM_TASK_LEDGER_CONTINUATIONS = 20

// The bounds of the field (docs/api.md#the-task-ledger), in characters.
const MAX_GOAL = 4_000
const MAX_ID = 24
const MAX_TEXT = 300
const MAX_MESSAGES = 8
const PART_ID = /^[a-z0-9][a-z0-9-]*$/

const isCount = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
const isText = (value: unknown, maximum = MAX_TEXT): value is string =>
  typeof value === 'string' && value.length <= maximum && hasServerText(value)
const isPartId = (value: unknown): value is string => typeof value === 'string' && value.length <= MAX_ID && PART_ID.test(value)
const isListOf = <T,>(value: unknown, isItem: (item: unknown) => item is T): value is T[] =>
  Array.isArray(value) && value.every(isItem) && new Set(value).size === value.length

const isPart = (value: unknown): value is TaskLedgerPart => isRecord(value) && isPartId(value.id) && isText(value.title)
  && (value.doneWhen === null || isText(value.doneWhen)) && (value.note === null || isText(value.note))
  && isListOf(value.after, isPartId) && isOneOf(taskLedgerPartStates, value.state) && isListOf(value.agents, isSubagentHandle)
  && isListOf(value.messages, isUuid) && value.messages.length <= MAX_MESSAGES

/** The snapshot's field: null without a ledger. A part's `after` names other parts of the same ledger. */
export function isTaskLedger(value: unknown): value is TaskLedger | null {
  if (value === null) return true
  if (!isRecord(value) || !isCount(value.revision) || value.revision === 0 || (value.kind !== 'chat' && value.kind !== 'lead')
    || (value.goal !== null && !isText(value.goal, MAX_GOAL))
    || typeof value.updatedAt !== 'string' || !Number.isFinite(Date.parse(value.updatedAt))
    || !isCount(value.continuations) || !isCount(value.maximumContinuations)
    || value.maximumContinuations > MAXIMUM_TASK_LEDGER_CONTINUATIONS
    || !isCount(value.earlier) || !isCount(value.earlierDone) || value.earlierDone > value.earlier || !Array.isArray(value.parts) || !value.parts.every(isPart)) return false
  const ids = new Set(value.parts.map((part) => part.id))
  return ids.size === value.parts.length
    && value.parts.every((part) => part.after.every((id) => id !== part.id && ids.has(id)))
}

const inState = (parts: readonly TaskLedgerPart[], state: TaskLedgerPartState): number => parts.filter((part) => part.state === state).length

export const isClosedPart = (part: TaskLedgerPart): boolean => part.state === 'done' || part.state === 'dropped'

/** How much of a lead's task is done, out of the parts not dropped, as the agent reads it (TaskLedger.Progress); a rule is no part of it. */
export function taskLedgerProgress({ parts, earlierDone }: Pick<TaskLedger, 'parts' | 'earlierDone'>): string {
  const wanted = earlierDone + parts.length - inState(parts, 'dropped') - inState(parts, 'rule')
  return wanted === 0 ? 'no parts left' : `${earlierDone + inState(parts, 'done')} of ${wanted} done`
}

const needYou = (count: number) => count === 1 ? '1 needs you' : `${count} need you`
const highlights: Record<TaskLedger['kind'], readonly (readonly [TaskLedgerPartState, (count: number) => string])[]> = {
  chat: [['open', (count) => `${count} to do`], ['blocked', (count) => `${count} waiting`]],
  lead: [['blocked', needYou], ['working', (count) => `${count} working`], ['unmerged', (count) => `${count} not merged`],
    ['ended', (count) => `${count} to check`], ['ready', (count) => `${count} ready`]],
}

/** What the closed panel says of the ledger, most important first; it shows as many as fit on its line. */
export function taskLedgerLine({ kind, parts, earlierDone }: Pick<TaskLedger, 'kind' | 'parts' | 'earlierDone'>): { state: TaskLedgerPartState | null; text: string }[] {
  const rules = inState(parts, 'rule')
  const counts = highlights[kind].flatMap(([state, text]) => {
    const count = inState(parts, state)
    return count === 0 ? [] : [{ state, text: text(count) }]
  })
  return [
    ...(parts.length === rules ? [] : kind === 'lead' ? [{ state: null, text: taskLedgerProgress({ parts, earlierDone }) }]
      : counts.length === 0 ? [{ state: null, text: 'nothing to do' }] : []),
    ...counts,
    ...(rules === 0 ? [] : [{ state: 'rule' as const, text: rules === 1 ? '1 rule' : `${rules} rules` }]),
  ]
}
