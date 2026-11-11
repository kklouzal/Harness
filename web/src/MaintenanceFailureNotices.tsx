import type { MaintenanceFailure } from './appTypes.ts'
import { formatDateTime } from './dateTime.ts'

const kindLabel = (kind: MaintenanceFailure['kind']) => kind === 'conversation' ? 'Conversation compaction' : 'Tool-pair maintenance'

export function MaintenanceFailureNotices({ failures }: { failures: MaintenanceFailure[] }) {
  return <>{failures.map((failure) => failure.state === 'failed'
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
      <summary>{kindLabel(failure.kind)} issue resolved</summary>
      <p>{failure.diagnostic}</p>
      {failure.resolvedAt && <p>Resolved <time dateTime={failure.resolvedAt}>{formatDateTime(failure.resolvedAt)}</time>; {failure.failureCount} recorded failure{failure.failureCount === 1 ? '' : 's'}.</p>}
    </details>)}</>
}
