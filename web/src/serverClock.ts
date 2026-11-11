// The server's timestamps (a run's creation, a provider outage's next attempt) are written by the server's clock,
// and this page's clock may be off by seconds or hours. The conversation stream says what time the server has
// (`server-time`, beside each state it sends); elapsed times and countdowns are measured against that, so a wrong
// local clock shows neither an offset nor a timer stuck at zero.

/** A new sample replaces the offset only when it is better by this much: smaller gains are invisible in a seconds display. */
export const CLOCK_IMPROVEMENT_MILLISECONDS = 50
/** A sample this far below the offset means this page's clock was set forward, not that the event was slow. */
export const CLOCK_STEP_MILLISECONDS = 1_000

/**
 * The offset (server clock minus this page's clock, in milliseconds) after one `server-time` sample received at
 * `clientNow`. An event's delivery delay makes its sample too low, never too high, so the highest sample is the
 * best; a sample far below the offset is a clock change and replaces it. Null until the first valid sample.
 */
export function nextServerClockOffset(current: number | null, serverTime: unknown, clientNow: number): number | null {
  const server = typeof serverTime === 'string' ? Date.parse(serverTime) : Number.NaN
  if (!Number.isFinite(server) || !Number.isFinite(clientNow)) return current
  const sample = server - clientNow
  if (current === null) return sample
  return sample - current >= CLOCK_IMPROVEMENT_MILLISECONDS || current - sample >= CLOCK_STEP_MILLISECONDS ? sample : current
}

/** The server's time now, for a page clock reading `clientNow`; the page's own time until an offset is known. */
export const serverNow = (offset: number | null, clientNow: number): number => clientNow + (offset ?? 0)

/** The `now` of a `server-time` event, or null for anything else. */
export function decodeServerTime(data: unknown): string | null {
  if (typeof data !== 'string' || data.length > 128) return null
  try {
    const value: unknown = JSON.parse(data)
    return typeof value === 'object' && value !== null && typeof (value as { now?: unknown }).now === 'string'
      && Number.isFinite(Date.parse((value as { now: string }).now)) ? (value as { now: string }).now : null
  } catch { return null }
}

/** Whole seconds a turn has run (or ran): from its creation to `end`, never negative. */
export function elapsedTurnSeconds(createdAt: string, end: number): number | null {
  const start = Date.parse(createdAt)
  return Number.isFinite(start) && Number.isFinite(end) ? Math.max(0, Math.floor((end - start) / 1000)) : null
}
