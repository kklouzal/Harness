import { isRecord } from './jsonValues.ts'
import type { ConversationGoalLedger, GoalGuidanceDelivery } from './appTypes.ts'

const statuses = new Set(['not_delivered', 'current', 'pending', 'submitted', 'delivered',
  'delivery_unknown', 'retention_unknown', 'guidance_disabled', 'pending_evidence',
  'progress_cooldown', 'progress_budget', 'retained_budget', 'boundary_unavailable',
  'admission_deferred', 'counting_unavailable'])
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
    (value.routineUsed as number) <= 4096 &&
    (value.unit === 'tokens' || value.unit === 'utf8_bytes') && typeof value.retentionUnknown === 'boolean'
}

export function goalDeliveryLabel(value: GoalGuidanceDelivery): string {
  const acknowledged = value.deliveredRevision === null ? 'No confirmed delivery' :
    `Acknowledged goal-state revision ${value.deliveredRevision}`
  const notes: Record<string, string> = {
    not_delivered: 'No goal guidance has reached this context',
    current: 'Current state is represented', pending: 'Waiting for a valid input boundary',
    submitted: 'Input submitted; acknowledgement pending', delivered: 'Input delivery acknowledged',
    delivery_unknown: 'Input receipt uncertain; the comparison baseline has not advanced',
    retention_unknown: 'Native compaction reported; retained context cannot be verified',
    guidance_disabled: 'Fresh delivery is disabled; earlier guidance may remain',
    pending_evidence: 'New evidence is awaiting an accepted goal update',
    progress_cooldown: 'Routine progress is being batched',
    progress_budget: 'Routine allowance used; consequential changes remain eligible',
    retained_budget: 'Retained guidance reached its byte or frame bound',
    boundary_unavailable: 'No eligible durable input boundary',
    admission_deferred: 'Optional guidance deferred by context admission',
    counting_unavailable: 'Counting unavailable; guidance deferred',
  }
  return `${acknowledged}. ${notes[value.status] ?? value.status}.${value.retentionUnknown ? ' Older native retention is not verified.' : ''}`
}

// An observation attempt is not a new prompt. Only changes to actual retained
// input invalidate a delivered-context estimate. Before first delivery, the
// semantic snapshot is the prospective full-ledger estimate.
export function goalDeliveryContextKey(goal: ConversationGoalLedger | null): string {
  const delivery = goal?.delivery
  return delivery && delivery.retainedBytes > 0 ? `${delivery.windowId}:${delivery.deliveredRevision ?? ''}:${delivery.retainedBytes}:${delivery.retentionUnknown}` :
    `undelivered:${JSON.stringify(goal?.ledger ?? null)}`
}
