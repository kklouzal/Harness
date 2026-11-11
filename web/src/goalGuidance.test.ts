import assert from 'node:assert/strict'
import test from 'node:test'
import type { ConversationGoalLedger, GoalGuidanceDelivery } from './appTypes.ts'
import { GOAL_ROUTINE_ALLOWANCE, goalDeliveryLabel, goalDeliveryUsage, validGoalDelivery } from './goalGuidance.ts'
import { captureContextEstimateSource } from './contextEstimate.ts'

const source = (goals: ConversationGoalLedger | null) => captureContextEstimateSource({
  agent: null, conversation: null, provider: null, settings: null,
  messages: [], tools: [], runs: [], compactions: [], goals,
})

const delivery: GoalGuidanceDelivery = {
  status: 'delivered', windowId: '11111111-1111-1111-1111-111111111111',
  observedRevision: '4', deliveredRevision: '3', deliveredAt: '2026-01-01T00:00:00Z',
  retainedBytes: 500, routineUsed: 50, unit: 'tokens', retentionUnknown: false,
}
const ledger = (value: GoalGuidanceDelivery | null, revision = 4) => ({
  updateId: 'observation', attemptRevision: revision, status: 'succeeded', isolated: false,
  attemptSourceMessageId: 'source', attemptSourceCreatedAt: '2026-01-01T00:00:00Z', error: null,
  startedAt: '2026-01-01T00:00:00Z', completedAt: '2026-01-01T00:00:00Z', providerName: 'provider', providerModel: 'model',
  revision, processedThroughMessageId: 'source', processedThroughCreatedAt: '2026-01-01T00:00:00Z',
  catchUpPending: false, failureHeld: false,
  ledger: { focus: 'Current task', goals: [] }, delivery: value,
}) satisfies ConversationGoalLedger

test('delivery status is optional for older snapshots without inventing acknowledgement', () => {
  assert.equal(validGoalDelivery(undefined), true)
  assert.equal(validGoalDelivery(null), true)
  assert.equal(validGoalDelivery(delivery), true)
  assert.match(goalDeliveryLabel({ ...delivery, deliveredRevision: null, deliveredAt: null, status: 'submitted' }), /No confirmed delivery/)
})
for (const [field, value] of [
  ['status', 'followed_successfully'], ['windowId', '00000000-0000-0000-0000-000000000000'],
  ['observedRevision', '9223372036854775808'], ['deliveredRevision', 3], ['deliveredRevision', '-1'],
  ['retainedBytes', 262145], ['retainedBytes', -1], ['retainedBytes', NaN],
  ['routineUsed', 0.5], ['unit', 'estimated_exact_tokens'], ['retentionUnknown', 'false'], ['deliveredAt', 'not-a-time'],
] as const) test(`invalid ${field} is rejected (${String(value)})`, () => {
  assert.equal(validGoalDelivery({ ...delivery, [field]: value }), false)
})
test('byte fallback and native uncertainty remain distinct from successful delivery', () => {
  assert.equal(validGoalDelivery({ ...delivery, unit: 'utf8_bytes', retentionUnknown: true }), true)
  const description = goalDeliveryLabel({ ...delivery, status: 'retention_unknown', retentionUnknown: true })
  assert.match(description, /The agent received goal revision 3\./)
  assert.match(description, /the guidance it kept cannot be verified/)
  assert.doesNotMatch(description, /model followed|succeeded|erased/)
  // The status already says retention is unverified; the general caveat is for the other statuses.
  assert.doesNotMatch(description, /before a provider compaction/)
  assert.match(goalDeliveryLabel({ ...delivery, retentionUnknown: true }), /The latest update was received\. Guidance kept from before a provider compaction is not verified\.$/)
})
test('every delivery status the snapshot admits has a plain sentence that claims reception at most', () => {
  const statuses = ['not_delivered', 'current', 'pending', 'submitted', 'delivered', 'delivery_unknown', 'retention_unknown',
    'guidance_disabled', 'pending_evidence', 'progress_cooldown', 'progress_budget', 'retained_budget',
    'boundary_unavailable', 'admission_deferred', 'counting_unavailable']
  for (const status of statuses) {
    assert.equal(validGoalDelivery({ ...delivery, status }), true, status)
    const label = goalDeliveryLabel({ ...delivery, status })
    assert.doesNotMatch(label, /_/, status)
    assert.doesNotMatch(label, /followed|succeeded|erased|boundary|admission|marginal/i, status)
  }
})
test('usage names both budgets with their units and the routine limit', () => {
  assert.equal(GOAL_ROUTINE_ALLOWANCE, 4096)
  assert.equal(validGoalDelivery({ ...delivery, routineUsed: 4097 }), false)
  assert.equal(goalDeliveryUsage({ ...delivery, retainedBytes: 18432, routineUsed: 1200 }),
    'Goal guidance kept in context: 18,432 bytes. Routine progress allowance used: 1,200 of 4,096 tokens.')
  assert.match(goalDeliveryUsage({ ...delivery, unit: 'utf8_bytes' }), /50 of 4,096 bytes \(this provider cannot count tokens exactly\)\.$/)
})
test('observer attempts and cooldown status do not trigger unchanged-context recounts', () => {
  const first = source(ledger(delivery))
  assert.deepEqual(first, source(ledger({ ...delivery, status: 'progress_cooldown', observedRevision: '5' }, 5)))
  assert.notDeepEqual(first, source(ledger({ ...delivery, retainedBytes: 600 })))
  assert.notDeepEqual(first, source(ledger({ ...delivery, deliveredRevision: '4' })))
  assert.notDeepEqual(first, source(ledger({ ...delivery, retentionUnknown: true })))
})
test('before first delivery, semantic rather than attempt identity describes the prospective ledger', () => {
  const original = ledger(null)
  assert.deepEqual(source(original), source({ ...original, updateId: 'new-attempt', attemptRevision: 12 }))
  assert.notDeepEqual(source(original), source({ ...original, ledger: { focus: 'Changed goal', goals: [] } }))
  assert.deepEqual(source(null), source(null))
})

for (const status of ['not_delivered', 'pending_evidence', 'counting_unavailable', 'guidance_disabled'] as const)
  test(`empty retained state still keys the prospective snapshot (${status})`, () => {
    const empty = { ...delivery, status, retainedBytes: 0, routineUsed: 0, deliveredAt: null, deliveredRevision: null }
    const before = ledger(empty)
    const after = { ...before, ledger: { focus: 'A genuinely different goal', goals: [] } }
    assert.notDeepEqual(source(before), source(after))
    assert.deepEqual(source(before), source({ ...before,
      attemptRevision: before.attemptRevision + 1, delivery: { ...empty, observedRevision: '9' } }))
  })

test('ordinary allowance accepts its exact bound and rejects excess metadata', () => {
  assert.equal(validGoalDelivery({ ...delivery, routineUsed: 4096 }), true)
  assert.equal(validGoalDelivery({ ...delivery, routineUsed: 4097 }), false)
  assert.equal(validGoalDelivery({ ...delivery, routineUsed: Number.MAX_SAFE_INTEGER }), false)
})
