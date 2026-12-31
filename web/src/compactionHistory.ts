import { api } from './appApi.ts'
import { isConversationCompaction } from './appState.ts'
import type { ConversationCompaction } from './appTypes.ts'
import { olderCompactionsPath, recentCompactionsPath } from './conversationPaths.ts'
import { compareTimestamps } from './timestampOrder.ts'

/** The most rows one compaction list returns. */
const COMPACTION_PAGE = 50

export class CompactionSnapshotProtocolError extends Error {
  constructor() {
    super('Compaction updates returned conflicting terminal outcomes. Reload the conversation; the known receipt was retained.')
    this.name = 'CompactionSnapshotProtocolError'
  }
}

export const compareCompactions = (left: ConversationCompaction, right: ConversationCompaction) =>
  compareTimestamps(left.createdAt, right.createdAt) || (left.id < right.id ? -1 : left.id > right.id ? 1 : 0)

/** The live tail's settled compaction receipt: the latest attempt when it failed for no run or for the active (else the
 * latest) run. A success is shown only as its boundary at its chronological place in the history. */
export function latestFailedCompaction(
  compactions: readonly ConversationCompaction[], activeRunId: string | null, latestRunId: string | null,
): ConversationCompaction | null {
  const latest = compactions.filter((item) => item.cutoffKind !== 'tool_results').at(-1) ?? null
  return latest?.status === 'failed'
    && (latest.triggerRunId === null || latest.triggerRunId === (activeRunId ?? latestRunId)) ? latest : null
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

/**
 * What precedes the lists that a view reads and the live state carries: both hold the newest 50 rows (plus summaries in
 * use), so a conversation with more has summaries that only a further read finds. `recent` is that first list;
 * `cover(from)` reads the summaries from the time `from` on (null: all of them), in pages, each at most once, and returns
 * all it has read, so a caller that had to drop an answer gets those rows with the next one. A view calls it with the
 * start of the history that it holds, whose dividers are then complete.
 */
export function createCompactionReader(conversationId: string) {
  // The oldest row read so far; undefined before the first read, null once nothing older exists.
  let covered: ConversationCompaction | null | undefined
  const older = new Map<string, ConversationCompaction>()
  const page = async (succeededOnly: boolean, signal: AbortSignal, request: typeof api = api): Promise<ConversationCompaction[]> => {
    const before = covered ?? null
    const items = await request<unknown>(succeededOnly ? olderCompactionsPath(conversationId, before?.id ?? null) : recentCompactionsPath(conversationId), { signal })
    signal.throwIfAborted()
    if (!Array.isArray(items) || items.length > COMPACTION_PAGE) throw new Error('Invalid compaction history page.')
    const read: ConversationCompaction[] = []
    for (const item of items as unknown[]) {
      if (!isConversationCompaction(item, conversationId) || succeededOnly && item.status !== 'succeeded'
        || before && compareCompactions(item, before) >= 0) throw new Error('Invalid or nonadvancing compaction history page.')
      const previous = read[read.length - 1]
      if (previous && compareCompactions(previous, item) >= 0) throw new Error('Compaction history is not chronological.')
      read.push({ ...item, activeKnown: true })
    }
    covered = read.length < COMPACTION_PAGE ? null : read[0]!
    return read
  }
  return {
    recent: (signal: AbortSignal, request?: typeof api) => { covered = undefined; return page(false, signal, request) },
    async cover(from: string | null, signal: AbortSignal): Promise<ConversationCompaction[]> {
      while (covered !== null && (covered === undefined || from === null || compareTimestamps(covered.createdAt, from) >= 0))
        for (const item of await page(true, signal)) older.set(item.id, item)
      return [...older.values()]
    },
  }
}
