import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { decodeMemoryIndexStatus, memoryIndexPath, retryMemoryIndexJobs, type MemoryIndexStatus } from './memoryIndex.ts'

type Request = <T,>(path: string, init?: RequestInit) => Promise<T>

const attemptCount = (count: number, kind: string) => `${count} ${kind} attempt${count === 1 ? '' : 's'}`

export function MemoryIndexPanel({ agentId, request }: { agentId: string; request: Request }) {
  const [status, setStatus] = useState<{ agentId: string; value: MemoryIndexStatus } | null>(null)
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

  async function recover() {
    if (recovering || selected.length === 0) return
    const owner = agentId
    const sources = [...selected]
    let accepted = false
    setRecovering(true)
    setError(null)
    setNotice(null)
    try {
      await retryMemoryIndexJobs(request, owner, sources, () => {
        accepted = true
        if (currentAgent.current === owner) {
          setSelected([])
          setNotice(`Recovery acknowledged for ${sources.length} source message${sources.length === 1 ? '' : 's'}; indexing completion remains pending.`)
        }
      })
    } catch (reason) {
      if (currentAgent.current === owner)
        setError(reason instanceof Error ? reason.message : accepted ? 'Recovery was acknowledged; refresh its status.' : 'Recovery request failed.')
    } finally {
      setRecovering(false)
      if (currentAgent.current === owner) setRefresh((value) => value + 1)
    }
  }

  return <details className="wiki-maintenance" aria-label="Memory indexing status">
    <summary><span><strong>Conversation memory index</strong><small>{visible ? `${visible.pending} pending · ${visible.quarantined} quarantined` : loading ? 'Loading…' : 'Unavailable'}</small></span></summary>
    <div className="wiki-maintenance-body">
      <p>Attachment text is indexed without silently clipping it to the embedding context. Indexing is separate from wiki curation and is not proof that a conversation was completed.</p>
      <button disabled={loading || recovering} onClick={() => setRefresh((value) => value + 1)} type="button">Refresh memory indexing status</button>
      {error && <p role="alert">{error}</p>}
      {notice && <p role="status">{notice}</p>}
      {visible && <>
        <p>{visible.running} running · {visible.retrying} retrying · {visible.quarantined} quarantined. Transient failures are bounded to {visible.maxAttempts} attempts; quarantined jobs require corrected inputs/configuration and explicit recovery.</p>
        {visible.failures.map((failure) => <div key={failure.sourceMessageId}>
          <label><input checked={selected.includes(failure.sourceMessageId)} disabled={recovering} onChange={(event) => {
            const checked = event.target.checked
            setSelected((previous) => checked
              ? previous.includes(failure.sourceMessageId) ? previous : [...previous, failure.sourceMessageId]
              : previous.filter((id) => id !== failure.sourceMessageId))
          }} type="checkbox" /> Source <code>{failure.sourceMessageId}</code></label>
          <p>{failure.error} ({failure.failureKind} / {failure.errorCode}; {attemptCount(failure.attempts, 'classified')}{failure.historicalAttempts === undefined ? '' : `; ${attemptCount(failure.historicalAttempts, 'historical')}`})</p>
        </div>)}
        {visible.quarantined > visible.failures.length && <p>Showing up to 100 quarantined sources. Refresh after recovery to inspect remaining jobs.</p>}
        <button disabled={recovering || selected.length === 0} onClick={() => void recover()} type="button">{recovering ? 'Requesting recovery…' : `Retry selected quarantined jobs (${selected.length})`}</button>
      </>}
    </div>
  </details>
}
