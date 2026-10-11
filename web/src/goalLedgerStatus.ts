import type { ConversationGoalLedger, GoalLedgerDeploymentStatus } from './appTypes.ts'
import { isRecord } from './jsonValues.ts'

export function goalLedgerStatusLabel(ledger: ConversationGoalLedger): string {
  if (ledger.status === 'pending') return 'observing…'
  if (ledger.failureHeld) return 'needs correction'
  if (ledger.catchUpPending) return 'catching up…'
  if (ledger.status === 'failed') return 'retry pending'
  if (ledger.revision !== ledger.attemptRevision) return 'refresh needed'
  return `saved revision ${ledger.revision}`
}

export function goalLedgerFailureConsequence(ledger: ConversationGoalLedger): string {
  if (ledger.ledger !== null) {
    return 'The saved ledger remains available, but does not include this failed observation.'
  }
  return ledger.isolated
    ? 'This occurrence has no usable ledger yet.'
    : 'This conversation has no usable ledger yet.'
}

const deploymentModes = new Set(['disabled', 'shadow', 'activeCanary', 'active'])
const count = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
const optionalText = (value: unknown): value is string | null => value === null || typeof value === 'string' && value.length > 0

/** Effective goal-ledger rollout (GET /api/goal-ledger/status). A configured
 * observer provider is named; an unconfigured one has no id, name or model. */
export function decodeGoalLedgerDeploymentStatus(value: unknown): GoalLedgerDeploymentStatus {
  if (!isRecord(value) || !deploymentModes.has(value.mode as string) || typeof value.observes !== 'boolean'
      || typeof value.activeForAll !== 'boolean' || !count(value.canaryOwnerCount) || !count(value.canaryConversationCount)
      || typeof value.providerConfigured !== 'boolean' || typeof value.providerEligible !== 'boolean'
      || !optionalText(value.providerId) || !optionalText(value.providerName)
      || !(value.providerModel === null || typeof value.providerModel === 'string')
      || [value.providerId, value.providerName, value.providerModel].some((field) => (field !== null) !== value.providerConfigured)
      || (value.providerEligible && !value.providerConfigured))
    throw new Error('Goal-ledger status returned an invalid response.')
  return {
    mode: value.mode as GoalLedgerDeploymentStatus['mode'], observes: value.observes, activeForAll: value.activeForAll,
    canaryOwnerCount: value.canaryOwnerCount, canaryConversationCount: value.canaryConversationCount,
    providerConfigured: value.providerConfigured, providerEligible: value.providerEligible,
    providerId: value.providerId, providerName: value.providerName, providerModel: value.providerModel,
  }
}
