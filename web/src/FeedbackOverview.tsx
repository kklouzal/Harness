// The Feedback overview for Administrators (docs/design/feedback.md section 7): every ready submission folded into topics by
// the curator, with what each submission contributed and the Administrators' directions verbatim. Sort and filter to pick
// what to build; a topic's decision (Planned, Done, Declined) reaches every ready submission in it; merge and split topics.
import { useCallback, useEffect, useId, useMemo, useRef, useState } from 'react'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import { ConfirmButton, FormStatus, type FormStatusValue } from './AppPrimitives.tsx'
import { TOPIC_STATUSES, topicStatusLabel, type TopicStatus, feedbackPaths } from './feedback.ts'
import {
  arrangeTopics, decodeTopics, isWebLink, sourceLabel, topicAreas, type FeedbackTopic, type TopicFilter, type TopicSort,
} from './feedbackCuration.ts'
import { formatDateTime } from './dateTime.ts'
import { rememberFocus } from './focusRestore.ts'

const CATEGORY_LABELS: Readonly<Record<string, string>> = { bug: 'Bug', enhancement: 'Enhancement', other: 'Other', mixed: 'Mixed' }
const priorityBand = (priority: number): string => priority >= 60 ? 'High' : priority >= 30 ? 'Medium' : 'Low'

function TopicCard({ topic, others, busy, onOpen, onAct }: {
  topic: FeedbackTopic
  others: readonly FeedbackTopic[]
  busy: boolean
  onOpen: (feedbackId: string) => void
  onAct: (path: string, body: object, method: string, done: string) => Promise<boolean>
}) {
  const [status, setStatus] = useState<TopicStatus>(topic.status)
  const [mergeFrom, setMergeFrom] = useState('')
  const [split, setSplit] = useState<ReadonlySet<string>>(new Set())
  const ids = { status: useId(), merge: useId(), title: useId() }
  const member = (feedbackId: string) => topic.members.find((item) => item.feedbackId === feedbackId)
  const content = topic.content
  return <article aria-labelledby={ids.title} className="feedback-topic-card" data-topic={topic.id}>
    <header>
      <h4 id={ids.title}>{content.title}</h4>
      <span className={`status-chip feedback-topic-${topic.status}`}>{topicStatusLabel(topic.status)}</span>
      {topic.stale && <span className="status-chip">Being rewritten</span>}
    </header>
    <p className="feedback-analysis-facts">
      <span>Priority {topic.priority} ({priorityBand(topic.priority)})</span>
      <span>{topic.reports} report{topic.reports === 1 ? '' : 's'}</span>
      {topic.firstReport && <span>{formatDateTime(topic.firstReport)}{topic.lastReport !== topic.firstReport && topic.lastReport ? ` – ${formatDateTime(topic.lastReport)}` : ''}</span>}
      <span>{CATEGORY_LABELS[content.category] ?? content.category}</span>
      {content.areas.length > 0 && <span>{content.areas.join(', ')}</span>}
      <span>Size {content.size}</span>
      {content.severity !== 'none' && <span>Severity {content.severity}</span>}
      <span>Impact {content.impact}</span>
    </p>
    <p className="feedback-pre">{content.description}</p>
    <h5>Findings</h5>
    <ul className="feedback-findings">
      {content.findings.map((finding, index) => <li key={index}>
        <p className="feedback-pre">{finding.text}</p>
        <small>From {finding.feedbackIds.map((feedbackId, at) => <span key={feedbackId}>{at > 0 && ', '}
          <button className="link-button" onClick={() => onOpen(feedbackId)} type="button">
            {member(feedbackId)?.submitter ?? 'a submission no longer here'} ({feedbackId.slice(0, 8)})</button></span>)}</small>
        {finding.sources.length > 0 && <ul className="feedback-sources">{finding.sources.map((source, at) =>
          <li key={at}><code>{sourceLabel(source)}</code>{source.note && ` · ${source.note}`}</li>)}</ul>}
        {finding.links.length > 0 && <ul className="feedback-sources">{finding.links.map((link, at) => <li key={at}>{isWebLink(link.url)
          ? <a href={link.url} rel="noreferrer noopener" target="_blank">{link.title || link.url}</a> : <span>{link.title || link.url}</span>}</li>)}</ul>}
      </li>)}
    </ul>
    <h5>Administrator direction</h5>
    <ul className="feedback-directions">
      {topic.members.filter((item) => item.direction).map((item) => <li key={item.feedbackId}>
        <blockquote>{item.direction}</blockquote><small>for {item.submitter}'s submission ({item.feedbackId.slice(0, 8)})</small>
      </li>)}
    </ul>
    <h5>Submissions</h5>
    <ul className="feedback-topic-members">
      {topic.members.map((item) => <li key={item.feedbackId}>
        <label><input checked={split.has(item.feedbackId)} disabled={busy || topic.members.length < 2}
          onChange={(event) => setSplit((current) => { const next = new Set(current); if (event.target.checked) next.add(item.feedbackId); else next.delete(item.feedbackId); return next })}
          type="checkbox" /><span className="visually-hidden">Select {item.submitter}'s submission for splitting</span></label>
        <button className="link-button" data-feedback-open={item.feedbackId} onClick={() => onOpen(item.feedbackId)} type="button">{item.excerpt || '(empty)'}</button>
        <small> · {item.submitter} · {formatDateTime(item.createdAt)}{item.screenshotCount > 0 && ` · ${item.screenshotCount} screenshot${item.screenshotCount === 1 ? '' : 's'}`}</small>
        {item.contribution && <small className="feedback-contribution">Adds: {item.contribution}</small>}
      </li>)}
    </ul>
    <div className="feedback-topic-actions">
      <form onSubmit={(event) => {
        event.preventDefault()
        void onAct(feedbackPaths.topicStatus(topic.id), { status, expectedRevision: topic.revision }, 'PUT',
          `“${content.title}” is ${topicStatusLabel(status)}; its submissions show it.`)
      }}>
        <label htmlFor={ids.status}>Decision</label>
        <select disabled={busy} id={ids.status} onChange={(event) => setStatus(event.target.value as TopicStatus)} value={status}>
          {TOPIC_STATUSES.map((item) => <option key={item.value} value={item.value}>{item.label}</option>)}
        </select>
        <button disabled={busy || status === topic.status} type="submit">Save decision</button>
      </form>
      {others.length > 0 && <div>
        <label htmlFor={ids.merge}>Merge another topic into this one</label>
        <select disabled={busy} id={ids.merge} onChange={(event) => setMergeFrom(event.target.value)} value={mergeFrom}>
          <option value="">Choose a topic</option>
          {others.map((other) => <option key={other.id} value={other.id}>{other.content.title}</option>)}
        </select>
        <ConfirmButton confirmLabel="Confirm merge" disabled={busy || mergeFrom === ''}
          message="Its submissions move into this topic, which the curator then rewrites; the other topic is retired with its history."
          onConfirm={() => void onAct(feedbackPaths.merge(topic.id), { topicIds: [mergeFrom] }, 'POST', 'Merged; the curator rewrites the topic.').then(saved => { if (saved) setMergeFrom('') })}>
          Merge</ConfirmButton>
      </div>}
      {topic.members.length > 1 && <button disabled={busy || split.size === 0 || split.size === topic.members.length}
        onClick={() => void onAct(feedbackPaths.split(topic.id), { feedbackIds: [...split] }, 'POST', 'Split off into a new topic; the curator rewrites both.')
          .then(saved => { if (saved) setSplit(new Set()) })} type="button">Split off selected ({split.size})</button>}
    </div>
  </article>
}

export function FeedbackOverview({ configured, revision, onOpen, onChanged }: {
  configured: boolean
  /** Advances on Refresh and on every change in the review panel: the topics are read again behind the chosen sort and filters. */
  revision: number
  onOpen: (feedbackId: string) => void
  onChanged: () => void
}) {
  const [topics, setTopics] = useState<FeedbackTopic[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [status, setStatus] = useState<FormStatusValue | null>(null)
  const [busy, setBusy] = useState(false)
  const [sort, setSort] = useState<TopicSort>('priority')
  const [filter, setFilter] = useState<TopicFilter>({ category: null, area: null, status: null })
  const ids = { sort: useId(), category: useId(), area: useId(), status: useId() }
  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      const next = decodeTopics(await api<unknown>(feedbackPaths.topics, signal ? { signal } : {}))
      if (!signal?.aborted) { setTopics(next); setError(null) }
    } catch (failure) {
      if (!signal?.aborted) setError(failureText(failure, 'The overview could not be read.'))
    }
  }, [])
  useEffect(() => {
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [load, revision])
  const shown = useMemo(() => topics ? arrangeTopics(topics, sort, filter) : [], [topics, sort, filter])
  const areas = useMemo(() => topics ? topicAreas(topics) : [], [topics])

  const overview = useRef<HTMLDivElement>(null)
  async function act(path: string, body: object, method: string, done: string) {
    if (busy) return false
    // A changed topic is drawn again as a new card, without the control that was used: focus then goes to that
    // topic's Decision field, or to Sort by when the topic is no longer shown.
    const topic = document.activeElement?.closest<HTMLElement>('[data-topic]')?.dataset.topic
    const restoreFocus = rememberFocus(() => (topic ? overview.current?.querySelector<HTMLElement>(`[data-topic="${CSS.escape(topic)}"] select`) : null)
      ?? overview.current?.querySelector<HTMLElement>('select'))
    setBusy(true)
    setStatus(null)
    try {
      await api<unknown>(path, jsonRequest(body, method))
      setStatus({ failed: false, text: done })
      onChanged()
      return true
    } catch (failure) {
      setStatus({ failed: true, text: failure instanceof ApiError && failure.status === 409 ? failure.message : failureText(failure, 'That did not work.') })
      return false
    } finally {
      await load()
      setBusy(false)
      restoreFocus()
    }
  }

  return <div className="feedback-overview" ref={overview}>
    <div className="feedback-filters">
      <div><label htmlFor={ids.sort}>Sort by</label>
        <select id={ids.sort} onChange={(event) => setSort(event.target.value as TopicSort)} value={sort}>
          <option value="priority">Priority</option><option value="reports">Reports</option><option value="recent">Latest report</option>
        </select></div>
      <div><label htmlFor={ids.category}>Category</label>
        <select id={ids.category} onChange={(event) => setFilter({ ...filter, category: event.target.value || null })} value={filter.category ?? ''}>
          <option value="">All categories</option>
          {Object.entries(CATEGORY_LABELS).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
        </select></div>
      <div><label htmlFor={ids.area}>Area</label>
        <select id={ids.area} onChange={(event) => setFilter({ ...filter, area: event.target.value || null })} value={filter.area ?? ''}>
          <option value="">All areas</option>
          {areas.map((area) => <option key={area} value={area}>{area}</option>)}
        </select></div>
      <div><label htmlFor={ids.status}>Decision</label>
        <select id={ids.status} onChange={(event) => setFilter({ ...filter, status: (event.target.value || null) as TopicStatus | null })} value={filter.status ?? ''}>
          <option value="">All decisions</option>
          {TOPIC_STATUSES.map((item) => <option key={item.value} value={item.value}>{item.label}</option>)}
        </select></div>
      {(filter.category || filter.area || filter.status) && <button type="button" onClick={() => {
        setFilter({ category: null, area: null, status: null })
        document.getElementById(ids.category)?.focus()
      }}>Clear filters</button>}
      <button disabled={busy || !configured} onClick={() => void act(feedbackPaths.refresh, {}, 'POST', 'The curator rewrites every topic in the background.')}
        title={configured ? 'Rewrite every topic from its submissions' : 'Curation not configured'} type="button">Refresh overview (rewrite all topics)</button>
    </div>
    <FormStatus status={status} />
    {error && <p className="error" role="alert">{error}</p>}
    {topics === null && !error && <p className="muted">Loading…</p>}
    {topics?.length === 0 && <p className="muted">Topics appear here when an Administrator marks feedback ready.</p>}
    {topics && topics.length > 0 && shown.length === 0 && <p className="muted" role="status">No topics match these filters. Clear filters to see all topics.</p>}
    <div className="feedback-topics">
      {shown.map((topic) => <TopicCard busy={busy} key={`${topic.id}:${topic.revision}`} onAct={act} onOpen={onOpen}
        others={(topics ?? []).filter((other) => other.id !== topic.id)} topic={topic} />)}
    </div>
  </div>
}
