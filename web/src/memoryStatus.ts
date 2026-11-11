// Wording for the Memory status page: when Dreaming next reviews a conversation and why not
// sooner, what the nightly routines and the request queue are doing, and how much needs the
// owner's attention. Pure functions over the maintenance and index status; the page renders them.
import type { DreamRunState, MemoryMaintenanceStatus } from './appTypes.ts'
import { maintenanceFailureLabel } from './wikiMaintenanceLabels.ts'

type Transcript = MemoryMaintenanceStatus['transcripts'][number]
type Routine = NonNullable<MemoryMaintenanceStatus['dream']>

const plural = (count: number, one: string, many = `${one}s`) => `${count.toLocaleString()} ${count === 1 ? one : many}`

/** A date and time in the viewer's locale and zone, without seconds. */
export function formatWhen(iso: string): string {
  return new Date(iso).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' })
}

const relativeUnits: readonly [Intl.RelativeTimeFormatUnit, number][] = [['day', 86_400_000], ['hour', 3_600_000], ['minute', 60_000]]

/** "in 5 hours", "2 days ago"; under a minute either way is "now". */
export function relativeWhen(iso: string, now: number): string {
  const delta = Date.parse(iso) - now
  for (const [unit, size] of relativeUnits)
    if (Math.abs(delta) >= size) return new Intl.RelativeTimeFormat('en-US', { numeric: 'always' }).format(Math.round(delta / size), unit)
  return 'now'
}

const whenWithRelative = (iso: string, now: number) => `${formatWhen(iso)} (${relativeWhen(iso, now)})`

/** The stage a conversation's open pages are waiting for: the earliest one. */
function nextReviewNumber(transcript: Transcript): number {
  return transcript.stageOnePages > 0 ? 1 : transcript.stageTwoPages > 0 ? 2 : 3
}

export type DreamWait = { when: string; why: string; tone: 'active' | 'waiting' | 'problem' }

/** When Dreaming next reviews this conversation, and why then. `null` from an older server that sends no forecast. */
export function describeDreamWait(transcript: Transcript, messageAgeHours: number, now: number): DreamWait | null {
  const state: DreamRunState | undefined = transcript.nextRunState
  if (state === undefined) return null
  const at = transcript.nextRunAt ? whenWithRelative(transcript.nextRunAt, now) : null
  const waiting = (why: string): DreamWait => ({ when: at ?? 'Not scheduled', why, tone: 'waiting' })
  switch (state) {
    case 'running': return { when: 'Now', why: 'Being reviewed now.', tone: 'active' }
    case 'queued': return { when: 'Queued', why: 'Tonight’s review is queued; conversations are reviewed one at a time.', tone: 'active' }
    case 'due': return { when: 'Within a minute', why: 'Due now; the next scheduling check starts the review.', tone: 'active' }
    case 'after_failure': return {
      when: at ?? 'Next midnight',
      why: `The last review failed${transcript.lastRunError ? ` (${maintenanceFailureLabel(transcript.lastRunError)})` : ''}; it is tried again at the next midnight.`,
      tone: 'problem',
    }
    case 'message_age': return waiting(transcript.newMessagesEligibleAt
      ? `Its new messages are less than ${messageAgeHours} hours old; the first is old enough at ${formatWhen(transcript.newMessagesEligibleAt)} and is reviewed at the midnight after.`
      : `Its new messages are less than ${messageAgeHours} hours old.`)
    case 'next_midnight': return waiting(`New messages passed ${messageAgeHours} hours after today’s review time; they are reviewed at the next midnight.`)
    case 'next_stage': return waiting(`Review ${nextReviewNumber(transcript)} of 3 runs one night after the previous review.`)
    case 'none': return { when: 'Not scheduled', why: 'Nothing is due; the remaining messages wait for an earlier review to be recorded.', tone: 'waiting' }
  }
}

const waitOrder: Record<DreamRunState, number> = { running: 0, queued: 1, due: 2, after_failure: 3, next_stage: 4, next_midnight: 4, message_age: 4, none: 5 }

/** The conversations in the order a reader cares about: at work now, then failed, then by the next review (soonest first),
 * then by title. The server lists them by title; an older server's list (no forecast) keeps that order. */
export function sortDreamTranscripts(transcripts: readonly Transcript[]): Transcript[] {
  if (transcripts.some((transcript) => transcript.nextRunState === undefined)) return [...transcripts]
  return [...transcripts].sort((left, right) =>
    waitOrder[left.nextRunState!] - waitOrder[right.nextRunState!]
    || (left.nextRunAt ? Date.parse(left.nextRunAt) : 0) - (right.nextRunAt ? Date.parse(right.nextRunAt) : 0)
    || left.title.localeCompare(right.title) || left.conversationId.localeCompare(right.conversationId))
}

/** What a conversation still has waiting, in words. */
export function describeDreamBacklog(transcript: Transcript): string {
  const parts = [plural(transcript.backlogMessages, 'message')]
  if (transcript.newMessages !== undefined && transcript.newMessages > 0 && transcript.newMessages < transcript.backlogMessages)
    parts.push(`${transcript.newMessages.toLocaleString()} not yet reviewed`)
  else if (transcript.newMessages !== undefined && transcript.newMessages === transcript.backlogMessages && transcript.backlogMessages > 0)
    parts.push('none reviewed yet')
  return parts.join(' · ')
}

const routineState: Record<Routine['status'], string> = { pending: 'Queued', processing: 'Running now', succeeded: 'Finished', failed: 'Failed' }

/** One line for a nightly routine's latest run. */
export function describeRoutine(routine: Routine | null, now: number): string {
  if (!routine) return 'Has not run yet.'
  const parts = [routineState[routine.status]]
  if (routine.status === 'failed' && routine.lastError) parts[0] = `Failed: ${maintenanceFailureLabel(routine.lastError)}`
  if (routine.completedAt && routine.status !== 'pending' && routine.status !== 'processing') parts.push(whenWithRelative(routine.completedAt, now))
  parts.push(routine.callLimit === null ? plural(routine.providerCalls, 'model call') : `${routine.providerCalls} of ${routine.callLimit} model calls`)
  return parts.join(' · ')
}

/** The next start of the nightly cycle, with the server's zone when known. */
export function describeNextCycle(status: MemoryMaintenanceStatus, now: number): string | null {
  if (!status.nextCycleAt) return null
  return `${whenWithRelative(status.nextCycleAt, now)}${status.maintenanceTimeZone ? `, midnight ${status.maintenanceTimeZone} time` : ''}`
}

const curationStates: Record<string, string> = {
  idle: 'Nothing waiting',
  ready: 'Waiting for the curator',
  processing: 'Curating now',
  ordered_head_backoff: 'Waiting to retry',
}

/** The request queue's state in words; an unknown state is shown as sent, without underscores. */
export function curationStateLabel(state: string): string {
  return Object.hasOwn(curationStates, state) ? curationStates[state]! : state.replaceAll('_', ' ')
}

/** How many things on the status page need the owner to act (failed requests, quarantined index sources, failed routines). */
export function memoryAttentionCount(status: MemoryMaintenanceStatus | null): number {
  return (status?.curation?.failed ?? 0) + (status?.quarantinedIndexSources ?? 0)
    + (status?.dream?.status === 'failed' ? 1 : 0) + (status?.consolidation?.status === 'failed' ? 1 : 0)
}

/** The rail row's one-line summary. */
export function memoryStatusSummary(status: MemoryMaintenanceStatus | null, unavailable: boolean, now: number): string {
  if (!status) return unavailable ? 'Unavailable' : 'Loading…'
  const attention = memoryAttentionCount(status)
  const next = status.nextCycleAt ? `Dreaming ${relativeWhen(status.nextCycleAt, now)}` : `${status.dreamBacklog.toLocaleString()} awaiting Dreaming`
  return attention > 0 ? `${plural(attention, 'item')} need attention · ${next}` : `${plural(status.pageCount, 'page')} · ${next}`
}
