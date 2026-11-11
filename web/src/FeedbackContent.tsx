// What a feedback submission holds, as both its submitter and an Administrator see it: the text, the screenshots (same-origin
// images the server authorizes per request) and the diagnostic details.
import { useEffect, useRef, useState } from 'react'
import { Dialog } from './AppPrimitives.tsx'
import { feedbackContextRows, formatMegabytes, type FeedbackDetail } from './feedback.ts'
import { sessionResourceUrl } from './sessionTransport.ts'

function Screenshots({ detail }: { detail: FeedbackDetail }) {
  const [shown, setShown] = useState<number | null>(null)

  const current = shown === null ? null : detail.screenshots[shown]
  const last = detail.screenshots.length - 1
  const previous = useRef<HTMLButtonElement>(null), next = useRef<HTMLButtonElement>(null)
  // At either end the pressed button disables itself: focus moves to the other one, and the arrow keys do the same steps.
  const step = (by: -1 | 1) => {
    if (shown === null) return
    const to = Math.min(last, Math.max(0, shown + by))
    setShown(to)
    if (to === 0) requestAnimationFrame(() => next.current?.focus())
    else if (to === last) requestAnimationFrame(() => previous.current?.focus())
  }
  const stepRef = useRef(step)
  stepRef.current = step
  const open = shown !== null
  useEffect(() => {
    if (!open) return
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'ArrowLeft') stepRef.current(-1)
      else if (event.key === 'ArrowRight') stepRef.current(1)
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [open])
  if (detail.screenshots.length === 0) return <p className="muted">No screenshots.</p>
  return <>
    <ul className="feedback-gallery">
      {detail.screenshots.map((shot, index) => <li key={shot.id}>
        <button aria-label={`Open screenshot ${index + 1} of ${detail.screenshots.length}`} onClick={() => setShown(index)} type="button">
          <img alt="" height={shot.height} loading="lazy" src={sessionResourceUrl(shot.url)} width={shot.width} />
        </button>
        <small>{shot.width} × {shot.height} · {formatMegabytes(shot.byteLength)}</small>
      </li>)}
    </ul>
    {current && shown !== null && <Dialog className="feedback-lightbox" onClose={() => setShown(null)} size="large"
      title={`Screenshot ${shown + 1} of ${detail.screenshots.length}`} description={`${current.width} × ${current.height} pixels`}
      footer={<>
        <button disabled={shown === 0} onClick={() => step(-1)} ref={previous} type="button">Previous</button>
        <button disabled={shown === last} onClick={() => step(1)} ref={next} type="button">Next</button>
        <a className="secondary-button" href={sessionResourceUrl(current.url)} rel="noreferrer" target="_blank">Open full size</a>
      </>}>
      <img alt={`Screenshot ${shown + 1} attached to this feedback`} className="feedback-lightbox-image" src={sessionResourceUrl(current.url)} />
    </Dialog>}
  </>
}

/** What was sent: the text, the screenshots and the diagnostic details. */
export function FeedbackDetailBody({ detail }: { detail: FeedbackDetail }) {
  return <>
    <p className="feedback-body">{detail.body}</p>
    <h4>Screenshots</h4>
    <Screenshots detail={detail} />
    {detail.context && <details className="feedback-context-view">
      <summary>Diagnostic details</summary>
      <dl>{feedbackContextRows(detail.context).map(([term, value]) => <div key={term}><dt>{term}</dt><dd>{value}</dd></div>)}</dl>
    </details>}
  </>
}

