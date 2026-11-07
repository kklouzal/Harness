import { useEffect, useState } from 'react'

// The countdown of a card that waits for the user's answer until a server-side expiry (MCP elicitations,
// device confirmations).

/** "4 min 05 s left", "35 s left" or "Expired", from the request's server-side expiry. */
export function remainingText(expiresAt: string, now: number): string {
  const seconds = Math.floor((Date.parse(expiresAt) - now) / 1_000)
  if (!(seconds > 0)) return 'Expired'
  if (seconds < 60) return `${seconds} s left`
  const minutes = Math.floor(seconds / 60)
  if (minutes < 60) return `${minutes} min ${String(seconds % 60).padStart(2, '0')} s left`
  return `${Math.floor(minutes / 60)} h ${String(minutes % 60).padStart(2, '0')} min left`
}

/** Seconds-resolution clock for the expiry countdown, ticking only while a card is shown. */
export function useNow(): number {
  const [now, setNow] = useState(() => Date.now())
  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1_000)
    return () => window.clearInterval(timer)
  }, [])
  return now
}
