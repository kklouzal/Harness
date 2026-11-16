// Memory status → Recent Wiki changes: the agent's page writes, newest first, each with the version it replaced. A change
// opens as a line diff and can be undone by restoring the version from before it (owner only; server: MemoryWikiHistoryEndpoints).
import { useCallback, useEffect, useRef, useState } from 'react'
import { ConfirmButton } from './AppPrimitives.tsx'
import { ApiError } from './appApi.ts'
import { formatDateTime } from './dateTime.ts'
import { relativeWhen } from './memoryStatus.ts'
import {
  authorityLabels, decodeWikiDreamChanges, decodeWikiHistoryDetail, decodeWikiHistoryList, describeRestore, diffHunks, diffLines, restoreFailureText,
  wikiCauseLabels, wikiChangeLabels, wikiDreamChangesPath, wikiHistoryDetailPath, wikiHistoryPath, wikiHistoryRestorePath,
  type WikiDreamChange, type WikiHistoryDetail, type WikiHistoryEntry,
} from './wikiHistory.ts'

type Request = <T,>(path: string, init?: RequestInit) => Promise<T>

const PAGE_SIZE = 20

export function RecentWikiChanges({ agentId, request, revision, openPage, onRestored }: {
  agentId: string
  request: Request
  /** Bumped by Memory status's Refresh. */
  revision: number
  openPage: (path: string) => void
  onRestored: () => void
}) {
  const [entries, setEntries] = useState<WikiHistoryEntry[] | null>(null)
  const [cursor, setCursor] = useState<string | null>(null)
  const [retention, setRetention] = useState<{ days: number; withdrawn: number } | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [loadingMore, setLoadingMore] = useState(false)
  const [open, setOpen] = useState<string | null>(null)
  const [reloads, setReloads] = useState(0)
  // The Dream notes behind change-review writes, by request id: what was noted and on whose authority.
  const [notes, setNotes] = useState<Map<string, WikiDreamChange> | null>(null)
  const [notesError, setNotesError] = useState<string | null>(null)
  const generation = useRef(0)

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
    const mine = ++generation.current
    setError(null)
    request<unknown>(wikiHistoryPath(agentId, { limit: PAGE_SIZE }), { signal: controller.signal })
      .then((value) => {
        if (controller.signal.aborted || generation.current !== mine) return
        const list = decodeWikiHistoryList(value)
        setEntries(list.entries); setCursor(list.nextCursor)
        setRetention({ days: list.retentionDays, withdrawn: list.withdrawnRetentionDays })
      })
      .catch((reason: unknown) => {
        if (!controller.signal.aborted && (reason as Error).name !== 'AbortError')
          setError(reason instanceof Error ? reason.message : 'The Wiki history could not be read.')
      })
    return () => controller.abort()
  }, [agentId, request, revision, reloads])

  async function more() {
    if (!cursor || loadingMore) return
    const mine = generation.current
    setLoadingMore(true)
    try {
      const list = decodeWikiHistoryList(await request<unknown>(wikiHistoryPath(agentId, { limit: PAGE_SIZE, cursor })))
      if (generation.current !== mine) return
      setEntries((current) => [...(current ?? []), ...list.entries]); setCursor(list.nextCursor)
    } catch (reason) {
      if (generation.current === mine) setError(reason instanceof Error ? reason.message : 'More changes could not be read.')
    } finally {
      setLoadingMore(false)
    }
  }

  const restored = useCallback(() => { setOpen(null); setReloads((value) => value + 1); onRestored() }, [onRestored])

  if (error && !entries) return <p className="error" role="alert">Recent Wiki changes could not be read: {error}</p>
  if (!entries) return <p className="muted" role="status">Loading recent Wiki changes…</p>
  return <>
    {retention && <p className="muted">Every change keeps the version it replaced for {retention.days} days; a version that may hold something
      asked to be forgotten is kept {retention.withdrawn} days after the forget, then removed.</p>}
    {entries.length === 0
      ? <p className="muted">No Wiki changes are recorded yet.</p>
      : <ul aria-label="Recent Wiki changes" className="memory-request-list wiki-history-list">
        {entries.map((entry) => <li key={entry.id}>
          <div>
            <span className={`status-chip ${entry.change === 'deleted' ? 'unavailable' : entry.change === 'created' ? 'reachable' : 'checking'}`}>{wikiChangeLabels[entry.change]}</span>
            <button className="memory-conversation-link" onClick={() => openPage(entry.path)} title="Open this page" type="button">{entry.path}</button>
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
    {error && <p className="error" role="alert">{error}</p>}
    {notesError && <p className="muted" role="status">The Dream notes behind change reviews could not be read: {notesError}</p>}
    {cursor && <div><button disabled={loadingMore} onClick={() => void more()} type="button">{loadingMore ? 'Loading…' : 'Show older changes'}</button></div>}
  </>
}

function WikiChangeDetail({ agentId, entry, request, onRestored }: {
  agentId: string
  entry: WikiHistoryEntry
  request: Request
  onRestored: () => void
}) {
  const [detail, setDetail] = useState<WikiHistoryDetail | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [restoring, setRestoring] = useState(false)
  const [notice, setNotice] = useState<string | null>(null)
  useEffect(() => {
    const controller = new AbortController()
    request<unknown>(wikiHistoryDetailPath(agentId, entry.id), { signal: controller.signal })
      .then((value) => { if (!controller.signal.aborted) setDetail(decodeWikiHistoryDetail(value)) })
      .catch((reason: unknown) => {
        if (!controller.signal.aborted && (reason as Error).name !== 'AbortError')
          setError(reason instanceof Error ? reason.message : 'This change could not be read.')
      })
    return () => controller.abort()
  }, [agentId, entry.id, request])

  async function restore(current: WikiHistoryDetail) {
    setRestoring(true); setError(null); setNotice(null)
    try {
      const result = await request<unknown>(wikiHistoryRestorePath(agentId, entry.id), {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ expectedRevision: current.currentRevision, confirmWithdrawn: current.entry.withdrawnAt !== null }),
      })
      const changed = typeof result === 'object' && result !== null && (result as { restored?: unknown }).restored === true
      if (changed) onRestored()
      else setNotice('The page already holds this version; nothing was written.')
    } catch (reason) {
      setError(reason instanceof ApiError ? restoreFailureText(reason.code, reason.message)
        : reason instanceof Error ? reason.message : 'The version could not be restored.')
    } finally {
      setRestoring(false)
    }
  }

  if (error && !detail) return <p className="error" role="alert">{error}</p>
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
      ? <pre className="wiki-diff">{before}</pre>
      : <pre aria-label="Line changes" className="wiki-diff">{hunks.map((hunk, index) => hunk.kind === 'skipped'
        ? <span className="wiki-diff-skipped" key={index}>{`… ${hunk.count.toLocaleString()} unchanged line${hunk.count === 1 ? '' : 's'}`}</span>
        : hunk.lines.map((line, lineIndex) => <span className={`wiki-diff-${line.kind}`} key={`${index}-${lineIndex}`}>
          {`${line.kind === 'removed' ? '− ' : line.kind === 'added' ? '+ ' : '  '}${line.text}`}</span>))}</pre>}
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
