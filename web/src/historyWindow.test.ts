import assert from 'node:assert/strict'
import test from 'node:test'
import {
  compactionAnchorHeld, compareRunOrder, historyCutLinked, historyFloorAfterRead, historyFloorOfSnapshot, historyHoldsRun, historyListPath, historyRelease,
  historyWindowCut, readHistoryWindowStart, releasedHistoryFloor, withinHistoryWindow, HISTORY_RELEASE_ITEMS, HISTORY_WINDOW_ITEMS,
  type HistoryCutRow,
} from './historyWindow.ts'

const run = (id: string, createdAt: string, status = 'succeeded') => ({ id, createdAt, status })

test('run order is the server order: time to the sub-millisecond, then the id', () => {
  assert.ok(compareRunOrder(run('b', '2026-01-01T00:00:00.0001Z'), run('a', '2026-01-01T00:00:00.00011Z')) < 0)
  assert.ok(compareRunOrder(run('a', '2026-01-01T00:00:00.1Z'), run('b', '2026-01-01T00:00:00.100Z')) < 0)
  assert.equal(compareRunOrder(run('a', '2026-01-01T00:00:00Z'), run('a', '2026-01-01T00:00:00.000Z')), 0)
})

test('list paths keep the list\'s own query and add the window cursors', () => {
  assert.equal(historyListPath('c 1', 'messages', null), '/api/conversations/c%201/messages')
  assert.equal(historyListPath('c', 'tool-executions?includeOutput=false', { runId: 'r1', runSequence: null }),
    '/api/conversations/c/tool-executions?includeOutput=false&fromRunId=r1')
  assert.equal(historyListPath('c', 'runs', { runId: 'r1', runSequence: null }, { runId: 'r9', runSequence: null }),
    '/api/conversations/c/runs?fromRunId=r1&beforeRunId=r9')
  assert.equal(historyListPath('c', 'reasoning-messages?includeContent=false', null, { runId: 'r9', runSequence: null }),
    '/api/conversations/c/reasoning-messages?includeContent=false&beforeRunId=r9')
  // A position inside a run carries its run sequence; 0 is a position, not an absent one.
  assert.equal(historyListPath('c', 'messages', { runId: 'r1', runSequence: 0 }, { runId: 'r1', runSequence: 37 }),
    '/api/conversations/c/messages?fromRunId=r1&fromRunSequence=0&beforeRunId=r1&beforeRunSequence=37')
})

test('the window start is read with the item budget and an optional cursor, and validated', async () => {
  const paths: string[] = []
  const reply = (value: unknown) => (async <T,>(path: string) => { paths.push(path); return value as T }) as never
  const signal = new AbortController().signal
  assert.deepEqual(await readHistoryWindowStart('c', null, signal, reply({ fromRunId: 'r5', fromRunSequence: null })),
    { runId: 'r5', runSequence: null })
  assert.deepEqual(await readHistoryWindowStart('c', { runId: 'r5', runSequence: null }, signal,
    reply({ fromRunId: 'r5', fromRunSequence: 12 })), { runId: 'r5', runSequence: 12 })
  assert.equal(await readHistoryWindowStart('c', { runId: 'r5', runSequence: 12 }, signal,
    reply({ fromRunId: null, fromRunSequence: null })), null)
  // A server without run sequences answers whole runs.
  assert.deepEqual(await readHistoryWindowStart('c', null, signal, reply({ fromRunId: 'r5' })), { runId: 'r5', runSequence: null })
  assert.deepEqual(paths, [`/api/conversations/c/history-window?limit=${HISTORY_WINDOW_ITEMS}`,
    `/api/conversations/c/history-window?limit=${HISTORY_WINDOW_ITEMS}&beforeRunId=r5`,
    `/api/conversations/c/history-window?limit=${HISTORY_WINDOW_ITEMS}&beforeRunId=r5&beforeRunSequence=12`,
    `/api/conversations/c/history-window?limit=${HISTORY_WINDOW_ITEMS}`])
  for (const invalid of [{ fromRunId: 5 }, [], { fromRunId: 'r5', fromRunSequence: -1 }, { fromRunId: 'r5', fromRunSequence: 1.5 },
    { fromRunId: 'r5', fromRunSequence: '3' }, { fromRunId: null, fromRunSequence: 3 }])
    await assert.rejects(readHistoryWindowStart('c', null, signal, reply(invalid)), /invalid response/, JSON.stringify(invalid))
})

test('the floor is the read window\'s first position, or none when the window reaches the start', () => {
  const runs = [run('r1', '2026-01-01T00:00:01Z'), run('r2', '2026-01-01T00:00:02Z')]
  assert.deepEqual(historyFloorAfterRead({ runId: 'r1', runSequence: null }, runs),
    { runId: 'r1', createdAt: '2026-01-01T00:00:01Z', runSequence: null })
  assert.deepEqual(historyFloorAfterRead({ runId: 'r2', runSequence: 40 }, runs),
    { runId: 'r2', createdAt: '2026-01-01T00:00:02Z', runSequence: 40 })
  assert.equal(historyFloorAfterRead(null, runs), null)
  assert.throws(() => historyFloorAfterRead({ runId: 'r0', runSequence: null }, runs), /changed while it was read/)
  // An older window that ends inside the floor's run does not list that run: the floor it was read before supplies it.
  assert.deepEqual(historyFloorAfterRead({ runId: 'r3', runSequence: 7 }, [...runs, { id: 'r3', createdAt: '2026-01-01T00:00:03Z' }]),
    { runId: 'r3', createdAt: '2026-01-01T00:00:03Z', runSequence: 7 })
})

test('the held window has a run whole from its first run on, unless it starts inside that run', () => {
  const floor = { runId: 'b', createdAt: '2026-10-01T00:02:00Z', runSequence: null }
  assert.equal(historyHoldsRun(floor, run('a', '2026-10-01T00:01:00Z')), false)
  assert.equal(historyHoldsRun(floor, run('b', '2026-10-01T00:02:00Z')), true)
  assert.equal(historyHoldsRun(floor, run('c', '2026-10-01T00:03:00Z')), true)
  assert.equal(historyHoldsRun({ ...floor, runSequence: 4 }, run('b', '2026-10-01T00:02:00Z')), false)
})

test('a snapshot contributes only rows of the held window', () => {
  const floor = { runId: 'r5', createdAt: '2026-01-01T00:00:05Z', runSequence: null }
  const old = run('r4', '2026-01-01T00:00:05Z')      // the same time as the floor, an earlier id
  const first = run('r5', '2026-01-01T00:00:05Z')
  const next = run('r6', '2026-01-01T00:00:06Z')
  const busy = run('r1', '2026-01-01T00:00:01Z', 'running')
  const message = (id: string, runId: string | null, createdAt = '2026-01-01T00:00:07Z', runSequence: number | null = runId === null ? null : 1) =>
    ({ id, runId, createdAt, runSequence })
  const rows = {
    messages: [message('m4', 'r4'), message('m5', 'r5'), message('m6', 'r6'), message('m3', 'r3'),
      message('loose-old', null, '2026-01-01T00:00:04.9999Z'), message('loose-new', null, '2026-01-01T00:00:05Z')],
    reasoningMessages: [{ id: 'x4', runId: 'r4', runSequence: 2 }, { id: 'x6', runId: 'r6', runSequence: 2 }],
    runs: [old, next, busy],
    toolExecutions: [{ id: 't4', runId: 'r4', runSequence: 3 }, { id: 't5', runId: 'r5', runSequence: 3 }, { id: 't1', runId: 'r1', runSequence: 3 }],
  }
  const kept = withinHistoryWindow(floor, rows, [first])
  assert.deepEqual(kept.messages.map((row) => row.id), ['m5', 'm6', 'loose-new'])
  assert.deepEqual(kept.reasoningMessages.map((row) => row.id), ['x6'])
  // A queued or running run is held at any age, as the window's runs read lists it; its rows are not.
  assert.deepEqual(kept.runs.map((row) => row.id), ['r6', 'r1'])
  assert.deepEqual(kept.toolExecutions.map((row) => row.id), ['t5'])
  assert.equal(withinHistoryWindow(null, rows, []), rows)
  // A window that starts inside its run holds that run's rows from its sequence on, and the run itself.
  const inside = withinHistoryWindow({ ...floor, runSequence: 3 }, { ...rows, runs: [first, next], messages: [message('m5a', 'r5', undefined, 2),
    message('m5b', 'r5', undefined, 3), message('m6', 'r6', undefined, 0), message('loose-new', null, '2026-01-01T00:00:05Z')],
  reasoningMessages: [{ id: 'x5', runId: 'r5', runSequence: 2 }, { id: 'x5b', runId: 'r5', runSequence: 4 }],
  toolExecutions: [{ id: 't5a', runId: 'r5', runSequence: 1 }, { id: 't5b', runId: 'r5', runSequence: 3 }] }, [])
  assert.deepEqual(inside.messages.map((row) => row.id), ['m5b', 'm6', 'loose-new'])
  assert.deepEqual(inside.reasoningMessages.map((row) => row.id), ['x5b'])
  assert.deepEqual(inside.toolExecutions.map((row) => row.id), ['t5b'])
  assert.deepEqual(inside.runs.map((row) => row.id), ['r5', 'r6'])
})

test('a snapshot applied before any read sets the window its rows fill', () => {
  const runs = [run('r1', '2026-01-01T00:00:01Z'), run('r2', '2026-01-01T00:00:02Z'), run('r3', '2026-01-01T00:00:03Z'),
    run('r4', '2026-01-01T00:00:04Z')]
  const complete = { messagesComplete: true, reasoningComplete: true, runsComplete: true, toolsComplete: true }
  const message = (runId: string | null, runSequence: number | null) => ({ runId, runSequence, role: 'assistant' as const })
  const tool = (runId: string, runSequence: number) => ({ runId, runSequence, providerTurnId: `${runId}-${runSequence}` })
  const rows = {
    messages: [message('r3', 4), message(null, null), message('r4', 4)],
    reasoningMessages: [{ runId: 'r1', runSequence: 2 }],
    runs,
    toolExecutions: [tool('r2', 1), tool('r4', 1), tool('r0', 1)],
  }
  const floor = (runId: string, createdAt: string, runSequence: number | null) => ({ runId, createdAt, runSequence })
  // All rows listed (compactions are paged on their own): the whole history.
  assert.equal(historyFloorOfSnapshot({ ...rows, coverage: complete }), null)
  // A partial list holds every row from its oldest listed row on; the window starts where all partial lists do (r3 at 4),
  // moved to a turn start: none follows in r3, so the next run's.
  assert.deepEqual(historyFloorOfSnapshot({ ...rows, coverage: { ...complete, messagesComplete: false } }),
    floor('r4', '2026-01-01T00:00:04Z', null))
  // A row of a run the snapshot does not list cannot be placed: the oldest tool row is r2's at 1.
  assert.deepEqual(historyFloorOfSnapshot({ ...rows, coverage: { ...complete, toolsComplete: false } }),
    floor('r3', '2026-01-01T00:00:03Z', null))
  assert.deepEqual(historyFloorOfSnapshot({ ...rows, coverage: { ...complete, toolsComplete: false, reasoningComplete: false,
    messagesComplete: false } }), floor('r4', '2026-01-01T00:00:04Z', null))
  assert.deepEqual(historyFloorOfSnapshot({ ...rows, coverage: { ...complete, runsComplete: false } }),
    floor('r1', '2026-01-01T00:00:01Z', null))
  // Without coverage, or without a run to start at, the snapshot cannot say.
  assert.equal(historyFloorOfSnapshot(rows), undefined)
  assert.equal(historyFloorOfSnapshot({ ...rows, runs: [], coverage: { ...complete, messagesComplete: false } }), undefined)

  // One long run: replies at 3k+1 with two calls of one provider turn after each. The newest 4 replies start at 7, the
  // newest 6 calls at 11 (inside the turn of the reply at 10): the window moves on to the next turn, at 13.
  const long = Array.from({ length: 6 }, (_, k) => 3 * k + 1)
  const longRows = {
    messages: long.slice(-4).map((runSequence) => message('r4', runSequence)),
    reasoningMessages: [],
    runs: [runs[3]!],
    toolExecutions: long.flatMap((reply) => [reply + 1, reply + 2].map((runSequence) =>
      ({ runId: 'r4', runSequence, providerTurnId: `turn-${reply}` }))).slice(-6),
  }
  const partial = { ...complete, messagesComplete: false, toolsComplete: false }
  assert.deepEqual(historyFloorOfSnapshot({ ...longRows, coverage: partial }), floor('r4', '2026-01-01T00:00:04Z', 13))
  // A floor row that starts a turn (the reply at 13) is passed over too, since the row before a list's oldest row may be
  // missing from the snapshot: the window starts at the next turn, at 16.
  assert.deepEqual(historyFloorOfSnapshot({ ...longRows, messages: longRows.messages.slice(-2), coverage: partial }),
    floor('r4', '2026-01-01T00:00:04Z', 16))
  // Without a later turn start in the run the floor's row (the call at 18) is inside the turn of the reply at 16, whose
  // call at 17 the snapshot does not hold: the newest run is held from its start, as history-window starts a window whose
  // turn start it cannot see.
  assert.deepEqual(historyFloorOfSnapshot({ ...longRows, messages: longRows.messages.slice(-1),
    toolExecutions: longRows.toolExecutions.slice(-1), coverage: partial }), floor('r4', '2026-01-01T00:00:04Z', null))
  // An older run is held from the start of the next run the snapshot lists.
  const later = { messages: [message('r5', 0), message('r5', 1)], tools: [tool('r5', 2)], run: run('r5', '2026-01-01T00:00:05Z') }
  const twoRuns = { ...longRows, runs: [later.run, runs[2]!, runs[3]!], messages: [...longRows.messages.slice(-1), ...later.messages],
    toolExecutions: [...longRows.toolExecutions.slice(-1), ...later.tools] }
  assert.deepEqual(historyFloorOfSnapshot({ ...twoRuns, coverage: partial }), floor('r5', '2026-01-01T00:00:05Z', null))
  // A partial list that holds no row holds none of the run's rows, so no turn start can be judged in it: the calls at 17
  // and 18 are not a turn start after the calls at 14 and 15, since the reply at 16 may be missing.
  const blind = { ...longRows, messages: [], toolExecutions: longRows.toolExecutions.slice(-4) }
  assert.deepEqual(historyFloorOfSnapshot({ ...blind, coverage: partial }), floor('r4', '2026-01-01T00:00:04Z', null))
  assert.deepEqual(historyFloorOfSnapshot({ ...blind, runs: twoRuns.runs, toolExecutions: [...blind.toolExecutions, ...later.tools],
    coverage: partial }), floor('r5', '2026-01-01T00:00:05Z', null))
})

// Held rows of `count` runs r1..rN with `perRun` messages each (as messages; tool rows count the same).
function heldRuns(count: number, perRun: number, firstRun = 1) {
  const runs = Array.from({ length: count }, (_, index) => run(`r${firstRun + index}`, `2026-01-01T00:${String(firstRun + index).padStart(2, '0')}:00Z`))
  const messages = runs.flatMap((row) => Array.from({ length: perRun }, (_, index) =>
    ({ runId: row.id as string | null, runSequence: index as number | null, role: index === 0 ? 'user' as const : 'assistant' as const })))
  return { runs, messages, reasoningMessages: [] as { runId: string; runSequence: number }[],
    toolExecutions: [] as { runId: string; runSequence: number; providerTurnId: string | null }[] }
}
const at = (runId: string, minute: number, runSequence: number | null = null) =>
  ({ runId, createdAt: `2026-01-01T00:${String(minute).padStart(2, '0')}:00Z`, runSequence })

test('a view releases older windows only once it holds more than two windows, down to the newest window by whole runs', () => {
  assert.equal(HISTORY_RELEASE_ITEMS, 2 * HISTORY_WINDOW_ITEMS)
  // 40 runs of 10 items = 400: not yet.
  assert.equal(releasedHistoryFloor(null, heldRuns(40, 10)), undefined)
  // 41 runs: the newest 20 runs are 200 items, a 21st would exceed the window, so it starts at r22.
  assert.deepEqual(releasedHistoryFloor(null, heldRuns(41, 10)), at('r22', 22))
  // From a concrete floor the same; runs before the floor (an old running one) are not in the window.
  const rows = heldRuns(41, 10, 5)
  rows.runs.unshift(run('r1', '2026-01-01T00:01:00Z', 'running'))
  assert.deepEqual(releasedHistoryFloor(at('r5', 5), rows), at('r26', 26))
  // Tool rows count as messages do; messages without a run count toward the trigger only.
  const tools = heldRuns(41, 5)
  tools.toolExecutions = tools.runs.flatMap((row) => Array.from({ length: 5 }, (_, index) =>
    ({ runId: row.id, runSequence: 5 + index, providerTurnId: `${row.id}-${index}` })))
  assert.equal(releasedHistoryFloor(null, tools)?.runId, 'r22')
})

test('a release never passes the start of a run it must keep, and needs a window', () => {
  assert.equal(releasedHistoryFloor(null, heldRuns(41, 10), new Set(['r10']))?.runId, 'r10')
  assert.equal(releasedHistoryFloor(null, heldRuns(41, 10), new Set(['r30']))?.runId, 'r22')
  assert.equal(releasedHistoryFloor(null, heldRuns(41, 10), new Set(['r1'])), undefined)
  // Before any read has set the window there is none to release from.
  assert.equal(releasedHistoryFloor(undefined, heldRuns(41, 10)), undefined)
  // A kept run that is larger than a window is not cut either.
  assert.equal(releasedHistoryFloor(null, heldRuns(1, 500), new Set(['r1'])), undefined)
})

test('one run larger than a window is cut at the provider turn where its newest window starts, and only ever forwards', () => {
  // r3 holds its user message and 500 replies, each a provider turn of its own (1 item).
  const single = heldRuns(3, 1)
  single.messages.push(...Array.from({ length: 500 }, (_, index) => ({ runId: 'r3' as string | null, runSequence: index + 1 as number | null,
    role: 'assistant' as const })))
  // The newest 200 replies: sequences 301 to 500.
  assert.deepEqual(releasedHistoryFloor(null, single), at('r3', 3, 301))
  // A window already inside r3 (401 items held) moves forward only.
  const inside = { ...single, runs: single.runs.slice(2), messages: single.messages.filter((row) => row.runSequence! >= 100 && row.runId === 'r3') }
  assert.deepEqual(releasedHistoryFloor(at('r3', 3, 100), inside), at('r3', 3, 301))
  assert.equal(releasedHistoryFloor(at('r3', 3, 301), { ...inside, messages: inside.messages.filter((row) => row.runSequence! >= 301) }), undefined)
  // Tool calls of one provider turn stay together: 500 calls in pairs, the newest window holds 100 pairs.
  const pairs = heldRuns(1, 1)
  pairs.toolExecutions = Array.from({ length: 500 }, (_, index) => ({ runId: 'r1', runSequence: index + 1, providerTurnId: `turn-${index >> 1}` }))
  assert.deepEqual(releasedHistoryFloor(null, pairs), at('r1', 1, 301))
  // With a reply after them, 200 items would split a pair: the window holds the reply and 99 pairs.
  assert.deepEqual(releasedHistoryFloor(null, { ...pairs, messages: [...pairs.messages,
    { runId: 'r1', runSequence: 501, role: 'assistant' as const }] }), at('r1', 1, 303))
})

test('the window cut starts a window at a provider turn: never between reasoning, its reply and its tool calls', () => {
  // A user message, then four turns: reasoning, a reply and two calls of turn a; three calls of turn b; a reply and one
  // call of turn c; reasoning and a reply. Items (messages and calls) from the newest: 1, 2, 3, 3, then the user's 1.
  const rows: HistoryCutRow[] = [
    { runSequence: 0, kind: 0, turn: null },
    { runSequence: 1, kind: 3, turn: null }, { runSequence: 2, kind: 1, turn: null },
    { runSequence: 3, kind: 2, turn: 'a' }, { runSequence: 4, kind: 2, turn: 'a' },
    { runSequence: 5, kind: 2, turn: 'b' }, { runSequence: 6, kind: 2, turn: 'b' }, { runSequence: 7, kind: 2, turn: 'b' },
    { runSequence: 8, kind: 1, turn: null }, { runSequence: 9, kind: 2, turn: 'c' },
    { runSequence: 10, kind: 3, turn: null }, { runSequence: 11, kind: 1, turn: null },
  ]
  const shuffled = [...rows].reverse()
  assert.deepEqual([0, 1, 2, 3, 5, 6, 8, 9, 10, 100].map((budget) => historyWindowCut(shuffled, budget)),
    [10, 10, 10, 8, 8, 5, 5, 1, null, null])
  // Calls without a provider turn are each their own; rows at one sequence stay together.
  assert.equal(historyWindowCut([{ runSequence: 0, kind: 0, turn: null }, { runSequence: 1, kind: 2, turn: null },
    { runSequence: 2, kind: 2, turn: null }], 1), 2)
  assert.equal(historyWindowCut([{ runSequence: 0, kind: 0, turn: null }, { runSequence: 1, kind: 1, turn: null },
    { runSequence: 1, kind: 3, turn: null }, { runSequence: 2, kind: 1, turn: null }], 2), 1)
  assert.ok(historyCutLinked({ runSequence: 1, kind: 3, turn: null }, { runSequence: 2, kind: 0, turn: null }))
  assert.ok(!historyCutLinked({ runSequence: 1, kind: 2, turn: 'a' }, { runSequence: 2, kind: 1, turn: null }))
})

test('a release keeps what a read of the new window returns, and rows of runs it did not hold', () => {
  const runs = [run('r1', '2026-01-01T00:00:01Z'), run('r2', '2026-01-01T00:00:02Z', 'running'), run('r3', '2026-01-01T00:00:03Z')]
  const keep = historyRelease({ runId: 'r3', createdAt: '2026-01-01T00:00:03Z', runSequence: null }, runs)
  const message = (runId: string | null, createdAt = '2026-01-01T00:00:09Z', runSequence: number | null = runId === null ? null : 4) =>
    ({ runId, createdAt, runSequence })
  assert.deepEqual([message('r1'), message('r2'), message('r3'), message('r9'), message(null, '2026-01-01T00:00:02.999Z'),
    message(null, '2026-01-01T00:00:03Z')].map(keep.message), [false, false, true, true, false, true])
  assert.deepEqual(['r1', 'r2', 'r3', 'r9'].map((runId) => keep.ofRun({ runId, runSequence: 4 })), [false, false, true, true])
  // An older queued or running run stays listed, as the window's runs read lists it; its rows do not.
  assert.deepEqual(runs.map(keep.run), [false, true, true])
  // Inside a run: its rows before the window's sequence go, the run itself stays.
  const inside = historyRelease({ runId: 'r3', createdAt: '2026-01-01T00:00:03Z', runSequence: 5 }, runs)
  assert.deepEqual([3, 4, 5, 6].map((runSequence) => inside.ofRun({ runId: 'r3', runSequence })), [false, false, true, true])
  assert.deepEqual([message('r3', undefined, 4), message('r3', undefined, 5), message(null, '2026-01-01T00:00:03Z')].map(inside.message),
    [false, true, true])
  assert.deepEqual(runs.map(inside.run), [false, true, true])
})

test('a summary boundary is held when the rows hold its cutoff', () => {
  const rows = { messages: [{ id: 'm1', runId: 'r1' }], reasoningMessages: [{ runId: 'r2' }],
    toolExecutions: [{ runId: 'r3', providerTurnId: 'p1' }] }
  const boundary = (cutoffKind: 'ordinary_turn' | 'run' | 'provider_turn', cutoffSourceId: string) => ({ cutoffKind, cutoffSourceId })
  assert.deepEqual([boundary('ordinary_turn', 'm1'), boundary('ordinary_turn', 'm2'), boundary('provider_turn', 'p1'),
    boundary('provider_turn', 'p2'), boundary('run', 'r1'), boundary('run', 'r2'), boundary('run', 'r3'), boundary('run', 'r4')]
    .map((item) => compactionAnchorHeld(item, rows)), [true, false, true, false, true, true, true, false])
})
