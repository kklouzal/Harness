import { isRecord, isUuid } from './jsonValues.ts'

export type MemoryIndexFailure = {
  sourceMessageId: string
  attempts: number
  historicalAttempts?: number
  failureKind: 'transient' | 'permanent' | 'configuration' | 'protocol' | 'unexpected'
  errorCode: string
  error: string
  updatedAt: string
  /** Which message this is, for its owner: the conversation, who wrote it and when. Absent from older servers. */
  conversationId?: string
  conversationTitle?: string
  role?: 'user' | 'assistant'
  messageCreatedAt?: string
}

export type MemoryIndexStatus = {
  pending: number
  running: number
  retrying: number
  quarantined: number
  maxAttempts: number
  failures: MemoryIndexFailure[]
  /** Messages conversation recall can find now. Absent from older servers. */
  indexed?: number
}

type Request = <T,>(path: string, init?: RequestInit) => Promise<T>
const count = (value: unknown): value is number =>
  typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
const errorCodes = new Set(['context_exceeded', 'transport', 'storage', 'timeout', 'invalid_response',
  'missing_provider', 'unsupported_provider', 'dimension_mismatch', 'invalid_input', 'index_failure', 'attempts_exhausted'])

/** The source's conversation context: all four fields, or (an older server) none. */
function sourceContext(failure: Record<string, unknown>): boolean {
  if (failure.conversationId === undefined)
    return failure.conversationTitle === undefined && failure.role === undefined && failure.messageCreatedAt === undefined
  return isUuid(failure.conversationId) && typeof failure.conversationTitle === 'string' &&
    (failure.role === 'user' || failure.role === 'assistant') &&
    typeof failure.messageCreatedAt === 'string' && Number.isFinite(Date.parse(failure.messageCreatedAt))
}

const failureCodeLabels: Readonly<Record<string, string>> = {
  context_exceeded: 'too large for the embedding model',
  transport: 'embedding provider could not be reached',
  storage: 'database error',
  timeout: 'embedding provider timed out',
  invalid_response: 'embedding provider returned an invalid response',
  missing_provider: 'no embedding provider is set',
  unsupported_provider: 'the embedding provider cannot embed',
  dimension_mismatch: 'the provider serves a different vector size than its record',
  invalid_input: 'the message could not be prepared for embedding',
  index_failure: 'indexing failed',
  attempts_exhausted: 'gave up after repeated failures',
}

/** A failure code in words; an HTTP or unknown code is shown as it is. */
export function memoryIndexFailureLabel(code: string): string {
  const http = /^http_([1-5][0-9]{2})$/.exec(code)
  return http ? `embedding provider answered HTTP ${http[1]}` : failureCodeLabels[code] ?? code.replaceAll('_', ' ')
}

export function memoryIndexPath(agentId: string): string {
  return `/api/agents/${encodeURIComponent(agentId)}/memory-index`
}

export function decodeMemoryIndexStatus(value: unknown): MemoryIndexStatus {
  if (!isRecord(value) || !['pending', 'running', 'retrying', 'quarantined'].every((key) => count(value[key])) ||
      !count(value.maxAttempts) || value.maxAttempts < 1 || !Array.isArray(value.failures) || value.failures.length > 100 ||
      !(value.indexed === undefined || count(value.indexed)))
    throw new Error('Memory index status is invalid.')
  const ids = new Set<string>()
  for (const failure of value.failures) {
    if (!isRecord(failure) || !isUuid(failure.sourceMessageId) ||
        !count(failure.attempts) || failure.attempts > value.maxAttempts ||
        ('historicalAttempts' in failure && (!count(failure.historicalAttempts) || failure.historicalAttempts < failure.attempts)) ||
        !['transient', 'permanent', 'configuration', 'protocol', 'unexpected'].includes(failure.failureKind as string) ||
        typeof failure.errorCode !== 'string' || !(errorCodes.has(failure.errorCode) || /^http_[1-5][0-9]{2}$/.test(failure.errorCode)) ||
        typeof failure.error !== 'string' || failure.error.length < 1 || failure.error.length > 2048 ||
        typeof failure.updatedAt !== 'string' || !Number.isFinite(Date.parse(failure.updatedAt)) ||
        !sourceContext(failure) ||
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
      sourceMessageIds.some((id) => !isUuid(id)) ||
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
