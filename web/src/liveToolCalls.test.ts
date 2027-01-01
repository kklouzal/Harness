import assert from 'node:assert/strict'
import test from 'node:test'
import { applyToolCallPiece, applyToolCallStart, reconcileToolCallStarts, settleToolCallStarts, type LiveToolCallStart } from './appState.ts'
import { createLiveToolCallStore, isToolCallPiece, REMEMBERED_CALLS, type ToolCallPiece } from './liveToolCalls.ts'

const piece = (over: Partial<ToolCallPiece> = {}): ToolCallPiece =>
  ({ conversationId: 'c1', runId: 'r1', call: 1, providerCallId: 'call-a', name: 'exec', offset: 0, text: '', ended: null, ...over })

const manual = () => {
  const due: (() => void)[] = []
  return { schedule: (run: () => void) => { due.push(run) }, paint: () => { for (const run of due.splice(0)) run() }, due }
}

test('only a complete piece of the shown conversation is taken', () => {
  assert.ok(isToolCallPiece(piece(), 'c1'))
  assert.ok(isToolCallPiece(piece({ providerCallId: null, ended: 'kept' }), 'c1'))
  for (const bad of [{ conversationId: 'c2' }, { offset: -1 }, { name: '' }, { ended: 'other' }, { call: 1.5 }, { providerCallId: '' }])
    assert.equal(isToolCallPiece({ ...piece(), ...bad }, 'c1'), false, JSON.stringify(bad))
})

test('text changes only the store, once per paint', () => {
  const { schedule, paint, due } = manual()
  const store = createLiveToolCallStore(schedule)
  let told = 0
  const stop = store.subscribe(() => { told++ })
  assert.equal(store.apply(piece({ text: '{"command":"l' })), true)
  assert.equal(store.apply(piece({ offset: 13, text: 's' })), false)
  assert.equal(store.apply(piece({ offset: 14, text: ' -la"}' })), false)
  assert.equal(due.length, 1)
  paint()
  assert.equal(told, 1)
  const written = store.written('r1', 1)
  assert.equal(written?.headline, 'ls -la')
  assert.equal(store.written('r1', 1), written, 'the same until more is written')
  assert.equal(store.writtenFor('r1', 'call-a')?.headline, 'ls -la')
  assert.equal(store.writtenFor('r2', 'call-a'), null)
  stop()
})

test('a late ID, a kept end and a dropped one change the row; a kept call stays readable', () => {
  const store = createLiveToolCallStore(manual().schedule)
  store.apply(piece({ providerCallId: null, text: '{"path":"a"' }))
  assert.equal(store.apply(piece({ offset: 11 })), true)
  assert.equal(store.apply(piece({ offset: 11, ended: 'kept' })), true)
  assert.equal(store.writtenFor('r1', 'call-a')?.headline, 'a')
  store.apply(piece({ call: 2, providerCallId: 'call-b', text: '{"path":"b"' }))
  assert.equal(store.apply(piece({ call: 2, providerCallId: 'call-b', ended: 'dropped' })), true)
  assert.equal(store.written('r1', 2), null)
  store.clear()
  assert.equal(store.written('r1', 1), null)
})

test('the store keeps a bounded number of calls', () => {
  const store = createLiveToolCallStore(manual().schedule)
  for (let call = 0; call <= REMEMBERED_CALLS; call++) store.apply(piece({ call, providerCallId: `call-${call}`, text: '{' }))
  assert.equal(store.written('r1', 0), null)
  assert.notEqual(store.written('r1', 1), null)
  assert.notEqual(store.written('r1', REMEMBERED_CALLS), null)
})

test('what the person opened holds for the recorded calls, until it is as the setting says', () => {
  const store = createLiveToolCallStore(manual().schedule)
  const calls = [{ runId: 'r1', providerCallId: null }, { runId: 'r1', providerCallId: 'call-a' }]
  assert.equal(store.isOpen(calls), null)
  store.setOpen(calls, true)
  assert.equal(store.isOpen([{ runId: 'r1', providerCallId: 'call-a' }]), true)
  store.setOpen(calls, null)
  assert.equal(store.isOpen(calls), null)
})

test('a streamed call and its announced start are one row, in either order', () => {
  const started = { conversationId: 'c1', runId: 'r1', sequence: 4, providerCallId: 'call-a', name: 'exec' }
  const after = applyToolCallPiece(applyToolCallStart([], started), piece({ text: '{' }))
  assert.deepEqual(after, [{ ...started, call: 1 }])
  const before = applyToolCallStart(applyToolCallPiece([], piece()), started)
  assert.equal(before.length, 1)
  assert.equal(before[0]?.call, 1)
})

test('calls keep their order, and an end without a row adds none', () => {
  let rows: LiveToolCallStart[] = []
  rows = applyToolCallPiece(rows, piece({ providerCallId: null }))
  rows = applyToolCallPiece(rows, piece({ call: 2, providerCallId: 'call-b', name: 'file_create' }))
  rows = applyToolCallPiece(rows, piece())
  assert.deepEqual(rows.map(({ call, providerCallId }) => [call, providerCallId]), [[1, 'call-a'], [2, 'call-b']])
  assert.equal(applyToolCallPiece(rows, piece({ call: 9, providerCallId: null, ended: 'kept' })), rows)
  assert.deepEqual(applyToolCallPiece(rows, piece({ ended: 'dropped' })).map(row => row.call), [2])
})

test('a recorded row waits for the state that has its call, then goes', () => {
  const runs = [{ id: 'r1', status: 'running' as const }]
  const rows = applyToolCallPiece(applyToolCallPiece([], piece({ providerCallId: null })), piece({ providerCallId: null, ended: 'kept' }))
  assert.equal(reconcileToolCallStarts(rows, [], runs).length, 1)
  assert.equal(settleToolCallStarts(rows, [], runs).length, 0)
  const writing = applyToolCallPiece([], piece())
  assert.equal(settleToolCallStarts(writing, [], runs).length, 1)
})
