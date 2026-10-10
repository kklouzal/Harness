export const MEMORY_WIKI_QUERY_MAX_LENGTH = 200

export function normalizeMemoryWikiQuery(input: string): string {
  const query = input.trim()
  let end = 0
  let count = 0
  // The API counts Unicode scalars, not UTF-16 code units. Stop early without
  // splitting a supplementary character or allocating an array for all input.
  for (const character of query) {
    if (count === MEMORY_WIKI_QUERY_MAX_LENGTH) break
    end += character.length
    count += 1
  }
  return query.slice(0, end)
}

export function reconcileMemoryWikiSelection(
  current: string | null,
  pages: readonly { id: string }[],
): string | null {
  return current && pages.some((page) => page.id === current) ? current : pages[0]?.id ?? null
}
