import { isRecord } from './jsonValues.ts'
import type { StorageGovernanceStatus, StorageHousekeeping } from './appTypes.ts'

const counters = [
  'messageCount', 'messageBytes', 'attachedFileCount', 'attachedFileBytes',
  'stagedFileCount', 'stagedFileBytes', 'eligibleStagedFileCount', 'eligibleStagedFileBytes',
  'semanticIndexCount', 'semanticIndexBytes', 'eligibleSemanticIndexCount', 'retiredSemanticIndexCount',
  'wikiPageCount', 'wikiBytes', 'dreamBacklog', 'channelPayloadCount', 'channelPayloadBytes', 'eligibleChannelPayloadCount',
] as const satisfies ReadonlyArray<keyof StorageGovernanceStatus>
const count = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value >= 0

/** Canonical-history retention is a required contract, not a display preference.
 * The additive retirement pair may be absent on the deployed older API; absent
 * counts remain unknown and are never synthesized as zero.
 */
export function readStorageGovernanceStatus(value: unknown): StorageGovernanceStatus {
  if (!isRecord(value) || !Object.hasOwn(value, 'minimumAgeDays') || !count(value.minimumAgeDays)
      || value.minimumAgeDays < 1 || value.minimumAgeDays > 2147483647
      || !Object.hasOwn(value, 'eligibleBefore') || typeof value.eligibleBefore !== 'string'
      || value.eligibleBefore.length > 64 || !Number.isFinite(Date.parse(value.eligibleBefore))
      || !Object.hasOwn(value, 'canonicalHistoryAutomaticDeletion') || value.canonicalHistoryAutomaticDeletion !== false
      || counters.some(key => !Object.hasOwn(value, key) || !count(value[key])))
    throw new Error('Storage status returned invalid or unsupported retention metadata.')
  const pairs = [['eligibleStagedFileCount', 'stagedFileCount'], ['eligibleStagedFileBytes', 'stagedFileBytes'],
    ['eligibleSemanticIndexCount', 'semanticIndexCount'], ['eligibleChannelPayloadCount', 'channelPayloadCount']] as const
  if (pairs.some(([eligible, total]) => (value[eligible] as number) > (value[total] as number)))
    throw new Error('Storage status returned inconsistent eligibility counts.')
  const pending = Object.hasOwn(value, 'pendingManagedCopyRetirements')
  const blocked = Object.hasOwn(value, 'blockedManagedCopyRetirements')
  if (pending !== blocked || pending && (!count(value.pendingManagedCopyRetirements) || !count(value.blockedManagedCopyRetirements)))
    throw new Error('Storage status returned invalid managed-copy retirement counts.')
  if (pending && (value.blockedManagedCopyRetirements as number) > (value.pendingManagedCopyRetirements as number))
    throw new Error('Storage status returned inconsistent managed-copy retirement counts.')
  // Instance-wide figures: sent to an Administrator, null for a User (older servers sent the size to everyone).
  if (!Object.hasOwn(value, 'databaseBytes') || !(value.databaseBytes === null || count(value.databaseBytes)))
    throw new Error('Storage status returned invalid or unsupported retention metadata.')
  if (Object.hasOwn(value, 'housekeeping') && value.housekeeping !== null && !validHousekeeping(value.housekeeping))
    throw new Error('Storage status returned invalid housekeeping times.')
  return value as StorageGovernanceStatus
}

const time = (value: unknown) => value === null || typeof value === 'string' && value.length <= 64 && Number.isFinite(Date.parse(value))

function validHousekeeping(value: unknown): boolean {
  return isRecord(value) && count(value.intervalHours) && value.intervalHours >= 1 && time(value.lastCompletedAt) && time(value.nextRunAt)
    && (value.lastRemoved === null || count(value.lastRemoved))
    && Array.isArray(value.lastFailedSteps) && value.lastFailedSteps.length <= 16 && value.lastFailedSteps.every(step => typeof step === 'string' && step.length <= 64)
    // A finished pass has all of its facts; before the first one none are known.
    && (value.lastCompletedAt === null) === (value.lastRemoved === null) && (value.lastCompletedAt === null) === (value.nextRunAt === null)
}

// The cleanup steps the server names when one fails.
const housekeepingSteps: Record<string, string> = {
  skills: 'unused skills',
  'semantic-index': 'the memory search index',
  'staged-file': 'unsent files',
  'channel-payload': 'channel message copies',
  'channel-topology': 'channel change records',
  'channel-message-mutations': 'channel edit records',
  'channel-receipts': 'channel delivery records',
  'memory-maintenance-runs': 'memory maintenance records',
  pass: 'the whole run',
}

export type HousekeepingSummary = { schedule: string; last: string; failure: string | null }

/** What the cleanup worker last did and when it runs next, in words. Counts cover every account on the server. */
export function describeHousekeeping(housekeeping: StorageHousekeeping, formatTime: (time: number) => string): HousekeepingSummary {
  const hours = housekeeping.intervalHours
  const schedule = `Housekeeping runs every ${hours === 1 ? 'hour' : `${hours} hours`}.`
  if (housekeeping.lastCompletedAt === null || housekeeping.lastRemoved === null || housekeeping.nextRunAt === null)
    return { schedule, last: 'The first run since the server started has not finished yet.', failure: null }
  const removed = housekeeping.lastRemoved
  const next = formatTime(Date.parse(housekeeping.nextRunAt))
  const last = `Last run ${formatTime(Date.parse(housekeeping.lastCompletedAt))}: ${removed === 0 ? 'nothing was due for removal' : `removed ${removed.toLocaleString()} ${removed === 1 ? 'item' : 'items'} across all accounts`}.`
  if (housekeeping.lastFailedSteps.length === 0) return { schedule, last: `${last} Next run ${next}.`, failure: null }
  const steps = housekeeping.lastFailedSteps.map(step => housekeepingSteps[step] ?? step.replaceAll('-', ' '))
  return { schedule, last, failure: `The last run could not clean up ${new Intl.ListFormat('en', { type: 'conjunction' }).format(steps)}. It tries again ${next}; the server log has the cause.` }
}
