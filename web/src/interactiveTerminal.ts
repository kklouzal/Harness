import { isRecord } from './jsonValues.ts'
export const maxInteractiveTerminalOutputBytes = 1_048_576

export const interactiveTerminalStatuses = [
  'running',
  'succeeded',
  'failed',
  'terminated',
  'timed_out',
  'output_limit_exceeded',
  'execution_failed',
] as const

export type InteractiveTerminalStatus = typeof interactiveTerminalStatuses[number]

export type InteractiveTerminalEvent = {
  sessionId: string
  status: InteractiveTerminalStatus
  exitCode: number | null
  output: string
  startOffset: number
  nextOffset: number
  outputBytes: number
  hasMore: boolean
  rows: number
  columns: number
  startedAt: string | null
  completedAt: string | null
  error: string | null
}

const statuses = new Set<string>(interactiveTerminalStatuses)
const isNullableInteger = (value: unknown): value is number | null =>
  value === null || (typeof value === 'number' && Number.isSafeInteger(value))
const isNullableString = (value: unknown): value is string | null =>
  value === null || typeof value === 'string'
const isNullableTimestamp = (value: unknown): value is string | null =>
  value === null || (typeof value === 'string' && Number.isFinite(Date.parse(value)))

/**
 * Validates one terminal frame at the reader's cursor. A `windowed` session (a project terminal,
 * docs/coding.md) keeps only its newest output at absolute offsets: a frame may then start past
 * the cursor, which reports that older output was dropped, and the stream may exceed 1 MiB.
 */
export function isInteractiveTerminalEvent(
  value: unknown,
  sessionId: string,
  expectedOffset: number,
  windowed = false,
): value is InteractiveTerminalEvent {
  if (!isRecord(value) || value.sessionId !== sessionId ||
      typeof value.status !== 'string' || !statuses.has(value.status) ||
      !isNullableInteger(value.exitCode) || typeof value.output !== 'string' ||
      typeof value.startOffset !== 'number' || !Number.isSafeInteger(value.startOffset) ||
      (windowed ? value.startOffset < expectedOffset : value.startOffset !== expectedOffset) ||
      typeof value.nextOffset !== 'number' ||
      !Number.isSafeInteger(value.nextOffset) || value.nextOffset < value.startOffset ||
      (value.output.length === 0) !== (value.nextOffset === value.startOffset) ||
      typeof value.outputBytes !== 'number' || !Number.isSafeInteger(value.outputBytes) ||
      value.outputBytes < value.nextOffset ||
      (!windowed && value.outputBytes > maxInteractiveTerminalOutputBytes) ||
      typeof value.hasMore !== 'boolean' || value.hasMore !== (value.nextOffset < value.outputBytes) ||
      typeof value.rows !== 'number' || !Number.isInteger(value.rows) ||
      value.rows < 1 || value.rows > 500 || typeof value.columns !== 'number' ||
      !Number.isInteger(value.columns) || value.columns < 1 || value.columns > 500 ||
      !isNullableTimestamp(value.startedAt) || !isNullableTimestamp(value.completedAt) ||
      !isNullableString(value.error)) return false

  return value.status !== 'running' || value.completedAt === null
}

export function interactiveTerminalEventsPath(
  conversationId: string,
  runId: string,
  sessionId: string,
  offset: number,
): string {
  return `/api/conversations/${encodeURIComponent(conversationId)}` +
    `/runs/${encodeURIComponent(runId)}` +
    `/interactive-sessions/${encodeURIComponent(sessionId)}/events?offset=${offset}`
}

export function interactiveTerminalEventIsComplete(event: InteractiveTerminalEvent): boolean {
  return event.status !== 'running' && !event.hasMore
}
