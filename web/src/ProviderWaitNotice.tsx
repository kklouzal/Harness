import { useNow } from './answerDeadline.ts'
import type { RunProviderWait } from './appTypes.ts'
import { providerWaitNoticeText } from './providerWait.ts'
import { serverNow } from './serverClock.ts'

/** The status row of a run paused for its provider (docs/providers.md#provider-outages). It is never a transcript
 * message. Only the headline is a live region: the down time and countdown tick every second (a local clock, so the
 * transcript does not rerender) and are timers that are not announced. They are measured against the server's clock
 * (`serverClockOffset`, serverClock.ts; null while unknown), which wrote the outage's times. */
export function ProviderWaitNotice({ wait, providerName, serverClockOffset }: {
  wait: RunProviderWait; providerName: string; serverClockOffset: number | null
}) {
  const now = useNow()
  const text = providerWaitNoticeText(wait, providerName, serverNow(serverClockOffset, now))
  const resuming = wait.resuming && wait.executionCleanup === undefined
  return (
    <article className={`provider-activity provider-wait${resuming ? ' resuming' : ''}`} aria-label="Provider wait">
      <div className="message-header" role="status"><strong>{text.headline}</strong></div>
      <p>
        <span role="timer" aria-live="off">{text.elapsed}</span>
        {' · '}
        {wait.resuming ? <span>{text.next}</span> : <span role="timer" aria-live="off">{text.next}</span>}
      </p>
    </article>
  )
}
