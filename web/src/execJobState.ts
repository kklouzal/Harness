import type { ExecJob } from './appTypes.ts'
import { compareTimestamps } from './timestampOrder.ts'

// Both streamed and REST job snapshots enter here. An older observation must
// not resurrect an already started or terminal job; metadata can still refresh.
export function reconcileExecJobs(current: ExecJob[], updates: ExecJob[]): ExecJob[] {
  const reconciled = new Map(current.map((job) => [job.id, job]))
  const phase = (job: ExecJob) => job.status === 'queued' ? 0 : job.status === 'running' ? 1 : 2
  for (const job of updates) {
    const existing = reconciled.get(job.id)
    if (!existing || phase(job) >= phase(existing)) {
      // Settlement is durable and monotone for this unique execution ID. A
      // delayed terminal snapshot cannot reclaim its already released lease.
      const retained = existing?.scheduling?.settlement === 'confirmed' && job.scheduling
        ? { ...job, scheduling: { ...job.scheduling, settlement: 'confirmed' as const, leaseHeld: false } }
        : job
      reconciled.set(job.id, retained)
    }
  }
  return [...reconciled.values()].sort((left, right) =>
    compareTimestamps(right.createdAt, left.createdAt) || right.id.localeCompare(left.id))
}
