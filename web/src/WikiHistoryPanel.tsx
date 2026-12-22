// Memory status → Recent Wiki changes: the agent's page writes, newest first, each with the version it replaced. A change
// opens as a line diff and can be undone by restoring the version from before it (owner only; server: MemoryWikiHistoryEndpoints).
import { useCallback, useEffect, useRef, useState } from 'react'
import { ConfirmButton } from './AppPrimitives.tsx'
import { ApiError } from './appApi.ts'
import { formatDateTime } from './dateTime.ts'
import { catchDroppedFocus, focusableByScript, rememberFocus, useFocusAfter } from './focusRestore.ts'
import { relativeWhen } from './memoryStatus.ts'
import {
  authorityLabels, decodeWikiDreamChanges, decodeWikiHistoryDetail, decodeWikiHistoryList, describeRestore, diffHunks, diffLines, diffRuns, restoredWikiPage, restoreFailureText,
  wikiCauseLabels, wikiChangeLabels, wikiDreamChangesPath, wikiHistoryDetailPath, wikiHistoryPath, wikiHistoryRestorePath,
  type WikiDreamChange, type WikiHistoryDetail, type WikiHistoryEntry,
} from './wikiHistory.ts'

type Request = <T,>(path: string, init?: RequestInit) => Promise<T>

const PAGE_SIZE = 20

/** Fetch page-specific history only after the reader requests it. */
export function PageHistory({ agentId, pageId, request, refresh }: {
  agentId: string; pageId: string; request: Request; refresh: () => void
}) {
  const [opened, setOpened] = useState(false)
  const [revision, setRevision] = useState(0)
  return <details className="wiki-page-history" onToggle={event => { if (event.currentTarget.open) setOpened(true) }}>
    <summary>Page history</summary>
    {revision > 0 && <p role="status">Restored a previous version. The article above still shows the earlier copy.{' '}
      <button type="button" onClick={refresh}>Load restored page</button></p>}
    {opened && <RecentWikiChanges agentId={agentId} pageId={pageId} request={request} revision={revision}
      onRestored={() => setRevision(value => value + 1)} />}
  </details>
}

export function RecentWikiChanges({ agentId, pageId, request, revision, openPage, onRestored }: {
  pageId?: string
  agentId: string
  request: Request
  /** Bumped by Memory status's Refresh. */
  revision: number
  openPage?: (path: string) => void
  onRestored: () => void
}) {
  const [entries, setEntries] = useState<WikiHistoryEntry[] | null>(null)
  const [cursor, setCursor] = useState<string | null>(null)
  const [retention, setRetention] = useState<{ days: number; withdrawn: number } | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [loading, setLoading] = useState(false)
  const [loadingMore, setLoadingMore] = useState(false)
  const [open, setOpen] = useState<string | null>(null)
  const [reloads, setReloads] = useState(0)
  // The Dream notes behind change-review writes, by request id: what was noted and on whose authority.
  const [notes, setNotes] = useState<Map<string, WikiDreamChange> | null>(null)
  const [notesError, setNotesError] = useState<string | null>(null)
  const append = useRef<AbortController | null>(null)
  const list = useRef<HTMLUListElement>(null)

  useEffect(() => {
    const controller = new AbortController()
    setNotesError(null)
    request<unknown>(wikiDreamChangesPath(agentId), { signal: controller.signal })
      .then((value) => { if (!controller.signal.aborted) setNotes(new Map(decodeWikiDreamChanges(value).map((change) => [change.id, change]))) })
      .catch((reason: unknown) => {
        if (!controller.signal.aborted && (reason as Error).name !== 'AbortError')
          setNotesError(reason instanceof Error ? reason.message : 'The Dream notes could not be read.')
      })
    return () => controller.abort()
  }, [agentId, request, revision, reloads])

  useEffect(() => {
    const controller = new AbortController()
    setLoading(true)
    setLoadingMore(false)
    setError(null)
    request<unknown>(wikiHistoryPath(agentId, { limit: PAGE_SIZE, ...(pageId && { pageId }) }), { signal: controller.signal })
      .then((value) => {
        if (controller.signal.aborted) return
        const list = decodeWikiHistoryList(value, pageId)
        setEntries(list.entries); setCursor(list.nextCursor)
        setRetention({ days: list.retentionDays, withdrawn: list.withdrawnRetentionDays })
      })
      .catch((reason: unknown) => {
        if (!controller.signal.aborted && (reason as Error).name !== 'AbortError')
          setError(reason instanceof Error ? reason.message : 'The Wiki history could not be read.')
      })
      .finally(() => { if (!controller.signal.aborted) setLoading(false) })
    return () => {
      controller.abort()
      append.current?.abort()
      append.current = null
    }
  }, [agentId, pageId, request, revision, reloads])

  const focusAfterRead = useFocusAfter(loading)
  async function more() {
    if (!cursor || loading || append.current) return
    // The button goes with the last page: focus then goes to the first change it added.
    const shown = entries?.length ?? 0
    const restoreFocus = rememberFocus(() => focusableByScript((list.current?.children[shown] ?? null) as HTMLElement | null), { preventScroll: true })
    const controller = new AbortController()
    append.current = controller
    setLoadingMore(true)
    setError(null)
    try {
      const path = wikiHistoryPath(agentId, { limit: PAGE_SIZE, cursor, ...(pageId && { pageId }) })
      const page = decodeWikiHistoryList(await request<unknown>(path, { signal: controller.signal }), pageId)
      if (controller.signal.aborted) return
      if (page.nextCursor === cursor) throw new Error('The Wiki history did not advance. Refresh the history to try again.')
      setEntries(current => [...(current ?? []), ...page.entries]); setCursor(page.nextCursor)
    } catch (reason) {
      if (!controller.signal.aborted) setError(reason instanceof Error ? reason.message : 'More changes could not be read.')
    } finally {
      if (append.current === controller) { append.current = null; setLoadingMore(false); restoreFocus() }
    }
  }

  const restored = useCallback(() => { setOpen(null); onRestored() }, [onRestored])
  const refresh = <button disabled={loading} type="button" onClick={() => { focusAfterRead(); setReloads(value => value + 1) }}>Refresh history</button>

  if (error && !entries) return <p className="error" role="alert">Recent Wiki changes could not be read: {error} {refresh}</p>
  if (!entries) return <p className="muted" role="status">Loading recent Wiki changes…</p>
  return <>
    {retention && <p className="muted">Every change keeps the version it replaced for {retention.days} days; a version that may hold something
      asked to be forgotten is kept {retention.withdrawn} days after the forget, then removed.</p>}
    {entries.length === 0
      ? <p className="muted">No Wiki changes are recorded yet.</p>
      : <ul aria-label="Recent Wiki changes" className="memory-request-list wiki-history-list" ref={list}>
        {entries.map((entry) => <li key={entry.id} onClick={catchDroppedFocus}>
          <div>
            <span className={`status-chip ${entry.change === 'deleted' ? 'unavailable' : entry.change === 'created' ? 'reachable' : 'checking'}`}>{wikiChangeLabels[entry.change]}</span>
            {openPage ? <button className="memory-conversation-link" onClick={() => openPage(entry.path)} title="Open this page" type="button">{entry.path}</button>
              : <span>{entry.title}</span>}
            <small>{wikiCauseLabels[entry.cause]}</small>
            <time dateTime={entry.changedAt} title={formatDateTime(entry.changedAt)}>{relativeWhen(entry.changedAt, Date.now())}</time>
            {entry.withdrawnAt && <small className="memory-wait-problem" title={`Removed from the history by ${formatDateTime(entry.keptUntil)}`}>holds withdrawn knowledge</small>}
            <button aria-expanded={open === entry.id} onClick={() => setOpen(open === entry.id ? null : entry.id)} type="button">
              {open === entry.id ? 'Hide change' : 'View change'}
            </button>
          </div>
          {entry.requestIds.map((id) => notes?.get(id)).filter((note) => note !== undefined).slice(0, 1).map((note) =>
            <p className="muted wiki-history-note" key={note.id}>
              Dream note{note.authority ? ` (${authorityLabels[note.authority]})` : ''}: {note.snippet}{note.truncated ? '…' : ''}
            </p>)}
          {open === entry.id && <WikiChangeDetail agentId={agentId} entry={entry} onRestored={restored} request={request} />}
        </li>)}
      </ul>}
    {error && <p className="error" role="alert">{error} {refresh}</p>}
    {notesError && <p className="muted" role="status">The Dream notes behind change reviews could not be read: {notesError}</p>}
    {cursor && <div><button disabled={loading || loadingMore} onClick={() => void more()} type="button">{loadingMore ? 'Loading…' : 'Show older changes'}</button></div>}
  </>
}

function WikiChangeDetail({ agentId, entry, request, onRestored }: {
  agentId: string
  entry: WikiHistoryEntry
  request: Request
  onRestored: () => void
}) {
  const [attempt, setAttempt] = useState(0)
  const [detail, setDetail] = useState<WikiHistoryDetail | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [restoring, setRestoring] = useState(false)
  const [notice, setNotice] = useState<string | null>(null)
  useEffect(() => {
    const controller = new AbortController()
    setError(null)
    request<unknown>(wikiHistoryDetailPath(agentId, entry.id), { signal: controller.signal })
      .then((value) => {
        if (controller.signal.aborted) return
        const result = decodeWikiHistoryDetail(value)
        if (result.entry.id !== entry.id || result.entry.pageId !== entry.pageId)
          throw new Error('The Wiki returned a different change. Refresh the history.')
        setDetail(result)
      })
      .catch((reason: unknown) => {
        if (!controller.signal.aborted && (reason as Error).name !== 'AbortError')
          setError(reason instanceof Error ? reason.message : 'This change could not be read.')
      })
    return () => controller.abort()
  }, [agentId, entry.id, entry.pageId, request, attempt])

  async function restore(current: WikiHistoryDetail) {
    setRestoring(true); setError(null); setNotice(null)
    try {
      const result = await request<unknown>(wikiHistoryRestorePath(agentId, entry.id), {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ expectedRevision: current.currentRevision, confirmWithdrawn: current.entry.withdrawnAt !== null }),
      })
      if (restoredWikiPage(result, entry.pageId)) onRestored()
      else setNotice('The page already holds this version; nothing was written.')
    } catch (reason) {
      setError(reason instanceof ApiError ? restoreFailureText(reason.code, reason.message)
        : reason instanceof Error ? reason.message : 'The version could not be restored.')
    } finally {
      setRestoring(false)
    }
  }

  if (error && !detail) return <p className="error" role="alert">{error}{' '}
    <button type="button" onClick={() => setAttempt(value => value + 1)}>Retry change</button></p>
  if (!detail) return <p className="muted" role="status">Loading the change…</p>
  const before = detail.markdown ?? ''
  const after = detail.afterMarkdown ?? ''
  const unknownAfter = detail.after === 'unavailable'
  const hunks = unknownAfter ? [] : diffHunks(diffLines(before, after))
  return <div className="wiki-history-detail">
    <p className="muted">{entry.change === 'created' ? 'The page as it was created.'
      : detail.after === 'deleted' ? 'The page as it was when it was deleted.'
      : unknownAfter ? 'The version after this change is no longer kept; the version before it is shown.'
      : detail.after === 'page' ? 'The version before this change against the page now.' : 'The version before this change against the version it wrote.'}
      {detail.afterTitle !== null && entry.change !== 'created' && detail.afterTitle !== entry.title ? ` Title: “${entry.title}” → “${detail.afterTitle}”.` : ''}</p>
    {unknownAfter
      ? <pre tabIndex={0} aria-label="Version before this change" className="wiki-diff">{before}</pre>
      : <pre tabIndex={0} aria-label="Line changes" className="wiki-diff">{hunks.map((hunk, index) => hunk.kind === 'skipped'
        ? <span className="wiki-diff-skipped" key={index}>{`… ${hunk.count.toLocaleString()} unchanged line${hunk.count === 1 ? '' : 's'}`}</span>
        : diffRuns(hunk.lines).map((run, runIndex) => <span className={`wiki-diff-${run.kind}`} key={`${index}-${runIndex}`}>{run.text}</span>))}</pre>}
    {detail.markdown !== null && <div>
      <ConfirmButton confirmLabel={`Confirm restoring ${entry.path}`} disabled={restoring} message={() => describeRestore(detail)}
        onConfirm={() => void restore(detail)} title="Write the version from before this change back as the page's newest version">
        {restoring ? 'Restoring…' : detail.currentRevision === null ? 'Restore deleted page' : 'Restore this version'}
      </ConfirmButton>
    </div>}
    {error && <p className="error" role="alert">{error}</p>}
    {notice && <p role="status">{notice}</p>}
  </div>
}
