import { isRecord } from './jsonValues.ts'

/** Server bound for one by-ID content read (FeatureEndpoints.MaxContentReadIds). */
export const MAX_CONTENT_READ_IDS = 32
/** Reads in flight at once: leaves browser connections for the live stream and other reads. */
export const CONTENT_READ_CONCURRENCY = 2

export type ContentState<T> =
  | { status: 'loading' }
  | { status: 'loaded'; value: T }
  | { status: 'missing' }
  | { status: 'failed'; error: string }

/**
 * Row content read on demand (reasoning text, tool output) for one loaded conversation
 * lifecycle. IDs requested in the same tick are coalesced into reads of at most
 * MAX_CONTENT_READ_IDS, with at most `concurrency` reads in flight; IDs requested while
 * reads are in flight join the next read. Each ID's state is cached for the lifecycle: a
 * loaded or missing ID is never read again, a failed one only through `retry`. That is
 * valid only for content that does not change after the row is listed without it
 * (reasoning rows are insert-only; tool output is omitted only once a row has succeeded,
 * see ToolOutputColumns on the server), and a row that later arrives with its own content
 * renders that content instead. `dispose` aborts reads in flight and drops queued IDs;
 * later requests are ignored. State objects are stable until that ID changes state, so
 * `get` suits useSyncExternalStore; listeners are per ID.
 */
export type ContentLoader<T> = {
  get(id: string): ContentState<T> | undefined
  request(id: string): void
  retry(id: string): void
  subscribe(id: string, listener: () => void): () => void
  dispose(): void
}

/** One response row: its ID and decoded content, or null when the row is invalid. */
export type ContentRowDecoder<T> = (row: Record<string, unknown>) => { id: string; value: T } | null

const LOADING = { status: 'loading' } as const
const MISSING = { status: 'missing' } as const

export function createContentLoader<T>({
  read,
  decodeRow,
  concurrency = CONTENT_READ_CONCURRENCY,
  schedule = queueMicrotask,
}: {
  read: (ids: string[], signal: AbortSignal) => Promise<unknown>
  decodeRow: ContentRowDecoder<T>
  concurrency?: number
  schedule?: (flush: () => void) => void
}): ContentLoader<T> {
  const states = new Map<string, ContentState<T>>()
  const listeners = new Map<string, Set<() => void>>()
  const queue: string[] = []
  const controllers = new Set<AbortController>()
  let flushScheduled = false
  let disposed = false

  const set = (id: string, state: ContentState<T>) => {
    states.set(id, state)
    for (const listener of listeners.get(id) ?? []) listener()
  }

  const start = (ids: string[]) => {
    const controller = new AbortController()
    controllers.add(controller)
    read(ids, controller.signal).then(
      (value) => {
        if (controller.signal.aborted) return
        const contents = decodeContentRows(value, ids, decodeRow)
        for (const id of ids) {
          if (contents === null) {
            set(id, { status: 'failed', error: 'The server returned an invalid response.' })
            continue
          }
          const content = contents.get(id)
          set(id, content === undefined ? MISSING : { status: 'loaded', value: content.value })
        }
      },
      (reason: unknown) => {
        if (controller.signal.aborted) return
        const error = reason instanceof Error ? reason.message : 'The read failed.'
        for (const id of ids) set(id, { status: 'failed', error })
      },
    ).finally(() => {
      controllers.delete(controller)
      if (!disposed) pump()
    })
  }

  const pump = () => {
    while (!disposed && queue.length > 0 && controllers.size < concurrency)
      start(queue.splice(0, MAX_CONTENT_READ_IDS))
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

/** Decoded rows for requested IDs only, each at most once; null when any row is invalid. */
export function decodeContentRows<T>(
  value: unknown, requested: readonly string[], decodeRow: ContentRowDecoder<T>,
): Map<string, { value: T }> | null {
  if (!Array.isArray(value) || value.length > requested.length) return null
  const allowed = new Set(requested)
  const contents = new Map<string, { value: T }>()
  for (const row of value) {
    const decoded = isRecord(row) ? decodeRow(row) : null
    if (decoded === null || !allowed.has(decoded.id) || contents.has(decoded.id)) return null
    contents.set(decoded.id, { value: decoded.value })
  }
  return contents
}

/** UTF-8 octets of well-formed text (server text is valid UTF-8), without encoding it.
 * Equals the server's octet_length for the same text. */
export function utf8ByteLength(text: string): number {
  let bytes = text.length
  for (let index = 0; index < text.length; index += 1) {
    const unit = text.charCodeAt(index)
    if (unit >= 0x80) bytes += unit >= 0x800 && (unit < 0xd800 || unit > 0xdfff) ? 2 : 1
  }
  return bytes
}
