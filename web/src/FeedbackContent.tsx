// What a feedback submission holds, as both its submitter and an Administrator see it: the text, the screenshots (same-origin
// images the server authorizes per request) and the diagnostic details.
import { useState } from 'react'
import { Dialog } from './AppPrimitives.tsx'
import { formatMegabytes, type FeedbackDetail } from './feedback.ts'
import { sessionResourceUrl } from './sessionTransport.ts'

function Screenshots({ detail }: { detail: FeedbackDetail }) {
  const [shown, setShown] = useState<number | null>(null)
  if (detail.screenshots.length === 0) return <p className="muted">No screenshots.</p>
  const current = shown === null ? null : detail.screenshots[shown]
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
        <button disabled={shown === 0} onClick={() => setShown(shown - 1)} type="button">Previous</button>
        <button disabled={shown === detail.screenshots.length - 1} onClick={() => setShown(shown + 1)} type="button">Next</button>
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
      <dl>{Object.entries(detail.context).map(([key, value]) => <div key={key}><dt>{key}</dt>
        <dd>{typeof value === 'object' && value !== null ? JSON.stringify(value) : String(value)}</dd></div>)}</dl>
    </details>}
  </>
}

