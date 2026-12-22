// The Memory Wiki's status page: what Dreaming, the request queue, consolidation and the
// conversation index are doing for one agent, when each runs next and what needs the owner.
import { useReportUnsavedChanges } from './settingsDirty.ts'
import { formatDateTime } from './dateTime.ts'
import { rememberFocus } from './focusRestore.ts'
import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { WorkspaceBody, WorkspaceEmptyState, WorkspaceHeader, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { CurationRecoveryControl } from './CurationRecoveryControl.tsx'
import { MemoryIndexPanel } from './MemoryIndexPanel.tsx'
import { describeCurationFailures } from './curationRecovery.ts'
import {
  decodeMemoryEdits, memoryEditActions, memoryEditPages, memoryEditStatusLabel, memoryEditsPath, submitMemoryEdit, validateMemoryEdit,
  type MemoryEdit, type MemoryEditAction,
} from './memoryEdits.ts'
import {
  curationQueueLabel, describeBlockedCheckAdvice, describeConsolidationNext, describeCurationFailed, describeCurationWait, describeDreamBacklog, describeDreamWait, describeNextCycle,
  describeNextRetry, describeRoutine, describeRoutineFailure, relativeWhen, sortDreamTranscripts, requeueableFailed,
} from './memoryStatus.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { RecentWikiChanges } from './WikiHistoryPanel.tsx'
import type { Agent, MemoryMaintenanceStatus } from './appTypes.ts'

type Request = <T,>(path: string, init?: RequestInit) => Promise<T>

const plural = (count: number, one: string, many = `${one}s`) => `${count.toLocaleString()} ${count === 1 ? one : many}`

/** Sends one request to remember, correct or forget something to the agent's curation queue. With `prefix`
 * the request is about one Wiki page and starts by naming it. */
export function MemoryRequestForm({ agentId, request, prefix = '', initialAction = 'remember', onQueued }: {
  agentId: string
  request: Request
  prefix?: string
  initialAction?: MemoryEditAction
  onQueued?: () => void
}) {
  const id = useId()
  const [action, setAction] = useState<MemoryEditAction>(initialAction)
  const [text, setText] = useState('')
  useReportUnsavedChanges('memory-request', text.trim().length > 0)
  const [sending, setSending] = useState(false)
  const sendingRef = useRef(false)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const current = memoryEditActions.find((item) => item.action === action)!
  // The limit is on what is sent, the page's name included.
  const checked = validateMemoryEdit(text, prefix)

  async function send() {
    if (sendingRef.current || 'error' in checked) return
    // Sent text leaves nothing to send: focus then goes back to the field, not to the kind of request above it.
    const restoreFocus = rememberFocus(() => document.getElementById(`${id}-text`), { formField: false })
    sendingRef.current = true
    let accepted = false
    setSending(true); setError(null); setNotice(null)
    try {
      await submitMemoryEdit(request, agentId, action, checked.content, () => { accepted = true })
      setNotice(action === 'remember'
        ? 'Saved. The agent can find it now. The curator decides how it goes into the Wiki; Recent requests shows the result.'
        : 'Queued. The Wiki changes once the curator has applied it; Memory status shows the result.')
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : accepted
        ? 'The request was queued, but its receipt could not be read. Do not send it again.' : 'The request could not be sent.')
    } finally {
      sendingRef.current = false
      setSending(false)
    }
    // An accepted request is never offered for sending again, whatever its receipt looked like.
    if (accepted) { setText(''); onQueued?.() }
    restoreFocus()
  }

  return <form className="memory-request-form" onSubmit={(event) => { event.preventDefault(); void send() }}>
    <div aria-label="Kind of request" className="memory-request-actions" role="radiogroup">
      {memoryEditActions.map((item) => <label key={item.action}>
        <input checked={action === item.action} disabled={sending} name={`${id}-action`} onChange={() => { setAction(item.action); setNotice(null) }} type="radio" value={item.action} />
        <span>{item.label}</span>
      </label>)}
    </div>
    <label className="visually-hidden" htmlFor={`${id}-text`}>{current.label}</label>
    {prefix && <small className="memory-request-prefix">{prefix}</small>}
    <textarea aria-invalid={Boolean(text.trim()) && 'error' in checked} aria-describedby={`${id}-help`} disabled={sending} id={`${id}-text`} placeholder={current.placeholder} rows={3} value={text}
      onChange={(event) => { setText(event.target.value); setNotice(null) }} />
    <div className={workspaceClasses.toolbar}>
      <small id={`${id}-help`}>{text.trim() && 'error' in checked ? checked.error : 'The curator applies requests in order; nothing is edited directly.'}</small>
      <button disabled={sending || 'error' in checked} type="submit">{sending ? 'Sending…' : current.verb}</button>
    </div>
    {error && <p className="error" role="alert">{error}</p>}
    {notice && <p role="status">{notice}</p>}
  </form>
}

/** The agent's newest explicit requests and what became of each. */
function MemoryRequestList({ agentId, request, revision, openPage }: {
  agentId: string; request: Request; revision: number; openPage: (path: string) => void
}) {
  const [edits, setEdits] = useState<MemoryEdit[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  useEffect(() => {
    const controller = new AbortController()
    setError(null)
    request<unknown>(memoryEditsPath(agentId), { signal: controller.signal })
      .then((value) => { if (!controller.signal.aborted) setEdits(decodeMemoryEdits(value)) })
      .catch((reason: unknown) => {
        if (!controller.signal.aborted && (reason as Error).name !== 'AbortError')
          setError(reason instanceof Error ? reason.message : 'The requests could not be read.')
      })
    return () => controller.abort()
  }, [agentId, request, revision])
  if (error) return <p className="error" role="alert">Recent requests could not be read: {error}</p>
  if (!edits) return <p className="muted" role="status">Loading recent requests…</p>
  if (edits.length === 0) return <p className="muted">No requests yet. The agent adds one whenever it is told to remember, correct or forget something.</p>
  return <ul aria-label="Recent requests" className="memory-request-list">
    {edits.map((edit) => <li key={edit.id}>
      <div><span className={`status-chip ${edit.status === 'failed' ? 'unavailable' : edit.status === 'curated' ? 'reachable' : 'checking'}`}>{memoryEditStatusLabel(edit)}</span>
        <strong>{memoryEditActions.find((item) => item.action === edit.action)!.label}</strong>
        <time dateTime={edit.createdAt} title={formatDateTime(edit.createdAt)}>{relativeWhen(edit.createdAt, Date.now())}</time></div>
      <p>{edit.snippet}{edit.truncated ? '…' : ''}</p>
      {memoryEditPages(edit).length > 0 && <p className="memory-request-pages">{edit.outcome === 'already_represented' ? 'Found on' : 'Changed'}{' '}
        {memoryEditPages(edit).map((path) => <button key={path} onClick={() => openPage(path)} type="button">{path}</button>)}</p>}
    </li>)}
  </ul>
}

export function MemoryStatusPage({ agent, status, unavailable, refresh, request, openPage, openConversation }: {
  agent: Agent
  status: MemoryMaintenanceStatus | null
  unavailable: boolean
  refresh: () => void
  request: Request
  /** Opens a Wiki page by path. */
  openPage: (path: string) => void
  /** Shows a conversation in Chat. */
  openConversation: (agentId: string, conversationId: string) => void
}) {
  const showConversation = useCallback((conversationId: string) => openConversation(agent.id, conversationId), [agent.id, openConversation])
  const [requestsRevision, setRequestsRevision] = useState(0)
  const reload = useCallback(() => { refresh(); setRequestsRevision((value) => value + 1) }, [refresh])
  const now = Date.now()
  const curation = status?.curation
  const nextCycle = status ? describeNextCycle(status, now) : null
  const progress = status?.consolidationProgress ?? null

  return <>
    <WorkspaceHeader actions={<button onClick={reload} type="button">Refresh</button>} eyebrow={agent.name} title="Memory status" titleId="memory-status-title" />
    <WorkspaceBody className="memory-status" labelledBy="memory-status-title">
      {!status && <WorkspaceEmptyState announce
        description={unavailable ? 'The server did not return the status. Refresh to try again; the Wiki pages stay readable.' : 'Reading what Dreaming and the curator are doing.'}
        title={unavailable ? 'Memory status is unavailable' : 'Loading memory status…'} />}

      {status && <section aria-labelledby="memory-status-dreaming" className={`${workspaceClasses.surface} memory-status-section`}>
        <WorkspaceSurfaceHeader
          description={`Every night Dreaming reads this agent’s conversations and proposes what is worth keeping in the Wiki. At midnight it reads full batches of finished messages, and a conversation’s remaining messages once it has been quiet for ${status.idleHours} hours; each batch is reviewed once for what is worth remembering, then once more for possible skills while skill learning is on.`}
          title="Dreaming" titleId="memory-status-dreaming" />
        <dl className="memory-status-facts">
          {nextCycle && <div><dt>Next run</dt><dd>{nextCycle}</dd></div>}
          <div><dt>Latest run</dt><dd>{describeRoutine(status.dream, now)}</dd></div>
          <div><dt>Last finished</dt><dd>{status.dream?.lastSucceededAt ? `${formatDateTime(status.dream.lastSucceededAt)} (${relativeWhen(status.dream.lastSucceededAt, now)})` : 'Never'}</dd></div>
          <div><dt>Waiting</dt><dd>{plural(status.dreamBacklog, 'message')} in {plural(status.transcripts.length, 'conversation')}{status.transcriptsTruncated ? ' or more' : ''}</dd></div>
        </dl>
        {status.dream?.status === 'failed' && <p className="error" role="alert">
          {describeRoutineFailure(status.dream, 'Dreaming tries that conversation again at the next midnight; nothing was lost.')}
        </p>}
        {status.dreamHeldForCuration && <p className="memory-status-notice" role="status">
          Dreaming is paused: {status.dreamCandidateHoldLimit ?? 100} or more requests and Dreaming findings are waiting for the curator. It continues by itself once the request queue below falls under that number.
        </p>}
        {status.transcripts.length === 0
          ? <p className="muted">{status.dreamBacklog === 0 ? 'Every finished message has been reviewed.' : 'No conversation has review work right now.'}</p>
          : <div className="memory-status-table-scroll"><table className="devices-table memory-dream-table">
            <caption className="visually-hidden">Conversations waiting for Dreaming</caption>
            <thead><tr><th scope="col">Conversation</th><th scope="col">Waiting</th><th scope="col">Next review</th><th scope="col">Why then</th></tr></thead>
            <tbody>{sortDreamTranscripts(status.transcripts).map((transcript) => {
              const wait = describeDreamWait(transcript, status.idleHours, now)
              return <tr key={transcript.conversationId}>
                <th scope="row"><button className="memory-conversation-link" onClick={() => showConversation(transcript.conversationId)}
                  title="Open this conversation in Chat" type="button">{transcript.title || 'Untitled conversation'}</button>
                  <small>{transcript.lastDreamedAt ? `Last reviewed ${relativeWhen(transcript.lastDreamedAt, now)}` : 'Never reviewed'}</small></th>
                <td data-label="Waiting">{describeDreamBacklog(transcript)}</td>
                <td data-label="Next review">{wait
                  ? <span className={wait.tone === 'problem' ? 'memory-wait-problem' : wait.tone === 'active' ? 'memory-wait-active' : undefined}>{wait.when}</span>
                  : transcript.activeStatus ? (transcript.activeStatus === 'processing' ? 'Now' : 'Queued') : transcript.nextEligibleAt ? formatDateTime(transcript.nextEligibleAt) : '—'}</td>
                <td data-label="Why then">{wait?.why ?? '—'}</td>
              </tr>
            })}</tbody>
          </table></div>}
        {status.transcriptsTruncated && <p className="muted">Only the first {status.transcripts.length} conversations (by title) are listed.</p>}
        {status.unprocessableDreamMessages > 0 && <p className="muted">
          {plural(status.unprocessableDreamMessages, 'message')} could not be reviewed after repeated attempts and {status.unprocessableDreamMessages === 1 ? 'was' : 'were'} skipped. {status.unprocessableDreamMessages === 1 ? 'It stays' : 'They stay'} searchable as conversation history.
        </p>}
        <details className="memory-status-details">
          <summary>Details</summary>
          <p>{plural(status.pendingDreamPages, 'batch', 'batches')} of messages in review: {status.stageOnePages} waiting for the memory review, {status.stageTwoPages} for the skill review; {status.delayedDreamPages} of them wait for a later night. {plural(status.activeDreamTranscripts, 'conversation')} queued or running.</p>
          {status.dream && <p>Latest run: {plural(status.dream.processedCount, 'message review')} recorded · {plural(status.dream.attempts, 'failed attempt')} in a row (a run stops after five).</p>}
        </details>
      </section>}

      {/* Mounted without a status too: a requeue's acknowledgement must survive a failed status refresh. */}
      <section aria-labelledby="memory-status-requests" className={`${workspaceClasses.surface} memory-status-section`}>
        <WorkspaceSurfaceHeader
          description="Requests to remember, correct or forget something, from the agent or from you, and Dreaming’s findings, are applied to the Wiki by the curator model, one batch at a time and in order."
          title="Memory requests" titleId="memory-status-requests" />
        {curation
          ? <>
            <dl className="memory-status-facts">
              <div><dt>Queue</dt><dd>{curationQueueLabel(curation)}</dd></div>
              <div><dt>Waiting</dt><dd>{plural(curation.readyExplicit, 'request')} · {plural(curation.readyDream, 'Dreaming finding')}{curation.changeReviewWaiting ? ` · ${curation.changeReviewWaiting.toLocaleString()} waiting for a change review` : ''}</dd></div>
              <div><dt>In progress</dt><dd>{curation.processing.toLocaleString()}</dd></div>
              <div><dt>Held until later</dt><dd>{curation.delayed.toLocaleString()}{curation.nextRetryAt && Date.parse(curation.nextRetryAt) > now ? ` · next ${describeNextRetry(curation.nextRetryAt, now)}` : ''}</dd></div>
              <div><dt>Failed</dt><dd>{curation.failed.toLocaleString()}</dd></div>
              <div><dt>Done</dt><dd>{curation.applied.toLocaleString()} applied · {(curation.updated ?? 0).toLocaleString()} updated · {(curation.removed ?? 0).toLocaleString()} removed · {curation.alreadyRepresented.toLocaleString()} already in the Wiki · {curation.notRetained.toLocaleString()} not kept</dd></div>
            </dl>
            {curation.state === 'ordered_head_backoff' && <p className="memory-status-notice" role="status">
              {describeCurationWait(curation, now)}
            </p>}
            {curation.failed > 0 && <p className={requeueableFailed(curation) > 0 ? 'error' : 'muted'} role={requeueableFailed(curation) > 0 ? 'alert' : undefined}>
              {describeCurationFailed(curation.failed, describeCurationFailures(curation.failedErrors), requeueableFailed(curation))}
              {requeueableFailed(curation) > 0 && describeBlockedCheckAdvice(curation.failedErrors) ? ` ${describeBlockedCheckAdvice(curation.failedErrors)}` : ''}
            </p>}
          </>
          : status && <p className="muted">This server does not report the request queue.</p>}
        <CurationRecoveryControl agentId={agent.id} failed={requeueableFailed(curation)} key={`recovery-${agent.id}`} onSettled={reload} request={request} />
        <h4>Send a request</h4>
        <MemoryRequestForm agentId={agent.id} key={`form-${agent.id}`} onQueued={reload} request={request} />
        <h4>Recent requests</h4>
        <MemoryRequestList agentId={agent.id} openPage={openPage} request={request} revision={requestsRevision} />
      </section>

      {status && <section aria-labelledby="memory-status-consolidation" className={`${workspaceClasses.surface} memory-status-section`}>
        <WorkspaceSurfaceHeader
          description="After midnight Harness also tidies the Wiki: it compares related pages, removes duplicates and rewrites overlapping ones, a limited number of model calls per night. Changed pages come first; unchanged pages are rechecked in rotation."
          title="Wiki consolidation" titleId="memory-status-consolidation" />
        <dl className="memory-status-facts">
          {status.consolidation && <div><dt>Next run</dt><dd>{describeConsolidationNext(status, now)}</dd></div>}
          <div><dt>Latest run</dt><dd>{describeRoutine(status.consolidation, now)}</dd></div>
          <div><dt>Last finished</dt><dd>{status.consolidation?.lastSucceededAt ? `${formatDateTime(status.consolidation.lastSucceededAt)} (${relativeWhen(status.consolidation.lastSucceededAt, now)})` : 'Never'}</dd></div>
          <div><dt>Pages</dt><dd>{plural(status.pageCount, 'page')}{progress ? ` · ${progress.pendingReviewPages.toLocaleString()} waiting for a check` : ''}</dd></div>
        </dl>
        {status.consolidation?.status === 'failed' && <p className="error" role="alert">
          {describeRoutineFailure(status.consolidation, 'It runs again after the next midnight.')}
        </p>}
        {progress?.throughputWarning && <p className="memory-status-notice" role="status">
          The Wiki is changing faster than consolidation checks it ({progress.wikiChangesLastSevenDays.toLocaleString()} pages changed and {progress.pagesReviewedLastSevenDays.toLocaleString()} checked in the last 7 days). Checking everything takes at least {plural(progress.estimatedCatchUpDays, 'more night')} at the nightly limit; pages stay usable meanwhile.
        </p>}
        {status.consolidation?.embeddingUnavailable && <p className="memory-status-notice" role="status">The embedding provider did not answer during the latest run, so related pages were found by wording only. The next night’s run tries it again; if this repeats, an Administrator should check the embedding provider in Settings → Connections.</p>}
        <details className="memory-status-details">
          <summary>Details</summary>
          {progress && <p>Wiki revision {progress.currentRevision.toLocaleString()}, consolidated through {progress.lastConsolidatedRevision.toLocaleString()} · {progress.dirtyIndexPages.toLocaleString()} pages to re-index · {progress.embeddedPages.toLocaleString()} embedded{progress.lastFullSweepAt ? ` · every page last checked by ${formatDateTime(progress.lastFullSweepAt)}` : ''} · unchanged pages are rechecked every {status.consolidationAssuranceDays} days.</p>}
          {status.consolidation && <p>Latest run: {plural(status.consolidation.processedCount, 'page')} checked · {status.consolidation.databasePages.toLocaleString()} of {(status.consolidation.databasePageLimit ?? 0).toLocaleString()} pages compared without a model · {plural(status.consolidation.candidateCount, 'candidate')} · {status.consolidation.ambiguousCount.toLocaleString()} kept unchanged because the plan was uncertain · {plural(status.consolidation.attempts, 'failed attempt')} · {status.consolidation.consolidationComplete ? 'this pass is complete' : 'this pass continues tomorrow'}.</p>}
        </details>
      </section>}

      <section aria-labelledby="memory-status-changes" className={`${workspaceClasses.surface} memory-status-section`}>
        <WorkspaceSurfaceHeader
          description="Every change to a Wiki page, by the curator, consolidation or a restore, keeps the version it replaced. Open a change to see what it did, and restore the earlier version if it was wrong."
          title="Recent Wiki changes" titleId="memory-status-changes" />
        <RecentWikiChanges agentId={agent.id} key={`changes-${agent.id}`} onRestored={reload} openPage={openPage} request={request} revision={requestsRevision} />
      </section>

      <MemoryIndexPanel agentId={agent.id} key={agent.id} onSettled={refresh} openConversation={showConversation} request={request} />
    </WorkspaceBody>
  </>
}
