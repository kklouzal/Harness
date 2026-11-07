import assert from 'node:assert/strict'
import test from 'node:test'
import {
  compareRunOrder, historyFloorAfterRead, historyFloorOfSnapshot, historyListPath, historyRelease, readHistoryWindowStart,
  releasedHistoryFloor, withinHistoryWindow, HISTORY_RELEASE_ITEMS, HISTORY_WINDOW_ITEMS,
} from './historyWindow.ts'

const run = (id: string, createdAt: string, status = 'succeeded') => ({ id, createdAt, status })

test('run order is the server order: time to the sub-millisecond, then the id', () => {
  assert.ok(compareRunOrder(run('b', '2026-01-01T00:00:00.0001Z'), run('a', '2026-01-01T00:00:00.00011Z')) < 0)
  assert.ok(compareRunOrder(run('a', '2026-01-01T00:00:00.1Z'), run('b', '2026-01-01T00:00:00.100Z')) < 0)
  assert.equal(compareRunOrder(run('a', '2026-01-01T00:00:00Z'), run('a', '2026-01-01T00:00:00.000Z')), 0)
})

test('list paths keep the list\'s own query and add the window cursors', () => {
  assert.equal(historyListPath('c 1', 'messages', null), '/api/conversations/c%201/messages')
  assert.equal(historyListPath('c', 'tool-executions?includeOutput=false', 'r1'),
    '/api/conversations/c/tool-executions?includeOutput=false&fromRunId=r1')
  assert.equal(historyListPath('c', 'runs', 'r1', 'r9'), '/api/conversations/c/runs?fromRunId=r1&beforeRunId=r9')
  assert.equal(historyListPath('c', 'reasoning-messages?includeContent=false', null, 'r9'),
    '/api/conversations/c/reasoning-messages?includeContent=false&beforeRunId=r9')
})

test('the window start is read with the item budget and an optional cursor, and validated', async () => {
  const paths: string[] = []
  const reply = (value: unknown) => (async <T,>(path: string) => { paths.push(path); return value as T }) as never
  const signal = new AbortController().signal
  assert.equal(await readHistoryWindowStart('c', null, signal, reply({ fromRunId: 'r5' })), 'r5')
  assert.equal(await readHistoryWindowStart('c', 'r5', signal, reply({ fromRunId: null })), null)
  assert.deepEqual(paths, [`/api/conversations/c/history-window?limit=${HISTORY_WINDOW_ITEMS}`,
    `/api/conversations/c/history-window?limit=${HISTORY_WINDOW_ITEMS}&beforeRunId=r5`])
  await assert.rejects(readHistoryWindowStart('c', null, signal, reply({ fromRunId: 5 })), /invalid response/)
  await assert.rejects(readHistoryWindowStart('c', null, signal, reply([])), /invalid response/)
})

test('the floor is the read window\'s first run, or none when the window reaches the start', () => {
  const runs = [run('r1', '2026-01-01T00:00:01Z'), run('r2', '2026-01-01T00:00:02Z')]
  assert.deepEqual(historyFloorAfterRead('r1', runs), { runId: 'r1', createdAt: '2026-01-01T00:00:01Z' })
  assert.equal(historyFloorAfterRead(null, runs), null)
  assert.throws(() => historyFloorAfterRead('r0', runs), /changed while it was read/)
})

test('a snapshot contributes only rows of the held window', () => {
  const floor = { runId: 'r5', createdAt: '2026-01-01T00:00:05Z' }
  const old = run('r4', '2026-01-01T00:00:05Z')      // the same time as the floor, an earlier id
  const first = run('r5', '2026-01-01T00:00:05Z')
  const next = run('r6', '2026-01-01T00:00:06Z')
  const busy = run('r1', '2026-01-01T00:00:01Z', 'running')
  const message = (id: string, runId: string | null, createdAt = '2026-01-01T00:00:07Z') => ({ id, runId, createdAt })
  const rows = {
    messages: [message('m4', 'r4'), message('m5', 'r5'), message('m6', 'r6'), message('m3', 'r3'),
      message('loose-old', null, '2026-01-01T00:00:04.9999Z'), message('loose-new', null, '2026-01-01T00:00:05Z')],
    reasoningMessages: [{ id: 'x4', runId: 'r4' }, { id: 'x6', runId: 'r6' }],
    runs: [old, next, busy],
    toolExecutions: [{ id: 't4', runId: 'r4' }, { id: 't5', runId: 'r5' }, { id: 't1', runId: 'r1' }],
  }
  const kept = withinHistoryWindow(floor, rows, [first])
  assert.deepEqual(kept.messages.map((row) => row.id), ['m5', 'm6', 'loose-new'])
  assert.deepEqual(kept.reasoningMessages.map((row) => row.id), ['x6'])
  // A queued or running run is held at any age, as the window's runs read lists it; its rows are not.
  assert.deepEqual(kept.runs.map((row) => row.id), ['r6', 'r1'])
  assert.deepEqual(kept.toolExecutions.map((row) => row.id), ['t5'])
  assert.equal(withinHistoryWindow(null, rows, []), rows)
})

test('a snapshot applied before any read sets the window its rows fill', () => {
  const runs = [run('r1', '2026-01-01T00:00:01Z'), run('r2', '2026-01-01T00:00:02Z'), run('r3', '2026-01-01T00:00:03Z'),
    run('r4', '2026-01-01T00:00:04Z')]
  const complete = { messagesComplete: true, reasoningComplete: true, runsComplete: true, toolsComplete: true }
  const rows = {
    messages: [{ runId: 'r3' }, { runId: null }, { runId: 'r4' }],
    reasoningMessages: [{ runId: 'r1' }],
    runs,
    toolExecutions: [{ runId: 'r2' }, { runId: 'r4' }, { runId: 'r0' }],
  }
  // All rows listed (compactions are paged on their own): the whole history.
  assert.equal(historyFloorOfSnapshot({ ...rows, coverage: complete }), null)
  // A partial list holds every row from its oldest listed row's run on; the window starts where all partial lists do.
  assert.deepEqual(historyFloorOfSnapshot({ ...rows, coverage: { ...complete, messagesComplete: false } }),
    { runId: 'r3', createdAt: '2026-01-01T00:00:03Z' })
  // A row of a run the snapshot does not list cannot be placed.
  assert.deepEqual(historyFloorOfSnapshot({ ...rows, coverage: { ...complete, toolsComplete: false } }),
    { runId: 'r2', createdAt: '2026-01-01T00:00:02Z' })
  assert.deepEqual(historyFloorOfSnapshot({ ...rows, coverage: { ...complete, toolsComplete: false, reasoningComplete: false,
    messagesComplete: false } }), { runId: 'r3', createdAt: '2026-01-01T00:00:03Z' })
  assert.deepEqual(historyFloorOfSnapshot({ ...rows, coverage: { ...complete, runsComplete: false } }),
    { runId: 'r1', createdAt: '2026-01-01T00:00:01Z' })
  // Without coverage, or without a run to start at, the snapshot cannot say.
  assert.equal(historyFloorOfSnapshot(rows), undefined)
  assert.equal(historyFloorOfSnapshot({ ...rows, runs: [], coverage: { ...complete, messagesComplete: false } }), undefined)
})

// Held rows of `count` runs r1..rN with `perRun` messages each (as messages; tool rows count the same).
function heldRuns(count: number, perRun: number, firstRun = 1) {
  const runs = Array.from({ length: count }, (_, index) => run(`r${firstRun + index}`, `2026-01-01T00:${String(firstRun + index).padStart(2, '0')}:00Z`))
  const messages = runs.flatMap((row) => Array.from({ length: perRun }, () => ({ runId: row.id as string | null })))
  return { runs, messages, toolExecutions: [] as { runId: string }[] }
}

test('a view releases older windows only once it holds more than two windows, down to the newest window by whole runs', () => {
  assert.equal(HISTORY_RELEASE_ITEMS, 2 * HISTORY_WINDOW_ITEMS)
  // 40 runs of 10 items = 400: not yet.
  assert.equal(releasedHistoryFloor(null, heldRuns(40, 10)), undefined)
  // 41 runs: the newest 20 runs are 200 items, a 21st would exceed the window, so it starts at r22.
  assert.deepEqual(releasedHistoryFloor(null, heldRuns(41, 10)), { runId: 'r22', createdAt: '2026-01-01T00:22:00Z' })
  // From a concrete floor the same; runs before the floor (an old running one) are not in the window.
  const rows = heldRuns(41, 10, 5)
  rows.runs.unshift(run('r1', '2026-01-01T00:01:00Z', 'running'))
  assert.deepEqual(releasedHistoryFloor({ runId: 'r5', createdAt: '2026-01-01T00:05:00Z' }, rows), { runId: 'r26', createdAt: '2026-01-01T00:26:00Z' })
  // Tool rows count as messages do; messages without a run count toward the trigger only.
  const tools = heldRuns(41, 5)
  tools.toolExecutions = tools.runs.flatMap((row) => Array.from({ length: 5 }, () => ({ runId: row.id })))
  assert.equal(releasedHistoryFloor(null, tools)?.runId, 'r22')
})

test('a release never passes a run it must keep, never splits a run, and needs a window', () => {
  assert.equal(releasedHistoryFloor(null, heldRuns(41, 10), new Set(['r10']))?.runId, 'r10')
  assert.equal(releasedHistoryFloor(null, heldRuns(41, 10), new Set(['r30']))?.runId, 'r22')
  assert.equal(releasedHistoryFloor(null, heldRuns(41, 10), new Set(['r1'])), undefined)
  // One run larger than the window is never split: with nothing before it there is nothing to release.
  assert.equal(releasedHistoryFloor(null, heldRuns(1, 500)), undefined)
  const single = heldRuns(3, 1)
  single.messages.push(...Array.from({ length: 500 }, () => ({ runId: 'r3' as string | null })))
  assert.equal(releasedHistoryFloor(null, single)?.runId, 'r3')
  // Before any read has set the window there is none to release from.
  assert.equal(releasedHistoryFloor(undefined, heldRuns(41, 10)), undefined)
})

test('a release keeps what a read of the new window returns, and rows of runs it did not hold', () => {
  const runs = [run('r1', '2026-01-01T00:00:01Z'), run('r2', '2026-01-01T00:00:02Z', 'running'), run('r3', '2026-01-01T00:00:03Z')]
  const keep = historyRelease({ runId: 'r3', createdAt: '2026-01-01T00:00:03Z' }, runs)
  const message = (runId: string | null, createdAt = '2026-01-01T00:00:09Z') => ({ runId, createdAt })
  assert.deepEqual([message('r1'), message('r2'), message('r3'), message('r9'), message(null, '2026-01-01T00:00:02.999Z'),
    message(null, '2026-01-01T00:00:03Z')].map(keep.message), [false, false, true, true, false, true])
  assert.deepEqual(['r1', 'r2', 'r3', 'r9'].map((runId) => keep.ofRun({ runId })), [false, false, true, true])
  // An older queued or running run stays listed, as the window's runs read lists it; its rows do not.
  assert.deepEqual(runs.map(keep.run), [false, true, true])
})
