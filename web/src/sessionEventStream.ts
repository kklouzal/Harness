import type { EventSourceConnection } from './reconnectingEventSource.ts'
import { SessionEndedError, sessionTransport, type SessionBinding, type SessionTransport } from './sessionTransport.ts'

// A browser EventSource cannot send the session-context header, so private streams read server-sent events
// over fetch (spec 17.2). This speaks the same text/event-stream format and presents the same connection
// surface, and openReconnectingEventSource remains the only owner of reconnection.

/** One event's retained text; a larger one ends the connection rather than growing without bound. */
const MAX_BUFFERED_CHARACTERS = 64 * 1024 * 1024

type ParsedEvent = { type: string; data: string; lastEventId: string }

/** The event-stream line and field rules of the HTML standard's "interpret an event stream". */
export function createEventStreamParser(dispatch: (event: ParsedEvent) => void, maxCharacters = MAX_BUFFERED_CHARACTERS): (chunk: string) => void {
  let buffer = ''
  let scanned = 0
  let skipLineFeed = false
  let eventType = ''
  let data: string[] = []
  let dataCharacters = 0
  let lastEventId = ''

  const line = (text: string) => {
    if (text === '') {
      if (data.length > 0) dispatch({ type: eventType || 'message', data: data.join('\n'), lastEventId })
      eventType = ''
      data = []
      dataCharacters = 0
      return
    }
    if (text.startsWith(':')) return
    const colon = text.indexOf(':')
    const field = colon < 0 ? text : text.slice(0, colon)
    let value = colon < 0 ? '' : text.slice(colon + 1)
    if (value.startsWith(' ')) value = value.slice(1)
    if (field === 'event') eventType = value
    else if (field === 'data') {
      data.push(value)
      dataCharacters += value.length
    } else if (field === 'id' && !value.includes('\0')) lastEventId = value
  }

  return (chunk) => {
    let text = chunk
    if (skipLineFeed && text.length > 0) {
      if (text[0] === '\n') text = text.slice(1)
      skipLineFeed = false
    }
    buffer += text
    let start = 0
    for (;;) {
      const end = nextLineEnd(buffer, scanned)
      if (end >= buffer.length) {
        scanned = buffer.length
        break
      }
      const terminator = buffer[end]
      line(buffer.slice(start, end))
      start = end + 1
      if (terminator === '\r') {
        if (start === buffer.length) skipLineFeed = true
        else if (buffer[start] === '\n') start += 1
      }
      scanned = start
    }
    if (start > 0) {
      buffer = buffer.slice(start)
      scanned -= start
    }
    if (buffer.length + dataCharacters > maxCharacters) throw new Error('A server-sent event exceeded the client bound.')
  }
}

function nextLineEnd(text: string, from: number): number {
  const lineFeed = text.indexOf('\n', from)
  const carriageReturn = text.indexOf('\r', from)
  if (lineFeed < 0 && carriageReturn < 0) return text.length
  if (lineFeed < 0) return carriageReturn
  if (carriageReturn < 0) return lineFeed
  return Math.min(lineFeed, carriageReturn)
}

class FetchEventSource extends EventTarget implements EventSourceConnection {
  onerror: ((event: Event) => void) | null = null
  onopen: ((event: Event) => void) | null = null
  private readonly abort = new AbortController()
  private interrupted = false

  constructor(path: string, binding: SessionBinding | null, transport: SessionTransport) {
    super()
    void this.run(path, binding, transport)
  }

  close(): void {
    this.abort.abort()
  }

  private async run(path: string, binding: SessionBinding | null, transport: SessionTransport): Promise<void> {
    try {
      if (!binding) throw new SessionEndedError()
      await transport.whenResumed(binding)
      if (this.abort.signal.aborted) return
      // A suspension closes this connection. The owner's reconnect then waits in the transport for the outcome.
      const stopWatching = transport.onSuspend(() => { this.interrupted = true; this.abort.abort() })
      try {
        const response = await transport.fetch(path, {
          headers: { Accept: 'text/event-stream' },
          cache: 'no-store',
          signal: this.abort.signal,
        }, binding)
        if (this.abort.signal.aborted) {
          void response.body?.cancel().catch(() => undefined)
          if (this.interrupted) this.fail()
          return
        }
        const type = response.headers.get('Content-Type') ?? ''
        if (!response.ok || !response.body || !/^text\/event-stream\b/i.test(type)) {
          void response.body?.cancel().catch(() => undefined)
          this.fail()
          return
        }
        this.onopen?.(new Event('open'))
        await this.read(response.body)
        if (!this.abort.signal.aborted || this.interrupted) this.fail()
      } finally {
        stopWatching()
      }
    } catch (failure) {
      // A connection of an ended session stays closed: nothing may reconnect it to whoever is signed in now.
      if (failure instanceof SessionEndedError) return
      if (!this.abort.signal.aborted || this.interrupted) this.fail()
    }
  }

  private async read(body: ReadableStream<Uint8Array>): Promise<void> {
    const decoder = new TextDecoder()
    const reader = body.getReader()
    const feed = createEventStreamParser(({ type, data, lastEventId }) => {
      if (!this.abort.signal.aborted) this.dispatchEvent(new MessageEvent(type, { data, lastEventId }))
    })
    try {
      for (;;) {
        const { done, value } = await reader.read()
        if (done || this.abort.signal.aborted) return
        feed(decoder.decode(value, { stream: true }))
      }
    } finally {
      void reader.cancel().catch(() => undefined)
    }
  }

  private fail(): void {
    this.onerror?.(new Event('error'))
  }
}

/**
 * A connection factory for {@link openReconnectingEventSource}, pinned to the session bound now. Every
 * reconnection sends that session's context and carries on only while it is still bound.
 */
export function sessionEventSource(path: string | (() => string), transport: SessionTransport = sessionTransport): () => EventSourceConnection {
  const binding = transport.current()
  return () => new FetchEventSource(typeof path === 'string' ? path : path(), binding, transport)
}
