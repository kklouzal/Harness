import { isRecord } from './jsonValues.ts'
import type { GoalGuidanceDelivery } from './appTypes.ts'

/** Routine progress updates allowed per context window (GoalGuidance.cs); the snapshot's bound. */
export const GOAL_ROUTINE_ALLOWANCE = 4096

// What the main agent has been told, in the user's terms. Reception is not compliance: no
// wording here may claim the model followed the guidance or that the task advanced.
const deliveryNotes: Record<GoalGuidanceDelivery['status'], string> = {
  not_delivered: 'Nothing has been sent in this context yet',
  current: 'It has the current goals',
  pending: 'An update is waiting for the next point in the run where it can be sent',
  submitted: 'An update was sent and is not confirmed yet',
  delivered: 'The latest update was received',
  delivery_unknown: 'An update was sent, but it is not known whether it arrived; the next one repeats what changed since the last confirmed revision',
  retention_unknown: 'The provider compacted its own context, so the guidance it kept cannot be verified',
  guidance_disabled: 'New guidance is off (Disabled or Shadow mode); guidance sent earlier may remain in context',
  pending_evidence: 'Newer messages are being observed before the next update',
  progress_cooldown: 'Routine progress is batched, at most one update a minute',
  progress_budget: 'The allowance for routine progress updates is used up; important changes are still sent',
  retained_budget: 'The goal guidance kept in context reached its size limit',
  boundary_unavailable: 'This run has no point where an update can be sent',
  admission_deferred: 'An update was put off because the context is nearly full',
  counting_unavailable: 'An update was put off because the provider could not count tokens',
}

const statuses = new Set(Object.keys(deliveryNotes))
const revision = (value: unknown) => value === null || typeof value === 'string' &&
  /^(0|[1-9][0-9]{0,18})$/.test(value) && BigInt(value) <= 9223372036854775807n

export function validGoalDelivery(value: unknown): value is GoalGuidanceDelivery | null | undefined {
  return value === undefined || value === null || isRecord(value) &&
    typeof value.status === 'string' && statuses.has(value.status) &&
    typeof value.windowId === 'string' && /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value.windowId) &&
    value.windowId !== '00000000-0000-0000-0000-000000000000' &&
    revision(value.observedRevision) && revision(value.deliveredRevision) &&
    (value.deliveredAt === null || typeof value.deliveredAt === 'string' && value.deliveredAt.trim() !== '' &&
      Number.isFinite(Date.parse(value.deliveredAt))) &&
    Number.isSafeInteger(value.retainedBytes) && (value.retainedBytes as number) >= 0 &&
    (value.retainedBytes as number) <= 262144 &&
    Number.isSafeInteger(value.routineUsed) && (value.routineUsed as number) >= 0 &&
    (value.routineUsed as number) <= GOAL_ROUTINE_ALLOWANCE &&
    (value.unit === 'tokens' || value.unit === 'utf8_bytes') && typeof value.retentionUnknown === 'boolean'
}

export function goalDeliveryLabel(value: GoalGuidanceDelivery): string {
  const acknowledged = value.deliveredRevision === null ? 'No confirmed delivery to the agent yet' :
    `The agent received goal revision ${value.deliveredRevision}`
  return `${acknowledged}. ${deliveryNotes[value.status] ?? value.status}.${value.retentionUnknown && value.status !== 'retention_unknown' ? ' Guidance kept from before a provider compaction is not verified.' : ''}`
}

/** The two budgets of goal guidance in this context window, with their limits. */
export function goalDeliveryUsage(value: GoalGuidanceDelivery): string {
  const unit = value.unit === 'tokens' ? 'tokens' : 'bytes (this provider cannot count tokens exactly)'
  return `Goal guidance kept in context: ${value.retainedBytes.toLocaleString('en-US')} bytes. ` +
    `Routine progress allowance used: ${value.routineUsed.toLocaleString('en-US')} of ${GOAL_ROUTINE_ALLOWANCE.toLocaleString('en-US')} ${unit}.`
}
