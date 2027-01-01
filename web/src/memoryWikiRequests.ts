import type { Dispatch, SetStateAction } from 'react'
import { api as defaultApi } from './appApi.ts'
import type { MemoryMaintenanceStatus, MemoryWikiPage, MemoryWikiPageSummary } from './appTypes.ts'
import type { AgentPlaces } from './agentPlaces.ts'
import { decodeMemoryMaintenanceStatus, keepMemoryWikiSelection, reconcileMemoryWikiSelection } from './memoryWikiState.ts'
import { decodeWikiDirectory, decodeWikiLinks, decodeWikiPage, wikiPageEndpoint, type WikiDirectoryPage, type WikiLinks } from './wikiNavigation.ts'

type Setter<T> = Dispatch<SetStateAction<T>>

/** Memory Wiki owner state read and written by its request effects. Generation
 * refs advance synchronously so a late response is rejected even before React
 * runs the superseded effect's cleanup. */
export type WikiRequestEnvironment = {
  active: boolean
  selectedAgentId: string | null
  selectedWikiPageId: string | null
  selectedWikiPage: MemoryWikiPage | null
  wikiQuery: string
  wikiAfter: string | null
  /** `${agentId}:${query}` of the directory whose cursors are in use. */
  wikiDirectoryOwner: { current: string }
  /** The cursor of the directory page last read for that owner. */
  wikiDirectoryAfter: { current: string | null }
  /** The page an agent change should reopen once its directory arrives. */
  wikiPageRestore: { current: string | null }
  wikiCursorHistory: { current: Array<string | null> }
  wikiPageNavigationPending: { current: boolean }
  wikiListGenerationRef: { current: number }
  wikiPageGenerationRef: { current: number }
  agentPlacesRef: { readonly current: AgentPlaces }
  rememberWikiPage: (agentId: string, pageId: string) => void
  api: typeof defaultApi
  setWikiMaintenance: Setter<MemoryMaintenanceStatus | null>
  setWikiMaintenanceUnavailable: Setter<boolean>
  setWikiLoading: Setter<boolean>
  setWikiPageLoading: Setter<boolean>
  setWikiPages: Setter<MemoryWikiPageSummary[]>
  setSelectedWikiPageId: Setter<string | null>
  setSelectedWikiPage: Setter<MemoryWikiPage | null>
  setWikiLinks: Setter<WikiLinks | null>
  setWikiError: Setter<string | null>
  setWikiAfter: Setter<string | null>
  setWikiNext: Setter<string | null>
}

/** Maintenance status for the shown agent; failures mark it unavailable, never empty.
 * Effect body for deps [active, selectedAgentId, wikiMaintenanceRefresh]; returns the abort cleanup. */
export function startWikiMaintenanceRead(environment: WikiRequestEnvironment): (() => void) | undefined {
  const { active, selectedAgentId, api, setWikiMaintenance, setWikiMaintenanceUnavailable } = environment
  if (!active || !selectedAgentId) {
    setWikiMaintenance(null)
    setWikiMaintenanceUnavailable(false)
    return
  }
  const controller = new AbortController()
  setWikiMaintenanceUnavailable(false)
  void api<unknown>(
    `/api/agents/${encodeURIComponent(selectedAgentId)}/memory-wiki/maintenance`,
    { signal: controller.signal },
  ).then((value) => {
    // A malformed status is reported like an unavailable one.
    if (!controller.signal.aborted) setWikiMaintenance(decodeMemoryMaintenanceStatus(value))
  }).catch((error) => {
    if (!controller.signal.aborted && (error as Error).name !== 'AbortError') {
      setWikiMaintenance(null)
      setWikiMaintenanceUnavailable(true)
    }
  })
  return () => controller.abort()
}

/** One bounded directory page. Starting a different listing invalidates any page/link read at once;
 * re-reading the same one leaves what is shown. A cursor from another agent or query is never transmitted.
 * Effect body for deps [active, selectedAgentId, wikiQuery, wikiRefresh, wikiAfter]; returns the abort cleanup. */
export function startWikiDirectoryRead(environment: WikiRequestEnvironment): (() => void) | undefined {
  const { active, selectedAgentId, wikiQuery, wikiAfter, wikiDirectoryOwner, wikiCursorHistory, wikiDirectoryAfter, wikiPageRestore, wikiPageNavigationPending, wikiListGenerationRef, wikiPageGenerationRef, agentPlacesRef, api, setWikiLoading, setWikiPageLoading, setWikiPages, setSelectedWikiPageId, setSelectedWikiPage, setWikiLinks, setWikiError, setWikiAfter, setWikiNext } = environment
  if (!active || !selectedAgentId) {
    wikiPageNavigationPending.current = false
    setWikiLoading(false)
    setWikiPageLoading(false)
    // The listing, position and open page survive leaving the view.
    if (!selectedAgentId) {
      setWikiPages([])
      setSelectedWikiPageId(null)
      setSelectedWikiPage(null)
      setWikiLinks(null)
    }
    return
  }
  const ownerKey = `${selectedAgentId}:${wikiQuery}`
  const changedOwner = wikiDirectoryOwner.current !== ownerKey
  const after = changedOwner ? null : wikiAfter
  const sameListing = !changedOwner && wikiDirectoryAfter.current === after
  if (!wikiDirectoryOwner.current.startsWith(`${selectedAgentId}:`))
    wikiPageRestore.current = agentPlacesRef.current[selectedAgentId]?.wikiPage ?? null
  wikiDirectoryAfter.current = after
  if (changedOwner) {
    wikiDirectoryOwner.current = ownerKey
    wikiCursorHistory.current = []
    setWikiAfter(null)
  }
  wikiPageNavigationPending.current = true
  const agentId = selectedAgentId
  const generation = ++wikiListGenerationRef.current
  const controller = new AbortController()
  setWikiLoading(true)
  if (!sameListing) {
    // Invalidate an old page immediately, including before React processes the
    // cleared selection. Late responses cannot restore it during a new list load.
    wikiPageGenerationRef.current++
    setWikiPages([])
    setSelectedWikiPageId(null)
    setSelectedWikiPage(null)
    setWikiLinks(null)
    setWikiPageLoading(false)
    setWikiNext(null)
  }
  setWikiError(null)
  const params = new URLSearchParams({ limit: '50' })
  if (wikiQuery) params.set('query', wikiQuery)
  if (after) params.set('after', after)
  void api<WikiDirectoryPage>(
    `/api/agents/${encodeURIComponent(agentId)}/memory-wiki/directory?${params.toString()}`,
    { signal: controller.signal },
  ).then((value) => {
    if (controller.signal.aborted || wikiListGenerationRef.current !== generation) return
    const page = decodeWikiDirectory(value, after)
    const pages = page.pages
    const restore = wikiPageRestore.current
    wikiPageRestore.current = null
    setWikiNext(page.nextCursor)
    setWikiPages(pages)
    setSelectedWikiPageId((current) => sameListing && !restore
      // A search without results may have a related page open.
      ? wikiQuery && current ? current : keepMemoryWikiSelection(current, pages)
      : reconcileMemoryWikiSelection(restore ?? current, pages))
  }).catch((error) => {
    if (!controller.signal.aborted && (error as Error).name !== 'AbortError' && wikiListGenerationRef.current === generation) {
      // A failed re-read leaves what is already shown, beside the error.
      if (!sameListing) {
        setWikiPages([])
        setSelectedWikiPageId(null)
        setSelectedWikiPage(null)
        setWikiLinks(null)
      }
      setWikiError((error as Error).message)
    }
  }).finally(() => {
    if (!controller.signal.aborted && wikiListGenerationRef.current === generation) {
      wikiPageNavigationPending.current = false
      setWikiLoading(false)
    }
  })
  return () => controller.abort()
}

/** The selected article. Its generation also fences link inspection.
 * Effect body for deps [active, selectedAgentId, selectedWikiPageId, wikiRefresh]; returns the abort cleanup. */
export function startWikiPageRead(environment: WikiRequestEnvironment): (() => void) | undefined {
  const { active, selectedAgentId, selectedWikiPageId, wikiPageGenerationRef, rememberWikiPage, api, setWikiPageLoading, setSelectedWikiPage, setWikiLinks, setWikiError } = environment
  const generation = ++wikiPageGenerationRef.current
  if (!active || !selectedAgentId || !selectedWikiPageId) {
    // A superseded read's completion no longer owns the loading state.
    setWikiPageLoading(false)
    setSelectedWikiPage(null)
    setWikiLinks(null)
    return
  }
  const controller = new AbortController()
  setWikiPageLoading(true)
  setSelectedWikiPage(null)
  setWikiLinks(null)
  setWikiError(null)
  const selection = selectedWikiPageId
  const agentId = selectedAgentId
  void api<unknown>(
    wikiPageEndpoint(agentId, selection),
    { signal: controller.signal },
  ).then((value) => {
    if (!controller.signal.aborted && wikiPageGenerationRef.current === generation) {
      const page = decodeWikiPage(value, selection)
      setSelectedWikiPage(page)
      rememberWikiPage(agentId, page.id)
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
}

/** Link inspection for the displayed article version; failures leave the article usable.
 * Effect body for deps [active, selectedAgentId, selectedWikiPage]; returns the abort cleanup. */
export function startWikiLinksRead(environment: WikiRequestEnvironment): (() => void) | undefined {
  const { active, selectedAgentId, selectedWikiPage, wikiPageGenerationRef, api, setWikiLinks } = environment
  setWikiLinks(null)
  if (!active || !selectedAgentId || !selectedWikiPage) return
  const controller = new AbortController()
  const page = selectedWikiPage
  const generation = wikiPageGenerationRef.current
  void api<unknown>(`/api/agents/${encodeURIComponent(selectedAgentId)}/memory-wiki/pages/${encodeURIComponent(page.id)}/links`,
    { signal: controller.signal }).then(value => {
    if (controller.signal.aborted || wikiPageGenerationRef.current !== generation) return
    // Validate the whole response before reading its version.
    const links = decodeWikiLinks(value)
    if (links.updatedAt === page.updatedAt) setWikiLinks(links)
  }).catch(() => { /* The article stays usable; no claim of complete link inspection. */ })
  return () => controller.abort()
}

export type WikiPagingEnvironment = Pick<WikiRequestEnvironment,
  'wikiAfter' | 'wikiCursorHistory' | 'wikiPageNavigationPending' | 'setWikiLoading' | 'setWikiAfter' | 'setWikiNext'> & {
  wikiNext: string | null
}

/** Previous directory page; a second click before React renders is ignored. */
export function showPreviousWikiTopics({ wikiCursorHistory, wikiPageNavigationPending, setWikiLoading, setWikiAfter }: WikiPagingEnvironment): void {
  if (!wikiPageNavigationPending.current && wikiCursorHistory.current.length) { wikiPageNavigationPending.current = true; setWikiLoading(true); setWikiAfter(wikiCursorHistory.current.pop() ?? null) }
}

/** Next directory page; a second click before React renders cannot push a duplicate cursor. */
export function showNextWikiTopics({ wikiNext, wikiAfter, wikiCursorHistory, wikiPageNavigationPending, setWikiLoading, setWikiAfter, setWikiNext }: WikiPagingEnvironment): void {
  if (wikiNext && !wikiPageNavigationPending.current) { wikiPageNavigationPending.current = true; setWikiLoading(true); wikiCursorHistory.current.push(wikiAfter); setWikiAfter(wikiNext); setWikiNext(null) }
}

/** Searches a topic path from the breadcrumb, starting at its first directory page. */
export function browseWikiTopic({ wikiCursorHistory, setWikiQueryInput, setWikiQuery, setWikiAfter }: {
  wikiCursorHistory: { current: Array<string | null> }
  setWikiQueryInput: Setter<string>
  setWikiQuery: Setter<string>
  setWikiAfter: Setter<string | null>
}, path: string): void {
  wikiCursorHistory.current = []; setWikiQueryInput(path); setWikiQuery(path); setWikiAfter(null)
}
