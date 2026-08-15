import assert from 'node:assert/strict'
import test from 'node:test'
import { createdConversationNavigation } from './conversationCreation.ts'

test('created conversation navigation reloads the current owner list and selects the result', () => {
  assert.deepEqual(
    createdConversationNavigation(
      { agentId: 'agent-a', explicitNavigationGeneration: 4 },
      'agent-a',
      4,
      { id: 'conversation-new', agentId: 'agent-a' },
    ),
    { agentId: 'agent-a', conversationId: 'conversation-new', reloadCurrentAgent: true },
  )
})

test('a deliberately different submit-time owner is created and selected', () => {
  assert.deepEqual(
    createdConversationNavigation(
      { agentId: 'agent-b', explicitNavigationGeneration: 7 },
      'agent-a',
      7,
      { id: 'conversation-new', agentId: 'agent-b' },
    ),
    { agentId: 'agent-b', conversationId: 'conversation-new', reloadCurrentAgent: false },
  )
})

test('created conversation navigation rejects a mismatched API owner', () => {
  assert.equal(
    createdConversationNavigation(
      { agentId: 'agent-b', explicitNavigationGeneration: 2 },
      'agent-a',
      2,
      { id: 'conversation-new', agentId: 'agent-c' },
    ),
    null,
  )
})

test('a newer explicit agent navigation suppresses create-completion navigation', () => {
  assert.equal(
    createdConversationNavigation(
      { agentId: 'agent-a', explicitNavigationGeneration: 11 },
      'agent-b',
      12,
      { id: 'conversation-new', agentId: 'agent-a' },
    ),
    null,
  )
})

test('a newer explicit conversation navigation suppresses same-owner create-completion navigation', () => {
  assert.equal(
    createdConversationNavigation(
      { agentId: 'agent-a', explicitNavigationGeneration: 20 },
      'agent-a',
      21,
      { id: 'conversation-new', agentId: 'agent-a' },
    ),
    null,
  )
})
