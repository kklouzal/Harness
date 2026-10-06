import { isRecord } from './jsonValues.ts'
import type { StorageGovernanceStatus } from './appTypes.ts'

const counters = [
  'databaseBytes', 'messageCount', 'messageBytes', 'attachedFileCount', 'attachedFileBytes',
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
  return value as StorageGovernanceStatus
}
