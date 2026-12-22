// Account → Feedback (a submitter's own) and Settings → Feedback (every account's, for an Administrator), docs/design/feedback.md
// sections 5 and 7. The Administrators' page has a tab per review state and the overview; the submitter sees only a status.
// Screenshots are same-origin images the server authorizes per request.
import { useCallback, useEffect, useId, useRef, useState, type KeyboardEvent } from 'react'
import { api, failureText } from './appApi.ts'
import { CountBadge, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { FeedbackDetailBody } from './FeedbackContent.tsx'
import {
  decodeFeedbackAdminSummary, decodeFeedbackDetail, decodeFeedbackPage, FEEDBACK_CATEGORIES, feedbackCategoryLabel, feedbackPaths, feedbackStatusLabel,
  REVIEW_STATES, type FeedbackAdminSummary, type FeedbackCategory, type FeedbackDetail, type FeedbackStatus, type FeedbackSummary, type ReviewState,
} from './feedback.ts'
import { VERDICT_LABELS } from './feedbackCuration.ts'
import { useFeedbackShell } from './FeedbackDialog.tsx'
import { FeedbackOverview } from './FeedbackOverview.tsx'
import { FeedbackReviewPanel } from './FeedbackReview.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import { formatDateTime } from './dateTime.ts'
import { keepFocusInSection, rememberFocus } from './focusRestore.ts'
import { useDiscardConfirmation } from './DiscardChangesDialog.tsx'

/** One list, read a page at a time, newest first; `reload` starts again from the newest. */
function useFeedbackList(path: (before: string | null) => string) {
  const [items, setItems] = useState<FeedbackSummary[] | null>(null)
  const [next, setNext] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [pending, setPending] = useState(false)
  const failedCursor = useRef<string | null>(null)
  const active = useRef<AbortController | null>(null)
  const load = useCallback(async (before: string | null) => {
    // A fresh first page supersedes a pending read, including a manual "Show older".
    // An append must never race a refresh or a second press on the same cursor.
    if (active.current && before !== null) return
    active.current?.abort()
    const controller = new AbortController()
    active.current = controller
    setPending(true)
    setError(null)
    try {
      const page = decodeFeedbackPage(await api<unknown>(path(before), { signal: controller.signal }))
      if (controller.signal.aborted) return
      if (before !== null && before === page.nextBefore)
        throw new Error('The feedback list did not advance. Refresh to load the latest feedback.')
      setItems((current) => before === null ? [...page.items] : [...(current ?? []), ...page.items])
      setNext(page.nextBefore)
    } catch (failure) {
      if (controller.signal.aborted) return
      failedCursor.current = before
      setError(failureText(failure, 'Feedback could not be read.'))
    } finally {
      if (active.current === controller) { active.current = null; setPending(false) }
    }
  }, [path])
  const reload = useCallback(() => void load(null), [load])
  useEffect(() => {
    setItems(null)
    setNext(null)
    reload()
    return () => { active.current?.abort(); active.current = null }
  }, [reload])
  // The last page takes "Show older" away: focus then goes to the first row that page added.
  const more = () => {
    if (!next || active.current) return
    const section = document.activeElement?.closest('section'), shown = items?.length ?? 0
    const restoreFocus = rememberFocus(() => section?.querySelectorAll<HTMLElement>('.feedback-row, [data-feedback-open]')[shown])
    void load(next).finally(restoreFocus)
  }
  return { items, next, error, pending, more, reload, retry: keepFocusInSection(() => load(failedCursor.current)) }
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

/** Account → Feedback: what this account sent and where each stands. */
export function MyFeedbackPanel() {
  const shell = useFeedbackShell()
  const list = useFeedbackList(feedbackPaths.own)
  const [selected, setSelected] = useState<string | null>(null)
  const { detail, error } = useFeedbackDetail(selected)
  // What this page just sent belongs at the top of the list it is showing.
  const sent = shell?.sent ?? 0
  const shownSent = useRef(sent)
  const { reload } = list
  useEffect(() => {
    if (shownSent.current === sent) return
    shownSent.current = sent
    reload()
  }, [reload, sent])
  return <section aria-labelledby="my-feedback-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader title="Your feedback" titleId="my-feedback-title"
      description="Track your reports and suggestions, newest first."
      actions={<>{shell && <button className="primary-button" onClick={shell.open} type="button">Send feedback</button>}
        <button onClick={list.reload} type="button">Refresh</button></>} />
    {list.error && <div className="error" role="alert"><span>{list.error}</span><button onClick={list.retry} type="button">Retry</button></div>}
    {list.items === null && !list.error && <p className="muted" role="status">Loading…</p>}
    {list.items?.length === 0 && <p className="muted">No feedback sent yet. Choose Send feedback to report a problem or suggest a change.</p>}
    {list.items && list.items.length > 0 && <ul className="feedback-list">
      {list.items.map((item) => <li key={item.id}>
        <button aria-expanded={selected === item.id} className="feedback-row" onClick={() => setSelected(selected === item.id ? null : item.id)} type="button">
          <span><strong>{feedbackCategoryLabel(item.category)}</strong> · {formatDateTime(item.createdAt)}
            {item.screenshotCount > 0 && ` · ${item.screenshotCount} screenshot${item.screenshotCount === 1 ? '' : 's'}`}</span>
          <StatusChip status={item.status} />
          <small>{item.excerpt}</small>
        </button>
        {selected === item.id && <div className="feedback-detail">
          {error && <p className="error" role="alert">{error}</p>}
          {detail ? <FeedbackDetailBody detail={detail} /> : !error && <p className="muted">Loading…</p>}
        </div>}
      </li>)}
    </ul>}
    {list.next && <button disabled={list.pending} onClick={list.more} type="button">{list.pending ? 'Loading…' : 'Show older'}</button>}
  </section>
}

type Tab = ReviewState | 'overview'
const TABS: readonly { value: Tab; label: string }[] = [...REVIEW_STATES, { value: 'overview', label: 'Overview' }]
const SUMMARY_POLL_MS = 30_000

/** Whether curation runs, and where the curated text goes: shown above every tab. */
function CurationState({ summary }: { summary: FeedbackAdminSummary }) {
  const { curation } = summary
  if (!curation.configured) return <p className="feedback-curation-state warning" role="note">
    {curation.reason || 'Curation not configured.'} You can still review submissions, mark them ready or decline them.</p>
  return <p className={`feedback-curation-state${curation.paused ? ' warning' : ''}`} role="note">
    {curation.paused ? <><strong>Curation paused.</strong> {curation.reason}</>
      : <>Curated by <strong>{curation.provider?.name}</strong> ({curation.provider?.model}).</>}
    {curation.provider?.leavesNetwork && <> This provider is outside your network: feedback text and screenshots are sent to it.</>}
    {summary.failedJobs > 0 && <> {summary.failedJobs} curation job{summary.failedJobs === 1 ? '' : 's'} failed. Open a submission to retry its job; Refresh overview retries a topic’s rewrite.</>}
  </p>
}

/** Settings → Feedback: a tab per review state and the overview; one submission's review below. */
export function FeedbackAdmin() {
  const shell = useFeedbackShell()
  const [tab, setTab] = useState<Tab>('awaiting_review')
  const [category, setCategory] = useState<FeedbackCategory | null>(null)
  const [selected, setSelected] = useState<string | null>(null)
  const [summary, setSummary] = useState<FeedbackAdminSummary | null>(null)
  const [generation, setGeneration] = useState(0)
  // The link that opened the review, in the list or on an overview card: Close returns to it.
  const opener = useRef<HTMLElement | null>(null)
  // Opening another submission or closing this one replaces the review panel: typed text there is asked about first.
  const reviewUnsaved = useRef(false)
  const setReviewUnsaved = useCallback((unsaved: boolean) => { reviewUnsaved.current = unsaved }, [])
  const { confirmDiscard, dialog: discardDialog } = useDiscardConfirmation()
  const leaveReview = (proceed: () => void) => confirmDiscard(reviewUnsaved.current, proceed)
  const open = (id: string) => {
    if (id === selected) return
    const from = document.activeElement instanceof HTMLElement ? document.activeElement : null
    leaveReview(() => {
      opener.current = from
      setSelected(id)
    })
  }
  const baseId = useId()
  const categoryId = useId()
  const loadSummary = useCallback(async (signal?: AbortSignal) => {
    try {
      const next = decodeFeedbackAdminSummary(await api<unknown>(feedbackPaths.summary, signal ? { signal } : {}))
      if (!signal?.aborted) setSummary(next)
    } catch { /* The counts are advisory; the next poll reads them again. */ }
  }, [])
  useEffect(() => {
    const controller = new AbortController()
    pollWhileVisible(() => loadSummary(controller.signal), () => SUMMARY_POLL_MS, controller.signal)
    return () => controller.abort()
  }, [loadSummary])
  // The counts and badge after any change; a change in the review panel also rereads the list or overview behind it.
  const counted = useCallback(() => {
    void loadSummary()
    shell?.refreshNewCount()
  }, [loadSummary, shell])
  const changed = useCallback(() => {
    counted()
    setGeneration((value) => value + 1)
  }, [counted])
  const count = (value: Tab): number | null => summary === null ? null : value === 'awaiting_review' ? summary.awaitingReview
    : value === 'in_discussion' ? summary.inDiscussion : value === 'ready' ? summary.ready : value === 'declined' ? summary.declined : summary.topics
  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const index = TABS.findIndex((item) => item.value === tab)
    const next = event.key === 'ArrowRight' ? (index + 1) % TABS.length : event.key === 'ArrowLeft' ? (index + TABS.length - 1) % TABS.length
      : event.key === 'Home' ? 0 : event.key === 'End' ? TABS.length - 1 : null
    if (next === null) return
    event.preventDefault()
    setTab(TABS[next]!.value)
    document.getElementById(`${baseId}-${TABS[next]!.value}`)?.focus()
  }
  return <>
    <section aria-labelledby="feedback-admin-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader title="Review submissions" titleId="feedback-admin-title"
        description="Open a submission to review it. Mark it ready for the overview or decline it. Submitters see only its status."
        actions={<button onClick={changed} type="button">Refresh</button>} />
      {summary && <CurationState summary={summary} />}
      <div aria-label="Feedback by review state" className="dialog-tabs feedback-tabs" onKeyDown={onKeyDown} role="tablist">
        {TABS.map((item) => {
          const value = count(item.value)
          return <button aria-controls={`${baseId}-panel`} aria-selected={tab === item.value} id={`${baseId}-${item.value}`} key={item.value}
            onClick={() => setTab(item.value)} role="tab" tabIndex={tab === item.value ? 0 : -1} type="button">
            {item.label}
            {item.value === 'awaiting_review' && value !== null && value > 0
              ? <CountBadge count={value} label={`${value} awaiting review`} />
              : item.value !== 'awaiting_review' && value !== null && <span className="feedback-tab-count"> ({value})</span>}
          </button>
        })}
      </div>
      <div aria-labelledby={`${baseId}-${tab}`} id={`${baseId}-panel`} role="tabpanel">
        {tab === 'overview'
          ? <FeedbackOverview configured={summary?.curation.configured ?? false} onChanged={counted} onOpen={open} revision={generation} />
          : <ReviewList category={category} categoryId={categoryId} key={`${tab}:${generation}`} onCategory={setCategory} onOpen={open}
            selected={selected} state={tab} />}
      </div>
    </section>
    {selected && <FeedbackReviewPanel configured={summary?.curation.configured ?? false} id={selected} key={selected}
      notConfiguredReason={summary?.curation.reason ?? null} onChanged={changed} onOpen={(id) => leaveReview(() => setSelected(id))}
      onUnsaved={setReviewUnsaved}
      onClose={() => leaveReview(() => {
        // Back to the link that opened it; a list or overview drawn again since has a new link for the same submission.
        const opened = selected
        setSelected(null)
        requestAnimationFrame(() => (opener.current?.isConnected ? opener.current
          : document.querySelector<HTMLElement>(`[data-feedback-open="${CSS.escape(opened)}"]`))?.focus())
      })} />}
    {discardDialog}
  </>
}

const JOB_STATE_LABELS: Readonly<Record<string, string>> = { pending: 'queued', running: 'working', failed: 'failed' }

function ReviewList({ state, category, categoryId, selected, onCategory, onOpen }: {
  state: ReviewState
  category: FeedbackCategory | null
  categoryId: string
  selected: string | null
  onCategory: (category: FeedbackCategory | null) => void
  onOpen: (id: string) => void
}) {
  const path = useCallback((before: string | null) => feedbackPaths.all({ category, state }, before), [category, state])
  const list = useFeedbackList(path)
  return <>
    {(category !== null || (list.items?.length ?? 0) > 0) && <div className="feedback-filters">
      <div><label htmlFor={categoryId}>Category</label>
        <select id={categoryId} onChange={(event) => onCategory((event.target.value || null) as FeedbackCategory | null)} value={category ?? ''}>
          <option value="">All categories</option>
          {FEEDBACK_CATEGORIES.map((item) => <option key={item.value} value={item.value}>{item.label}</option>)}
        </select></div>
    </div>}
    {list.error && <div className="error" role="alert"><span>{list.error}</span><button onClick={list.retry} type="button">Retry</button></div>}
    {list.items === null && !list.error && <p className="muted">Loading…</p>}
    {list.items?.length === 0 && <p className="muted" role="status">{category
      ? 'No feedback in this category. Choose All categories to see the rest of this tab.'
      : 'No feedback in this tab yet.'}</p>}
    {list.items && list.items.length > 0 && <table className="devices-table feedback-table">
      <thead><tr><th scope="col">Sent</th><th scope="col">From</th><th scope="col">Category</th><th scope="col">Feedback</th><th scope="col">Curator</th></tr></thead>
      <tbody>{list.items.map((item) => <tr aria-selected={selected === item.id} key={item.id}>
        <td data-label="Sent">{formatDateTime(item.createdAt)}</td>
        <td data-label="From">{item.submitter?.displayName ?? '—'}</td>
        <td data-label="Category">{feedbackCategoryLabel(item.category)}</td>
        <td data-label="Feedback"><button className="link-button" data-feedback-open={item.id} onClick={() => onOpen(item.id)} type="button">{item.curation?.summary ?? item.excerpt ?? '(empty)'}</button>
          {item.screenshotCount > 0 && <small> · {item.screenshotCount} screenshot{item.screenshotCount === 1 ? '' : 's'}</small>}</td>
        <td data-label="Curator">{item.curation?.verdict && <span className={`status-chip feedback-verdict-${item.curation.verdict}`}>{VERDICT_LABELS[item.curation.verdict] ?? item.curation.verdict}</span>}
          {item.curation?.jobState && <small> {item.curation.jobKind} {JOB_STATE_LABELS[item.curation.jobState] ?? item.curation.jobState}</small>}</td>
      </tr>)}</tbody>
    </table>}
    {list.next && <button disabled={list.pending} onClick={list.more} type="button">{list.pending ? 'Loading…' : 'Show older'}</button>}
  </>
}
