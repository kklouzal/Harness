import { isRecord } from './jsonValues.ts'
import { sortByTimestampThenId } from './timestampOrder.ts'
import type { ReasoningMessage } from './appTypes.ts'

/** Server bound for one content read (FeatureEndpoints.MaxReasoningContentIds). */
export const MAX_REASONING_CONTENT_IDS = 32
/** Batches in flight at once: leaves browser connections for the live stream and other reads. */
export const REASONING_CONTENT_CONCURRENCY = 2

export type ReasoningContentState =
  | { status: 'loading' }
  | { status: 'loaded'; content: string }
  | { status: 'missing' }
  | { status: 'failed'; error: string }

/**
 * On-demand reasoning text for one conversation's lifetime. IDs requested in the same
 * tick are coalesced into reads of at most MAX_REASONING_CONTENT_IDS, with at most
 * `concurrency` reads in flight; IDs requested while reads are in flight join the next
 * read. Each ID's state is cached (rows are insert-only, so loaded text never changes):
 * a loaded or missing ID is never read again, a failed one only through `retry`.
 * `dispose` aborts reads in flight and drops queued IDs; later requests are ignored.
 * State objects are stable until that ID changes state, so `get` suits
 * useSyncExternalStore; listeners are per ID.
 */
export type ReasoningContentLoader = {
  get(id: string): ReasoningContentState | undefined
  request(id: string): void
  retry(id: string): void
  subscribe(id: string, listener: () => void): () => void
  dispose(): void
}

type ReadBatch = (ids: string[], signal: AbortSignal) => Promise<unknown>

const LOADING: ReasoningContentState = { status: 'loading' }
const MISSING: ReasoningContentState = { status: 'missing' }

export function createReasoningContentLoader({
  read,
  concurrency = REASONING_CONTENT_CONCURRENCY,
  schedule = queueMicrotask,
}: {
  read: ReadBatch
  concurrency?: number
  schedule?: (flush: () => void) => void
}): ReasoningContentLoader {
  const states = new Map<string, ReasoningContentState>()
  const listeners = new Map<string, Set<() => void>>()
  const queue: string[] = []
  const controllers = new Set<AbortController>()
  let flushScheduled = false
  let disposed = false

  const set = (id: string, state: ReasoningContentState) => {
    states.set(id, state)
    for (const listener of listeners.get(id) ?? []) listener()
  }

  const start = (ids: string[]) => {
    const controller = new AbortController()
    controllers.add(controller)
    read(ids, controller.signal).then(
      (value) => {
        if (controller.signal.aborted) return
        const contents = decodeReasoningContents(value, ids)
        for (const id of ids) {
          const content = contents?.get(id)
          set(id, contents === null
            ? { status: 'failed', error: 'Reasoning returned an invalid response.' }
            : content === undefined ? MISSING : { status: 'loaded', content })
        }
      },
      (reason: unknown) => {
        if (controller.signal.aborted) return
        const error = reason instanceof Error ? reason.message : 'Could not load reasoning.'
        for (const id of ids) set(id, { status: 'failed', error })
      },
    ).finally(() => {
      controllers.delete(controller)
      if (!disposed) pump()
    })
  }

  const pump = () => {
    while (!disposed && queue.length > 0 && controllers.size < concurrency)
      start(queue.splice(0, MAX_REASONING_CONTENT_IDS))
  }

  const enqueue = (id: string) => {
    set(id, LOADING)
    queue.push(id)
    if (flushScheduled) return
    flushScheduled = true
    schedule(() => {
      flushScheduled = false
      pump()
    })
  }

  return {
    get: (id) => states.get(id),
    request(id) {
      if (!disposed && !states.has(id)) enqueue(id)
    },
    retry(id) {
      if (!disposed && states.get(id)?.status === 'failed') enqueue(id)
    },
    subscribe(id, listener) {
      let group = listeners.get(id)
      if (!group) listeners.set(id, group = new Set())
      group.add(listener)
      return () => {
        group.delete(listener)
        if (group.size === 0 && listeners.get(id) === group) listeners.delete(id)
      }
    },
    dispose() {
      disposed = true
      queue.length = 0
      for (const controller of controllers) controller.abort()
      controllers.clear()
    },
  }
}

/** `[{ id, content }]` for requested IDs only, each at most once with nonempty text; null otherwise. */
export function decodeReasoningContents(value: unknown, requested: readonly string[]): Map<string, string> | null {
  if (!Array.isArray(value) || value.length > requested.length) return null
  const allowed = new Set(requested)
  const contents = new Map<string, string>()
  for (const row of value) {
    if (!isRecord(row) || typeof row.id !== 'string' || !allowed.has(row.id) || contents.has(row.id) ||
        typeof row.content !== 'string' || row.content.length === 0) return null
    contents.set(row.id, row.content)
  }
  return contents
}

/** The reasoning-content read path for `ids` (comma-separated UUIDs; no escaping needed). */
export const reasoningContentPath = (conversationId: string, ids: readonly string[]) =>
  `/api/conversations/${encodeURIComponent(conversationId)}/reasoning-messages/content?ids=${ids.map(encodeURIComponent).join(',')}`

/**
 * Rows merged by ID in (createdAt, id) order. Rows are insert-only, so a row whose text is
 * known is kept as is: a later copy read without its text never drops it.
 */
export function mergeReasoningMessages(current: ReasoningMessage[], updates: ReasoningMessage[]): ReasoningMessage[] {
  const merged = new Map(current.map((row) => [row.id, row]))
  for (const row of updates) if (merged.get(row.id)?.content === undefined) merged.set(row.id, row)
  return sortByTimestampThenId(merged.values(), (row) => row.createdAt, (row) => row.id)
}

/** UTF-8 octets of well-formed text (server rows are valid UTF-8), without encoding it. */
export function utf8ByteLength(text: string): number {
  let bytes = text.length
  for (let index = 0; index < text.length; index += 1) {
    const unit = text.charCodeAt(index)
    if (unit >= 0x80) bytes += unit >= 0x800 && (unit < 0xd800 || unit > 0xdfff) ? 2 : 1
  }
  return bytes
}
