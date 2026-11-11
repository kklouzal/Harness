import { useNow } from './answerDeadline.ts'
import type { Run } from './appTypes.ts'
import { elapsedTurnSeconds, serverNow } from './serverClock.ts'

/** `serverClockOffset`: the server's clock minus this page's (serverClock.ts), null while unknown. A running turn is
 * measured from its creation, a server timestamp, to the server's time now, so a wrong page clock does not show. */
export function TurnTimer({ run, serverClockOffset }: { run: Run; serverClockOffset: number | null }) {
  const running = run.status === 'queued' || run.status === 'running'
  const now = useNow(running)

  // Creation includes time waiting for a worker and survives navigation/reloads.
  const seconds = elapsedTurnSeconds(run.createdAt, running ? serverNow(serverClockOffset, now) : Date.parse(run.completedAt ?? ''))
  if (seconds === null) return null
  const hours = Math.floor(seconds / 3600)
  const minutes = Math.floor(seconds / 60) % 60
  const elapsed = `${hours}:${String(minutes).padStart(2, '0')}:${String(seconds % 60).padStart(2, '0')}`
  return <span className={running ? 'turn-timer running' : 'turn-timer'} role="timer" aria-live="off"
    aria-label={`${running ? 'Current' : 'Last'} turn elapsed time: ${elapsed}`}
    title={`${running ? 'Current' : 'Last'} turn · includes queue time`}>{elapsed}</span>
}
