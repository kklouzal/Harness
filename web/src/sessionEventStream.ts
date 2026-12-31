import { onPageReturn } from './pageReturn.ts'
import type { EventSourceConnection } from './reconnectingEventSource.ts'
import { SessionEndedError, sessionTransport, type SessionBinding, type SessionTransport } from './sessionTransport.ts'

// A browser EventSource cannot send the session-context header, so private streams read server-sent events
// over fetch (spec 17.2). This speaks the same text/event-stream format and presents the same connection
// surface, and openReconnectingEventSource remains the only owner of reconnection.

/** One event's retained text; a larger one ends the connection rather than growing without bound. */
const MAX_BUFFERED_CHARACTERS = 64 * 1024 * 1024

/** Every private stream sends at least a comment each 15 seconds (docs/api.md). A connection that several checks in a row
 * found silent is gone although nothing closed it, as after a network change or a sleep. Checks are counted rather than
 * time: a page the browser had frozen reads what arrived meanwhile before the silence can add up. After a sleep or on
 * another network the connection is likely gone, so there the first missing comment ends it (returnMilliseconds late). */
type SilenceLimit = { checkMilliseconds: number; checks: number; returnMilliseconds: number }
const SILENCE_LIMIT: SilenceLimit = { checkMilliseconds: 15_000, checks: 4, returnMilliseconds: 3_000 }

type ParsedEvent = { type: string; data: string; lastEventId: string }

/** The event-stream line and field rules of the HTML standard's "interpret an event stream". */
export function createEventStreamParser(dispatch: (event: ParsedEvent) => void, maxCharacters = MAX_BUFFERED_CHARACTERS): (chunk: string) => void {
  // The current line's text from earlier chunks, which holds no line end. It is joined only when its line ends, so a
  // long line arriving in many chunks is copied once rather than at every chunk.
  let pending: string[] = []
  let pendingCharacters = 0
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
    const carriageReturns = text.includes('\r')
    let start = 0
    for (;;) {
      const end = nextLineEnd(text, start, carriageReturns)
      if (end >= text.length) break
      const piece = text.slice(start, end)
      line(pending.length > 0 ? pending.join('') + piece : piece)
      pending = []
      pendingCharacters = 0
      start = end + 1
      if (text[end] === '\r') {
        if (start === text.length) skipLineFeed = true
        else if (text[start] === '\n') start += 1
      }
    }
    if (start < text.length) {
      pending.push(start === 0 ? text : text.slice(start))
      pendingCharacters += text.length - start
    }
    if (pendingCharacters + dataCharacters > maxCharacters) throw new Error('A server-sent event exceeded the client bound.')
  }
}

/** Without a carriage return in the text, a search for one would rescan the rest of the text at every line. */
function nextLineEnd(text: string, from: number, carriageReturns: boolean): number {
  const lineFeed = text.indexOf('\n', from)
  if (!carriageReturns) return lineFeed < 0 ? text.length : lineFeed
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

  constructor(path: string, binding: SessionBinding | null, transport: SessionTransport, silence: SilenceLimit) {
    super()
    void this.run(path, binding, transport, silence)
  }

  close(): void {
    this.abort.abort()
  }

  private async run(path: string, binding: SessionBinding | null, transport: SessionTransport, silence: SilenceLimit): Promise<void> {
    let refused: number | null = null
    let interrupted = false
    const interrupt = () => { interrupted = true; this.abort.abort() }
    // A suspension closes this connection. The owner's reconnect then waits in the transport for the outcome.
    const stopWatching = transport.onSuspend(interrupt)
    try {
      if (!binding) throw new SessionEndedError()
      await transport.whenResumed(binding)
      if (this.abort.signal.aborted) return
      await transport.exchange(path, {
        headers: { Accept: 'text/event-stream' },
        cache: 'no-store',
        signal: this.abort.signal,
      }, async (response) => {
        const type = response.headers.get('Content-Type') ?? ''
        if (!response.ok || !response.body || !/^text\/event-stream\b/i.test(type)) {
          void response.body?.cancel().catch(() => undefined)
          // A refusal that another attempt cannot change (the stream's subject is gone or its cursor invalid).
          if (response.status === 400 || response.status === 404 || response.status === 409 || response.status === 410) refused = response.status
          return
        }
        this.onopen?.(new Event('open'))
        await this.read(response.body, silence, interrupt)
      }, binding)
      if (!this.abort.signal.aborted || interrupted) this.fail(refused)
    } catch (failure) {
      // A connection of an ended session stays closed: nothing may reconnect it to whoever is signed in now.
      if (failure instanceof SessionEndedError) return
      if (!this.abort.signal.aborted || interrupted) this.fail()
    } finally {
      stopWatching()
    }
  }

  private async read(body: ReadableStream<Uint8Array>, silence: SilenceLimit, interrupt: () => void): Promise<void> {
    const decoder = new TextDecoder()
    const reader = body.getReader()
    const feed = createEventStreamParser(({ type, data, lastEventId }) => {
      if (!this.abort.signal.aborted) this.dispatchEvent(new MessageEvent(type, { data, lastEventId }))
    })
    let silentChecks = 0
    let heardAt = Date.now()
    let pieces = 0
    let checkedAt = heardAt
    let returnCheck: ReturnType<typeof setTimeout> | undefined
    const checkReturn = () => {
      clearTimeout(returnCheck)
      const before = pieces
      returnCheck = setTimeout(() => { if (pieces === before) interrupt() },
        Math.max(0, heardAt + silence.checkMilliseconds - Date.now()) + silence.returnMilliseconds)
    }
    const watch = setInterval(() => {
      if (++silentChecks >= silence.checks) { interrupt(); return }
      // A computer that slept with the page in view tells it nothing; only its clock has moved on.
      const now = Date.now()
      if (now - checkedAt > 2 * silence.checkMilliseconds) checkReturn()
      checkedAt = now
    }, silence.checkMilliseconds)
    const stopReturn = onPageReturn(checkReturn)
    const stopWatching = () => { clearInterval(watch); clearTimeout(returnCheck); stopReturn() }
    // A closed connection is not watched, also when its body never settles.
    this.abort.signal.addEventListener('abort', stopWatching, { once: true })
    try {
      for (;;) {
        const { done, value } = await reader.read()
        if (done || this.abort.signal.aborted) return
        silentChecks = 0
        heardAt = Date.now()
        pieces++
        feed(decoder.decode(value, { stream: true }))
      }
    } finally {
      stopWatching()
      void reader.cancel().catch(() => undefined)
    }
  }

  private fail(refused: number | null = null): void {
    const event = new Event('error')
    if (refused !== null) Object.defineProperty(event, STREAM_REFUSAL, { value: refused })
    this.onerror?.(event)
  }
}

/**
 * A connection factory for {@link openReconnectingEventSource}, pinned to the session bound now. Every
 * reconnection sends that session's context and carries on only while it is still bound.
 */
export function sessionEventSource(path: string | (() => string), transport: SessionTransport = sessionTransport,
  silence: SilenceLimit = SILENCE_LIMIT): () => EventSourceConnection {
  const binding = transport.current()
  return () => new FetchEventSource(typeof path === 'string' ? path : path(), binding, transport, silence)
}

const STREAM_REFUSAL = Symbol('streamRefusal')

/** The HTTP status of a stream request the server refused for good (400, 404, 409, 410), or null for any other failure. */
export const streamRefusal = (event: Event): number | null =>
  (event as Event & { [STREAM_REFUSAL]?: number })[STREAM_REFUSAL] ?? null
