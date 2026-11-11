import { sortByTimestampThenId } from './timestampOrder.ts'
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
  return sortByTimestampThenId(merged.values(), (run) => run.createdAt, (run) => run.id)
}

export function conciseTerminalRunStatus(
  status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled',
  error: string | null,
): string | null {
  // One line: the transcript's "Run failed" card holds the whole error.
  if (status === 'failed') return error ? `Run failed: ${firstLine(error)}` : 'Run failed.'
  // A run nobody cancelled by hand says what stopped it (a deleted or withdrawn skill, for example).
  if (status === 'cancelled') return error ? `Run cancelled: ${firstLine(error)}` : 'Run cancelled.'
  return null
}

const CONCISE_ERROR_LENGTH = 200

function firstLine(error: string): string {
  const line = error.trim().split(/\r?\n/, 1)[0]!.trim()
  const cut = line.length > CONCISE_ERROR_LENGTH ? `${line.slice(0, CONCISE_ERROR_LENGTH - 1)}…` : line
  return cut === error.trim() ? cut : `${cut} (the transcript has the full error)`
}
