import type { ConversationGoalLedger } from './appTypes.ts'

export function goalLedgerStatusLabel(ledger: ConversationGoalLedger): string {
  if (ledger.status === 'pending') return 'observing…'
  if (ledger.status === 'failed') return 'last observation failed'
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
