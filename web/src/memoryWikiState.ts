export const MEMORY_WIKI_QUERY_MAX_LENGTH = 200

export type MemoryWikiSummary = {
  id: string
  path: string
  title: string
  createdAt: string
  updatedAt: string
}

export type MemoryWikiListState = {
  agentId: string | null
  pages: MemoryWikiSummary[]
  selectedPageId: string | null
  status: 'empty' | 'loading' | 'ready' | 'error'
  error: string | null
}

export function normalizeMemoryWikiQuery(input: string): string {
  return input.trim().slice(0, MEMORY_WIKI_QUERY_MAX_LENGTH)
}

export function resetMemoryWikiState(agentId: string | null): MemoryWikiListState {
  return { agentId, pages: [], selectedPageId: null, status: 'empty', error: null }
}

export function beginMemoryWikiList(agentId: string): MemoryWikiListState {
  return { ...resetMemoryWikiState(agentId), status: 'loading' }
}

export function reconcileMemoryWikiSelection(
  current: string | null,
  pages: readonly MemoryWikiSummary[],
): string | null {
  return current && pages.some((page) => page.id === current) ? current : pages[0]?.id ?? null
}

export function completeMemoryWikiList(
  state: MemoryWikiListState,
  agentId: string,
  pages: MemoryWikiSummary[],
): MemoryWikiListState {
  if (state.agentId !== agentId) return state
  return {
    agentId,
    pages,
    selectedPageId: reconcileMemoryWikiSelection(state.selectedPageId, pages),
    status: 'ready',
    error: null,
  }
}

export function failMemoryWikiList(
  state: MemoryWikiListState,
  agentId: string,
  error: string,
): MemoryWikiListState {
  if (state.agentId !== agentId) return state
  return { agentId, pages: [], selectedPageId: null, status: 'error', error }
}
