import { useNow } from './answerDeadline.ts'
import type { Run } from './appTypes.ts'

export function TurnTimer({ run }: { run: Run }) {
  const running = run.status === 'queued' || run.status === 'running'
  const now = useNow(running)

  // Creation includes time waiting for a worker and survives navigation/reloads.
  const start = Date.parse(run.createdAt)
  const end = running ? now : Date.parse(run.completedAt ?? '')
  if (!Number.isFinite(start) || !Number.isFinite(end)) return null
  const seconds = Math.max(0, Math.floor((end - start) / 1000))
  const hours = Math.floor(seconds / 3600)
  const minutes = Math.floor(seconds / 60) % 60
  const elapsed = `${hours}:${String(minutes).padStart(2, '0')}:${String(seconds % 60).padStart(2, '0')}`
  return <span className={running ? 'turn-timer running' : 'turn-timer'} role="timer" aria-live="off"
    aria-label={`${running ? 'Current' : 'Last'} turn elapsed time: ${elapsed}`}
    title={`${running ? 'Current' : 'Last'} turn · includes queue time`}>{elapsed}</span>
}
