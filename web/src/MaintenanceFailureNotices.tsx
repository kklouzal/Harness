import type { MaintenanceFailure } from './appTypes.ts'

export function MaintenanceFailureNotices({ failures }: { failures: MaintenanceFailure[] }) {
  return <>{failures.map((failure) => failure.state === 'failed'
    ? <article aria-label="Context maintenance failure" className="compaction-bubble" key={`${failure.executionScopeId}:${failure.kind}`} role="alert">
      <div className="message-header"><strong>{failure.kind === 'conversation' ? 'Conversation compaction' : 'Tool-pair maintenance'} failed</strong><span>{failure.phase}</span></div>
      <p>{failure.diagnostic}</p>
      <p>This notice is not a successful compaction. Inspect recorded outcomes before retrying.</p>
      <small>{failure.failureCount} failure{failure.failureCount === 1 ? '' : 's'} · {failure.providerName ?? 'Provider not resolved'} · last observed <time dateTime={failure.lastFailedAt}>{new Date(failure.lastFailedAt).toLocaleString()}</time></small>
    </article>
    : <details className="compaction-bubble" key={`${failure.executionScopeId}:${failure.kind}`}>
      <summary>{failure.kind === 'conversation' ? 'Conversation compaction' : 'Tool-pair maintenance'} issue resolved</summary>
      <p>{failure.diagnostic}</p>
      {failure.resolvedAt && <p>Resolved <time dateTime={failure.resolvedAt}>{new Date(failure.resolvedAt).toLocaleString()}</time>; {failure.failureCount} recorded failure{failure.failureCount === 1 ? '' : 's'}.</p>}
    </details>)}</>
}
