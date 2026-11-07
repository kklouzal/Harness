import { api } from './appApi.ts'
import { isRecord } from './jsonValues.ts'
import { compareText, compareTimestamps } from './timestampOrder.ts'

// History windows (docs/api.md): a conversation's messages, reasoning, runs and tool rows are read for the runs from the
// window's first run onwards, and an older window is read when the reader scrolls past the top. Every read of the held
// history covers exactly that window, so it is still the complete membership the reconciliation needs. A view that
// follows the newest history lets go of older windows again once it holds two windows' worth, so that the window it
// reconciles stays bounded while the conversation grows.

/** Messages and tool rows in one window: the newest on open, then one more per scroll past the top. */
export const HISTORY_WINDOW_ITEMS = 200

/** The first run of the loaded history when older history exists; null when the whole history is loaded. */
export type HistoryFloor = { runId: string; createdAt: string } | null

type RunKey = { id: string; createdAt: string }

/** The server's run order, `(created_at, id)`. */
export const compareRunOrder = (left: RunKey, right: RunKey) =>
  compareTimestamps(left.createdAt, right.createdAt) || compareText(left.id, right.id)

const conversationPath = (conversationId: string) => `/api/conversations/${encodeURIComponent(conversationId)}`

/** Where the newest window before `beforeRunId` (or the newest of all) starts; null when it reaches the first run. */
export async function readHistoryWindowStart(conversationId: string, beforeRunId: string | null,
  signal: AbortSignal, request: typeof api = api): Promise<string | null> {
  const query = new URLSearchParams({ limit: String(HISTORY_WINDOW_ITEMS) })
  if (beforeRunId !== null) query.set('beforeRunId', beforeRunId)
  const value = await request<unknown>(`${conversationPath(conversationId)}/history-window?${query}`, { signal })
  if (!isRecord(value) || !(value.fromRunId === null || typeof value.fromRunId === 'string'))
    throw new Error('History window returned an invalid response.')
  return value.fromRunId
}

export type HistoryList = 'messages' | 'reasoning-messages?includeContent=false' | 'runs' | 'tool-executions?includeOutput=false'

/** A list read narrowed to the runs from `fromRunId` (inclusive) to `beforeRunId` (exclusive); whole without either. */
export function historyListPath(conversationId: string, list: HistoryList, fromRunId: string | null,
  beforeRunId: string | null = null): string {
  const [name, own] = list.split('?') as [string, string | undefined]
  const query = new URLSearchParams(own)
  if (fromRunId !== null) query.set('fromRunId', fromRunId)
  if (beforeRunId !== null) query.set('beforeRunId', beforeRunId)
  const text = query.toString()
  return `${conversationPath(conversationId)}/${name}${text ? `?${text}` : ''}`
}

/** The floor after a read of the window that starts at `fromRunId`; that run is among the read runs. */
export function historyFloorAfterRead(fromRunId: string | null, runs: readonly RunKey[]): HistoryFloor {
  if (fromRunId === null) return null
  const run = runs.find((row) => row.id === fromRunId)
  if (!run) throw new Error('The history window changed while it was read. Reload the conversation.')
  return { runId: run.id, createdAt: run.createdAt }
}

type SnapshotWindow = {
  messages: { runId: string | null }[]; reasoningMessages: { runId: string }[]; runs: RunKey[]; toolExecutions: { runId: string }[]
  coverage?: { messagesComplete: boolean; reasoningComplete: boolean; runsComplete: boolean; toolsComplete: boolean }
}

/** The window a live snapshot sets when it is applied before any read has set one (the first read failed, or a view that
 * reads only for a partial snapshot): the whole history when the snapshot lists all its rows, else from the newest run
 * at which each partial list still holds every row (its oldest listed row's run). What the snapshot puts in that window
 * is its newest rows, and every later read of the window covers them. Undefined when the snapshot cannot say. */
export function historyFloorOfSnapshot(snapshot: SnapshotWindow): HistoryFloor | undefined {
  const coverage = snapshot.coverage
  if (coverage === undefined) return undefined
  if (coverage.messagesComplete && coverage.reasoningComplete && coverage.runsComplete && coverage.toolsComplete) return null
  const runs = new Map(snapshot.runs.map((run) => [run.id, run]))
  const oldest = (keys: Iterable<RunKey | undefined>) => {
    let found: RunKey | undefined
    for (const key of keys) if (key !== undefined && (found === undefined || compareRunOrder(key, found) < 0)) found = key
    return found
  }
  const oldestOf = (rows: { runId: string | null }[]) => oldest(rows.map((row) => row.runId === null ? undefined : runs.get(row.runId)))
  const starts = [
    coverage.messagesComplete ? undefined : oldestOf(snapshot.messages),
    coverage.reasoningComplete ? undefined : oldestOf(snapshot.reasoningMessages),
    coverage.toolsComplete ? undefined : oldestOf(snapshot.toolExecutions),
    coverage.runsComplete ? undefined : oldest(snapshot.runs),
  ]
  let floor: RunKey | undefined
  for (const start of starts) if (start !== undefined && (floor === undefined || compareRunOrder(start, floor) > 0)) floor = start
  return floor === undefined ? undefined : { runId: floor.id, createdAt: floor.createdAt }
}

/** Messages and tool rows a view following the newest history holds before it releases all but the newest window. */
export const HISTORY_RELEASE_ITEMS = 2 * HISTORY_WINDOW_ITEMS

type HeldRows = { messages: readonly { runId: string | null }[]; toolExecutions: readonly { runId: string }[]; runs: readonly RunKey[] }

/** The floor a view that follows the newest history moves to once it holds more than HISTORY_RELEASE_ITEMS messages and
 * tool rows, so that each repair keeps reading about one window instead of everything that arrived while it was open:
 * where the newest window of HISTORY_WINDOW_ITEMS starts among the held runs (whole runs, at least one, counted as
 * `history-window` counts), and never after a run in `keep`. Undefined when nothing would be released. The rows before
 * it are released (historyRelease) and read again as the next older window, so the server keeps every one of them. */
export function releasedHistoryFloor(floor: HistoryFloor | undefined, rows: HeldRows,
  keep: ReadonlySet<string> = new Set()): HistoryFloor | undefined {
  if (floor === undefined || rows.messages.length + rows.toolExecutions.length <= HISTORY_RELEASE_ITEMS) return undefined
  const items = new Map<string, number>()
  const count = (runId: string | null) => { if (runId !== null) items.set(runId, (items.get(runId) ?? 0) + 1) }
  for (const row of rows.messages) count(row.runId)
  for (const row of rows.toolExecutions) count(row.runId)
  const start = floor === null ? null : { id: floor.runId, createdAt: floor.createdAt }
  // An older queued or running run is held but outside the window (withinHistoryWindow).
  const held = rows.runs.filter((run) => start === null || compareRunOrder(run, start) >= 0).sort(compareRunOrder)
  let first = held.length
  let total = 0
  for (let index = held.length - 1; index >= 0; index -= 1) {
    total += items.get(held[index]!.id) ?? 0
    if (first < held.length && total > HISTORY_WINDOW_ITEMS) break
    first = index
  }
  const kept = held.findIndex((run) => keep.has(run.id))
  if (kept >= 0 && kept < first) first = kept
  if (first <= 0) return undefined
  return { runId: held[first]!.id, createdAt: held[first]!.createdAt }
}

/** What a view keeps when it releases the rows before `floor` (releasedHistoryFloor): what a read of the window from
 * `floor` returns, as withinHistoryWindow. `heldRuns` are the runs it held; a row of any other run arrived since and
 * is kept, as is a queued or running run, which the window's runs read lists however old. */
export function historyRelease(floor: { runId: string; createdAt: string }, heldRuns: readonly RunKey[]) {
  const start = { id: floor.runId, createdAt: floor.createdAt }
  const released = new Set(heldRuns.filter((run) => compareRunOrder(run, start) < 0).map((run) => run.id))
  return {
    message: (row: { runId: string | null; createdAt: string }) => row.runId === null
      ? compareTimestamps(row.createdAt, floor.createdAt) >= 0 : !released.has(row.runId),
    ofRun: (row: { runId: string }) => !released.has(row.runId),
    run: (run: { id: string; status: string }) => !released.has(run.id) || run.status === 'queued' || run.status === 'running',
  }
}

type WindowRows<M, R, U, T> = { messages: M[]; reasoningMessages: R[]; runs: U[]; toolExecutions: T[] }

/** The rows of a live snapshot that belong to the held window, so that every later read of the window still covers
 * everything held: runs from the floor on (and any queued or running run, as the runs read lists them), the rows of
 * those runs, and messages without a run created from the floor run's time on. `knownRuns` are the runs already held;
 * a row of a run neither holds is older than the floor. */
export function withinHistoryWindow<
  M extends { runId: string | null; createdAt: string },
  R extends { runId: string },
  U extends RunKey & { status: string },
  T extends { runId: string },
>(floor: HistoryFloor, rows: WindowRows<M, R, U, T>, knownRuns: readonly RunKey[]): WindowRows<M, R, U, T> {
  if (floor === null) return rows
  const start = { id: floor.runId, createdAt: floor.createdAt }
  const inWindow = (run: RunKey) => compareRunOrder(run, start) >= 0
  const runs = new Map<string, RunKey>()
  for (const run of knownRuns) runs.set(run.id, run)
  for (const run of rows.runs) runs.set(run.id, run)
  const ofWindowRun = (row: { runId: string }) => {
    const run = runs.get(row.runId)
    return run !== undefined && inWindow(run)
  }
  return {
    messages: rows.messages.filter((message) => message.runId === null
      ? compareTimestamps(message.createdAt, floor.createdAt) >= 0 : ofWindowRun({ runId: message.runId })),
    reasoningMessages: rows.reasoningMessages.filter(ofWindowRun),
    runs: rows.runs.filter((run) => inWindow(run) || run.status === 'queued' || run.status === 'running'),
    toolExecutions: rows.toolExecutions.filter(ofWindowRun),
  }
}
