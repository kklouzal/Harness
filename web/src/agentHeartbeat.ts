// An agent's heartbeat (docs/execution.md#agent-heartbeat) as its card in the agent editor reads, edits and describes it.
import { CRON_EVERY_DAY, decodeCronJob, formatCronTime, type CronDeliveryBinding, type CronJob } from './cronJobs.ts'
import { isRecord, isUuid } from './jsonValues.ts'

export const HEARTBEAT_PROMPT_MAX_LENGTH = 20_000
const MINIMUM_INTERVAL_SECONDS = 5 * 60
const MAXIMUM_INTERVAL_SECONDS = 7 * 86_400
export const NOTHING_TO_REPORT = 'NO_REPLY'

export type HeartbeatConversation = { id: string; title: string }

export type Heartbeat = {
  jobId: string
  revision: number
  enabled: boolean
  /** Harness switched it off after five failures in a row. */
  pausedByFailures: boolean
  prompt: string
  intervalSeconds: number
  /** "HH:mm" in the instance's time zone, both or neither. */
  activeFrom: string | null
  activeUntil: string | null
  /** Weekday bits, 1 Monday … 64 Sunday; null: every day. */
  activeDays: number | null
  providerId: string
  providerName: string
  model: string
  reasoningEffort: string | null
  conversationId: string | null
  conversationTitle: string | null
  conversationMissing: boolean
  deliveryBinding: CronDeliveryBinding | null
  nextRunAt: string | null
  /** Why a due beat waits: its provider is disabled, or has no free place now. */
  waiting: 'provider' | 'busy' | null
  lastRun: CronJob['lastRun']
  lastReply: string | null
}

export type HeartbeatView = { timeZone: string | null; conversations: HeartbeatConversation[]; heartbeat: Heartbeat | null }

const optionalText = (value: unknown) => value === null || typeof value === 'string'
const TIME = /^([01]\d|2[0-3]):[0-5]\d$/
const optionalTime = (value: unknown) => value === null || typeof value === 'string' && TIME.test(value)
const timestamp = (value: unknown) => typeof value === 'string' && Number.isFinite(Date.parse(value))

export function decodeHeartbeatView(value: unknown, agentId: string): HeartbeatView {
  const invalid = () => new Error('The heartbeat settings are invalid. Reload Harness.')
  if (!isRecord(value) || !optionalText(value.timeZone) || !Array.isArray(value.conversations)
      || !value.conversations.every((item) => isRecord(item) && isUuid(item.id) && typeof item.title === 'string')) throw invalid()
  const heartbeat = value.heartbeat
  if (heartbeat === null) return value as HeartbeatView
  if (!isRecord(heartbeat) || !isUuid(heartbeat.jobId) || typeof heartbeat.enabled !== 'boolean' || typeof heartbeat.pausedByFailures !== 'boolean'
      || !optionalTime(heartbeat.activeFrom) || !optionalTime(heartbeat.activeUntil) || (heartbeat.activeFrom === null) !== (heartbeat.activeUntil === null)
      || !(heartbeat.activeDays === null || Number.isSafeInteger(heartbeat.activeDays) && (heartbeat.activeDays as number) >= 1 && (heartbeat.activeDays as number) <= CRON_EVERY_DAY)
      || !(heartbeat.conversationId === null || isUuid(heartbeat.conversationId)) || !optionalText(heartbeat.conversationTitle)
      || typeof heartbeat.conversationMissing !== 'boolean' || !(heartbeat.nextRunAt === null || timestamp(heartbeat.nextRunAt))
      || !(heartbeat.waiting === null || heartbeat.waiting === 'provider' || heartbeat.waiting === 'busy') || !optionalText(heartbeat.lastReply)) throw invalid()
  // What it shares with a scheduled job is checked as one.
  decodeCronJob({ id: heartbeat.jobId, ownerUserId: agentId, agentId, prompt: heartbeat.prompt, intervalSeconds: heartbeat.intervalSeconds,
    maxRunDurationSeconds: 600, isolated: true, oneShot: false, nextRunAt: new Date(0).toISOString(), pending: false, revision: heartbeat.revision,
    createdAt: new Date(0).toISOString(), updatedAt: new Date(0).toISOString(), providerId: heartbeat.providerId, providerName: heartbeat.providerName,
    selectedModel: heartbeat.model, reasoningEffort: heartbeat.reasoningEffort, lastRun: heartbeat.lastRun, deliveryBinding: heartbeat.deliveryBinding }, agentId)
  return value as HeartbeatView
}

const UNITS = { minutes: 60, hours: 3_600, days: 86_400 } as const
export type HeartbeatUnit = keyof typeof UNITS
export type HeartbeatDestination = 'none' | `conversation:${string}` | `binding:${string}`

export type HeartbeatDraft = {
  enabled: boolean
  prompt: string
  every: string
  unit: HeartbeatUnit
  /** Both empty: all day. */
  from: string
  until: string
  days: number
  /** An empty model is the provider's default one, once its models are read. */
  providerId: string
  model: string
  reasoningEffort: string | null
  destination: HeartbeatDestination
}

/** The card's fields for the saved heartbeat, or for the first one: off, every hour, reports in Run history. */
export function heartbeatDraft(heartbeat: Heartbeat | null, defaultProviderId: string): HeartbeatDraft {
  if (!heartbeat) return { enabled: false, prompt: '', every: '1', unit: 'hours', from: '', until: '', days: CRON_EVERY_DAY,
    providerId: defaultProviderId, model: '', reasoningEffort: null, destination: 'none' }
  const seconds = heartbeat.intervalSeconds
  const unit: HeartbeatUnit = seconds % UNITS.days === 0 ? 'days' : seconds % UNITS.hours === 0 ? 'hours' : 'minutes'
  return {
    enabled: heartbeat.enabled, prompt: heartbeat.prompt, every: String(seconds / UNITS[unit]), unit,
    from: heartbeat.activeFrom ?? '', until: heartbeat.activeUntil ?? '', days: heartbeat.activeDays ?? CRON_EVERY_DAY,
    providerId: heartbeat.providerId, model: heartbeat.model, reasoningEffort: heartbeat.reasoningEffort,
    destination: heartbeat.conversationId ? `conversation:${heartbeat.conversationId}`
      : heartbeat.deliveryBinding ? `binding:${heartbeat.deliveryBinding.id}` : 'none',
  }
}

export const sameHeartbeatDraft = (left: HeartbeatDraft, right: HeartbeatDraft) =>
  (Object.keys(left) as (keyof HeartbeatDraft)[]).every((key) => left[key] === right[key])

export type HeartbeatField = 'prompt' | 'every' | 'hours' | 'days' | 'model'

/** The PUT body for a draft, or the first field that keeps it from being saved. */
export function heartbeatRequest(draft: HeartbeatDraft, expectedRevision: number | null):
  { body: Record<string, unknown> } | { field: HeartbeatField; error: string } {
  if (!draft.prompt.trim()) return { field: 'prompt', error: 'Write what the agent should check.' }
  const seconds = /^\d{1,5}$/.test(draft.every.trim()) ? Number(draft.every) * UNITS[draft.unit] : NaN
  if (!(seconds >= MINIMUM_INTERVAL_SECONDS && seconds <= MAXIMUM_INTERVAL_SECONDS))
    return { field: 'every', error: 'Use a whole number, from every 5 minutes to every 7 days.' }
  if (Boolean(draft.from) !== Boolean(draft.until)) return { field: 'hours', error: 'Set both times, or clear both to run all day.' }
  if (draft.from && draft.from === draft.until) return { field: 'hours', error: 'The two times must differ. Clear both to run all day.' }
  if (draft.days === 0) return { field: 'days', error: 'Choose at least one day.' }
  if (!draft.providerId || !draft.model) return { field: 'model', error: 'Choose a provider and a model.' }
  const target = (prefix: string) => draft.destination.startsWith(prefix) ? draft.destination.slice(prefix.length) : null
  return { body: {
    enabled: draft.enabled, prompt: draft.prompt, intervalSeconds: seconds, activeFrom: draft.from || null, activeUntil: draft.until || null,
    activeDays: draft.days === CRON_EVERY_DAY ? null : draft.days, providerId: draft.providerId, model: draft.model, reasoningEffort: draft.reasoningEffort,
    conversationId: target('conversation:'), deliveryBindingId: target('binding:'), expectedRevision,
  } }
}

export const heartbeatIsActive = (heartbeat: Heartbeat | null) => heartbeat?.lastRun?.status === 'queued' || heartbeat?.lastRun?.status === 'running'

/** Whether the card reads again soon: a beat runs or waits, or its report is still on its way. */
export const heartbeatIsSettling = (heartbeat: Heartbeat | null) => heartbeatIsActive(heartbeat) || heartbeat?.waiting === 'busy'
  || Boolean(heartbeat?.lastRun?.completedAt && !heartbeat.lastRun.delivery)

export function heartbeatStatus(heartbeat: Heartbeat | null): { label: string; tone: 'reachable' | 'checking' | 'unavailable' | '' } {
  if (heartbeat?.lastRun?.status === 'running') return { label: heartbeat.lastRun.cancellationRequestedAt || heartbeat.lastRun.timedOutAt ? 'Stopping' : 'Running', tone: 'checking' }
  if (heartbeat?.lastRun?.status === 'queued') return { label: 'Starting', tone: 'checking' }
  if (heartbeat?.pausedByFailures) return { label: 'Paused after failures', tone: 'unavailable' }
  if (!heartbeat?.enabled) return { label: 'Off', tone: '' }
  if (heartbeat.waiting) return { label: 'Waiting', tone: 'checking' }
  return { label: 'On', tone: 'reachable' }
}

/** One line under the switch: when the next beat runs, or why none does. */
export function heartbeatNextText(heartbeat: Heartbeat, format: (value: string) => string = formatCronTime): string | null {
  if (heartbeat.pausedByFailures) return 'It failed five times in a row, so Harness switched it off. Fix the cause shown below, then switch it on and save.'
  if (!heartbeat.enabled) return null
  if (heartbeat.waiting === 'provider') return 'A beat is due, but its provider is disabled or not used for chat. Enable it or choose another one.'
  if (heartbeat.waiting === 'busy') return 'A beat is due. It waits until its provider has a free place.'
  return heartbeat.nextRunAt ? `Next beat ${format(heartbeat.nextRunAt)}` : null
}

/** What the last beat came to: its report, that it had none, or null while it runs or when it failed (its error says why). */
export function heartbeatOutcome(heartbeat: Heartbeat): { report: string } | { note: string } | null {
  const run = heartbeat.lastRun
  if (!run || run.status === 'queued' || run.status === 'running') return null
  if (run.timedOutAt) return { note: 'It took longer than 10 minutes and was stopped.' }
  if (run.status === 'cancelled') return { note: 'It was stopped.' }
  if (run.status === 'failed') return run.error ? null : { note: 'It failed.' }
  const reply = heartbeat.lastReply?.trim() ?? ''
  return reply === '' || reply === NOTHING_TO_REPORT ? { note: 'Nothing new to report.' } : { report: reply }
}
