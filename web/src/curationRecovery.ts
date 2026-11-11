import { isRecord } from './jsonValues.ts'
import { maintenanceFailureLabel } from './wikiMaintenanceLabels.ts'

export type CurationRequeueResult = { requeued: number; remainingFailed: number }
export type CurationFailureCount = { error: string | null; count: number }

type Request = <T,>(path: string, init?: RequestInit) => Promise<T>

// Mirrors the server's per-call bound; a larger acknowledged count is invalid.
export const maxCurationRequeueBatch = 100
const count = (value: unknown): value is number =>
  typeof value === 'number' && Number.isSafeInteger(value) && value >= 0

export function curationRetryPath(agentId: string): string {
  return `/api/agents/${encodeURIComponent(agentId)}/memory-wiki/curation/retry`
}

// Coarse persisted categories only; a missing/unrecognized category is shown as such.
export function describeCurationFailures(failures: CurationFailureCount[] | undefined): string {
  if (!failures || failures.length === 0) return ''
  return failures.map((failure) =>
    `${failure.count} ${failure.error === null ? 'unclassified' : maintenanceFailureLabel(failure.error)}`).join(' · ')
}

export async function requeueFailedCuration(
  request: Request, agentId: string, acknowledged: () => void,
): Promise<CurationRequeueResult> {
  const result = await request<unknown>(curationRetryPath(agentId), { method: 'POST' })
  // A 2xx acknowledgement is retained before validating its DTO or refreshing
  // status. Neither failure can justify automatically replaying the POST.
  acknowledged()
  if (!isRecord(result) || !count(result.requeued) || result.requeued < 1 ||
      result.requeued > maxCurationRequeueBatch || !count(result.remainingFailed))
    throw new Error('Requeue was acknowledged, but its result was invalid. Refresh status; do not repeat automatically.')
  return { requeued: result.requeued, remainingFailed: result.remainingFailed }
}

/** What to show when a requeue was not accepted. The server answers 409 when none of the failed requests can be
 * requeued (MemoryEditQueue.RequeueFailedAsync): each was replaced by a later request, or changed meanwhile. */
export function describeRequeueRefusal(reason: unknown): string {
  if (typeof reason === 'object' && reason !== null && (reason as { status?: unknown }).status === 409)
    return 'None of the failed requests can be requeued: each was replaced by a later request (the same request sent again, or a later Correct or Forget), or changed just now. They stay listed as failed; refresh to see the current state.'
  return reason instanceof Error ? reason.message : 'The requeue could not be sent.'
}
