import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeRemoteRoots, parseRemoteRootLines, remoteRootLine, remoteRootPaths } from './remoteRoots.ts'

test('remote roots decode the wire form and refuse a mixed or partial row', () => {
  const roots = decodeRemoteRoots({ roots: [
    { kind: 'nfs', server: 'nas.lan', export: '/exports/alice', share: null, subdirectory: '' },
    { kind: 'smb', server: 'files.lan', share: 'projects', export: null, subdirectory: 'alice' },
  ] })
  assert.deepEqual(roots.map(remoteRootLine), ['nas.lan:/exports/alice', '//files.lan/projects/alice'])
  for (const bad of [null, { roots: null }, { roots: [{ kind: 'nfs', server: 'nas.lan', export: '/x', share: 'y', subdirectory: '' }] },
    { roots: [{ kind: 'cifs', server: 'nas.lan', export: null, share: 'y', subdirectory: '' }] },
    { roots: [{ kind: 'smb', server: 'nas.lan', export: null, share: 'y' }] }])
    assert.throws(() => decodeRemoteRoots(bad))
  assert.equal(remoteRootPaths.account('a/b'), '/api/admin/accounts/a%2Fb/remote-roots')
})

test('a root line is its mount source, IPv6 in brackets and the whole export as /', () => {
  assert.equal(remoteRootLine({ kind: 'nfs', server: 'fd00::5', export: '/srv', share: null, subdirectory: 'team' }), '[fd00::5]:/srv/team')
  assert.equal(remoteRootLine({ kind: 'nfs', server: 'nas.lan', export: '/', share: null, subdirectory: '' }), 'nas.lan:/')
  assert.equal(remoteRootLine({ kind: 'nfs', server: 'nas.lan', export: '/', share: null, subdirectory: 'a' }), 'nas.lan:/a')
  assert.equal(remoteRootLine({ kind: 'smb', server: 'files.lan', export: null, share: 'code', subdirectory: '' }), '//files.lan/code')
})

test('root lines parse into requests the server validates, and say which line is malformed', () => {
  assert.deepEqual(parseRemoteRootLines(' nas.lan:/exports/alice \n\n//files.lan/projects/alice/app\n[fd00::5]:/srv\n//files.lan/code'), { roots: [
    { kind: 'nfs', server: 'nas.lan', export: '/exports/alice' },
    { kind: 'smb', server: 'files.lan', share: 'projects', subdirectory: 'alice/app' },
    { kind: 'nfs', server: 'fd00::5', export: '/srv' },
    { kind: 'smb', server: 'files.lan', share: 'code' },
  ] })
  assert.deepEqual(parseRemoteRootLines(''), { roots: [] })
  for (const [input, line] of [['nas.lan', 1], ['nas.lan:/x\nnas.lan:relative', 2], ['//files.lan', 1], ['\\\\files.lan\\code', 1]] as const)
    assert.deepEqual(parseRemoteRootLines(input), { error: `Line ${line}: write server:/export/path for NFS or //server/share/path for SMB.` })
})
