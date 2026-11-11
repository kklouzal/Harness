import { hasServerText, isRecord, isUuid } from './jsonValues.ts'
import { decodeNodeAssignment, type NodeAssignment } from './nodes.ts'

const CRON_MINIMUM_SECONDS = 60
export const CRON_MAXIMUM_INTERVAL_SECONDS = 365 * 24 * 60 * 60
export const CRON_MAXIMUM_DURATION_SECONDS = 30 * 24 * 60 * 60

export type DurationParts = { days: number; hours: number; minutes: number; seconds: number }

type CronRun = {
  id: string
  status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled'
  createdAt: string
  startedAt: string | null
  completedAt: string | null
  error: string | null
  scheduledFor: string
  cancellationRequestedAt: string | null
  timedOutAt: string | null
}

export type CronJob = Partial<NodeAssignment> & {
  id: string
  ownerUserId: string
  agentId: string
  prompt: string
  intervalSeconds: number
  maxRunDurationSeconds: number
  isolated: boolean
  oneShot: boolean
  nextRunAt: string
  pending: boolean
  revision: number
  createdAt: string
  updatedAt: string
  providerId: string
  providerName: string
  selectedModel: string
  reasoningEffort: string | null
  lastRun: CronRun | null
  /** The job's private conversation: every occurrence's transcript (the Cron view's run history). */
  conversationId?: string
  /** Why the scheduler holds this job's occurrences: its provider is disabled or no longer used for chat. */
  held?: 'provider' | null
  /** A one-shot job whose single occurrence was already admitted: it has no next run and is removed once its work settles. */
  oneShotAdmitted?: boolean
  /** The instance's IANA time zone (the agent's own clock: its status snapshot and commands); null when it has no name. */
  instanceTimeZone?: string | null
}

/** The owned create endpoint supplies this exact relative resource Location.
 * No absolute/external URL, query, fragment or name-based ID inference is used. */
export function acknowledgedCronJobPath(location: string | null): string | null {
  const match = location && /^\/api\/cron-jobs\/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i.exec(location)
  return match ? `/api/cron-jobs/${match[1]!.toLowerCase()}` : null
}

export function decodeCronJob(value: unknown, agentId: string, expectedId?: string, expectedRevision?: number): CronJob {
  const text = (item: unknown, maximum: number): item is string => typeof item === 'string' && item.length <= maximum && hasServerText(item)
  const timestamp = (item: unknown): boolean => typeof item === 'string' && Number.isFinite(Date.parse(item))
  const optionalTimestamp = (item: unknown): boolean => item === null || timestamp(item)
  const integer = (item: unknown, minimum: number, maximum: number): boolean => Number.isSafeInteger(item) && (item as number) >= minimum && (item as number) <= maximum
  if (!isRecord(value) || !text(value.id, 100) || expectedId !== undefined && value.id !== expectedId
      || !text(value.ownerUserId, 100) || value.agentId !== agentId || !text(value.prompt, 20_000)
      || !integer(value.intervalSeconds, CRON_MINIMUM_SECONDS, CRON_MAXIMUM_INTERVAL_SECONDS)
      || !integer(value.maxRunDurationSeconds, CRON_MINIMUM_SECONDS, CRON_MAXIMUM_DURATION_SECONDS)
      || typeof value.isolated !== 'boolean' || typeof value.oneShot !== 'boolean' || typeof value.pending !== 'boolean'
      || !integer(value.revision, 0, Number.MAX_SAFE_INTEGER)
      || !timestamp(value.nextRunAt) || !timestamp(value.createdAt) || !timestamp(value.updatedAt)
      || !text(value.providerId, 100) || !text(value.providerName, 100) || !text(value.selectedModel, 500)
      || !(value.reasoningEffort === null || text(value.reasoningEffort, 100))
      || !(value.conversationId === undefined || isUuid(value.conversationId))
      || !(value.held === undefined || value.held === null || value.held === 'provider')
      || !(value.oneShotAdmitted === undefined || typeof value.oneShotAdmitted === 'boolean')
      || !(value.instanceTimeZone === undefined || value.instanceTimeZone === null || text(value.instanceTimeZone, 128)))
    throw new Error('Scheduled job data is invalid, stale, or belongs to another agent. Refresh the job list.')
  if (expectedRevision !== undefined && value.revision !== expectedRevision)
    throw new Error('Scheduled job changed after this write. Review the current server revision before saving this draft.')
  const lastRun = value.lastRun
  if (lastRun !== null && (!isRecord(lastRun) || !text(lastRun.id, 100)
      || typeof lastRun.status !== 'string' || !['queued', 'running', 'succeeded', 'failed', 'cancelled'].includes(lastRun.status)
      || !timestamp(lastRun.createdAt) || !timestamp(lastRun.scheduledFor)
      || !optionalTimestamp(lastRun.startedAt) || !optionalTimestamp(lastRun.completedAt)
      || !optionalTimestamp(lastRun.cancellationRequestedAt) || !optionalTimestamp(lastRun.timedOutAt)
      || !(lastRun.error === null || typeof lastRun.error === 'string')))
    throw new Error('Scheduled job run data is invalid. Refresh the job list.')
  decodeNodeAssignment(value)
  return value as CronJob
}

export function decodeCronJobs(value: unknown, agentId: string): CronJob[] {
  if (!Array.isArray(value)) throw new Error('Scheduled job list is invalid.')
  const jobs = value.map(item => decodeCronJob(item, agentId))
  if (new Set(jobs.map(job => job.id)).size !== jobs.length) throw new Error('Scheduled job list contains duplicate IDs.')
  return jobs
}

/** A canonical list owns membership; already observed newer revisions retain
 * their data when a delayed snapshot contains an older version of that ID. */
export function mergeCronJobSnapshot(current: readonly CronJob[], loaded: CronJob[]): CronJob[] {
  const byId = new Map(current.map(job => [job.id, job]))
  return loaded.map(job => {
    const observed = byId.get(job.id)
    return observed && observed.revision > job.revision ? observed : job
  })
}

export function cronAgentRequestIsCurrent(
  requestAgentId: string,
  requestGeneration: number,
  currentAgentId: string | null,
  currentGeneration: number,
): boolean {
  return requestAgentId === currentAgentId && requestGeneration === currentGeneration
}

export function durationParts(totalSeconds: number): DurationParts {
  const days = Math.floor(totalSeconds / 86_400)
  const remainder = totalSeconds - days * 86_400
  const hours = Math.floor(remainder / 3_600)
  const minutes = Math.floor((remainder - hours * 3_600) / 60)
  return { days, hours, minutes, seconds: remainder - hours * 3_600 - minutes * 60 }
}

export function durationSeconds(parts: DurationParts): number | null {
  if (![parts.days, parts.hours, parts.minutes, parts.seconds].every(Number.isSafeInteger)
      || parts.days < 0 || parts.hours < 0 || parts.hours > 23
      || parts.minutes < 0 || parts.minutes > 59
      || parts.seconds < 0 || parts.seconds > 59) return null
  const total = parts.days * 86_400 + parts.hours * 3_600 + parts.minutes * 60 + parts.seconds
  return Number.isSafeInteger(total) ? total : null
}

export function validateCronDuration(
  parts: DurationParts,
  maximumSeconds: number,
  label: string,
): string | null {
  const seconds = durationSeconds(parts)
  if (seconds === null) return `${label} must use whole non-negative days, 0–23 hours, and 0–59 minutes and seconds.`
  if (seconds < CRON_MINIMUM_SECONDS || seconds > maximumSeconds) {
    const maximumDays = maximumSeconds / 86_400
    return `${label} must be from 1 minute to ${maximumDays} days.`
  }
  return null
}

export function formatCronDuration(totalSeconds: number): string {
  const parts = durationParts(totalSeconds)
  return [
    parts.days ? `${parts.days}d` : '',
    parts.hours ? `${parts.hours}h` : '',
    parts.minutes ? `${parts.minutes}m` : '',
    parts.seconds ? `${parts.seconds}s` : '',
  ].filter(Boolean).join(' ') || '0m'
}

export function cronJobIsActive(job: CronJob): boolean {
  return job.lastRun?.status === 'queued' || job.lastRun?.status === 'running'
}

/** Whether the list should be read again soon: a run is queued or running, or an occurrence is about to be admitted. */
export function cronJobIsSettling(job: CronJob): boolean {
  return cronJobIsActive(job) || (job.pending && job.held !== 'provider')
}

export function cronJobStatus(job: CronJob): string {
  if (job.lastRun?.status === 'running' && job.lastRun.timedOutAt) return 'Stopping timed-out run'
  if (job.lastRun?.status === 'running' && job.lastRun.cancellationRequestedAt) return 'Cancelling'
  if (job.lastRun?.status === 'running') return 'Running'
  if (job.lastRun?.status === 'queued') return 'Queued'
  // Nothing runs while the provider cannot serve the job; said before the last run's outcome, which no longer repeats.
  if (job.held === 'provider' && !job.oneShotAdmitted) return 'On hold: provider unavailable'
  if (job.pending) return 'One run waiting'
  if (job.lastRun?.timedOutAt) return 'Last run timed out'
  if (job.lastRun) return `Last run ${job.lastRun.status}`
  return 'Awaiting first run'
}

export function cronPromptPreview(prompt: string, maximum = 90): string {
  const compact = prompt.trim().replace(/\s+/g, ' ')
  return compact.length <= maximum ? compact : `${compact.slice(0, maximum - 1)}…`
}

/** A schedule time as the viewer's browser shows it, with its time zone named: "Nov 11, 2026, 9:00 AM MST". */
export function formatCronTime(value: string, locale?: string, timeZone?: string): string {
  return new Date(value).toLocaleString(locale, {
    year: 'numeric', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit', timeZoneName: 'short',
    ...(timeZone ? { timeZone } : {}),
  })
}

/**
 * When the job runs next, as the header says it: nothing more for a one-shot whose occurrence was admitted, on hold
 * while its provider cannot serve it, otherwise the stored next run (an occurrence already waiting runs first).
 */
export function cronNextRunText(job: CronJob, format: (value: string) => string = formatCronTime): string {
  if (job.oneShotAdmitted) return 'No further runs: this one-shot job is removed once its work settles'
  const next = `Next run ${format(job.nextRunAt)}`
  if (job.held === 'provider') return `On hold until its provider is available · ${next.replace('Next run', 'scheduled')}`
  return job.pending ? `${next} · one occurrence waiting` : next
}

/** A datetime-local input's value ("2026-11-11T09:00") for an instant, in the browser's time zone. */
export function localDateTimeInputValue(value: string | Date): string {
  const date = typeof value === 'string' ? new Date(value) : value
  const pad = (part: number) => String(part).padStart(2, '0')
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`
}

/**
 * The next-run field: empty keeps the server's rule (one cadence from now, or the current next run); otherwise a local
 * date and time that must be in the future and within the longest cadence.
 */
export function validateCronNextRun(value: string, now: number): { instant: string | null; error: string | null } {
  if (value === '') return { instant: null, error: null }
  const time = new Date(value).getTime()
  if (!Number.isFinite(time)) return { instant: null, error: 'Next run must be a date and time.' }
  if (time <= now) return { instant: null, error: 'Next run must be in the future.' }
  if (time > now + CRON_MAXIMUM_INTERVAL_SECONDS * 1_000) return { instant: null, error: 'Next run must be within 365 days.' }
  return { instant: new Date(time).toISOString(), error: null }
}

/**
 * A job's schedule for its list row: cadence and next run (or why there is none), then its context mode. The row's
 * first line is its status (cronJobStatus), so a job on hold or running names no next run here.
 */
export function cronScheduleSummary(job: CronJob, formatNext: (value: string) => string): string {
  const next = job.oneShotAdmitted ? 'no further runs'
    : job.held === 'provider' || cronJobIsActive(job) ? null : `next ${formatNext(job.nextRunAt)}`
  const cadence = job.oneShot ? 'One-shot' : `Every ${formatCronDuration(job.intervalSeconds)}`
  return [cadence, next, job.isolated ? 'isolated' : 'continuous'].filter(Boolean).join(' · ')
}

/**
 * A schedule time for the viewer, and in the instance's zone too when the browser is in another one (the agent reads
 * its clock there): "Nov 11, 2026, 5:00 PM GMT+1 (9:00 AM MST for the agent)". An unknown or invalid instance zone adds nothing.
 */
export function formatCronTimeWithInstance(value: string, instanceTimeZone: string | null | undefined, locale?: string, timeZone?: string): string {
  const shown = formatCronTime(value, locale, timeZone)
  if (!instanceTimeZone) return shown
  try {
    const there = formatCronTime(value, locale, instanceTimeZone)
    if (there === shown) return shown
    const time = new Date(value).toLocaleString(locale, { hour: 'numeric', minute: '2-digit', timeZoneName: 'short', timeZone: instanceTimeZone })
    const sameDay = new Date(value).toLocaleDateString('en-CA', { timeZone: instanceTimeZone })
      === new Date(value).toLocaleDateString('en-CA', timeZone ? { timeZone } : {})
    return `${shown} (${sameDay ? time : there} for the agent)`
  } catch {
    return shown
  }
}
