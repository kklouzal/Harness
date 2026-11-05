import assert from 'node:assert/strict'
import test from 'node:test'
import { allowlistRanges, decodeIssuedInvitation, decodeManagedAccounts, decodeOwnSessions, type ManagedAccount } from './accountApi.ts'
import { decodeClientBootstrap } from './clientBootstrap.ts'

const valid = {
  instanceId: '99999999-0000-4000-8000-000000000000',
  contextSettings: { revision: 3, goalLedgerMode: 'disabled' },
  languagePacks: [{ id: 'rust', language: 'Rust' }],
  https: {
    hostname: 'harness.example', httpsUrl: 'https://harness.example/', roots: [{ generation: 1, sha256: 'aa' }],
    trust: { generation: 1, phase: 'staging', transitionGeneration: 2, transitionCutoverAt: null, rootNotAfter: '2030-01-01T00:00:00Z', downloadableGenerations: [1, 2], failure: null },
  },
  devices: { registered: 2, onTransitionRoot: 1 },
}

test('the safe projection decodes, with or without HTTPS facts', () => {
  assert.deepEqual(decodeClientBootstrap(valid), valid)
  const none = decodeClientBootstrap({ ...valid, https: null })
  assert.equal(none.https, null)
  const noTrust = decodeClientBootstrap({ ...valid, https: { ...valid.https, trust: null } })
  assert.equal(noTrust.https?.trust, null)
})

test('anything else in the projection is refused rather than guessed', () => {
  for (const change of [
    { instanceId: 'x' }, { contextSettings: { revision: -1, goalLedgerMode: 'disabled' } }, { contextSettings: { revision: 1, goalLedgerMode: 'other' } },
    { languagePacks: [{ id: 'x' }] }, { devices: { registered: 1 } },
    { https: { ...valid.https, trust: { ...valid.https.trust, phase: 'unknown' } } }, { https: { ...valid.https, roots: [{ generation: 'a', sha256: 'b' }] } },
  ]) assert.throws(() => decodeClientBootstrap({ ...valid, ...change }), /invalid start-up/, JSON.stringify(change))
})

test('account rows decode to metadata only', () => {
  const row = { id: 'u1', username: 'alice', displayName: 'Alice', role: 'User', state: 'pending', createdAt: '2026-11-05T00:00:00Z', activatedAt: null, recoveryEmailConfirmed: false, networkAllowlist: ['10.0.0.0/8'], unexpected: 'dropped' }
  const [account] = decodeManagedAccounts([row]) as ManagedAccount[]
  assert.equal(account!.networkAllowlist[0], '10.0.0.0/8')
  assert.equal('unexpected' in account!, false)
  assert.equal(account!.settlement, null)
  assert.deepEqual(decodeManagedAccounts([{ ...row, state: 'deleting', settlement: { kind: 'delete', phase: 'purging', blocker: 'runtime_quarantined', attempts: 3 } }])[0]!.settlement,
    { phase: 'purging', blocker: 'runtime_quarantined' })
  assert.deepEqual(decodeManagedAccounts([{ ...row, settlement: { phase: 'settled', blocker: null } }])[0]!.settlement, { phase: 'settled', blocker: null })
  for (const change of [{ role: 'Owner' }, { state: 'locked' }, { networkAllowlist: [1] }])
    assert.throws(() => decodeManagedAccounts([{ ...row, ...change }]), /invalid/, JSON.stringify(change))
  // A deletion whose account row is gone carries no name, and decodes to no more than what it still owes.
  const removed = { id: 'u2', removed: true, state: 'deleting', settlement: { kind: 'delete', phase: 'files', blocker: 'share_still_mounted', attempts: 2 } }
  assert.deepEqual(decodeManagedAccounts([removed]), [{ id: 'u2', removed: true, settlement: { phase: 'files', blocker: 'share_still_mounted' } }])
  for (const change of [{ state: 'active' }, { settlement: null }, { id: 1 }])
    assert.throws(() => decodeManagedAccounts([{ ...removed, ...change }]), /invalid/, JSON.stringify(change))
  assert.equal(decodeOwnSessions([{ id: 's', createdAt: '2026-11-05T00:00:00Z', lastInteractiveAt: '2026-11-05T00:00:00Z', absoluteExpiresAt: '2026-11-12T00:00:00Z', clientLabel: null, current: true }])[0]!.current, true)
  assert.throws(() => decodeIssuedInvitation({ accountId: 'u1', expiresAt: '2026-11-05T00:00:00Z' }), /invalid/)
})

test('allowlist text splits by line and leaves validation to the server', () => {
  assert.deepEqual(allowlistRanges(' 10.0.0.0/8 \r\n\n not-a-range\n'), ['10.0.0.0/8', 'not-a-range'])
  assert.deepEqual(allowlistRanges('  \n'), [])
})
