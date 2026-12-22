import { useEffect, useState } from 'react'
import { api } from './appApi.ts'
import { decodePendingWake, pausedUntilText, type PendingWake } from './pendingWake.ts'

type Cancellation = { state: 'pending' | 'done' } | { state: 'failed'; message: string }

/**
 * The agent ended its turn with yield_until. Chat keys the notice by conversation and latest run
 * revision so a stale timer or cancellation result cannot carry over to a different turn.
 */
export function PendingWakeNotice({ conversationId }: { conversationId: string }) {
  const [wake, setWake] = useState<PendingWake | null>(null)
  const [cancellation, setCancellation] = useState<Cancellation | null>(null)
  const [reread, setReread] = useState(0)
  const path = `/api/conversations/${encodeURIComponent(conversationId)}/pending-wake`

  useEffect(() => {
    // Supersede any in-flight read when cancelling. After a failure read the actual timer
    // before offering Cancel again, without ever replaying the DELETE.
    if (cancellation && cancellation.state !== 'failed') return
    const controller = new AbortController()
    api<unknown>(path, { signal: controller.signal })
      .then((value) => { if (!controller.signal.aborted) setWake(decodePendingWake(value)) })
      // Unreadable: the transcript still says what the agent is waiting for.
      .catch(() => { if (!controller.signal.aborted) setWake(null) })
    return () => controller.abort()
  }, [path, cancellation, reread])

  // The timer fires on the server. This covers a missed update.
  useEffect(() => {
    if (!wake || cancellation?.state === 'pending') return
    const timer = window.setTimeout(() => setReread((count) => count + 1), Math.min(Math.max(Date.parse(wake.wakeAt) - Date.now() + 5_000, 5_000), 2_147_000_000))
    return () => window.clearTimeout(timer)
  }, [wake, cancellation])

  const cancel = () => {
    if (!wake || cancellation?.state === 'pending') return
    setCancellation({ state: 'pending' })
    api<void>(`${path}/${encodeURIComponent(wake.id)}`, { method: 'DELETE' })
      .then(() => {
        setWake(null)
        setCancellation({ state: 'done' })
      })
      .catch((reason: unknown) => {
        setWake(null)
        setCancellation({ state: 'failed', message: reason instanceof Error ? reason.message : 'The timer could not be cancelled.' })
      })
  }
  const cancelling = cancellation?.state === 'pending'
  return <>
    {cancellation?.state === 'failed' && <p className="run-status failed" role="alert">
      {cancellation.message}
      {!wake && <button className="link-button" type="button" onClick={() => setCancellation(null)}>Refresh timer</button>}
    </p>}
    {wake && <p className="run-status pending-wake" role="status">
      <span>{pausedUntilText(wake.wakeAt, new Date())}{wake.reason ? ` · ${wake.reason}` : ''}</span>
      <button className="secondary-button" disabled={cancelling} onClick={cancel} title="Removes the timer; the conversation stays as it is and nothing resumes it" type="button">{cancelling ? 'Cancelling…' : 'Cancel'}</button>
    </p>}
  </>
}
