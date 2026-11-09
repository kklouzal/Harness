// Account → Feedback (a submitter's own) and Settings → Feedback (every account's, for an Administrator), docs/design/feedback.md
// section 5. Screenshots are same-origin images the server authorizes per request.
import { useCallback, useEffect, useId, useState } from 'react'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import { CountBadge, Dialog, FormStatus, formatLocalDateTime, WorkspaceSurfaceHeader, type FormStatusValue } from './AppPrimitives.tsx'
import {
  decodeFeedbackDetail, decodeFeedbackPage, FEEDBACK_CATEGORIES, FEEDBACK_STATUSES, feedbackCategoryLabel, feedbackPaths, feedbackStatusLabel,
  formatMegabytes, MAX_ADMIN_NOTE, type FeedbackCategory, type FeedbackDetail, type FeedbackStatus, type FeedbackSummary,
} from './feedback.ts'
import { useFeedbackShell } from './FeedbackDialog.tsx'
import { sessionResourceUrl } from './sessionTransport.ts'
import { workspaceClasses } from './viewArchitecture.ts'

type Filter = { category: FeedbackCategory | null; status: FeedbackStatus | null }

/** One list, read a page at a time, newest first; `reload` starts again from the newest. */
function useFeedbackList(path: (before: string | null) => string) {
  const [items, setItems] = useState<FeedbackSummary[] | null>(null)
  const [next, setNext] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [newCount, setNewCount] = useState<number | null>(null)
  const load = useCallback(async (before: string | null, signal?: AbortSignal) => {
    try {
      const page = decodeFeedbackPage(await api<unknown>(path(before), signal ? { signal } : {}))
      if (signal?.aborted) return
      setItems((current) => before === null ? [...page.items] : [...(current ?? []), ...page.items])
      setNext(page.nextBefore)
      setNewCount(page.newCount)
      setError(null)
    } catch (failure) {
      if (!signal?.aborted) setError(failureText(failure, 'Feedback could not be read.'))
    }
  }, [path])
  useEffect(() => {
    const controller = new AbortController()
    setItems(null)
    void load(null, controller.signal)
    return () => controller.abort()
  }, [load])
  const replace = (detail: FeedbackDetail) => setItems((current) => current?.map((item) => item.id === detail.summary.id ? detail.summary : item) ?? null)
  return { items, next, error, newCount, more: () => void load(next), reload: () => void load(null), replace }
}

function StatusChip({ status }: { status: FeedbackStatus }) {
  return <span className={`status-chip feedback-status-${status}`}>{feedbackStatusLabel(status)}</span>
}

function useFeedbackDetail(id: string | null) {
  const [detail, setDetail] = useState<FeedbackDetail | null>(null)
  const [error, setError] = useState<string | null>(null)
  useEffect(() => {
    setDetail(null)
    setError(null)
    if (!id) return
    const controller = new AbortController()
    api<unknown>(feedbackPaths.detail(id), { signal: controller.signal })
      .then((value) => { if (!controller.signal.aborted) setDetail(decodeFeedbackDetail(value)) })
      .catch((failure) => { if (!controller.signal.aborted) setError(failureText(failure, 'This feedback could not be read.')) })
    return () => controller.abort()
  }, [id])
  return { detail, error, setDetail }
}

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

function DetailBody({ detail }: { detail: FeedbackDetail }) {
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

/** Account → Feedback: what this account sent and where each stands. */
export function MyFeedbackPanel() {
  const shell = useFeedbackShell()
  const list = useFeedbackList(feedbackPaths.own)
  const [selected, setSelected] = useState<string | null>(null)
  const { detail, error } = useFeedbackDetail(selected)
  return <section aria-labelledby="my-feedback-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader title="Your feedback" titleId="my-feedback-title"
      description="Everything you sent with the Feedback button, newest first, and its status."
      actions={<>{shell && <button className="secondary-button" onClick={shell.open} type="button">Send feedback</button>}
        <button onClick={list.reload} type="button">Refresh</button></>} />
    {list.error && <p className="error" role="alert">{list.error}</p>}
    {list.items === null && !list.error && <p className="muted">Loading…</p>}
    {list.items?.length === 0 && <p className="muted">You have not sent any feedback yet.</p>}
    {list.items && list.items.length > 0 && <ul className="feedback-list">
      {list.items.map((item) => <li key={item.id}>
        <button aria-expanded={selected === item.id} className="feedback-row" onClick={() => setSelected(selected === item.id ? null : item.id)} type="button">
          <span><strong>{feedbackCategoryLabel(item.category)}</strong> · {formatLocalDateTime(item.createdAt)}
            {item.screenshotCount > 0 && ` · ${item.screenshotCount} screenshot${item.screenshotCount === 1 ? '' : 's'}`}</span>
          <StatusChip status={item.status} />
          <small>{item.excerpt}</small>
        </button>
        {selected === item.id && <div className="feedback-detail">
          {error && <p className="error" role="alert">{error}</p>}
          {detail ? <DetailBody detail={detail} /> : !error && <p className="muted">Loading…</p>}
        </div>}
      </li>)}
    </ul>}
    {list.next && <button onClick={list.more} type="button">Show older</button>}
  </section>
}

/** Settings → Feedback: every account's feedback, filtered, with status, duplicate link and note. */
export function FeedbackAdmin() {
  const shell = useFeedbackShell()
  const [filter, setFilter] = useState<Filter>({ category: null, status: null })
  const path = useCallback((before: string | null) => feedbackPaths.all(filter, before), [filter])
  const list = useFeedbackList(path)
  const [selected, setSelected] = useState<string | null>(null)
  const { detail, error, setDetail } = useFeedbackDetail(selected)
  const categoryId = useId(), statusId = useId()
  return <>
    <section aria-labelledby="feedback-admin-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader title="Feedback" titleId="feedback-admin-title"
        description="Every account's submissions, newest first. Change a status as you triage; only Administrators see notes and links."
        meta={list.newCount !== null ? <CountBadge count={list.newCount} label={`${list.newCount} new`} /> : undefined}
        actions={<button onClick={() => { list.reload(); shell?.refreshNewCount() }} type="button">Refresh</button>} />
      <div className="feedback-filters">
        <div><label htmlFor={categoryId}>Category</label>
          <select id={categoryId} onChange={(event) => setFilter({ ...filter, category: (event.target.value || null) as FeedbackCategory | null })} value={filter.category ?? ''}>
            <option value="">All categories</option>
            {FEEDBACK_CATEGORIES.map((category) => <option key={category.value} value={category.value}>{category.label}</option>)}
          </select></div>
        <div><label htmlFor={statusId}>Status</label>
          <select id={statusId} onChange={(event) => setFilter({ ...filter, status: (event.target.value || null) as FeedbackStatus | null })} value={filter.status ?? ''}>
            <option value="">All statuses</option>
            {FEEDBACK_STATUSES.map((status) => <option key={status.value} value={status.value}>{status.label}</option>)}
          </select></div>
      </div>
      {list.error && <p className="error" role="alert">{list.error}</p>}
      {list.items === null && !list.error && <p className="muted">Loading…</p>}
      {list.items?.length === 0 && <p className="muted">No feedback matches.</p>}
      {list.items && list.items.length > 0 && <table className="devices-table feedback-table">
        <thead><tr><th scope="col">Sent</th><th scope="col">From</th><th scope="col">Category</th><th scope="col">Feedback</th><th scope="col">Status</th></tr></thead>
        <tbody>{list.items.map((item) => <tr aria-selected={selected === item.id} key={item.id}>
          <td>{formatLocalDateTime(item.createdAt)}</td>
          <td>{item.submitter?.displayName ?? '—'}</td>
          <td>{feedbackCategoryLabel(item.category)}</td>
          <td><button className="link-button" onClick={() => setSelected(item.id)} type="button">{item.excerpt || '(empty)'}</button>
            {item.screenshotCount > 0 && <small> · {item.screenshotCount} screenshot{item.screenshotCount === 1 ? '' : 's'}</small>}</td>
          <td><StatusChip status={item.status} /></td>
        </tr>)}</tbody>
      </table>}
      {list.next && <button onClick={list.more} type="button">Show older</button>}
    </section>
    {selected && <section aria-labelledby="feedback-detail-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader title={detail ? `${feedbackCategoryLabel(detail.summary.category)} from ${detail.summary.submitter?.displayName ?? 'an account'}` : 'Feedback'}
        titleId="feedback-detail-title" description={detail ? `Sent ${formatLocalDateTime(detail.summary.createdAt)}` : undefined}
        actions={<button onClick={() => setSelected(null)} type="button">Close</button>} />
      {error && <p className="error" role="alert">{error}</p>}
      {!detail && !error && <p className="muted">Loading…</p>}
      {detail && <>
        <DetailBody detail={detail} />
        <FeedbackTriageForm candidates={list.items ?? []} detail={detail} key={`${detail.summary.id}:${detail.summary.revision}`}
          onSaved={(saved) => { setDetail(saved); list.replace(saved); shell?.refreshNewCount() }} />
      </>}
    </section>}
  </>
}

function FeedbackTriageForm({ detail, candidates, onSaved }: { detail: FeedbackDetail; candidates: readonly FeedbackSummary[]; onSaved: (detail: FeedbackDetail) => void }) {
  const [status, setStatus] = useState<FeedbackStatus>(detail.summary.status)
  const [duplicateOf, setDuplicateOf] = useState<string>(detail.summary.duplicateOf ?? '')
  const [note, setNote] = useState(detail.adminNote ?? '')
  const [saving, setSaving] = useState(false)
  const [result, setResult] = useState<FormStatusValue | null>(null)
  const ids = { status: useId(), duplicate: useId(), note: useId() }
  const targets = candidates.filter((item) => item.id !== detail.summary.id && item.status !== 'duplicate')
  const linkMissing = status === 'duplicate' && duplicateOf === '' && !(detail.summary.status === 'duplicate' && detail.summary.duplicateOf === null)
  async function save() {
    setSaving(true)
    setResult(null)
    try {
      const saved = decodeFeedbackDetail(await api<unknown>(feedbackPaths.update(detail.summary.id), jsonRequest({
        status, duplicateOf: status === 'duplicate' && duplicateOf ? duplicateOf : null, adminNote: note, expectedRevision: detail.summary.revision,
      }, 'PUT')))
      onSaved(saved)
    } catch (failure) {
      setResult({ failed: true, text: failure instanceof ApiError && failure.status === 409 ? failure.message : failureText(failure, 'The change could not be saved.') })
    } finally {
      setSaving(false)
    }
  }
  return <form className="feedback-triage" onSubmit={(event) => { event.preventDefault(); void save() }}>
    <h4>Triage</h4>
    {detail.statusChangedBy && detail.statusChangedAt && <p className="muted">Status last changed by {detail.statusChangedBy}, {formatLocalDateTime(detail.statusChangedAt)}.</p>}
    <label htmlFor={ids.status}>Status</label>
    <select id={ids.status} onChange={(event) => setStatus(event.target.value as FeedbackStatus)} value={status}>
      {FEEDBACK_STATUSES.map((item) => <option key={item.value} value={item.value}>{item.label}</option>)}
    </select>
    {status === 'duplicate' && <>
      <label htmlFor={ids.duplicate}>Duplicate of</label>
      <select aria-describedby={linkMissing ? `${ids.duplicate}-error` : undefined} aria-invalid={linkMissing || undefined} id={ids.duplicate}
        onChange={(event) => setDuplicateOf(event.target.value)} value={duplicateOf}>
        <option value="">{detail.summary.status === 'duplicate' && detail.summary.duplicateOf === null ? 'The original was deleted' : 'Choose the original'}</option>
        {detail.summary.duplicateOf && !targets.some((item) => item.id === detail.summary.duplicateOf) &&
          <option value={detail.summary.duplicateOf}>The current original (not in this list)</option>}
        {targets.map((item) => <option key={item.id} value={item.id}>
          {formatLocalDateTime(item.createdAt)} · {item.submitter?.displayName ?? ''} · {item.excerpt.slice(0, 60)}</option>)}
      </select>
      {linkMissing && <span className="field-error" id={`${ids.duplicate}-error`}>Choose the submission this one duplicates.</span>}
    </>}
    <label htmlFor={ids.note}>Note for Administrators</label>
    <textarea id={ids.note} maxLength={MAX_ADMIN_NOTE} onChange={(event) => setNote(event.target.value)} rows={3} value={note} />
    <FormStatus status={result} />
    <button className="primary-button" disabled={saving || linkMissing} type="submit">{saving ? 'Saving…' : 'Save'}</button>
  </form>
}
