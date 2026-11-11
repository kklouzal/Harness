import assert from 'node:assert/strict'
import test from 'node:test'
import { renderToStaticMarkup } from 'react-dom/server'
import { prepareTranscript, renderTranscript } from './transcriptView.ts'
import { revealWindowStart, windowTranscript } from './transcriptWindow.ts'

const messages = ['a', 'b', 'c', 'd'].map((id, i) => ({ id, runId: null, runSequence: null, createdAt: `2026-01-01T00:00:0${i}Z` }))
const compactions = messages.slice(0, 3).map((m) => ({ id: m.id, cutoffKind: 'ordinary_turn' as const, cutoffSourceId: m.id, createdAt: m.createdAt }))
const rows = prepareTranscript(messages, [], [], [], compactions)
const keys = (items: { key: string }[]) => items.map((item) => item.key)

test('defaults to newest exact boundary inclusive and reveals one section at a time', () => {
  const initial = windowTranscript(rows)
  assert.deepEqual(keys(initial.rows), ['compaction:c', 'message:d'])
  assert.equal(initial.startKey, 'compaction:c')
  assert.equal(initial.olderStartKey, 'compaction:b')
  assert.equal(initial.hasOlder, true)
  const older = windowTranscript(rows, initial.olderStartKey)
  assert.deepEqual(keys(older.rows), ['compaction:b', 'message:c', 'compaction:c', 'message:d'])
  assert.equal(older.olderStartKey, 'compaction:a')
  assert.equal(older.hasOlder, true)
  const oldest = windowTranscript(rows, older.olderStartKey)
  assert.deepEqual(keys(oldest.rows), keys(rows).slice(1))
  assert.equal(oldest.olderStartKey, null)
  assert.deepEqual(windowTranscript(rows, oldest.olderStartKey), { rows, startKey: null, olderStartKey: null, hasOlder: false })
})

test('empty history and no boundaries keep all rows; a single boundary unloads its prefix', () => {
  assert.deepEqual(windowTranscript([]), { rows: [], startKey: null, olderStartKey: null, hasOlder: false })
  const prepared = prepareTranscript(messages, [], [], [], [])
  assert.equal(windowTranscript(prepared).rows, prepared)
  const single = windowTranscript(prepareTranscript(messages, [], [], [], compactions.slice(0, 1)))
  assert.deepEqual(keys(single.rows), ['compaction:a', 'message:b', 'message:c', 'message:d'])
  assert.equal(single.hasOlder, true)
  assert.equal(single.olderStartKey, null)
})

test('pinned boundary survives new summaries; missing boundaries fall back to latest window', () => {
  const updated = prepareTranscript(messages, [], [], [], [...compactions, { ...compactions[2]!, id: 'd', cutoffSourceId: 'd' }])
  assert.equal(windowTranscript(updated).startKey, 'compaction:d')
  assert.equal(windowTranscript(updated, 'compaction:a').startKey, 'compaction:a')
  assert.equal(windowTranscript(updated, 'missing').startKey, 'compaction:d')
  assert.equal(windowTranscript(updated, null).rows, updated)
})

test('retains at most one interaction row without changing boundaries or duplicating visible rows', () => {
  for (const startKey of [undefined, null, 'compaction:a', 'compaction:b', 'missing']) {
    const ordinary = windowTranscript(rows, startKey)
    for (const retainedKey of [null, 'missing', ...keys(rows)]) {
      const retained = windowTranscript(rows, startKey, retainedKey)
      const retainedRow = rows.find((row) => row.key === retainedKey)
      const expected = retainedRow && !ordinary.rows.includes(retainedRow)
        ? [retainedRow, ...ordinary.rows] : ordinary.rows
      assert.deepEqual(retained, { ...ordinary, rows: expected })
      assert.equal(new Set(keys(retained.rows)).size, retained.rows.length)
      assert.ok(retained.rows.length <= ordinary.rows.length + 1)
    }
  }
  assert.equal(windowTranscript(rows, null, 'message:a').rows, rows)
  assert.deepEqual(windowTranscript([], undefined, 'missing').rows, [])
})

test('retained interaction survives newer summaries and is released when no longer active', () => {
  const updated = prepareTranscript(messages, [], [], [], [...compactions,
    { ...compactions[2]!, id: 'd', cutoffSourceId: 'd' }])
  const retained = windowTranscript(updated, undefined, 'message:a')
  assert.deepEqual(keys(retained.rows), ['message:a', 'compaction:d'])
  assert.equal(retained.startKey, 'compaction:d')
  assert.equal(retained.olderStartKey, 'compaction:c')
  assert.deepEqual(keys(windowTranscript(updated, undefined, null).rows), keys(retained.rows).slice(1))
})

test('active orphan and repeated cutoff boundaries obey exact boundary insertion', () => {
  const prepared = prepareTranscript(messages, [], [], [], [
    { ...compactions[0]!, id: 'orphan', cutoffSourceId: 'missing', active: true },
    { ...compactions[0]!, id: 'ignored', cutoffSourceId: 'missing' },
    ...compactions,
    { ...compactions[2]!, id: 'repeat', createdAt: '2026-01-01T00:01:00Z' },
  ])
  assert.equal(prepared[0]!.key, 'compaction:orphan')
  assert.ok(!keys(prepared).includes('compaction:ignored'))
  assert.deepEqual(keys(windowTranscript(prepared).rows), ['compaction:repeat', 'message:d'])
})

test('keeps all row kinds and intact tool groups at first tool position; only visible callbacks run', () => {
  const tools = [1, 3].map((sequence) => ({ id: `t${sequence}`, runId: 'run', runSequence: sequence, requestedAt: messages[sequence]!.createdAt, providerTurnId: 'turn' }))
  const prepared = prepareTranscript(
    [{ ...messages[0]!, runId: 'run', runSequence: 0 }], tools,
    [{ id: 'thought', runId: 'run', runSequence: 2, createdAt: messages[2]!.createdAt }],
    [{ id: 'run', status: 'failed', error: 'failure', createdAt: messages[0]!.createdAt, completedAt: messages[3]!.createdAt }],
    [{ id: 'summary', cutoffKind: 'provider_turn', cutoffSourceId: 'turn', createdAt: messages[3]!.createdAt }],
  )
  assert.deepEqual(prepared.map((row) => row.kind), ['message', 'tool-group', 'reasoning', 'compaction', 'failure'])
  const group = prepared[1]!
  assert.equal(group.kind, 'tool-group')
  if (group.kind === 'tool-group') assert.deepEqual(group.tools, tools)
  const rendered: string[] = []
  const html = renderToStaticMarkup(renderTranscript(prepared.slice(2),
    () => { rendered.push('message'); return 'message' },
    () => { rendered.push('tools'); return 'tools' },
    () => { rendered.push('reasoning'); return 'reasoning' },
    () => { rendered.push('failure'); return 'failure' },
    () => { rendered.push('compaction'); return 'compaction' },
  ))
  assert.deepEqual(rendered, ['reasoning', 'compaction', 'failure'])
  assert.match(html, /data-transcript-key="reasoning:thought"/)
  assert.doesNotMatch(html, /data-transcript-key="message:/)
})

test('revealing a row mounts the section that holds it', () => {
  const rows = ['message:1', 'compaction:a', 'message:2', 'message:3', 'compaction:b', 'message:4'].map((key) => ({ key, kind: key.split(':')[0]! }))
  // The newest boundary at or before the row; the whole loaded transcript when none precedes it; undefined when not loaded.
  assert.equal(revealWindowStart(rows, 'message:3'), 'compaction:a')
  assert.equal(revealWindowStart(rows, 'compaction:b'), 'compaction:b')
  assert.equal(revealWindowStart(rows, 'message:4'), 'compaction:b')
  assert.equal(revealWindowStart(rows, 'message:1'), null)
  assert.equal(revealWindowStart(rows, 'message:9'), undefined)
  for (const key of ['message:1', 'message:3', 'message:4']) {
    const start = revealWindowStart(rows, key)
    assert.ok(windowTranscript(rows, start).rows.some((row) => row.key === key))
  }
})
