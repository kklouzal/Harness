// The one path every same-origin /api/ request takes (spec 6.2, 17.2). Exactly one transport serves the
// page, and AccountSessionController is its only owner: it binds a session after authentication, unbinds
// it at teardown, and receives the refusals below. A module instance rather than a value threaded through
// props because every view's request helper defaults to `api`; the binding captured per request, not the
// module state, is what decides whose request it is.

const ANTIFORGERY_HEADER = 'X-Harness-Antiforgery'
const SESSION_CONTEXT_HEADER = 'X-Harness-Session-Context'
const SESSION_CONTEXT_QUERY = 'sessionContext'

/** Routes the server marks NoSessionContext: they run before, or independently of, a page's session. */
const contextFreeRoutes = new Set([
  '/api/auth/state',
  '/api/auth/login',
  '/api/auth/activate',
  '/api/auth/activate/check',
  '/api/auth/password-reset/request',
  '/api/auth/password-reset/complete',
  '/api/auth/password-reset/check',
  '/api/auth/recovery-email/verify',
])

const sessionCookieRoutes = new Set(['/api/auth/login', '/api/auth/logout', '/api/account/password'])

/** The request belongs to a session this page no longer holds. Nothing was sent, or its reply was discarded. */
export class SessionEndedError extends Error {
  constructor() {
    super('This page’s session has ended.')
    this.name = 'SessionEndedError'
  }
}

export type SessionIdentity = Readonly<{ sessionContext: string; userId: string }>

/** One authenticated page session. Its signal aborts every request and stream it started. */
export type SessionBinding = SessionIdentity & Readonly<{ signal: AbortSignal }>

export type SessionRefusal = 'authentication_required' | 'session_context_mismatch' | 'antiforgery_failed' | 'fresh_authentication_required'

export type SessionRefusalListener = (refusal: SessionRefusal, binding: SessionBinding | null) => void
/**
 * Asks the person to confirm their password for an action the server refused as stale; true once it is confirmed. When
 * `signal` aborts first, that request stops waiting (the promise rejects with its reason) and the others keep the dialog.
 */
export type Reauthenticator = (signal: AbortSignal | null) => Promise<boolean>

/** A request option beyond fetch's own: bounds each network exchange, not the wait for a password confirmation between them. */
export type SessionRequestInit = RequestInit & { timeoutMilliseconds?: number }

/** The person cancelled the password confirmation an action needed. The server refused it before it did anything. */
export class ReauthenticationCancelledError extends Error {
  constructor() {
    super('Cancelled. Nothing was changed.')
    this.name = 'ReauthenticationCancelledError'
  }
}

/** A network exchange outlasted the request's `timeoutMilliseconds`. Whether the server acted on it is unknown. */
export class RequestTimeoutError extends Error {
  constructor() {
    super('The request timed out.')
    this.name = 'RequestTimeoutError'
  }
}

const refusals: ReadonlyMap<number, SessionRefusal> = new Map([
  [401, 'authentication_required'],
  [409, 'session_context_mismatch'],
  [400, 'antiforgery_failed'],
  [403, 'fresh_authentication_required'],
])

const routeOf = (path: string): string => {
  const end = path.search(/[?#]/)
  return end < 0 ? path : path.slice(0, end)
}

const isUnsafeMethod = (method: string | undefined): boolean =>
  !['GET', 'HEAD', 'OPTIONS', 'TRACE'].includes((method ?? 'GET').toUpperCase())

export class SessionTransport {
  private binding: (SessionBinding & { abort: AbortController }) | null = null
  private antiforgeryToken: string | null = null
  private listener: SessionRefusalListener | null = null
  private reauthenticator: Reauthenticator | null = null
  private suspended: { resume: () => void; settled: Promise<void> } | null = null
  private readonly suspendListeners = new Set<() => void>()
  private readonly fetcher: () => typeof fetch

  constructor(fetcher: () => typeof fetch = () => globalThis.fetch) {
    this.fetcher = fetcher
  }

  setRefusalListener(listener: SessionRefusalListener | null): void {
    this.listener = listener
  }

  setReauthenticator(reauthenticator: Reauthenticator | null): void {
    this.reauthenticator = reauthenticator
  }

  setAntiforgeryToken(token: string): void {
    this.antiforgeryToken = token
  }

  /** The bound session, or null. Consumers capture it to keep a later request on the session that began the work. */
  current(): SessionBinding | null {
    return this.binding
  }

  /** Replaces any bound session: its requests and streams abort, and late replies are discarded. */
  bind(identity: SessionIdentity): SessionBinding {
    this.unbind()
    const abort = new AbortController()
    this.binding = { sessionContext: identity.sessionContext, userId: identity.userId, signal: abort.signal, abort }
    return this.binding
  }

  unbind(): void {
    const ended = this.binding
    this.binding = null
    this.releaseSuspension()
    ended?.abort.abort()
  }

  /**
   * Holds new requests and closes streams while the page may be restored from the back/forward cache or
   * frozen. A held request proceeds only if {@link resume} keeps the session; {@link unbind} rejects it.
   */
  suspend(): void {
    if (!this.binding || this.suspended) return
    let resume = () => undefined as void
    const settled = new Promise<void>((resolve) => { resume = resolve })
    this.suspended = { resume, settled }
    for (const listener of [...this.suspendListeners]) listener()
  }

  resume(): void {
    this.releaseSuspension()
  }

  private releaseSuspension(): void {
    const held = this.suspended
    this.suspended = null
    held?.resume()
  }

  /** Calls `listener` at each suspension, for streams to close. Returns the unsubscribe. */
  onSuspend(listener: () => void): () => void {
    this.suspendListeners.add(listener)
    return () => { this.suspendListeners.delete(listener) }
  }

  /** Resolves when no suspension holds the page, and throws if the binding did not survive it. */
  async whenResumed(binding: SessionBinding): Promise<void> {
    while (this.suspended) await this.suspended.settled
    if (this.binding !== binding) throw new SessionEndedError()
  }

  /**
   * One request and the reading of its reply: adds the session headers, classifies session refusals for the owner,
   * and discards a reply that outlives its session even when its HTTP request succeeded. `binding` pins a stream to
   * the session that opened it, so a reconnect is refused rather than silently adopting whoever is signed in now.
   * The links between the signals last exactly as long as `read`. `timeoutMilliseconds` bounds the request and the
   * reading of its reply, and starts again for the request sent after a password confirmation.
   */
  async exchange<T>(path: string, request: SessionRequestInit, read: (response: Response) => Promise<T>, binding: SessionBinding | null = this.binding,
    retried = false): Promise<T> {
    const { timeoutMilliseconds, ...init } = request
    if (!path.startsWith('/api/')) return read(await this.fetcher()(path, init))
    const route = routeOf(path)
    const contextFree = contextFreeRoutes.has(route)
    if (!contextFree) {
      if (!binding) throw new SessionEndedError()
      await this.whenResumed(binding)
    }
    const owner = contextFree ? null : binding
    const deadline = timeoutMilliseconds === undefined ? null : new AbortController()
    const timer = deadline ? setTimeout(() => deadline.abort(), timeoutMilliseconds) : undefined
    const cancellation = linkSignals([owner?.signal, init.signal, deadline?.signal])
    try {
      const send = () => {
        if (owner && this.binding !== owner) throw new SessionEndedError()
        const headers = new Headers(init.headers)
        if (isUnsafeMethod(init.method) && this.antiforgeryToken !== null) headers.set(ANTIFORGERY_HEADER, this.antiforgeryToken)
        if (owner) headers.set(SESSION_CONTEXT_HEADER, owner.sessionContext)
        return this.fetcher()(path, { ...init, headers, ...(cancellation.signal ? { signal: cancellation.signal } : {}) })
      }
      const locks = init.method?.toUpperCase() === 'POST' && sessionCookieRoutes.has(route) ? globalThis.navigator?.locks : undefined
      // The browser applies Set-Cookie before fetch resolves. Serialize just that exchange across tabs so a
      // delayed cookie removal from sign-out or a password change cannot overwrite a subsequent sign-in.
      const response = locks
        ? await locks.request('harness-session-cookie', cancellation.signal ? { signal: cancellation.signal } : {}, send)
        : await send()
      if (owner && this.binding !== owner) {
        void response.body?.cancel().catch(() => undefined)
        throw new SessionEndedError()
      }
      if (!response.ok) {
        const refusal = await this.report(response, owner, replayable(init.body) && this.reauthenticator !== null && !retried)
        if (refusal === 'fresh_authentication_required') {
          // The server refuses before the action runs, so the same request is sent again once the password is confirmed.
          // Typing the password is not part of either exchange's time.
          void response.body?.cancel().catch(() => undefined)
          if (this.binding !== owner) throw new SessionEndedError()
          clearTimeout(timer)
          if (!(await this.reauthenticator!(init.signal ?? null))) throw new ReauthenticationCancelledError()
          return await this.exchange(path, request, read, binding, true)
        }
      }
      const value = await read(response)
      if (owner && this.binding !== owner) throw new SessionEndedError()
      return value
    } catch (error) {
      if (deadline?.signal.aborted && !owner?.signal.aborted && !init.signal?.aborted) throw new RequestTimeoutError()
      throw error
    } finally {
      clearTimeout(timer)
      cancellation.release()
    }
  }

  /** Reports a session refusal to the owner, except a stale password that `confirmInPlace` will put to the person here. */
  private async report(response: Response, binding: SessionBinding | null, confirmInPlace: boolean): Promise<SessionRefusal | null> {
    const refusal = refusals.get(response.status)
    if (!refusal) return null
    let code: unknown = null
    try { code = ((await response.clone().json()) as { code?: unknown }).code } catch { return null }
    if (binding && this.binding !== binding) return null
    if (code !== refusal) return null
    if (refusal === 'fresh_authentication_required' && confirmInPlace && binding) return refusal
    this.listener?.(refusal, binding)
    return null
  }

  /** A URL for a browser-driven request (`<img>`, `<video>`, `<a download>`) that cannot send headers. */
  resourceUrl(path: string): string {
    if (!this.binding) return path
    const separator = path.includes('?') ? '&' : '?'
    return `${path}${separator}${SESSION_CONTEXT_QUERY}=${encodeURIComponent(this.binding.sessionContext)}`
  }
}

/** A body that can be sent a second time unchanged: none, text, or a value the platform copies. A stream cannot. */
function replayable(body: BodyInit | null | undefined): boolean {
  return body === undefined || body === null || typeof body === 'string' || body instanceof URLSearchParams
    || body instanceof FormData || body instanceof Blob || body instanceof ArrayBuffer || ArrayBuffer.isView(body)
}

/** The declared browser targets predate AbortSignal.any, and a long-lived signal must not retain a listener per request. */
function linkSignals(candidates: readonly (AbortSignal | null | undefined)[]): { signal: AbortSignal | null; release: () => void } {
  const signals = candidates.filter((signal): signal is AbortSignal => signal !== null && signal !== undefined)
  if (signals.length < 2) return { signal: signals[0] ?? null, release: () => undefined }
  const linked = new AbortController()
  const abort = () => linked.abort()
  if (signals.some((signal) => signal.aborted)) abort()
  for (const signal of signals) signal.addEventListener('abort', abort, { once: true })
  return {
    signal: linked.signal,
    release: () => { for (const signal of signals) signal.removeEventListener('abort', abort) },
  }
}

export const sessionTransport = new SessionTransport()

/** Adds the non-secret session context to a same-origin URL the browser itself will request. */
export const sessionResourceUrl = (path: string): string => sessionTransport.resourceUrl(path)
