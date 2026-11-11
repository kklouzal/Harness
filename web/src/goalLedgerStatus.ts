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

/** "2 open · 3 closed" for the inspector: open is active or paused, closed is satisfied or cancelled. */
export function goalLedgerCounts(goals: readonly { state: string }[]): string | null {
  if (goals.length === 0) return null
  const open = goals.filter((goal) => goal.state === 'active' || goal.state === 'paused').length
  const paused = goals.filter((goal) => goal.state === 'paused').length
  const closed = goals.length - open
  return `${open} open${paused ? ` (${paused} paused)` : ''}${closed ? ` · ${closed} closed` : ''}`
}

/** What a held failure, a catch-up or an outdated saved view means for the user, and what ends it. */
export function goalLedgerNotices(ledger: ConversationGoalLedger): string[] {
  const notices: string[] = []
  if (ledger.failureHeld)
    notices.push('The messages this observation did not record are kept. Harness tries again after new activity in this conversation, or after the goal-ledger provider, the Runtime goal settings or Harness itself changes.')
  else if (ledger.catchUpPending)
    notices.push('These goals are current up to the time shown above. Later messages are read between steps of a run and while the conversation is idle.')
  if (ledger.status === 'succeeded' && ledger.revision !== ledger.attemptRevision)
    notices.push('The saved observation needs refresh before it can guide a new response.')
  return notices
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

/** The Runtime status block: what the saved mode does, who observes, and whether observation can run at all.
 * `blocked` is a mode that observes with no usable observer: every observation then fails and is held. */
export function goalLedgerDeploymentSummary(status: GoalLedgerDeploymentStatus): {
  chip: string; description: string; provider: string; blocked: boolean
} {
  const plural = (count: number, noun: string) => `${count} selected ${noun}${count === 1 ? '' : 's'}`
  const description = status.mode === 'disabled'
    ? 'Goals are not observed and no goal guidance is added to conversations.'
    : status.mode === 'shadow'
      ? 'Goals are observed and recorded, but no new goal guidance is added to conversations. Observation runs as often, and costs as much, as in Active mode.'
      : status.mode === 'activeCanary'
        ? `Shadow for ordinary conversations; active for ${plural(status.canaryConversationCount, 'conversation')} and ${plural(status.canaryOwnerCount, 'owner')}.`
        : 'Goals are observed and each agent receives its current goal guidance. A failed observation is shown in its conversation and keeps the goals already recorded.'
  const blocked = status.mode !== 'disabled' && !status.providerEligible
  const choose = 'open a provider under Connections and choose “Set goal ledger”'
  const provider = status.providerEligible
    ? `Observed by ${status.providerName}${status.providerModel ? ` · ${status.providerModel}` : ''}.`
    : status.providerConfigured
      ? `${blocked ? 'Observation cannot run: ' : ''}${status.providerName} is disabled or cannot observe goals. To use another provider, ${choose}.`
      : blocked
        ? `Observation cannot run: no goal-ledger provider is selected. To select one, ${choose}.`
        : `No goal-ledger provider is selected. Before turning observation on, ${choose}.`
  return { chip: status.mode === 'activeCanary' ? 'active canary' : status.mode, description, provider, blocked }
}
