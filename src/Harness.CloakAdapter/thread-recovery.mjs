const MAXIMUM_AGE_MS = 60_000
const CLOCK_SKEW_MS = 2_000
const identifier = value => typeof value === 'string' && value.length > 0 && value.length <= 500
  && value.isWellFormed() && !value.includes('\0')
const normalized = value => value.replaceAll('-', '').toLowerCase()

// Metadata is an independent activity signal when messageCreate is missing or
// reordered. Retain its original timestamp; a newer event must not replace a
// different timestamp whose message still needs recovery.
export function selectThreadRecoveryMessages(messages, thread, now = Date.now()) {
  if (!Array.isArray(messages) || !(thread?.lastActiveAt instanceof Date)) return []
  const activeAt = thread.lastActiveAt.getTime()
  if (!Number.isFinite(activeAt) || !Number.isFinite(now)
      || Math.abs(now - activeAt) > MAXIMUM_AGE_MS) return []
  return messages.filter(message => {
    const createdAt = message?.createdAt instanceof Date ? message.createdAt.getTime() : NaN
    return Number.isFinite(createdAt) && Math.abs(createdAt - activeAt) <= CLOCK_SKEW_MS
  })
}

// One account owns one active SDK history read and at most maximumPending
// distinct (route, activity timestamp) owners, including that active read. The
// bridge uses its existing100-target envelope for this total capacity, not100
// timestamps per target. Exact duplicates coalesce; duplicates arriving during
// an active read retain one retry at the FIFO tail for a later committed row.
// Overflow/expiry are explicit incomplete-recovery outcomes, not silent success.
export function createThreadRecoveryRuntime({ fetchMessages, ingest, allowed, emitError,
  maximumPending = 100, now = () => Date.now(),
  setTimer = (operation, delay) => globalThis.setTimeout(operation, delay),
  clearTimer = timer => globalThis.clearTimeout(timer) }) {
  if ([fetchMessages, ingest, allowed, emitError, now, setTimer, clearTimer].some(value => typeof value !== 'function')
      || !Number.isSafeInteger(maximumPending) || maximumPending < 1 || maximumPending > 100)
    throw new Error('Invalid Cloak thread recovery runtime.')
  const pending = new Map()
  let active = null, task = null, timer = null, generation = 0, stopped = false, connected = false
  let drained = Promise.resolve(), resolveDrain = null
  let overflowReported = false, expiryReported = false
  const clearWake = () => { if (timer !== null) clearTimer(timer); timer = null }
  const markWork = () => { if (resolveDrain === null) drained = new Promise(resolve => { resolveDrain = resolve }) }
  const completeDrain = () => {
    if (active || pending.size) return
    resolveDrain?.()
    resolveDrain = null
  }
  const fresh = thread => Math.abs(now() - thread.lastActiveAt.getTime()) <= MAXIMUM_AGE_MS
  const current = entry => !stopped && connected && generation === entry.generation && allowed(entry.thread)
  const warnExpiry = () => {
    if (expiryReported) return
    expiryReported = true
    emitError('Cloak thread activity recovery expired before completion; messages may have been missed.')
  }
  const run = entry => {
    active = entry
    entry.controller = new AbortController()
    task = (async () => {
      if (!current(entry)) return
      if (!fresh(entry.thread)) { warnExpiry(); return }
      const messages = await fetchMessages(entry.thread.serverId, entry.thread.parentChannelId,
        { around: entry.thread.lastActiveAt, limit: 10, threadId: entry.thread.threadId, signal: entry.controller.signal })
      if (!current(entry) || entry.controller.signal.aborted) return
      if (!Array.isArray(messages) || messages.length > 10)
        throw new Error('Cloak returned invalid thread recovery history.')
      if (!fresh(entry.thread)) { warnExpiry(); return }
      for (const message of selectThreadRecoveryMessages(messages, entry.thread, now())) {
        if (!current(entry) || entry.controller.signal.aborted) return
        ingest({ ...message, threadId: entry.thread.threadId, threadParentId: entry.thread.parentChannelId }, true)
      }
    })().catch(reason => {
      if (current(entry) && !entry.controller.signal.aborted) emitError(reason)
    }).finally(() => {
      // Abort is a request only. Keep this owner occupied through the actual
      // SDK fulfillment/rejection before another generation may start reading.
      active = null
      task = null
      if (entry.repeat && current(entry)) {
        entry.repeat = false
        pending.set(entry.key, entry)
      }
      if (pending.size < maximumPending) overflowReported = false
      pump()
    })
  }
  const pump = () => {
    clearWake()
    if (stopped || !connected || active) { completeDrain(); return }
    const at = now()
    let nextWake = Infinity
    for (const [key, entry] of pending) {
      if (!current(entry)) { pending.delete(key); continue }
      if (entry.readyAt <= at) { pending.delete(key); run(entry); return }
      nextWake = Math.min(nextWake, entry.readyAt)
    }
    if (nextWake !== Infinity) {
      timer = setTimer(() => { timer = null; pump() }, Math.max(0, nextWake - at))
      timer?.unref?.()
    } else { overflowReported = false; expiryReported = false; completeDrain() }
  }
  const invalidate = () => {
    generation++
    clearWake()
    pending.clear()
    overflowReported = false
    expiryReported = false
    active?.controller.abort(new Error('Cloak thread recovery connection or bindings changed.'))
    completeDrain()
  }
  return {
    observe(thread, delayMs = 0) {
      if (stopped || !connected || !identifier(thread?.serverId) || !identifier(thread.parentChannelId)
          || !identifier(thread.threadId) || !(thread.lastActiveAt instanceof Date)
          || !Number.isFinite(thread.lastActiveAt.getTime()) || !Number.isSafeInteger(delayMs) || delayMs < 0 || delayMs > 250
          || !fresh(thread) || !allowed(thread)) return false
      const copy = { serverId: thread.serverId, parentChannelId: thread.parentChannelId,
        threadId: thread.threadId, lastActiveAt: new Date(thread.lastActiveAt.getTime()) }
      const key = JSON.stringify([normalized(copy.serverId), normalized(copy.parentChannelId),
        normalized(copy.threadId), copy.lastActiveAt.getTime()])
      if (active?.key === key && active.generation === generation) { active.repeat = true; return true }
      const prior = pending.get(key)
      const readyAt = now() + delayMs
      if (prior) {
        if (readyAt < prior.readyAt) { prior.readyAt = readyAt; pump() }
        return true
      }
      if (pending.size + (active ? 1 : 0) >= maximumPending) {
        if (!overflowReported) {
          overflowReported = true
          emitError('Cloak thread activity recovery reached its bounded admission limit; messages may have been missed.')
        }
        return false
      }
      pending.set(key, { key, thread: copy, readyAt, generation, repeat: false, controller: null })
      markWork()
      pump()
      return true
    },
    initialReady() { if (!stopped && !connected) { connected = true; pump() } },
    configurationChanged() { invalidate() },
    disconnected() { connected = false; invalidate() },
    reconnected() { if (!stopped) { connected = true; pump() } },
    stop() { stopped = true; connected = false; invalidate() },
    // Stop closes admission before shutdown joins this receipt. Delayed work
    // shares that same receipt; no polling task or per-event promise is needed.
    async settled() { await Promise.all([drained, task]) },
  }
}
