import { useCallback, useRef, type Dispatch, type RefObject, type SetStateAction } from 'react'
import { useDiscardConfirmation, useLeaveGuard } from './DiscardChangesDialog.tsx'
import { useStableCallback } from './workspaceControls.ts'
import { SettingsDirtyContext } from './settingsDirty.ts'
import { browseWikiTopic, showNextWikiTopics, showPreviousWikiTopics } from './memoryWikiRequests.ts'
import { wikiLintLabel, type WikiLinks } from './wikiNavigation.ts'
import { PageHistory } from './WikiHistoryPanel.tsx'
import { RelatedWikiPages, type RelatedWikiSearch } from './RelatedWikiPages.tsx'
import { WikiTopicTree } from './WikiTopicTree.tsx'
import { MemoryRequestForm, MemoryStatusPage } from './MemoryStatusPage.tsx'
import { pageEditPrefix } from './memoryEdits.ts'
import { memoryAttentionCount, memoryStatusSummary } from './memoryStatus.ts'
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
import { focusIfDropped, focusableByScript, useFocusAfter } from './focusRestore.ts'

export type MemoryWikiPanelProps = {
  agents: Agent[]
  loadingAgents: boolean
  agentsLoadFailed: boolean
  openConversation: (agentId: string, conversationId: string) => void
  selectAgent: (agentId: string) => void
  selectedAgent: Agent | null
  selectedWikiPage: MemoryWikiPage | null
  selectedWikiPageId: string | null
  /** The status page is shown in place of an article. */
  statusShown: boolean
  setStatusShown: Dispatch<SetStateAction<boolean>>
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
  /** The last search the person sent, and the pages near it. */
  wikiRelated: RelatedWikiSearch | null
  setSelectedWikiPageId: Dispatch<SetStateAction<string | null>>
  setWikiAfter: Dispatch<SetStateAction<string | null>>
  setWikiLoading: Dispatch<SetStateAction<boolean>>
  setWikiMaintenanceRefresh: Dispatch<SetStateAction<number>>
  setWikiNext: Dispatch<SetStateAction<string | null>>
  setWikiQuery: Dispatch<SetStateAction<string>>
  setWikiQueryInput: Dispatch<SetStateAction<string>>
  setWikiRefresh: Dispatch<SetStateAction<number>>
  setWikiRelated: Dispatch<SetStateAction<RelatedWikiSearch | null>>
}

/** Lazily loaded Memory Wiki view; all request state is owned by MemoryWikiWorkspace. */
export function MemoryWikiPanel({
  agents, loadingAgents, agentsLoadFailed, openConversation, selectAgent, selectedAgent, selectedWikiPage, selectedWikiPageId, statusShown, setStatusShown, wikiAfter, wikiCursorHistory, wikiError, wikiLinks,
  wikiLoading, wikiMaintenance, wikiMaintenanceUnavailable, wikiNext, wikiPageLoading, wikiPageNavigationPending,
  wikiPages, wikiQuery, wikiQueryInput, wikiRelated, setSelectedWikiPageId, setWikiAfter, setWikiLoading,
  setWikiMaintenanceRefresh, setWikiNext, setWikiQuery, setWikiQueryInput, setWikiRefresh, setWikiRelated,
}: MemoryWikiPanelProps) {
  // The status request form and the article correction form are mutually exclusive.
  const dirty = useRef(false)
  const reportDraft = useCallback((_key: string, changed: boolean) => { dirty.current = changed }, [])
  const { confirmDiscard, dialog, dismiss } = useDiscardConfirmation()
  useLeaveGuard(() => dirty.current, dismiss)
  const changePage = useStableCallback((proceed: () => void) => confirmDiscard(dirty.current, proceed))
  // Directory reads replace an article but leave the status form mounted.
  const changeDirectory = (proceed: () => void) => statusShown ? proceed() : changePage(proceed)
  const paging = { wikiNext, wikiAfter, wikiCursorHistory, wikiPageNavigationPending, setWikiLoading, setWikiAfter, setWikiNext }
  // A read disables the directory's controls and replaces the article with the link that was pressed in it: the focus
  // returns to the control, or stays with the topics or the page.
  const focusAfterRead = useFocusAfter(wikiLoading || wikiPageLoading)
  const readDirectory = (proceed: () => void) => changeDirectory(() => {
    focusAfterRead(() => focusableByScript(document.querySelector('.wiki-topic-navigator')))
    proceed()
  })
  const keepPagePlace = () => {
    const page = () => focusableByScript(document.querySelector('.memory-wiki-content'))
    focusAfterRead(page)
    focusIfDropped(page, { preventScroll: true })
  }
  const selectPage = useStableCallback((id: string) => {
    if (!statusShown && id === selectedWikiPageId) return
    changePage(() => { keepPagePlace(); setStatusShown(false); setSelectedWikiPageId(id) })
  })
  const navigateWikiLink = useCallback((path: string) => selectPage(`wiki:${path}`), [selectPage])
  const refreshMaintenance = useCallback(() => setWikiMaintenanceRefresh((value) => value + 1), [setWikiMaintenanceRefresh])
  const attention = memoryAttentionCount(wikiMaintenance)
  const shownPageId = statusShown ? null : selectedWikiPage?.id ?? selectedWikiPageId
  const paged = Boolean(wikiNext || wikiAfter || wikiCursorHistory.current.length)
  const searchable = selectedAgent && (wikiPages.length > 0 || wikiQuery || wikiQueryInput || paged)
  const noAgents = !loadingAgents && !agentsLoadFailed && agents.length === 0
  return (
    <>{dialog}<WorkspaceFrame
      labelledBy="memory-wiki-title"
      railLabel="Wiki pages"
      selectionEmpty={!statusShown && !wikiPageLoading && !wikiLoading && !selectedWikiPage && !wikiError}
      view="memory-wiki"
      rail={(
        <WorkspaceRail className="memory-wiki-rail" labelledBy="memory-wiki-title">
          <WorkspaceHeader
            actions={<>
              {selectedAgent && <button disabled={wikiLoading} onClick={() => readDirectory(() => setWikiRefresh((value) => value + 1))} type="button">Refresh pages</button>}
            </>}
            title="Memory Wiki"
            titleId="memory-wiki-title"
          />
          <AgentSelector agents={agents} id="wiki-agent" loading={loadingAgents} onSelect={id => changePage(() => selectAgent(id))} selectedAgentId={selectedAgent?.id ?? null} />
          {selectedAgent && <button aria-current={statusShown ? 'true' : undefined} className={`rail-action memory-status-row${statusShown ? ' selected' : ''}`}
            onClick={() => { if (!statusShown) changePage(() => setStatusShown(true)) }} type="button">
            <span><strong>Memory status</strong><small>{memoryStatusSummary(wikiMaintenance, wikiMaintenanceUnavailable, Date.now())}</small></span>
            {attention > 0 && <CountBadge count={attention} label={`${attention} ${attention === 1 ? 'item needs' : 'items need'} attention`} />}
            <span className="row-arrow" aria-hidden="true">›</span>
          </button>}
          {searchable && <form className="wiki-search" onSubmit={(event) => {
            event.preventDefault()
            const next = normalizeMemoryWikiQuery(wikiQueryInput)
            const near = () => setWikiRelated(next ? { query: next, pages: null, error: null } : null)
            if (next !== wikiQuery) readDirectory(() => { setWikiQuery(next); near() })
            // The same search once more: a topic opened from a page's path, or related pages that could not be read.
            else if (wikiRelated?.query !== next || wikiRelated.error !== null) near()
            // Results belong to the directory. Keep it open on a phone until the user picks a page.
            event.stopPropagation()
          }}>
            <label htmlFor="wiki-search">Search pages</label>
            <div><input id="wiki-search" maxLength={MEMORY_WIKI_QUERY_MAX_LENGTH} placeholder="Title, path or text" type="search" value={wikiQueryInput} onChange={(event) => setWikiQueryInput(event.target.value)} /><button disabled={wikiLoading} type="submit">Search</button></div>
            {wikiQuery && <button className="wiki-search-clear" onClick={() => changeDirectory(() => {
              setWikiQueryInput(''); setWikiQuery('')
              document.getElementById('wiki-search')?.focus()
            })} type="button">Show all pages</button>}
          </form>}
          <nav aria-busy={wikiLoading} aria-label="Wiki topics" className="wiki-topic-navigator">
            <div className="wiki-topic-heading"><strong>{wikiQuery ? 'Search results' : 'Topics'}</strong><small role="status">{wikiPages.length} {wikiPages.length === 1 ? 'page' : 'pages'}{wikiNext || wikiAfter ? ' on this page' : ''}</small></div>
            <div className={`${workspaceClasses.list} wiki-topic-list`}>
              {!selectedAgent && !loadingAgents && <p className="muted">{noAgents ? 'No agents yet.' : agentsLoadFailed ? 'The agent list could not be read.' : 'Select an agent to browse its Wiki.'}</p>}
              {wikiError && <p className={statusShown ? 'error' : 'error wiki-rail-error'} role="alert">{wikiError}</p>}
              {selectedAgent && wikiLoading && <p className="muted" role="status">Loading pages…</p>}
              <WikiTopicTree searching={Boolean(wikiQuery)} pages={wikiPages} selected={shownPageId} select={selectPage} />
              {selectedAgent && !wikiLoading && !wikiError && wikiPages.length === 0 && <p className="muted">{wikiAfter ? 'No more pages.' : wikiQuery ? 'No page matches this search.'
                : <><span>No Wiki pages yet.</span> Open <strong>Memory status</strong> to ask this agent to remember something.</>}</p>}
              {selectedAgent && wikiQuery && wikiRelated?.query === wikiQuery && <RelatedWikiPages agentId={selectedAgent.id} listing={wikiLoading}
                request={api} search={wikiRelated} select={selectPage} selected={shownPageId} setSearch={setWikiRelated} />}
            </div>
            {paged && <div className="wiki-topic-footer">
              <div className="wiki-pagination">
                <button type="button" disabled={!selectedAgent || wikiLoading || wikiCursorHistory.current.length === 0} onClick={() => readDirectory(() => showPreviousWikiTopics(paging))}>Previous topics</button>
                <button type="button" disabled={!selectedAgent || wikiLoading || !wikiNext} onClick={() => readDirectory(() => showNextWikiTopics(paging))}>Next topics</button>
              </div>
            </div>}
          </nav>
        </WorkspaceRail>
      )}
    >
      <WorkspaceContent className="memory-wiki-content" label={statusShown ? 'Memory status' : 'Memory Wiki page'}>
        <SettingsDirtyContext value={reportDraft}>
        {statusShown && selectedAgent
          ? <MemoryStatusPage key={selectedAgent.id} agent={selectedAgent} openConversation={openConversation} openPage={navigateWikiLink} refresh={refreshMaintenance} request={api}
            status={wikiMaintenance} unavailable={wikiMaintenanceUnavailable} />
          : <>
        {wikiError && <p className="error wiki-error" role="alert">{wikiError}</p>}
        {wikiPageLoading && <WorkspaceEmptyState><p className="muted" role="status">Loading Wiki page…</p></WorkspaceEmptyState>}
        {!wikiPageLoading && wikiLoading && !selectedWikiPage && <WorkspaceEmptyState announce description="Fetching this agent’s durable memory pages." title="Loading wiki pages…" />}
        {!wikiPageLoading && selectedWikiPage && selectedAgent && <>
          <WorkspaceHeader eyebrow={selectedWikiPage.path} meta={`Updated ${formatDateTime(selectedWikiPage.updatedAt)}`} title={selectedWikiPage.title} titleId="wiki-page-title" />
          <WorkspaceBody as="article" className="wiki-page" labelledBy="wiki-page-title"><nav className="wiki-breadcrumbs" aria-label="Wiki topic path">{selectedWikiPage.path.split('/').map((segment, index, parts) => <button key={index} type="button" onClick={() => changeDirectory(() => { keepPagePlace(); browseWikiTopic({ wikiCursorHistory, setWikiQueryInput, setWikiQuery, setWikiAfter }, parts.slice(0, index + 1).join('/')) })}>{segment}</button>)}</nav>
            <MessageBody kind="wiki" content={selectedWikiPage.markdown} onWikiNavigate={navigateWikiLink} />
            <aside className="wiki-link-inspection" aria-label="Wiki organization and links">
              {!wikiLinks ? <small>Links to this page are still being checked, or the check is unavailable. The page itself is complete.</small> : <>
                {wikiLinks.lint.length > 0 && <div className="wiki-lint"><strong>Curator notes</strong>
                  <ul>{wikiLinks.lint.map((issue, index) => <li key={index}>{wikiLintLabel(issue)}</li>)}</ul>
                  <small>Notes about how the page is organized, not about its facts. The curator takes them into account the next time it edits the page.</small></div>}
                {wikiLinks.missingTargets.length > 0 && <p>Links to pages that do not exist: {wikiLinks.missingTargets.join(', ')}</p>}
                <strong>Linked from</strong>{wikiLinks.backlinks.map(link => <button type="button" key={link.id} onClick={() => selectPage(link.id)}>{link.title} ({link.path})</button>)}
                {wikiLinks.backlinks.length === 0 && <small>{wikiLinks.incomplete ? 'No other page was found linking here.' : 'No other page links here.'}</small>}
                {wikiLinks.incomplete && <small>Only part of the Wiki was checked for links, so this list may be incomplete.</small>}
              </>}
            </aside>
            <details className="wiki-page-request">
              <summary>Correct or forget something on this page</summary>
              <p className="muted">Pages are written by the curator, not edited by hand. Say what is wrong or what to remove; the curator updates the page, and Memory status shows what became of the request.</p>
              <MemoryRequestForm agentId={selectedAgent.id} initialAction="revise" key={selectedWikiPage.id}
                onQueued={refreshMaintenance} prefix={pageEditPrefix(selectedWikiPage.path, selectedWikiPage.title)} request={api} />
            </details>
            <PageHistory key={selectedWikiPage.id} pageId={selectedWikiPage.id} agentId={selectedAgent.id} request={api}
              refresh={() => changeDirectory(() => { keepPagePlace(); setWikiRefresh(value => value + 1); refreshMaintenance() })} />
          </WorkspaceBody>
        </>}
        {!wikiPageLoading && !wikiLoading && !selectedWikiPage && !wikiError && (selectedAgent && wikiPages.length === 0 && !wikiQuery && !wikiAfter
          ? <WorkspaceEmptyState description="Pages appear when the agent is told to remember something, when you send a request from Memory status, or after Dreaming has reviewed its conversations." title="This agent has no Wiki pages yet">
            <button onClick={() => { if (!statusShown) changePage(() => setStatusShown(true)) }} type="button">Open Memory status</button>
          </WorkspaceEmptyState>
          : <WorkspaceEmptyState
            description={selectedAgent && wikiPages.length === 0 ? (wikiAfter ? 'Use Previous topics to go back.' : 'Try a different search or choose Show all pages.')
              : selectedAgent ? 'Choose a page from the list.' : loadingAgents ? 'The Wiki will be ready shortly.' : agentsLoadFailed ? 'The agent list could not be read. Check your connection and choose Retry loading agents.' : noAgents ? 'Each agent has its own Wiki. Create an agent in Agents first.' : 'Select an agent to read its Wiki.'}
            title={selectedAgent && wikiPages.length === 0 ? (wikiAfter ? 'No more pages' : 'No matching pages')
              : selectedAgent ? 'No Wiki page selected' : loadingAgents ? 'Loading agents…' : agentsLoadFailed ? 'Agents could not be loaded' : noAgents ? 'No agents yet' : 'No agent selected'} />)}
          </>}
        </SettingsDirtyContext>
      </WorkspaceContent>
    </WorkspaceFrame></>
  )
}
