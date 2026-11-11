/** Undefined follows the latest summary; null reveals the entire transcript.
 * A key pins an explicitly expanded boundary across incoming transcript updates.
 * One retained row may precede the window to keep an active interaction mounted;
 * it does not change the history boundary or older-section navigation.
 */
export function windowTranscript<Row extends { key: string; kind: string }>(
  rows: Row[],
  startKey?: string | null,
  retainedKey?: string | null,
): { rows: Row[]; startKey: string | null; olderStartKey: string | null; hasOlder: boolean } {
  let start = startKey === null ? 0 : startKey === undefined ? -1 : rows.findIndex((row) => row.key === startKey)
  if (start < 0) {
    start = 0
    for (let index = rows.length - 1; index >= 0; index -= 1) {
      if (rows[index]!.kind === 'compaction') {
        start = index
        break
      }
    }
  }
  let olderStartKey: string | null = null
  for (let index = start - 1; index > 0; index -= 1) {
    if (rows[index]!.kind === 'compaction') {
      olderStartKey = rows[index]!.key
      break
    }
  }
  const visibleRows = start === 0 ? rows : rows.slice(start)
  if (start > 0 && retainedKey != null) {
    for (let index = 0; index < start; index += 1) {
      if (rows[index]!.key !== retainedKey) continue
      visibleRows.unshift(rows[index]!)
      break
    }
  }
  return {
    rows: visibleRows,
    startKey: start === 0 ? null : rows[start]!.key,
    olderStartKey,
    hasOlder: start > 0,
  }
}

/** The window start (windowTranscript's `startKey`) that mounts the row `key`: the newest summary boundary at or before
 * it, or null (the whole loaded transcript) when none precedes it; undefined when the row is not loaded. */
export function revealWindowStart<Row extends { key: string; kind: string }>(rows: readonly Row[], key: string): string | null | undefined {
  const index = rows.findIndex((row) => row.key === key)
  if (index < 0) return undefined
  for (let at = index; at > 0; at -= 1) if (rows[at]!.kind === 'compaction') return rows[at]!.key
  return null
}
