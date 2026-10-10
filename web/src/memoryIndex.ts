import { isRecord } from './jsonValues.ts'

export type MemoryIndexFailure = {
  sourceMessageId: string
  attempts: number
  historicalAttempts?: number
  failureKind: 'transient' | 'permanent' | 'configuration' | 'protocol' | 'unexpected'
  errorCode: string
  error: string
  updatedAt: string
}

export type MemoryIndexStatus = {
  pending: number
  running: number
  retrying: number
  quarantined: number
  maxAttempts: number
  failures: MemoryIndexFailure[]
}

type Request = <T,>(path: string, init?: RequestInit) => Promise<T>
const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const count = (value: unknown): value is number =>
  typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
const errorCodes = new Set(['context_exceeded', 'transport', 'storage', 'timeout', 'invalid_response',
  'missing_provider', 'unsupported_provider', 'dimension_mismatch', 'invalid_input', 'index_failure', 'attempts_exhausted'])

export function memoryIndexPath(agentId: string): string {
  return `/api/agents/${encodeURIComponent(agentId)}/memory-index`
}

export function decodeMemoryIndexStatus(value: unknown): MemoryIndexStatus {
  if (!isRecord(value) || !['pending', 'running', 'retrying', 'quarantined'].every((key) => count(value[key])) ||
      !count(value.maxAttempts) || value.maxAttempts < 1 || !Array.isArray(value.failures) || value.failures.length > 100)
    throw new Error('Memory index status is invalid.')
  const ids = new Set<string>()
  for (const failure of value.failures) {
    if (!isRecord(failure) || typeof failure.sourceMessageId !== 'string' || !uuid.test(failure.sourceMessageId) ||
        !count(failure.attempts) || failure.attempts > value.maxAttempts ||
        ('historicalAttempts' in failure && (!count(failure.historicalAttempts) || failure.historicalAttempts < failure.attempts)) ||
        !['transient', 'permanent', 'configuration', 'protocol', 'unexpected'].includes(failure.failureKind as string) ||
        typeof failure.errorCode !== 'string' || !(errorCodes.has(failure.errorCode) || /^http_[1-5][0-9]{2}$/.test(failure.errorCode)) ||
        typeof failure.error !== 'string' || failure.error.length < 1 || failure.error.length > 2048 ||
        typeof failure.updatedAt !== 'string' || !Number.isFinite(Date.parse(failure.updatedAt)) ||
        ids.has(failure.sourceMessageId.toLowerCase()))
      throw new Error('Memory index failure metadata is invalid.')
    ids.add(failure.sourceMessageId.toLowerCase())
  }
  return value as MemoryIndexStatus
}

export async function retryMemoryIndexJobs(
  request: Request, agentId: string, sourceMessageIds: string[], acknowledged: () => void,
): Promise<number> {
  if (sourceMessageIds.length < 1 || sourceMessageIds.length > 100 ||
      sourceMessageIds.some((id) => !uuid.test(id)) ||
      new Set(sourceMessageIds.map((id) => id.toLowerCase())).size !== sourceMessageIds.length)
    throw new Error('Select 1–100 distinct quarantined source messages.')
  const result = await request<unknown>(`${memoryIndexPath(agentId)}/retry`, {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ sourceMessageIds }),
  })
  // A successful write acknowledgement is retained before validating its DTO or
  // refreshing status. Neither failure can justify automatically replaying POST.
  acknowledged()
  if (!isRecord(result) || result.retried !== sourceMessageIds.length)
    throw new Error('Recovery was acknowledged, but its result count was invalid. Refresh status; do not repeat automatically.')
  return result.retried as number
}
