import { useEffect, useState } from 'react'
import type { Run } from './appTypes.ts'

// Keep the clock local so ticking does not rerender the conversation transcript.
export function TurnTimer({ run }: { run: Run }) {
  const [now, setNow] = useState(Date.now)
  const running = run.status === 'queued' || run.status === 'running'
  useEffect(() => {
    if (!running) return
    const timer = window.setInterval(() => setNow(Date.now()), 1000)
    return () => window.clearInterval(timer)
  }, [running, run.id])

  // Creation includes time waiting for a worker and survives navigation/reloads.
  const start = Date.parse(run.createdAt)
  const end = running ? now : Date.parse(run.completedAt ?? '')
  if (!Number.isFinite(start) || !Number.isFinite(end)) return null
  const seconds = Math.max(0, Math.floor((end - start) / 1000))
  const hours = Math.floor(seconds / 3600)
  const minutes = Math.floor(seconds / 60) % 60
  const elapsed = `${hours}:${String(minutes).padStart(2, '0')}:${String(seconds % 60).padStart(2, '0')}`
  return <span className="turn-timer" role="timer" aria-live="off"
    aria-label={`${running ? 'Current' : 'Last'} turn elapsed time: ${elapsed}`}
    title={`${running ? 'Current' : 'Last'} turn · includes queue time`}>{elapsed}</span>
}
