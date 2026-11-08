import { useEffect, useState } from 'react'
import type { RunProviderWait } from './appTypes.ts'
import { providerWaitNoticeText } from './providerWait.ts'

/** The status row of a run paused for its provider (docs/providers.md#provider-outages). It is never a transcript
 * message. Only the headline is a live region: the down time and countdown tick every second (a local clock, so the
 * transcript does not rerender) and are timers that are not announced. */
export function ProviderWaitNotice({ wait, providerName }: { wait: RunProviderWait; providerName: string }) {
  const [now, setNow] = useState(Date.now)
  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1000)
    return () => window.clearInterval(timer)
  }, [])
  const text = providerWaitNoticeText(wait, providerName, now)
  return (
    <article className={`provider-activity provider-wait${wait.resuming ? ' resuming' : ''}`} aria-label="Provider outage">
      <div className="message-header" role="status"><strong>{text.headline}</strong></div>
      <p>
        <span role="timer" aria-live="off">{text.elapsed}</span>
        {' · '}
        <span role="timer" aria-live="off">{text.next}</span>
      </p>
    </article>
  )
}
