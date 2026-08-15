import assert from 'node:assert/strict'
import test from 'node:test'
import { createdConversationNavigation } from './conversationCreation.ts'

test('created conversation navigation reloads the current owner list and selects the result', () => {
  assert.deepEqual(
    createdConversationNavigation('agent-a', 'agent-a', { id: 'conversation-new', agentId: 'agent-a' }),
    { agentId: 'agent-a', conversationId: 'conversation-new', reloadCurrentAgent: true },
  )
})

test('created conversation navigation switches owners without appending to a foreign list', () => {
  assert.deepEqual(
    createdConversationNavigation('agent-b', 'agent-a', { id: 'conversation-new', agentId: 'agent-b' }),
    { agentId: 'agent-b', conversationId: 'conversation-new', reloadCurrentAgent: false },
  )
})

test('created conversation navigation rejects a mismatched API owner', () => {
  assert.equal(
    createdConversationNavigation('agent-b', 'agent-a', { id: 'conversation-new', agentId: 'agent-c' }),
    null,
  )
})
