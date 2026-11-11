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

type Curation = NonNullable<MemoryMaintenanceStatus['curation']>

/** The queue's state for the facts list. A queue whose oldest request waits without a recorded failure is not
 * retrying anything: the curator put the batch back because its model was busy or not answering. */
export function curationQueueLabel(curation: Pick<Curation, 'state' | 'headLastError'>): string {
  return curation.state === 'ordered_head_backoff' && curation.headLastError === null ? 'Waiting for the curator model' : curationStateLabel(curation.state)
}

/**
 * Why the oldest request waits and what happens next (state `ordered_head_backoff`), by what the server recorded for it
 * (MemoryCuratorWorker.ProcessBatchAsync):
 * - no error: the batch was put back for 30 seconds because the provider was busy or down; no attempt is counted;
 * - `provider_unavailable`: no usable curator provider; retried after 30 s more each time, 15 minutes at most, no attempt counted;
 * - anything else: a counted failure, retried the same way, marked failed after five attempts together with its batch.
 * `headLastError` is absent from an older server; the wait is then described without a cause.
 */
export function describeCurationWait(curation: Pick<Curation, 'headLastError' | 'nextRetryAt'>, now: number): string {
  const next = curation.nextRetryAt && Date.parse(curation.nextRetryAt) > now ? curation.nextRetryAt : null
  if (curation.headLastError === null)
    return 'Nothing has failed. The curator model is busy with other work or is not answering, so the curator put its batch back and looks again about every 30 seconds. No attempt is used up.'
  if (curation.headLastError === 'provider_unavailable')
    return `The curator model cannot be used: no enabled memory curator provider is set, or it does not answer. Requests stay queued and are tried again after a growing pause (30 seconds at first, 15 minutes at most)${next ? `, next at ${formatWhen(next)}` : ''}; none is lost and no attempt is used up. If this lasts, check the memory curator provider in Settings.`
  const again = `waiting to be tried again${next ? ` at ${formatWhen(next)}` : ''}. Requests are applied in order, so the others wait behind it.`
  if (curation.headLastError === undefined) return `The oldest request is ${again}`
  return `The oldest request failed (${maintenanceFailureLabel(curation.headLastError)}) and is ${again} After five failed attempts it is marked failed, with the requests curated in the same batch, and the rest continue.`
}

/** What failed requests mean and what to do about them. `breakdown` is describeCurationFailures' text. */
export function describeCurationFailed(failed: number, breakdown: string, requeueable: number = failed): string {
  const replaced = failed - requeueable
  // A failed request that a later request replaced (the same request sent again, or a correction that withdrew it)
  // is never requeued: there is nothing left to do for it.
  const superseded = replaced > 0
    ? ` ${replaced === failed ? (failed === 1 ? 'It was' : 'All were') : `${replaced.toLocaleString()} of them ${replaced === 1 ? 'was' : 'were'}`} replaced by a later request and ${replaced === 1 ? 'needs' : 'need'} nothing more.`
    : ''
  if (requeueable === 0) return `${plural(failed, 'request')} failed${breakdown ? `: ${breakdown}` : ''}.${superseded}`
  const rest = replaced === 0 ? (failed === 1 ? 'It is' : 'They are') : requeueable === 1 ? 'The other one is' : `The other ${requeueable.toLocaleString()} are`
  return `${plural(failed, 'request')} failed${breakdown ? `: ${breakdown}` : ''}.${superseded} ${rest} not tried again by ${requeueable === 1 ? 'itself' : 'themselves'}. `
    + 'A failed Remember stays findable by the agent’s memory search but is not in the Wiki; a failed Correct or Forget changed nothing. '
    + 'Fix the cause (for a provider failure, the memory curator provider in Settings), then requeue.'
}

/** The failed requests a requeue would schedule: the server's count, or (an older server) every failed one. */
export function requeueableFailed(curation: MemoryMaintenanceStatus['curation']): number {
  return curation ? curation.requeueableFailed ?? curation.failed : 0
}

/**
 * When consolidation runs next. A queued run does not start while the request queue has anything waiting, nor before
 * the night's Dreaming unless it has waited six hours (MemoryMaintenanceStore.ClaimAsync, ConsolidationOverdueInterval).
 */
export function describeConsolidationNext(status: MemoryMaintenanceStatus, now: number): string | null {
  const run = status.consolidation
  if (!run) return null
  if (run.status === 'processing') return 'Running now'
  if (run.status !== 'pending') return whenWithRelative(run.nextDueAt, now)
  const curation = status.curation
  if (curation && curation.readyExplicit + curation.readyDream + curation.delayed + curation.processing > 0)
    return 'Queued. It starts once the memory request queue is empty.'
  if (status.activeDreamTranscripts > 0) return 'Queued. It starts after tonight’s Dreaming, or six hours after it was queued if Dreaming takes longer.'
  return Date.parse(run.nextDueAt) > now ? `Queued. It is tried again at ${formatWhen(run.nextDueAt)}.` : 'Queued. It starts shortly.'
}

/** How many things on the status page need the owner to act (failed requests, quarantined index sources, failed routines). */
export function memoryAttentionCount(status: MemoryMaintenanceStatus | null): number {
  return requeueableFailed(status?.curation) + (status?.quarantinedIndexSources ?? 0)
    + (status?.dream?.status === 'failed' ? 1 : 0) + (status?.consolidation?.status === 'failed' ? 1 : 0)
}

/** The rail row's one-line summary. */
export function memoryStatusSummary(status: MemoryMaintenanceStatus | null, unavailable: boolean, now: number): string {
  if (!status) return unavailable ? 'Unavailable' : 'Loading…'
  const attention = memoryAttentionCount(status)
  const next = status.nextCycleAt ? `Dreaming ${relativeWhen(status.nextCycleAt, now)}` : `${status.dreamBacklog.toLocaleString()} awaiting Dreaming`
  return attention > 0 ? `${plural(attention, 'item')} need attention · ${next}` : `${plural(status.pageCount, 'page')} · ${next}`
}
