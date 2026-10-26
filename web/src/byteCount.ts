/** Binary-unit byte size for display, shared by views and pure presentation modules. */
export function compactByteCount(bytes: number): string {
  if (bytes < 1_024) return `${bytes.toLocaleString()} B`
  if (bytes < 1_048_576) return `${(bytes / 1_024).toFixed(bytes < 10_240 ? 1 : 0)} KiB`
  if (bytes < 1_073_741_824) return `${(bytes / 1_048_576).toFixed(1)} MiB`
  return `${(bytes / 1_073_741_824).toFixed(2)} GiB`
}
