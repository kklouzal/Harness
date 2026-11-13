import assert from 'node:assert/strict'
import test from 'node:test'

import type { MemoryMaintenanceStatus } from './appTypes.ts'
import {
  curationQueueLabel, curationStateLabel, describeBlockedCheckAdvice, describeConsolidationNext, describeCurationFailed, describeCurationWait, describeDreamBacklog, describeDreamWait, describeNextCycle, describeNextRetry, describeRoutine, describeRoutineFailure, memoryAttentionCount, memoryStatusSummary, relativeWhen,
  requeueableFailed, sortDreamTranscripts,
} from './memoryStatus.ts'

type Transcript = MemoryMaintenanceStatus['transcripts'][number]
const now = Date.parse('2026-11-10T18:00:00Z')
const transcript = (overrides: Partial<Transcript>): Transcript => ({
  conversationId: 'c', title: 'Plan', backlogMessages: 12, openPages: 0, stageOnePages: 0, stageTwoPages: 0, stageThreePages: 0,
  nextEligibleAt: null, lastDreamedAt: null, activeStatus: null, newMessages: 0, newMessagesEligibleAt: null, lastRunStatus: null,
  lastRunError: null, lastRunAt: null, nextRunState: 'none', nextRunAt: null, ...overrides,
})
const routine = { status: 'succeeded' as const, cutoffAt: '2026-11-10T06:00:00Z', conversationId: null, providerCalls: 7, callLimit: null,
  processedCount: 0, skippedCount: 0, targetRevision: null, targetPageCount: 0, databasePages: 0, databasePageLimit: null, candidateCount: 0,
  ambiguousCount: 0, chunkCount: 0, consolidationComplete: false, embeddingUnavailable: false, attempts: 0, lastError: null,
  completedAt: '2026-11-10T06:40:00Z', lastSucceededAt: '2026-11-10T06:40:00Z', nextDueAt: '2026-11-11T06:00:00Z' }
const status = (overrides: Partial<MemoryMaintenanceStatus>): MemoryMaintenanceStatus => ({
  pageCount: 87, dreamBacklog: 40, pendingDreamPages: 0, delayedDreamPages: 0, stageOnePages: 0, stageTwoPages: 0, stageThreePages: 0,
  activeDreamTranscripts: 0, unprocessableDreamMessages: 0, idleHours: 8, consolidationAssuranceDays: 30,
  consolidationTargetCatchUpDays: 7, consolidationHardCallLimit: 24, consolidationProgress: null, transcripts: [], dream: null,
  consolidation: null, ...overrides,
})

test('relative times read in either direction and collapse under a minute', () => {
  assert.equal(relativeWhen('2026-11-11T06:00:00Z', now), 'in 12 hours')
  assert.equal(relativeWhen('2026-11-08T18:00:00Z', now), '2 days ago')
  assert.equal(relativeWhen('2026-11-10T18:00:20Z', now), 'now')
})

test('a conversation\'s Dream wait says when it is next reviewed and why not sooner', () => {
  const at = '2026-11-11T06:00:00Z'
  // New messages wait only for the next midnight; the idle period applies to a conversation's unfinished tail.
  const fresh = describeDreamWait(transcript({ nextRunState: 'next_midnight', nextRunAt: at, newMessages: 12, newMessagesEligibleAt: '2026-11-10T17:10:00Z' }), 8, now)!
  assert.match(fresh.when, /\(in 12 hours\)$/)
  assert.equal(fresh.why, 'New messages are reviewed at the next midnight: full batches always, the rest once the conversation has been quiet for 8 hours.')
  assert.equal(fresh.tone, 'waiting')

  assert.deepEqual(describeDreamWait(transcript({ nextRunState: 'running', activeStatus: 'processing' }), 24, now),
    { when: 'Now', why: 'Being reviewed now.', tone: 'active' })
  assert.equal(describeDreamWait(transcript({ nextRunState: 'queued', activeStatus: 'pending' }), 24, now)!.when, 'Queued')
  assert.equal(describeDreamWait(transcript({ nextRunState: 'due' }), 24, now)!.when, 'Within a minute')

  const failed = describeDreamWait(transcript({ nextRunState: 'after_failure', nextRunAt: at, lastRunStatus: 'failed', lastRunError: 'provider_timeout' }), 24, now)!
  assert.equal(failed.tone, 'problem')
  assert.equal(failed.why, 'The last review failed (provider timed out); it is tried again at the next midnight.')
  // The stored category is never shown as a code.
  assert.doesNotMatch(failed.why, /provider_timeout/)

  // A page's stages run back to back, so an open page waiting a night is usually a deferred skill review.
  const nextStage = describeDreamWait(transcript({ nextRunState: 'next_stage', nextRunAt: at, openPages: 2, stageFourPages: 2 }), 8, now)!
  assert.match(nextStage.why, /^A batch continues its review at the next midnight \(a skill review can wait a night/)
  assert.doesNotMatch(nextStage.why, /of 3/)
  assert.match(describeDreamWait(transcript({ nextRunState: 'next_midnight', nextRunAt: at }), 6, now)!.why, /quiet for 6 hours\.$/)
  assert.equal(describeDreamWait(transcript({ nextRunState: 'none' }), 24, now)!.when, 'Not scheduled')
  // An older server sends no forecast: the page falls back to what it has, not to a guess.
  const { nextRunState: _state, ...older } = transcript({})
  assert.equal(describeDreamWait(older as Transcript, 24, now), null)
})

test('a backlog says how much of it no review has seen', () => {
  assert.equal(describeDreamBacklog(transcript({ backlogMessages: 706, newMessages: 0 })), '706 messages')
  assert.equal(describeDreamBacklog(transcript({ backlogMessages: 88, newMessages: 3 })), '88 messages · 3 not yet reviewed')
  assert.equal(describeDreamBacklog(transcript({ backlogMessages: 1, newMessages: 1 })), '1 message · none reviewed yet')
})

test('a routine\'s latest run reads as a sentence fragment with its failure in words', () => {
  assert.equal(describeRoutine(null, now), 'Has not run yet.')
  assert.match(describeRoutine(routine, now), /^Finished · .+ \(11 hours ago\) · 7 model calls$/)
  assert.match(describeRoutine({ ...routine, status: 'failed', lastError: 'provider_timeout', providerCalls: 6, callLimit: 6 }, now),
    /^Failed: provider timed out · .+ · 6 of 6 model calls$/)
  assert.equal(describeRoutine({ ...routine, status: 'processing', completedAt: null, providerCalls: 1 }, now), 'Running now · 1 model call')
})

test('the next cycle names the server\'s zone, and is absent from an older server', () => {
  assert.match(describeNextCycle(status({ nextCycleAt: '2026-11-11T06:00:00Z', maintenanceTimeZone: 'America/Chicago' }), now)!,
    /\(in 12 hours\), midnight America\/Chicago time$/)
  assert.equal(describeNextCycle(status({}), now), null)
})

test('the rail summary counts what needs the owner and otherwise says when Dreaming runs', () => {
  const curation = { readyExplicit: 0, readyDream: 0, delayed: 0, processing: 0, failed: 3, oldestReadyAt: null, nextRetryAt: null, state: 'idle',
    completed: 0, applied: 0, alreadyRepresented: 0, notRetained: 0 }
  const troubled = status({ curation, quarantinedIndexSources: 2, dream: { ...routine, status: 'failed' }, nextCycleAt: '2026-11-11T06:00:00Z' })
  assert.equal(memoryAttentionCount(troubled), 6)
  assert.equal(memoryStatusSummary(troubled, false, now), '6 items need attention · Dreaming in 12 hours')
  assert.equal(memoryStatusSummary(status({ nextCycleAt: '2026-11-11T06:00:00Z' }), false, now), '87 pages · Dreaming in 12 hours')
  assert.equal(memoryStatusSummary(status({}), false, now), '87 pages · 40 awaiting Dreaming')
  assert.equal(memoryStatusSummary(null, true, now), 'Unavailable')
  assert.equal(memoryStatusSummary(null, false, now), 'Loading…')
  assert.equal(memoryAttentionCount(null), 0)
})

test('queue states are worded; an unknown state is shown without underscores', () => {
  assert.equal(curationStateLabel('ordered_head_backoff'), 'Waiting to retry')
  assert.equal(curationStateLabel('idle'), 'Nothing waiting')
  assert.equal(curationStateLabel('some_new_state'), 'some new state')
})

test('conversations are listed by what happens to them first: at work, failed, then the soonest review', () => {
  const listed = [
    transcript({ title: 'A later', nextRunState: 'next_midnight', nextRunAt: '2026-11-12T06:00:00Z' }),
    transcript({ title: 'B failed', nextRunState: 'after_failure', nextRunAt: '2026-11-11T06:00:00Z' }),
    transcript({ title: 'C soon', nextRunState: 'next_stage', nextRunAt: '2026-11-11T06:00:00Z' }),
    transcript({ title: 'D running', nextRunState: 'running' }),
    transcript({ title: 'E idle', nextRunState: 'none' }),
    transcript({ title: 'F queued', nextRunState: 'queued' }),
  ]
  assert.deepEqual(sortDreamTranscripts(listed).map((item) => item.title), ['D running', 'F queued', 'B failed', 'C soon', 'A later', 'E idle'])
  // Without a forecast (an older server) the server's order stands.
  const { nextRunState: _state, ...older } = transcript({ title: 'Z' })
  assert.deepEqual(sortDreamTranscripts([older as Transcript, listed[0]!]).map((item) => item.title), ['Z', 'A later'])
})

test('a queue held for a busy or silent provider is not described as a failure', () => {
  // The curator put the batch back without recording an error (load or outage deferral): nothing failed.
  const deferred = { state: 'ordered_head_backoff', headLastError: null, nextRetryAt: '2026-11-10T18:00:30Z' }
  assert.equal(curationQueueLabel(deferred), 'Waiting for the curator model')
  assert.match(describeCurationWait(deferred, now), /^Nothing has failed\. The curator model is busy with other work or is not answering/)
  assert.match(describeCurationWait(deferred, now), /about every 30 seconds\. No attempt is used up\.$/)
  assert.doesNotMatch(describeCurationWait(deferred, now), /failed and/)
})

test('an unusable curator provider names the growing pause and where to look', () => {
  const unavailable = { state: 'ordered_head_backoff', headLastError: 'provider_unavailable', nextRetryAt: '2026-11-10T18:10:00Z' }
  assert.equal(curationQueueLabel(unavailable), 'Waiting to retry')
  const text = describeCurationWait(unavailable, now)
  assert.match(text, /^The curator model cannot be used: no enabled memory curator provider is set, or it does not answer\./)
  assert.match(text, /a growing pause \(30 seconds at first, 15 minutes at most\), next at /)
  assert.match(text, /no attempt is used up\. If this lasts, an Administrator should check the memory curator provider in Settings → Connections\.$/)
  assert.doesNotMatch(text, /at most every 15 minutes/)
})

test('a counted failure says the others wait and what five attempts lead to', () => {
  const text = describeCurationWait({ headLastError: 'wiki_validation_failed', nextRetryAt: null }, now)
  assert.equal(text, 'The oldest request failed (wiki edit failed validation) and is waiting to be tried again. Requests are applied in order, so the others wait behind it. '
    + 'A request that has failed is curated on its own from then on; after five failed attempts it is marked failed and the rest continue.')
  // A batch no longer fails together after five attempts (MemoryEditQueue.ClaimBatchAsync claims a failed request alone).
  assert.doesNotMatch(text, /same batch/)
  // An older server sends no cause.
  assert.equal(describeCurationWait({ nextRetryAt: null }, now), 'The oldest request is waiting to be tried again. Requests are applied in order, so the others wait behind it.')
})

test('failed requests say what each kind left behind and never claim five attempts', () => {
  const text = describeCurationFailed(2, '2 the check of the proposed Wiki change found a problem the curator did not resolve')
  assert.match(text, /^2 requests failed: 2 the check of the proposed Wiki change found a problem the curator did not resolve\. They are not tried again by themselves\./)
  assert.match(text, /A failed Remember stays findable by the agent’s memory search but is not in the Wiki; a failed Correct or Forget changed nothing\./)
  assert.doesNotMatch(text, /five attempts/)
  assert.match(describeCurationFailed(1, ''), /^1 request failed\. It is not tried again by itself\./)  // A failed request that a later one replaced can never be requeued: it is said to need nothing, and it is not
  // counted as needing attention nor offered to the requeue button.
  assert.match(describeCurationFailed(3, '', 1), /^3 requests failed\. 2 of them were replaced by a later request and need nothing more\. The other one is not tried again by itself\./)
  assert.equal(describeCurationFailed(2, '', 0), '2 requests failed. All were replaced by a later request and need nothing more.')
  assert.equal(describeCurationFailed(1, '', 0), '1 request failed. It was replaced by a later request and needs nothing more.')
  const curation = { readyExplicit: 0, readyDream: 0, delayed: 0, processing: 0, failed: 3, oldestReadyAt: null, nextRetryAt: null, state: 'idle',
    completed: 0, applied: 0, alreadyRepresented: 0, notRetained: 0 }
  assert.equal(requeueableFailed({ ...curation, requeueableFailed: 1 }), 1)
  assert.equal(requeueableFailed(curation), 3) // an older server: every failed request
  assert.equal(memoryAttentionCount(status({ curation: { ...curation, requeueableFailed: 0 } })), 0)
})

test('a queued consolidation says what it waits for', () => {
  const queued = { ...routine, status: 'pending' as const, nextDueAt: '2026-11-10T17:00:00Z' }
  const curation = { readyExplicit: 0, readyDream: 3, delayed: 0, processing: 0, failed: 0, oldestReadyAt: null, nextRetryAt: null, state: 'ready',
    completed: 0, applied: 0, alreadyRepresented: 0, notRetained: 0 }
  assert.equal(describeConsolidationNext(status({ consolidation: queued, curation }), now), 'Queued. It starts once the memory request queue is empty.')
  assert.equal(describeConsolidationNext(status({ consolidation: queued, curation: { ...curation, readyDream: 0 }, activeDreamTranscripts: 2 }), now),
    'Queued. It starts after tonight’s Dreaming, or six hours after it was queued if Dreaming takes longer.')
  assert.equal(describeConsolidationNext(status({ consolidation: queued, curation: { ...curation, readyDream: 0 }, activeDreamTranscripts: 0 }), now), 'Queued. It starts shortly.')
  assert.match(describeConsolidationNext(status({ consolidation: { ...queued, nextDueAt: '2026-11-10T19:00:00Z' }, activeDreamTranscripts: 0 }), now)!, /^Queued\. It is tried again at /)
  assert.equal(describeConsolidationNext(status({ consolidation: { ...routine, status: 'processing' } }), now), 'Running now')
  assert.match(describeConsolidationNext(status({ consolidation: { ...routine, status: 'succeeded', nextDueAt: '2026-11-11T06:00:00Z' } }), now)!, / \(in 12 hours\)$/)
  // A window whose next midnight has passed is due at the next scheduling scan; the page never shows a next run in the past.
  for (const state of ['succeeded', 'failed'] as const)
    assert.equal(describeConsolidationNext(status({ consolidation: { ...routine, status: state, nextDueAt: '2026-11-10T06:00:00Z' } }), now), 'Due now; the next scheduling check starts it.')
  assert.equal(describeConsolidationNext(status({ consolidation: null }), now), null)
})

test('the next retry is never "next now", and blocked checks say what a requeue does', () => {
  assert.equal(describeNextRetry('2026-11-10T18:00:25Z', now), 'within a minute')
  assert.equal(describeNextRetry('2026-11-10T18:10:00Z', now), 'in 10 minutes')
  assert.equal(describeBlockedCheckAdvice([{ error: 'wiki_validation_failed', count: 2 }]), null)
  assert.equal(describeBlockedCheckAdvice(undefined), null)
  assert.match(describeBlockedCheckAdvice([{ error: 'semantic_review_blocked', count: 5 }])!, /^Requests the check blocked failed together, on the first attempt\. After a requeue each is curated and checked on its own/)
})

// Each state a nightly routine's row can be in (MemoryMaintenanceCoordinator.ProcessOneAsync and the store's transitions).
test('a routine line says why a queued run is not running and when a finished one is not complete', () => {
  const consolidation = { ...routine, callLimit: 6, providerCalls: 6, databasePageLimit: 2048 }
  assert.equal(describeRoutine(null, now), 'Has not run yet.')
  assert.equal(describeRoutine({ ...routine, status: 'processing', completedAt: null, providerCalls: 2 }, now), 'Running now · 2 model calls')
  // Queued and claimable: nothing more to say.
  assert.equal(describeRoutine({ ...routine, status: 'pending', completedAt: null, providerCalls: 0, nextDueAt: '2026-11-10T17:59:00Z' }, now), 'Queued · 0 model calls')
  // DeferAsync: the curator model was busy or down; no error, no attempt.
  assert.equal(describeRoutine({ ...routine, status: 'pending', completedAt: null, providerCalls: 1, nextDueAt: '2026-11-10T18:00:30Z' }, now),
    'Waiting for the curator model, which is busy or not answering · 1 model call')
  // FailOrRetryAsync below the limit: pending with the error kept.
  assert.equal(describeRoutine({ ...routine, status: 'pending', completedAt: null, providerCalls: 1, attempts: 2, lastError: 'provider_unavailable', nextDueAt: '2026-11-10T18:01:00Z' }, now),
    'Trying again after a failure (provider unavailable) · 2 of 5 attempts failed · 1 model call')
  assert.match(describeRoutine({ ...routine, status: 'failed', attempts: 5, lastError: 'provider_transport' }, now), /^Failed: provider connection failed · .+ · 7 model calls$/)
  // A consolidation window closed at its nightly limit has not finished its pass.
  assert.match(describeRoutine({ ...consolidation, consolidationComplete: false }, now), /^Stopped at tonight’s limit; the pass continues tomorrow · .+ · 6 of 6 model calls$/)
  assert.match(describeRoutine({ ...consolidation, consolidationComplete: true }, now), /^Finished · .+ · 6 of 6 model calls$/)
  // Dreaming has no nightly call limit and no pass to complete.
  assert.match(describeRoutine(routine, now), /^Finished · /)
})

test('a failed routine says when it runs again and, for a provider failure, what to check', () => {
  const again = 'It runs again after the next midnight.'
  // No enabled memory curator provider, or one that does not answer: both are things the owner can fix.
  for (const category of ['provider_unavailable', 'provider_transport', 'provider_timeout', 'provider_protocol'])
    assert.match(describeRoutineFailure({ ...routine, status: 'failed', lastError: category }, again),
      /^The latest run failed: .+\. It runs again after the next midnight\. An Administrator can check in Settings → Connections that a memory curator provider is set, enabled and answering\.$/)
  assert.equal(describeRoutineFailure({ ...routine, status: 'failed', lastError: 'context_unavailable' }, again),
    'The latest run failed: provider could not measure or admit the context. It runs again after the next midnight.')
  assert.equal(describeRoutineFailure({ ...routine, status: 'failed', lastError: null }, again), 'The latest run failed. It runs again after the next midnight.')
})
