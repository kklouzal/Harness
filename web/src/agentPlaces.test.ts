import assert from 'node:assert/strict'
import test from 'node:test'
import {
  readAgentPlaces,
  rememberAgentPlace,
  rememberedConversationId,
  rememberModeSelections,
  retainAgentPlaces,
} from './agentPlaces.ts'

const chat = (id: string, parentConversationId: string | null = null) => ({ id, projectId: null, parentConversationId })
const coding = (id: string) => ({ id, projectId: 'project-1', parentConversationId: null })

test('remembering is per agent and per place, and an unchanged place keeps its identity', () => {
  const one = rememberAgentPlace({}, 'a', 'conversation', 'c1')
  const two = rememberAgentPlace(one, 'a', 'wikiPage', 'p1')
  assert.deepEqual(rememberAgentPlace(two, 'b', 'conversation', 'c2'),
    { a: { conversation: 'c1', wikiPage: 'p1' }, b: { conversation: 'c2' } })
  assert.equal(rememberAgentPlace(two, 'a', 'conversation', 'c1'), two)
})

test('settled mode selections are remembered; a mode with no open conversation keeps its place', () => {
  const places = rememberModeSelections({ a: { conversation: 'old' } }, {
    conversation: { agentId: 'a', conversationId: null },
    coding: { agentId: 'b', conversationId: 'k1' },
  })
  assert.deepEqual(places, { a: { conversation: 'old' }, b: { coding: 'k1' } })
  assert.equal(rememberModeSelections(places, { conversation: { agentId: 'a', conversationId: 'old' }, coding: null }), places)
})

test('a remembered conversation returns only while listed, top-level and of the mode', () => {
  const listed = [chat('c1'), chat('c2'), chat('child', 'c1'), coding('k1')]
  assert.equal(rememberedConversationId({ conversation: 'c2' }, listed, 'conversation'), 'c2')
  assert.equal(rememberedConversationId({ coding: 'k1' }, listed, 'coding'), 'k1')
  assert.equal(rememberedConversationId({ conversation: 'deleted' }, listed, 'conversation'), null)
  assert.equal(rememberedConversationId({ conversation: 'child' }, listed, 'conversation'), null)
  // A corrupt entry naming the other mode's conversation never crosses modes.
  assert.equal(rememberedConversationId({ conversation: 'k1' }, listed, 'conversation'), null)
  assert.equal(rememberedConversationId({ coding: 'c1' }, listed, 'coding'), null)
  assert.equal(rememberedConversationId(undefined, listed, 'conversation'), null)
  assert.equal(rememberedConversationId({ wikiPage: 'c1' }, listed, 'conversation'), null)
})

test('deleted agents lose their places; an unchanged directory keeps the identity', () => {
  const places = { a: { conversation: 'c1' }, b: { wikiPage: 'p1' } }
  assert.equal(retainAgentPlaces(places, ['a', 'b', 'c']), places)
  assert.deepEqual(retainAgentPlaces(places, ['b']), { b: { wikiPage: 'p1' } })
})

test('malformed persisted places are no places, keeping every valid entry', () => {
  for (const malformed of [null, 7, 'text', [], undefined]) assert.deepEqual(readAgentPlaces(malformed), {})
  assert.deepEqual(readAgentPlaces({
    a: { conversation: 'c1', coding: '', wikiPage: 3, unknown: 'x' },
    b: 'text', c: [], d: {}, e: null,
  }), { a: { conversation: 'c1' } })
})
