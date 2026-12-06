import type { ProviderOutage, RunProviderWait } from './appTypes.ts'
import { isRecord } from './jsonValues.ts'

// Pause on provider outage (docs/providers.md#provider-outages): the web shows a
// paused run's status row and the reply kept from before the disconnect. These
// helpers are pure so the row's clock and the menu's read stay testable.

/** A whole-second span for the status row: "45 s", "2 min 15 s", "1 h 3 min". */
export function formatWaitDuration(milliseconds: number): string {
  const seconds = Math.max(0, Math.floor(milliseconds / 1000))
  const hours = Math.floor(seconds / 3600)
  const minutes = Math.floor(seconds / 60) % 60
  if (hours > 0) return `${hours} h ${minutes} min`
  if (minutes > 0) return `${minutes} min ${seconds % 60} s`
  return `${seconds} s`
}

export type ProviderWaitNoticeText = {
  /** The announced provider state and any execution cleanup hold. */
  headline: string
  /** How long the provider has been down (or, once resuming, how long the run waited). */
  elapsed: string
  /** The next probe, the resume status, or the recovery action. */
  next: string
}

/** Provider wait headings are shared by the conversation row and the child transcript banner. */
export function providerWaitHeadline(wait: RunProviderWait, providerName: string): string {
  if (!wait.resuming) return `${providerName} is not responding`
  if (wait.executionCleanup === 'blocked') return `${providerName} answered. Execution cleanup is blocked.`
  if (wait.executionCleanup === 'pending') return `${providerName} answered. Execution cleanup is in progress.`
  return `${providerName} answered`
}

/** The status row's text at `now` (milliseconds). The outage's start is preferred over the run's own pause, since a
 * run can join an outage that began earlier; a past or unknown next attempt reads "retrying now…". */
export function providerWaitNoticeText(wait: RunProviderWait, providerName: string, now: number): ProviderWaitNoticeText {
  const start = Date.parse(wait.outageSince ?? wait.since)
  const elapsed = formatWaitDuration(Number.isFinite(start) ? now - start : 0)
  const headline = providerWaitHeadline(wait, providerName)
  if (wait.resuming) return {
    headline,
    elapsed: `paused ${elapsed}`,
    next: wait.executionCleanup === 'blocked' ? 'Harness is recovering the execution environment. Work running there may be interrupted.'
      : wait.executionCleanup === 'pending' ? 'The reply will resume when cleanup finishes.'
      : 'resuming the reply…',
  }
  const nextAttempt = wait.nextAttemptAt === null ? Number.NaN : Date.parse(wait.nextAttemptAt)
  return {
    headline: wait.failure ? `${headline} (${wait.failure})` : headline,
    elapsed: `down ${elapsed}`,
    next: Number.isFinite(nextAttempt) && nextAttempt - now >= 1000
      ? `next attempt in ${formatWaitDuration(nextAttempt - now)}`
      : 'retrying now…',
  }
}

/** The in-progress text the live tail shows for one channel (reply or reasoning). The live stream owns a run it has
 * a partial for, so resumed deltas replace the kept text instead of repeating it; otherwise a paused run shows the
 * text kept from before its disconnect. */
export function liveOrKeptPartial(
  live: { runId: string } | null,
  liveText: string | null,
  pausedRunId: string | null,
  kept: string | null,
): string | null {
  if (pausedRunId === null || live?.runId === pausedRunId) return liveText
  return kept !== null && kept.trim().length > 0 ? kept : liveText
}

const isTimestamp = (value: unknown): value is string =>
  typeof value === 'string' && value.trim() !== '' && Number.isFinite(Date.parse(value))
const isId = (value: unknown): value is string => typeof value === 'string' && value.length > 0

/** GET /api/provider-outages: the shared providers that are down now and the caller's conversations paused for each. */
export function decodeProviderOutages(value: unknown): ProviderOutage[] {
  if (!Array.isArray(value) || !value.every((outage) => isRecord(outage) &&
      isId(outage.providerId) && isId(outage.providerName) && isTimestamp(outage.since) &&
      isTimestamp(outage.nextAttemptAt) && typeof outage.failedAttempts === 'number' &&
      Number.isSafeInteger(outage.failedAttempts) && outage.failedAttempts >= 0 && typeof outage.failure === 'string' &&
      Array.isArray(outage.pausedConversationIds) && outage.pausedConversationIds.every(isId)))
    throw new Error('Provider outages returned an invalid response.')
  return value as ProviderOutage[]
}
