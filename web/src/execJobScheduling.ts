import type { ExecJob, ExecJobScheduling } from './appTypes.ts'
import { isRecord } from './jsonValues.ts'

const count = (value: unknown): value is number =>
  typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
const positive = (value: unknown): value is number => count(value) && value > 0
const nullableText = (value: unknown): value is string | null => value === null || typeof value === 'string'
const timestamp = (value: unknown): value is string => typeof value === 'string' && Number.isFinite(Date.parse(value))
const nullableTimestamp = (value: unknown): value is string | null => value === null || timestamp(value)
export const execJobStatuses: ReadonlySet<string> = new Set(['queued', 'running', 'succeeded', 'failed', 'timed_out', 'cancelled', 'execution_failed', 'interrupted'])

export function isExecJobBase(value: unknown): value is ExecJob {
  return isRecord(value) && typeof value.id === 'string' && value.id.length > 0 &&
    typeof value.command === 'string' && typeof value.status === 'string' && execJobStatuses.has(value.status) &&
    timestamp(value.createdAt) && nullableTimestamp(value.startedAt) && nullableTimestamp(value.completedAt) &&
    (value.exitCode === null || typeof value.exitCode === 'number' && Number.isSafeInteger(value.exitCode)) &&
    nullableText(value.error) && count(value.stdoutBytes) && count(value.stderrBytes) &&
    nullableText(value.stdoutPath) && nullableText(value.stderrPath)
}

export function isExecJobScheduling(value: unknown, status: unknown, startedAt: unknown): value is ExecJobScheduling {
  if (!isRecord(value) || !isRecord(value.capacity)) return false
  const capacity = value.capacity
  if (!['finite', 'service'].includes(value.lane as string) ||
      !['queued', 'dispatched', 'terminal'].includes(value.state as string) ||
      typeof value.started !== 'boolean' || value.serviceReady !== null ||
      !['not_started', 'application_check_required', 'terminal'].includes(value.readiness as string) ||
      !(value.waitingReason === null || ['finite_capacity', 'service_capacity', 'fair_queue'].includes(value.waitingReason as string)) ||
      !['finiteRunning', 'serviceRunning', 'serviceOutstanding', 'queued', 'ownerOutstanding'].every((key) => count(capacity[key])) ||
      !['finiteLimit', 'serviceLimit', 'queuedLimit', 'ownerLimit'].every((key) => positive(capacity[key])))
    return false
  for (const key of ['finiteOccupied', 'serviceOccupied', 'finiteQuarantined', 'serviceQuarantined'])
    if (key in capacity && !count(capacity[key])) return false
  if ('leaseHeld' in value || 'settlement' in value) {
    if (typeof value.leaseHeld !== 'boolean' ||
        !['not_dispatched', 'pending', 'confirmed', 'unconfirmed'].includes(value.settlement as string)) return false
    if ((value.settlement === 'confirmed' || value.settlement === 'not_dispatched') && value.leaseHeld) return false
    if ((value.settlement === 'pending' || value.settlement === 'unconfirmed') && !value.leaseHeld) return false
  }
  // Old admitted work can exceed a newly lowered limit; counts are observations,
  // not clamps or resource reservations. Readiness is deliberately never inferred.
  if (value.started !== (typeof startedAt === 'string')) return false
  return status === 'queued'
    ? value.state === 'queued' && !value.started && value.readiness === 'not_started' && value.waitingReason !== null
    : status === 'running'
      ? value.state === 'dispatched' && value.started && value.readiness === 'application_check_required' && value.waitingReason === null
      : value.state === 'terminal' && value.readiness === 'terminal' && value.waitingReason === null
}

export class ExecJobSchedulingDecodeError extends Error {
  readonly receipt: ExecJob | null

  constructor(receipt: ExecJob | null = null) {
    super('Background job scheduling metadata is invalid.')
    this.name = 'ExecJobSchedulingDecodeError'
    this.receipt = receipt
  }
}

export function decodeExecJobScheduling(value: unknown): ExecJob {
  if (!isExecJobBase(value)) throw new ExecJobSchedulingDecodeError()
  if ('scheduling' in value && value.scheduling !== null &&
      !isExecJobScheduling(value.scheduling, value.status, value.startedAt)) {
    // Preserve a validated command receipt for callers of an acknowledged write,
    // while surfacing invalid observations instead of rendering fabricated capacity.
    const { scheduling: discarded, ...receipt } = value
    void discarded
    throw new ExecJobSchedulingDecodeError(receipt)
  }
  return value
}

export function decodeExecJobsScheduling(value: unknown): ExecJob[] {
  if (!Array.isArray(value)) throw new ExecJobSchedulingDecodeError()
  for (const item of value) decodeExecJobScheduling(item)
  return value as ExecJob[]
}

export function execJobReadiness(job: ExecJob): string {
  if (job.status === 'queued') return 'Queued; not started. Do not assume its endpoint is ready.'
  if (job.status === 'running') return 'Dispatched; verify the application endpoint separately before using it.'
  return 'Terminal command status is not proof of application or browser correctness.'
}
