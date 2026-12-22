import assert from 'node:assert/strict'
import test from 'node:test'
import type { ConversationGoalLedger } from './appTypes.ts'
import { decodeGoalLedgerDeploymentStatus, goalLedgerCounts, goalLedgerDeploymentSummary, goalLedgerFailureConsequence, goalLedgerNotices, goalLedgerStatusLabel } from './goalLedgerStatus.ts'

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
  assert.equal(goalLedgerStatusLabel({ ...saved, status: 'failed', catchUpPending: true, failureHeld: true }), 'Update failed')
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

test('counts separate open from closed goals and name paused ones', () => {
  const goals = (...states: string[]) => states.map((state) => ({ state }))
  assert.equal(goalLedgerCounts([]), null)
  assert.equal(goalLedgerCounts(goals('active')), '1 open')
  assert.equal(goalLedgerCounts(goals('active', 'paused', 'satisfied', 'cancelled')), '2 open (1 paused) · 2 closed')
  assert.equal(goalLedgerCounts(goals('satisfied')), '0 open · 1 closed')
})

test('notices say what ends a held failure or a catch-up, and never both for one ledger', () => {
  assert.deepEqual(goalLedgerNotices(saved), [])
  const held = goalLedgerNotices({ ...saved, status: 'failed', error: 'x', catchUpPending: true, failureHeld: true })
  assert.equal(held.length, 1)
  assert.match(held[0]!, /You can keep chatting. Messages missing from this update are kept./)
  assert.match(held[0]!, /tries again after new activity in this conversation, or after the goal-ledger provider, the Runtime goal settings or Harness itself changes/)
  const catchingUp = goalLedgerNotices({ ...saved, catchUpPending: true, attemptRevision: 2 })
  assert.equal(catchingUp.length, 2)
  assert.match(catchingUp[0]!, /current up to the time shown above/)
  assert.match(catchingUp[1]!, /needs refresh/)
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

test('the Runtime status says when a mode that observes has no usable observer, and what to do', () => {
  const none = { ...deployment, providerConfigured: false, providerEligible: false, providerId: null, providerName: null, providerModel: null }
  const ready = goalLedgerDeploymentSummary({ ...deployment, mode: 'active' })
  assert.deepEqual([ready.chip, ready.blocked, ready.provider], ['active', false, 'Observed by Observer · model.'])
  assert.equal(goalLedgerDeploymentSummary({ ...deployment, providerModel: '' }).provider, 'Observed by Observer.')
  assert.equal(goalLedgerDeploymentSummary(deployment).chip, 'active canary')
  assert.match(goalLedgerDeploymentSummary(deployment).description, /active for 2 selected conversations and 1 selected owner\./)
  for (const mode of ['shadow', 'active', 'activeCanary'] as const) {
    const missing = goalLedgerDeploymentSummary({ ...none, mode })
    assert.equal(missing.blocked, true, mode)
    assert.equal(missing.provider, 'Observation cannot run: no goal-ledger provider is selected. To select one, choose one under Connections → Default providers.')
    const ineligible = goalLedgerDeploymentSummary({ ...deployment, mode, providerEligible: false })
    assert.equal(ineligible.blocked, true, mode)
    assert.match(ineligible.provider, /^Observation cannot run: Observer is disabled or cannot observe goals\./)
  }
  const off = goalLedgerDeploymentSummary({ ...none, mode: 'disabled' })
  assert.equal(off.blocked, false)
  assert.match(off.provider, /^No goal-ledger provider is selected\. Before turning observation on, choose one under Connections → Default providers\.$/)
  assert.doesNotMatch(off.description + goalLedgerDeploymentSummary({ ...deployment, mode: 'shadow' }).description, /projection|boundar/)
})
