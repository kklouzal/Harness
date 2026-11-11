import { isRecord } from './jsonValues.ts'

// A manual compaction (the Compact button, /compact) is acknowledged before it runs. It can end without leaving a
// compaction in the conversation: nothing was eligible, it was not needed, or it could not run. The server keeps what
// the last one came to (GET /api/conversations/{id}/compactions/manual), and Chat says so.

export type ManualCompactionOutcome = { status: string; reason: string }
export type ManualCompactionState = { running: boolean; outcome: ManualCompactionOutcome | null }

export const manualCompactionPath = (conversationId: string) =>
  `/api/conversations/${encodeURIComponent(conversationId)}/compactions/manual`

export function decodeManualCompactionState(value: unknown): ManualCompactionState {
  if (!isRecord(value) || typeof value.running !== 'boolean'
      || !(value.outcome === null || (isRecord(value.outcome) && typeof value.outcome.status === 'string' && typeof value.outcome.reason === 'string')))
    throw new Error('The compaction status is invalid.')
  return { running: value.running, outcome: value.outcome === null ? null
    : { status: (value.outcome as ManualCompactionOutcome).status, reason: (value.outcome as ManualCompactionOutcome).reason } }
}

/** What to tell the user when a manual compaction ended, or null when the transcript already shows it (a summary). */
export function manualCompactionNotice(outcome: ManualCompactionOutcome | null): { tone: 'info' | 'warning' | 'error'; text: string } | null {
  if (!outcome || outcome.status === 'compacted') return null
  const reason = outcome.reason.trim()
  switch (outcome.status) {
    case 'not_needed':
    case 'no_eligible_history':
      return { tone: 'info', text: `Nothing was compacted. ${reason}` }
    case 'deferred': return { tone: 'warning', text: `The compaction did not run. ${reason}` }
    case 'failed': return { tone: 'error', text: `The compaction failed. ${reason}` }
    default: return { tone: 'info', text: `The compaction ended (${outcome.status}). ${reason}` }
  }
}

/**
 * Waits for the conversation's manual compaction to end and resolves with what it came to (null when the server no
 * longer knows, or the wait was given up). A failed status read is retried: the operation itself is unaffected.
 */
export async function awaitManualCompaction(read: () => Promise<unknown>, sleep: (milliseconds: number) => Promise<void>,
  signal: AbortSignal, intervalMilliseconds = 1500, attempts = 600): Promise<ManualCompactionOutcome | null> {
  for (let attempt = 0; attempt < attempts && !signal.aborted; attempt++) {
    await sleep(intervalMilliseconds)
    if (signal.aborted) return null
    let state: ManualCompactionState
    try { state = decodeManualCompactionState(await read()) } catch { continue }
    if (!state.running) return state.outcome
  }
  return null
}
