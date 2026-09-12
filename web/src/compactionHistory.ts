import { api } from './appApi.ts'
import { isConversationCompaction } from './appState.ts'
import type { ConversationCompaction } from './appTypes.ts'
import { compareTimestamps } from './timestampOrder.ts'

export type CompactionPage = { items: ConversationCompaction[]; beforeId: string | null; hasMore: boolean }

export const compareCompactions = (left: ConversationCompaction, right: ConversationCompaction) =>
  compareTimestamps(left.createdAt, right.createdAt) || (left.id < right.id ? -1 : left.id > right.id ? 1 : 0)

/** Active entries have snapshot priority. Fewer than 50 proves all are present;
 * 50 can omit active summaries belonging to older isolated execution scopes.
 */
export function reconcileCompactionSnapshot(
  current: ConversationCompaction[], snapshot: ConversationCompaction[],
): ConversationCompaction[] {
  const complete = snapshot.filter((item) => item.active).length < 50
  const updated = new Map(snapshot.map((item) => [item.id, { ...item, activeKnown: true }]))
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
): ConversationCompaction[] {
  const merged = new Map(current.map((item) => [item.id, item]))
  const live = latestSnapshot === null ? null : new Map(latestSnapshot.map((item) => [item.id, item]))
  const complete = latestSnapshot !== null && latestSnapshot.filter((item) => item.active).length < 50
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

/** Fetch past unsuccessful attempts until two successful boundaries are available. */
export async function loadRecentCompactions(
  conversationId: string,
  signal: AbortSignal,
): Promise<CompactionPage> {
  let result = await loadCompactionPage(conversationId, null, signal)
  let succeeded = result.items.filter((item) => item.status === 'succeeded').length
  const pages = [result.items]
  while (succeeded < 2 && result.hasMore) {
    signal.throwIfAborted()
    const older = await loadCompactionPage(conversationId, result.beforeId, signal)
    if (older.items.length && result.items.length && compareCompactions(older.items[older.items.length - 1]!, result.items[0]!) >= 0)
      throw new Error('Compaction history cursor did not advance.')
    pages.push(older.items)
    succeeded += older.items.filter((item) => item.status === 'succeeded').length
    result = older
  }
  return { ...result, items: pages.reverse().flat() }
}
