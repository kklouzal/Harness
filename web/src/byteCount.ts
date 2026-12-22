import { formatWaitDuration } from './providerWait.ts'

/** Elapsed time between two server timestamps for display (ms below a second, seconds below a minute); null when either is
 * unparsable or the interval is negative. Shared by exec-job and compaction receipts. */
export function compactElapsed(from: string, to: string): string | null {
  const milliseconds = Date.parse(to) - Date.parse(from)
  if (!Number.isFinite(milliseconds) || milliseconds < 0) return null
  if (milliseconds >= 60_000) return formatWaitDuration(milliseconds)
  return milliseconds < 1_000 ? `${milliseconds} ms` : `${(milliseconds / 1_000).toFixed(milliseconds < 10_000 ? 1 : 0)} s`
}

/** Binary-unit byte size for display, shared by views and pure presentation modules. */
export function compactByteCount(bytes: number): string {
  if (bytes < 1_024) return `${bytes.toLocaleString()} B`
  if (bytes < 1_048_576) return `${(bytes / 1_024).toFixed(bytes < 10_240 ? 1 : 0)} KiB`
  if (bytes < 1_073_741_824) return `${(bytes / 1_048_576).toFixed(1)} MiB`
  return `${(bytes / 1_073_741_824).toFixed(2)} GiB`
}
