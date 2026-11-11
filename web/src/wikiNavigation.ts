import type { MemoryWikiPage, MemoryWikiPageSummary } from './appTypes.ts'
import { hasServerText, isRecord, isUuid } from './jsonValues.ts'

export type WikiDirectoryPage = { pages: MemoryWikiPageSummary[]; hasMore: boolean; nextCursor: string | null }
export type WikiLinks = {
  backlinks: Array<{ id: string; path: string; title: string }>
  incomplete: boolean
  missingTargets: string[]
  lint: Array<{ code: string; path: string; message: string; error: boolean }>
  updatedAt: string
}
export function wikiPath(value: unknown): value is string {
  return typeof value === 'string' && value.length > 0 && value.length <= 500 &&
    /^[a-z0-9][a-z0-9._/-]*$/.test(value) && !value.endsWith('/') &&
    value.split('/').every(part => part.length > 0 && part !== '.' && part !== '..')
}
export function wikiLinkPath(url: string | undefined): string | null {
  return typeof url === 'string' && url.slice(0, 5).toLowerCase() === 'wiki:' && wikiPath(url.slice(5)) ? url.slice(5) : null
}
export function wikiPageEndpoint(agent: string, selection: string): string {
  const path = wikiLinkPath(selection)
  if (path !== null) return `/api/agents/${encodeURIComponent(agent)}/memory-wiki/page?${new URLSearchParams({ path })}`
  return `/api/agents/${encodeURIComponent(agent)}/memory-wiki/pages/${encodeURIComponent(selection)}`
}
export function decodeWikiDirectory(value: unknown, after: string | null = null): WikiDirectoryPage {
  if (!isRecord(value) || !Array.isArray(value.pages) || value.pages.length > 100 || typeof value.hasMore !== 'boolean' ||
    (value.nextCursor !== null && (typeof value.nextCursor !== 'string' || !value.nextCursor || value.nextCursor.length > 4096)) ||
    value.hasMore !== (value.nextCursor !== null) || value.hasMore && value.pages.length === 0)
    throw new Error('Invalid Wiki directory response; refresh the page.')
  if (after !== null && value.nextCursor === after)
    throw new Error('Wiki directory pagination did not advance; refresh the page.')
  const ids = new Set<string>(); let previous = ''
  for (const page of value.pages as unknown[]) {
    if (!isRecord(page) || !isUuid(page.id) || ids.has(page.id.toLowerCase()) ||
      !wikiPath(page.path) || page.path <= previous || typeof page.title !== 'string' || !hasServerText(page.title) ||
      typeof page.updatedAt !== 'string' || !Number.isFinite(Date.parse(page.updatedAt)) ||
      typeof page.createdAt !== 'string' || !Number.isFinite(Date.parse(page.createdAt)))
      throw new Error('Invalid or repeated Wiki directory item; refresh the page.')
    ids.add(page.id.toLowerCase()); previous = page.path
  }
  return value as WikiDirectoryPage
}
export function decodeWikiLinks(value: unknown): WikiLinks {
  if (!isRecord(value) || !Array.isArray(value.backlinks) || value.backlinks.length > 25 ||
    !Array.isArray(value.missingTargets) || value.missingTargets.length > 64 || !value.missingTargets.every(wikiPath) ||
    !Array.isArray(value.lint) || value.lint.length > 25 || typeof value.incomplete !== 'boolean' ||
    typeof value.updatedAt !== 'string' || !Number.isFinite(Date.parse(value.updatedAt)))
    throw new Error('Invalid Wiki inspection response.')
  const ids = new Set<string>()
  for (const item of value.backlinks) {
    if (!isRecord(item) || !isUuid(item.id) || ids.has(item.id.toLowerCase()) ||
      !wikiPath(item.path) || typeof item.title !== 'string' || !hasServerText(item.title)) throw new Error('Invalid Wiki backlink.')
    ids.add(item.id.toLowerCase())
  }
  for (const item of value.lint)
    if (!isRecord(item) || typeof item.code !== 'string' || !item.code || !wikiPath(item.path) ||
      typeof item.message !== 'string' || !item.message || typeof item.error !== 'boolean') throw new Error('Invalid Wiki lint result.')
  return value as WikiLinks
}

export type WikiTopic = { path: string; name: string; pages: MemoryWikiPageSummary[]; children: WikiTopic[] }
export function wikiTopics(pages: readonly MemoryWikiPageSummary[]): WikiTopic {
  const root: WikiTopic = { path: '', name: 'Topics', pages: [], children: [] }
  for (const page of pages) {
    let node = root
    for (const name of page.path.split('/').slice(0, -1)) {
      const path = node.path ? `${node.path}/${name}` : name
      let child = node.children.find(item => item.path === path)
      if (!child) { child = { path, name, pages: [], children: [] }; node.children.push(child) }
      node = child
    }
    node.pages.push(page)
  }
  return root
}
/** One article for a selection made by id or by `wiki:` path (MemoryWikiEndpoints
 * GET page); the response must be the page that was asked for. */
export function decodeWikiPage(value: unknown, selection: string): MemoryWikiPage {
  const path = wikiLinkPath(selection)
  if (!isRecord(value) || !isUuid(value.id) || !wikiPath(value.path) ||
    (path === null ? value.id.toLowerCase() !== selection.toLowerCase() : value.path !== path) ||
    typeof value.title !== 'string' || !hasServerText(value.title) || typeof value.markdown !== 'string' ||
    typeof value.createdAt !== 'string' || !Number.isFinite(Date.parse(value.createdAt)) ||
    typeof value.updatedAt !== 'string' || !Number.isFinite(Date.parse(value.updatedAt)))
    throw new Error('Invalid Wiki page response; refresh the page.')
  return { id: value.id, path: value.path, title: value.title, markdown: value.markdown,
    createdAt: value.createdAt, updatedAt: value.updatedAt }
}

const lintLabels: Readonly<Record<string, string>> = {
  wiki_multiple_titles: 'It has more than one top-level title.',
  wiki_repeated_heading: 'Some headings repeat.',
  wiki_timeline_shape: 'Most headings are dates rather than subjects.',
  wiki_reference_shape: 'It is long and has no section headings.',
  wiki_repeated_paragraph: 'Some paragraphs repeat word for word.',
  wiki_large_topic: 'It is larger than the 24 KiB the curator aims for.',
  wiki_link_invalid: 'It has a malformed internal link.',
  wiki_link_bound: 'It has more than 64 internal links; only the first 64 are checked.',
}

/** A structure note for the reader. The server's message addresses the curator, so a known code gets
 * its own sentence and an unknown one falls back to that message. */
export function wikiLintLabel(issue: { code: string; message: string }): string {
  return lintLabels[issue.code] ?? issue.message
}
