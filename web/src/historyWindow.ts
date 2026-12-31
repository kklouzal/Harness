import { api } from './appApi.ts'
import {
  decodeConversationMessages, decodeConversationReasoning, decodeConversationRuns, decodeConversationToolExecutions, decodeRunsProviderMetrics,
} from './appState.ts'
import type { Message, ReasoningMessage, Run, ToolExecution } from './appTypes.ts'
import { isRecord } from './jsonValues.ts'
import { compareText, compareTimestamps } from './timestampOrder.ts'

// History windows (docs/api.md): a conversation's messages, reasoning, runs and tool rows are read from the window's first
// position onwards, and an older window is read when the reader scrolls past the top. A position is a run and a run
// sequence inside it, so a window may start inside a long run, at a provider turn. Every read of the held history covers
// exactly that window, so it is still the complete membership the reconciliation needs; each row's flags (rewound, its
// attachments) come with it, so a change made by an older row (a rewind earlier in the run) is seen by the read. A view
// that follows the newest history lets go of older windows again once it holds two windows' worth, so that the window it
// reconciles stays bounded while the conversation, or one run, grows.

/** Messages and tool rows in one window: the newest on open, then one more per scroll past the top. */
export const HISTORY_WINDOW_ITEMS = 200

/** A history position: a run, and the run sequence inside it where the window starts (null: the run's start). */
export type HistoryCursor = { runId: string; runSequence: number | null }

/** The first position of the loaded history when older history exists; null when the whole history is loaded. */
export type HistoryFloor = (HistoryCursor & { createdAt: string }) | null

type RunKey = { id: string; createdAt: string }

/** The server's run order, `(created_at, id)`. */
export const compareRunOrder = (left: RunKey, right: RunKey) =>
  compareTimestamps(left.createdAt, right.createdAt) || compareText(left.id, right.id)

const conversationPath = (conversationId: string) => `/api/conversations/${encodeURIComponent(conversationId)}`

const isRunSequence = (value: unknown): value is number => typeof value === 'number' && Number.isInteger(value) && value >= 0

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

/** One window of the history: its first position (null when it reaches the first run) and its rows. Reasoning and older
 * tool rows carry sizes; their text is read when a row opens. */
export type HistoryWindow = {
  from: HistoryCursor | null
  messages: Message[]
  reasoningMessages: ReasoningMessage[]
  runs: Run[]
  toolExecutions: ToolExecution[]
}

export async function readHistory(conversationId: string, range: HistoryRange, signal: AbortSignal,
  request: typeof api = api): Promise<HistoryWindow> {
  return decodeHistory(await request<unknown>(historyPath(conversationId, range), { signal }), conversationId)
}

function decodeHistory(value: unknown, conversationId: string): HistoryWindow {
  const runSequence = isRecord(value) ? value.fromRunSequence ?? null : undefined
  if (!isRecord(value) || !(value.fromRunId === null || typeof value.fromRunId === 'string')
    || !(runSequence === null || isRunSequence(runSequence)) || value.fromRunId === null && runSequence !== null)
    throw new Error('History window returned an invalid response.')
  return {
    from: value.fromRunId === null ? null : { runId: value.fromRunId, runSequence },
    messages: decodeConversationMessages(value.messages, conversationId),
    reasoningMessages: decodeConversationReasoning(value.reasoningMessages, conversationId),
    // Metrics first: an invalid telemetry DTO keeps its specific error.
    runs: decodeConversationRuns(decodeRunsProviderMetrics(value.runs), conversationId),
    toolExecutions: decodeConversationToolExecutions(value.toolExecutions, conversationId),
  }
}

/** One list from the position `from` on; whole when it is null. */
export function historyListPath(conversationId: string, list: 'messages' | 'runs', from: HistoryCursor | null): string {
  const query = new URLSearchParams()
  addCursor(query, 'from', from)
  return withQuery(`${conversationPath(conversationId)}/${list}`, query)
}

/** The floor after a read of the window that starts at `from`; its run is among `runs`: the read runs (a run sits at its
 * end, so a window starting inside it lists it), and for an older window that ends inside that same run, the floor it was
 * read before. */
export function historyFloorAfterRead(from: HistoryCursor | null, runs: readonly RunKey[]): HistoryFloor {
  if (from === null) return null
  const run = runs.find((row) => row.id === from.runId)
  if (!run) throw new Error('The history window changed while it was read. Reload the conversation.')
  return { runId: run.id, createdAt: run.createdAt, runSequence: from.runSequence }
}

/** The window from `floor` on holds the run from its start: it is no use to read older history for one of its rows. */
export const historyHoldsRun = (floor: Exclude<HistoryFloor, null>, run: RunKey) =>
  run.id === floor.runId ? floor.runSequence === null : compareRunOrder(run, { id: floor.runId, createdAt: floor.createdAt }) > 0

/** A row of the floor's run lies before the floor when the window starts inside that run after it. */
const beforeFloorInRun = (floor: HistoryCursor, row: { runId: string; runSequence: number | null }) =>
  row.runId === floor.runId && floor.runSequence !== null && (row.runSequence ?? -1) < floor.runSequence

// A message that reached the agent during its run (`delivered`) goes with the row it follows: it takes no part in where a
// window is cut, and the server does not count it either.
type RunRows = {
  messages: readonly { runId: string | null; runSequence: number | null; role: 'user' | 'assistant'; delivered?: object }[]
  reasoningMessages: readonly { runId: string; runSequence: number }[]
  toolExecutions: readonly { runId: string; runSequence: number; providerTurnId?: string | null }[]
}

type SnapshotWindow = RunRows & {
  runs: RunKey[]
  coverage?: { messagesComplete: boolean; reasoningComplete: boolean; runsComplete: boolean; toolsComplete: boolean }
}

/** The window a live snapshot sets when it is applied before any read has set one (the first read failed, or a view that
 * reads only for a partial snapshot): the whole history when the snapshot lists all its rows, else from the newest
 * position at which each partial list still holds every row (its oldest listed row; for runs, its oldest run's start).
 * A position inside a run is moved to a provider-turn start (historyCutLinked), so that no turn is held in part: the next
 * turn that starts in that run, else the start of the next run the snapshot lists, else (the newest run) back to the
 * run's start, as history-window starts a window whose turn start it cannot see. Every later read of the window covers
 * the snapshot's rows in it. Undefined when the snapshot cannot say. */
export function historyFloorOfSnapshot(snapshot: SnapshotWindow): HistoryFloor | undefined {
  const coverage = snapshot.coverage
  if (coverage === undefined) return undefined
  if (coverage.messagesComplete && coverage.reasoningComplete && coverage.runsComplete && coverage.toolsComplete) return null
  const runs = new Map(snapshot.runs.map((run) => [run.id, run]))
  type Position = { run: RunKey; runSequence: number | null }
  const compare = (left: Position, right: Position) =>
    compareRunOrder(left.run, right.run) || (left.runSequence ?? -1) - (right.runSequence ?? -1)
  const oldest = (positions: Iterable<Position | undefined>) => {
    let found: Position | undefined
    for (const position of positions) if (position !== undefined && (found === undefined || compare(position, found) < 0)) found = position
    return found
  }
  const oldestOf = (rows: readonly { runId: string | null; runSequence: number | null }[]) => oldest(rows.map((row) => {
    const run = row.runId === null ? undefined : runs.get(row.runId)
    return run === undefined ? undefined : { run, runSequence: row.runSequence }
  }))
  // Each partial list of a run's rows holds every row from its oldest one on; one that holds no row it can place holds
  // none of them.
  const rowStarts = [
    coverage.messagesComplete ? null : oldestOf(snapshot.messages),
    coverage.reasoningComplete ? null : oldestOf(snapshot.reasoningMessages),
    coverage.toolsComplete ? null : oldestOf(snapshot.toolExecutions),
  ]
  const starts = [...rowStarts, coverage.runsComplete ? undefined : oldest(snapshot.runs.map((run) => ({ run, runSequence: null })))]
  let floor: Position | undefined
  for (const start of starts) if (start && (floor === undefined || compare(start, floor) > 0)) floor = start
  if (floor === undefined) return undefined
  const run = floor.run, at = (start: RunKey, runSequence: number | null) => ({ runId: start.id, createdAt: start.createdAt, runSequence })
  if (floor.runSequence === null) return at(run, null)
  if (rowStarts.every((start) => start !== undefined)) {
    // The first turn that starts after the floor's own row, judged by the row before it: the snapshot holds every row of
    // the run from the floor on.
    const rows = cutRowsOfRun(snapshot, run.id).sort((left, right) => left.runSequence - right.runSequence || cutRank(left) - cutRank(right))
    for (let index = 1; index < rows.length; index += 1) {
      const row = rows[index]!, previous = rows[index - 1]!
      if (row.runSequence > floor.runSequence && row.runSequence !== previous.runSequence && !historyCutLinked(previous, row))
        return at(run, row.runSequence)
    }
  }
  // No turn start can be seen after the floor's row: the next run starts one, else the window holds the run's turns whole.
  let next: RunKey | undefined
  for (const later of snapshot.runs) if (compareRunOrder(later, run) > 0 && (next === undefined || compareRunOrder(later, next) < 0)) next = later
  return next === undefined ? at(run, null) : at(next, null)
}

/** Messages and tool rows a view following the newest history holds before it releases all but the newest window. */
export const HISTORY_RELEASE_ITEMS = 2 * HISTORY_WINDOW_ITEMS

/** A run's row as the window cut sees it: 0 the user message, 1 a reply, 2 a tool call (with its provider turn), 3 reasoning. */
export type HistoryCutRow = { runSequence: number; kind: 0 | 1 | 2 | 3; turn: string | null }

/** A window never starts between reasoning and what follows it, a reply and its tool calls, or two tool calls of one
 * provider turn (FeatureEndpoints.HistoryCutLinked). */
export const historyCutLinked = (previous: HistoryCutRow, row: HistoryCutRow) => previous.kind === 3
  || previous.kind === 1 && row.kind === 2 || previous.kind === 2 && row.kind === 2 && row.turn !== null && row.turn === previous.turn

// At one sequence: messages, tool calls, then reasoning, as the transcript orders them.
const cutRank = (row: HistoryCutRow) => row.kind <= 1 ? 0 : row.kind - 1

/** One run's held rows as the window cut sees them. */
function cutRowsOfRun(rows: RunRows, runId: string): HistoryCutRow[] {
  const cut: HistoryCutRow[] = []
  for (const row of rows.messages) if (row.runId === runId && row.runSequence !== null && !row.delivered)
    cut.push({ runSequence: row.runSequence, kind: row.role === 'user' ? 0 : 1, turn: null })
  for (const row of rows.toolExecutions) if (row.runId === runId)
    cut.push({ runSequence: row.runSequence, kind: 2, turn: row.providerTurnId ?? null })
  for (const row of rows.reasoningMessages) if (row.runId === runId) cut.push({ runSequence: row.runSequence, kind: 3, turn: null })
  return cut
}

/** Where a window of at most `budget` messages and tool rows starts among one run's rows, as the server's
 * history-window cuts a run (FeatureEndpoints.HistoryWindowCutAsync): the oldest provider turn from which the rows fit,
 * else the newest turn. Null is the run's start. */
export function historyWindowCut(rows: readonly HistoryCutRow[], budget: number): number | null {
  // Newest first.
  const sorted = [...rows].sort((left, right) => right.runSequence - left.runSequence || cutRank(right) - cutRank(left))
  let cut: number | null = null
  let items = 0
  for (let index = 0; index < sorted.length; index += 1) {
    const row = sorted[index]!
    if (row.kind !== 3) items += 1
    const previous = sorted[index + 1]
    if (previous !== undefined && previous.runSequence === row.runSequence) continue
    if (previous !== undefined && historyCutLinked(previous, row)) continue
    const at = previous === undefined ? null : row.runSequence
    if (items > budget) return cut ?? at
    cut = at
  }
  return cut
}

type HeldRows = RunRows & { runs: readonly RunKey[] }

/** The floor a view that follows the newest history moves to once it holds more than HISTORY_RELEASE_ITEMS messages and
 * tool rows, so that each repair keeps reading about one window instead of everything that arrived while it was open:
 * where the newest window of HISTORY_WINDOW_ITEMS starts among the held rows, counted and cut as `history-window` does
 * (whole runs, or inside the newest run when it alone is larger, at a provider turn). Undefined when nothing would be
 * released. The rows before it are released (historyRelease) and read again as the next older window, so the server keeps
 * every one of them. */
export function releasedHistoryFloor(floor: HistoryFloor | undefined, rows: HeldRows): HistoryFloor | undefined {
  if (floor === undefined || rows.messages.length + rows.toolExecutions.length <= HISTORY_RELEASE_ITEMS) return undefined
  const items = new Map<string, number>()
  const count = (runId: string | null) => { if (runId !== null) items.set(runId, (items.get(runId) ?? 0) + 1) }
  for (const row of rows.messages) if (!row.delivered) count(row.runId)
  for (const row of rows.toolExecutions) count(row.runId)
  const start = floor === null ? null : { id: floor.runId, createdAt: floor.createdAt }
  // An older queued or running run is held but outside the window (withinHistoryWindow).
  const held = rows.runs.filter((run) => start === null || compareRunOrder(run, start) >= 0).sort(compareRunOrder)
  let first = held.length
  let runSequence: number | null = null
  let total = 0
  for (let index = held.length - 1; index >= 0; index -= 1) {
    const run = held[index]!
    total += items.get(run.id) ?? 0
    if (total <= HISTORY_WINDOW_ITEMS) { first = index; continue }
    if (first === held.length) {
      // The newest run alone is larger than a window: cut it, as the server's history-window does.
      runSequence = historyWindowCut(cutRowsOfRun(rows, run.id), HISTORY_WINDOW_ITEMS)
      first = index
    }
    break
  }
  if (first >= held.length) return undefined
  const run = held[first]!
  // Nothing before the held window's own start is released.
  if (start !== null && run.id === start.id && (runSequence ?? -1) <= (floor!.runSequence ?? -1)) return undefined
  if (first === 0 && runSequence === null) return undefined
  return { runId: run.id, createdAt: run.createdAt, runSequence }
}

/** What a view keeps when it releases the rows before `floor` (releasedHistoryFloor): what a read of the window from
 * `floor` returns, as withinHistoryWindow. `heldRuns` are the runs it held; a row of any other run arrived since and
 * is kept, as is a queued or running run, which the window's runs read lists however old. */
export function historyRelease(floor: NonNullable<HistoryFloor>, heldRuns: readonly RunKey[]) {
  const start = { id: floor.runId, createdAt: floor.createdAt }
  const released = new Set(heldRuns.filter((run) => compareRunOrder(run, start) < 0).map((run) => run.id))
  const ofRun = (row: { runId: string; runSequence: number | null }) => !released.has(row.runId) && !beforeFloorInRun(floor, row)
  return {
    message: (row: { runId: string | null; runSequence: number | null; createdAt: string }) => row.runId === null
      ? compareTimestamps(row.createdAt, floor.createdAt) >= 0 : ofRun({ runId: row.runId, runSequence: row.runSequence }),
    ofRun,
    run: (run: { id: string; status: string }) => !released.has(run.id) || run.status === 'queued' || run.status === 'running',
  }
}

type WindowRows<M, R, U, T> = { messages: M[]; reasoningMessages: R[]; runs: U[]; toolExecutions: T[] }

/** The rows of a live snapshot that belong to the held window, so that every later read of the window still covers
 * everything held: runs from the floor's run on (and any queued or running run, as the runs read lists them), the rows of
 * those runs from the floor's position on, and messages without a run created from the floor run's time on. `knownRuns`
 * are the runs already held; a row of a run neither holds is older than the floor. */
export function withinHistoryWindow<
  M extends { runId: string | null; runSequence: number | null; createdAt: string },
  R extends { runId: string; runSequence: number },
  U extends RunKey & { status: string },
  T extends { runId: string; runSequence: number },
>(floor: HistoryFloor, rows: WindowRows<M, R, U, T>, knownRuns: readonly RunKey[]): WindowRows<M, R, U, T> {
  if (floor === null) return rows
  const start = { id: floor.runId, createdAt: floor.createdAt }
  const inWindow = (run: RunKey) => compareRunOrder(run, start) >= 0
  const runs = new Map<string, RunKey>()
  for (const run of knownRuns) runs.set(run.id, run)
  for (const run of rows.runs) runs.set(run.id, run)
  const ofWindowRun = (row: { runId: string; runSequence: number | null }) => {
    const run = runs.get(row.runId)
    return run !== undefined && inWindow(run) && !beforeFloorInRun(floor, row)
  }
  return {
    messages: rows.messages.filter((message) => message.runId === null
      ? compareTimestamps(message.createdAt, floor.createdAt) >= 0 : ofWindowRun({ runId: message.runId, runSequence: message.runSequence })),
    reasoningMessages: rows.reasoningMessages.filter(ofWindowRun),
    runs: rows.runs.filter((run) => inWindow(run) || run.status === 'queued' || run.status === 'running'),
    toolExecutions: rows.toolExecutions.filter(ofWindowRun),
  }
}
