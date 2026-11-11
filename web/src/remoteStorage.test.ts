import assert from 'node:assert/strict'
import test from 'node:test'
import { ApiError } from './appApi.ts'
import { emptyProjectDraft, projectCreateBody } from './codingApi.ts'
import {
  credentialDraftErrors, domainError, emptyStorageDraft, exportError, forcedStorageOptions, isStorageOffline, passwordError, serverError,
  shareError, storageCredentialBody, StorageDraftError, storageDraftErrors, storageErrorField, storageOptions, storageRequestBody,
  subdirectoryError, usernameError, type StorageDraft,
} from './remoteStorage.ts'

const nfs = (change: Partial<StorageDraft> = {}): StorageDraft => ({ ...emptyStorageDraft(), kind: 'nfs', server: 'nas.lan', export: '/srv/code', ...change })
const smb = (change: Partial<StorageDraft> = {}): StorageDraft =>
  ({ ...emptyStorageDraft(), kind: 'smb', server: 'files.lan', share: 'projects', username: 'coder', password: 'p, = ;$()', ...change })

// The cases below are the server's (RemoteStorageValidationTests): the web refuses what the server refuses.
test('servers: hostnames, canonical dotted quads and unicast IPv6 (NFS only)', () => {
  for (const value of ['nas.lan', 'NAS-01.Example.com', '10.0.0.5', '192.168.1.255', 'fd00::5', '[fd00::5]', '::ffff:10.0.0.5'])
    assert.equal(serverError(value, 'nfs'), null, value)
  for (const value of ['', 'nas.lan:2049', 'user@nas', 'nas lan', '10.1', '010.0.0.1', '10.0.0.256', '1.2.3.4.5', 'nas.123', '-nas.lan',
    'nas-.lan', 'a..b', `${'a'.repeat(64)}.lan`, 'fe80::1%eth0', '[fd00::5', '::', 'ff02::1', '0.0.0.0', '255.255.255.255', '224.0.0.1',
    'nas/export', `${'a.'.repeat(127)}aa`])
    assert.notEqual(serverError(value, 'nfs'), null, value)
  // RemoteStorageAddressPolicy.Refusal's fixed classes, in the server's words: refused inline, not only after the request.
  for (const [value, fixedClass] of [['127.0.0.1', 'a loopback address'], ['0.1.2.3', 'an unspecified address'], ['169.254.10.1', 'a link-local address'],
    ['224.0.0.1', 'a multicast address'], ['255.255.255.255', 'the broadcast address'], ['::1', 'a loopback address'], ['fe80::1', 'a link-local address'],
    ['ff02::1', 'a multicast address'], ['::', 'an unspecified address']] as const)
    assert.equal(serverError(value, 'nfs'), `Server address ${value} is ${fixedClass}; a project share must be on another host on the network.`, value)
  assert.match(serverError('fd00::5', 'smb')!, /IPv6 literals are not supported for SMB/)
  assert.equal(serverError('10.0.0.5', 'smb'), null)
})

test('export, share, subdirectory and credential grammar', () => {
  for (const value of ['/', '/srv/exports/code', '/a.b/c~d/e+f/g_h-i']) assert.equal(exportError(value), null, value)
  for (const value of ['', 'srv/code', '/srv//code', '/srv/../etc', '/srv/./x', '/srv/code/', '/srv/co de', `/${'a'.repeat(256)}`])
    assert.notEqual(exportError(value), null, value)
  for (const value of ['projects', 'C$', 'team.share-1_x']) assert.equal(shareError(value), null, value)
  for (const value of ['', '.', '..', 'a/b', 'a b', 'x'.repeat(81)]) assert.notEqual(shareError(value), null, value)
  assert.equal(subdirectoryError(''), null)
  assert.equal(subdirectoryError('team/site'), null)
  for (const value of ['/team', 'team/', 'a/../b', 'a//b']) assert.notEqual(subdirectoryError(value), null, value)
  assert.equal(usernameError('coder'), null)
  for (const value of ['', ' coder', 'coder ', 'a,b', 'a%b', 'LAN\\coder', 'a/b', 'a=b', 'a\u0007b', 'x'.repeat(257)])
    assert.notEqual(usernameError(value), null, JSON.stringify(value))
  assert.equal(passwordError('p, = ;$() with spaces'), null)
  for (const value of ['', 'a\nb', 'a\rb', 'a\0b', 'x'.repeat(513)]) assert.notEqual(passwordError(value), null, JSON.stringify(value))
  assert.equal(domainError(''), null)
  assert.equal(domainError('CORP.lan'), null)
  assert.notEqual(domainError('CORP LAN'), null)
})

test('options are typed: integers in range without leading zeros, octal modes with the owner bits', () => {
  assert.deepEqual(storageDraftErrors(nfs({ nfs: { vers: '', timeo: '600', retrans: '1', nconnect: '16' } })), {})
  assert.deepEqual(Object.keys(storageDraftErrors(nfs({ nfs: { vers: '', timeo: '9', retrans: '011', nconnect: '17' } }))),
    ['option.timeo', 'option.retrans', 'option.nconnect'])
  assert.match(storageDraftErrors(nfs({ nfs: { vers: '', timeo: '5', retrans: '', nconnect: '' } }))['option.timeo']!, /from 10 to 600/)
  const modes = storageDraftErrors(smb({ smb: { ...emptyStorageDraft().smb, fileMode: '0570', dirMode: '0670', echoInterval: '4' } }))
  assert.match(modes['option.file_mode']!, /read and write/)
  assert.match(modes['option.dir_mode']!, /read, write and search/)
  assert.match(modes['option.echo_interval']!, /from 5 to 120/)
  assert.match(storageDraftErrors(smb({ smb: { ...emptyStorageDraft().smb, fileMode: '770' } }))['option.file_mode']!, /octal mode such as 0770/)
  assert.deepEqual(storageDraftErrors(smb({ smb: { ...emptyStorageDraft().smb, fileMode: '0660', dirMode: '0750' } })), {})
})

test('request bodies send only what differs from the defaults; an SMB credential is sent once, untrimmed', () => {
  assert.equal(storageRequestBody(emptyStorageDraft()), undefined)
  assert.deepEqual(storageRequestBody(nfs({ server: ' nas.lan ', subdirectory: ' team ' })), { kind: 'nfs', server: 'nas.lan', export: '/srv/code', subdirectory: 'team' })
  assert.deepEqual(storageRequestBody(nfs({ nfs: { vers: '3', timeo: '50', retrans: '', nconnect: '4' } }))?.options, ['vers=3', 'timeo=50', 'nconnect=4'])
  assert.deepEqual(storageRequestBody(smb({ domain: ' LAN ' })), { kind: 'smb', server: 'files.lan', share: 'projects',
    credential: { username: 'coder', password: 'p, = ;$()', domain: 'LAN' } })
  assert.deepEqual(storageOptions(smb({ smb: { vers: '3.02', seal: true, fileMode: '0660', dirMode: '', cache: 'none', echoInterval: '5' } })),
    ['vers=3.02', 'seal', 'file_mode=0660', 'cache=none', 'echo_interval=5'])
  assert.throws(() => storageRequestBody(smb({ password: '' })), (error: unknown) => error instanceof StorageDraftError && error.field === 'credential.password')
  assert.throws(() => storageRequestBody(nfs({ export: 'srv' })), (error: unknown) => error instanceof StorageDraftError && error.field === 'export')
  // NFS takes no credential and no share, whatever the hidden SMB fields hold.
  assert.equal('credential' in storageRequestBody(nfs({ username: 'x', password: 'y', share: 'z' }))!, false)
})

test('project creation carries the storage with every source', () => {
  const draft = { ...emptyProjectDraft('00000000-0000-4000-8000-000000000002'), name: 'Site', storage: nfs() }
  assert.deepEqual(projectCreateBody(draft).storage, { kind: 'nfs', server: 'nas.lan', export: '/srv/code' })
  assert.deepEqual(projectCreateBody({ ...draft, source: 'clone', cloneUrl: 'https://github.com/a/b' }).storage?.kind, 'nfs')
  assert.equal('storage' in projectCreateBody({ ...draft, storage: emptyStorageDraft() }), false)
  assert.throws(() => projectCreateBody({ ...draft, storage: nfs({ server: '' }) }), StorageDraftError)
})

test('the options Harness always sets are shown per kind and NFS version', () => {
  assert.deepEqual(forcedStorageOptions('nfs'), ['hard', 'proto=tcp', 'retry=0', 'nosuid', 'nodev'])
  assert.deepEqual(forcedStorageOptions('nfs', '3'), ['hard', 'proto=tcp', 'retry=0', 'nolock', 'nosuid', 'nodev'])
  assert.deepEqual(forcedStorageOptions('smb'), ['mfsymlinks', 'uid=1654', 'gid=1654', 'nosuid', 'nodev'])
})

test('server field errors map to their inputs; storage refusals are recognised by status and code', () => {
  const refusal = (field: unknown, status = 400) => new ApiError('Refused.', status, null, { error: 'Refused.', field })
  assert.equal(storageErrorField(refusal('storage.server')), 'server')
  assert.equal(storageErrorField(refusal('storage.credential.password')), 'credential.password')
  assert.equal(storageErrorField(refusal('storage.options')), 'options')
  for (const field of ['storage.credential.action', 'storage.settings', 'name', 3, undefined]) assert.equal(storageErrorField(refusal(field)), null, String(field))
  assert.equal(storageErrorField(refusal('storage.server', 409)), null)
  assert.equal(storageErrorField(new Error('x')), null)
  assert.equal(isStorageOffline(new ApiError('Project storage is offline: silent.', 503, 'project_storage_offline')), true)
  assert.equal(isStorageOffline(new ApiError('offline', 503, 'storage_offline')), true)
  assert.equal(isStorageOffline(new ApiError('busy', 503, 'sandbox_unavailable')), false)
  assert.equal(isStorageOffline(new ApiError('x', 409, 'project_storage_offline')), false)
})

test('a replacement credential is validated like the creation one and only replace carries values', () => {
  assert.deepEqual(storageCredentialBody({ username: 'coder', password: 'new pass', domain: '' }), { action: 'replace', username: 'coder', password: 'new pass' })
  assert.deepEqual(storageCredentialBody({ username: 'coder', password: 'x', domain: ' LAN ' }).domain, 'LAN')
  assert.deepEqual(Object.keys(credentialDraftErrors({ username: '', password: '', domain: 'a b' })),
    ['credential.username', 'credential.password', 'credential.domain'])
  assert.throws(() => storageCredentialBody({ username: 'coder', password: '', domain: '' }), StorageDraftError)
})
