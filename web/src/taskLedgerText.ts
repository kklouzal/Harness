// The words of the opened Task Ledger (TaskLedgerBody.tsx). They are loaded with it, so the closed line does not wait for them.
import type { TaskLedger, TaskLedgerPart } from './taskLedger.ts'

const isClosed = (part: TaskLedgerPart): boolean => part.state === 'done' || part.state === 'dropped'

const listed = (items: readonly string[]): string =>
  items.length < 2 ? items.join('') : `${items.slice(0, -1).join(', ')} and ${items[items.length - 1]}`

/** A part's state in words. A waiting part names those it waits for by their place in the list. */
export function taskLedgerPartLabel(part: TaskLedgerPart, parts: readonly TaskLedgerPart[]): string {
  switch (part.state) {
    case 'done': return 'Done'
    case 'dropped': return 'Dropped'
    case 'rule': return 'Rule'
    case 'open': return 'To do'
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

/** What Correct puts into the message box, for the user to go on with. */
export const taskLedgerCorrectionText = (part: TaskLedgerPart): string => `About the task ledger, "${part.title}": `
