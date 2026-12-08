// The name people see for a Cloak user (docs/channels.md#cloak-user-names): the server
// nickname, else the account display name, else the username. A DM has no nickname.
// Harness receives this name as `userDisplayName`; the stable user ID stays the identity.

// One cache per bridge process, which serves exactly one account.
export const NAME_CACHE_CAPACITY = 4_096
// A complete profile is trusted this long; afterwards the next message that needs it
// refreshes it, so a changed nickname shows up within ten minutes of the next message.
export const NAME_TTL_MS = 10 * 60_000
// Delivery waits at most this long for a missing or expired name, then sends what is known.
export const NAME_WAIT_MS = 1_500
// A lookup itself is abandoned after this long; a late answer is not awaited.
export const NAME_LOOKUP_TIMEOUT_MS = 5_000
export const NAME_LOOKUPS_IN_FLIGHT = 4
// Token bucket: at most 10 lookups at once, refilled at one per 3 s (20 a minute).
export const NAME_LOOKUP_BURST = 10
export const NAME_LOOKUP_REFILL_MS = 3_000
// A user whose lookup failed or found nothing is not looked up again for a minute.
export const NAME_FAILURE_BACKOFF_MS = 60_000
// A bare user ID (a voice participant who has not written) is found by a member sweep at
// most this often per server: the SDK has no profile-by-ID lookup, and its member list
// (fetchMembers) is unanswered by current backends.
export const MEMBER_ENUMERATION_INTERVAL_MS = 15 * 60_000
// The sweep searches these one-character prefixes in order (member search matches a prefix
// of the username, display name or nickname, case-insensitively), then the two-character
// prefixes of any that filled their 25 hits, at most MAX_SWEEP_SEARCHES searches in all.
export const SWEEP_PREFIXES = Object.freeze([...'abcdefghijklmnopqrstuvwxyz0123456789'])
export const MAX_SWEEP_SEARCHES = 64
export const MAX_ENUMERATED_SCOPES = 256
// The named lane stops starting lookups for new events while this many wait.
export const MAX_NAME_LANE_PENDING = 1_000
// A failed lookup is reported once per distinct error message per failure backoff; this many
// recent messages are remembered (oldest forgotten first), each cut to MAX_FAILURE_KEY_CHARS.
export const MAX_REPORTED_NAME_FAILURES = 32
const MAX_FAILURE_KEY_CHARS = 1_000
const MAX_NAME_CHARS = 500
const MEMBER_SEARCH_LIMIT = 25

const sameId = value => String(value).replaceAll('-', '').toLowerCase()
const isPromise = value => typeof value?.then === 'function'
// Durations (TTL, backoff, refill, enumeration interval) are measured on the monotonic
// clock: the cache lives only as long as this process, and a wall-clock step must not
// stall lookups or keep a stale name fresh.
const monotonicNow = () => performance.now()
// Harness reads a name as blank when .NET's char.IsWhiteSpace holds for all of it, which
// adds U+0085 (next line) to JavaScript's \s; trim both, so no name sent here is rejected
// there as blank (which would fail the whole inbound event).
const EDGE_SPACE = /^[\s\u0085]+|[\s\u0085]+$/g

export function cleanName(value) {
  if (typeof value !== 'string' || !value.isWellFormed() || value.includes('\0')) return null
  const name = value.replace(EDGE_SPACE, '')
  return name.length > 0 && name.length <= MAX_NAME_CHARS ? name : null
}

export function visibleName(profile, direct = false) {
  return (direct ? null : cleanName(profile?.nickname)) ?? cleanName(profile?.displayName)
    ?? cleanName(profile?.username)
}

// LRU map of (server or DM scope, user) -> what is known of that user's names. A
// complete entry came from a source carrying all three names (member search, an
// interaction); a partial one knows only a username or one observed name.
export class VisibleNameCache {
  #entries = new Map()
  #capacity
  #ttlMs
  #now

  constructor({ capacity = NAME_CACHE_CAPACITY, ttlMs = NAME_TTL_MS, now = monotonicNow } = {}) {
    if (!Number.isSafeInteger(capacity) || capacity < 1 || !Number.isSafeInteger(ttlMs) || ttlMs < 1)
      throw new Error('Invalid Cloak name cache bounds.')
    this.#capacity = capacity
    this.#ttlMs = ttlMs
    this.#now = now
  }

  static key(scopeId, userId) { return `${scopeId == null ? '' : sameId(scopeId)}/${sameId(userId)}` }

  get size() { return this.#entries.size }

  has(scopeId, userId) { return this.#entries.has(VisibleNameCache.key(scopeId, userId)) }

  entry(scopeId, userId) {
    const key = VisibleNameCache.key(scopeId, userId)
    const entry = this.#entries.get(key)
    if (!entry) return null
    this.#entries.delete(key)
    this.#entries.set(key, entry)
    return { ...entry, fresh: entry.complete && this.#now() - entry.fetchedAt < this.#ttlMs }
  }

  // All of a user's names as one source reported them. `complete` is false for a
  // source that may omit unset names (an interaction from an older backend).
  profile(scopeId, userId, profile, complete = true) {
    const direct = scopeId == null
    const name = visibleName(profile, direct)
    if (!name) return
    const username = cleanName(profile?.username)
    if (!complete) {
      const current = this.#peek(scopeId, userId)
      if (current?.complete) return
      this.#write(scopeId, userId, { visibleName: name, username: username ?? current?.username ?? null,
        complete: false, fetchedAt: 0, failedAt: current?.failedAt ?? null })
      return
    }
    this.#write(scopeId, userId, { visibleName: name, username, complete: true, fetchedAt: this.#now(), failedAt: null })
    // Display name and username are account-wide: refresh a DM entry already held.
    if (!direct && this.#peek(null, userId))
      this.#write(null, userId, { visibleName: visibleName(profile, true), username, complete: true,
        fetchedAt: this.#now(), failedAt: null })
  }

  // A source that carries only the username (server messages).
  username(scopeId, userId, username) {
    const name = cleanName(username)
    if (!name) return
    const current = this.#peek(scopeId, userId)
    if (current?.complete && current.username === name) return
    this.#write(scopeId, userId, {
      visibleName: current && !current.complete && current.visibleName ? current.visibleName : name,
      username: name, complete: false, fetchedAt: 0, failedAt: current?.failedAt ?? null,
    })
  }

  // A source whose one name may be either the display name or the username
  // (forum starters, DM messages). It never replaces a complete profile.
  observedName(scopeId, userId, observed) {
    const name = cleanName(observed)
    const current = this.#peek(scopeId, userId)
    if (!name || current?.complete) return
    this.#write(scopeId, userId, { visibleName: name, username: current?.username ?? null,
      complete: false, fetchedAt: 0, failedAt: current?.failedAt ?? null })
  }

  failed(scopeId, userId) {
    const current = this.#peek(scopeId, userId)
    this.#write(scopeId, userId, { visibleName: current?.visibleName ?? null, username: current?.username ?? null,
      complete: current?.complete ?? false, fetchedAt: current?.fetchedAt ?? 0, failedAt: this.#now() })
  }

  #peek(scopeId, userId) { return this.#entries.get(VisibleNameCache.key(scopeId, userId)) ?? null }

  #write(scopeId, userId, entry) {
    const key = VisibleNameCache.key(scopeId, userId)
    this.#entries.delete(key)
    this.#entries.set(key, entry)
    while (this.#entries.size > this.#capacity) this.#entries.delete(this.#entries.keys().next().value)
  }
}

// The lookup settles at its timeout or when it is aborted (close()), whichever comes first,
// even if the SDK call ignores the signal.
function bounded(work, timeoutMs, timers) {
  const controller = new AbortController()
  let timer
  const stopped = new Promise((_, reject) => {
    controller.signal.addEventListener('abort', () => reject(controller.signal.reason), { once: true })
    timer = timers.setTimeout(() => controller.abort(new Error('Cloak name lookup timed out.')), timeoutMs)
    timer?.unref?.()
  })
  return { controller, task: Promise.race([Promise.resolve().then(() => work(controller.signal)), stopped])
    .finally(() => timers.clearTimeout(timer)) }
}

// Resolves visible names for delivery. Answers from the cache when it holds a fresh
// profile (and always in a DM, where no lookup exists); otherwise starts one bounded,
// deduplicated, rate-limited lookup and waits at most `waitMs` for it. Never rejects: a
// failed lookup sends the fallback name, backs off, and is passed to `onFailure` (the
// bridge's diagnostic), at most once per distinct error message per failure backoff.
export function createVisibleNameResolver({
  client, cache, onFailure, now = monotonicNow, timers = globalThis,
  waitMs = NAME_WAIT_MS, lookupTimeoutMs = NAME_LOOKUP_TIMEOUT_MS,
  maxInFlight = NAME_LOOKUPS_IN_FLIGHT, burst = NAME_LOOKUP_BURST, refillMs = NAME_LOOKUP_REFILL_MS,
  failureBackoffMs = NAME_FAILURE_BACKOFF_MS, enumerationIntervalMs = MEMBER_ENUMERATION_INTERVAL_MS,
}) {
  if (typeof onFailure !== 'function') throw new Error('Cloak name resolver needs a failure reporter.')
  const lookups = new Map()
  const searches = new Map()
  const failureReportedAt = new Map()
  const enumerations = new Map()
  const enumeratedAt = new Map()
  const controllers = new Set()
  let tokens = burst
  let refilledAt = now()
  let closed = false

  const takeToken = () => {
    const elapsed = now() - refilledAt
    if (elapsed >= refillMs) {
      const earned = Math.floor(elapsed / refillMs)
      tokens = Math.min(burst, tokens + earned)
      refilledAt += earned * refillMs
    }
    if (tokens < 1) return false
    tokens--
    return true
  }

  const run = (work) => {
    // A lookup in flight at close() never starts its next SDK call.
    if (closed) return Promise.reject(new Error('Cloak name lookup was stopped.'))
    const { controller, task } = bounded(work, lookupTimeoutMs, timers)
    controllers.add(controller)
    return task.finally(() => controllers.delete(controller))
  }

  const search = (scopeId, query) => {
    const key = `${sameId(scopeId)}/${query}`
    let task = searches.get(key)
    if (!task) {
      task = run(signal => client().searchMembers(scopeId, query, { limit: MEMBER_SEARCH_LIMIT, signal }))
        .then((found) => {
          if (!Array.isArray(found) || found.length > MEMBER_SEARCH_LIMIT)
            throw new Error('Cloak member search returned an invalid result.')
          for (const hit of found)
            if (typeof hit?.userId === 'string' && hit.userId) cache.profile(scopeId, hit.userId, hit)
        })
        .finally(() => searches.delete(key))
      searches.set(key, task)
    }
    return task
  }

  // close() aborts lookups in flight; that stop is not a failure.
  const reportFailure = (reason) => {
    if (closed) return
    const key = String(reason instanceof Error ? reason.message : reason).slice(0, MAX_FAILURE_KEY_CHARS)
    const reportedAt = failureReportedAt.get(key)
    if (reportedAt !== undefined && now() - reportedAt < failureBackoffMs) return
    failureReportedAt.delete(key)
    failureReportedAt.set(key, now())
    while (failureReportedAt.size > MAX_REPORTED_NAME_FAILURES)
      failureReportedAt.delete(failureReportedAt.keys().next().value)
    onFailure(reason)
  }

  // A bare ID may start a sweep once per interval, or join the one running in its server.
  const mayEnumerate = scopeId => enumerations.has(sameId(scopeId))
    || !(now() - (enumeratedAt.get(sameId(scopeId)) ?? -Infinity) < enumerationIntervalMs)

  // Sweeps member search until every wanted user turns up (see SWEEP_PREFIXES); each search is
  // bounded on its own. Resolves to every hit, by user.
  const sweep = async (scopeId, wanted) => {
    const hits = new Map(), queue = [...SWEEP_PREFIXES]
    for (let searches = 0; queue.length > 0 && searches < MAX_SWEEP_SEARCHES; searches++) {
      const prefix = queue.shift()
      const found = await run(signal => client().searchMembers(scopeId, prefix, { limit: MEMBER_SEARCH_LIMIT, signal }))
      if (!Array.isArray(found) || found.length > MEMBER_SEARCH_LIMIT)
        throw new Error('Cloak member search returned an invalid result.')
      for (const hit of found) if (typeof hit?.userId === 'string' && hit.userId) hits.set(sameId(hit.userId), hit)
      if ([...wanted].every(id => hits.has(id))) break
      if (found.length === MEMBER_SEARCH_LIMIT) queue.push(...SWEEP_PREFIXES.map(next => prefix + next))
    }
    return hits
  }

  // Records profiles only for the wanted user and users already held, so one large server
  // cannot evict the useful entries. Lookups of other bare IDs while it runs join it.
  const enumerate = (scopeId, userId) => {
    const scope = sameId(scopeId)
    let sweeping = enumerations.get(scope)
    if (!sweeping) {
      enumeratedAt.delete(scope)
      enumeratedAt.set(scope, now())
      while (enumeratedAt.size > MAX_ENUMERATED_SCOPES) enumeratedAt.delete(enumeratedAt.keys().next().value)
      sweeping = { wanted: new Set([sameId(userId)]) }
      sweeping.task = sweep(scopeId, sweeping.wanted).finally(() => enumerations.delete(scope))
      enumerations.set(scope, sweeping)
    }
    else sweeping.wanted.add(sameId(userId))
    return sweeping.task.then((hits) => {
      for (const [id, hit] of hits)
        if (id === sameId(userId) || cache.has(scopeId, hit.userId)) cache.profile(scopeId, hit.userId, hit)
    })
  }

  const lookup = (scopeId, userId, hint) => {
    if (closed || scopeId == null || typeof userId !== 'string' || !userId) return null
    const key = VisibleNameCache.key(scopeId, userId)
    const pending = lookups.get(key)
    if (pending) return pending
    const entry = cache.entry(scopeId, userId)
    if (entry?.fresh || entry?.failedAt != null && now() - entry.failedAt < failureBackoffMs) return null
    // Member search is a prefix match over username, display name and nickname, so
    // any known name finds the user; only a bare ID needs the sweep first.
    const query = entry?.username ?? cleanName(hint) ?? entry?.visibleName ?? null
    if (query === null && !mayEnumerate(scopeId)) return null
    if (lookups.size >= maxInFlight || !takeToken()) return null
    const task = (async () => {
      let name = query
      if (name === null) {
        await enumerate(scopeId, userId)
        name = cache.entry(scopeId, userId)?.username ?? null
      }
      if (name !== null && !cache.entry(scopeId, userId)?.fresh) await search(scopeId, name)
      if (!cache.entry(scopeId, userId)?.fresh) cache.failed(scopeId, userId)
    })().catch((reason) => {
      cache.failed(scopeId, userId)
      reportFailure(reason)
    }).finally(() => lookups.delete(key))
    lookups.set(key, task)
    return task
  }

  const known = (scopeId, userId) =>
    typeof userId === 'string' && userId ? cache.entry(scopeId, userId)?.visibleName ?? null : null
  // The user's immutable handle, when a source has reported it: Harness shows it beside a
  // visible name that differs, so a chosen name cannot pass for someone else.
  const knownUsername = (scopeId, userId) =>
    typeof userId === 'string' && userId ? cache.entry(scopeId, userId)?.username ?? null : null

  return {
    known,
    knownUsername,
    prefetch(scopeId, userId, hint = null) { void lookup(scopeId, userId, hint) },
    // The visible name now (a value) or after at most `waitMs` (a promise). `allowLookup`
    // false answers from the cache only.
    resolve(scopeId, userId, hint = null, allowLookup = true) {
      const task = allowLookup ? lookup(scopeId, userId, hint) : null
      if (!task) return known(scopeId, userId)
      return new Promise((resolve) => {
        const timer = timers.setTimeout(resolve, waitMs)
        timer?.unref?.()
        task.finally(() => { timers.clearTimeout(timer); resolve() })
      }).then(() => known(scopeId, userId))
    },
    close() {
      closed = true
      for (const controller of controllers) controller.abort(new Error('Cloak name lookup was stopped.'))
    },
    get pending() { return lookups.size },
  }
}

// A name the cache does not know falls back to the one the envelope carried, cleaned like
// every cached name. The author's username comes from the cache only.
export function withVisibleNames(envelope, author, repliedTo, authorUsername = null, repliedUsername = null) {
  return {
    ...envelope,
    userDisplayName: author ?? cleanName(envelope.userDisplayName),
    userName: authorUsername ?? cleanName(envelope.userName),
    repliedTo: envelope.repliedTo == null ? null
      : { ...envelope.repliedTo, userDisplayName: repliedTo ?? cleanName(envelope.repliedTo.userDisplayName),
          userName: repliedUsername ?? cleanName(envelope.repliedTo.userName) },
  }
}

// The envelope with its author's and replied-to author's visible names: a value when
// the cache answers, otherwise a promise that settles within the resolver's wait bound.
export function envelopeWithVisibleNames(resolver, envelope, { authorHint = null, self = null, allowLookup = true } = {}) {
  const scopeId = envelope.conversationKind === 'direct' ? null : envelope.scopeId
  const author = resolver.resolve(scopeId, envelope.userId, authorHint, allowLookup)
  const repliedUser = envelope.repliedTo?.userId
  const repliedSelf = repliedUser != null && self && sameId(self.id) === sameId(repliedUser)
  const replied = repliedUser == null ? null : resolver.resolve(scopeId, repliedUser,
    repliedSelf ? self.username : null, allowLookup)
  const username = () => resolver.knownUsername?.(scopeId, envelope.userId) ?? null
  // The replied-to author's username, so the reply header disambiguates like a sender label.
  const repliedUsername = () => repliedUser == null ? null
    : resolver.knownUsername?.(scopeId, repliedUser) ?? (repliedSelf ? cleanName(self.username) : null)
  if (!isPromise(author) && !isPromise(replied))
    return withVisibleNames(envelope, author, replied, username(), repliedUsername())
  return Promise.all([author, replied]).then(([name, repliedName]) =>
    withVisibleNames(envelope, name, repliedName, username(), repliedUsername()))
}

// Emits values in push order. A pushed promise (an envelope waiting for names) holds
// back everything pushed after it until it settles; the resolver bounds that wait.
export function createOrderedEmitter(emit, onError = () => {}) {
  let tail = null
  let pending = 0
  return {
    push(value) {
      if (pending === 0 && !isPromise(value)) {
        emit(value)
        return
      }
      pending++
      tail = (tail ?? Promise.resolve()).then(() => value).then(emit, onError)
        .finally(() => { if (--pending === 0) tail = null })
    },
    get pending() { return pending },
    settled() { return tail ?? Promise.resolve() },
  }
}

// The bridge's lane for message-ordered events. `pushNamed` adds the author's and the
// replied-to author's visible names first; while `maxPending` events wait, new envelopes
// take their names from the cache only, so a backlog adds no lookups.
export function createNamedLane({ emit, onError, resolver, self = () => null, maxPending = MAX_NAME_LANE_PENDING }) {
  const lane = createOrderedEmitter(emit, onError)
  return {
    push: value => lane.push(value),
    pushNamed: (envelope, authorHint = null) => lane.push(envelopeWithVisibleNames(resolver, envelope,
      { authorHint, self: self(), allowLookup: lane.pending < maxPending })),
    settled: () => lane.settled(),
  }
}
