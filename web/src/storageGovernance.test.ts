import test from 'node:test'
import assert from 'node:assert/strict'
import { describeHousekeeping, readStorageGovernanceStatus } from './storageGovernance.ts'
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

const pass = { intervalHours: 6, lastCompletedAt: '2026-11-10T12:00:00Z', lastRemoved: 14, lastFailedSteps: [] as string[], nextRunAt: '2026-11-10T18:00:00Z' }
const clock = (time: number) => new Date(time).toISOString().slice(11, 16)

test('housekeeping times are optional, and before the first pass they are unknown rather than zero', () => {
  assert.equal(readStorageGovernanceStatus(fixture()).housekeeping, undefined)
  assert.deepEqual(readStorageGovernanceStatus({ ...fixture(), housekeeping: pass }).housekeeping, pass)
  const starting = { intervalHours: 6, lastCompletedAt: null, lastRemoved: null, lastFailedSteps: [], nextRunAt: null }
  assert.deepEqual(readStorageGovernanceStatus({ ...fixture(), housekeeping: starting }).housekeeping, starting)
  for (const patch of [{ intervalHours: 0 }, { lastCompletedAt: 'soon' }, { lastRemoved: -1 }, { lastRemoved: null }, { nextRunAt: null },
    { lastFailedSteps: 'staged-file' }, { lastFailedSteps: [3] }, { lastCompletedAt: null }])
    assert.throws(() => readStorageGovernanceStatus({ ...fixture(), housekeeping: { ...pass, ...patch } }), JSON.stringify(patch))
  // null is the server withholding it from a User, not a malformed pass.
  assert.equal(readStorageGovernanceStatus({ ...fixture(), housekeeping: null }).housekeeping, null)
})

test('housekeeping is described by its schedule, its last run and what failed', () => {
  assert.deepEqual(describeHousekeeping(pass, clock), { schedule: 'Housekeeping runs every 6 hours.',
    last: 'Last run 12:00: removed 14 items across all accounts. Next run 18:00.', failure: null })
  assert.equal(describeHousekeeping({ ...pass, lastRemoved: 0 }, clock).last, 'Last run 12:00: nothing was due for removal. Next run 18:00.')
  assert.equal(describeHousekeeping({ ...pass, lastRemoved: 1, intervalHours: 1 }, clock).schedule, 'Housekeeping runs every hour.')
  assert.deepEqual(describeHousekeeping({ intervalHours: 6, lastCompletedAt: null, lastRemoved: null, lastFailedSteps: [], nextRunAt: null }, clock),
    { schedule: 'Housekeeping runs every 6 hours.', last: 'The first run since the server started has not finished yet.', failure: null })
  const failed = describeHousekeeping({ ...pass, lastRemoved: 1, lastFailedSteps: ['staged-file', 'skills', 'new-step'], nextRunAt: '2026-11-10T12:05:00Z' }, clock)
  assert.equal(failed.last, 'Last run 12:00: removed 1 item across all accounts.')
  assert.equal(failed.failure, 'The last run could not clean up unsent files, unused skills, and new step. It tries again 12:05; the server log has the cause.')
})

test('instance-wide figures may be withheld from a User: null, never a guess', () => {
  const own = { ...fixture(), databaseBytes: null, housekeeping: null }
  assert.equal(readStorageGovernanceStatus(own), own)
  const { databaseBytes: _size, ...missing } = fixture()
  assert.throws(() => readStorageGovernanceStatus(missing), /invalid or unsupported retention metadata/)
  assert.throws(() => readStorageGovernanceStatus({ ...fixture(), databaseBytes: -1 }), /invalid or unsupported retention metadata/)
})
