import { useEffect, useState } from 'react'

// The countdown of a card that waits for the user's answer until a server-side expiry (MCP elicitations,
// device confirmations), and the ticking clock it and the other live timers use.

/** "4 min 05 s left", "35 s left" or "Expired", from the request's server-side expiry. */
export function remainingText(expiresAt: string, now: number): string {
  const seconds = Math.floor((Date.parse(expiresAt) - now) / 1_000)
  if (!(seconds > 0)) return 'Expired'
  if (seconds < 60) return `${seconds} s left`
  const minutes = Math.floor(seconds / 60)
  if (minutes < 60) return `${minutes} min ${String(seconds % 60).padStart(2, '0')} s left`
  return `${Math.floor(minutes / 60)} h ${String(minutes % 60).padStart(2, '0')} min left`
}

/** A seconds-resolution clock, ticking while `active` and its component is mounted. Each ticking display keeps its own,
 * so a tick rerenders only that display (a countdown card, a turn timer, a provider wait), not the transcript. */
export function useNow(active = true): number {
  const [now, setNow] = useState(() => Date.now())
  useEffect(() => {
    if (!active) return
    const timer = window.setInterval(() => setNow(Date.now()), 1_000)
    return () => window.clearInterval(timer)
  }, [active])
  return now
}
