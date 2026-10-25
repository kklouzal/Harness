import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeBindingVoiceParticipants, setBindingUserAccess } from './channelBindingAccess.ts'

const target = { nativeScopeId: 'server', nativeConversationId: 'voice' }
const user = { nativeUserId: 'user', displayName: 'Alice', muted: false, deafened: false, serverMuted: false, serverDeafened: false, reconnecting: false }
const context = { sessionId: 'session', scopeId: 'server', conversationId: 'voice', joinedAt: '2026-10-25T00:00:00Z', observedAt: '2026-10-25T00:00:01Z', participants: [user] }

test('current voice participants require the exact binding room and initialized flags', () => {
  assert.equal(decodeBindingVoiceParticipants({ context: null }, target), null)
  assert.deepEqual(decodeBindingVoiceParticipants({ context }, target)?.participants, [user])
  for (const value of [null, {}, { context: { ...context, scopeId: 'other' } }, { context: { ...context, conversationId: 'other' } },
    { context: { ...context, observedAt: 'invalid' } }, { context: { ...context, participants: [user, user] } },
    { context: { ...context, participants: [{ ...user, muted: null }] } },
    { context: { ...context, participants: Array.from({ length: 10_001 }, () => user) } }])
    assert.throws(() => decodeBindingVoiceParticipants(value, target))
})

test('quick access preserves configured disabled users and users outside the voice room', () => {
  const users = [{ nativeUserId: 'outside', displayName: 'Outside', enabled: true }, { nativeUserId: 'user', displayName: 'Saved name', enabled: false }]
  const enabled = setBindingUserAccess(users, 'user', 'Another label', true)
  assert.deepEqual(enabled, [users[0], { ...users[1], enabled: true }])
  assert.deepEqual(users[1], { nativeUserId: 'user', displayName: 'Saved name', enabled: false })
  assert.deepEqual(setBindingUserAccess(enabled, 'user', null, false), users)
  const added = setBindingUserAccess(users, 'new', 'New user', true)
  assert.deepEqual(added, [...users, { nativeUserId: 'new', displayName: 'New user', enabled: true }])
  assert.deepEqual(setBindingUserAccess(users, 'absent', null, false), users)
})

test('quick access bounds new identities without dropping old configuration', () => {
  const users = Array.from({ length: 1_000 }, (_, id) => ({ nativeUserId: String(id), displayName: null, enabled: false }))
  assert.throws(() => setBindingUserAccess(users, 'new', null, true), /1,000/)
  assert.equal(setBindingUserAccess(users, '0', null, true).length, 1_000)
  for (const id of ['', 'a\nb', 'a|b', 'a'.repeat(501)]) assert.throws(() => setBindingUserAccess([], id, null, true))
})
