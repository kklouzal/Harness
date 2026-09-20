import type { ConversationGoalLedger } from './appTypes.ts'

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
