export type PollingEnvironment = {
  document: Pick<Document, 'hidden' | 'addEventListener' | 'removeEventListener'>
  setTimeout: (callback: () => void, milliseconds: number) => number
  clearTimeout: (handle: number) => void
}

const browserEnvironment = (): PollingEnvironment => ({
  document,
  setTimeout: (callback, milliseconds) => window.setTimeout(callback, milliseconds),
  clearTimeout: (handle) => window.clearTimeout(handle),
})

/**
 * Status polling for a mounted view. `refresh` runs at once (when visible) and
 * again `nextDelay()` milliseconds after each refresh settles, so the delay can
 * follow the latest observed state. Nothing is scheduled while the document is
 * hidden; becoming visible refreshes immediately. Refreshes never overlap.
 * `refresh` owns its error reporting and must not reject. Aborting `signal`
 * cancels the pending timer and listener; an in-flight refresh observes the
 * same signal.
 */
export function pollWhileVisible(
  refresh: () => Promise<void>,
  nextDelay: () => number,
  signal: AbortSignal,
  environment: PollingEnvironment = browserEnvironment(),
): { reschedule(): void; refreshNow(): Promise<void> } {
  let timer: number | null = null
  let running = false
  const schedule = () => {
    if (signal.aborted || environment.document.hidden || timer !== null || running) return
    timer = environment.setTimeout(() => {
      timer = null
      void run()
    }, nextDelay())
  }
  const run = async () => {
    if (signal.aborted || running) return
    running = true
    try {
      await refresh()
    } finally {
      running = false
    }
    schedule()
  }
  const visibilityChanged = () => {
    if (!environment.document.hidden) {
      if (timer === null && !running) void run()
      return
    }
    if (timer !== null) environment.clearTimeout(timer)
    timer = null
  }
  // Rearms the waiting timer with a fresh nextDelay(): for a caller whose own action (not a poll) changed how soon the
  // next read is wanted. A read in flight reschedules itself when it ends; a hidden or stopped poll stays as it is.
  const reschedule = () => {
    if (signal.aborted || running || timer === null) return
    environment.clearTimeout(timer)
    timer = null
    schedule()
  }
  // User-initiated Retry replaces a waiting timer. Hidden, stopped and in-flight
  // polls already have a next step and must not get a second read.
  const refreshNow = async () => {
    if (signal.aborted || running || timer === null || environment.document.hidden) return
    environment.clearTimeout(timer)
    timer = null
    await run()
  }
  if (signal.aborted) return { reschedule, refreshNow }
  environment.document.addEventListener('visibilitychange', visibilityChanged)
  signal.addEventListener('abort', () => {
    environment.document.removeEventListener('visibilitychange', visibilityChanged)
    if (timer !== null) environment.clearTimeout(timer)
    timer = null
  }, { once: true })
  if (!environment.document.hidden) void run()
  return { reschedule, refreshNow }
}

/**
 * Poll quickly while work is in progress; otherwise wait until shortly after
 * the next known due time, never sooner than `activeMs` or later than `idleMs`.
 */
export function statusPollDelay({ active, nextDueAt = null, now, activeMs, idleMs }: {
  active: boolean
  nextDueAt?: number | null
  now: number
  activeMs: number
  idleMs: number
}): number {
  if (active) return activeMs
  if (nextDueAt === null || !Number.isFinite(nextDueAt)) return idleMs
  return Math.min(idleMs, Math.max(activeMs, nextDueAt - now + 1_000))
}
