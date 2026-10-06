import test from 'node:test'
import assert from 'node:assert/strict'
import { readStorageGovernanceStatus } from './storageGovernance.ts'
import { latestRequestGuard } from './appState.ts'

const fixture = () => ({ minimumAgeDays: 120, eligibleBefore: '2026-06-01T00:00:00Z',
  databaseBytes: 1, messageCount: 0, messageBytes: 0, attachedFileCount: 0, attachedFileBytes: 0,
  stagedFileCount: 2, stagedFileBytes: 20, eligibleStagedFileCount: 1, eligibleStagedFileBytes: 10,
  semanticIndexCount: 0, semanticIndexBytes: 0, eligibleSemanticIndexCount: 0, retiredSemanticIndexCount: 0,
  wikiPageCount: 0, wikiBytes: 0, dreamBacklog: 0, channelPayloadCount: 0, channelPayloadBytes: 0,
  eligibleChannelPayloadCount: 0, canonicalHistoryAutomaticDeletion: false })

test('valid zero counters and legacy absent retirement pair stay distinct from unknown and nonzero pending', () => {
  const older = readStorageGovernanceStatus(fixture())
  assert.equal(older.messageCount, 0)
  assert.equal(older.pendingManagedCopyRetirements, undefined)
  const current = readStorageGovernanceStatus({ ...fixture(), pendingManagedCopyRetirements: 2, blockedManagedCopyRetirements: 1 })
  assert.equal(current.pendingManagedCopyRetirements, 2)
  assert.equal(current.blockedManagedCopyRetirements, 1)
})

for (const patch of [
  { minimumAgeDays: 0 }, { minimumAgeDays: '120' }, { eligibleBefore: 'not-a-date' },
  { canonicalHistoryAutomaticDeletion: true }, { messageCount: -1 }, { messageCount: Number.MAX_SAFE_INTEGER + 1 },
  { messageBytes: 0.5 }, { messageBytes: null }, { eligibleStagedFileCount: 3 }, { eligibleStagedFileBytes: 21 },
  { pendingManagedCopyRetirements: 0 }, { pendingManagedCopyRetirements: 0, blockedManagedCopyRetirements: null },
  { pendingManagedCopyRetirements: '0', blockedManagedCopyRetirements: 0 },
  { pendingManagedCopyRetirements: 0, blockedManagedCopyRetirements: 1 },
]) test('invalid or inconsistent retention status is rejected: ' + JSON.stringify(patch), () => {
  assert.throws(() => readStorageGovernanceStatus({ ...fixture(), ...patch }))
})

test('inherited metadata and absent required counters are not trusted boundary values', () => {
  assert.throws(() => readStorageGovernanceStatus(Object.create(fixture())))
  const value: Record<string, unknown> = fixture()
  delete value.channelPayloadCount
  assert.throws(() => readStorageGovernanceStatus(value))
})

test('superseded storage read cannot publish success, failure or loading state even if transport ignores abort', () => {
  const generation = { current: 0 }
  const firstController = new AbortController()
  const first = latestRequestGuard(generation, firstController.signal)
  const second = latestRequestGuard(generation)
  assert.equal(first(), false)
  assert.equal(second(), true)
  firstController.abort()
  assert.equal(second(), true)
})
