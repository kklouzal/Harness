import { isRecord } from './jsonValues.ts'

// The `conversations-changed` event of /api/notifications/events/v2 (docs/api.md): a conversation of one of the
// account's agents was created, changed (title, provider, model, thinking level) or deleted, by any writer: another
// tab or device, a command, a channel. The page keeps the list it shows in step without reloading it: a reload
// resets the selection and the composer, and a change made elsewhere must not. `activity` says a turn started in a
// conversation (in another tab, on a channel, from the queue or a timer): the list orders by that time, so the row
// moves up at once, with no read.

type ConversationDirectoryChange =
  | { change: 'created' | 'changed' | 'deleted'; agentId: string; conversationId: string }
  /** A run of the conversation started at `at`. */
  | { change: 'activity'; conversationId: string; at: string }
  /** Changes may have been missed (the stream reconnected or dropped events): reread the list. */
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

/**
 * What the page showing `listedAgentId`'s conversations does with a change: drop the deleted row (`remove`), read
 * the list again (`reread`; `authoritative` when rows missing from it are gone), date a listed row's newest turn
 * (`activity`, see stampConversationActivity), or nothing for another agent's.
 */
export function conversationDirectoryStep(change: ConversationDirectoryChange, listedAgentId: string | null):
  { kind: 'ignore' } | { kind: 'remove'; conversationId: string } | { kind: 'reread'; authoritative: boolean }
  | { kind: 'activity'; conversationId: string; at: string } {
  if (listedAgentId === null) return { kind: 'ignore' }
  if (change.change === 'resync') return { kind: 'reread', authoritative: true }
  if (change.change === 'activity') return { kind: 'activity', conversationId: change.conversationId, at: change.at }
  if (change.agentId !== listedAgentId) return { kind: 'ignore' }
  return change.change === 'deleted'
    ? { kind: 'remove', conversationId: change.conversationId }
    : { kind: 'reread', authoritative: false }
}

type DirectoryRow = { id: string; title: string; lastActivityAt?: string | null; projectId?: string | null }

/**
 * The shown list after a background reread. Every row read replaces its shown row (keeping the later activity time:
 * this page stamps a turn it just sent before the server lists it) or is added. A row the read does not have stays
 * unless the read is `authoritative`, because a read answered before this page created a conversation would
 * otherwise drop it; deletions arrive as their own event. The conversation in `keep` (the shown one) is never
 * dropped here: its own stream reports its deletion. Rows are returned in the server's order (title, then ID).
 * `changedProjects` names the coding projects whose conversations were added (a chat may move into one), retitled or
 * dropped: each project lists its conversations from a read of its own, which is then stale.
 */
export function mergeConversationDirectory<T extends DirectoryRow>(
  current: readonly T[], read: readonly T[], options: { authoritative: boolean; keep: string | null },
): { conversations: T[]; removed: string[]; changedProjects: string[] } {
  const shown = new Map(current.map((row) => [row.id, row]))
  const readIds = new Set(read.map((row) => row.id))
  const changedProjects = new Set<string>()
  const merged = read.map((row): T => {
    const existing = shown.get(row.id)
    if (row.projectId && (existing?.title !== row.title || existing.projectId !== row.projectId)) changedProjects.add(row.projectId)
    if (!existing) return row
    const later = existing.lastActivityAt && (!row.lastActivityAt || Date.parse(existing.lastActivityAt) > Date.parse(row.lastActivityAt))
    return { ...existing, ...row, ...(later ? { lastActivityAt: existing.lastActivityAt } : {}) }
  })
  const removed: string[] = []
  for (const row of current) {
    if (readIds.has(row.id)) continue
    if (options.authoritative && row.id !== options.keep) {
      removed.push(row.id)
      if (row.projectId) changedProjects.add(row.projectId)
    } else merged.push(row)
  }
  merged.sort((left, right) => left.title.localeCompare(right.title) || left.id.localeCompare(right.id))
  return { conversations: merged, removed, changedProjects: [...changedProjects] }
}

/**
 * The list after a turn started in `conversationId` at `at`: that row carries the time when it is later than the one
 * it has. The same list (by identity) when the conversation is not listed (another agent's, a subagent's, a scheduled
 * job's) or already carries that turn, so nothing re-renders.
 */
export function stampConversationActivity<T extends DirectoryRow>(current: T[], conversationId: string, at: string): T[] {
  const listed = current.find((row) => row.id === conversationId)
  if (!listed || listed.lastActivityAt && Date.parse(listed.lastActivityAt) >= Date.parse(at)) return current
  return current.map((row) => row === listed ? { ...row, lastActivityAt: at } : row)
}

export type DirectoryRefresher = {
  /** Asks for a reread; requests made close together, or while one runs, become one more run. */
  request(authoritative: boolean): void
  /** The list changed by other means (a row was removed): a read in flight is stale and is run again; none is
   * started otherwise. */
  supersede(): void
  stop(): void
}

/**
 * Coalesces rereads: a burst of events (a team of subagents starting) is one read after `delayMilliseconds`, and a
 * request that arrives while a read runs makes that read stale (`isCurrent()` turns false, so its result is not
 * applied) and schedules one more. `authoritative` stays requested until a read that was asked for it finishes current.
 */
export function createDirectoryRefresher(
  run: (authoritative: boolean, isCurrent: () => boolean) => Promise<void>,
  delayMilliseconds = 150,
  timers: { set(callback: () => void, milliseconds: number): unknown; clear(handle: unknown): void } = {
    set: (callback, milliseconds) => setTimeout(callback, milliseconds),
    clear: (handle) => clearTimeout(handle as ReturnType<typeof setTimeout>),
  },
): DirectoryRefresher {
  let generation = 0
  let pending = false
  let authoritativePending = false
  let running = false
  let stopped = false
  let timer: unknown = null

  const schedule = () => {
    if (stopped || running || timer !== null || !pending) return
    timer = timers.set(() => {
      timer = null
      if (stopped) return
      const started = generation
      const authoritative = authoritativePending
      pending = false
      running = true
      const isCurrent = () => !stopped && generation === started
      void run(authoritative, isCurrent).catch(() => undefined).finally(() => {
        running = false
        // A read overtaken by a newer request applied nothing: what it was asked for is still owed.
        if (authoritative && isCurrent()) authoritativePending = false
        schedule()
      })
    }, delayMilliseconds)
  }

  return {
    request(authoritative) {
      if (stopped) return
      generation += 1
      pending = true
      authoritativePending ||= authoritative
      schedule()
    },
    supersede() {
      if (stopped || !running) return
      generation += 1
      pending = true
    },
    stop() {
      stopped = true
      if (timer !== null) timers.clear(timer)
      timer = null
    },
  }
}
