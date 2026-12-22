import { useLayoutEffect, useRef, useState } from 'react'
import { describeRequeueRefusal, requeueFailedCuration } from './curationRecovery.ts'
import { keepingFocus } from './focusRestore.ts'

type Request = <T,>(path: string, init?: RequestInit) => Promise<T>

// Explicit recovery of terminal curation failures. An acknowledgement means the
// requests were scheduled, not curated; the caller re-reads status afterwards
// and a failed read never replays the POST.
export function CurationRecoveryControl({ agentId, failed, request, onSettled }: {
  agentId: string
  failed: number
  request: Request
  onSettled: () => void
}) {
  const [recovering, setRecovering] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const currentAgent = useRef(agentId)
  useLayoutEffect(() => {
    currentAgent.current = agentId
    setError(null)
    setNotice(null)
  }, [agentId])

  const recover = keepingFocus(async () => {
    if (recovering || failed < 1) return
    const owner = agentId
    let accepted = false
    setRecovering(true)
    setError(null)
    setNotice(null)
    try {
      const result = await requeueFailedCuration(request, owner, () => { accepted = true })
      if (currentAgent.current === owner)
        setNotice(`Requeue acknowledged for ${result.requeued} request${result.requeued === 1 ? '' : 's'}. `
          + `${result.requeued === 1 ? 'It is' : 'They are'} curated again in the original order with five new attempts${result.requeued === 1 ? '' : ' each'}; the result shows here when the curator has finished.`
          + (result.remainingFailed > 0
            ? ` ${result.remainingFailed.toLocaleString()} still failed: requeue again for the next 100, but a request that a later one replaced stays failed.` : ''))
    } catch (reason) {
      if (currentAgent.current === owner)
        setError(accepted ? reason instanceof Error ? reason.message : 'Requeue was acknowledged; refresh its status.' : describeRequeueRefusal(reason))
    } finally {
      setRecovering(false)
      if (currentAgent.current === owner) onSettled()
    }
  }, { preventScroll: true })

  return <div className="curation-recovery">
    {failed > 0 && <button disabled={recovering} onClick={() => void recover()} type="button">
      {recovering ? 'Requesting requeue…' : `Requeue failed curation requests (${failed})`}
    </button>}
    {error && <small className="error" role="alert">{error}</small>}
    {notice && <small role="status">{notice}</small>}
  </div>
}
