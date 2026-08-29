export type EventSourceConnection = {
  addEventListener(type: string, listener: EventListenerOrEventListenerObject): void
  close(): void
  onerror: ((event: Event) => void) | null
  onopen: ((event: Event) => void) | null
}

export function openReconnectingEventSource(
  create: () => EventSourceConnection,
  configure: (connection: EventSourceConnection) => void,
  onOpen: () => void,
  onDisconnect: () => void,
  retryMilliseconds = 2_000,
): () => void {
  let connection: EventSourceConnection | null = null
  let retryTimer: ReturnType<typeof setTimeout> | null = null
  let stopped = false

  const connect = () => {
    if (stopped) return
    const current = create()
    connection = current
    configure(current)
    current.onopen = () => {
      if (!stopped && connection === current) onOpen()
    }
    current.onerror = () => {
      if (stopped || connection !== current) return
      current.close()
      connection = null
      onDisconnect()
      retryTimer = setTimeout(() => {
        retryTimer = null
        connect()
      }, retryMilliseconds)
    }
  }

  connect()
  return () => {
    if (stopped) return
    stopped = true
    if (retryTimer !== null) clearTimeout(retryTimer)
    retryTimer = null
    connection?.close()
    connection = null
  }
}
