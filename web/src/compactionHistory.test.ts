import assert from 'node:assert/strict'
import { sessionTransport } from './sessionTransport.ts'
import test from 'node:test'
import { CompactionSnapshotProtocolError, liveTailCompactions, loadCompactionPage, loadRecentCompactions, loadSuccessfulCompaction, mergeHistoricalCompactions, reconcileCompactionSnapshot } from './compactionHistory.ts'
import type { ConversationCompaction } from './appTypes.ts'
import { insertCompactionBoundaries } from './transcript.ts'

// These requests go through the session choke point, as every /api/ request does.
sessionTransport.bind({ sessionContext: 'context-under-test', userId: 'user-under-test' })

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

for (const status of ['succeeded', 'failed'] as const)
  test(`a deferred pending SSE cannot replace known ${status} receipt and cannot attest its current activity`, () => {
    const terminal = { ...compaction(1, status), active: status === 'succeeded' }
    const pending = { ...compaction(1), status: 'pending' as const, archiveContent: null, recentContent: null,
      error: null, completedAt: null, contextUsageAfter: null, active: false }
    const retained = reconcileCompactionSnapshot([terminal], [pending])[0]!
    assert.deepEqual(retained, { ...terminal, activeKnown: false })
    const fresh = { ...terminal, active: false }
    assert.deepEqual(reconcileCompactionSnapshot([retained], [fresh]), [{ ...fresh, activeKnown: true }])
  })

test('same terminal phase still accepts privacy/pruning and real pointer membership changes', () => {
  const original = { ...compaction(1), active: true }
  const pruned = { ...original, archiveContent: '', recentContent: '', active: false }
  assert.deepEqual(reconcileCompactionSnapshot([original], [pruned]), [{ ...pruned, activeKnown: true }])
  assert.deepEqual(reconcileCompactionSnapshot([pruned], [original]), [{ ...original, activeKnown: true }])
})

test('contradictory terminal states are surfaced without overwriting either known receipt', () => {
  const known = compaction(1)
  assert.throws(() => reconcileCompactionSnapshot([known], [compaction(1, 'failed')]), CompactionSnapshotProtocolError)
  assert.throws(() => reconcileCompactionSnapshot([compaction(1, 'failed')], [known]), CompactionSnapshotProtocolError)
  assert.equal(known.status, 'succeeded')
})

test('terminal containment preserves the complete-versus-fifty-active omission distinction', () => {
  const known = { ...compaction(0), active: true }
  const stale = { ...compaction(0), status: 'pending' as const, archiveContent: null, recentContent: null,
    error: null, completedAt: null, contextUsageAfter: null, active: false }
  const active = Array.from({ length: 50 }, (_, index) => ({ ...compaction(index + 1), active: true }))
  const result = reconcileCompactionSnapshot([known], [stale, ...active])
  assert.deepEqual(result[0], { ...known, activeKnown: false })
  assert.equal(result.slice(1).every(row => row.activeKnown === true), true)
})

test('loads chronological history with encoded cursor and forwards cancellation signal', async (t) => {
  const cancellation = new AbortController()
  const signal = cancellation.signal
  const requests: string[] = []
  let cancelDuringRequest = false
  t.mock.method(globalThis, 'fetch', async (url: string, init: RequestInit) => {
    requests.push(url)
    assert.equal(init.signal!.aborted, false)
    if (cancelDuringRequest) {
      cancellation.abort()
      assert.equal(init.signal!.aborted, true)
    }
    return Response.json([compaction(1), compaction(2)])
  })
  const page = await loadCompactionPage('conversation-a', null, signal)
  assert.equal(page.beforeId, 'compaction-1')
  assert.equal(page.hasMore, false)
  await loadCompactionPage('conversation-a', 'cursor &', signal)
  assert.deepEqual(requests, ['/api/conversations/conversation-a/compactions?history=true', '/api/conversations/conversation-a/compactions?beforeId=cursor%20%26'])
  cancelDuringRequest = true
  await loadCompactionPage('conversation-a', null, signal).catch(() => undefined)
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

test('fifty failed recent attempts need exactly one latest-success lookup, not a failed-tail scan', async (t) => {
  const requests: string[] = []
  const attempts = Array.from({ length: 50 }, (_, i) => compaction(i + 50, 'failed'))
  t.mock.method(globalThis, 'fetch', async (url: string) => {
    requests.push(url)
    return Response.json(url.includes('succeededOnly=true') ? [compaction(1)] : attempts)
  })
  const result = await loadRecentCompactions('conversation-a', new AbortController().signal)
  assert.equal(result.items.length, 51)
  assert.equal(result.items[0]!.id, 'compaction-1')
  assert.equal(result.attempts.beforeId, 'compaction-50')
  assert.equal(result.attempts.hasMore, true)
  assert.equal(result.boundary?.id, 'compaction-1')
  assert.deepEqual(requests, ['/api/conversations/conversation-a/compactions?history=true',
    '/api/conversations/conversation-a/compactions?succeededOnly=true&limit=1'])
})

test('empty successful lookup proves no boundary without claiming all attempt metadata was loaded', async (t) => {
  const attempts = Array.from({ length: 50 }, (_, i) => compaction(i + 50, 'failed'))
  let calls = 0
  t.mock.method(globalThis, 'fetch', async (url: string) => {
    calls++
    return Response.json(url.includes('succeededOnly=true') ? [] : attempts)
  })
  const result = await loadRecentCompactions('conversation-a', new AbortController().signal)
  assert.equal(calls, 2)
  assert.equal(result.boundary, null)
  assert.equal(result.items.length, 50)
  assert.equal(result.attempts.hasMore, true)
})

test('a previous successful lookup has one encoded cursor and rejects false, duplicate or reversed boundaries', async (t) => {
  const requests: string[] = []
  let result: unknown = [compaction(1)]
  t.mock.method(globalThis, 'fetch', async (url: string, init: RequestInit) => {
    requests.push(url)
    assert.equal(init.signal!.aborted, false)
    return Response.json(result)
  })
  const signal = new AbortController().signal
  const before = compaction(50)
  assert.equal((await loadSuccessfulCompaction('conversation-a', before, signal))?.id, 'compaction-1')
  assert.equal(requests[0], '/api/conversations/conversation-a/compactions?succeededOnly=true&limit=1&beforeId=compaction-50')
  for (const invalid of [{}, [compaction(1), compaction(2)], [compaction(1, 'failed')], [before],
    [compaction(100)], [{ ...compaction(1), conversationId: 'foreign' }]]) {
    result = invalid
    await assert.rejects(loadSuccessfulCompaction('conversation-a', before, signal))
  }
  result = []
  assert.equal(await loadSuccessfulCompaction('conversation-a', before, signal), null)
})

test('concurrent active-pointer changes do not fabricate current membership for a duplicate initial boundary', async (t) => {
  t.mock.method(globalThis, 'fetch', async (url: string) => Response.json([
    { ...compaction(1), active: url.includes('succeededOnly=true') },
  ]))
  const result = await loadRecentCompactions('conversation-a', new AbortController().signal)
  assert.equal(result.items.length, 1)
  assert.equal(result.items[0]!.activeKnown, false)
})

test('completion between initial reads preserves the successful receipt instead of stale pending fields', async (t) => {
  const completed = compaction(1)
  const pending = { ...completed, status: 'pending', archiveContent: null, recentContent: null,
    error: null, completedAt: null, contextUsageAfter: null }
  t.mock.method(globalThis, 'fetch', async (url: string) => Response.json([url.includes('succeededOnly=true') ? completed : pending]))
  const result = await loadRecentCompactions('conversation-a', new AbortController().signal)
  assert.equal(result.items[0]!.status, 'succeeded')
  assert.equal(result.items[0]!.archiveContent, completed.archiveContent)
})

test('propagates HTTP failures and aborts without issuing another page', async (t) => {
  const controller = new AbortController()
  let calls = 0
  t.mock.method(globalThis, 'fetch', async () => {
    calls++
    controller.abort()
    return Response.json(Array.from({ length: 50 }, (_, i) => compaction(i, 'failed')))
  })
  await assert.rejects(loadSuccessfulCompaction('conversation-a', null, controller.signal), { name: 'AbortError' })
  assert.equal(calls, 1)
  t.mock.method(globalThis, 'fetch', async () => Response.json({ error: 'Unavailable' }, { status: 503 }))
  await assert.rejects(loadCompactionPage('conversation-a', null, new AbortController().signal), /Unavailable/)
})

test('the live tail shows the active run\'s latest success and a failure of no run or of the current run', () => {
  const forRun = (item: ConversationCompaction, triggerRunId: string | null) => ({ ...item, triggerRunId })
  const earlier = forRun(compaction(1), 'run-a'), later = forRun(compaction(2), 'run-a'), other = forRun(compaction(3), 'run-b')
  const successful = [earlier, later, other]
  assert.deepEqual(liveTailCompactions(successful, successful, 'run-a', 'run-a'), { completedForActiveRun: later, latestFailed: null })
  assert.deepEqual(liveTailCompactions(successful, successful, null, 'run-a'), { completedForActiveRun: null, latestFailed: null })
  const failed = forRun(compaction(4, 'failed'), 'run-b')
  assert.equal(liveTailCompactions([...successful, failed], successful, 'run-b', 'run-b').latestFailed, failed)
  assert.equal(liveTailCompactions([...successful, failed], successful, null, 'run-b').latestFailed, failed, 'the latest run when none is active')
  assert.equal(liveTailCompactions([...successful, failed], successful, 'run-c', 'run-c').latestFailed, null, 'another run\'s failure')
  assert.equal(liveTailCompactions([...successful, forRun(failed, null)], successful, 'run-c', 'run-c').latestFailed?.id, failed.id)
  assert.equal(liveTailCompactions([failed, later], [later], 'run-b', 'run-b').latestFailed, null, 'only the latest attempt')
})
