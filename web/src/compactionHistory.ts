import { api } from './appApi.ts'
import { isConversationCompaction } from './appState.ts'
import type { ConversationCompaction } from './appTypes.ts'
import { compareTimestamps } from './timestampOrder.ts'
import { createLinkedReadCancellation } from './readCancellation.ts'

export type CompactionPage = { items: ConversationCompaction[]; beforeId: string | null; hasMore: boolean }
export type InitialCompactions = {
  items: ConversationCompaction[]
  attempts: CompactionPage
  boundary: ConversationCompaction | null
}

export class CompactionSnapshotProtocolError extends Error {
  constructor() {
    super('Compaction updates returned conflicting terminal outcomes. Reload the conversation; the known receipt was retained.')
    this.name = 'CompactionSnapshotProtocolError'
  }
}

export const compareCompactions = (left: ConversationCompaction, right: ConversationCompaction) =>
  compareTimestamps(left.createdAt, right.createdAt) || (left.id < right.id ? -1 : left.id > right.id ? 1 : 0)

/** The live tail's settled compaction receipts: the latest success the active run triggered, and the latest attempt
 * when it failed for no run or for the active (else the latest) run. `successful` is the shown successes, oldest first. */
export function liveTailCompactions(
  compactions: readonly ConversationCompaction[], successful: readonly ConversationCompaction[],
  activeRunId: string | null, latestRunId: string | null,
): { completedForActiveRun: ConversationCompaction | null; latestFailed: ConversationCompaction | null } {
  const latest = compactions.at(-1) ?? null
  return {
    completedForActiveRun: activeRunId === null ? null
      : [...successful].reverse().find((compaction) => compaction.triggerRunId === activeRunId) ?? null,
    latestFailed: latest?.status === 'failed'
      && (latest.triggerRunId === null || latest.triggerRunId === (activeRunId ?? latestRunId)) ? latest : null,
  }
}

/** Active entries have snapshot priority. Fewer than 50 proves all are present;
 * 50 can omit active summaries belonging to older isolated execution scopes.
 */
export function reconcileCompactionSnapshot(
  current: ConversationCompaction[], snapshot: ConversationCompaction[],
  complete = snapshot.filter((item) => item.active).length < 50,
): ConversationCompaction[] {
  const known = new Map(current.map((item) => [item.id, item]))
  const updated = new Map<string, ConversationCompaction>(snapshot.map((item): [string, ConversationCompaction] => {
    const previous = known.get(item.id)
    if (previous && previous.status !== 'pending') {
      if (item.status === 'pending')
        return [item.id, { ...previous, activeKnown: false }]
      if (item.status !== previous.status) throw new CompactionSnapshotProtocolError()
    }
    // Same terminal phase can still update payload privacy/pruning and pointer
    // membership. The guard does not freeze either independent mutable field.
    return [item.id, { ...item, activeKnown: true }]
  }))
  for (const item of current) {
    if (!updated.has(item.id)) updated.set(item.id, complete
      ? { ...item, active: false, activeKnown: true }
      : { ...item, activeKnown: false })
  }
  return [...updated.values()].sort(compareCompactions)
}

/** Historical reads cannot replace newer lifecycle fields or claim activity
 * that a later live snapshot cannot establish. Unknown preserves the last value
 * as historical data, but must not be presented as current membership.
 */
export function mergeHistoricalCompactions(
  current: ConversationCompaction[], page: ConversationCompaction[],
  latestSnapshot: ConversationCompaction[] | null,
  complete = latestSnapshot !== null && latestSnapshot.filter((item) => item.active).length < 50,
): ConversationCompaction[] {
  const merged = new Map(current.map((item) => [item.id, item]))
  const live = latestSnapshot === null ? null : new Map(latestSnapshot.map((item) => [item.id, item]))
  for (const item of page) {
    if (merged.has(item.id)) continue
    const snapshotItem = live?.get(item.id)
    merged.set(item.id, snapshotItem ? { ...snapshotItem, activeKnown: true }
      : latestSnapshot === null ? { ...item, activeKnown: true }
        : complete ? { ...item, active: false, activeKnown: true }
          : { ...item, activeKnown: false })
  }
  return [...merged.values()].sort(compareCompactions)
}

/** History pages are chronological, unlike the active-summary-prioritized snapshot. */
export async function loadCompactionPage(
  conversationId: string,
  beforeId: string | null,
  signal: AbortSignal,
): Promise<CompactionPage> {
  const query = beforeId === null ? 'history=true' : `beforeId=${encodeURIComponent(beforeId)}`
  const items = await api<unknown>(`/api/conversations/${encodeURIComponent(conversationId)}/compactions?${query}`, { signal })
  if (!Array.isArray(items) || items.length > 50) throw new Error('Invalid compaction history page.')
  const seen = new Set<string>()
  const validated: ConversationCompaction[] = []
  for (const item of items) {
    if (!isConversationCompaction(item, conversationId) || seen.has(item.id) || item.id === beforeId)
      throw new Error('Invalid or nonadvancing compaction history page.')
    const previous = validated[validated.length - 1]
    if (previous && compareCompactions(previous, item) >= 0) throw new Error('Compaction history is not chronological.')
    seen.add(item.id)
    validated.push({ ...item, activeKnown: true })
  }
  return { items: validated, beforeId: validated[0]?.id ?? null, hasMore: validated.length === 50 }
}

/** One indexed latest/previous successful boundary, independent of failed-tail
 * length. A returned row does not prove another older boundary exists; only an
 * empty lookup establishes exhaustion at this read's snapshot.
 */
export async function loadSuccessfulCompaction(
  conversationId: string,
  before: ConversationCompaction | null,
  signal: AbortSignal,
): Promise<ConversationCompaction | null> {
  signal.throwIfAborted()
  const query = new URLSearchParams({ succeededOnly: 'true', limit: '1' })
  if (before) query.set('beforeId', before.id)
  const items = await api<unknown>(`/api/conversations/${encodeURIComponent(conversationId)}/compactions?${query}`, { signal })
  signal.throwIfAborted()
  if (!Array.isArray(items) || items.length > 1) throw new Error('Invalid successful compaction lookup.')
  const item: unknown = items[0]
  if (item === undefined) return null
  if (!isConversationCompaction(item, conversationId) || item.status !== 'succeeded'
      || before && compareCompactions(item, before) >= 0)
    throw new Error('Invalid or nonadvancing successful compaction boundary.')
  return { ...item, activeKnown: true }
}

/** The attempt window and semantic boundary have separate cursors/coverage.
 * Initial loading is two bounded reads, never a scan through failed attempts.
 */
export async function loadRecentCompactions(
  conversationId: string,
  signal: AbortSignal,
): Promise<InitialCompactions> {
  signal.throwIfAborted()
  const cancellation = createLinkedReadCancellation(signal)
  const controller = cancellation.controller
  const readSignal = controller.signal
  const reads = [loadCompactionPage(conversationId, null, readSignal),
    loadSuccessfulCompaction(conversationId, null, readSignal)] as const
  let attempts: CompactionPage
  let boundary: ConversationCompaction | null
  try { [attempts, boundary] = await Promise.all(reads) }
  catch (reason) {
    controller.abort()
    await Promise.allSettled(reads)
    throw reason
  } finally { cancellation.dispose() }
  signal.throwIfAborted()
  const items = attempts.items.slice()
  if (boundary) {
    const index = items.findIndex((item) => item.id === boundary.id)
    if (index < 0) items.push(boundary)
    else {
      const attempt = items[index]!
      if (attempt.status === 'failed') throw new CompactionSnapshotProtocolError()
      // A pending attempt can finish between the two snapshot reads. The
      // successful lookup is a terminal receipt, never replaced by old pending
      // fields; pointer membership can still be unknown across those snapshots.
      items[index] = { ...boundary, activeKnown: attempt.active === boundary.active }
    }
  }
  return { items: items.sort(compareCompactions), attempts, boundary }
}
