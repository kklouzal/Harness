import { historyRelease, releasedHistoryFloor, type HistoryFloor, type HistoryWindow } from './historyWindow.ts'

// What the transcript held of the conversations left last, so that going back to one shows it at once while its rows are
// read again. In memory only, one store per signed-in application: nothing of it outlives the session or is written down.

export type HeldHistory = Omit<HistoryWindow, 'from' | 'version'>

/** The conversations kept, and with HISTORY_RELEASE_ITEMS their size: a longer one is kept from its newest window on. */
export const KNOWN_CONVERSATIONS = 8

export function createKnownConversations<Extra extends object>() {
  const known = new Map<string, HeldHistory & { floor: HistoryFloor } & Extra>()
  return {
    keep(conversationId: string, rows: HeldHistory, floor: HistoryFloor, extra: Extra): void {
      const released = releasedHistoryFloor(floor, rows)
      const cut = released ? historyRelease(released, rows.runs) : null
      known.delete(conversationId)
      known.set(conversationId, { ...extra, floor: released ?? floor, ...(cut ? {
        messages: rows.messages.filter(cut.message), reasoningMessages: rows.reasoningMessages.filter(cut.ofRun),
        runs: rows.runs.filter(cut.run), toolExecutions: rows.toolExecutions.filter(cut.ofRun),
      } : rows) })
      if (known.size > KNOWN_CONVERSATIONS) known.delete(known.keys().next().value!)
    },
    find: (conversationId: string) => known.get(conversationId) ?? null,
    forget(conversationIds: readonly string[]): void {
      for (const id of conversationIds) known.delete(id)
    },
  }
}
