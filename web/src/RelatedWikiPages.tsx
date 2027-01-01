import { useEffect, type Dispatch, type SetStateAction } from 'react'
import type { MemoryWikiPageSummary } from './appTypes.ts'
import { catchDroppedFocus } from './focusRestore.ts'
import { isRecord } from './jsonValues.ts'
import { WikiTopicTree } from './WikiTopicTree.tsx'
import { decodeWikiDirectory } from './wikiNavigation.ts'

/** A sent Wiki search and the pages near it: none yet (null) while they are looked for. */
export type RelatedWikiSearch = { query: string; pages: MemoryWikiPageSummary[] | null; error: string | null }

export const relatedWikiPath = (agentId: string, query: string): string =>
  `/api/agents/${encodeURIComponent(agentId)}/memory-wiki/related?${new URLSearchParams({ query })}`

/** The pages in the server's order, nearest first; each one is checked as a directory entry. */
export function decodeRelatedWikiPages(value: unknown): MemoryWikiPageSummary[] {
  if (!isRecord(value) || !Array.isArray(value.pages)) throw new Error('Invalid response for related Wiki pages.')
  return value.pages.flatMap((page: unknown) => decodeWikiDirectory({ pages: [page], hasMore: false, nextCursor: null }).pages)
}

/**
 * The pages near a search, below the ones that have all its words (GET …/memory-wiki/related). Only a search the person sent
 * has them (Enter or Search): its text goes to the embedding provider. Shown once the word results are there, so that
 * nothing above moves.
 */
export function RelatedWikiPages({ agentId, search, setSearch, listing, selected, select, request }: {
  agentId: string
  search: RelatedWikiSearch
  setSearch: Dispatch<SetStateAction<RelatedWikiSearch | null>>
  /** The word results are still being read. */
  listing: boolean
  selected: string | null
  select: (id: string) => void
  request: <T>(path: string, init: { signal: AbortSignal }) => Promise<T>
}) {
  const waiting = search.pages === null && search.error === null
  useEffect(() => {
    if (!waiting) return
    const controller = new AbortController()
    const settle = (result: Pick<RelatedWikiSearch, 'pages' | 'error'>) => {
      if (!controller.signal.aborted) setSearch({ query: search.query, ...result })
    }
    request<unknown>(relatedWikiPath(agentId, search.query), { signal: controller.signal }).then(decodeRelatedWikiPages).then(
      (pages) => settle({ pages, error: null }),
      (reason: unknown) => settle({ pages: null, error: reason instanceof Error ? reason.message : 'The search could not be run.' }))
    return () => controller.abort()
  }, [agentId, search.query, waiting, request, setSearch])
  if (listing) return null
  const count = search.pages?.length ?? 0
  return <section aria-busy={waiting} aria-labelledby="wiki-related-title" className="wiki-related" onClick={catchDroppedFocus}>
    <div className="wiki-topic-heading"><strong id="wiki-related-title">Related pages</strong>
      <small role="status">{waiting ? 'Looking…' : search.error !== null ? '' : count ? `${count} ${count === 1 ? 'page' : 'pages'}` : 'None found'}</small></div>
    {search.error !== null && <p className="muted" role="alert">Related pages could not be searched. {search.error}{' '}
      <button className="link-button" onClick={() => setSearch({ query: search.query, pages: null, error: null })} type="button">Try again</button></p>}
    {count > 0 && <WikiTopicTree pages={search.pages!} searching select={select} selected={selected} />}
  </section>
}
