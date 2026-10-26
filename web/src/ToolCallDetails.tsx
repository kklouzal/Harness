import { useEffect, useState } from 'react'
import { api } from './appApi.ts'
import { KeyboardScrollable } from './messageBody.ts'
import { decodeToolCallDetail, type ToolCallDetail } from './toolCallDetails.ts'
import type { FileDiff } from './fileToolDiff.ts'

/** A file_edit/file_create result diff: one row per line with old/new numbers; +/- stay in the text. */
export function FileDiffView({ diff, label = 'File diff' }: { diff: FileDiff; label?: string }) {
  return <div className="file-diff">
    <p className="file-diff-stat">
      <span className="file-diff-added">+{diff.added}</span> <span className="file-diff-removed">−{diff.removed}</span>
      {' '}lines{diff.truncated ? ' (diff truncated)' : ''}
    </p>
    <KeyboardScrollable as="div" className="file-diff-rows" contentKey={diff.lines.length} label={label}>
      {diff.lines.map((line, index) => <div key={index} className={`file-diff-row file-diff-${line.kind}`}>
        <span className="file-diff-number" aria-hidden="true">{line.oldLine ?? ''}</span>
        <span className="file-diff-number" aria-hidden="true">{line.newLine ?? ''}</span>
        <code>{line.text}</code>
      </div>)}
    </KeyboardScrollable>
  </div>
}

/** Mounted only inside an expanded tool row; arguments load after explicit expansion. */
export function ToolCallDetails({ id }: { id: string }) {
  const [open, setOpen] = useState(false)
  const [attempt, setAttempt] = useState(0)
  const [detail, setDetail] = useState<ToolCallDetail | null>(null)
  const [error, setError] = useState<string | null>(null)
  useEffect(() => {
    if (!open || detail !== null) return
    const controller = new AbortController()
    let disposed = false
    let timedOut = false
    const timeout = window.setTimeout(() => { timedOut = true; controller.abort() }, 15_000)
    setError(null)
    api<unknown>(`/api/tool-executions/${encodeURIComponent(id)}/call`, { signal: controller.signal })
      .then((value) => {
        if (!disposed) setDetail(decodeToolCallDetail(value, id))
      })
      .catch((reason: unknown) => {
        if (!disposed) setError(timedOut ? 'Tool call details timed out. Retry to load them.'
          : reason instanceof Error ? reason.message : 'Tool call details could not be loaded.')
      })
      .finally(() => window.clearTimeout(timeout))
    return () => { disposed = true; window.clearTimeout(timeout); controller.abort() }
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
