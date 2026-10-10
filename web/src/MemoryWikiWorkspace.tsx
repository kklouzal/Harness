import { lazy, memo, useEffect, useRef, useState, type Dispatch, type RefObject, type SetStateAction } from 'react'
import { decodeWikiDirectory, decodeWikiLinks, wikiPageEndpoint, type WikiDirectoryPage, type WikiLinks } from './wikiNavigation.ts'
import { reconcileMemoryWikiSelection } from './memoryWikiState.ts'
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

  useEffect(() => {
    if (!active || !selectedAgentId) {
      setWikiMaintenance(null)
      setWikiMaintenanceUnavailable(false)
      return
    }
    const controller = new AbortController()
    setWikiMaintenanceUnavailable(false)
    void api<MemoryMaintenanceStatus>(
      `/api/agents/${encodeURIComponent(selectedAgentId)}/memory-wiki/maintenance`,
      { signal: controller.signal },
    ).then((status) => {
      if (!controller.signal.aborted) setWikiMaintenance(status)
    }).catch((error) => {
      if (!controller.signal.aborted && (error as Error).name !== 'AbortError') {
        setWikiMaintenance(null)
        setWikiMaintenanceUnavailable(true)
      }
    })
    return () => controller.abort()
  }, [active, selectedAgentId, wikiMaintenanceRefresh])

  useEffect(() => {
    if (!active || !selectedAgentId) {
      wikiPageNavigationPending.current = false
      setWikiLoading(false)
      setWikiPageLoading(false)
      setWikiPages([])
      setSelectedWikiPageId(null)
      setSelectedWikiPage(null)
      setWikiLinks(null)
      return
    }
    const ownerKey = `${selectedAgentId}:${wikiQuery}`
    const changedOwner = wikiDirectoryOwner.current !== ownerKey
    const after = changedOwner ? null : wikiAfter
    if (changedOwner) {
      wikiDirectoryOwner.current = ownerKey
      wikiCursorHistory.current = []
      setWikiAfter(null)
    }
    wikiPageNavigationPending.current = true
    const agentId = selectedAgentId
    const generation = ++wikiListGenerationRef.current
    // Invalidate an old page immediately, including before React processes the
    // cleared selection. Late responses cannot restore it during a new list load.
    wikiPageGenerationRef.current++
    const controller = new AbortController()
    setWikiLoading(true)
    setWikiPages([])
    setSelectedWikiPageId(null)
    setSelectedWikiPage(null)
    setWikiLinks(null)
    setWikiPageLoading(false)
    setWikiError(null)
    const params = new URLSearchParams({ limit: '50' })
    if (wikiQuery) params.set('query', wikiQuery)
    if (after) params.set('after', after)
    setWikiNext(null)
    void api<WikiDirectoryPage>(
      `/api/agents/${encodeURIComponent(agentId)}/memory-wiki/directory?${params.toString()}`,
      { signal: controller.signal },
    ).then((value) => {
      if (controller.signal.aborted || wikiListGenerationRef.current !== generation) return
      const page = decodeWikiDirectory(value, after)
      const pages = page.pages
      const restored = initialWorkspaceNavigationRef.current
      const restoredWikiPageId = restored?.agentId === agentId ? restored.wikiPageId : null
      if (restoredWikiPageId && restored) restored.wikiPageId = null
      setWikiNext(page.nextCursor)
      setWikiPages(pages)
      setSelectedWikiPageId((current) => reconcileMemoryWikiSelection(restoredWikiPageId ?? current, pages))
    }).catch((error) => {
      if (!controller.signal.aborted && (error as Error).name !== 'AbortError' && wikiListGenerationRef.current === generation) {
        setWikiPages([])
        setSelectedWikiPageId(null)
        setSelectedWikiPage(null)
        setWikiLinks(null)
        setWikiError((error as Error).message)
      }
    }).finally(() => {
      if (!controller.signal.aborted && wikiListGenerationRef.current === generation) {
        wikiPageNavigationPending.current = false
        setWikiLoading(false)
      }
    })
    return () => controller.abort()
  }, [active, selectedAgentId, wikiQuery, wikiRefresh, wikiAfter])

  useEffect(() => {
    const generation = ++wikiPageGenerationRef.current
    if (!active || !selectedAgentId || !selectedWikiPageId) {
      setSelectedWikiPage(null)
      setWikiLinks(null)
      return
    }
    const controller = new AbortController()
    setWikiPageLoading(true)
    setSelectedWikiPage(null)
    setWikiLinks(null)
    setWikiError(null)
    void api<MemoryWikiPage>(
      wikiPageEndpoint(selectedAgentId, selectedWikiPageId),
      { signal: controller.signal },
    ).then((page) => {
      if (!controller.signal.aborted && wikiPageGenerationRef.current === generation) {
        setSelectedWikiPage(page)
      }
    }).catch((error) => {
      if (!controller.signal.aborted && (error as Error).name !== 'AbortError' && wikiPageGenerationRef.current === generation) {
        setSelectedWikiPage(null)
        setWikiLinks(null)
        setWikiError((error as Error).message)
      }
    }).finally(() => {
      if (!controller.signal.aborted && wikiPageGenerationRef.current === generation) setWikiPageLoading(false)
    })
    return () => controller.abort()
  }, [active, selectedAgentId, selectedWikiPageId])

  useEffect(() => {
    setWikiLinks(null)
    if (!active || !selectedAgentId || !selectedWikiPage) return
    const controller = new AbortController()
    const page = selectedWikiPage
    const generation = wikiPageGenerationRef.current
    void api<WikiLinks>(`/api/agents/${encodeURIComponent(selectedAgentId)}/memory-wiki/pages/${encodeURIComponent(page.id)}/links`,
      { signal: controller.signal }).then(value => {
      if (!controller.signal.aborted && wikiPageGenerationRef.current === generation && value.updatedAt === page.updatedAt)
        setWikiLinks(decodeWikiLinks(value))
    }).catch(() => { /* The article stays usable; no claim of complete link inspection. */ })
    return () => controller.abort()
  }, [active, selectedAgentId, selectedWikiPage])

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
