// Database timestamps retain more fractional precision than JavaScript Date.
// Compare the UTC millisecond first, then the remaining decimal digits. This
// also handles trimmed fractional zeros and different equivalent UTC offsets.
export function compareTimestamps(left: string, right: string): number {
  const leftTime = Date.parse(left)
  const rightTime = Date.parse(right)
  const leftValid = Number.isFinite(leftTime)
  const rightValid = Number.isFinite(rightTime)
  if (!leftValid || !rightValid) {
    if (leftValid !== rightValid) return leftValid ? -1 : 1
    return left < right ? -1 : left > right ? 1 : 0
  }
  if (leftTime !== rightTime) return leftTime < rightTime ? -1 : 1
  const tail = (value: string) => /\.(\d+)(?:Z|[+-]\d{2}:\d{2})$/i.exec(value)?.[1]?.slice(3) ?? ''
  const a = tail(left)
  const b = tail(right)
  const width = Math.max(a.length, b.length)
  const paddedA = a.padEnd(width, '0')
  const paddedB = b.padEnd(width, '0')
  return paddedA < paddedB ? -1 : paddedA > paddedB ? 1 : 0
}
