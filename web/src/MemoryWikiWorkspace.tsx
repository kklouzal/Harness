import { memo, useEffect, useRef, useState, type Dispatch, type RefObject, type SetStateAction } from 'react'
import type { WikiLinks } from './wikiNavigation.ts'
import {
  startWikiDirectoryRead,
  startWikiLinksRead,
  startWikiMaintenanceRead,
  startWikiPageRead,
  type WikiRequestEnvironment,
} from './memoryWikiRequests.ts'
import { api } from './appApi.ts'
import type { AgentPlaces } from './agentPlaces.ts'
import type { Agent, MemoryMaintenanceStatus, MemoryWikiPage, MemoryWikiPageSummary } from './appTypes.ts'
import { resolveWikiAgentId } from './memoryWikiState.ts'
import { LazyView, splitView } from './ViewLoading.tsx'
import type { RelatedWikiSearch } from './RelatedWikiPages.tsx'

export const MemoryWikiPanel = splitView(() => import('./MemoryWikiPanel.tsx').then((module) => module.MemoryWikiPanel))

type MemoryWikiWorkspaceProps = {
  /** Whether the Memory Wiki view is shown. Requests run only while shown; the
   * search and directory position survive switching to another view. */
  active: boolean
  agents: Agent[]
  loadingAgents: boolean
  /** The agent list failed to load (not empty). */
  agentsLoadFailed?: boolean
  /** Seeds the Wiki's own agent when it has none; later Chat changes do not move it. */
  chatAgentId: string | null
  wikiAgentId: string | null
  setWikiAgentId: Dispatch<SetStateAction<string | null>>
  agentPlacesRef: RefObject<AgentPlaces>
  rememberWikiPage: (agentId: string, pageId: string) => void
  /** Shows a conversation in Chat (a subagent child inside its parent). */
  openConversation: (agentId: string, conversationId: string) => void
  /** Increments when another view asks for Memory status (a failed memory request in the attention summary). */
  statusRequest?: number
}

/** Owner of Memory Wiki directory, page and maintenance requests. */
export const MemoryWikiWorkspace = memo(function MemoryWikiWorkspace({
  active, agents, loadingAgents, agentsLoadFailed = false, chatAgentId, wikiAgentId: chosenAgentId, setWikiAgentId, agentPlacesRef, rememberWikiPage, openConversation,
  statusRequest = 0,
}: MemoryWikiWorkspaceProps) {
  // None until the agents have loaded, so no request can name a deleted agent. Inactive (no requests),
  // the choice is left unresolved: its first show after that takes the Chat agent of that moment.
  const selectedAgentId = loadingAgents ? null : active ? resolveWikiAgentId(chosenAgentId, agents, chatAgentId) : chosenAgentId
  const selectedAgent = agents.find((agent) => agent.id === selectedAgentId) ?? null
  useEffect(() => {
    if (!loadingAgents && selectedAgentId !== chosenAgentId) setWikiAgentId(selectedAgentId)
  }, [chosenAgentId, loadingAgents, selectedAgentId, setWikiAgentId])
  const [selectedWikiPageId, setSelectedWikiPageId] = useState<string | null>(null)
  // The status page replaces the article until a page is chosen; it survives agent changes and leaving the view.
  const [statusShown, setStatusShown] = useState(false)
  const [shownStatusRequest, setShownStatusRequest] = useState(statusRequest)
  if (shownStatusRequest !== statusRequest) {
    setShownStatusRequest(statusRequest)
    setStatusShown(true)
  }
  const [wikiQueryInput, setWikiQueryInput] = useState('')
  const [wikiQuery, setWikiQuery] = useState('')
  const [wikiRelated, setWikiRelated] = useState<RelatedWikiSearch | null>(null)
  const [wikiAfter, setWikiAfter] = useState<string | null>(null)
  const [wikiNext, setWikiNext] = useState<string | null>(null)
  const wikiCursorHistory = useRef<Array<string | null>>([])
  const wikiPageNavigationPending = useRef(false)
  const wikiDirectoryOwner = useRef('')
  const wikiDirectoryAfter = useRef<string | null>(null)
  const wikiPageRestore = useRef<string | null>(null)
  const [wikiLinks, setWikiLinks] = useState<WikiLinks | null>(null)
  const [wikiPages, setWikiPages] = useState<MemoryWikiPageSummary[]>([])
  const [selectedWikiPage, setSelectedWikiPage] = useState<MemoryWikiPage | null>(null)
  const [wikiLoading, setWikiLoading] = useState(false)
  const [wikiPageLoading, setWikiPageLoading] = useState(false)
  const [wikiRefresh, setWikiRefresh] = useState(0)
  const [wikiError, setWikiError] = useState<string | null>(null)
  const [wikiMaintenance, setWikiMaintenance] = useState<MemoryMaintenanceStatus | null>(null)
  const [wikiMaintenanceUnavailable, setWikiMaintenanceUnavailable] = useState(false)
  const [wikiMaintenanceRefresh, setWikiMaintenanceRefresh] = useState(0)
  const wikiListGenerationRef = useRef(0)
  const wikiPageGenerationRef = useRef(0)

  // Everything below belongs to one agent. Cleared during render, so no request effect can ever
  // pair the new agent with the previous agent's page or search.
  const [stateAgentId, setStateAgentId] = useState(selectedAgentId)
  if (stateAgentId !== selectedAgentId) {
    setStateAgentId(selectedAgentId)
    setWikiQueryInput('')
    setWikiQuery('')
    setWikiRelated(null)
    setWikiAfter(null)
    setWikiNext(null)
    setWikiPages([])
    setSelectedWikiPageId(null)
    setSelectedWikiPage(null)
    setWikiLinks(null)
    setWikiLoading(false)
    setWikiPageLoading(false)
    setWikiError(null)
    setWikiMaintenance(null)
    setWikiMaintenanceUnavailable(false)
  }
  useEffect(() => {
    wikiListGenerationRef.current++
    wikiPageGenerationRef.current++
  }, [selectedAgentId])

  // Every request effect reads this render's values; each effect re-runs only
  // when its own dependencies change, exactly as when the bodies were inline.
  const requestEnvironment: WikiRequestEnvironment = {
    active, selectedAgentId, selectedWikiPageId, selectedWikiPage, wikiQuery, wikiAfter, wikiDirectoryOwner,
    wikiDirectoryAfter, wikiPageRestore, wikiCursorHistory, wikiPageNavigationPending, wikiListGenerationRef, wikiPageGenerationRef,
    agentPlacesRef, rememberWikiPage, api, setWikiMaintenance, setWikiMaintenanceUnavailable, setWikiLoading,
    setWikiPageLoading, setWikiPages, setSelectedWikiPageId, setSelectedWikiPage, setWikiLinks, setWikiError,
    setWikiAfter, setWikiNext,
  }
  useEffect(() => startWikiMaintenanceRead(requestEnvironment), [active, selectedAgentId, wikiMaintenanceRefresh])

  useEffect(() => startWikiDirectoryRead(requestEnvironment), [active, selectedAgentId, wikiQuery, wikiRefresh, wikiAfter])

  useEffect(() => startWikiPageRead(requestEnvironment), [active, selectedAgentId, selectedWikiPageId, wikiRefresh])

  useEffect(() => startWikiLinksRead(requestEnvironment), [active, selectedAgentId, selectedWikiPage])

  if (!active) return null
  return (
    <LazyView label="Memory Wiki">
      <MemoryWikiPanel
        agents={agents}
        agentsLoadFailed={agentsLoadFailed}
        loadingAgents={loadingAgents}
        openConversation={openConversation}
        selectAgent={setWikiAgentId}
        selectedAgent={selectedAgent}
        selectedWikiPage={selectedWikiPage}
        selectedWikiPageId={selectedWikiPageId}
        setSelectedWikiPageId={setSelectedWikiPageId}
        setStatusShown={setStatusShown}
        statusShown={statusShown}
        setWikiAfter={setWikiAfter}
        setWikiLoading={setWikiLoading}
        setWikiMaintenanceRefresh={setWikiMaintenanceRefresh}
        setWikiNext={setWikiNext}
        setWikiQuery={setWikiQuery}
        setWikiQueryInput={setWikiQueryInput}
        setWikiRefresh={setWikiRefresh}
        setWikiRelated={setWikiRelated}
        wikiAfter={wikiAfter}
        wikiCursorHistory={wikiCursorHistory}
        wikiError={wikiError}
        wikiLinks={wikiLinks}
        wikiLoading={wikiLoading}
        wikiMaintenance={wikiMaintenance}
        wikiMaintenanceUnavailable={wikiMaintenanceUnavailable}
        wikiNext={wikiNext}
        wikiPageLoading={wikiPageLoading}
        wikiPageNavigationPending={wikiPageNavigationPending}
        wikiPages={wikiPages}
        wikiQuery={wikiQuery}
        wikiQueryInput={wikiQueryInput}
        wikiRelated={wikiRelated}
      />
    </LazyView>
  )
})
