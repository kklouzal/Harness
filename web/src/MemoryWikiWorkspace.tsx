import { lazy, memo, useEffect, useRef, useState, type Dispatch, type RefObject, type SetStateAction } from 'react'
import type { WikiLinks } from './wikiNavigation.ts'
import {
  startWikiDirectoryRead,
  startWikiLinksRead,
  startWikiMaintenanceRead,
  startWikiPageRead,
  type WikiRequestEnvironment,
} from './memoryWikiRequests.ts'
import { api } from './appApi.ts'
import type { Agent, MemoryMaintenanceStatus, MemoryWikiPage, MemoryWikiPageSummary } from './appTypes.ts'
import type { WorkspaceNavigation } from './workspaceNavigation.ts'
import { LazyView } from './ViewLoading.tsx'

const MemoryWikiPanel = lazy(() => import('./MemoryWikiPanel.tsx').then((module) => ({ default: module.MemoryWikiPanel })))

type MemoryWikiWorkspaceProps = {
  /** Whether the Memory Wiki view is shown. Requests run only while shown; the
   * search and directory position survive switching to another view. */
  active: boolean
  selectedAgent: Agent | null
  selectedAgentId: string | null
  selectedWikiPageId: string | null
  setSelectedWikiPageId: Dispatch<SetStateAction<string | null>>
  /** Same-tab navigation restore; its page id is consumed by the first matching list. */
  initialWorkspaceNavigationRef: RefObject<WorkspaceNavigation | null>
}

/** Owner of Memory Wiki directory, page and maintenance requests. */
export const MemoryWikiWorkspace = memo(function MemoryWikiWorkspace({
  active, selectedAgent, selectedAgentId, selectedWikiPageId, setSelectedWikiPageId, initialWorkspaceNavigationRef,
}: MemoryWikiWorkspaceProps) {
  const [wikiQueryInput, setWikiQueryInput] = useState('')
  const [wikiQuery, setWikiQuery] = useState('')
  const [wikiAfter, setWikiAfter] = useState<string | null>(null)
  const [wikiNext, setWikiNext] = useState<string | null>(null)
  const wikiCursorHistory = useRef<Array<string | null>>([])
  const wikiPageNavigationPending = useRef(false)
  const wikiDirectoryOwner = useRef('')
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

  useEffect(() => {
    wikiListGenerationRef.current++
    wikiPageGenerationRef.current++
    setWikiQueryInput('')
    setWikiQuery('')
    setWikiPages([])
    setSelectedWikiPageId(null)
    setSelectedWikiPage(null)
    setWikiLinks(null)
    setWikiLoading(false)
    setWikiPageLoading(false)
    setWikiError(null)
    setWikiMaintenance(null)
    setWikiMaintenanceUnavailable(false)
  }, [selectedAgentId])

  // Every request effect reads this render's values; each effect re-runs only
  // when its own dependencies change, exactly as when the bodies were inline.
  const requestEnvironment: WikiRequestEnvironment = {
    active, selectedAgentId, selectedWikiPageId, selectedWikiPage, wikiQuery, wikiAfter, wikiDirectoryOwner,
    wikiCursorHistory, wikiPageNavigationPending, wikiListGenerationRef, wikiPageGenerationRef,
    initialWorkspaceNavigationRef, api, setWikiMaintenance, setWikiMaintenanceUnavailable, setWikiLoading,
    setWikiPageLoading, setWikiPages, setSelectedWikiPageId, setSelectedWikiPage, setWikiLinks, setWikiError,
    setWikiAfter, setWikiNext,
  }
  useEffect(() => startWikiMaintenanceRead(requestEnvironment), [active, selectedAgentId, wikiMaintenanceRefresh])

  useEffect(() => startWikiDirectoryRead(requestEnvironment), [active, selectedAgentId, wikiQuery, wikiRefresh, wikiAfter])

  useEffect(() => startWikiPageRead(requestEnvironment), [active, selectedAgentId, selectedWikiPageId])

  useEffect(() => startWikiLinksRead(requestEnvironment), [active, selectedAgentId, selectedWikiPage])

  if (!active) return null
  return (
    <LazyView label="Memory Wiki">
      <MemoryWikiPanel
        selectedAgent={selectedAgent}
        selectedWikiPage={selectedWikiPage}
        selectedWikiPageId={selectedWikiPageId}
        setSelectedWikiPageId={setSelectedWikiPageId}
        setWikiAfter={setWikiAfter}
        setWikiLoading={setWikiLoading}
        setWikiMaintenanceRefresh={setWikiMaintenanceRefresh}
        setWikiNext={setWikiNext}
        setWikiQuery={setWikiQuery}
        setWikiQueryInput={setWikiQueryInput}
        setWikiRefresh={setWikiRefresh}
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
      />
    </LazyView>
  )
})
