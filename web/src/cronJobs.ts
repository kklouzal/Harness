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
} & CronRunDelivery

/** What became of a run's reply for a job that sends results to where it was created; undecided or not delivering: null. */
export type CronRunDelivery = {
  delivery?: 'delivered' | 'nothing' | 'unavailable' | null
  deliveryDetail?: string | null
  deliveredAt?: string | null
}

/** One run in a job's Run history list. */
export type CronRunSummary = CronRunDelivery & {
  id: string
  status: CronRun['status']
  scheduledFor: string
  startedAt: string | null
  completedAt: string | null
  error: string | null
  timedOut: boolean
}

/** Where a job was created and its results go; `available` is whether that place can still be reached. */
export type CronOrigin = { kind: 'conversation' | 'channel' | 'voice'; title: string | null; available: boolean }

/** A channel named as the bindings page names it: the Harness display name, and the channel's own name as Cloak last listed it. */
type CronChannelNames = { id: string; displayName: string; channelName: string | null; thread: boolean }

/** The text channel binding chosen in the Cron view to take a job's results; `unavailable` says why it cannot now (null: it can). */
export type CronDeliveryBinding = CronChannelNames & { unavailable: string | null }

/** One of the agent's bindings under "Deliver results to": offered when `unavailable` is null (an enabled text channel or
 * thread of a server), otherwise listed unselectable with that reason. `memoryLookupsBlocked`: a multi-user channel without
 * memory lookups, so the job's runs cannot look up the agent's memory either. */
export type CronDeliveryChannel = CronChannelNames & { memoryLookupsBlocked: boolean; unavailable: string | null }

/** Weekday bits of a calendar schedule: 1 Monday … 64 Sunday. */
export const CRON_EVERY_DAY = 127
export const CRON_WEEKDAYS = 31
export const CRON_DAY_NAMES = ['Mon', 'Tue', 'Wed', 'Thu', 'Fri', 'Sat', 'Sun'] as const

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
  /** A one-shot job whose single occurrence was already admitted: it has no next run and is removed 3 days after it finishes. */
  oneShotAdmitted?: boolean
  /** The instance's IANA time zone (the agent's own clock: its status snapshot and commands); null when it has no name. */
  instanceTimeZone?: string | null
  /** Paused by the user or the agent: no occurrence is admitted until it is resumed. */
  pausedAt?: string | null
  /** A calendar schedule: the time of day ("HH:mm", instance time zone) and its weekday bits; both null for an interval. */
  localTime?: string | null
  weekdays?: number | null
  /** Whether each run's reply is sent to where the job was created. */
  deliverToOrigin?: boolean
  origin?: CronOrigin | null
  /** The channel chosen to take each run's reply instead (never together with deliverToOrigin). */
  deliveryBinding?: CronDeliveryBinding | null
  /** "heartbeat": the agent's own check. Only the agent's settings change it (AgentHeartbeat.tsx); Cron shows it read-only. */
  kind?: 'job' | 'heartbeat'
  /** A heartbeat's active hours ("HH:mm", instance time zone) and weekday bits; null: all day, every day. */
  activeFrom?: string | null
  activeUntil?: string | null
  activeDays?: number | null
  /** Harness switched the heartbeat off after five failures in a row. */
  pausedByFailures?: boolean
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
      || !(value.instanceTimeZone === undefined || value.instanceTimeZone === null || text(value.instanceTimeZone, 128))
      || !(value.pausedAt === undefined || optionalTimestamp(value.pausedAt))
      || !validCalendar(value.localTime, value.weekdays)
      || !(value.deliverToOrigin === undefined || typeof value.deliverToOrigin === 'boolean')
      || !(value.origin === undefined || value.origin === null || isRecord(value.origin)
        && (value.origin.kind === 'conversation' || value.origin.kind === 'channel' || value.origin.kind === 'voice')
        && (value.origin.title === null || typeof value.origin.title === 'string') && typeof value.origin.available === 'boolean')
      || !(value.deliveryBinding === undefined || value.deliveryBinding === null || validChannelNames(value.deliveryBinding)
        && (value.deliveryBinding.unavailable === null || text(value.deliveryBinding.unavailable, 500)))
      || value.deliverToOrigin === true && isRecord(value.deliveryBinding)
      || !(value.kind === undefined || value.kind === 'job' || value.kind === 'heartbeat')
      || !(value.activeFrom === undefined && value.activeUntil === undefined || value.activeFrom === null && value.activeUntil === null
        || typeof value.activeFrom === 'string' && CRON_LOCAL_TIME.test(value.activeFrom) && typeof value.activeUntil === 'string' && CRON_LOCAL_TIME.test(value.activeUntil))
      || !(value.activeDays === undefined || value.activeDays === null || integer(value.activeDays, 1, CRON_EVERY_DAY))
      || !(value.pausedByFailures === undefined || typeof value.pausedByFailures === 'boolean'))
    throw new Error('Scheduled job data is invalid, stale, or belongs to another agent. Refresh the job list.')
  if (expectedRevision !== undefined && value.revision !== expectedRevision)
    throw new Error('Scheduled job changed after this write. Review the current server revision before saving this draft.')
  const lastRun = value.lastRun
  if (lastRun !== null && (!isRecord(lastRun) || !text(lastRun.id, 100)
      || typeof lastRun.status !== 'string' || !['queued', 'running', 'succeeded', 'failed', 'cancelled'].includes(lastRun.status)
      || !timestamp(lastRun.createdAt) || !timestamp(lastRun.scheduledFor)
      || !optionalTimestamp(lastRun.startedAt) || !optionalTimestamp(lastRun.completedAt)
      || !optionalTimestamp(lastRun.cancellationRequestedAt) || !optionalTimestamp(lastRun.timedOutAt)
      || !(lastRun.error === null || typeof lastRun.error === 'string') || !validDelivery(lastRun)))
    throw new Error('Scheduled job run data is invalid. Refresh the job list.')
  decodeNodeAssignment(value)
  return value as CronJob
}

const CRON_LOCAL_TIME = /^([01]\d|2[0-3]):[0-5]\d$/

function validChannelNames(value: unknown): value is Record<string, unknown> {
  return isRecord(value) && isUuid(value.id) && typeof value.displayName === 'string' && value.displayName.length >= 1
    && value.displayName.length <= 200 && hasServerText(value.displayName)
    && (value.channelName === null || typeof value.channelName === 'string' && value.channelName.length <= 500 && hasServerText(value.channelName))
    && typeof value.thread === 'boolean'
}

/** The agent's bindings for "Deliver results to", each offered or with why not (`GET /api/agents/{id}/cron-delivery-channels`). */
export function decodeCronDeliveryChannels(value: unknown): CronDeliveryChannel[] {
  if (!isRecord(value) || !Array.isArray(value.items)
      || !value.items.every((item) => validChannelNames(item) && typeof item.memoryLookupsBlocked === 'boolean'
        && (item.unavailable === null || typeof item.unavailable === 'string' && item.unavailable.length <= 500 && hasServerText(item.unavailable))))
    throw new Error('The channel list for scheduled results is invalid.')
  return value.items as CronDeliveryChannel[]
}

/** A channel's label, by names only: "Ops room (#ops)", "Ops room (a thread in #ops)", or the display name when Cloak sent no name. */
export function cronChannelLabel(channel: CronChannelNames): string {
  if (channel.channelName === null) return channel.displayName
  return `${channel.displayName} (${channel.thread ? `a thread in #${channel.channelName}` : `#${channel.channelName}`})`
}

/** Whether the job sends its results anywhere: where it was created, or a chosen channel. */
export function cronJobDelivers(job: Pick<CronJob, 'deliverToOrigin' | 'deliveryBinding'>): boolean {
  return Boolean(job.deliverToOrigin || job.deliveryBinding)
}

/** Where the job's results go, for its summary: "Results: Run history only", "Results: the channel Ops room (#ops)" … */
export function cronDestinationText(job: Pick<CronJob, 'deliverToOrigin' | 'deliveryBinding' | 'origin'>): string {
  if (job.deliveryBinding) {
    const where = `Results: the channel ${cronChannelLabel(job.deliveryBinding)}`
    return job.deliveryBinding.unavailable ? `${where}, unreachable now: ${lowerFirst(job.deliveryBinding.unavailable)}` : where
  }
  if (job.deliverToOrigin && job.origin) {
    const where = `Results: ${job.origin.kind === 'conversation' ? 'the conversation' : 'the channel'}${job.origin.title ? ` “${job.origin.title}”` : ' that created it'}`
    return job.origin.available ? where : `${where}, which can no longer be reached`
  }
  return 'Results: Run history only'
}

function validCalendar(localTime: unknown, weekdays: unknown): boolean {
  if ((localTime ?? null) === null && (weekdays ?? null) === null) return true
  return typeof localTime === 'string' && CRON_LOCAL_TIME.test(localTime)
    && Number.isSafeInteger(weekdays) && (weekdays as number) >= 1 && (weekdays as number) <= CRON_EVERY_DAY
}

function validDelivery(run: Record<string, unknown>): boolean {
  return (run.delivery === undefined || run.delivery === null || run.delivery === 'delivered' || run.delivery === 'nothing' || run.delivery === 'unavailable')
    && (run.deliveryDetail === undefined || run.deliveryDetail === null || typeof run.deliveryDetail === 'string')
    && (run.deliveredAt === undefined || run.deliveredAt === null || typeof run.deliveredAt === 'string' && Number.isFinite(Date.parse(run.deliveredAt)))
}

/** The Run history list (`GET /api/cron-jobs/{id}/runs`): newest first. */
export function decodeCronRuns(value: unknown): CronRunSummary[] {
  const timestamp = (item: unknown): boolean => typeof item === 'string' && Number.isFinite(Date.parse(item))
  if (!isRecord(value) || !Array.isArray(value.items) || !value.items.every((run) => isRecord(run) && isUuid(run.id)
      && typeof run.status === 'string' && ['queued', 'running', 'succeeded', 'failed', 'cancelled'].includes(run.status)
      && timestamp(run.scheduledFor) && (run.startedAt === null || timestamp(run.startedAt))
      && (run.completedAt === null || timestamp(run.completedAt)) && (run.error === null || typeof run.error === 'string')
      && typeof run.timedOut === 'boolean' && validDelivery(run)))
    throw new Error('Scheduled job run list is invalid.')
  return value.items as CronRunSummary[]
}

/** What became of a run's reply, for the latest run and the Run history list; null when the job does not deliver. */
export function cronDeliveryText(run: CronRunDelivery & { status: string }, delivers: boolean): string | null {
  if (run.delivery === 'delivered') return run.deliveryDetail ?? 'Result delivered.'
  if (run.delivery === 'nothing') return `Not delivered: ${lowerFirst(run.deliveryDetail ?? 'nothing to report.')}`
  if (run.delivery === 'unavailable') return `Could not be delivered: ${lowerFirst(run.deliveryDetail ?? 'the destination is unavailable.')}`
  if (!delivers) return null
  return run.status === 'queued' || run.status === 'running' ? null : 'Delivery pending.'
}

const lowerFirst = (text: string) => text.charAt(0).toLowerCase() + text.slice(1)

/** A stored "HH:mm" in the browser's own clock style, as every other time is shown ("9:00 AM", "18:30"). */
function calendarTime(localTime: string): string {
  return calendarTimeFormat.format(Date.UTC(2000, 0, 1, Number(localTime.slice(0, 2)), Number(localTime.slice(3, 5))))
}
const calendarTimeFormat = new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit', timeZone: 'UTC' })

/** "day", "hour", "minute" for exactly one of them, else the compact duration ("2h 30m"). */
function cadenceInterval(seconds: number): string {
  return seconds === 86_400 ? 'day' : seconds === 3_600 ? 'hour' : seconds === 60 ? 'minute' : formatCronDuration(seconds)
}

/** "Weekdays", "Every day", "Mon, Wed, Fri". */
export function cronDaysText(weekdays: number): string {
  if (weekdays === CRON_EVERY_DAY) return 'Every day'
  if (weekdays === CRON_WEEKDAYS) return 'Weekdays'
  if (weekdays === 96) return 'Weekends'
  return CRON_DAY_NAMES.filter((_, index) => (weekdays & (1 << index)) !== 0).join(', ')
}

/** A job's cadence in words: "Every day", "Every 30m", "Weekdays at 9:00 AM", "One-shot". */
export function cronCadenceText(job: Pick<CronJob, 'oneShot' | 'intervalSeconds' | 'localTime' | 'weekdays' | 'activeFrom' | 'activeUntil' | 'activeDays'>): string {
  if (job.oneShot) return 'One-shot'
  if (job.activeDays || job.activeFrom && job.activeUntil) return [`Every ${cadenceInterval(job.intervalSeconds)}`, job.activeDays ? cronDaysText(job.activeDays) : null,
    job.activeFrom && job.activeUntil ? `${calendarTime(job.activeFrom)} to ${calendarTime(job.activeUntil)}` : null].filter(Boolean).join(', ')
  return job.localTime && job.weekdays ? `${cronDaysText(job.weekdays)} at ${calendarTime(job.localTime)}` : `Every ${cadenceInterval(job.intervalSeconds)}`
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
  return cronJobIsActive(job) || (job.pending && job.held !== 'provider' && !job.pausedAt)
    // A finished run whose reply is still to be delivered (a few seconds, or once its conversation is free).
    || Boolean(cronJobDelivers(job) && job.lastRun && job.lastRun.completedAt && !job.lastRun.delivery)
}

export function cronJobStatus(job: CronJob): string {
  if (job.lastRun?.status === 'running' && job.lastRun.timedOutAt) return 'Stopping timed-out run'
  if (job.lastRun?.status === 'running' && job.lastRun.cancellationRequestedAt) return 'Cancelling'
  if (job.lastRun?.status === 'running') return 'Running'
  if (job.lastRun?.status === 'queued') return 'Queued'
  if (job.kind === 'heartbeat' && job.pausedAt) return job.pausedByFailures ? 'Off after five failures' : 'Off'
  if (job.pausedAt && !job.oneShotAdmitted) return 'Paused'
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
  if (job.oneShotAdmitted) return 'No further runs: a one-shot job is removed 3 days after it finishes'
  if (job.pausedAt) return job.kind === 'heartbeat' ? 'Off: no beats run' : 'Paused: no runs until it is resumed'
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
    : job.held === 'provider' || job.pausedAt || cronJobIsActive(job) ? null : `next ${formatNext(job.nextRunAt)}`
  return [cronCadenceText(job), next, job.kind === 'heartbeat' ? null : job.isolated ? 'isolated' : 'continuous'].filter(Boolean).join(' · ')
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
