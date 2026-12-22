// One submission's review for Administrators (docs/design/feedback.md section 7): what was sent, the curator's triage and
// the discussion with it, and the actions Mark ready, Decline and Reopen. The curator's text is model output: it is shown as
// text (React escapes it) and its links only when they are http(s). While curation of it is queued or running, the thread is
// reread every few seconds.
import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import { FormStatus, WorkspaceSurfaceHeader, type FormStatusValue } from './AppPrimitives.tsx'
import {
  decodeFeedbackDetail, feedbackCategoryLabel, feedbackPaths, MAX_ADMIN_NOTE, MAX_DECLINE_REASON, MAX_DIRECTION, MAX_REVIEW_MESSAGE,
  reviewStateLabel, type FeedbackDetail,
} from './feedback.ts'
import { decodeReview, isWebLink, sourceLabel, VERDICT_LABELS, type CuratorAnalysis, type FeedbackReview, type ReviewMessage } from './feedbackCuration.ts'
import { FeedbackDetailBody } from './FeedbackContent.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import { formatDateTime } from './dateTime.ts'
import { rememberFocus } from './focusRestore.ts'
import { useReportUnsavedChanges } from './settingsDirty.ts'

const REVIEW_POLL_MS = 5_000

const MESSAGE_TITLES: Readonly<Record<ReviewMessage['kind'], string>> = {
  triage: 'Curator triage',
  administrator: 'Administrator',
  curator: 'Curator',
  ready: 'Marked ready',
  declined: 'Declined',
  reopened: 'Reopened',
}

const JOB_LABELS: Readonly<Record<string, string>> = {
  triage: 'triage', reply: 'reply', overview: 'placement in the overview', refresh: 'topic rewrite',
}

/** The curator's structured analysis: verdict, research and citations. */
function AnalysisView({ analysis, onOpen }: { analysis: CuratorAnalysis; onOpen?: (feedbackId: string) => void }) {
  return <div className="feedback-analysis">
    <p className="feedback-analysis-facts">
      <span className={`status-chip feedback-verdict-${analysis.verdict}`}>{VERDICT_LABELS[analysis.verdict] ?? analysis.verdict}</span>
      {analysis.severity !== 'none' && <span>Severity {analysis.severity}</span>}
      {analysis.size !== 'unknown' && <span>Size {analysis.size}</span>}
      {analysis.areas.length > 0 && <span>{analysis.areas.join(', ')}</span>}
    </p>
    <p><strong>Summary.</strong> {analysis.summary}</p>
    <p><strong>Vetting.</strong> {analysis.verdictReason}</p>
    {analysis.analysis && <p className="feedback-pre"><strong>Analysis.</strong> {analysis.analysis}</p>}
    {analysis.sources.length > 0 && <><h5>Source</h5><ul className="feedback-sources">
      {analysis.sources.map((source, index) => <li key={index}><code>{sourceLabel(source)}</code>{source.note && ` · ${source.note}`}</li>)}
    </ul></>}
    {analysis.links.length > 0 && <><h5>Links</h5><ul className="feedback-sources">
      {analysis.links.map((link, index) => <li key={index}>{isWebLink(link.url)
        ? <a href={link.url} rel="noreferrer noopener" target="_blank">{link.title || link.url}</a>
        : <span>{link.title || link.url}</span>}</li>)}
    </ul></>}
    {analysis.related.length > 0 && <><h5>Related submissions</h5><ul className="feedback-sources">
      {analysis.related.map((item) => <li key={item.feedbackId}>{onOpen
        ? <button className="link-button" onClick={() => onOpen(item.feedbackId)} type="button">Submission {item.feedbackId.slice(0, 8)}</button>
        : `Submission ${item.feedbackId.slice(0, 8)}`} · {item.reason}</li>)}
    </ul></>}
    {analysis.relatedTopics.length > 0 && <><h5>Related topics</h5><ul className="feedback-sources">
      {analysis.relatedTopics.map((item) => <li key={item.topicId}>Topic {item.topicId.slice(0, 8)} · {item.reason}</li>)}
    </ul></>}
  </div>
}

function ThreadMessage({ message, frozen, current, onOpen }: { message: ReviewMessage; frozen: boolean; current: boolean; onOpen: (id: string) => void }) {
  const curator = message.kind === 'triage' || message.kind === 'curator'
  const event = message.kind === 'ready' || message.kind === 'declined' || message.kind === 'reopened'
  return <li className={`feedback-message feedback-message-${message.kind}`}>
    <header>
      <strong>{MESSAGE_TITLES[message.kind]}</strong>
      {message.author && !curator && <span> · {message.author.displayName ?? 'a deleted account'}</span>}
      <span> · {formatDateTime(message.createdAt)}</span>
      {curator && message.model && <small> · {message.provider} ({message.model}), {message.steps ?? 0} steps</small>}
      {frozen && <span className="status-chip">Agreed analysis</span>}
    </header>
    {message.body && <p className="feedback-pre">{event && message.kind === 'ready' ? <><strong>Direction:</strong> {message.body}</> : message.body}</p>}
    {message.analysis && <details open={frozen || current || undefined}>
      <summary>Analysis</summary>
      <AnalysisView analysis={message.analysis} onOpen={onOpen} />
    </details>}
  </li>
}

type Action = { path: string; body: object; done: string }

export function FeedbackReviewPanel({ id, configured, notConfiguredReason, onChanged, onClose, onOpen, onUnsaved }: {
  id: string
  configured: boolean
  notConfiguredReason: string | null
  onChanged: () => void
  onClose: () => void
  onOpen: (id: string) => void
  /** Whether the panel holds typed text that is not sent or saved. */
  onUnsaved: (unsaved: boolean) => void
}) {
  const [detail, setDetail] = useState<FeedbackDetail | null>(null)
  const [review, setReview] = useState<FeedbackReview | null>(null)
  const [error, setError] = useState<string | null>(null)
  // The panel opens below the list or the overview, usually out of sight: bring it into view and move focus to it, so
  // opening a submission visibly does something and a keyboard continues from there.
  const panel = useRef<HTMLElement>(null)
  useEffect(() => {
    panel.current?.focus({ preventScroll: true })
    panel.current?.scrollIntoView({ block: 'start', behavior: 'smooth' })
  }, [])
  const [status, setStatus] = useState<FormStatusValue | null>(null)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [direction, setDirection] = useState('')
  const [reason, setReason] = useState('')
  const [note, setNote] = useState<string | null>(null)
  const ids = { message: useId(), direction: useId(), reason: useId(), note: useId() }
  // A typed message, direction, reason or changed note is asked about before anything replaces the panel: another
  // submission or Close (onUnsaved, to the list), another Settings section or view (the Settings guard).
  const unsaved = message.trim() !== '' || direction.trim() !== '' || reason.trim() !== ''
    || (note !== null && detail !== null && note !== (detail.adminNote ?? ''))
  useReportUnsavedChanges('feedback-review', unsaved)
  useEffect(() => {
    onUnsaved(unsaved)
    return () => onUnsaved(false)
  }, [onUnsaved, unsaved])

  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      const [nextDetail, nextReview] = await Promise.all([
        api<unknown>(feedbackPaths.detail(id), signal ? { signal } : {}).then(decodeFeedbackDetail),
        api<unknown>(feedbackPaths.review(id), signal ? { signal } : {}).then(decodeReview),
      ])
      if (signal?.aborted) return
      setDetail(nextDetail)
      setReview(nextReview)
      setNote(current => current === (nextDetail.adminNote ?? '') ? null : current)
      setError(null)
    } catch (failure) {
      if (!signal?.aborted) setError(failureText(failure, 'This feedback could not be read.'))
    }
  }, [id])

  useEffect(() => {
    setDetail(null)
    setReview(null)
    setNote(null)
    setStatus(null)
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [load])

  const working = review?.jobs.some((job) => job.state !== 'failed') ?? false
  useEffect(() => {
    if (!working || busy) return
    const controller = new AbortController()
    pollWhileVisible(() => load(controller.signal), () => REVIEW_POLL_MS, controller.signal)
    return () => controller.abort()
  }, [working, busy, load])

  async function act(action: Action, after?: () => void) {
    if (!detail || busy) return
    // Marking ready, declining or reopening replaces the forms: focus then goes to the panel.
    const restoreFocus = rememberFocus(() => panel.current)
    setBusy(true)
    setStatus(null)
    try {
      // The thread's revision: an action on what was read is refused if a curator reply landed since.
      await api<unknown>(action.path, jsonRequest({ ...action.body, expectedRevision: review?.revision ?? detail.summary.revision },
        action.path.endsWith('/note') ? 'PUT' : 'POST'))
      after?.()
      setStatus({ failed: false, text: action.done })
      onChanged()
      await load()
    } catch (failure) {
      setStatus({ failed: true, text: failure instanceof ApiError && failure.status === 409 ? failure.message : failureText(failure, 'That did not work.') })
      if (failure instanceof ApiError && failure.status === 409) await load()
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }

  async function retry(jobId: string) {
    const restoreFocus = rememberFocus(() => panel.current)
    setBusy(true)
    try {
      await api<unknown>(feedbackPaths.retry(jobId), { method: 'POST' })
      setStatus({ failed: false, text: 'Queued again.' })
      await load()
    } catch (failure) {
      setStatus({ failed: true, text: failureText(failure, 'It could not be retried.') })
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }

  const refresh = async () => {
    const restoreFocus = rememberFocus(() => panel.current)
    setBusy(true)
    try { await load() }
    finally { setBusy(false); restoreFocus() }
  }
  const state = detail?.summary.reviewState ?? null
  const open = state === 'awaiting_review' || state === 'in_discussion'
  const replyPending = review?.jobs.some((job) => job.kind === 'reply' && job.state !== 'failed') ?? false
  const latestAnalysis = review ? [...review.messages].reverse().find((item) => item.analysis !== null)?.sequence ?? null : null
  const title = detail ? `${feedbackCategoryLabel(detail.summary.category)} from ${detail.summary.submitter?.displayName ?? 'an account'}` : 'Feedback'
  return <section aria-labelledby="feedback-review-title" className={`${workspaceClasses.surface} feedback-review`} ref={panel} tabIndex={-1}>
    <WorkspaceSurfaceHeader title={title} titleId="feedback-review-title"
      description={detail && state ? `Sent ${formatDateTime(detail.summary.createdAt)} · ${reviewStateLabel(state)}` : undefined}
      actions={<button onClick={onClose} type="button">Close</button>} />
    {error && <p className="error" role="alert">{error}{' '}
      <button disabled={busy} onClick={() => void refresh()} type="button">Retry review</button></p>}
    {!detail && !error && <p className="muted">Loading…</p>}
    {detail && review && <>
      <FeedbackDetailBody detail={detail} />
      {review.topic && <p className="muted">In the overview topic “{review.topic.title ?? review.topic.id.slice(0, 8)}”.</p>}
      <h4>Review</h4>
      {review.messages.length === 0 && <p className="muted">{configured ? 'The curator has not triaged this yet.' : notConfiguredReason ?? 'Curation not configured.'}</p>}
      <ol className="feedback-thread" aria-label="Review thread">
        {review.messages.map((item) => <ThreadMessage current={item.sequence === latestAnalysis} frozen={review.readySequence === item.sequence && state === 'ready'}
          key={item.id} message={item} onOpen={onOpen} />)}
      </ol>
      <div aria-live="polite" className="feedback-jobs">
        {review.jobs.map((job) => job.state === 'failed'
          ? <div className="error" key={job.id} role="alert">
            <p>The curator's {JOB_LABELS[job.kind] ?? job.kind} failed after {job.attempts} attempts: {job.lastError ?? 'no reason was recorded'}.</p>
            <button disabled={busy} onClick={() => void retry(job.id)} type="button">Retry</button>
          </div>
          : <p className="muted" key={job.id}>{configured
            ? `The curator is working on the ${JOB_LABELS[job.kind] ?? job.kind}${job.state === 'pending' && job.attempts > 0 ? ' (retrying)' : ''}…`
            : `The ${JOB_LABELS[job.kind] ?? job.kind} waits: ${notConfiguredReason ?? 'curation not configured'}.`}</p>)}
      </div>
      <FormStatus status={status} />
      {open && <form className="feedback-composer" onSubmit={(event) => {
        event.preventDefault()
        void act({ path: feedbackPaths.messages(id), body: { text: message }, done: 'Sent; the curator will reply here.' }, () => setMessage(''))
      }}>
        <label htmlFor={ids.message}>Message to the curator</label>
        <textarea disabled={busy} aria-describedby={!configured ? `${ids.message}-hint` : undefined} id={ids.message} maxLength={MAX_REVIEW_MESSAGE}
          onChange={(event) => setMessage(event.target.value)} rows={3} value={message} />
        {!configured && <small id={`${ids.message}-hint`}>{notConfiguredReason ?? 'Curation not configured.'}</small>}
        <button className="primary-button" disabled={busy || !configured || replyPending || message.trim().length === 0} type="submit">
          {replyPending ? 'Waiting for the reply…' : 'Send'}</button>
      </form>}
      {open && <form className="feedback-decision" onSubmit={(event) => {
        event.preventDefault()
        void act({ path: feedbackPaths.ready(id), body: { direction }, done: 'Marked ready; it goes into the overview.' }, () => setDirection(''))
      }}>
        <label htmlFor={ids.direction}>Your direction (carried verbatim onto the overview)</label>
        <textarea disabled={busy} id={ids.direction} maxLength={MAX_DIRECTION} onChange={(event) => setDirection(event.target.value)} rows={2} value={direction} />
        <button disabled={busy || direction.trim().length === 0} type="submit">Mark ready</button>
      </form>}
      {state !== 'declined' && <form className="feedback-decision" onSubmit={(event) => {
        event.preventDefault()
        void act({ path: feedbackPaths.decline(id), body: { reason }, done: 'Declined; it stays out of the overview.' }, () => setReason(''))
      }}>
        <label htmlFor={ids.reason}>Reason for declining (optional, for Administrators)</label>
        <input disabled={busy} id={ids.reason} maxLength={MAX_DECLINE_REASON} onChange={(event) => setReason(event.target.value)} value={reason} />
        <button className="danger-button" disabled={busy} type="submit">Decline</button>
      </form>}
      {(state === 'ready' || state === 'declined') && <div className="feedback-decision">
        {state === 'ready' && review.direction && <p><strong>Direction:</strong> {review.direction}</p>}
        {state === 'declined' && review.declineReason && <p><strong>Declined:</strong> {review.declineReason}</p>}
        <button disabled={busy} onClick={() => void act({ path: feedbackPaths.reopen(id), body: {}, done: 'Reopened for discussion.' })} type="button">Reopen</button>
      </div>}
      <form className="feedback-note" onSubmit={(event) => {
        event.preventDefault()
        void act({ path: feedbackPaths.note(id), body: { adminNote: note ?? detail.adminNote ?? '' }, done: 'Note saved.' })
      }}>
        <label htmlFor={ids.note}>Note for Administrators</label>
        <textarea disabled={busy} id={ids.note} maxLength={MAX_ADMIN_NOTE} onChange={(event) => setNote(event.target.value === (detail.adminNote ?? '') ? null : event.target.value)}
          rows={2} value={note ?? detail.adminNote ?? ''} />
        {detail.stateChangedBy && detail.stateChangedAt && <small>Last state change by {detail.stateChangedBy}, {formatDateTime(detail.stateChangedAt)}.</small>}
        <button disabled={busy || note === null} type="submit">Save note</button>
      </form>
    </>}
  </section>
}
