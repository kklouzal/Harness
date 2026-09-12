import assert from 'node:assert/strict'
import test from 'node:test'
import { loadCompactionPage, loadRecentCompactions, mergeHistoricalCompactions, reconcileCompactionSnapshot } from './compactionHistory.ts'
import type { ConversationCompaction } from './appTypes.ts'
import { insertCompactionBoundaries } from './transcript.ts'

const compaction = (index: number, status: 'succeeded' | 'failed' = 'succeeded'): ConversationCompaction => ({
  id: `compaction-${index}`, conversationId: 'conversation-a', parentCompactionId: null, triggerRunId: null,
  status, cutoffKind: 'run', cutoffSourceId: `run-${index}`, sourceUnitCount: 2, sourceUsage: 8000,
  outputUsage: 500, contextUsageBefore: 10000, contextUsageAfter: status === 'succeeded' ? 2500 : null,
  contextUsageMaximum: 12000, contextUsageUnit: 'tokens', archiveContent: status === 'succeeded' ? 'archive' : null,
  recentContent: status === 'succeeded' ? 'recent' : null, error: status === 'failed' ? 'failed' : null,
  createdAt: new Date(Date.UTC(2026, 0, 1, 0, 0, index)).toISOString(),
  completedAt: new Date(Date.UTC(2026, 0, 1, 0, 0, index + 1)).toISOString(),
  providerName: 'provider', providerModel: 'model', active: false,
})

test('complete snapshots revoke omitted active summaries, including pointer invalidation without replacement', () => {
  const old = { ...compaction(1), active: true }
  const next = { ...compaction(2), active: true }
  assert.deepEqual(reconcileCompactionSnapshot([old], [next]).map(({ id, active, activeKnown }) => ({ id, active, activeKnown })), [
    { id: old.id, active: false, activeKnown: true }, { id: next.id, active: true, activeKnown: true },
  ])
  assert.deepEqual(reconcileCompactionSnapshot([old], []), [{ ...old, active: false, activeKnown: true }])
})

test('fifty active snapshot entries leave omitted isolated scope activity unknown and recover on later proof', () => {
  const old = { ...compaction(0), active: true }
  const snapshot = Array.from({ length: 50 }, (_, index) => ({ ...compaction(index + 1), active: true }))
  const merged = reconcileCompactionSnapshot([old], snapshot)
  assert.deepEqual(merged[0], { ...old, activeKnown: false })
  assert.equal(merged.slice(1).every((item) => item.activeKnown === true), true)
  assert.deepEqual(reconcileCompactionSnapshot(merged, [old])[0], { ...old, activeKnown: true })
  assert.deepEqual(reconcileCompactionSnapshot(merged, [])[0], { ...old, active: false, activeKnown: true })
})

test('older pages cannot overwrite live lifecycle or activation and cannot revive omitted stale activity', () => {
  const succeeded = { ...compaction(1), active: true, activeKnown: true }
  const pending = { ...compaction(1), status: 'pending' as const, active: false, archiveContent: null, recentContent: null, completedAt: null }
  assert.equal(mergeHistoricalCompactions([succeeded], [pending], [succeeded])[0], succeeded)
  const inactive = { ...succeeded, active: false }
  assert.equal(mergeHistoricalCompactions([inactive], [succeeded], [inactive])[0], inactive)
  assert.deepEqual(mergeHistoricalCompactions([], [succeeded], [])[0], inactive)
  assert.deepEqual(mergeHistoricalCompactions([], [pending], [succeeded])[0], succeeded)
})

test('new historical rows use known live membership or explicit uncertainty when the active set is truncated', () => {
  const old = { ...compaction(0), active: true }
  const snapshot = Array.from({ length: 50 }, (_, index) => ({ ...compaction(index + 1), active: true }))
  assert.deepEqual(mergeHistoricalCompactions([], [old], snapshot), [{ ...old, activeKnown: false }])
  assert.deepEqual(mergeHistoricalCompactions([], [old], null), [{ ...old, activeKnown: true }])
  const current = { ...old, active: false, activeKnown: false }
  assert.equal(mergeHistoricalCompactions([current], [old], snapshot)[0], current)
})

test('an unknown active value cannot invent an orphan transcript boundary', () => {
  const old = { ...compaction(0), active: true }
  assert.equal(insertCompactionBoundaries([], [old]).length, 1)
  assert.deepEqual(insertCompactionBoundaries([], [{ ...old, activeKnown: false }]), [])
})

test('loads chronological history with encoded cursor and forwards cancellation signal', async (t) => {
  const signal = new AbortController().signal
  const requests: string[] = []
  t.mock.method(globalThis, 'fetch', async (url: string, init: RequestInit) => {
    requests.push(url)
    assert.equal(init.signal, signal)
    return Response.json([compaction(1), compaction(2)])
  })
  const page = await loadCompactionPage('conversation-a', null, signal)
  assert.equal(page.beforeId, 'compaction-1')
  assert.equal(page.hasMore, false)
  await loadCompactionPage('conversation-a', 'cursor &', signal)
  assert.deepEqual(requests, ['/api/conversations/conversation-a/compactions?history=true', '/api/conversations/conversation-a/compactions?beforeId=cursor%20%26'])
})

test('API extras cannot supply browser-local activity uncertainty', async (t) => {
  t.mock.method(globalThis, 'fetch', async () => Response.json([{ ...compaction(1), activeKnown: false }]))
  const page = await loadCompactionPage('conversation-a', null, new AbortController().signal)
  assert.equal(page.items[0]!.activeKnown, true)
})

test('rejects malformed, oversized, duplicate, foreign, nonchronological and cursor-containing pages', async (t) => {
  const pages: unknown[] = [{}, Array.from({ length: 51 }, (_, i) => compaction(i)),
    [compaction(1), compaction(1)], [{ ...compaction(1), conversationId: 'foreign' }],
    [compaction(2), compaction(1)], [{ ...compaction(1), status: 'pending' }], [compaction(3)],
  ]
  t.mock.method(globalThis, 'fetch', async () => Response.json(pages.shift()))
  for (let i = 0; i < 7; i++) await assert.rejects(loadCompactionPage('conversation-a', 'compaction-3', new AbortController().signal))
})

test('loads beyond fifty failed attempts until a success, retaining chronological order', async (t) => {
  const requests: string[] = []
  const pages = [Array.from({ length: 50 }, (_, i) => compaction(i + 50, 'failed')), [compaction(1)]]
  t.mock.method(globalThis, 'fetch', async (url: string) => { requests.push(url); return Response.json(pages.shift()) })
  const result = await loadRecentCompactions('conversation-a', new AbortController().signal)
  assert.equal(result.items.length, 51)
  assert.equal(result.items[0]!.id, 'compaction-1')
  assert.equal(result.beforeId, 'compaction-1')
  assert.equal(result.hasMore, false)
  assert.equal(requests[1], '/api/conversations/conversation-a/compactions?beforeId=compaction-50')
})

test('stops at one success even with more pages; stops on exhaustion; rejects backward cursor progress', async (t) => {
  let page: ConversationCompaction[] = Array.from({ length: 50 }, (_, i) => compaction(i, i === 25 ? 'succeeded' : 'failed'))
  let calls = 0
  t.mock.method(globalThis, 'fetch', async () => { calls++; return Response.json(page) })
  assert.equal((await loadRecentCompactions('conversation-a', new AbortController().signal)).hasMore, true)
  assert.equal(calls, 1)
  page = []
  assert.deepEqual(await loadRecentCompactions('conversation-a', new AbortController().signal), { items: [], beforeId: null, hasMore: false })
  const pages = [Array.from({ length: 50 }, (_, i) => compaction(i + 50, 'failed')), [compaction(100)]]
  t.mock.method(globalThis, 'fetch', async () => Response.json(pages.shift()))
  await assert.rejects(loadRecentCompactions('conversation-a', new AbortController().signal), /cursor did not advance/)
})

test('propagates HTTP failures and aborts without issuing another page', async (t) => {
  const controller = new AbortController()
  let calls = 0
  t.mock.method(globalThis, 'fetch', async () => {
    calls++
    controller.abort()
    return Response.json(Array.from({ length: 50 }, (_, i) => compaction(i, 'failed')))
  })
  await assert.rejects(loadRecentCompactions('conversation-a', controller.signal), { name: 'AbortError' })
  assert.equal(calls, 1)
  t.mock.method(globalThis, 'fetch', async () => Response.json({ error: 'Unavailable' }, { status: 503 }))
  await assert.rejects(loadCompactionPage('conversation-a', null, new AbortController().signal), /Unavailable/)
})
