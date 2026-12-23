// The task ledger of a coding conversation (docs/coding.md#the-task-ledger): the parts of the whole task as its lead keeps
// them, with what Harness knows of the subagents that work on them. This module owns the strict decoder of the snapshot's
// `taskLedger` field and the words the ledger is shown in.
import { hasServerText, isOneOf, isRecord } from './jsonValues.ts'
import { isSubagentHandle } from './subagents.ts'

/** The lead sets done, dropped and blocked; for an open part Harness derives the others at each read. */
export const taskLedgerPartStates = ['done', 'dropped', 'blocked', 'working', 'unmerged', 'ended', 'ready', 'waiting'] as const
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
}

export type TaskLedger = {
  revision: number
  goal: string
  updatedAt: string
  /** Times in a row Harness sent the lead on without progress since. */
  continuations: number
  /** The setting; 0 never sends it on. */
  maximumContinuations: number
  /** In the lead's order. */
  parts: TaskLedgerPart[]
}

/** The highest "times in a row" the setting takes (TaskLedgerStore.HighestMaximumContinuations). */
export const MAXIMUM_TASK_LEDGER_CONTINUATIONS = 20

// The bounds of TaskLedger.cs, in characters.
const MAX_PARTS = 40
const MAX_GOAL = 600
const MAX_ID = 24
const MAX_TITLE = 100
const MAX_TEXT = 200
const PART_ID = /^[a-z0-9][a-z0-9-]*$/

const isCount = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
const isText = (value: unknown, maximum: number): value is string =>
  typeof value === 'string' && value.length <= maximum && hasServerText(value)
const isPartId = (value: unknown): value is string => typeof value === 'string' && value.length <= MAX_ID && PART_ID.test(value)
const isListOf = <T,>(value: unknown, isItem: (item: unknown) => item is T): value is T[] =>
  Array.isArray(value) && value.every(isItem) && new Set(value).size === value.length

const isPart = (value: unknown): value is TaskLedgerPart => isRecord(value) && isPartId(value.id) && isText(value.title, MAX_TITLE)
  && (value.doneWhen === null || isText(value.doneWhen, MAX_TEXT)) && (value.note === null || isText(value.note, MAX_TEXT))
  && isListOf(value.after, isPartId) && isOneOf(taskLedgerPartStates, value.state) && isListOf(value.agents, isSubagentHandle)

/** The snapshot's field: null without a ledger. A part's `after` names other parts of the same ledger. */
export function isTaskLedger(value: unknown): value is TaskLedger | null {
  if (value === null) return true
  if (!isRecord(value) || !isCount(value.revision) || value.revision === 0 || !isText(value.goal, MAX_GOAL)
    || typeof value.updatedAt !== 'string' || !Number.isFinite(Date.parse(value.updatedAt))
    || !isCount(value.continuations) || !isCount(value.maximumContinuations)
    || value.maximumContinuations > MAXIMUM_TASK_LEDGER_CONTINUATIONS
    || !Array.isArray(value.parts) || value.parts.length > MAX_PARTS || !value.parts.every(isPart)) return false
  const ids = new Set(value.parts.map((part) => part.id))
  return ids.size === value.parts.length
    && value.parts.every((part) => part.after.every((id) => id !== part.id && ids.has(id)))
}

const isClosed = (part: TaskLedgerPart): boolean => part.state === 'done' || part.state === 'dropped'

/** How much is done, out of the parts not dropped. */
export function taskLedgerProgress(parts: readonly TaskLedgerPart[]): string {
  const wanted = parts.filter((part) => part.state !== 'dropped')
  return wanted.length === 0 ? 'no parts left' : `${wanted.filter((part) => part.state === 'done').length} of ${wanted.length} done`
}

/** What matters now, most urgent first; the closed ledger shows as many as fit on its line. */
export function taskLedgerHighlights(parts: readonly TaskLedgerPart[]): { state: TaskLedgerPartState; text: string }[] {
  const highlights: readonly (readonly [TaskLedgerPartState, (count: number) => string])[] = [
    ['blocked', (count) => count === 1 ? '1 needs you' : `${count} need you`],
    ['working', (count) => `${count} working`],
    ['unmerged', (count) => `${count} not merged`],
    ['ended', (count) => `${count} to check`],
    ['ready', (count) => `${count} ready`],
  ]
  return highlights.flatMap(([state, text]) => {
    const count = parts.filter((part) => part.state === state).length
    return count === 0 ? [] : [{ state, text: text(count) }]
  })
}

const listed = (items: readonly string[]): string =>
  items.length < 2 ? items.join('') : `${items.slice(0, -1).join(', ')} and ${items[items.length - 1]}`

/** A part's state in words. A waiting part names those it waits for by their place in the list. */
export function taskLedgerPartLabel(part: TaskLedgerPart, parts: readonly TaskLedgerPart[]): string {
  switch (part.state) {
    case 'done': return 'Done'
    case 'dropped': return 'Dropped'
    case 'blocked': return 'Needs you'
    case 'working': return 'Working'
    case 'unmerged': return 'Not merged'
    case 'ended': return 'Needs checking'
    case 'ready': return 'Ready'
    case 'waiting': {
      const places = parts.flatMap((other, index) => part.after.includes(other.id) && !isClosed(other) ? [String(index + 1)] : [])
      return places.length === 0 ? 'Waiting' : `Waiting for ${places.length === 1 ? 'part' : 'parts'} ${listed(places)}`
    }
  }
}

/** Says that Harness, not the user, sent the lead back to work; null when it did not since the last progress. */
export function taskLedgerContinuationText({ continuations, maximumContinuations }:
  Pick<TaskLedger, 'continuations' | 'maximumContinuations'>): string | null {
  if (continuations === 0) return null
  const sent = `Harness sent the agent back to work ${continuations === 1 ? 'once' : `${continuations} times in a row`}`
  // Set to never since: neither a finished part nor a message brings it back.
  if (maximumContinuations === 0) return `${sent}.`
  // A limit lowered since says nothing about the times already counted.
  if (maximumContinuations < continuations) return `${sent}. It will not do so again until a part is finished or you write.`
  const limited = `${sent}, of at most ${maximumContinuations}${continuations === 1 && maximumContinuations > 1 ? ' times in a row' : ''}.`
  return continuations < maximumContinuations ? limited : `${limited} It will not do so again until a part is finished or you write.`
}
