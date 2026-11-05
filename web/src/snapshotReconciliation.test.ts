import assert from 'node:assert/strict'
import { sessionTransport } from './sessionTransport.ts'
import test from 'node:test'
import { reconcileReadMembership, reconcileToolExecutions, retainCoveredMembership, snapshotNeedsHistoryReconciliation } from './appState.ts'
import { mergeOrdered } from './appApi.ts'
import type { ConversationCompaction, ReasoningMessage } from './appTypes.ts'
import { loadRecentCompactions, mergeHistoricalCompactions, reconcileCompactionSnapshot } from './compactionHistory.ts'
import { mergeReasoningMessages } from './reasoningContent.ts'
import { reconcileRuns } from './runStatus.ts'

// These requests go through the session choke point, as every /api/ request does.
sessionTransport.bind({ sessionContext: 'context-under-test', userId: 'user-under-test' })

const stamp = '2026-10-11T00:00:00Z'
const compaction = (id: string): ConversationCompaction => ({
  id, conversationId: 'conversation', parentCompactionId: null, triggerRunId: null,
  status: 'succeeded', cutoffKind: 'run', cutoffSourceId: 'run', sourceUnitCount: 2,
  sourceUsage: 8000, outputUsage: 500, contextUsageBefore: 10000, contextUsageAfter: 2500,
  contextUsageMaximum: 12000, contextUsageUnit: 'tokens', archiveContent: 'archive',
  recentContent: 'recent', error: null, createdAt: stamp, completedAt: stamp,
  providerName: 'provider', providerModel: 'model', active: true,
})

test('a byte-limited compaction snapshot cannot revoke omitted scope activity even below fifty rows', () => {
  const omitted = compaction('old-scope'), visible = compaction('visible-scope')
  const partial = reconcileCompactionSnapshot([omitted], [visible], false)
  assert.deepEqual(partial.find((row) => row.id === omitted.id), { ...omitted, activeKnown: false })
  assert.deepEqual(partial.find((row) => row.id === visible.id), { ...visible, activeKnown: true })
  const complete = reconcileCompactionSnapshot(partial, [visible], true)
  assert.deepEqual(complete.find((row) => row.id === omitted.id), { ...omitted, active: false, activeKnown: true })
})

test('a late historical compaction page inherits explicit partial authority and can be resolved later', () => {
  const historical = compaction('historical-scope'), visible = compaction('visible-scope')
  const partial = mergeHistoricalCompactions([], [historical], [visible], false)
  assert.deepEqual(partial, [{ ...historical, activeKnown: false }])
  const confirmed = reconcileCompactionSnapshot(partial, [historical], true)
  assert.deepEqual(confirmed, [{ ...historical, activeKnown: true }])
  assert.deepEqual(mergeHistoricalCompactions([], [historical], [visible], true),
    [{ ...historical, active: false, activeKnown: true }])
})

test('reconciliation preserves a known terminal run before applying complete membership', () => {
  const terminal = { id: 'run', status: 'succeeded' as const, createdAt: stamp }
  const older = { ...terminal, status: 'running' as const }
  const absent = { ...terminal, id: 'deleted-run' }
  assert.deepEqual(retainCoveredMembership(reconcileRuns([terminal, absent], [older]), [older], true), [terminal])
  assert.deepEqual(retainCoveredMembership(reconcileRuns([terminal, absent], [older]), [older], false), [absent, terminal])
})

test('a complete listed tool response keeps known output and cannot undo terminal status', () => {
  const known = { id: 'tool', status: 'succeeded' as const, requestedAt: stamp, stdout: 'café → 😀', stderr: 'warn' }
  const listed = { id: 'tool', status: 'succeeded' as const, requestedAt: stamp, stdoutBytes: 14, stderrBytes: 4 }
  const retained = retainCoveredMembership(reconcileToolExecutions([known], [listed]), [listed], true)[0]!
  assert.equal(retained.stdout, known.stdout)
  assert.equal(retained.stderr, known.stderr)
  const pending = { ...known, status: 'pending' as const, stdout: '', stderr: '' }
  assert.deepEqual(retainCoveredMembership(reconcileToolExecutions([known], [pending]), [pending], true), [known])
})

test('complete reasoning membership removes absent rows while preserving already read insert-only text', () => {
  const known: ReasoningMessage = { id: 'reasoning', conversationId: 'conversation', runId: 'run',
    runSequence: 1, createdAt: stamp, content: 'café → 😀' }
  const listed: ReasoningMessage = { id: known.id, conversationId: known.conversationId, runId: known.runId,
    runSequence: known.runSequence, createdAt: known.createdAt, contentBytes: 14 }
  const absent = { ...known, id: 'deleted-reasoning' }
  assert.deepEqual(retainCoveredMembership(mergeReasoningMessages([known, absent], [listed]), [listed], true), [known])
})

test('a full read removes unchanged missing rows and preserves rows acknowledged after it began', () => {
  const old = { id: 'old', createdAt: stamp, content: 'before' }
  const unchanged = { id: 'removed', createdAt: stamp, content: 'removed before read' }
  const accepted = { id: 'accepted', createdAt: stamp, content: 'new acknowledged input → 😀' }
  const atStart = new Map([old, unchanged].map((row) => [row.id, row]))
  const current = [old, unchanged, accepted]
  const returned = [{ ...old, content: 'new read content' }]
  assert.deepEqual(reconcileReadMembership(mergeOrdered(current, returned), current, returned, atStart),
    [accepted, returned[0]])
  assert.equal(atStart.get(old.id), old)
  assert.equal(atStart.get(unchanged.id), unchanged)
})

test('same-ID message versions observed during a read cannot be overwritten by its older captured response', () => {
  const initial = { id: 'message', createdAt: stamp, content: 'old captured response' }
  const edited = { ...initial, content: 'later edit café → 😀' }
  const current = [edited], returned = [initial]
  assert.deepEqual(reconcileReadMembership(mergeOrdered(current, returned), current, returned,
    new Map([[initial.id, initial]])), [edited])
})

test('changed run versions still advance to a stronger terminal receipt returned by the full read', () => {
  const initial = { id: 'run', status: 'queued' as const, createdAt: stamp }
  const running = { ...initial, status: 'running' as const }
  const terminal = { ...initial, status: 'succeeded' as const }
  const atStart = new Map([[initial.id, initial]])
  assert.deepEqual(reconcileReadMembership(reconcileRuns([running], [terminal]), [running], [terminal], atStart), [terminal])
  assert.deepEqual(reconcileReadMembership(reconcileRuns([terminal], [running]), [terminal], [running], atStart), [terminal])
})

test('changed tool versions still advance to terminal output while newly acknowledged tool IDs survive absence', () => {
  const initial = { id: 'tool', status: 'pending' as const, requestedAt: stamp, stdout: '', stderr: '' }
  const running = { ...initial, status: 'running' as const }
  const terminal = { ...initial, status: 'succeeded' as const, stdout: 'café → 😀' }
  const accepted = { ...initial, id: 'new-tool' }
  const current = [running, accepted]
  const returned = [terminal]
  assert.deepEqual(reconcileReadMembership(reconcileToolExecutions(current, returned), current, returned,
    new Map([[initial.id, initial]])), [accepted, terminal])
})

test('a full read cannot resurrect a baseline row removed while its older response was pending', () => {
  const removed = { id: 'removed', createdAt: stamp, content: 'old buffered row' }
  const fresh = { id: 'fresh', createdAt: stamp, content: 'new server row' }
  const current: typeof removed[] = [], returned = [removed, fresh]
  assert.deepEqual(reconcileReadMembership(mergeOrdered(current, returned), current, returned,
    new Map([[removed.id, removed]])), [fresh])
})

test('a complete old stream window requests a canonical read instead of proving a local acknowledgement deleted', () => {
  const snapshot: Parameters<typeof snapshotNeedsHistoryReconciliation>[1] = {
    conversationId: 'conversation', agentId: 'agent', messages: [], reasoningMessages: [], runs: [], toolExecutions: [],
    execJobs: [], interactiveSessions: [], compactions: [], goalLedger: null,
    coverage: { messagesComplete: true, reasoningComplete: true, runsComplete: true,
      toolsComplete: true, compactionsComplete: true, historyComplete: true },
  }
  const acknowledged = { id: 'acknowledged', conversationId: 'conversation', runId: null, runSequence: null,
    role: 'user' as const, content: 'accepted while a stream frame was pending', createdAt: stamp }
  const current = { messages: [acknowledged], reasoningMessages: [], runs: [], toolExecutions: [] }
  assert.equal(snapshotNeedsHistoryReconciliation(current, snapshot), true)
  assert.equal(snapshotNeedsHistoryReconciliation(current, { ...snapshot, messages: [acknowledged] }), false)
  assert.equal(snapshotNeedsHistoryReconciliation(current, { ...snapshot, coverage: {
    ...snapshot.coverage!, messagesComplete: false, historyComplete: false,
  } }), false)
  const { coverage: _coverage, ...legacy } = snapshot
  assert.equal(snapshotNeedsHistoryReconciliation(current, legacy), false)
  // A rewind applied since the last read can also have hidden rows outside a bounded window.
  const partialCoverage = { ...snapshot.coverage!, messagesComplete: false, historyComplete: false }
  assert.equal(snapshotNeedsHistoryReconciliation(current, { ...snapshot, coverage: partialCoverage,
    messages: [{ ...acknowledged, rewound: true }] }), true)
  assert.equal(snapshotNeedsHistoryReconciliation({ ...current, messages: [{ ...acknowledged, rewound: true }] },
    { ...snapshot, coverage: partialCoverage, messages: [{ ...acknowledged, rewound: true }] }), false)
})

test('a failed compaction child aborts its sibling and awaits its settlement before preserving the original failure', { timeout: 5_000 }, async (t) => {
  const primary = new Error('Controlled attempt-page failure')
  let observeAbort: () => void
  const aborted = new Promise<void>((resolve) => { observeAbort = resolve })
  let settleSibling: (() => void) | undefined
  let siblingSignal: AbortSignal | undefined
  const requests: string[] = []
  t.mock.method(globalThis, 'fetch', (path: string, init: RequestInit) => {
    requests.push(path)
    if (path.endsWith('?history=true')) return Promise.reject(primary)
    assert.match(path, /\?succeededOnly=true&limit=1$/)
    siblingSignal = init.signal as AbortSignal
    return new Promise<Response>((_resolve, reject) => {
      siblingSignal!.addEventListener('abort', () => {
        settleSibling = () => reject(new DOMException('Controlled delayed abort settlement', 'AbortError'))
        observeAbort()
      }, { once: true })
    })
  })
  let settled = false
  const observed = loadRecentCompactions('conversation', new AbortController().signal).then(
    (value) => { settled = true; return { ok: true as const, value } },
    (error: unknown) => { settled = true; return { ok: false as const, error } },
  )
  try {
    await aborted
    await new Promise<void>((resolve) => setImmediate(resolve)) // Drain promise reactions without releasing the sibling.
    assert.equal(siblingSignal?.aborted, true)
    assert.equal(settled, false, 'cancellation must not be mistaken for settled child work')
    settleSibling!()
    const outcome = await observed
    assert.equal(outcome.ok, false)
    if (!outcome.ok) assert.equal(outcome.error, primary)
    assert.equal(requests.length, 2, 'the failed read never retries either child')
  } finally {
    settleSibling?.()
    await observed
  }
})
