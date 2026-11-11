import type { MaintenanceFailure } from './appTypes.ts'

const kindLabel = (kind: MaintenanceFailure['kind']) => kind === 'conversation' ? 'Conversation compaction' : 'Tool-pair maintenance'

export function MaintenanceFailureNotices({ failures }: { failures: MaintenanceFailure[] }) {
  return <>{failures.map((failure) => failure.state === 'failed'
    ? <article className="compaction-bubble" key={`${failure.executionScopeId}:${failure.kind}`}>
      {/* alert is not a permitted role on article; the alert wraps its content. */}
      <div aria-label="Context maintenance failure" role="alert">
        <div className="message-header"><strong>{kindLabel(failure.kind)} failed</strong><span>{failure.phase} phase</span></div>
        <p>{failure.diagnostic}</p>
        <p>Nothing was compacted: the conversation keeps its full context, and Harness tries again the next time it is needed. If it keeps failing, check the provider named below in Settings.</p>
        <small>{failure.failureCount} failure{failure.failureCount === 1 ? '' : 's'} · {failure.providerName ?? 'Provider not resolved'} · last observed <time dateTime={failure.lastFailedAt}>{new Date(failure.lastFailedAt).toLocaleString()}</time></small>
      </div>
    </article>
    : <details className="compaction-bubble" key={`${failure.executionScopeId}:${failure.kind}`}>
      <summary>{kindLabel(failure.kind)} issue resolved</summary>
      <p>{failure.diagnostic}</p>
      {failure.resolvedAt && <p>Resolved <time dateTime={failure.resolvedAt}>{new Date(failure.resolvedAt).toLocaleString()}</time>; {failure.failureCount} recorded failure{failure.failureCount === 1 ? '' : 's'}.</p>}
    </details>)}</>
}
