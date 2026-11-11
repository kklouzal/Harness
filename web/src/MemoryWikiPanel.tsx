import { useCallback, type Dispatch, type RefObject, type SetStateAction } from 'react'
import { maintenanceFailureLabel } from './wikiMaintenanceLabels.ts'
import { browseWikiTopic, showNextWikiTopics, showPreviousWikiTopics } from './memoryWikiRequests.ts'
import type { WikiLinks } from './wikiNavigation.ts'
import { WikiTopicTree } from './WikiTopicTree.tsx'
import { MemoryIndexPanel } from './MemoryIndexPanel.tsx'
import { CurationRecoveryControl } from './CurationRecoveryControl.tsx'
import { describeCurationFailures } from './curationRecovery.ts'
import { MEMORY_WIKI_QUERY_MAX_LENGTH, normalizeMemoryWikiQuery } from './memoryWikiState.ts'
import { MessageBody } from './messageBody.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { api } from './appApi.ts'
import type { Agent, MemoryMaintenanceStatus, MemoryWikiPage, MemoryWikiPageSummary } from './appTypes.ts'
import {
  AgentSelector,
  CountBadge,
  WorkspaceBody,
  WorkspaceContent,
  WorkspaceEmptyState,
  WorkspaceFrame,
  WorkspaceHeader,
  WorkspaceRail,
} from './AppPrimitives.tsx'
import { formatDateTime } from './dateTime.ts'

export type MemoryWikiPanelProps = {
  agents: Agent[]
  loadingAgents: boolean
  selectAgent: (agentId: string) => void
  selectedAgent: Agent | null
  selectedWikiPage: MemoryWikiPage | null
  selectedWikiPageId: string | null
  wikiAfter: string | null
  wikiCursorHistory: RefObject<Array<string | null>>
  wikiError: string | null
  wikiLinks: WikiLinks | null
  wikiLoading: boolean
  wikiMaintenance: MemoryMaintenanceStatus | null
  wikiMaintenanceUnavailable: boolean
  wikiNext: string | null
  wikiPageLoading: boolean
  wikiPageNavigationPending: RefObject<boolean>
  wikiPages: MemoryWikiPageSummary[]
  wikiQuery: string
  wikiQueryInput: string
  setSelectedWikiPageId: Dispatch<SetStateAction<string | null>>
  setWikiAfter: Dispatch<SetStateAction<string | null>>
  setWikiLoading: Dispatch<SetStateAction<boolean>>
  setWikiMaintenanceRefresh: Dispatch<SetStateAction<number>>
  setWikiNext: Dispatch<SetStateAction<string | null>>
  setWikiQuery: Dispatch<SetStateAction<string>>
  setWikiQueryInput: Dispatch<SetStateAction<string>>
  setWikiRefresh: Dispatch<SetStateAction<number>>
}

/** Lazily loaded Memory Wiki view; all request state is owned by MemoryWikiWorkspace. */
export function MemoryWikiPanel({
  agents, loadingAgents, selectAgent, selectedAgent, selectedWikiPage, selectedWikiPageId, wikiAfter, wikiCursorHistory, wikiError, wikiLinks,
  wikiLoading, wikiMaintenance, wikiMaintenanceUnavailable, wikiNext, wikiPageLoading, wikiPageNavigationPending,
  wikiPages, wikiQuery, wikiQueryInput, setSelectedWikiPageId, setWikiAfter, setWikiLoading,
  setWikiMaintenanceRefresh, setWikiNext, setWikiQuery, setWikiQueryInput, setWikiRefresh,
}: MemoryWikiPanelProps) {
  // Identity-stable so the article's markdown is not re-parsed on panel updates.
  const paging = { wikiNext, wikiAfter, wikiCursorHistory, wikiPageNavigationPending, setWikiLoading, setWikiAfter, setWikiNext }
  const navigateWikiLink = useCallback((path: string) => setSelectedWikiPageId(`wiki:${path}`), [setSelectedWikiPageId])
  return (
    <WorkspaceFrame
      labelledBy="memory-wiki-title"
      railLabel="Wiki pages"
      selectionEmpty={!wikiPageLoading && !wikiLoading && !selectedWikiPage && !wikiError}
      view="memory-wiki"
      rail={(
        <WorkspaceRail className="memory-wiki-rail" labelledBy="memory-wiki-title">
          <WorkspaceHeader
            actions={<>
              {selectedAgent && <button disabled={wikiLoading} onClick={() => setWikiRefresh((value) => value + 1)} type="button">Refresh pages</button>}
              <CountBadge count={wikiPages.length} label={`${wikiPages.length} loaded wiki ${wikiPages.length === 1 ? 'page' : 'pages'}`} />
            </>}
            title="Memory Wiki"
            titleId="memory-wiki-title"
          />
          <AgentSelector agents={agents} id="wiki-agent" loading={loadingAgents} onSelect={selectAgent} selectedAgentId={selectedAgent?.id ?? null} />
          {selectedAgent && <MemoryIndexPanel agentId={selectedAgent.id} key={selectedAgent.id} request={api} />}
          {selectedAgent && <details className="wiki-maintenance" aria-label="Memory maintenance status">
            <summary><span><strong>Maintenance</strong><small>{wikiMaintenance ? `${wikiMaintenance.pageCount} pages · ${wikiMaintenance.dreamBacklog} awaiting review` : wikiMaintenanceUnavailable ? 'Unavailable' : 'Loading…'}</small></span></summary>
            <div className="wiki-maintenance-body">
              <button className="wiki-maintenance-refresh" onClick={() => setWikiMaintenanceRefresh((value) => value + 1)} type="button">Refresh status</button>
              {wikiMaintenance?.curation && <div className="wiki-curation-status">
                <strong>Curation · {wikiMaintenance.curation.state.replaceAll('_', ' ')}</strong>
                <small>{wikiMaintenance.curation.readyExplicit} due explicit edits · {wikiMaintenance.curation.readyDream} due Dream candidates · {wikiMaintenance.curation.processing} processing · {wikiMaintenance.curation.delayed} delayed · {wikiMaintenance.curation.failed} failed</small>
                <small>Due work may still be behind an earlier ordered edit. {wikiMaintenance.curation.oldestReadyAt ? `Oldest due: ${formatDateTime(wikiMaintenance.curation.oldestReadyAt)}. ` : ''}{wikiMaintenance.curation.nextRetryAt ? `Next retry eligibility: ${formatDateTime(wikiMaintenance.curation.nextRetryAt)}.` : ''}</small>
                {wikiMaintenance.curation.state === 'ordered_head_backoff' && wikiMaintenance.curation.headLastError && <small>
                  Ordered head last failed: {maintenanceFailureLabel(wikiMaintenance.curation.headLastError)}.{wikiMaintenance.curation.headLastError === 'provider_unavailable' ? ' The curator provider is unavailable: requests stay pending without using their attempt budget and retry at most every 15 minutes until it recovers.' : ''}
                </small>}
                <small>{wikiMaintenance.curation.applied} applied · {wikiMaintenance.curation.alreadyRepresented} already represented · {wikiMaintenance.curation.notRetained} explicitly not retained. Legacy completed work may lack these dispositions.</small>
                {wikiMaintenance.curation.failed > 0 && <small className="error">
                  Failed: {describeCurationFailures(wikiMaintenance.curation.failedErrors) || wikiMaintenance.curation.failed}. Failed requests are not retried automatically; correct the cause, then requeue them explicitly.
                </small>}
              </div>}
              <CurationRecoveryControl agentId={selectedAgent.id} failed={wikiMaintenance?.curation?.failed ?? 0} key={selectedAgent.id}
                onSettled={() => setWikiMaintenanceRefresh((value) => value + 1)} request={api} />
              {wikiMaintenance && <>
              <small>Dreaming · {wikiMaintenance.dream?.status ?? 'not started'}{wikiMaintenance.dream ? ` · ${wikiMaintenance.dream.providerCalls} calls (one source chunk per quantum) · last ${wikiMaintenance.dream.lastSucceededAt ? formatDateTime(wikiMaintenance.dream.lastSucceededAt) : 'never'} · next ${formatDateTime(wikiMaintenance.dream.nextDueAt)}` : ''}</small>
              <small>Consolidation · {wikiMaintenance.consolidation?.status ?? 'not started'}{wikiMaintenance.consolidation ? ` · ${wikiMaintenance.consolidation.providerCalls}/${wikiMaintenance.consolidation.callLimit} calls · ${wikiMaintenance.consolidation.consolidationComplete ? 'snapshot complete' : 'snapshot in progress'} · last ${wikiMaintenance.consolidation.lastSucceededAt ? formatDateTime(wikiMaintenance.consolidation.lastSucceededAt) : 'never'} · next ${formatDateTime(wikiMaintenance.consolidation.nextDueAt)}` : ''}</small>
              {wikiMaintenance.consolidationProgress && <small className={wikiMaintenance.consolidationProgress.throughputWarning ? 'error' : undefined}>
                Revision {wikiMaintenance.consolidationProgress.lastConsolidatedRevision}/{wikiMaintenance.consolidationProgress.currentRevision} · {wikiMaintenance.consolidationProgress.pendingReviewPages} pages pending · {wikiMaintenance.consolidationProgress.dirtyIndexPages} routing indexes pending · {wikiMaintenance.consolidationProgress.embeddedPages} embedded · minimum budget windows, not an ETA: {wikiMaintenance.consolidationProgress.estimatedCatchUpDays} day{wikiMaintenance.consolidationProgress.estimatedCatchUpDays === 1 ? '' : 's'}
              </small>}
              <small>{wikiMaintenance.activeDreamTranscripts} active transcripts · {wikiMaintenance.pendingDreamPages} open pages ({wikiMaintenance.delayedDreamPages} age-gated) · stages {wikiMaintenance.stageOnePages}/{wikiMaintenance.stageTwoPages}/{wikiMaintenance.stageThreePages}</small>
              <small>Messages become eligible {wikiMaintenance.messageAgeHours} hours after their turn completes. Dreaming and consolidation start after midnight{wikiMaintenance.maintenanceTimeZone ? `, ${wikiMaintenance.maintenanceTimeZone} time` : ''}; each later stage waits for the next night.</small>
              {wikiMaintenance.unprocessableDreamMessages > 0 && <small>{wikiMaintenance.unprocessableDreamMessages} message{wikiMaintenance.unprocessableDreamMessages === 1 ? '' : 's'} could not be reviewed and stay in ordinary memory</small>}
              {wikiMaintenance.transcripts.length > 0 && <details>
                <summary>{wikiMaintenance.transcripts.length} transcript{wikiMaintenance.transcripts.length === 1 ? '' : 's'} with review work</summary>
                {wikiMaintenance.transcripts.map((transcript) => <small key={transcript.conversationId}>
                  {transcript.title} · {transcript.backlogMessages} messages · {transcript.openPages} pages · stages {transcript.stageOnePages}/{transcript.stageTwoPages}/{transcript.stageThreePages}{transcript.activeStatus ? ` · ${transcript.activeStatus}` : ''}{transcript.nextEligibleAt ? ` · next ${formatDateTime(transcript.nextEligibleAt)}` : ''}
                </small>)}
              </details>}
              {wikiMaintenance.dream && <small>{wikiMaintenance.dream.processedCount} stage-message reviews completed · {wikiMaintenance.dream.attempts} consecutive failed attempts</small>}
              {wikiMaintenance.consolidation && <small>{wikiMaintenance.consolidation.processedCount} pages reviewed · {wikiMaintenance.consolidation.databasePages}/{wikiMaintenance.consolidation.databasePageLimit} database-only pages · {wikiMaintenance.consolidation.candidateCount} candidates · {wikiMaintenance.consolidation.chunkCount} bounded chunks · {wikiMaintenance.consolidation.ambiguousCount} retained conservatively · {wikiMaintenance.consolidation.attempts} failed attempts{wikiMaintenance.consolidation.embeddingUnavailable ? ' · semantic routing unavailable this window' : ''}</small>}
              {wikiMaintenance.consolidationProgress?.lastFullSweepAt && <small>Last full assurance sweep {formatDateTime(wikiMaintenance.consolidationProgress.lastFullSweepAt)} · unchanged pages rotate every {wikiMaintenance.consolidationAssuranceDays} days.</small>}
              {wikiMaintenance.dream?.lastError && <small className="error" title={wikiMaintenance.dream.lastError}>Dreaming · {maintenanceFailureLabel(wikiMaintenance.dream.lastError)}</small>}
              {wikiMaintenance.consolidation?.lastError && <small className="error" title={wikiMaintenance.consolidation.lastError}>Consolidation · {maintenanceFailureLabel(wikiMaintenance.consolidation.lastError)}</small>}
              </>}
            </div>
          </details>}
          <form className="wiki-search" onSubmit={(event) => {
            event.preventDefault()
            setWikiQuery(normalizeMemoryWikiQuery(wikiQueryInput))
          }}>
            <label htmlFor="wiki-search">Search pages</label>
            <div><input disabled={!selectedAgent} id="wiki-search" maxLength={MEMORY_WIKI_QUERY_MAX_LENGTH} value={wikiQueryInput} onChange={(event) => setWikiQueryInput(event.target.value)} /><button disabled={!selectedAgent || wikiLoading} type="submit">Search</button></div>
          </form>
          <nav aria-busy={wikiLoading} aria-label="Wiki topics" className="wiki-topic-navigator">
            <div className="wiki-topic-heading"><strong>{wikiQuery ? 'Search results' : 'Topics'}</strong><small>{wikiPages.length} in this window</small></div>
            <div className={`${workspaceClasses.list} wiki-topic-list`}>
              {!selectedAgent && <p className="muted">Select an agent to browse its wiki.</p>}
              {selectedAgent && wikiLoading && <p className="muted" role="status">Loading pages…</p>}
              <WikiTopicTree pages={wikiPages} selected={selectedWikiPage?.id ?? selectedWikiPageId} select={setSelectedWikiPageId} />
              {selectedAgent && !wikiLoading && !wikiError && wikiPages.length === 0 && <p className="muted">{wikiAfter ? 'No more matching pages at this cursor.' : 'No matching Wiki pages.'}</p>}
            </div>
            <div className="wiki-topic-footer">
              <div className="wiki-pagination">
                <button type="button" disabled={!selectedAgent || wikiLoading || wikiCursorHistory.current.length === 0} onClick={() => showPreviousWikiTopics(paging)}>Previous topics</button>
                <button type="button" disabled={!selectedAgent || wikiLoading || !wikiNext} onClick={() => showNextWikiTopics(paging)}>Next topics</button>
              </div>
              {selectedAgent && <small>Folders are derived from page paths.</small>}
            </div>
          </nav>
        </WorkspaceRail>
      )}
    >
      <WorkspaceContent label="Memory wiki page">
        {wikiError && <p className="error wiki-error" role="alert">{wikiError}</p>}
        {wikiPageLoading && <WorkspaceEmptyState><p className="muted" role="status">Loading wiki page…</p></WorkspaceEmptyState>}
        {!wikiPageLoading && wikiLoading && !selectedWikiPage && <WorkspaceEmptyState announce description="Fetching this agent’s durable memory pages." title="Loading wiki pages…" />}
        {!wikiPageLoading && selectedWikiPage && <>
          <WorkspaceHeader eyebrow={selectedWikiPage.path} meta={`Updated ${formatDateTime(selectedWikiPage.updatedAt)}`} title={selectedWikiPage.title} titleId="wiki-page-title" />
          <WorkspaceBody as="article" className="wiki-page" labelledBy="wiki-page-title"><nav className="wiki-breadcrumbs" aria-label="Wiki topic path">{selectedWikiPage.path.split('/').map((segment, index, parts) => <button key={index} type="button" onClick={() => browseWikiTopic({ wikiCursorHistory, setWikiQueryInput, setWikiQuery, setWikiAfter }, parts.slice(0, index + 1).join('/'))}>{segment}</button>)}</nav>
            <MessageBody kind="wiki" content={selectedWikiPage.markdown} onWikiNavigate={navigateWikiLink} />
            <aside className="wiki-link-inspection" aria-label="Wiki organization and links">
              {!wikiLinks ? <small>Link and structure inspection is pending or unavailable; article content remains usable.</small> : <>
                {wikiLinks.lint.map((issue, index) => <p key={index}><strong>{issue.code}</strong>: {issue.message}</p>)}
                {wikiLinks.missingTargets.length > 0 && <p>Unresolved references: {wikiLinks.missingTargets.join(', ')}</p>}
                <strong>Linked from</strong>{wikiLinks.backlinks.map(link => <button type="button" key={link.id} onClick={() => setSelectedWikiPageId(link.id)}>{link.title} ({link.path})</button>)}
                {wikiLinks.backlinks.length === 0 && <small>No links found in the inspected window.</small>}
                {wikiLinks.incomplete && <small>Backlink scan reached its bound; this is not an exhaustive list.</small>}
              </>}
            </aside></WorkspaceBody>
        </>}
        {!wikiPageLoading && !wikiLoading && !selectedWikiPage && !wikiError && <WorkspaceEmptyState description="Choose a page from the list." title="No wiki page selected" />}
      </WorkspaceContent>
    </WorkspaceFrame>
  )
}
