import assert from 'node:assert/strict'
import test from 'node:test'
import type { ConversationGoalLedger } from './appTypes.ts'
import { decodeGoalLedgerDeploymentStatus, goalLedgerFailureConsequence, goalLedgerStatusLabel } from './goalLedgerStatus.ts'

const saved: ConversationGoalLedger = {
  updateId: 'update', attemptRevision: 1, status: 'succeeded', isolated: false,
  attemptSourceMessageId: 'message', attemptSourceCreatedAt: '2026-09-06T00:00:00Z',
  error: null, startedAt: '2026-09-06T00:00:01Z', completedAt: '2026-09-06T00:00:02Z',
  providerName: 'Observer', providerModel: 'model', revision: 1,
  processedThroughMessageId: 'message', processedThroughCreatedAt: '2026-09-06T00:00:00Z',
  catchUpPending: false, failureHeld: false,
  ledger: { focus: 'Review', goals: [{ outcome: 'Review the design', state: 'active', details: [] }] },
}

test('ledger status reports saved state without claiming it covers the current conversation', () => {
  assert.equal(goalLedgerStatusLabel(saved), 'saved revision 1')
  assert.equal(goalLedgerStatusLabel({ ...saved, status: 'pending', attemptRevision: 2 }), 'observing…')
  assert.equal(goalLedgerStatusLabel({ ...saved, status: 'failed', attemptRevision: 2 }), 'retry pending')
  assert.equal(goalLedgerStatusLabel({ ...saved, catchUpPending: true }), 'catching up…')
  assert.equal(goalLedgerStatusLabel({ ...saved, status: 'failed', catchUpPending: true, failureHeld: true }), 'needs correction')
  assert.equal(goalLedgerStatusLabel({ ...saved, attemptRevision: 2 }), 'refresh needed')
})

test('first ledger failure never claims a successful previous ledger exists', () => {
  const firstFailure = { ...saved, status: 'failed' as const, revision: null, ledger: null }
  assert.equal(goalLedgerFailureConsequence(firstFailure), 'This conversation has no usable ledger yet.')
  assert.equal(goalLedgerFailureConsequence({ ...firstFailure, isolated: true }),
    'This occurrence has no usable ledger yet.')
})

test('failed refresh describes the preserved ledger as incomplete for that observation', () => {
  const failed = { ...saved, status: 'failed' as const, attemptRevision: 2 }
  assert.equal(goalLedgerFailureConsequence(failed),
    'The saved ledger remains available, but does not include this failed observation.')
  assert.equal(goalLedgerFailureConsequence({ ...failed, isolated: true }), goalLedgerFailureConsequence(failed))
})

const deployment = { mode: 'activeCanary', observes: true, activeForAll: false, canaryOwnerCount: 1, canaryConversationCount: 2,
  providerConfigured: true, providerEligible: true, providerId: 'p1', providerName: 'Observer', providerModel: 'model' }

test('goal-ledger deployment status matches the server rollout DTO', () => {
  assert.deepEqual(decodeGoalLedgerDeploymentStatus(deployment), deployment)
  const unconfigured = { ...deployment, providerConfigured: false, providerEligible: false, providerId: null, providerName: null, providerModel: null }
  assert.deepEqual(decodeGoalLedgerDeploymentStatus(unconfigured), unconfigured)
  assert.equal(decodeGoalLedgerDeploymentStatus({ ...deployment, providerModel: '' }).providerModel, '')
  for (const invalid of [{ mode: 'active-canary' }, { canaryOwnerCount: -1 }, { providerId: null }, { providerConfigured: false },
    { providerEligible: true, providerConfigured: false, providerId: null, providerName: null, providerModel: null }, { observes: 'yes' }])
    assert.throws(() => decodeGoalLedgerDeploymentStatus({ ...deployment, ...invalid }), /invalid response/, JSON.stringify(invalid))
})
