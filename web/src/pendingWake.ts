import { isRecord, isUuid } from './jsonValues.ts'

export type PendingWake = { id: string; wakeAt: string; reason: string | null }

/** `GET /api/conversations/{id}/pending-wake`: the timer the conversation waits on (yield_until), or null. */
export function decodePendingWake(value: unknown): PendingWake | null {
  if (!isRecord(value) || !('wake' in value)) throw new Error('The conversation timer could not be read.')
  const wake = value.wake
  if (wake === null) return null
  if (!isRecord(wake) || !isUuid(wake.id) || typeof wake.wakeAt !== 'string' || !Number.isFinite(Date.parse(wake.wakeAt))
      || !(wake.reason === null || typeof wake.reason === 'string'))
    throw new Error('The conversation timer could not be read.')
  return { id: wake.id, wakeAt: wake.wakeAt, reason: wake.reason }
}

/** "Paused until 5:00 PM" today, with the date on another day. */
export function pausedUntilText(wakeAt: string, now: Date, locale?: string, timeZone?: string): string {
  const zone = timeZone ? { timeZone } : {}
  const at = new Date(wakeAt)
  const sameDay = at.toLocaleDateString('en-CA', zone) === now.toLocaleDateString('en-CA', zone)
  return `Paused until ${at.toLocaleString(locale, sameDay
    ? { hour: 'numeric', minute: '2-digit', ...zone }
    : { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit', ...zone })}`
}
