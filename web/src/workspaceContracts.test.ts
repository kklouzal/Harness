import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeAgent, decodeAgents, decodeConversation, decodeConversationPage, decodeExecutionScopes } from './workspaceContracts.ts'

const agent = { id: 'a1', ownerUserId: 'u1', name: 'Builder', systemPrompt: '', stepLimit: null, backgroundAfterSeconds: null, subagentNumber: 3, gender: 'female' }
const conversation = { id: 'c1', ownerUserId: 'u1', agentId: 'a1', title: 'Plan', providerId: 'p1',
  providerName: 'Local', selectedModel: 'model', reasoningEffort: null, projectId: null, parentConversationId: null }

test('agents decode to exactly the response fields and reject malformed or duplicate rows', () => {
  assert.deepEqual(decodeAgent({ ...agent, extra: true }), agent)
  assert.deepEqual(decodeAgents([agent, { ...agent, id: 'a2' }]).map((item) => item.id), ['a1', 'a2'])
  for (const invalid of [null, { ...agent, id: '' }, { ...agent, name: '   ' }, { ...agent, systemPrompt: null }, { ...agent, ownerUserId: 3 },
    { ...agent, stepLimit: 0 }, { ...agent, stepLimit: 10001 }, { ...agent, stepLimit: 2.5 }, { ...agent, stepLimit: '5' },
    { ...agent, subagentNumber: -2 }, { ...agent, subagentNumber: 33 }, { ...agent, subagentNumber: null }, { ...agent, backgroundAfterSeconds: 4 }, { ...agent, backgroundAfterSeconds: 86401 }, { ...agent, backgroundAfterSeconds: '60' },
    { ...agent, gender: 'Female' }, { ...agent, gender: 'she' }, { ...agent, gender: '' }, { ...agent, gender: ['female'] }, { ...agent, gender: 1 }])
    assert.throws(() => decodeAgent(invalid), /Agent data is invalid/)
  assert.equal(decodeAgent({ ...agent, stepLimit: 25 }).stepLimit, 25)
  assert.equal(decodeAgent({ ...agent, backgroundAfterSeconds: 60 }).backgroundAfterSeconds, 60)
  // An older server without the field means no limit, not invalid data.
  assert.equal(decodeAgent({ ...agent, gender: 'male' }).gender, 'male')
  assert.equal(decodeAgent({ ...agent, gender: null }).gender, null)
  const { stepLimit: _omitted, backgroundAfterSeconds: _never, subagentNumber: _automatic, gender: _none, ...legacy } = agent
  assert.equal(decodeAgent(legacy).stepLimit, null)
  assert.equal(decodeAgent(legacy).backgroundAfterSeconds, null)
  assert.equal(decodeAgent(legacy).subagentNumber, -1)
  assert.equal(decodeAgent(legacy).gender, null)
  assert.throws(() => decodeAgents({}), /Agent list returned an invalid response/)
  assert.throws(() => decodeAgents([agent, agent]), /duplicate/)
})

test('a page of conversations covers all agents, or only the requested one', () => {
  const other = { ...conversation, id: 'c2', agentId: 'a2' }
  assert.deepEqual(decodeConversationPage({ conversations: [conversation, other], nextCursor: 'cursor' }),
    { conversations: [{ ...conversation, channelChatter: false, branchedFrom: null, position: null }, { ...other, channelChatter: false, branchedFrom: null, position: null }], nextCursor: 'cursor' })
  // A chat's place in the person's own order; an answer about one conversation says nothing of it.
  assert.equal(decodeConversationPage({ conversations: [{ ...conversation, position: 1767225600000001 }], nextCursor: null }).conversations[0]!.position, 1767225600000001)
  assert.throws(() => decodeConversationPage({ conversations: [{ ...conversation, position: 'first' }], nextCursor: null }), /Conversation list returned an invalid response/)
  assert.equal('position' in decodeConversation(conversation), false)
  assert.equal(decodeConversationPage({ conversations: [conversation], nextCursor: null }, 'a1').conversations.length, 1)
  for (const invalid of [null, [conversation], { conversations: [conversation] }, { conversations: [conversation], nextCursor: '' }, { conversations: {}, nextCursor: null }])
    assert.throws(() => decodeConversationPage(invalid), /Conversation list returned an invalid response/)
  assert.deepEqual(decodeConversation({ ...conversation, reasoningEffort: 'high' }).reasoningEffort, 'high')
  assert.throws(() => decodeConversationPage({ conversations: [conversation, other], nextCursor: null }, 'a1'), /Conversation data is invalid/)
  for (const invalid of [{ ...conversation, title: '' }, { ...conversation, providerId: null }, { ...conversation, selectedModel: '' },
    { ...conversation, reasoningEffort: '' }, { ...conversation, providerName: 7 }])
    assert.throws(() => decodeConversation(invalid), /Conversation data is invalid/)
  assert.throws(() => decodeConversationPage({ conversations: [conversation, conversation], nextCursor: null }), /duplicate/)
})

test('a conversation says whether it has channel chatter; absent is none', () => {
  assert.equal(decodeConversation({ ...conversation, channelChatter: true }).channelChatter, true)
  assert.equal(decodeConversation({ ...conversation, channelChatter: false }).channelChatter, false)
  assert.equal(decodeConversation(conversation).channelChatter, false)
  assert.throws(() => decodeConversation({ ...conversation, channelChatter: 'yes' }), /Conversation data is invalid/)
})

test('a conversation names its coding project, or null for an ordinary conversation', () => {
  assert.equal(decodeConversation({ ...conversation, projectId: 'project-1' }).projectId, 'project-1')
  assert.equal(decodeConversation(conversation).projectId, null)
  // Absent is not ordinary: a list without the field cannot tell chats from coding conversations.
  const { projectId: _omitted, ...legacy } = conversation
  for (const invalid of [legacy, { ...conversation, projectId: '' }, { ...conversation, projectId: 4 }])
    assert.throws(() => decodeConversation(invalid), /Conversation data is invalid/)
})

test('a conversation read by its ID names its scheduled job; absent is none', () => {
  assert.equal(decodeConversation({ ...conversation, cronJobId: 'job-1' }).cronJobId, 'job-1')
  assert.equal('cronJobId' in decodeConversation({ ...conversation, cronJobId: null }), false)
  assert.equal('cronJobId' in decodeConversation(conversation), false)
  for (const cronJobId of ['', 4]) assert.throws(() => decodeConversation({ ...conversation, cronJobId }), /Conversation data is invalid/)
})

test('a subagent child names its parent conversation; the field is required and a child has no project', () => {
  assert.equal(decodeConversation({ ...conversation, parentConversationId: 'parent-1' }).parentConversationId, 'parent-1')
  assert.equal(decodeConversation(conversation).parentConversationId, null)
  const { parentConversationId: _omitted, ...legacy } = conversation
  for (const invalid of [legacy, { ...conversation, parentConversationId: '' }, { ...conversation, parentConversationId: conversation.id },
    { ...conversation, parentConversationId: 'parent-1', projectId: 'project-1' }])
    assert.throws(() => decodeConversation(invalid), /Conversation data is invalid/)
})

test('the current user needs an id and a display name', () => {
})

const scope = { resumeRunId: '10000000-0000-4000-8000-000000000001', createdAt: '2026-10-25T12:00:00Z', kind: 'isolated' }

test('execution scope choices preserve the endpoint101-row contract and captured conversation identity', () => {
  const value = { selectionRequired: true, scopes: [scope] }
  assert.deepEqual(decodeExecutionScopes({ ...value, conversationId: 'foreign', extra: true }, 'current'), {
    conversationId: 'current', selectionRequired: true, scopes: [scope],
  })
  assert.deepEqual(decodeExecutionScopes({ selectionRequired: false, scopes: [] }, 'current'), {
    conversationId: 'current', selectionRequired: false, scopes: [],
  })
  const full = Array.from({ length: 101 }, (_, i) => ({ ...scope, resumeRunId: `10000000-0000-4000-8000-${String(i + 1).padStart(12, '0')}` }))
  assert.equal(decodeExecutionScopes({ selectionRequired: true, scopes: full }, 'current').scopes.length, 101)
  assert.throws(() => decodeExecutionScopes({ selectionRequired: true, scopes: [...full, { ...scope, resumeRunId: '20000000-0000-4000-8000-000000000001' }] }, 'current'), /invalid data/)
})

test('execution scope choices reject malformed roots, fields and duplicate UUID selectors', () => {
  for (const invalid of [null, [], {}, { scopes: [] }, { selectionRequired: 'false', scopes: [] },
    { selectionRequired: false, scopes: null }, { selectionRequired: false, scopes: {} }])
    assert.throws(() => decodeExecutionScopes(invalid, 'current'), /invalid data/)
  for (const invalid of [null, [], {}, { ...scope, resumeRunId: '' }, { ...scope, resumeRunId: 'run-a' },
    { ...scope, createdAt: null }, { ...scope, createdAt: 'invalid' }, { ...scope, createdAt: 'x'.repeat(34) },
    { ...scope, kind: 'legacy_unknown' }])
    assert.throws(() => decodeExecutionScopes({ selectionRequired: false, scopes: [invalid] }, 'current'), /invalid data/)
  assert.throws(() => decodeExecutionScopes({ selectionRequired: false, scopes: [scope, { ...scope, resumeRunId: scope.resumeRunId.toUpperCase() }] }, 'current'), /invalid data/)
})
