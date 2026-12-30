import assert from 'node:assert/strict'
import { sessionTransport } from './sessionTransport.ts'
import test from 'node:test'
import { CompactionSnapshotProtocolError, createCompactionReader, latestFailedCompaction, mergeHistoricalCompactions, reconcileCompactionSnapshot } from './compactionHistory.ts'
import type { ConversationCompaction } from './appTypes.ts'

// These requests go through the session choke point, as every /api/ request does.
sessionTransport.bind({ sessionContext: 'context-under-test', userId: 'user-under-test' })

const compaction = (index: number, status: 'succeeded' | 'failed' = 'succeeded'): ConversationCompaction => ({
  id: `compaction-${index}`, conversationId: 'conversation-a', parentCompactionId: null, triggerRunId: null,
  status, cutoffKind: 'run', cutoffSourceId: `run-${index}`, sourceUnitCount: 2, sourceUsage: 8000,
  outputUsage: 500, contextUsageBefore: 10000, contextUsageAfter: status === 'succeeded' ? 2500 : null,
  contextUsageMaximum: 12000, contextUsageUnit: 'tokens', summaryBytes: status === 'succeeded' ? 13 : null, error: status === 'failed' ? 'failed' : null,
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
  const pending = { ...compaction(1), status: 'pending' as const, active: false, summaryBytes: null, completedAt: null }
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

for (const status of ['succeeded', 'failed'] as const)
  test(`a deferred pending SSE cannot replace known ${status} receipt and cannot attest its current activity`, () => {
    const terminal = { ...compaction(1, status), active: status === 'succeeded' }
    const pending = { ...compaction(1), status: 'pending' as const, summaryBytes: null,
      error: null, completedAt: null, contextUsageAfter: null, active: false }
    const retained = reconcileCompactionSnapshot([terminal], [pending])[0]!
    assert.deepEqual(retained, { ...terminal, activeKnown: false })
    const fresh = { ...terminal, active: false }
    assert.deepEqual(reconcileCompactionSnapshot([retained], [fresh]), [{ ...fresh, activeKnown: true }])
  })

test('same terminal phase still accepts privacy/pruning and real pointer membership changes', () => {
  const original = { ...compaction(1), active: true }
  const pruned = { ...original, summaryBytes: 0, active: false }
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
  const stale = { ...compaction(0), status: 'pending' as const, summaryBytes: null,
    error: null, completedAt: null, contextUsageAfter: null, active: false }
  const active = Array.from({ length: 50 }, (_, index) => ({ ...compaction(index + 1), active: true }))
  const result = reconcileCompactionSnapshot([known], [stale, ...active])
  assert.deepEqual(result[0], { ...known, activeKnown: false })
  assert.equal(result.slice(1).every(row => row.activeKnown === true), true)
})

const answer = (t: { mock: { method: typeof import('node:test').mock.method } }, body: (url: URL) => unknown) => {
  const requests: string[] = []
  t.mock.method(globalThis, 'fetch', async (url: string, init: RequestInit) => {
    assert.equal(init.signal!.aborted, false)
    requests.push(url)
    return Response.json(body(new URL(url, 'http://harness.test')))
  })
  return requests
}
const signal = () => new AbortController().signal
const list = '/api/conversations/conversation-a/compactions?'

test('a view reads the summaries of the history it holds, each page once, and all of them at the start of the conversation', async (t) => {
  // 130 summaries: the first list has the newest 50.
  const all = Array.from({ length: 130 }, (_, index) => compaction(index))
  const requests = answer(t, (url) => {
    const before = url.searchParams.get('beforeId')
    const end = before === null ? all.length : all.findIndex((item) => item.id === before)
    return all.slice(Math.max(0, end - 50), end)
  })
  const reader = createCompactionReader('conversation-a')
  assert.deepEqual((await reader.recent(signal())).map((item) => item.id), all.slice(80).map((item) => item.id))
  assert.deepEqual(await reader.cover(all[81]!.createdAt, signal()), [], 'the first list reaches further back')
  assert.equal((await reader.cover(all[75]!.createdAt, signal())).length, 50)
  assert.equal((await reader.cover(all[40]!.createdAt, signal())).length, 50, 'already read')
  assert.deepEqual((await reader.cover(null, signal())).map((item) => item.id).sort(), all.slice(0, 80).map((item) => item.id).sort())
  await reader.cover(null, signal())
  assert.deepEqual(requests, [`${list}history=true`, `${list}succeededOnly=true&beforeId=compaction-80`,
    `${list}succeededOnly=true&beforeId=compaction-30`])
})

test('summaries read before a cancelled or failed page are returned by the next read', async (t) => {
  const all = Array.from({ length: 70 }, (_, index) => compaction(index))
  let fail = true
  answer(t, (url) => {
    if (url.searchParams.get('beforeId') === null) return all.slice(20)
    if (!fail) return all.slice(0, 20)
    fail = false
    return {}
  })
  const reader = createCompactionReader('conversation-a')
  await assert.rejects(reader.cover(null, signal()), /Invalid compaction history page/)
  assert.equal((await reader.cover(null, signal())).length, 70)
})

test('API extras cannot supply browser-local activity uncertainty', async (t) => {
  answer(t, () => [{ ...compaction(1), activeKnown: false }])
  assert.equal((await createCompactionReader('conversation-a').recent(signal()))[0]!.activeKnown, true)
})

test('rejects malformed, oversized, duplicate, foreign, nonchronological and nonadvancing pages', async (t) => {
  const full = Array.from({ length: 50 }, (_, index) => compaction(index + 5))
  for (const invalid of [{}, Array.from({ length: 51 }, (_, index) => compaction(index)), [compaction(1), compaction(1)],
    [{ ...compaction(1), conversationId: 'foreign' }], [compaction(2), compaction(1)], [{ ...compaction(1), status: 'pending' }],
    [compaction(1, 'failed')], [compaction(5)]]) {
    answer(t, (url) => url.searchParams.has('beforeId') ? invalid : full)
    const reader = createCompactionReader('conversation-a')
    await reader.recent(signal())
    await assert.rejects(reader.cover(null, signal()), JSON.stringify(invalid).slice(0, 80))
  }
})

test('propagates HTTP failures and aborts without issuing another page', async (t) => {
  const controller = new AbortController()
  let calls = 0
  t.mock.method(globalThis, 'fetch', async () => {
    calls++
    controller.abort()
    return Response.json(Array.from({ length: 50 }, (_, i) => compaction(i)))
  })
  await assert.rejects(createCompactionReader('conversation-a').cover(null, controller.signal), { name: 'AbortError' })
  assert.equal(calls, 1)
  t.mock.method(globalThis, 'fetch', async () => Response.json({ error: 'Unavailable' }, { status: 503 }))
  await assert.rejects(createCompactionReader('conversation-a').recent(signal()), /Unavailable/)
})

test('the live tail shows a failure of no run or of the current run, never a success', () => {
  const forRun = (item: ConversationCompaction, triggerRunId: string | null) => ({ ...item, triggerRunId })
  const earlier = forRun(compaction(1), 'run-a'), later = forRun(compaction(2), 'run-a'), other = forRun(compaction(3), 'run-b')
  const successful = [earlier, later, other]
  assert.equal(latestFailedCompaction(successful, 'run-a', 'run-a'), null)
  const failed = forRun(compaction(4, 'failed'), 'run-b')
  assert.equal(latestFailedCompaction([...successful, failed], 'run-b', 'run-b'), failed)
  assert.equal(latestFailedCompaction([...successful, failed], null, 'run-b'), failed, 'the latest run when none is active')
  assert.equal(latestFailedCompaction([...successful, failed], 'run-c', 'run-c'), null, 'another run\'s failure')
  assert.equal(latestFailedCompaction([...successful, forRun(failed, null)], 'run-c', 'run-c')?.id, failed.id)
  assert.equal(latestFailedCompaction([failed, later], 'run-b', 'run-b'), null, 'only the latest attempt')
  const results = { ...compaction(9), cutoffKind: 'tool_results' as const }
  assert.equal(latestFailedCompaction([failed, results], 'run-b', 'run-b'), failed, 'summarized tool results are not a later attempt')
})
