import { useEffect, useState } from 'react'
import { api } from './appApi.ts'
import { KeyboardScrollable } from './messageBody.ts'
import { decodeToolCallDetail, type ToolCallDetail } from './toolCallDetails.ts'

/** Mounted only inside an expanded tool row; arguments load after explicit expansion. */
export function ToolCallDetails({ id }: { id: string }) {
  const [open, setOpen] = useState(false)
  const [attempt, setAttempt] = useState(0)
  const [detail, setDetail] = useState<ToolCallDetail | null>(null)
  const [error, setError] = useState<string | null>(null)
  useEffect(() => {
    if (!open || detail !== null) return
    const controller = new AbortController()
    setError(null)
    const signal = AbortSignal.any([controller.signal, AbortSignal.timeout(15_000)])
    api<unknown>(`/api/tool-executions/${encodeURIComponent(id)}/call`, { signal })
      .then((value) => {
        if (!controller.signal.aborted) setDetail(decodeToolCallDetail(value, id))
      })
      .catch((reason: unknown) => {
        if (!controller.signal.aborted) setError(reason instanceof Error ? reason.message : 'Tool call details could not be loaded.')
      })
    return () => controller.abort()
  }, [id, open, attempt, detail])

  const call = (label: string, name: string | null, argumentsJson: string | null) => (
    <div>
      <strong>{label}{name === null ? '' : `: ${name}`}</strong>
      {argumentsJson === null ? <p>Call arguments are unavailable.</p>
        : <KeyboardScrollable as="pre" contentKey={argumentsJson.length} label={`${label} arguments`}>{argumentsJson}</KeyboardScrollable>}
    </div>
  )
  return <details onToggle={(event) => setOpen(event.currentTarget.open)}>
    <summary>Inspect tool call</summary>
    {open && (detail === null ? error === null
      ? <p role="status">Loading tool call details…</p>
      : <div role="alert"><p>{error}</p><button type="button" onClick={() => setAttempt((current) => current + 1)}>Retry call details</button></div>
      : <>
        {detail.providerCorrectionNote && <p>{detail.providerCorrectionNote}</p>}
        {detail.rawPayloadRetiredAt !== null && <p>The original call payload was retired by retention.</p>}
        {detail.providerCorrectionNote !== null && detail.rawPayloadRetiredAt === null
          ? <>
            {call('Received call', detail.providerReceivedToolName ?? detail.providerToolName,
              detail.providerReceivedArgumentsJson ?? detail.providerArgumentsJson)}
            {call('Harness call', detail.providerToolName, detail.providerArgumentsJson)}
          </>
          : call('Call', detail.providerToolName, detail.providerArgumentsJson)}
      </>)}
  </details>
}
