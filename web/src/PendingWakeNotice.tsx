import { useEffect, useState } from 'react'
import { api } from './appApi.ts'
import { decodePendingWake, pausedUntilText, type PendingWake } from './pendingWake.ts'

/**
 * The agent ended its turn with yield_until: the conversation resumes by itself at that time. Shown under the header
 * while nothing runs, with Cancel (the timer is removed and nothing resumes). `revision` changes when the conversation's
 * runs do, which is when a timer appears (the turn that set it ended) or goes (it fired, or a new turn replaced it).
 */
export function PendingWakeNotice({ conversationId, revision }: { conversationId: string; revision: string }) {
  const [wake, setWake] = useState<PendingWake | null>(null)
  const [cancelling, setCancelling] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [reread, setReread] = useState(0)

  useEffect(() => {
    const controller = new AbortController()
    setError(null)
    api<unknown>(`/api/conversations/${encodeURIComponent(conversationId)}/pending-wake`, { signal: controller.signal })
      .then((value) => { if (!controller.signal.aborted) setWake(decodePendingWake(value)) })
      // Unreadable: no notice (the transcript still says what the agent is waiting for).
      .catch(() => { if (!controller.signal.aborted) setWake(null) })
    return () => controller.abort()
  }, [conversationId, revision, reread])

  // The timer fires on the server; the run it starts changes `revision`. This covers a missed update.
  useEffect(() => {
    if (!wake) return
    const timer = window.setTimeout(() => setReread((count) => count + 1), Math.min(Math.max(Date.parse(wake.wakeAt) - Date.now() + 5_000, 5_000), 2_147_000_000))
    return () => window.clearTimeout(timer)
  }, [wake])

  if (!wake) return error ? <p className="run-status failed" role="alert">{error}</p> : null
  const cancel = () => {
    setCancelling(true)
    setError(null)
    api<void>(`/api/conversations/${encodeURIComponent(conversationId)}/pending-wake/${encodeURIComponent(wake.id)}`, { method: 'DELETE' })
      .then(() => setWake(null))
      .catch((reason: unknown) => {
        setWake(null)
        setError(reason instanceof Error ? reason.message : 'The timer could not be cancelled.')
        setReread((count) => count + 1)
      })
      .finally(() => setCancelling(false))
  }
  return (
    <p className="run-status pending-wake" role="status">
      <span>{pausedUntilText(wake.wakeAt, new Date())}{wake.reason ? ` · ${wake.reason}` : ''}</span>
      <button className="secondary-button" disabled={cancelling} onClick={cancel} title="Removes the timer; the conversation stays as it is and nothing resumes it" type="button">{cancelling ? 'Cancelling…' : 'Cancel'}</button>
    </p>
  )
}
