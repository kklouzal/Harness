import { useEffect, useId, useLayoutEffect, useRef, useState } from 'react'
import { WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { decodeMemoryIndexStatus, memoryIndexFailureLabel, memoryIndexPath, retryMemoryIndexJobs, type MemoryIndexStatus } from './memoryIndex.ts'
import { formatDateTime } from './dateTime.ts'
import { keepingFocus, useFocusAfter } from './focusRestore.ts'
import { workspaceClasses } from './viewArchitecture.ts'

type Request = <T,>(path: string, init?: RequestInit) => Promise<T>

const attemptCount = (count: number, kind: string) => `${count.toLocaleString()} ${kind} attempt${count === 1 ? '' : 's'}`

/** The agent's conversation-index status and the recovery of sources that were set aside. `onSettled` runs after a
 * retry request settles, so the owner of the page's other status can re-read it. */
export function MemoryIndexPanel({ agentId, request, onSettled, openConversation }: {
  agentId: string; request: Request; onSettled?: () => void
  /** Shows a failure's conversation in Chat; without it the conversation is named only. */
  openConversation?: (conversationId: string) => void
}) {
  const [status, setStatus] = useState<{ agentId: string; value: MemoryIndexStatus } | null>(null)
  const [recoveryError, setRecoveryError] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [selected, setSelected] = useState<string[]>([])
  const [refresh, setRefresh] = useState(0)
  const [loading, setLoading] = useState(false)
  const [recovering, setRecovering] = useState(false)
  const generation = useRef(0)
  const currentAgent = useRef(agentId)
  useLayoutEffect(() => {
    currentAgent.current = agentId
    generation.current++
    setStatus(null)
    setSelected([])
    setRecoveryError(null)
    setError(null)
    setNotice(null)
  }, [agentId])
  useEffect(() => {
    const controller = new AbortController()
    const started = ++generation.current
    setLoading(true)
    setError(null)
    request<unknown>(memoryIndexPath(agentId), { signal: controller.signal })
      .then((value) => {
        if (controller.signal.aborted || started !== generation.current || currentAgent.current !== agentId) return
        const decoded = decodeMemoryIndexStatus(value)
        setStatus({ agentId, value: decoded })
        const available = new Set(decoded.failures.map((failure) => failure.sourceMessageId))
        setSelected((previous) => previous.filter((id) => available.has(id)))
      })
      .catch((reason) => {
        if (!controller.signal.aborted && started === generation.current && currentAgent.current === agentId) {
          setStatus(null)
          setError(reason instanceof Error ? reason.message : 'Memory indexing status is unavailable.')
        }
      })
      .finally(() => {
        if (!controller.signal.aborted && started === generation.current && currentAgent.current === agentId) setLoading(false)
      })
    return () => controller.abort()
  }, [agentId, request, refresh])
  const visible = status?.agentId === agentId ? status.value : null

  const focusAfterRead = useFocusAfter(loading)
  const recover = keepingFocus(async () => {
    if (loading || recovering || selected.length === 0) return
    const owner = agentId
    const sources = [...selected]
    let accepted = false
    setRecovering(true)
    setRecoveryError(null)
    setNotice(null)
    try {
      await retryMemoryIndexJobs(request, owner, sources, () => {
        accepted = true
        if (currentAgent.current === owner) {
          setSelected([])
          setNotice(`Retry scheduled for ${sources.length} message${sources.length === 1 ? '' : 's'}. Indexing runs in the background; refresh to see the result.`)
        }
      })
    } catch (reason) {
      if (currentAgent.current === owner)
        setRecoveryError(reason instanceof Error ? reason.message : accepted ? 'The retry was scheduled; refresh to see its status.' : 'The retry request failed.')
    } finally {
      setRecovering(false)
      if (currentAgent.current === owner) { setRefresh((value) => value + 1); onSettled?.() }
    }
  })

  const failures = visible?.failures ?? []
  const allSelected = failures.length > 0 && selected.length === failures.length
  const titleId = useId()

  return <section aria-labelledby={titleId} className={`${workspaceClasses.surface} memory-status-section memory-index`}>
    <WorkspaceSurfaceHeader
      actions={<button disabled={loading || recovering} onClick={() => { focusAfterRead(); setRefresh((value) => value + 1) }} type="button">{loading ? 'Refreshing…' : 'Refresh'}</button>}
      description="Finished messages are indexed so the agent’s memory search and active memory can find past conversations. This is separate from the Wiki."
      title="Conversation search index"
      titleId={titleId}
    />
    {error && <p className="error" role="alert">{error}</p>}
    {recoveryError && <p className="error" role="alert">{recoveryError}</p>}
    {notice && <p role="status">{notice}</p>}
    {!visible && !error && <p className="muted" role="status">Loading the index status…</p>}
    {visible && <>
      <dl className="memory-status-facts">
        {visible.indexed !== undefined && <div><dt>Searchable</dt><dd>{visible.indexed.toLocaleString()} messages</dd></div>}
        <div><dt>Waiting</dt><dd>{visible.pending.toLocaleString()}</dd></div>
        <div><dt>Indexing now</dt><dd>{visible.running.toLocaleString()}</dd></div>
        <div><dt>Retrying</dt><dd>{visible.retrying.toLocaleString()}</dd></div>
        <div><dt>Need attention</dt><dd>{visible.quarantined.toLocaleString()}</dd></div>
      </dl>
      {visible.quarantined === 0
        ? <p className="muted">{visible.pending + visible.running + visible.retrying === 0 ? 'Everything is indexed.' : 'Indexing continues in the background; a temporary failure is retried up to ' + visible.maxAttempts + ' times.'}</p>
        : <>
          <p>{visible.quarantined.toLocaleString()} {visible.quarantined === 1 ? 'message was' : 'messages were'} set aside after failing. Fix the cause (usually the embedding provider, which an Administrator sets in Settings → Connections), then select and retry. Until then {visible.quarantined === 1 ? 'it is' : 'they are'} found by wording only, not by meaning.</p>
          <div className="memory-index-toolbar">
            <label className="checkbox-label"><input checked={allSelected} disabled={recovering} type="checkbox"
              onChange={(event) => setSelected(event.target.checked ? failures.map((failure) => failure.sourceMessageId) : [])} />
              <span>Select all {failures.length.toLocaleString()} shown</span></label>
            <button disabled={loading || recovering || selected.length === 0} onClick={() => void recover()} type="button">{recovering ? 'Requesting retry…' : `Retry selected (${selected.length})`}</button>
          </div>
          <ul aria-label="Messages that need attention" className="memory-index-failures">
            {failures.map((failure) => <li key={failure.sourceMessageId}>
              <label className="checkbox-label"><input checked={selected.includes(failure.sourceMessageId)} disabled={recovering} onChange={(event) => {
                const checked = event.target.checked
                setSelected((previous) => checked
                  ? previous.includes(failure.sourceMessageId) ? previous : [...previous, failure.sourceMessageId]
                  : previous.filter((id) => id !== failure.sourceMessageId))
              }} type="checkbox" />
                <span>{failure.conversationTitle !== undefined
                  ? <>{failure.role === 'user' ? 'Your message' : 'Reply'} in “{failure.conversationTitle || 'Untitled conversation'}”, {formatDateTime(failure.messageCreatedAt!)}</>
                  : <>Message <code>{failure.sourceMessageId}</code></>}</span></label>
              <small>{memoryIndexFailureLabel(failure.errorCode)}: {failure.error} {attemptCount(failure.attempts, 'failed')}{failure.historicalAttempts === undefined || failure.historicalAttempts === failure.attempts ? '' : `, ${failure.historicalAttempts.toLocaleString()} in total`}.
                {openConversation && failure.conversationId !== undefined && <> <button className="memory-conversation-link" onClick={() => openConversation(failure.conversationId!)} type="button">Open conversation</button></>}</small>
            </li>)}
          </ul>
          {visible.quarantined > failures.length && <p className="muted">Showing {failures.length} of {visible.quarantined.toLocaleString()}. Retry these, then refresh to see the rest.</p>}
        </>}
    </>}
  </section>
}
