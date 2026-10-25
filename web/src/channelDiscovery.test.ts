import { channelMemberLabel, normalizeProfileLabel } from './channelDiscovery.ts'
import assert from 'node:assert/strict'
import test from 'node:test'
import { channelDirectoryLimit, channelDirectoryPath, channelMemberResultLimit, channelMembersPath,
  decodeChannelDirectory, decodeChannelMembers, validChannelMemberQuery, type ChannelDirectoryEntry } from './channelDiscovery.ts'

const observedAt = '2026-10-25T08:30:00.123456Z'
const channel: ChannelDirectoryEntry = { nativeConversationId: 'voice-id', name: 'Team voice', kind: 'voice', nativeType: 1,
  parentId: null, canBind: true, availabilityNote: null }
const directory = () => ({ scopeId: 'server', observedAt, channels: [{ ...channel }] })
const member = { nativeUserId: 'user-id', username: 'alice', displayName: 'Alice', nickname: null,
  isBot: false, avatarUrl: 'https://profiles.example/avatar' }
const members = () => ({ scopeId: 'server', query: 'Ali', observedAt, matchPolicy: 'prefix', users: [{ ...member }] })

test('directory keeps actual channel identity, type, parent, unavailable rows and observation provenance', () => {
  const value = directory()
  value.channels.push({ ...channel, nativeConversationId: 'unknown', name: '', kind: 'unsupported', nativeType: 2,
    parentId: 'category', canBind: false, availabilityNote: 'Native calendar channels cannot be bound.' })
  const decoded = decodeChannelDirectory(value, 'server')
  assert.equal(decoded.observedAt, observedAt)
  assert.deepEqual(decoded.channels, value.channels)
  value.channels[0]!.name = 'Changed external object'
  assert.equal(decoded.channels[0]!.name, 'Team voice')
  assert.equal(decoded.channels[1]!.kind, 'unsupported')
  assert.equal(decoded.channels[1]!.name, '')
})

test('directory refuses wrong-server, unbounded, duplicate or malformed rows without inventing replacements', () => {
  assert.throws(() => decodeChannelDirectory(directory(), 'different-server'), /different server/)
  for (const invalid of [null, {}, { ...directory(), observedAt: 'not a timestamp' },
    { ...directory(), channels: Array.from({ length: channelDirectoryLimit + 1 }, (_, index) => ({ ...channel, nativeConversationId: String(index) })) },
    { ...directory(), channels: [channel, { ...channel }] }])
    assert.throws(() => decodeChannelDirectory(invalid, 'server'), /directory response/)
  for (const changes of [{ nativeConversationId: '' }, { nativeConversationId: 'bad\0' }, { name: '\uD800' },
    { kind: 'invented' }, { nativeType: 1.5 }, { nativeType: 2_147_483_648 }, { canBind: 'true' },
    { parentId: false }, { availabilityNote: 'x'.repeat(501) }])
    assert.throws(() => decodeChannelDirectory({ ...directory(), channels: [{ ...channel, ...changes }] }, 'server'))
  const maximum = decodeChannelDirectory({ ...directory(), channels: Array.from({ length: channelDirectoryLimit },
    (_, index) => ({ ...channel, nativeConversationId: String(index) })) }, 'server')
  assert.equal(maximum.channels.length, channelDirectoryLimit)
})

test('member search preserves real names, missing and empty fields, stable IDs and optional avatar metadata', () => {
  const value = members()
  assert.deepEqual(decodeChannelMembers(value, 'server', 'Ali').users, value.users)
  const sparse = decodeChannelMembers({ ...value, users: [{ nativeUserId: 'sparse', username: '', displayName: null, isBot: true }] }, 'server', 'Ali')
  assert.equal(sparse.users[0]!.username, '')
  assert.equal(sparse.users[0]!.displayName, null)
  assert.equal(Object.hasOwn(sparse.users[0]!, 'nickname'), false)
  assert.equal(Object.hasOwn(sparse.users[0]!, 'avatarUrl'), false)
  assert.equal(sparse.users[0]!.isBot, true)
  assert.deepEqual(decodeChannelMembers({ ...value, users: [] }, 'server', 'Ali').users, [])
})

test('member search requires the exact prefix/server echo and bounded typed unique results', () => {
  const value = members()
  assert.throws(() => decodeChannelMembers(value, 'different-server', 'Ali'))
  assert.throws(() => decodeChannelMembers(value, 'server', 'Other prefix'))
  for (const invalid of [{ ...value, query: '' }, { ...value, matchPolicy: 'contains' }, { ...value, observedAt: null },
    { ...value, users: [member, member] },
    { ...value, users: Array.from({ length: channelMemberResultLimit + 1 }, (_, index) => ({ ...member, nativeUserId: String(index) })) }])
    assert.throws(() => decodeChannelMembers(invalid, 'server', 'Ali'), /Member search response/)
  for (const changes of [{ nativeUserId: '' }, { username: false }, { displayName: '\uDC00' },
    { nickname: 'x'.repeat(501) }, { isBot: 1 }, { avatarUrl: 'x'.repeat(2_049) }])
    assert.throws(() => decodeChannelMembers({ ...value, users: [{ ...member, ...changes }] }, 'server', 'Ali'))
  assert.equal(decodeChannelMembers({ ...value, users: Array.from({ length: channelMemberResultLimit },
    (_, index) => ({ ...member, nativeUserId: String(index) })) }, 'server', 'Ali').users.length, channelMemberResultLimit)
})

test('request paths encode opaque identities and explicit trimmed prefixes without changing internal text or case', () => {
  const channels = new URL(channelDirectoryPath('account/path', ' server=one '), 'https://fixture.example')
  assert.equal(channels.pathname, '/api/channel-accounts/account%2Fpath/directory')
  assert.equal(channels.searchParams.get('scopeId'), 'server=one')
  const people = new URL(channelMembersPath('account', ' server ', ' Ali & Co ', 'voice/room'), 'https://fixture.example')
  assert.equal(people.searchParams.get('scopeId'), 'server')
  assert.equal(people.searchParams.get('query'), 'Ali & Co')
  assert.equal(people.searchParams.get('channelId'), 'voice/room')
  assert.equal(new URL(channelMembersPath('account', 'server', 'Ali'), 'https://fixture.example').searchParams.has('channelId'), false)
  const explicitPrefix = '\u0085Alice'
  assert.equal(new URL(channelMembersPath('account', 'server', `\uFEFF${explicitPrefix}\uFEFF`), 'https://fixture.example')
    .searchParams.get('query'), explicitPrefix)
  assert.equal(decodeChannelMembers({ ...members(), query: explicitPrefix }, 'server', explicitPrefix).query, explicitPrefix)
  for (const prefix of ['', '  ', 'x'.repeat(257), 'bad\0', '\uD800']) {
    assert.equal(validChannelMemberQuery(prefix), false)
    assert.throws(() => channelMembersPath('account', 'server', prefix))
  }
  assert.throws(() => channelDirectoryPath('account', ' '))
  assert.throws(() => channelMembersPath('account', 'server', 'Ali', ''))
})


test('real profile labels skip empty nickname metadata and never substitute an identity', () => {
  assert.equal(channelMemberLabel({ nickname: '  ', displayName: ' Alice ', username: 'alice-id' }), 'Alice')
  assert.equal(channelMemberLabel({ nickname: null, displayName: '', username: '' }), null)
  assert.equal(channelMemberLabel({ nickname: 'Ally', displayName: 'Alice', username: 'alice-id' }), 'Ally')
  assert.equal(normalizeProfileLabel('\u0085\uFEFF  \u0085'), null)
  assert.equal(normalizeProfileLabel('\u0085Alice\u0085'), 'Alice')
  assert.equal(normalizeProfileLabel('\uFEFF\u0085\uFEFF'), null)
  assert.equal(normalizeProfileLabel('\uFEFF\u0085\uFEFFAlice\u0085\uFEFF'), 'Alice')
})
