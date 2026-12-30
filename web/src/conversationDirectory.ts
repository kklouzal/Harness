import { conversationKind, listedChats, withinLoadedPages, type ListedConversation } from './chatSelection.ts'
import { conversationActivityTime } from './conversationCreation.ts'
import { isRecord } from './jsonValues.ts'

// The conversations this page holds, across all agents (docs/api.md, GET /api/conversations). Chats arrive in pages by
// newest activity; any other conversation (a coding one, a linked or an older chat, one with a draft) is read by its ID
// when it is needed. A page never lists everything, so a conversation missing from a page says nothing about it: only a
// `deleted` event, or an ID the ID read does not return, means that it was deleted.
//
// Changes made elsewhere arrive as the `conversations-changed` event of /api/notifications/events/v2: a conversation was
// created, changed (title, provider, model, thinking level, moved into a project) or deleted by any writer, or a turn
// started in it (`activity`). They cost at most one small ID read a second, whatever their number: a burst is one read,
// and conversations that are not chats (subagents, scheduled jobs) are remembered and not read again.

type ConversationDirectoryChange =
  | { change: 'created' | 'changed' | 'deleted'; agentId: string; conversationId: string }
  /** A run of the conversation started at `at`. */
  | { change: 'activity'; conversationId: string; at: string }
  /** Changes may have been missed (the stream reconnected or dropped events). */
  | { change: 'resync' }

const isId = (value: unknown): value is string => typeof value === 'string' && value.length > 0 && value.length <= 64

/** One event's data, or null for anything else (an invalid transient event is ignored). */
export function decodeConversationDirectoryChange(data: unknown): ConversationDirectoryChange | null {
  if (typeof data !== 'string' || data.length > 512) return null
  let value: unknown
  try { value = JSON.parse(data) } catch { return null }
  if (!isRecord(value)) return null
  if (value.change === 'resync') return { change: 'resync' }
  if (value.change === 'activity')
    return isId(value.conversationId) && typeof value.at === 'string' && value.at.length <= 64 && !Number.isNaN(Date.parse(value.at))
      ? { change: 'activity', conversationId: value.conversationId, at: value.at } : null
  if ((value.change !== 'created' && value.change !== 'changed' && value.change !== 'deleted')
      || !isId(value.agentId) || !isId(value.conversationId)) return null
  return { change: value.change, agentId: value.agentId, conversationId: value.conversationId }
}

/** GET /api/conversations: one page of chats of all agents, or of one. */
export function conversationPagePath({ limit, before = null, agentId = null }: { limit: number; before?: string | null; agentId?: string | null }): string {
  const query = new URLSearchParams({ limit: String(limit) })
  if (before !== null) query.set('before', before)
  if (agentId !== null) query.set('agentId', agentId)
  return `/api/conversations?${query.toString()}`
}

/** The server's bound on one ID read. */
const MAX_ID_READ = 50
export const conversationIdsPath = (ids: readonly string[]): string => `/api/conversations?ids=${ids.map(encodeURIComponent).join(',')}`

const PAGE_SIZE = 50
/** Rereading what is shown after a reconnect uses larger pages and stops here; older chats load again on demand. */
const REREAD_PAGE_SIZE = 100
const MAX_REREAD = 500
const READ_DELAY_MS = 150
const READ_GAP_MS = 1_000
/** Deleted conversations, and ones that are no chats, are remembered up to this many. */
const MAX_REMEMBERED = 2_000

type DirectoryConversation = ListedConversation & { title: string }

/** When a conversation was last active: the later of what this page knows (a turn it just started) and what was read. */
function withLaterActivity<T extends DirectoryConversation>(known: T, read: T): T {
  const later = known.lastActivityAt && (!read.lastActivityAt || Date.parse(known.lastActivityAt) > Date.parse(read.lastActivityAt))
  return { ...known, ...read, ...(later ? { lastActivityAt: known.lastActivityAt } : {}) }
}

/**
 * The list after a turn started in `conversationId` at `at`: that row carries the time when it is later than the one
 * it has. The same list (by identity) when the conversation is not in it or already carries that turn, so nothing
 * re-renders.
 */
export function stampConversationActivity<T extends DirectoryConversation>(current: T[], conversationId: string, at: string): T[] {
  const held = current.find((row) => row.id === conversationId)
  if (!held || held.lastActivityAt && Date.parse(held.lastActivityAt) >= Date.parse(at)) return current
  return current.map((row) => row === held ? { ...row, lastActivityAt: at } : row)
}

export type ConversationDirectoryView<T> = {
  /** Every conversation held, in no order: the loaded chats, and any other one that was needed. */
  conversations: T[]
  /** The first page: until it is `ready` nothing says that there are no chats. */
  status: 'loading' | 'ready' | 'failed'
  error: string | null
  /** The activity time the loaded pages reach back to; null when every chat is loaded. */
  reachesBackTo: number | null
  older: { loading: boolean; error: string | null }
  /** IDs somebody asked for that the server does not know (any more). */
  missing: ReadonlySet<string>
}

export const emptyConversationDirectory: ConversationDirectoryView<never> = {
  conversations: [], status: 'loading', error: null, reachesBackTo: null, older: { loading: false, error: null }, missing: new Set(),
}

type ConversationDirectoryOptions<T> = {
  readPage(before: string | null, limit: number, signal: AbortSignal): Promise<{ conversations: T[]; nextCursor: string | null }>
  readIds(ids: readonly string[], signal: AbortSignal): Promise<T[]>
  /** Conversations held whatever the pages say: the open one and those with unsent work. */
  needed(): readonly string[]
  /** The row of a coding conversation in its project's loaded list; null when it is in none. */
  inProject(conversationId: string): { projectId: string; title: string } | null
  publish(view: ConversationDirectoryView<T>): void
  /** The server deleted these; they already left the list. */
  deleted(conversationIds: readonly string[]): void
  /** The conversation lists of these projects are stale (null: of all), and so are the projects' counts. */
  projectsChanged(projectIds: readonly string[] | null): void
  /** A turn started in a conversation of the project; `started` names it when that was just now. */
  projectActivity(projectId: string, at: string, started: string | null): void
  timers?: { now(): number; set(callback: () => void, milliseconds: number): unknown; clear(handle: unknown): void }
}

export type ConversationDirectory<T> = {
  start(): void
  stop(): void
  /** Reads the first page again after it failed. */
  reload(): void
  loadOlder(): Promise<void>
  /** Reads the conversations that are not held. Afterwards each is held or in `missing`; rejects when the read fails. */
  fetch(conversationIds: readonly string[]): Promise<void>
  find(conversationId: string): T | null
  held(): readonly T[]
  announce(change: ConversationDirectoryChange): void
  /** Applies a change this page made itself. */
  update(change: T[] | ((current: T[]) => T[])): void
  /** The server answered this page with the conversation: it was created here, or changed here. */
  put(conversation: T): void
  /** This page learnt that they are deleted. */
  remove(conversationIds: readonly string[]): void
}

const browserTimers: NonNullable<ConversationDirectoryOptions<never>['timers']> = {
  now: () => performance.now(),
  set: (callback, milliseconds) => setTimeout(callback, milliseconds),
  clear: (handle) => clearTimeout(handle as ReturnType<typeof setTimeout>),
}

export function createConversationDirectory<T extends DirectoryConversation>(options: ConversationDirectoryOptions<T>): ConversationDirectory<T> {
  const timers = options.timers ?? browserTimers
  let view: ConversationDirectoryView<T> = emptyConversationDirectory
  let nextCursor: string | null = null
  let lifetime = new AbortController()
  /** Changes with every replacement of the loaded pages: a page read for an earlier one is dropped. */
  let generation = 0
  /** Deleted conversations: an answer from before the deletion must not bring one back. */
  const gone = new Set<string>()
  /** Conversations that are no chats and are not held: a coding one's project, or null (a subagent's, a job's). */
  const elsewhere = new Map<string, string | null>()
  /** Announced conversations to read, by what was announced. */
  const pending = new Map<string, 'activity' | 'created' | 'changed'>()
  const staleProjects = new Set<string>()
  let projectCountsStale = false
  let timer: unknown = null
  let reading = false
  let lastRead = Number.NEGATIVE_INFINITY
  let rereading = false
  let rereadOwed = false

  const publish = (change: Partial<ConversationDirectoryView<T>>) => {
    view = { ...view, ...change }
    options.publish(view)
  }
  const find = (conversationId: string) => view.conversations.find((row) => row.id === conversationId) ?? null
  const remember = <K, V>(memory: Map<K, V> | Set<K>, key: K, value?: V) => {
    if (memory instanceof Map) memory.set(key, value as V)
    else memory.add(key)
    if (memory.size > MAX_REMEMBERED) memory.delete(memory.keys().next().value as K)
  }

  /** The held rows with those just read. A row nobody asked for is held only when it is a chat. */
  const merged = (rows: readonly T[], asked: ReadonlySet<string> | null, replace = true): T[] => {
    const held = new Map(view.conversations.map((row) => [row.id, row]))
    for (const row of rows) {
      if (gone.has(row.id)) continue
      const known = held.get(row.id)
      const kind = conversationKind(row)
      if (kind === 'chat') elsewhere.delete(row.id)
      else remember(elsewhere, row.id, kind === 'coding' ? row.projectId : null)
      if (known) { if (replace) held.set(row.id, withLaterActivity(known, row)) }
      else if (kind === 'chat' || asked?.has(row.id)) held.set(row.id, row)
    }
    return [...held.values()]
  }

  const forget = (conversationIds: readonly string[]) => {
    for (const id of conversationIds) {
      remember(gone, id)
      pending.delete(id)
      elsewhere.delete(id)
    }
    if (view.conversations.some((row) => conversationIds.includes(row.id)))
      publish({ conversations: view.conversations.filter((row) => !conversationIds.includes(row.id)) })
  }

  /** IDs a read asked for and did not get: a held one was deleted; another one somebody needs is missing. */
  const settleAbsent = (absent: readonly string[], asked: boolean) => {
    if (absent.length === 0) return
    const deleted = absent.filter((id) => find(id) !== null)
    const needed = new Set(options.needed())
    const missing = absent.filter((id) => !deleted.includes(id) && (asked || needed.has(id)))
    forget(absent)
    if (missing.length > 0) publish({ missing: new Set([...view.missing, ...missing]) })
    if (deleted.length > 0) options.deleted(deleted)
  }

  const readIds = async (conversationIds: readonly string[], signal: AbortSignal): Promise<T[]> => {
    const rows: T[] = []
    for (let start = 0; start < conversationIds.length; start += MAX_ID_READ)
      rows.push(...await options.readIds(conversationIds.slice(start, start + MAX_ID_READ), signal))
    return rows
  }
  const absentFrom = (conversationIds: readonly string[], rows: readonly T[]) => {
    const found = new Set(rows.map((row) => row.id))
    return conversationIds.filter((id) => !found.has(id))
  }

  const schedule = () => {
    if (lifetime.signal.aborted || reading || timer !== null || pending.size + staleProjects.size === 0 && !projectCountsStale) return
    timer = timers.set(() => {
      timer = null
      void readAnnounced()
    }, Math.max(READ_DELAY_MS, lastRead + READ_GAP_MS - timers.now()))
  }

  const readAnnounced = async () => {
    const { signal } = lifetime
    // Learnt meanwhile by other means: this page created it, or another read returned it.
    for (const [id, reason] of pending) if (reason !== 'changed' && (find(id) || elsewhere.get(id) === null)) pending.delete(id)
    const asked = [...pending].slice(0, MAX_ID_READ)
    const ids = asked.map(([id]) => id)
    for (const id of ids) pending.delete(id)
    lastRead = timers.now()
    if (ids.length > 0) {
      reading = true
      try {
        const answer = await options.readIds(ids, signal)
        if (signal.aborted) return
        // One announced again while the read was out is read again: this answer may be older than that change.
        const rows = answer.filter((row) => !pending.has(row.id) && !gone.has(row.id))
        const reasons = new Map(asked)
        for (const row of rows) {
          if (conversationKind(row) !== 'coding' || !row.projectId) continue
          const listed = options.inProject(row.id)
          if (reasons.get(row.id) === 'activity') { if (row.lastActivityAt) options.projectActivity(row.projectId, row.lastActivityAt, null) }
          else if (listed?.projectId !== row.projectId || listed.title !== row.title) staleProjects.add(row.projectId)
        }
        publish({ conversations: merged(rows, null) })
        settleAbsent(absentFrom(ids, answer).filter((id) => !pending.has(id)), false)
      } catch {
        if (signal.aborted) return
        // A failed background read changes nothing: the next change or reconnect reads these too.
        for (const [id, reason] of asked) if (!pending.has(id) && !gone.has(id)) pending.set(id, reason)
        return
      } finally {
        reading = false
      }
    }
    if (staleProjects.size > 0 || projectCountsStale) {
      const projects = [...staleProjects]
      staleProjects.clear()
      projectCountsStale = false
      options.projectsChanged(projects)
    }
    schedule()
  }

  const failure = (reason: unknown) => reason instanceof Error ? reason.message : 'The server did not answer.'
  const accept = (page: { conversations: T[]; nextCursor: string | null }) => {
    nextCursor = page.nextCursor
    const last = page.conversations.at(-1)
    return nextCursor === null || !last ? null : conversationActivityTime(last) ?? Number.NEGATIVE_INFINITY
  }

  const load = async () => {
    const { signal } = lifetime
    const started = ++generation
    publish({ status: 'loading', error: null })
    const needed = [...new Set(options.needed())].filter((id) => !find(id) && !gone.has(id))
    const [page, rows] = await Promise.allSettled([options.readPage(null, PAGE_SIZE, signal), readIds(needed, signal)])
    if (signal.aborted || started !== generation) return
    // Needed conversations that could not be read stay unknown: opening one, or a reconnect, reads it again.
    if (rows.status === 'fulfilled') {
      publish({ conversations: merged(rows.value, new Set(needed)) })
      settleAbsent(absentFrom(needed, rows.value), true)
    }
    if (page.status === 'rejected') publish({ status: 'failed', error: failure(page.reason) })
    else publish({ conversations: merged(page.value.conversations, null, false), reachesBackTo: accept(page.value), status: 'ready' })
    if (rereadOwed) void reread()
  }

  /** After missed changes: reads what is shown again and asks for what should have been there. */
  const reread = async () => {
    const { signal } = lifetime
    if (signal.aborted) return
    if (rereading || view.status === 'loading') { rereadOwed = true; return }
    rereadOwed = false
    if (view.status === 'failed') return load()
    rereading = true
    const started = ++generation
    if (view.older.loading) publish({ older: { loading: false, error: null } })
    const before = new Set(view.conversations.map((row) => row.id))
    try {
      const wanted = Math.min(MAX_REREAD, listedChats(view.conversations, view.reachesBackTo, null).length)
      const rows: T[] = []
      let page: { conversations: T[]; nextCursor: string | null }
      let cursor: string | null = null
      do {
        page = await options.readPage(cursor, REREAD_PAGE_SIZE, signal)
        if (signal.aborted || started !== generation) return
        rows.push(...page.conversations)
        cursor = page.nextCursor
      } while (cursor !== null && rows.length < wanted)
      const last = rows.at(-1)
      const reachesBackTo = cursor === null || !last ? null : conversationActivityTime(last) ?? Number.NEGATIVE_INFINITY
      const needed = new Set(options.needed())
      const doubtful = absentFrom([...new Set([
        ...view.conversations.filter((row) => conversationKind(row) === 'chat' && withinLoadedPages(row, reachesBackTo)).map((row) => row.id),
        ...needed,
      ])], rows).filter((id) => !gone.has(id))
      const confirmed = await readIds(doubtful, signal)
      if (signal.aborted || started !== generation) return
      nextCursor = cursor
      const kept = new Set([...rows, ...confirmed].map((row) => row.id))
      // Chats beyond the pages just read leave memory without counting as deleted; one that arrived meanwhile stays.
      publish({ conversations: merged([...rows, ...confirmed], needed)
        .filter((row) => kept.has(row.id) || doubtful.includes(row.id) || !before.has(row.id)), reachesBackTo })
      settleAbsent(absentFrom(doubtful, confirmed), false)
      options.projectsChanged(null)
    } catch { /* A failed background read changes nothing; the next reconnect reads again. */ } finally {
      rereading = false
      if (rereadOwed) void reread()
      schedule()
    }
  }

  return {
    start() {
      lifetime = new AbortController()
      void load()
    },
    stop() {
      lifetime.abort()
      generation += 1
      if (timer !== null) timers.clear(timer)
      timer = null
      reading = rereading = rereadOwed = false
    },
    reload() { if (view.status === 'failed') void load() },
    async loadOlder() {
      if (nextCursor === null || view.older.loading || view.status !== 'ready') return
      const { signal } = lifetime
      const started = generation
      publish({ older: { loading: true, error: null } })
      try {
        const page = await options.readPage(nextCursor, PAGE_SIZE, signal)
        if (signal.aborted || started !== generation) return
        publish({ conversations: merged(page.conversations, null, false), reachesBackTo: accept(page), older: { loading: false, error: null } })
      } catch (reason) {
        if (!signal.aborted && started === generation) publish({ older: { loading: false, error: failure(reason) } })
      }
    },
    async fetch(conversationIds) {
      const { signal } = lifetime
      const wanted = [...new Set(conversationIds)].filter((id) => !find(id))
      const unread = wanted.filter((id) => !gone.has(id))
      const rows = unread.length > 0 ? await readIds(unread, signal) : []
      signal.throwIfAborted()
      if (rows.length > 0) publish({ conversations: merged(rows, new Set(unread)) })
      settleAbsent(wanted.filter((id) => !find(id)), true)
    },
    find,
    held: () => view.conversations,
    announce(change) {
      if (change.change === 'resync') { void reread(); return }
      const id = change.conversationId
      const held = find(id)
      const projectId = held?.projectId ?? options.inProject(id)?.projectId ?? elsewhere.get(id)
      if (change.change === 'deleted') {
        if (projectId) staleProjects.add(projectId)
        // Not known here at all: it may have been a coding conversation of a project whose list is not loaded.
        else if (!held && projectId === undefined) projectCountsStale = true
        forget([id])
        options.deleted([id])
      } else if (gone.has(id)) return
      else if (change.change === 'activity' && (held || projectId !== undefined)) {
        const stamped = stampConversationActivity(view.conversations, id, change.at)
        if (stamped !== view.conversations) publish({ conversations: stamped })
        if (projectId) options.projectActivity(projectId, change.at, id)
      } else if (projectId === null && !held) return // a subagent's or a scheduled job's
      // A renamed chat that is not loaded changes nothing here, but it may have moved into a project.
      else if (change.change === 'changed' && !held && !options.inProject(id)) projectCountsStale = true
      // A new conversation this page already holds is the one it created.
      else if (!(change.change === 'created' && held)) {
        const known = pending.get(id)
        if (known !== 'changed' && !(change.change === 'activity' && known)) pending.set(id, change.change)
      }
      schedule()
    },
    update(change) {
      const next = typeof change === 'function' ? change(view.conversations) : change
      if (next !== view.conversations) publish({ conversations: next })
    },
    put(conversation) { publish({ conversations: merged([conversation], new Set([conversation.id])) }) },
    remove: forget,
  }
}
