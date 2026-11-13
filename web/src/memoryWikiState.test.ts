import assert from 'node:assert/strict'
import test from 'node:test'
import type { MemoryWikiPageSummary } from './appTypes.ts'
import { decodeMemoryMaintenanceStatus, keepMemoryWikiSelection, normalizeMemoryWikiQuery, reconcileMemoryWikiSelection, resolveWikiAgentId } from './memoryWikiState.ts'

const page = (id: string): MemoryWikiPageSummary => ({
  id,
  path: `path/${id}`,
  title: `Page ${id}`,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
})

test('query normalization trims and enforces the API bound', () => {
  assert.equal(normalizeMemoryWikiQuery('  database  '), 'database')
  assert.equal(normalizeMemoryWikiQuery(`  ${'q'.repeat(220)}  `), 'q'.repeat(200))
})

test('selection reconciliation preserves a valid selection and selects the first fallback', () => {
  assert.equal(reconcileMemoryWikiSelection('b', [page('a'), page('b')]), 'b')
  assert.equal(reconcileMemoryWikiSelection('missing', [page('a'), page('b')]), 'a')
  assert.equal(reconcileMemoryWikiSelection('missing', []), null)
})

test('a re-read keeps the open page even when unlisted, opens the first when none is open, and clears on an empty Wiki', () => {
  assert.equal(keepMemoryWikiSelection('missing', [page('a')]), 'missing')
  assert.equal(keepMemoryWikiSelection(null, [page('a')]), 'a')
  assert.equal(keepMemoryWikiSelection('missing', []), null)
})

test('the Wiki keeps its own agent; only a missing choice falls back to the Chat agent, then the first', () => {
  const agents = [{ id: 'a' }, { id: 'b' }, { id: 'c' }]
  assert.equal(resolveWikiAgentId('b', agents, 'c'), 'b')
  assert.equal(resolveWikiAgentId(null, agents, 'c'), 'c')
  assert.equal(resolveWikiAgentId('deleted', agents, 'c'), 'c')
  assert.equal(resolveWikiAgentId('deleted', agents, 'deleted'), 'a')
  assert.equal(resolveWikiAgentId(null, agents, null), 'a')
  assert.equal(resolveWikiAgentId('b', [], 'c'), null)
})

test('query truncation follows the API scalar bound without splitting a surrogate pair', () => {
  const query = `${'a'.repeat(199)}😀tail`
  const normalized = normalizeMemoryWikiQuery(query)
  assert.equal(normalized, `${'a'.repeat(199)}😀`)
  assert.equal([...normalized].length, 200)
  assert.equal(new URLSearchParams({ query: normalized }).get('query'), normalized)
})

test('supplementary characters receive the same 200-character query allowance', () => {
  assert.equal(normalizeMemoryWikiQuery(`  ${'😀'.repeat(201)}  `), '😀'.repeat(200))
  assert.equal(normalizeMemoryWikiQuery('  😀 exact  '), '😀 exact')
})

const routine = { status: 'failed', cutoffAt: '2026-10-01T00:00:00Z', conversationId: null, providerCalls: 1, callLimit: null,
  processedCount: 0, skippedCount: 0, targetRevision: null, targetPageCount: 0, databasePages: 0, databasePageLimit: null,
  candidateCount: 0, ambiguousCount: 0, chunkCount: 0, consolidationComplete: false, embeddingUnavailable: false, attempts: 1,
  lastError: 'context_unavailable', createdAt: '2026-10-01T00:00:00Z', updatedAt: '2026-10-01T00:00:01Z',
  completedAt: '2026-10-01T00:00:01Z', lastSucceededAt: null, nextDueAt: '2026-10-02T00:00:00Z' }
const maintenance = { curation: { readyExplicit: 0, readyDream: 1, delayed: 0, processing: 0, failed: 2, oldestReadyAt: null,
  nextRetryAt: null, state: 'idle', completed: 3, applied: 2, alreadyRepresented: 1, notRetained: 0, headLastError: null,
  failedErrors: [{ error: null, count: 2 }] }, pageCount: 4, dreamBacklog: 0, pendingDreamPages: 0, delayedDreamPages: 0,
  stageOnePages: 0, stageTwoPages: 0, stageThreePages: 0, activeDreamTranscripts: 0, unprocessableDreamMessages: 0, idleHours: 8, maintenanceTimeZone: 'America/Phoenix',
  consolidationAssuranceDays: 30, consolidationTargetCatchUpDays: 7, consolidationHardCallLimit: 64,
  consolidationProgress: { currentRevision: 9, lastConsolidatedRevision: 8, lastFullSweepAt: null, dirtyIndexPages: 1,
    pendingReviewPages: 2, embeddedPages: 3, activeChunkPages: 0, oldestUnreviewedAt: null, wikiChangesLastSevenDays: 4,
    pagesReviewedLastSevenDays: 1, estimatedCatchUpDays: 1, throughputWarning: true },
  transcripts: [{ conversationId: 'c1', title: 'Plan', backlogMessages: 3, openPages: 1, stageOnePages: 1, stageTwoPages: 0,
    stageThreePages: 0, nextEligibleAt: null, lastDreamedAt: null, activeStatus: 'pending' }],
  dream: routine, consolidation: null }

test('memory maintenance status decodes the server DTO and rejects malformed parts', () => {
  assert.equal(decodeMemoryMaintenanceStatus(maintenance), maintenance)
  const { curation: _curation, maintenanceTimeZone: _zone, ...olderServer } = maintenance
  assert.equal(decodeMemoryMaintenanceStatus(olderServer).pageCount, 4)
  for (const invalid of [{ pageCount: -1 }, { transcripts: null }, { dream: { ...routine, status: 'cancelled' } },
    { consolidation: { ...routine, nextDueAt: 'soon' } }, { consolidationProgress: { ...maintenance.consolidationProgress, throughputWarning: 1 } },
    { curation: { ...maintenance.curation, failedErrors: [{ error: null, count: -2 }] } }, { maintenanceTimeZone: '' },
    { transcripts: [{ ...maintenance.transcripts[0], activeStatus: 'done' }] }, { idleHours: undefined }, { stageFourPages: -1 },
    { transcripts: [{ ...maintenance.transcripts[0], stageFourPages: 1.5 }] }])
    assert.throws(() => decodeMemoryMaintenanceStatus({ ...maintenance, ...invalid }), /Memory maintenance status is invalid/, JSON.stringify(invalid))
  // The skill review's page counts are optional (absent from older servers).
  const withSkillReview = { ...maintenance, stageFourPages: 2, transcripts: [{ ...maintenance.transcripts[0], stageFourPages: 2 }] }
  assert.equal(decodeMemoryMaintenanceStatus(withSkillReview), withSkillReview)
  // The 24-hour message age is gone: its field no longer stands in for the idle period.
  const { idleHours: _idle, ...ageOnly } = maintenance
  assert.throws(() => decodeMemoryMaintenanceStatus({ ...ageOnly, messageAgeHours: 24 }), /Memory maintenance status is invalid/)
})

test('the Dream forecast and schedule fields decode when sent, whole or not at all', () => {
  const forecast = { newMessages: 2, newMessagesEligibleAt: '2026-10-02T03:00:00Z', lastRunStatus: 'failed', lastRunError: 'provider_timeout',
    lastRunAt: '2026-10-01T00:00:01Z', nextRunState: 'after_failure', nextRunAt: '2026-10-02T07:00:00Z' }
  const current = { ...maintenance, nextCycleAt: '2026-10-02T07:00:00Z', dreamHeldForCuration: true, dreamCandidateHoldLimit: 100,
    transcriptsTruncated: false, quarantinedIndexSources: 2, transcripts: [{ ...maintenance.transcripts[0], ...forecast }] }
  assert.equal(decodeMemoryMaintenanceStatus(current), current)
  for (const invalid of [{ nextCycleAt: 'tonight' }, { dreamHeldForCuration: 1 }, { dreamCandidateHoldLimit: -1 }, { transcriptsTruncated: 'no' },
    { quarantinedIndexSources: 1.5 },
    { transcripts: [{ ...current.transcripts[0], nextRunState: 'tomorrow' }] },
    // The message-age state no longer exists.
    { transcripts: [{ ...current.transcripts[0], nextRunState: 'message_age' }] },
    { transcripts: [{ ...current.transcripts[0], lastRunStatus: 'cancelled' }] },
    { transcripts: [{ ...current.transcripts[0], nextRunAt: 'soon' }] },
    // A forecast is all of its fields or none: a partial one is a different contract, not an older server.
    { transcripts: [{ ...maintenance.transcripts[0], nextRunState: 'due' }] },
    { transcripts: [{ ...maintenance.transcripts[0], newMessages: 2 }] }])
    assert.throws(() => decodeMemoryMaintenanceStatus({ ...current, ...invalid }), /Memory maintenance status is invalid/, JSON.stringify(invalid))
})
