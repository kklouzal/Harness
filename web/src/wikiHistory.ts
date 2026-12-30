// Wiki page history (server: MemoryWikiHistoryEndpoints, docs/memory.md "Page history"): every page write keeps the version
// it replaced for a while, and the owner can restore one as the page's newest revision.
import { isOneOf, isRecord, isUuid } from './jsonValues.ts'

export const wikiChangeKinds = ['created', 'updated', 'deleted'] as const
export const wikiWriteCauses = ['curation', 'change_review', 'consolidation', 'restore', 'unrecorded', 'wording'] as const
export type WikiChangeKind = typeof wikiChangeKinds[number]
export type WikiWriteCause = typeof wikiWriteCauses[number]

export type WikiHistoryEntry = {
  id: string
  pageId: string
  change: WikiChangeKind
  path: string
  title: string
  /** The stored version's revision; null for a creation, which stores no version. */
  revision: number | null
  changedAt: string
  cause: WikiWriteCause
  requestIds: string[]
  maintenanceRunId: string | null
  restoredFrom: string | null
  /** When a forget withdrew knowledge this version may hold; it is then kept only a week. */
  withdrawnAt: string | null
  keptUntil: string
  bytes: number | null
}

export type WikiHistoryList = { entries: WikiHistoryEntry[]; nextCursor: string | null; retentionDays: number; withdrawnRetentionDays: number }

export type WikiHistoryDetail = {
  entry: WikiHistoryEntry
  markdown: string | null
  /** What replaced the stored version: the current page, a newer stored version, nothing (deleted), or unknown. */
  after: 'page' | 'version' | 'deleted' | 'unavailable'
  afterTitle: string | null
  afterMarkdown: string | null
  currentRevision: number | null
}

const MAX_LIST = 50
const timestamp = (value: unknown): value is string => typeof value === 'string' && Number.isFinite(Date.parse(value))
const nullable = <T,>(value: unknown, check: (value: unknown) => value is T): value is T | null => value === null || check(value)
const text = (value: unknown): value is string => typeof value === 'string'
const count = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
const revision = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value > 0

const agentRoot = (agentId: string) => `/api/agents/${encodeURIComponent(agentId)}/memory-wiki`

/** The agent's newest changes, or one page's with `pageId`. */
export function wikiHistoryPath(agentId: string, options: { pageId?: string; cursor?: string | null; limit?: number } = {}): string {
  const query = new URLSearchParams()
  if (options.limit !== undefined) query.set('limit', String(options.limit))
  if (options.cursor) query.set('cursor', options.cursor)
  const base = options.pageId ? `${agentRoot(agentId)}/pages/${encodeURIComponent(options.pageId)}/history` : `${agentRoot(agentId)}/history`
  const search = query.toString()
  return search ? `${base}?${search}` : base
}

export const wikiHistoryDetailPath = (agentId: string, historyId: string) => `${agentRoot(agentId)}/history/${encodeURIComponent(historyId)}`
export const wikiHistoryRestorePath = (agentId: string, historyId: string) => `${wikiHistoryDetailPath(agentId, historyId)}/restore`

function decodeEntry(value: unknown): WikiHistoryEntry {
  if (!isRecord(value) || !isUuid(value.id) || !isUuid(value.pageId) || !isOneOf(wikiChangeKinds, value.change) || !text(value.path)
      || !text(value.title) || !nullable(value.revision, revision) || !timestamp(value.changedAt) || !isOneOf(wikiWriteCauses, value.cause)
      || !Array.isArray(value.requestIds) || !value.requestIds.every(isUuid) || !nullable(value.maintenanceRunId, isUuid)
      || !nullable(value.restoredFrom, isUuid) || !nullable(value.withdrawnAt, timestamp) || !timestamp(value.keptUntil)
      || !nullable(value.bytes, count) || (value.change === 'created') !== (value.revision === null))
    throw new Error('The Wiki history is invalid.')
  return {
    id: value.id, pageId: value.pageId, change: value.change, path: value.path, title: value.title, revision: value.revision,
    changedAt: value.changedAt, cause: value.cause, requestIds: value.requestIds as string[], maintenanceRunId: value.maintenanceRunId,
    restoredFrom: value.restoredFrom, withdrawnAt: value.withdrawnAt, keptUntil: value.keptUntil, bytes: value.bytes,
  }
}

export function decodeWikiHistoryList(value: unknown, pageId?: string): WikiHistoryList {
  if (!isRecord(value) || !Array.isArray(value.entries) || value.entries.length > MAX_LIST || !nullable(value.nextCursor, text)
      || !count(value.retentionDays) || !count(value.withdrawnRetentionDays))
    throw new Error('The Wiki history is invalid.')
  const entries = value.entries.map(decodeEntry)
  if (pageId !== undefined && entries.some(entry => entry.pageId !== pageId))
    throw new Error('The Wiki returned history for a different page.')
  return { entries, nextCursor: value.nextCursor, retentionDays: value.retentionDays,
    withdrawnRetentionDays: value.withdrawnRetentionDays }
}

/** A malformed 2xx receipt cannot be described as a no-op or justify another restore. */
export function restoredWikiPage(value: unknown, pageId: string): boolean {
  if (isRecord(value)) {
    if (value.restored === false) return false
    if (value.restored === true && isRecord(value.page) && value.page.id === pageId) return true
  }
  throw new Error('The restore was acknowledged but its result was unclear. Check the current page before trying again.')
}

const afterKinds = ['page', 'version', 'deleted', 'unavailable'] as const

export function decodeWikiHistoryDetail(value: unknown): WikiHistoryDetail {
  if (!isRecord(value) || !nullable(value.markdown, text) || !isOneOf(afterKinds, value.after) || !nullable(value.afterTitle, text)
      || !nullable(value.afterMarkdown, text) || !nullable(value.currentRevision, revision)
      || (value.afterMarkdown === null) !== (value.after === 'deleted' || value.after === 'unavailable'))
    throw new Error('The Wiki change is invalid.')
  const entry = decodeEntry(value.entry)
  if ((entry.change === 'created') !== (value.markdown === null)) throw new Error('The Wiki change is invalid.')
  return { entry, markdown: value.markdown, after: value.after, afterTitle: value.afterTitle, afterMarkdown: value.afterMarkdown,
    currentRevision: value.currentRevision }
}

export const wikiChangeLabels: Record<WikiChangeKind, string> = { created: 'Created', updated: 'Changed', deleted: 'Deleted' }
export const wikiCauseLabels: Record<WikiWriteCause, string> = {
  curation: 'by the curator',
  change_review: 'by the curator’s change review',
  consolidation: 'by consolidation',
  restore: 'by a restore',
  unrecorded: 'directly',
  wording: 'by the wording cleanup',
}

export type DiffLine = { kind: 'same' | 'removed' | 'added'; text: string }
export type DiffHunk = { kind: 'lines'; lines: DiffLine[] } | { kind: 'skipped'; count: number }

/** Above this many compared line pairs the changed middle is shown as removed then added, not aligned line by line. */
export const DIFF_CELL_LIMIT = 4_000_000

/**
 * A line diff of two texts: the common head and tail are kept, and the changed middle is aligned by a longest common
 * subsequence while it stays within {@link DIFF_CELL_LIMIT} compared pairs (a page is at most 1 MiB).
 */
export function diffLines(before: string, after: string): DiffLine[] {
  const a = before.split('\n'), b = after.split('\n')
  let head = 0
  while (head < a.length && head < b.length && a[head] === b[head]) head++
  let tail = 0
  while (tail < a.length - head && tail < b.length - head && a[a.length - 1 - tail] === b[b.length - 1 - tail]) tail++
  const result: DiffLine[] = a.slice(0, head).map((line) => ({ kind: 'same', text: line }))
  const left = a.slice(head, a.length - tail), right = b.slice(head, b.length - tail)
  if (left.length * right.length > DIFF_CELL_LIMIT) {
    // Even a sub-megabyte page can have more lines than the runtime permits as call arguments.
    for (const line of left) result.push({ kind: 'removed', text: line })
    for (const line of right) result.push({ kind: 'added', text: line })
  } else {
    // lengths[i][j]: the longest common subsequence of left[i..] and right[j..].
    const width = right.length + 1
    const lengths = new Uint32Array((left.length + 1) * width)
    // Every index below is within the table and the two arrays by the loop bounds.
    const at = (i: number, j: number) => lengths[i * width + j]!
    for (let i = left.length - 1; i >= 0; i--)
      for (let j = right.length - 1; j >= 0; j--)
        lengths[i * width + j] = left[i] === right[j] ? at(i + 1, j + 1) + 1 : Math.max(at(i + 1, j), at(i, j + 1))
    let i = 0, j = 0
    while (i < left.length || j < right.length) {
      if (i < left.length && j < right.length && left[i] === right[j]) { result.push({ kind: 'same', text: left[i]! }); i++; j++ }
      // A removal goes before the addition that replaces it.
      else if (i < left.length && (j === right.length || at(i + 1, j) >= at(i, j + 1))) result.push({ kind: 'removed', text: left[i++]! })
      else result.push({ kind: 'added', text: right[j++]! })
    }
  }
  for (let i = a.length - tail; i < a.length; i++) result.push({ kind: 'same', text: a[i]! })
  return result
}

/** A run of lines with one color is a single preformatted span. This keeps the DOM bounded
 * even for a whole page of short added or removed lines. */
export function diffRuns(lines: readonly DiffLine[]): DiffLine[] {
  const runs: DiffLine[] = []
  for (let start = 0; start < lines.length;) {
    const kind = lines[start]!.kind
    const prefix = kind === 'removed' ? '− ' : kind === 'added' ? '+ ' : '  '
    const parts: string[] = []
    while (lines[start]?.kind === kind) parts.push(prefix + lines[start++]!.text)
    runs.push({ kind, text: parts.join('\n') })
  }
  return runs
}

/** Changed lines with `context` unchanged lines around them; longer unchanged runs are counted, not shown. */
export function diffHunks(lines: DiffLine[], context = 3): DiffHunk[] {
  const keep = lines.map(() => false)
  lines.forEach((line, index) => {
    if (line.kind === 'same') return
    for (let k = Math.max(0, index - context); k <= Math.min(lines.length - 1, index + context); k++) keep[k] = true
  })
  const hunks: DiffHunk[] = []
  let skipped = 0
  lines.forEach((line, index) => {
    if (!keep[index]) { skipped++; return }
    if (skipped > 0) { hunks.push({ kind: 'skipped', count: skipped }); skipped = 0 }
    const last = hunks[hunks.length - 1]
    if (last?.kind === 'lines') last.lines.push(line)
    else hunks.push({ kind: 'lines', lines: [line] })
  })
  if (skipped > 0) hunks.push({ kind: 'skipped', count: skipped })
  return hunks
}

/** What restoring this version does, for its confirmation. */
export function describeRestore(detail: WikiHistoryDetail): string {
  const { entry } = detail
  const base = detail.currentRevision === null
    ? `Restore the deleted page ${entry.path} as it was before this change?`
    : `Restore ${entry.path} to its version from before this change? The current version stays in the history.`
  return entry.withdrawnAt
    ? `${base} This version may hold something you or the agent asked to forget; restoring it puts that back in the Wiki (recall stays suppressed).`
    : base
}

export function restoreFailureText(code: string | null, message: string): string {
  switch (code) {
    case 'revision_conflict': return 'The page changed since this change was opened. Reload it and try again.'
    case 'path_taken': return 'Another page now uses this path. Rename or remove it first.'
    case 'withdrawn_confirmation_required': return 'This version holds withdrawn knowledge; confirm the restore again.'
    case 'nothing_to_restore': return 'This change created the page, so there is no earlier version.'
    default: return message
  }
}

/** A Dream note whose change review updated or removed Wiki knowledge (GET .../memory-wiki/changes). */
export type WikiDreamChange = {
  id: string
  snippet: string
  truncated: boolean
  /** Core's class of the note's evidence (docs/memory.md "Authority"). */
  authority: 'direct' | 'speaker' | 'observed' | 'reported' | null
  outcome: 'updated' | 'removed'
  pagePaths: string[]
  effectiveAt: string
  curatedAt: string
}

const authorities = ['direct', 'speaker', 'observed', 'reported'] as const
export const wikiDreamChangesPath = (agentId: string) => `${agentRoot(agentId)}/changes`

export function decodeWikiDreamChanges(value: unknown): WikiDreamChange[] {
  if (!isRecord(value) || !Array.isArray(value.changes) || value.changes.length > MAX_LIST)
    throw new Error('The server returned invalid Dream changes.')
  return value.changes.map((item: unknown) => {
    if (!isRecord(item) || !isUuid(item.id) || !text(item.snippet) || typeof item.truncated !== 'boolean'
      || !(item.authority === null || isOneOf(authorities, item.authority)) || !isOneOf(['updated', 'removed'] as const, item.outcome)
      || !Array.isArray(item.pagePaths) || !item.pagePaths.every(text) || !timestamp(item.effectiveAt) || !timestamp(item.curatedAt))
      throw new Error('The server returned an invalid Dream change.')
    return {
      id: item.id, snippet: item.snippet, truncated: item.truncated, authority: item.authority as WikiDreamChange['authority'],
      outcome: item.outcome as WikiDreamChange['outcome'], pagePaths: item.pagePaths as string[], effectiveAt: item.effectiveAt, curatedAt: item.curatedAt,
    }
  })
}

export const authorityLabels: Record<NonNullable<WikiDreamChange['authority']>, string> = {
  direct: 'you said it',
  speaker: 'a group participant said it about themselves',
  observed: 'a tool-backed assistant report',
  reported: 'a report',
}
