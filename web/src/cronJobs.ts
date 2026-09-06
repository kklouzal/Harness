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

export type CronJob = {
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

export function cronJobStatus(job: CronJob): string {
  if (job.lastRun?.status === 'running' && job.lastRun.timedOutAt) return 'Stopping timed-out run'
  if (job.lastRun?.status === 'running' && job.lastRun.cancellationRequestedAt) return 'Cancelling'
  if (job.lastRun?.status === 'running') return 'Running'
  if (job.lastRun?.status === 'queued') return 'Queued'
  if (job.pending) return 'One run waiting'
  if (job.lastRun?.timedOutAt) return 'Last run timed out'
  if (job.lastRun) return `Last run ${job.lastRun.status}`
  return 'Awaiting first run'
}

export function cronPromptPreview(prompt: string, maximum = 90): string {
  const compact = prompt.trim().replace(/\s+/g, ' ')
  return compact.length <= maximum ? compact : `${compact.slice(0, maximum - 1)}…`
}
