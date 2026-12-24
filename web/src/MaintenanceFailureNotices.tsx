import { useState } from 'react'
import { api } from './appApi.ts'
import type { MaintenanceFailure } from './appTypes.ts'
import { formatDateTime } from './dateTime.ts'
import { maintenanceDismissPath } from './maintenanceFailures.ts'

const kindLabel = (kind: MaintenanceFailure['kind']) => kind === 'conversation' ? 'Conversation compaction' : 'Tool-pair maintenance'

type Dismissal = 'idle' | 'pending' | 'done' | { error: string }

// The parent keys this state by conversation and episode. A late response
// cannot hide a fresh resolution or leave an error over the next chat.
function ResolvedNotice({ failure, conversationId }: { failure: MaintenanceFailure; conversationId: string | null }) {
  const [state, setState] = useState<Dismissal>('idle')
  if (state === 'done') return null
  const dismiss = async (button: HTMLButtonElement) => {
    if (!conversationId || state === 'pending') return
    setState('pending')
    try {
      await api<void>(maintenanceDismissPath(conversationId, failure), { method: 'DELETE' })
    } catch (reason) {
      setState({ error: reason instanceof Error ? reason.message : 'The notice could not be dismissed.' })
      return
    }
    if (document.activeElement === button)
      button.closest('.workspace-content')?.querySelector<HTMLElement>('#message, .subagent-banner')?.focus({ preventScroll: true })
    setState('done')
  }
  return <div className="maintenance-resolution">
    <details className="compaction-bubble">
      <summary>{kindLabel(failure.kind)} issue resolved</summary>
      <p>{failure.diagnostic}</p>
      {failure.resolvedAt && <p>Resolved <time dateTime={failure.resolvedAt}>{formatDateTime(failure.resolvedAt)}</time> · {failure.failureCount} recorded {failure.failureCount === 1 ? 'failure' : 'failures'}</p>}
    </details>
    {conversationId && <button aria-label={`Dismiss ${kindLabel(failure.kind).toLowerCase()} issue resolved notice`}
      aria-disabled={state === 'pending'} className="secondary-button maintenance-dismiss"
      onClick={event => void dismiss(event.currentTarget)} title="Removes this notice" type="button">
      {state === 'pending' ? 'Dismissing…' : 'Dismiss'}
    </button>}
    {typeof state === 'object' && <p className="run-status failed" role="alert">{state.error}</p>}
  </div>
}

export function MaintenanceFailureNotices({ failures, conversationId }: { failures: MaintenanceFailure[]; conversationId: string | null }) {
  return <>{failures.map(failure => failure.state === 'failed'
    ? <article className="compaction-bubble" key={`${failure.executionScopeId}:${failure.kind}`}>
      <div aria-label="Context maintenance failure" role="alert">
        <div className="message-header"><strong>{kindLabel(failure.kind)} failed</strong><span>{failure.phase} phase</span></div>
        <p>{failure.diagnostic}</p>
        <p>{failure.kind === 'conversation'
          ? 'The conversation’s context was not changed. Harness retries when maintenance is next due. In an editable chat, Compact retries it when idle.'
          : 'The conversation’s context was not changed. Harness tries again at the next turn.'}{' '}If failures continue, an administrator can check the provider{failure.kind === 'conversation' && ' and the summary targets'} in Settings.</p>
        <small>{failure.failureCount} failure{failure.failureCount === 1 ? '' : 's'} · {failure.providerName ?? 'Provider not resolved'} · last observed <time dateTime={failure.lastFailedAt}>{formatDateTime(failure.lastFailedAt)}</time></small>
      </div>
    </article>
    : <ResolvedNotice key={JSON.stringify([conversationId, failure.executionScopeId, failure.kind, failure.failureId ?? failure.resolvedAt])}
      conversationId={conversationId} failure={failure} />)}</>
}
