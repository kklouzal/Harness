import { compareText, compareTimestampKeys, sortByTimestampThenId, timestampKey, type TimestampKey } from './timestampOrder.ts'
export type SequencedMessage = {
  runId: string | null
  runSequence: number | null
  createdAt: string
}

export type SequencedTool = {
  runId: string
  runSequence: number
  providerTurnId?: string | null
  requestedAt: string
  startedAt?: string | null
}
export type SequencedReasoning = { runId: string; runSequence: number; createdAt: string }
export type SequencedRunError = {
  id: string
  status: 'queued' | 'running' | 'failed' | 'succeeded' | 'cancelled'
  createdAt: string
  completedAt: string | null
  error: string | null
}
// The run reached its agent's step limit; its last reply was the requested summary.
export function isStepLimitedRun(run: { status: string; stopReason?: string | null }): boolean {
  return run.stopReason === 'step_limit' && run.status !== 'queued' && run.status !== 'running'
}
export function hasTerminalRunError<T extends { status: string; error: string | null }>(
  run: T,
): run is T & { status: SequencedRunError['status'] } {
  return run.status === 'failed' ||
    ((run.status === 'succeeded' || run.status === 'cancelled') && run.error !== null)
}
/**
 * The heading over a finished run's error text. A cancelled run carries text when something other than the person
 * stopped it (a skill it was using was deleted or withdrawn) or when its cleanup could not be confirmed.
 */
export function terminalRunErrorTitle(status: SequencedRunError['status']): string {
  return status === 'failed' ? 'Run failed' : status === 'cancelled' ? 'Run cancelled' : 'Run cleanup issue'
}
export function hasRunDiagnostic<T extends { status: string; error: string | null; stopReason?: string | null }>(
  run: T,
): run is T & { status: SequencedRunError['status'] } {
  return hasTerminalRunError(run) || isStepLimitedRun(run)
}
export type SequencedCompaction = {
  id: string
  cutoffKind: 'ordinary_turn' | 'run' | 'provider_turn'
  cutoffSourceId: string
  createdAt: string
  active?: boolean
  activeKnown?: boolean
}

type TranscriptItem<Message, Tool> =
  | { kind: 'message'; message: Message }
  | { kind: 'tool'; tool: Tool }

type OrderedItem<Message, Tool, Reasoning, FailedRun> =
  | TranscriptItem<Message, Tool>
  | { kind: 'reasoning'; reasoning: Reasoning }
  | { kind: 'failure'; run: FailedRun }

type OrderEntry<Item> = {
  item: Item
  at: TimestampKey
  rank: number
  id: string
  runId: string | null
  sequence: number | null
}

const compareEntryTime = <Item>(left: OrderEntry<Item>, right: OrderEntry<Item>) =>
  compareTimestampKeys(left.at, right.at) || left.rank - right.rank || compareText(left.id, right.id)

/** One total, input-order-independent transcript order. Items of one run keep their
 * durable run sequence (a failed run's diagnostic last); runs, unsequenced messages
 * and concurrent runs interleave by each chain's next durable timestamp. A pairwise
 * comparator mixing both rules is not transitive when a run's timestamps disagree
 * with its sequence, so chains are merged instead of sorted together. Equal keys
 * order message, tool, reasoning, failure, then by ID.
 */
export function orderedTranscriptItemsWithReasoning<
  Message extends SequencedMessage & { id: string },
  Tool extends SequencedTool & { id: string },
  Reasoning extends SequencedReasoning & { id: string },
  FailedRun extends SequencedRunError = SequencedRunError,
>(
  messages: readonly Message[],
  tools: readonly Tool[],
  reasoning: readonly Reasoning[] = [],
  failedRuns: readonly FailedRun[] = [],
): OrderedItem<Message, Tool, Reasoning, FailedRun>[] {
  type Item = OrderedItem<Message, Tool, Reasoning, FailedRun>
  const chains = new Map<string, OrderEntry<Item>[]>()
  const heads: OrderEntry<Item>[][] = []
  const add = (entry: OrderEntry<Item>) => {
    if (entry.runId === null || entry.runId === '' || entry.sequence === null) {
      heads.push([entry])
      return
    }
    const chain = chains.get(entry.runId)
    if (chain) chain.push(entry)
    else chains.set(entry.runId, [entry])
  }
  for (const message of messages) add({ item: { kind: 'message', message }, at: timestampKey(message.createdAt),
    rank: 0, id: message.id, runId: message.runId, sequence: message.runSequence })
  for (const tool of tools) add({ item: { kind: 'tool', tool }, at: timestampKey(tool.requestedAt),
    rank: 1, id: tool.id, runId: tool.runId, sequence: tool.runSequence })
  for (const item of reasoning) add({ item: { kind: 'reasoning', reasoning: item }, at: timestampKey(item.createdAt),
    rank: 2, id: item.id, runId: item.runId, sequence: item.runSequence })
  for (const run of failedRuns) add({ item: { kind: 'failure', run }, at: timestampKey(run.completedAt ?? run.createdAt),
    rank: 3, id: run.id, runId: run.id, sequence: Number.MAX_SAFE_INTEGER })
  for (const chain of chains.values()) {
    chain.sort((left, right) => left.sequence! - right.sequence! || left.rank - right.rank ||
      compareTimestampKeys(left.at, right.at) || compareText(left.id, right.id))
    heads.push(chain)
  }

  // k-way merge by each chain's head; a binary heap of chain cursors keeps it O(n log k).
  const cursors = heads.map((chain) => ({ chain, index: 0 }))
  const head = (cursor: { chain: OrderEntry<Item>[]; index: number }) => cursor.chain[cursor.index]!
  const before = (a: number, b: number) => compareEntryTime(head(cursors[a]!), head(cursors[b]!)) < 0
  const swap = (a: number, b: number) => { const held = cursors[a]!; cursors[a] = cursors[b]!; cursors[b] = held }
  const siftDown = (start: number) => {
    let index = start
    for (;;) {
      const left = index * 2 + 1
      const right = left + 1
      let smallest = index
      if (left < cursors.length && before(left, smallest)) smallest = left
      if (right < cursors.length && before(right, smallest)) smallest = right
      if (smallest === index) return
      swap(index, smallest)
      index = smallest
    }
  }
  for (let index = (cursors.length >> 1) - 1; index >= 0; index -= 1) siftDown(index)
  const result: Item[] = []
  while (cursors.length > 0) {
    const cursor = cursors[0]!
    result.push(head(cursor).item)
    cursor.index += 1
    if (cursor.index === cursor.chain.length) {
      const last = cursors.pop()!
      if (cursors.length === 0) break
      cursors[0] = last
    }
    siftDown(0)
  }
  return result
}

/** Places each boundary after the last loaded item of its cutoff source, in chronological
 * order when several share one anchor. An unanchored boundary is kept (at the start) only
 * while it is the known-active summary; older unanchored history is omitted.
 */
export function insertCompactionBoundaries<
  Message extends SequencedMessage & { id: string },
  Tool extends SequencedTool & { id: string },
  Reasoning extends SequencedReasoning & { id: string },
  FailedRun extends SequencedRunError,
  Compaction extends SequencedCompaction,
>(
  items: readonly OrderedItem<Message, Tool, Reasoning, FailedRun>[],
  compactions: readonly Compaction[],
): Array<OrderedItem<Message, Tool, Reasoning, FailedRun> | { kind: 'compaction'; compaction: Compaction }> {
  type Item = OrderedItem<Message, Tool, Reasoning, FailedRun> | { kind: 'compaction'; compaction: Compaction }
  if (compactions.length === 0) return [...items]
  const lastByRun = new Map<string, number>()
  const lastByProviderTurn = new Map<string, number>()
  const messageIndex = new Map<string, number>()
  items.forEach((item, index) => {
    const runId = item.kind === 'message' ? item.message.runId
      : item.kind === 'tool' ? item.tool.runId
        : item.kind === 'reasoning' ? item.reasoning.runId : item.run.id
    if (runId !== null) lastByRun.set(runId, index)
    if (item.kind === 'tool' && item.tool.providerTurnId) lastByProviderTurn.set(item.tool.providerTurnId, index)
    if (item.kind === 'message') messageIndex.set(item.message.id, index)
  })
  const leading: Item[] = []
  const following = new Map<number, Item[]>()
  for (const compaction of sortByTimestampThenId(compactions, (item) => item.createdAt, (item) => item.id)) {
    const anchors = compaction.cutoffKind === 'run' ? lastByRun
      : compaction.cutoffKind === 'provider_turn' ? lastByProviderTurn : messageIndex
    const anchor = anchors.get(compaction.cutoffSourceId)
    if (anchor !== undefined) {
      const group = following.get(anchor)
      if (group) group.push({ kind: 'compaction', compaction })
      else following.set(anchor, [{ kind: 'compaction', compaction }])
    } else if (compaction.active && compaction.activeKnown !== false) {
      leading.push({ kind: 'compaction', compaction })
    }
  }
  const result: Item[] = leading
  items.forEach((item, index) => {
    result.push(item)
    const group = following.get(index)
    if (group) result.push(...group)
  })
  return result
}

// Turn inputs Harness writes itself (ConversationWakes, YieldUntilTool, SubagentStore): a wake turn is stored as a user
// message, since that is what the model receives, but nobody typed it. The run says so (`wake`); the header it opens
// with only names the kind of notice.
const CRON_RESULT_HEADER = '[Harness scheduled job result]'
const harnessNotices: readonly (readonly [string, string])[] = [
  ['[Harness timer elapsed]', 'Timer elapsed'],
  ['[Harness background job completed]', 'Background job finished'],
  ['[Harness background job interrupted]', 'Background job interrupted'],
  ['[Harness subagent result]', 'Subagent result'],
  // Reports too long to join the turn before its context was measured, and one that comes in parts (LongWakes).
  ['[Harness reports]', 'Subagent result'],
  ['[Harness event part ', 'Subagent result'],
  ['[Harness agent message]', 'Agent message'],
  ['[Harness team wait]', 'Team wait ended'],
  ['[Harness execution runtime started]', 'Execution runtime restarted'],
  // RunWorker's recovery wake: a server stop or restart interrupted the previous turn, and this one continues it by itself.
  ['[Harness run interrupted]', 'Resumed after interruption'],
  [CRON_RESULT_HEADER, 'Scheduled job result'],
  ['[Harness heartbeat report]', 'Heartbeat report'],
  ['[Harness task ledger]', 'Task ledger'],
  ['[Harness goal]', 'Goal'],
]
// Events delivered together open with their count and one explanation (ConversationWakes.BatchContent), then each in full.
const EVENTS_PREAMBLE = /^\[Harness events: [^\n]*\n[^\n]*\n\n/

/** What a turn-opening user message is when Harness wrote it: the opening message of a wake run (`run.wake`, set by
 * the server for exactly those turns), named after its header, or the first event's ("Harness notice" for one this page
 * does not know).
 * Null for a person's own text, whatever it opens with. The transcript labels a notice as Harness's and offers no Edit. */
export function harnessNoticeLabel(message: { role: string; runSequence: number | null; content: string },
  run: { wake?: boolean } | null | undefined): string | null {
  if (message.role !== 'user' || message.runSequence !== 0 || run?.wake !== true) return null
  const notice = message.content.replace(EVENTS_PREAMBLE, '')
  return harnessNotices.find(([header]) => notice.startsWith(header))?.[1] ?? 'Harness notice'
}

/** The job a "Scheduled job result" notice reports (CronDelivery writes "Job ID: <uuid>" on its second line), or null.
 * Only for a message `harnessNoticeLabel` called a notice: CronDelivery's notice run is a wake run (`wake:cron-result:…`). */
export function cronResultJobId(message: { role: string; runSequence: number | null; content: string }): string | null {
  if (message.role !== 'user' || message.runSequence !== 0 || !message.content.startsWith(CRON_RESULT_HEADER)) return null
  return /^\[Harness scheduled job result\]\nJob ID: ([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\n/.exec(message.content)?.[1] ?? null
}
