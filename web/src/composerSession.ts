import type { QueuedTurn } from './composerQueue.ts'

export const COMPOSER_SESSION_KEY = 'harness.composer-session.v1'
export const AMBIGUOUS_DISPATCH_ERROR = 'Delivery status is unknown after reload. Inspect conversation history before retrying.'
const MAX_CONTENT_LENGTH = 20_000
const phases = new Set<QueuedTurn['phase']>(['pending', 'dispatching', 'waiting-for-terminal', 'failed'])

export type ComposerSessionState = {
  drafts: Record<string, string>
  queues: Record<string, QueuedTurn[]>
}

export const emptyComposerSession = (): ComposerSessionState => ({ drafts: {}, queues: {} })

let fallbackQueueIdSequence = 0

type QueueIdDependencies = {
  crypto?: { randomUUID?: () => string } | null
  now?: () => number
  random?: () => number
}

export function createQueueItemId(dependencies: QueueIdDependencies = {}): string {
  const crypto = dependencies.crypto === undefined ? globalThis.crypto : dependencies.crypto
  if (typeof crypto?.randomUUID === 'function') return crypto.randomUUID()

  const now = dependencies.now ?? Date.now
  const random = dependencies.random ?? Math.random
  fallbackQueueIdSequence += 1
  return [
    now().toString(36),
    fallbackQueueIdSequence.toString(36),
    random().toString(36).slice(2),
    random().toString(36).slice(2),
  ].join('-')
}

const validKey = (value: unknown): value is string => typeof value === 'string' && value.length > 0

export function decodeComposerSession(raw: string | null): ComposerSessionState {
  if (raw === null) return emptyComposerSession()
  let value: unknown
  try { value = JSON.parse(raw) } catch { return emptyComposerSession() }
  if (!value || typeof value !== 'object' || (value as { version?: unknown }).version !== 1)
    return emptyComposerSession()

  const record = value as { drafts?: unknown; queues?: unknown }
  const drafts: Record<string, string> = {}
  if (record.drafts && typeof record.drafts === 'object' && !Array.isArray(record.drafts)) {
    for (const [conversationId, content] of Object.entries(record.drafts)) {
      if (validKey(conversationId) && typeof content === 'string' && content.length <= MAX_CONTENT_LENGTH)
        drafts[conversationId] = content
    }
  }

  const queues: Record<string, QueuedTurn[]> = {}
  if (record.queues && typeof record.queues === 'object' && !Array.isArray(record.queues)) {
    for (const [conversationId, candidate] of Object.entries(record.queues)) {
      if (!validKey(conversationId) || !Array.isArray(candidate)) continue
      const queue: QueuedTurn[] = []
      for (const item of candidate) {
        if (!item || typeof item !== 'object') continue
        const turn = item as Record<string, unknown>
        if (!validKey(turn.id) || typeof turn.content !== 'string' || !turn.content.trim()
          || turn.content.length > MAX_CONTENT_LENGTH || !phases.has(turn.phase as QueuedTurn['phase'])) continue
        if (turn.retryAfterRunId !== undefined && turn.retryAfterRunId !== null && !validKey(turn.retryAfterRunId)) continue
        if (turn.error !== undefined && typeof turn.error !== 'string') continue
        let phase = turn.phase as QueuedTurn['phase']
        let error = turn.error as string | undefined
        let retryAfterRunId = turn.retryAfterRunId as string | null | undefined
        if (phase === 'dispatching') {
          phase = 'failed'
          error = AMBIGUOUS_DISPATCH_ERROR
          retryAfterRunId = undefined
        }
        queue.push({
          id: turn.id,
          content: turn.content,
          phase,
          ...(retryAfterRunId !== undefined ? { retryAfterRunId } : {}),
          ...(error !== undefined ? { error } : {}),
        })
      }
      if (queue.length > 0) queues[conversationId] = queue
    }
  }
  return { drafts, queues }
}

export function encodeComposerSession(state: ComposerSessionState): string {
  return JSON.stringify({ version: 1, drafts: state.drafts, queues: state.queues })
}
