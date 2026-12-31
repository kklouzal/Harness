import { onPageReturn } from './pageReturn.ts'

export type EventSourceConnection = {
  addEventListener(type: string, listener: EventListenerOrEventListenerObject): void
  close(): void
  onerror: ((event: Event) => void) | null
  onopen: ((event: Event) => void) | null
}

/** Reconnect delays: exponential from `initialMilliseconds`, capped at `maximumMilliseconds`, with full jitter. */
export type ReconnectBackoff = {
  initialMilliseconds: number
  maximumMilliseconds: number
  /** A uniform value in [0, 1). */
  random: () => number
}

export const DEFAULT_RECONNECT_BACKOFF: ReconnectBackoff = {
  initialMilliseconds: 1_000,
  maximumMilliseconds: 30_000,
  random: Math.random,
}

/**
 * The wait before reconnect attempt `failures` (1 for the first retry after a failure): uniformly random below
 * min(maximum, initial · 2^(failures − 1)). Full jitter spreads the reconnects of every open tab after a server
 * restart instead of sending them together, and the cap bounds the wait once the server is back.
 */
export function reconnectDelay(failures: number, backoff: ReconnectBackoff): number {
  const ceiling = Math.min(backoff.maximumMilliseconds, backoff.initialMilliseconds * 2 ** Math.max(0, failures - 1))
  return Math.floor(backoff.random() * ceiling)
}

/**
 * One event stream that replaces its connection after an error (the native source's own retry is closed off so
 * this owner alone schedules reconnects, with {@link reconnectDelay}). Consecutive failures double the delay;
 * a successful open resets it. A page that is shown again or back on a network does not wait for the delay.
 * The returned function stops it, including a pending reconnect.
 */
export function openReconnectingEventSource(
  create: () => EventSourceConnection,
  configure: (connection: EventSourceConnection) => void,
  onOpen: () => void,
  /** Called on each failure; returning false ends the stream instead of reconnecting (the failure is permanent). */
  onDisconnect: (event: Event) => boolean | void,
  backoff: ReconnectBackoff = DEFAULT_RECONNECT_BACKOFF,
  onReturn: typeof onPageReturn = onPageReturn,
): () => void {
  let connection: EventSourceConnection | null = null
  let retryTimer: ReturnType<typeof setTimeout> | null = null
  let stopped = false
  let failures = 0

  const connect = () => {
    if (stopped) return
    const current = create()
    connection = current
    configure(current)
    current.onopen = () => {
      if (stopped || connection !== current) return
      failures = 0
      onOpen()
    }
    current.onerror = (event) => {
      if (stopped || connection !== current) return
      current.close()
      connection = null
      if (onDisconnect(event) === false) { stopped = true; stopReturn(); return }
      failures += 1
      retryTimer = setTimeout(retry, reconnectDelay(failures, backoff))
    }
  }
  const retry = () => {
    if (retryTimer === null) return
    clearTimeout(retryTimer)
    retryTimer = null
    connect()
  }

  const stopReturn = onReturn(retry)
  connect()
  return () => {
    if (stopped) return
    stopped = true
    stopReturn()
    if (retryTimer !== null) clearTimeout(retryTimer)
    retryTimer = null
    connection?.close()
    connection = null
  }
}
