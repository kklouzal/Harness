import assert from 'node:assert/strict'
import test from 'node:test'
import { ApiError } from './appApi.ts'
import {
  decodeSshHost,
  decodeSshInventory,
  decodeSshKey,
  decodeSshTestResult,
  parseSshTags,
  sshAlgorithmLabel,
  sshAuthorizedKeysLine,
  sshDraftClearsPin,
  sshHostBody,
  sshHostDraft,
  sshHostDraftErrors,
  sshHostKeyFile,
  sshHostStatus,
  sshHostTarget,
  sshLinuxInstallCommands,
  sshPublicKeyFileName,
  sshPublicKeyLine,
  sshRefusal,
  sshStatusLabel,
} from './ssh.ts'

const keyId = '10000000-0000-4000-8000-000000000001'
const hostId = '10000000-0000-4000-8000-000000000002'
const stamp = '2026-11-06T10:00:00Z'
const fingerprint = `SHA256:${'A'.repeat(43)}`
const key = { id: keyId, name: 'homelab', algorithm: 'ssh-ed25519', publicKey: 'ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIExample', fingerprint, origin: 'generated', createdAt: stamp, hosts: ['core'] }
const host = {
  id: hostId, name: 'core', address: '172.16.8.1', port: 22, username: 'admin', keyId, keyName: 'homelab', platform: 'routeros', tags: ['mikrotik', 'core'],
  notes: 'Main router.', enabled: true, state: 'ready', hostKey: { algorithm: 'ssh-ed25519', fingerprint, pinnedAt: stamp }, mismatch: null,
  lastStatus: 'ok', lastCheckedAt: stamp, revision: 3, createdAt: stamp, updatedAt: stamp,
}

test('the inventory decodes the documented shape', () => {
  const inventory = decodeSshInventory({ available: false, unavailableReason: 'No Pods.', keys: [key], hosts: [host, { ...host, id: '10000000-0000-4000-8000-000000000003', name: 'shed', hostKey: null, state: 'not_pinned', lastStatus: null, lastCheckedAt: null }] })
  assert.equal(inventory.available, false)
  assert.equal(inventory.unavailableReason, 'No Pods.')
  assert.deepEqual(inventory.keys[0]!.hosts, ['core'])
  assert.equal(inventory.hosts[0]!.hostKey?.fingerprint, fingerprint)
  assert.equal(inventory.hosts[1]!.hostKey, null)
  for (const invalid of [null, {}, { available: true, unavailableReason: null, keys: null, hosts: [] }, { available: 'yes', unavailableReason: null, keys: [], hosts: [] }])
    assert.throws(() => decodeSshInventory(invalid), /invalid/)
})

test('keys and hosts are refused when any field breaks the contract', () => {
  assert.equal(decodeSshKey(key).algorithm, 'ssh-ed25519')
  for (const invalid of [{ id: 'x' }, { algorithm: 'ssh-dss' }, { origin: 'copied' }, { hosts: null }, { hosts: [1] }, { createdAt: 'yesterday' }, { publicKey: '' }])
    assert.throws(() => decodeSshKey({ ...key, ...invalid }), /SSH key data is invalid/)
  assert.equal(decodeSshHost(host).platform, 'routeros')
  assert.equal(decodeSshHost({ ...host, mismatch: { fingerprint: `SHA256:${'B'.repeat(43)}`, at: stamp } }).mismatch?.at, stamp)
  for (const invalid of [{ port: 0 }, { port: 65_536 }, { port: '22' }, { platform: 'ios' }, { tags: 'core' }, { state: 'pinned' }, { enabled: 1 },
    { hostKey: { algorithm: 'ssh-ed25519', fingerprint } }, { mismatch: { at: stamp } }, { revision: 1.5 }, { keyId: 'k' }, { lastCheckedAt: 'now' },
    // The state follows from enabled and the pin.
    { state: 'not_pinned' }, { enabled: false }, { hostKey: null }])
    assert.throws(() => decodeSshHost({ ...host, ...invalid }), /SSH host data is invalid/)
  assert.equal(decodeSshHost({ ...host, enabled: false, state: 'disabled' }).state, 'disabled')
})

test('a test result needs the presented key to confirm it, and carries the updated host', () => {
  const unconfirmed = decodeSshTestResult({ status: 'host_key_unconfirmed', hostKey: { algorithm: 'ssh-ed25519', fingerprint }, pinned: false, matches: false, auth: null, error: null, host: null })
  assert.equal(unconfirmed.hostKey?.fingerprint, fingerprint)
  const ok = decodeSshTestResult({ status: 'ok', hostKey: { algorithm: 'ssh-ed25519', fingerprint }, pinned: true, matches: true, auth: 'ok', error: null, host })
  assert.equal(ok.host?.revision, 3)
  assert.throws(() => decodeSshTestResult({ status: 'host_key_unconfirmed', hostKey: null, pinned: false, matches: false, auth: null, error: null, host: null }), /invalid/)
  for (const invalid of [{ auth: 'maybe' }, { status: '' }, { pinned: null }, { error: 3 }, { host: { id: hostId } }])
    assert.throws(() => decodeSshTestResult({ status: 'unreachable', hostKey: null, pinned: false, matches: false, auth: null, error: 'Timed out.', host: null, ...invalid }))
})

test('refusals keep the server code, field and the hosts using a key', () => {
  const inUse = sshRefusal(new ApiError('Hosts use this key: a, b.', 409, 'key_in_use', { error: 'Hosts use this key: a, b.', code: 'key_in_use', field: null, detail: { hosts: ['a', 'b'] } }), 'fallback')
  assert.deepEqual(inUse, { message: 'Hosts use this key: a, b.', code: 'key_in_use', field: null, hosts: ['a', 'b'] })
  assert.equal(sshRefusal(new ApiError('Bad name.', 400, 'invalid_host', { field: 'name', detail: null }), 'x').field, 'name')
  assert.deepEqual(sshRefusal('nope', 'fallback'), { message: 'fallback', code: null, field: null, hosts: [] })
})

test('the host form normalizes its body and finds each field problem first', () => {
  const draft = { ...sshHostDraft(null, decodeSshInventory({ available: true, unavailableReason: null, keys: [key], hosts: [] }).keys), name: ' Core-Router ', address: ' 172.16.8.1 ', username: 'admin', tags: 'Mikrotik, core  core,edge', notes: 'Main' }
  assert.equal(draft.port, '22')
  assert.equal(draft.keyId, keyId)
  assert.deepEqual(sshHostDraftErrors(draft), {})
  assert.deepEqual(sshHostBody(draft), { name: 'core-router', address: '172.16.8.1', port: 22, username: 'admin', keyId, platform: 'linux', tags: ['mikrotik', 'core', 'edge'], notes: 'Main', enabled: true })
  assert.equal(sshHostBody(draft, 4).expectedRevision, 4)
  assert.deepEqual(parseSshTags(' a,,b  A '), ['a', 'b'])
  const errors = sshHostDraftErrors({ ...draft, name: '-bad', address: ' ', port: '70000', username: 'two words', keyId: '', tags: 'ok, no!', notes: 'x'.repeat(2001) })
  assert.deepEqual(Object.keys(errors).sort(), ['address', 'keyId', 'name', 'notes', 'port', 'tags', 'username'])
  assert.match(sshHostDraftErrors({ ...draft, tags: Array.from({ length: 17 }, (_, index) => `t${index}`).join(' ') }).tags!, /16/)
  assert.equal(sshHostDraftErrors({ ...draft, name: 'a'.repeat(63) }).name, undefined)
  assert.ok(sshHostDraftErrors({ ...draft, name: 'a'.repeat(64) }).name)
})

test('the form says when a change forgets the confirmed key', () => {
  const saved = decodeSshHost(host)
  const draft = sshHostDraft(saved, [])
  assert.equal(draft.tags, 'mikrotik core')
  assert.equal(sshDraftClearsPin(saved, draft), false)
  assert.equal(sshDraftClearsPin(saved, { ...draft, username: 'other', notes: 'changed' }), false)
  assert.equal(sshDraftClearsPin(saved, { ...draft, port: '2222' }), true)
  assert.equal(sshDraftClearsPin(saved, { ...draft, address: '172.16.8.2' }), true)
})

test('install text quotes the key name for the shell and names a file RouterOS accepts', () => {
  const named = { publicKey: 'ssh-ed25519 AAAA', name: "Bob's key" }
  assert.equal(sshPublicKeyLine(named), "ssh-ed25519 AAAA harness:Bob's key")
  assert.equal(sshAuthorizedKeysLine(named), "restrict,pty ssh-ed25519 AAAA harness:Bob's key")
  assert.equal(sshLinuxInstallCommands(named)[1], `echo 'restrict,pty ssh-ed25519 AAAA harness:Bob'\\''s key' >> ~/.ssh/authorized_keys`)
  assert.equal(sshPublicKeyFileName(named), 'harness-bob-s-key.pub')
  assert.equal(sshPublicKeyFileName({ name: '...' }), 'harness-key.pub')
})

test('labels for algorithms, host key files, statuses and host state', () => {
  assert.equal(sshAlgorithmLabel('ssh-ed25519'), 'Ed25519')
  assert.equal(sshAlgorithmLabel('ecdsa-sha2-nistp256'), 'ECDSA nistp256')
  assert.equal(sshHostKeyFile('rsa-sha2-512'), 'ssh_host_rsa_key.pub')
  assert.equal(sshHostKeyFile('ecdsa-sha2-nistp384'), 'ssh_host_ecdsa_key.pub')
  assert.equal(sshStatusLabel('auth_refused'), 'Key refused')
  assert.equal(sshStatusLabel('brand_new'), 'brand new')
  const saved = decodeSshHost(host)
  assert.deepEqual(sshHostStatus(saved), { label: 'Ready', tone: 'reachable' })
  assert.equal(sshHostStatus({ ...saved, mismatch: { fingerprint, at: null } }).label, 'Host key changed')
  assert.equal(sshHostStatus({ ...saved, hostKey: null, state: 'not_pinned' }).tone, 'checking')
  // A pinned host whose last check could not use it is not shown as Ready; results that say nothing about the host leave it Ready.
  assert.deepEqual(sshHostStatus({ ...saved, lastStatus: 'auth_refused' }), { label: 'Key refused', tone: 'checking' })
  assert.deepEqual(sshHostStatus({ ...saved, lastStatus: 'unreachable' }), { label: 'Unreachable', tone: 'checking' })
  for (const lastStatus of ['ok', 'timed_out', 'cancelled', 'execution_unavailable', 'connection_lost', null])
    assert.equal(sshHostStatus({ ...saved, lastStatus }).label, 'Ready', String(lastStatus))
  // What blocks every call still comes first.
  assert.equal(sshHostStatus({ ...saved, lastStatus: 'auth_refused', mismatch: { fingerprint, at: null } }).label, 'Host key changed')
  assert.equal(sshHostTarget({ username: 'root', address: 'fd00::1', port: 22 }), 'root@[fd00::1]:22')
})
