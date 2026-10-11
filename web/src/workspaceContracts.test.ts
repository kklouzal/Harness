import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeAgent, decodeAgents, decodeConversation, decodeConversations, decodeCurrentUser } from './workspaceContracts.ts'

const agent = { id: 'a1', ownerUserId: 'u1', name: 'Builder', systemPrompt: '' }
const conversation = { id: 'c1', ownerUserId: 'u1', agentId: 'a1', title: 'Plan', providerId: 'p1',
  providerName: 'Local', selectedModel: 'model', reasoningEffort: null }

test('agents decode to exactly the response fields and reject malformed or duplicate rows', () => {
  assert.deepEqual(decodeAgent({ ...agent, extra: true }), agent)
  assert.deepEqual(decodeAgents([agent, { ...agent, id: 'a2' }]).map((item) => item.id), ['a1', 'a2'])
  for (const invalid of [null, { ...agent, id: '' }, { ...agent, name: '   ' }, { ...agent, systemPrompt: null }, { ...agent, ownerUserId: 3 }])
    assert.throws(() => decodeAgent(invalid), /Agent data is invalid/)
  assert.throws(() => decodeAgents({}), /Agent list returned an invalid response/)
  assert.throws(() => decodeAgents([agent, agent]), /duplicate/)
})

test('conversation lists must belong to the requested agent', () => {
  assert.deepEqual(decodeConversations([conversation], 'a1'), [conversation])
  assert.deepEqual(decodeConversation({ ...conversation, reasoningEffort: 'high' }).reasoningEffort, 'high')
  assert.throws(() => decodeConversations([conversation], 'a2'), /Conversation data is invalid/)
  for (const invalid of [{ ...conversation, title: '' }, { ...conversation, providerId: null }, { ...conversation, selectedModel: '' },
    { ...conversation, reasoningEffort: '' }, { ...conversation, providerName: 7 }])
    assert.throws(() => decodeConversation(invalid), /Conversation data is invalid/)
  assert.throws(() => decodeConversations([conversation, conversation], 'a1'), /duplicate/)
})

test('the current user needs an id and a display name', () => {
  assert.deepEqual(decodeCurrentUser({ id: 'u1', displayName: 'Owner' }), { id: 'u1', displayName: 'Owner' })
  assert.throws(() => decodeCurrentUser({ id: 'u1', displayName: '' }), /Current user data is invalid/)
  assert.throws(() => decodeCurrentUser([]), /Current user data is invalid/)
})
