// Database timestamps retain more fractional precision than JavaScript Date.
// Compare the UTC millisecond first, then the remaining decimal digits. This
// also handles trimmed fractional zeros and different equivalent UTC offsets.
// Invalid text orders after every valid instant, then by its code units.

/** A timestamp parsed once for repeated comparison; the sub-millisecond tail is derived only on ties. */
export type TimestampKey = { readonly milliseconds: number; readonly text: string }

// Date.parse dominates repeated transcript ordering. Merged items keep their timestamp
// strings across snapshots, so a bounded memo of this pure parse leaves only new values
// to parse. It holds no authority: clearing it at the bound changes no result.
const parsedMilliseconds = new Map<string, number>()
const parsedMillisecondsLimit = 65_536

export function timestampKey(text: string): TimestampKey {
  let milliseconds = parsedMilliseconds.get(text)
  if (milliseconds === undefined) {
    milliseconds = Date.parse(text)
    if (parsedMilliseconds.size >= parsedMillisecondsLimit) parsedMilliseconds.clear()
    parsedMilliseconds.set(text, milliseconds)
  }
  return { milliseconds, text }
}

const subMillisecondDigits = (value: string) =>
  /\.(\d+)(?:Z|[+-]\d{2}:\d{2})$/i.exec(value)?.[1]?.slice(3) ?? ''

export function compareTimestampKeys(left: TimestampKey, right: TimestampKey): number {
  const leftValid = Number.isFinite(left.milliseconds)
  const rightValid = Number.isFinite(right.milliseconds)
  if (!leftValid || !rightValid) {
    if (leftValid !== rightValid) return leftValid ? -1 : 1
    return compareText(left.text, right.text)
  }
  if (left.milliseconds !== right.milliseconds) return left.milliseconds < right.milliseconds ? -1 : 1
  const a = subMillisecondDigits(left.text)
  const b = subMillisecondDigits(right.text)
  const width = Math.max(a.length, b.length)
  return compareText(a.padEnd(width, '0'), b.padEnd(width, '0'))
}

export function compareTimestamps(left: string, right: string): number {
  return compareTimestampKeys(timestampKey(left), timestampKey(right))
}

/** Locale-independent UTF-16 code-unit order (PostgreSQL uuid order for canonical lowercase IDs). */
export function compareText(left: string, right: string): number {
  return left < right ? -1 : left > right ? 1 : 0
}

/** Sorts a new array by timestamp, then ID, parsing each timestamp once instead of per comparison.
 * `descending` reverses both keys. Equal keys keep input order (stable sort).
 */
export function sortByTimestampThenId<T>(
  items: Iterable<T>,
  timestampOf: (item: T) => string,
  idOf: (item: T) => string,
  descending = false,
): T[] {
  const direction = descending ? -1 : 1
  const entries = Array.from(items, (item) => ({ item, key: timestampKey(timestampOf(item)), id: idOf(item) }))
  entries.sort((left, right) =>
    direction * (compareTimestampKeys(left.key, right.key) || compareText(left.id, right.id)))
  return entries.map((entry) => entry.item)
}
