// The "Go to" palette's pure parts: which key opens it and how a query narrows and orders its destinations.

export type PaletteGroup = 'Views' | 'Actions' | 'Settings' | 'Agents' | 'Conversations' | 'Account' | 'Help'

export type PaletteItem = {
  /** Unique among the items shown together. */
  id: string
  group: PaletteGroup
  label: string
  /** Shown beside the label and searched with it (an agent's name beside its conversation). */
  detail?: string
  /** Searched but not shown: other words a person might type for this destination. */
  keywords?: string
}

export const paletteGroupOrder: readonly PaletteGroup[] = ['Views', 'Actions', 'Conversations', 'Agents', 'Settings', 'Account', 'Help']

type ShortcutKey = { key: string; ctrlKey: boolean; metaKey: boolean; altKey: boolean; shiftKey: boolean }

/** Apple platforms, where Command is the application modifier and Control+K deletes to the end of a line in text fields. */
export const isApplePlatform = (platform: string): boolean => /^(Mac|iPhone|iPad|iPod)/.test(platform)

/** Command+K on Apple platforms, Control+K elsewhere; no other modifier. */
export function isPaletteShortcut(event: ShortcutKey, apple: boolean): boolean {
  if (event.altKey || event.shiftKey || event.key.toLowerCase() !== 'k') return false
  return apple ? event.metaKey && !event.ctrlKey : event.ctrlKey && !event.metaKey
}

export const paletteShortcutLabel = (apple: boolean): string => apple ? '⌘K' : 'Ctrl+K'

const PALETTE_LIMIT = 60
const searchable = (item: PaletteItem): string => `${item.label} ${item.detail ?? ''} ${item.keywords ?? ''}`.toLowerCase()

/**
 * The items every term of `query` occurs in (label, detail or keywords; case ignored), best first: a label that
 * starts with the query, then a label with a word that starts with the first term, then the rest. Equal items keep
 * their given order, and an empty query keeps all of them. At most `limit` are returned.
 */
export function filterPaletteItems<T extends PaletteItem>(items: readonly T[], query: string, limit = PALETTE_LIMIT): T[] {
  const normalized = query.trim().toLowerCase().replace(/\s+/g, ' ')
  if (!normalized) return items.slice(0, limit)
  const terms = normalized.split(' ')
  const ranked: { item: T; rank: number; order: number }[] = []
  items.forEach((item, order) => {
    const text = searchable(item)
    if (!terms.every((term) => text.includes(term))) return
    const label = item.label.toLowerCase()
    const rank = label.startsWith(normalized) ? 0 : label.split(/[^\p{L}\p{N}]+/u).some((word) => word.startsWith(terms[0]!)) ? 1 : 2
    ranked.push({ item, rank, order })
  })
  ranked.sort((a, b) => a.rank - b.rank || a.order - b.order)
  return ranked.slice(0, limit).map((entry) => entry.item)
}

/** Keep the entire result budget for direct destinations first. Help can fill
 * the remaining places, without changing the arrow-key cycle of conversations
 * and actions. An explicit Help query also searches the guide alongside those. */
export function paletteResults<T extends PaletteItem>(destinations: readonly T[], topics: readonly T[], query: string): T[] {
  const matches = filterPaletteItems(destinations, query)
  const text = query.trim()
  if (text.length < 2 || matches.length >= PALETTE_LIMIT) return matches
  if (!/^help\b/i.test(text) && matches.some(item => item.group === 'Conversations' || item.group === 'Actions')) return matches
  return [...matches, ...filterPaletteItems(topics, query, PALETTE_LIMIT - matches.length)]
}

/** The filtered items in display order: grouped, groups in `paletteGroupOrder`, each group keeping the filter's order. */
export function groupPaletteItems<T extends PaletteItem>(items: readonly T[]): { group: PaletteGroup; items: T[] }[] {
  return paletteGroupOrder
    .map((group) => ({ group, items: items.filter((item) => item.group === group) }))
    .filter((section) => section.items.length > 0)
}

/** A title search across every agent is worth a request from this many characters on. */
export const PALETTE_REMOTE_SEARCH_MIN = 2

/** `local` followed by the `found` items it does not already hold (same id): what the palette then filters. */
export function mergePaletteItems<T extends PaletteItem>(local: readonly T[], found: readonly T[]): T[] {
  const known = new Set(local.map((item) => item.id))
  return [...local, ...found.filter((item) => !known.has(item.id))]
}
