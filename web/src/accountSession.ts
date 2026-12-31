import { ApiError } from './appApi.ts'
import { isRecord } from './jsonValues.ts'
import { removeOtherAccountsSessionState, removeSessionPrivateState, type StorageScope } from './accountStorage.ts'
import type { CapabilityLink } from './capabilityFragment.ts'
import { decodeClientBootstrap, type ClientBootstrap } from './clientBootstrap.ts'
import type { SessionBinding, SessionRefusal, SessionTransport } from './sessionTransport.ts'

// One owner of "who is this page for" (spec 17.2). A React boundary renders its snapshot and keys the whole
// private application by the session's identity, so any change of user or context unmounts everything
// rather than clearing state piecemeal.

export type AccountRole = 'User' | 'Administrator'

export type AccountUser = Readonly<{ id: string; username: string; displayName: string; role: AccountRole }>

export type AccountSession = Readonly<{
  user: AccountUser
  sessionContext: string
  bootstrap: ClientBootstrap
  emailRecovery: boolean
  scope: StorageScope
}>

export type SessionView =
  | { phase: 'loading' }
  | { phase: 'failed'; message: string }
  | { phase: 'signed-out'; emailRecovery: boolean; notice: string | null; setupRequired?: boolean }
  | { phase: 'signed-in'; session: AccountSession; suspended: boolean }

export type SessionSnapshot = Readonly<{
  view: SessionView
  /** A redeemable link opened in this page, which replaces the application until dismissed. */
  capability: CapabilityLink | null
  /** Each link owns a fresh redemption form. The link itself must never be a React key. */
  capabilityRevision: number
  /** A sensitive route refused for lack of a recent password check. */
  reauthentication: boolean
  /** The username a redeemed activation link named, for the sign-in form that follows it. */
  suggestedUsername: string | null
}>

type AuthState = {
  user: AccountUser | null
  sessionContext: string | null
  antiforgeryToken: string
  emailRecovery: boolean
  setupRequired?: boolean
}

const invalidState = 'Harness returned an invalid session response.'

export function decodeAuthState(value: unknown): AuthState {
  if (!isRecord(value) || typeof value.authenticated !== 'boolean' || typeof value.antiforgeryToken !== 'string'
      || typeof value.emailRecovery !== 'boolean')
    throw new Error(invalidState)
  if (!value.authenticated) {
    // `setupRequired`: no account exists yet, so nobody can sign in until the operator creates the first Administrator.
    return { user: null, sessionContext: null, antiforgeryToken: value.antiforgeryToken, emailRecovery: value.emailRecovery, setupRequired: value.setupRequired === true }
  }
  const user = value.user
  if (!isRecord(user) || typeof user.id !== 'string' || typeof user.username !== 'string' || typeof user.displayName !== 'string'
      || (user.role !== 'User' && user.role !== 'Administrator') || typeof value.sessionContext !== 'string')
    throw new Error(invalidState)
  return {
    user: { id: user.id, username: user.username, displayName: user.displayName, role: user.role },
    sessionContext: value.sessionContext,
    antiforgeryToken: value.antiforgeryToken,
    emailRecovery: value.emailRecovery,
  }
}

/** What the boundary keys the application by: a change of any part is a different application. */
export const sessionKey = (session: AccountSession): string =>
  `${session.scope.instanceId}:${session.user.id}:${session.sessionContext}:${session.user.role}`

/** Crosses tabs on the same origin. It never carries anything private; a receiver asks the server what changed. */
export type SessionChange = { type: 'harness-session-change'; event: 'started' | 'ended'; sessionContext: string | null }

export const isSessionChange = (value: unknown): value is SessionChange =>
  isRecord(value) && value.type === 'harness-session-change' && (value.event === 'started' || value.event === 'ended')
  && (value.sessionContext === null || typeof value.sessionContext === 'string')

type SessionChannel = {
  post(change: SessionChange): void
  subscribe(listener: (change: SessionChange) => void): void
}

type EnumerableStorage = Parameters<typeof removeSessionPrivateState>[0]

export type SessionControllerEnvironment = {
  transport: SessionTransport
  readState(): Promise<unknown>
  readBootstrap(): Promise<unknown>
  /** Requests may now be sent for this account, whose application mounts once its bootstrap has been read. */
  sessionBound(userId: string): void
  /** POST /api/auth/logout for the session that started sign-out. */
  postLogout(binding: SessionBinding): Promise<void>
  channel: SessionChannel
  /** Session storage, whose drafts and queues end with the session. */
  privateStorage(): EnumerableStorage
  /** Removes the view and conversation an ended session's address named, so the next sign-in starts fresh. */
  clearApplicationRoute(): void
  /** Commits a state change's unmount before returning, so nothing of an ended session can still write. */
  commitNow(update: () => void): void
  /** Retires this browser's push delivery while the session can still reach the server. Must not reject. */
  retirePushDelivery(scope: StorageScope): Promise<void>
  /** Closes this application's outstanding OS notifications. Must not reject. */
  closeNotifications(): Promise<void>
}

const failedMessage = 'Harness could not confirm your session. Check the connection and try again.'

export class AccountSessionController {
  private readonly environment: SessionControllerEnvironment
  private snapshot: SessionSnapshot
  private readonly listeners = new Set<() => void>()
  private session: AccountSession | null = null
  private generation = 0
  private refusedContext: string | null = null
  private readonly reauthenticationWaiters: ((confirmed: boolean) => void)[] = []
  /** The account last shown here, until the next state says whether its notifications should go too. */
  private endedAccount: string | null = null
  private tokenRefresh: Promise<void> | null = null

  constructor(environment: SessionControllerEnvironment, capability: CapabilityLink | null) {
    this.environment = environment
    this.snapshot = { view: { phase: 'loading' }, capability, capabilityRevision: 0, reauthentication: false, suggestedUsername: null }
  }

  readonly subscribe = (listener: () => void): (() => void) => {
    this.listeners.add(listener)
    return () => { this.listeners.delete(listener) }
  }

  readonly getSnapshot = (): SessionSnapshot => this.snapshot

  private publish(change: Partial<SessionSnapshot>): void {
    this.snapshot = { ...this.snapshot, ...change }
    for (const listener of [...this.listeners]) listener()
  }

  /** Authenticate first: nothing private exists until this settles on a session. */
  start(): Promise<void> {
    this.environment.transport.setRefusalListener((refusal, binding) => this.onRefusal(refusal, binding))
    this.environment.transport.setReauthenticator((signal) => this.requestReauthentication(signal))
    this.environment.channel.subscribe((change) => this.onOtherTab(change))
    return this.revalidate()
  }

  /** A link opened in a tab that is already running. */
  openCapability(capability: CapabilityLink): void {
    this.publish({ capability, capabilityRevision: this.snapshot.capabilityRevision + 1 })
  }

  /** `username` is the account a redeemed link named, which the sign-in form that follows starts with. */
  dismissCapability(username: string | null = null): void {
    this.publish({ capability: null, suggestedUsername: username })
  }

  dismissReauthentication(): void {
    this.settleReauthentication(false)
  }

  /** The person confirmed their password in the dialog: every action waiting on it is sent again. */
  completeReauthentication(): void {
    this.settleReauthentication(true)
  }

  /**
   * One dialog for every action waiting on a password confirmation at the same time. An action whose own signal aborts
   * stops waiting; the dialog closes once nothing waits on it.
   */
  private requestReauthentication(signal: AbortSignal | null): Promise<boolean> {
    return new Promise((resolve, reject) => {
      if (signal?.aborted) {
        reject(signal.reason)
        return
      }
      const abandon = () => {
        const index = this.reauthenticationWaiters.indexOf(waiter)
        if (index < 0) return
        this.reauthenticationWaiters.splice(index, 1)
        if (this.reauthenticationWaiters.length === 0) this.publish({ reauthentication: false })
        reject(signal!.reason)
      }
      const waiter = (confirmed: boolean) => {
        signal?.removeEventListener('abort', abandon)
        resolve(confirmed)
      }
      signal?.addEventListener('abort', abandon, { once: true })
      this.reauthenticationWaiters.push(waiter)
      if (this.reauthenticationWaiters.length === 1) this.publish({ reauthentication: true })
    })
  }

  private settleReauthentication(confirmed: boolean): void {
    const waiters = this.reauthenticationWaiters.splice(0)
    this.publish({ reauthentication: false })
    for (const resolve of waiters) resolve(confirmed)
  }

  /**
   * Reads who the server says this page is for and makes the page match. The same session stays mounted;
   * anything else ends it. An older read that lost to a newer one changes nothing.
   */
  async revalidate(notice: string | null = null): Promise<void> {
    const generation = ++this.generation
    let state: AuthState
    try {
      state = decodeAuthState(await this.environment.readState())
    } catch {
      if (generation !== this.generation) return
      // A session in plain view keeps going through a failed token refresh. Otherwise who this page is for cannot
      // be established, so nothing private is shown; a retry that finds the same session restores its drafts.
      const view = this.snapshot.view
      if (view.phase === 'signed-in' && !view.suspended) return
      this.environment.commitNow(() => this.publish({ view: { phase: 'failed', message: failedMessage }, reauthentication: false }))
      return
    }
    if (generation !== this.generation) return
    const { transport } = this.environment
    transport.setAntiforgeryToken(state.antiforgeryToken)
    this.settleEndedAccount(state.user?.id ?? null)
    if (!state.user) {
      this.endSession()
      this.settleEndedAccount(null)
      this.publish({ view: { phase: 'signed-out', emailRecovery: state.emailRecovery, notice, ...(state.setupRequired ? { setupRequired: true } : {}) } })
      return
    }
    const current = this.session
    if (current && current.user.id === state.user.id && current.sessionContext === state.sessionContext
        && current.user.role === state.user.role) {
      this.session = { ...current, user: state.user, emailRecovery: state.emailRecovery }
      transport.resume()
      this.publish({ view: { phase: 'signed-in', session: this.session, suspended: false } })
      return
    }
    if (state.sessionContext === this.refusedContext) {
      // The server refused this context and also reports it as current: remounting would only repeat that.
      this.endSession()
      this.publish({ view: { phase: 'failed', message: failedMessage } })
      return
    }
    if (current) {
      this.endSession()
      this.settleEndedAccount(state.user.id)
    } else if (this.snapshot.view.phase !== 'loading') {
      this.publish({ view: { phase: 'loading' } })
    }
    transport.bind({ sessionContext: state.sessionContext!, userId: state.user.id })
    // A link being redeemed shows its own page first.
    if (!this.snapshot.capability) this.environment.sessionBound(state.user.id)
    let bootstrap: ClientBootstrap
    try {
      bootstrap = decodeClientBootstrap(await this.environment.readBootstrap())
    } catch {
      if (generation !== this.generation) return
      transport.unbind()
      this.publish({ view: { phase: 'failed', message: 'Harness could not load your workspace. Try again.' } })
      return
    }
    if (generation !== this.generation) return
    const scope = { instanceId: bootstrap.instanceId, userId: state.user.id }
    try { removeOtherAccountsSessionState(this.environment.privateStorage(), scope) } catch { /* Blocked storage holds nothing to remove. */ }
    this.session = { user: state.user, sessionContext: state.sessionContext!, bootstrap, emailRecovery: state.emailRecovery, scope }
    // A new session: the name a redeemed link suggested has served, and the next sign-in form starts empty.
    this.publish({ view: { phase: 'signed-in', session: this.session, suspended: false }, suggestedUsername: null })
  }

  /** Everything of the bound session ends here: requests, streams, rendered state, then its persisted drafts. */
  private endSession(): void {
    const ended = this.session
    this.session = null
    this.environment.transport.unbind()
    if (!ended) return
    this.endedAccount = ended.user.id
    this.environment.commitNow(() => this.publish({ view: { phase: 'loading' }, reauthentication: false }))
    for (const resolve of this.reauthenticationWaiters.splice(0)) resolve(false)
    try { removeSessionPrivateState(this.environment.privateStorage(), ended.scope) } catch { /* Blocked storage holds nothing to remove. */ }
    this.environment.clearApplicationRoute()
  }

  /** Notifications outlive a page, so they end when this browser moves off that account, not with each session. */
  private settleEndedAccount(currentAccount: string | null): void {
    if (this.endedAccount !== null && this.endedAccount !== currentAccount) void this.environment.closeNotifications()
    this.endedAccount = null
  }

  /** After a successful login response: another tab may mount the same account too. */
  async completeLogin(): Promise<void> {
    await this.revalidate()
    this.notifyOtherTabs('started', this.session?.sessionContext ?? null)
  }

  /** The server already ended this session, as a password change does. */
  async sessionEndedByServer(binding: SessionBinding, notice: string): Promise<void> {
    if (this.environment.transport.current() !== binding) return
    this.endSession()
    this.notifyOtherTabs('ended', binding.sessionContext)
    await this.revalidate(notice)
  }

  /** Throws when the server could not be reached: the session is still alive, so the page must not claim otherwise. */
  async signOut(): Promise<void> {
    const session = this.session
    const { transport } = this.environment
    const binding = transport.current()
    if (!session || !binding) return
    const ownsSession = () => transport.current() === binding
    await this.environment.retirePushDelivery(session.scope)
    if (!ownsSession()) return
    await this.environment.closeNotifications()
    if (!ownsSession()) return
    try {
      await this.environment.postLogout(binding)
    } catch (failure) {
      if (!ownsSession()) return
      // A server that already ended this session (expiry, revocation elsewhere) refuses the POST: 401, or 400 because the
      // token now belongs to no session. Neither says the session is alive, so ask who this page is for.
      if (!(failure instanceof ApiError)) throw failure
      await this.revalidate()
      if (ownsSession()) throw failure
      if (this.snapshot.view.phase === 'signed-out') this.notifyOtherTabs('ended', binding.sessionContext)
      return
    }
    if (!ownsSession()) return
    this.endSession()
    this.notifyOtherTabs('ended', binding.sessionContext)
    await this.revalidate()
  }

  private notifyOtherTabs(event: SessionChange['event'], sessionContext: string | null): void {
    this.environment.channel.post({ type: 'harness-session-change', event, sessionContext })
  }

  private onOtherTab(change: SessionChange): void {
    // Tabs of one browser share a cookie, so a login that kept this context changed nothing here.
    if (change.event === 'started' && this.session && change.sessionContext === this.session.sessionContext) return
    const binding = this.environment.transport.current()
    if (change.event === 'ended' && change.sessionContext && binding && change.sessionContext !== binding.sessionContext) return
    this.endSession()
    void this.revalidate()
  }

  private onRefusal(refusal: SessionRefusal, binding: SessionBinding | null): void {
    if (refusal === 'fresh_authentication_required') {
      this.publish({ reauthentication: true })
      return
    }
    if (refusal === 'antiforgery_failed') {
      this.refreshAntiforgeryToken()
      return
    }
    // Only a refusal of the mounted session ends it. A read made before mounting reports through its own failure.
    if (!binding || !this.session || binding.sessionContext !== this.session.sessionContext) return
    if (refusal === 'session_context_mismatch') {
      this.refusedContext = binding.sessionContext
      this.endSession()
      void this.revalidate()
      return
    }
    this.endSession()
    this.notifyOtherTabs('ended', binding.sessionContext)
    void this.revalidate('Your session has ended. Sign in to continue.')
  }

  /**
   * A new token for the same session. The refused mutation is not retried: if the server now says this page is
   * for someone else, the session ends here instead and that input is gone with it.
   */
  private refreshAntiforgeryToken(): void {
    this.tokenRefresh ??= this.revalidate().finally(() => { this.tokenRefresh = null })
  }

  /** On pagehide or freeze, before the page can be stored or stop running. */
  suspend(): void {
    const view = this.snapshot.view
    if (view.phase !== 'signed-in' || view.suspended) return
    this.environment.transport.suspend()
    this.environment.commitNow(() => this.publish({ view: { ...view, suspended: true } }))
  }

  /** On restoration or resume: content and streams return only after the server confirms this page's session. */
  resume(): void {
    void this.revalidate()
  }
}

/** Reports real input as interactive activity, at most once per interval: never from polling or hidden tabs. */
export function createActivityReporter({ send, now, visible, intervalMilliseconds = 5 * 60_000 }: {
  send: () => void
  now: () => number
  visible: () => boolean
  intervalMilliseconds?: number
}): (event: Pick<Event, 'isTrusted'>) => void {
  let lastSent = now()
  return (event) => {
    if (!event.isTrusted || !visible() || now() - lastSent < intervalMilliseconds) return
    lastSent = now()
    send()
  }
}
