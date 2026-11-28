import { useState } from 'react'
import { api } from './appApi.ts'
import type { MaintenanceFailure } from './appTypes.ts'
import { formatDateTime } from './dateTime.ts'

const kindLabel = (kind: MaintenanceFailure['kind']) => kind === 'conversation' ? 'Conversation compaction' : 'Tool-pair maintenance'

const noticeKey = (failure: MaintenanceFailure) => `${failure.executionScopeId}:${failure.kind}:${failure.resolvedAt ?? ''}`

export function MaintenanceFailureNotices({ failures, conversationId }: { failures: MaintenanceFailure[]; conversationId: string | null }) {
  // Hidden at once; the server removes the row and the next durable snapshot drops it.
  const [dismissed, setDismissed] = useState<ReadonlySet<string>>(new Set())
  const [error, setError] = useState<string | null>(null)
  const dismiss = (failure: MaintenanceFailure) => {
    if (!conversationId) return
    const key = noticeKey(failure)
    setError(null)
    setDismissed((current) => new Set(current).add(key))
    api<void>(`/api/conversations/${encodeURIComponent(conversationId)}/maintenance-failures/${encodeURIComponent(failure.executionScopeId)}/${encodeURIComponent(failure.kind)}`, { method: 'DELETE' })
      .catch((reason: unknown) => {
        setDismissed((current) => { const next = new Set(current); next.delete(key); return next })
        setError(reason instanceof Error ? reason.message : 'The notice could not be dismissed.')
      })
  }
  return <>{error && <p className="run-status failed" role="alert">{error}</p>}{failures.filter((failure) => !dismissed.has(noticeKey(failure))).map((failure) => failure.state === 'failed'
    ? <article className="compaction-bubble" key={`${failure.executionScopeId}:${failure.kind}`}>
      {/* alert is not a permitted role on article; the alert wraps its content. */}
      <div aria-label="Context maintenance failure" role="alert">
        <div className="message-header"><strong>{kindLabel(failure.kind)} failed</strong><span>{failure.phase} phase</span></div>
        <p>{failure.diagnostic}</p>
        <p>{failure.kind === 'conversation'
          ? 'The conversation’s context was not changed. Harness tries again when maintenance is next due; Compact (or /compact) retries it now.'
          : 'The conversation’s context was not changed. Harness tries again at the next turn.'}{' '}If it keeps failing, check the provider named below in Settings.</p>
        <small>{failure.failureCount} failure{failure.failureCount === 1 ? '' : 's'} · {failure.providerName ?? 'Provider not resolved'} · last observed <time dateTime={failure.lastFailedAt}>{formatDateTime(failure.lastFailedAt)}</time></small>
      </div>
    </article>
    : <details className="compaction-bubble" key={`${failure.executionScopeId}:${failure.kind}`}>
      <summary><span>{kindLabel(failure.kind)} issue resolved</span>{conversationId && <button aria-label={`Dismiss ${kindLabel(failure.kind).toLowerCase()} issue resolved notice`} className="secondary-button maintenance-dismiss" onClick={(event) => { event.preventDefault(); dismiss(failure) }} title="Removes this notice" type="button">Dismiss</button>}</summary>
      <p>{failure.diagnostic}</p>
      {failure.resolvedAt && <p>Resolved <time dateTime={failure.resolvedAt}>{formatDateTime(failure.resolvedAt)}</time>; {failure.failureCount} recorded failure{failure.failureCount === 1 ? '' : 's'}.</p>}
    </details>)}</>
}
