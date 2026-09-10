import { compareTimestamps } from './timestampOrder.ts'
type RunState = {
  id: string
  createdAt: string
  status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled'
}

export function reconcileRuns<T extends RunState>(current: T[], updates: T[]): T[] {
  const merged = new Map(current.map((run) => [run.id, run]))
  const phase = (run: T) => run.status === 'queued' ? 0 : run.status === 'running' ? 1 : 2
  for (const update of updates) {
    const existing = merged.get(update.id)
    // REST responses can arrive after a newer SSE observation. Run lifecycle
    // transitions are irreversible; never resurrect a completed or started run.
    if (!existing || phase(update) >= phase(existing)) merged.set(update.id, update)
  }
  return [...merged.values()].sort((left, right) =>
    compareTimestamps(left.createdAt, right.createdAt) || left.id.localeCompare(right.id))
}

export function conciseTerminalRunStatus(
  status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled',
  error: string | null,
): string | null {
  if (status === 'failed') return error ? `Run failed: ${error}` : 'Run failed.'
  if (status === 'cancelled') return 'Run cancelled.'
  return null
}
