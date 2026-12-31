// Where conversations are read. Paths only: the page's entry begins these reads before the application has loaded.

/** Chats in one page of the conversation list. */
export const CONVERSATION_PAGE = 50

/** GET /api/conversations: one page of chats of all agents, or of one. */
export function conversationPagePath({ limit, before = null, agentId = null }: { limit: number; before?: string | null; agentId?: string | null }): string {
  const query = new URLSearchParams({ limit: String(limit) })
  if (before !== null) query.set('before', before)
  if (agentId !== null) query.set('agentId', agentId)
  return `/api/conversations?${query.toString()}`
}

/** GET /api/conversations for these conversations, at most 50. */
export const conversationIdsPath = (ids: readonly string[]): string => `/api/conversations?ids=${ids.map(encodeURIComponent).join(',')}`

/** Messages and tool rows in one history window: the newest on open, then one more per scroll past the top. */
export const HISTORY_WINDOW_ITEMS = 200

/** A history position: a run, and the run sequence inside it where the window starts (null: the run's start). */
export type HistoryCursor = { runId: string; runSequence: number | null }

const conversationPath = (conversationId: string) => `/api/conversations/${encodeURIComponent(conversationId)}`

export const execJobsPath = (conversationId: string): string => `${conversationPath(conversationId)}/exec-jobs`

/** The newest 50 compactions, with those in use. */
export const recentCompactionsPath = (conversationId: string): string => `${conversationPath(conversationId)}/compactions?history=true`

/** The summaries before a compaction (null: the newest 50). */
export const olderCompactionsPath = (conversationId: string, beforeId: string | null): string =>
  `${conversationPath(conversationId)}/compactions?succeededOnly=true${beforeId === null ? '' : `&beforeId=${encodeURIComponent(beforeId)}`}`

export const stagedAttachmentsPath = (conversationId: string): string => `${conversationPath(conversationId)}/attachments`

/** What one history read covers: the newest window of HISTORY_WINDOW_ITEMS, or with `from` everything from that position
 * on (null: from the first run); either up to `before` when it is given. */
export type HistoryRange = { from?: HistoryCursor | null; before?: HistoryCursor }

const addCursor = (query: URLSearchParams, name: 'from' | 'before', cursor: HistoryCursor | null | undefined) => {
  if (!cursor) return
  query.set(`${name}RunId`, cursor.runId)
  if (cursor.runSequence !== null) query.set(`${name}RunSequence`, String(cursor.runSequence))
}
const withQuery = (path: string, query: URLSearchParams) => query.size > 0 ? `${path}?${query}` : path

export function historyPath(conversationId: string, { from, before }: HistoryRange): string {
  const query = new URLSearchParams(from === undefined ? { limit: String(HISTORY_WINDOW_ITEMS) } : undefined)
  addCursor(query, 'from', from)
  addCursor(query, 'before', before)
  return withQuery(`${conversationPath(conversationId)}/history`, query)
}

/** One list from the position `from` on; whole when it is null. */
export function historyListPath(conversationId: string, list: 'messages' | 'runs', from: HistoryCursor | null): string {
  const query = new URLSearchParams()
  addCursor(query, 'from', from)
  return withQuery(`${conversationPath(conversationId)}/${list}`, query)
}

/** Every read that a conversation's transcript waits for when it opens. */
export const openingPaths = (conversationId: string, range: HistoryRange): string[] => [
  historyPath(conversationId, range), execJobsPath(conversationId), recentCompactionsPath(conversationId), stagedAttachmentsPath(conversationId),
]
