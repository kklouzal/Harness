import type { MemoryMaintenanceStatus } from './appTypes.ts'
import { isRecord } from './jsonValues.ts'

export const MEMORY_WIKI_QUERY_MAX_LENGTH = 200

export function normalizeMemoryWikiQuery(input: string): string {
  const query = input.trim()
  let end = 0
  let count = 0
  // The API counts Unicode scalars, not UTF-16 code units. Stop early without
  // splitting a supplementary character or allocating an array for all input.
  for (const character of query) {
    if (count === MEMORY_WIKI_QUERY_MAX_LENGTH) break
    end += character.length
    count += 1
  }
  return query.slice(0, end)
}

/** The agent the Wiki shows: its own choice while that agent exists, else (first shown, or deleted)
 * the Chat agent, else the first agent. Chat changes never move an existing choice. */
export function resolveWikiAgentId(
  chosen: string | null,
  agents: readonly { id: string }[],
  chatAgentId: string | null,
): string | null {
  const exists = (id: string | null) => id !== null && agents.some((agent) => agent.id === id)
  return exists(chosen) ? chosen : exists(chatAgentId) ? chatAgentId : agents[0]?.id ?? null
}

/** After re-reading the same directory page (returning to the view, Refresh pages) the open article
 * stays even when unlisted: a link can open a page outside this page, and its own read reports a page
 * that is gone. */
export function keepMemoryWikiSelection(current: string | null, pages: readonly { id: string }[]): string | null {
  return pages.length === 0 ? null : current ?? pages[0]?.id ?? null
}

export function reconcileMemoryWikiSelection(
  current: string | null,
  pages: readonly { id: string }[],
): string | null {
  return current && pages.some((page) => page.id === current) ? current : pages[0]?.id ?? null
}

const count = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
const nullableCount = (value: unknown): value is number | null => value === null || count(value)
const timestamp = (value: unknown): value is string => typeof value === 'string' && Number.isFinite(Date.parse(value))
const nullableTimestamp = (value: unknown): value is string | null => value === null || timestamp(value)
const nullableText = (value: unknown): value is string | null => value === null || typeof value === 'string'
const routineStatuses = new Set(['pending', 'processing', 'succeeded', 'failed'])

function isRoutine(value: unknown): boolean {
  if (value === null) return true
  return isRecord(value) && routineStatuses.has(value.status as string) && timestamp(value.cutoffAt) &&
    nullableText(value.conversationId) && count(value.providerCalls) && nullableCount(value.callLimit) &&
    count(value.processedCount) && count(value.skippedCount) && nullableCount(value.targetRevision) &&
    count(value.targetPageCount) && count(value.databasePages) && nullableCount(value.databasePageLimit) &&
    count(value.candidateCount) && count(value.ambiguousCount) && count(value.chunkCount) &&
    typeof value.consolidationComplete === 'boolean' && typeof value.embeddingUnavailable === 'boolean' &&
    count(value.attempts) && nullableText(value.lastError) && nullableTimestamp(value.completedAt) &&
    nullableTimestamp(value.lastSucceededAt) && timestamp(value.nextDueAt)
}

const dreamRunStates = new Set(['running', 'queued', 'due', 'after_failure', 'message_age', 'next_midnight', 'next_stage', 'none'])

/** The Dream forecast of one conversation: all of it, or (an older server) none of it. */
function isForecast(transcript: Record<string, unknown>): boolean {
  if (transcript.nextRunState === undefined)
    return ['newMessages', 'newMessagesEligibleAt', 'lastRunStatus', 'lastRunError', 'lastRunAt', 'nextRunAt']
      .every((field) => transcript[field] === undefined)
  return dreamRunStates.has(transcript.nextRunState as string) && count(transcript.newMessages) &&
    nullableTimestamp(transcript.newMessagesEligibleAt) && nullableTimestamp(transcript.nextRunAt) &&
    (transcript.lastRunStatus === null || routineStatuses.has(transcript.lastRunStatus as string)) &&
    nullableText(transcript.lastRunError) && nullableTimestamp(transcript.lastRunAt)
}

function isCuration(value: unknown): boolean {
  if (value === undefined) return true // Older servers omit curation status.
  return isRecord(value) && ['readyExplicit', 'readyDream', 'delayed', 'processing', 'failed', 'completed', 'applied',
    'alreadyRepresented', 'notRetained'].every((field) => count(value[field])) &&
    nullableTimestamp(value.oldestReadyAt) && nullableTimestamp(value.nextRetryAt) &&
    typeof value.state === 'string' && value.state.length > 0 &&
    (value.headLastError === undefined || nullableText(value.headLastError)) &&
    (value.requeueableFailed === undefined || count(value.requeueableFailed) && value.requeueableFailed <= (value.failed as number)) &&
    (value.failedErrors === undefined || Array.isArray(value.failedErrors) && value.failedErrors.every((failure) =>
      isRecord(failure) && nullableText(failure.error) && count(failure.count)))
}

/** Memory maintenance status (GET .../memory-wiki/maintenance): counts, the
 * dream/consolidation routines, consolidation progress and per-transcript work.
 * Field types follow MemoryWikiEndpoints; extra server fields are ignored. */
export function decodeMemoryMaintenanceStatus(value: unknown): MemoryMaintenanceStatus {
  const progress = isRecord(value) ? value.consolidationProgress : undefined
  if (!isRecord(value) || !isCuration(value.curation) ||
    !['pageCount', 'dreamBacklog', 'pendingDreamPages', 'delayedDreamPages', 'stageOnePages', 'stageTwoPages',
      'stageThreePages', 'activeDreamTranscripts', 'unprocessableDreamMessages', 'messageAgeHours', 'consolidationAssuranceDays',
      'consolidationTargetCatchUpDays', 'consolidationHardCallLimit'].every((field) => count(value[field])) ||
    !(value.stageFourPages === undefined || count(value.stageFourPages)) ||
    !(value.maintenanceTimeZone === undefined || typeof value.maintenanceTimeZone === 'string' && value.maintenanceTimeZone.length > 0) ||
    !(progress === null || isRecord(progress) && ['currentRevision', 'lastConsolidatedRevision', 'dirtyIndexPages',
      'pendingReviewPages', 'embeddedPages', 'activeChunkPages', 'wikiChangesLastSevenDays', 'pagesReviewedLastSevenDays',
      'estimatedCatchUpDays'].every((field) => count(progress[field])) &&
      nullableTimestamp(progress.lastFullSweepAt) && nullableTimestamp(progress.oldestUnreviewedAt) &&
      typeof progress.throughputWarning === 'boolean') ||
    !Array.isArray(value.transcripts) || !value.transcripts.every((transcript) => isRecord(transcript) &&
      typeof transcript.conversationId === 'string' && transcript.conversationId.length > 0 &&
      typeof transcript.title === 'string' && ['backlogMessages', 'openPages', 'stageOnePages', 'stageTwoPages',
        'stageThreePages'].every((field) => count(transcript[field])) &&
      (transcript.stageFourPages === undefined || count(transcript.stageFourPages)) &&
      nullableTimestamp(transcript.nextEligibleAt) && nullableTimestamp(transcript.lastDreamedAt) &&
      (transcript.activeStatus === null || transcript.activeStatus === 'pending' || transcript.activeStatus === 'processing') &&
      isForecast(transcript)) ||
    !(value.transcriptsTruncated === undefined || typeof value.transcriptsTruncated === 'boolean') ||
    !(value.nextCycleAt === undefined || timestamp(value.nextCycleAt)) ||
    !(value.dreamHeldForCuration === undefined || typeof value.dreamHeldForCuration === 'boolean') ||
    !(value.dreamCandidateHoldLimit === undefined || count(value.dreamCandidateHoldLimit)) ||
    !(value.quarantinedIndexSources === undefined || count(value.quarantinedIndexSources)) ||
    !isRoutine(value.dream) || !isRoutine(value.consolidation))
    throw new Error('Memory maintenance status is invalid.')
  return value as MemoryMaintenanceStatus
}
