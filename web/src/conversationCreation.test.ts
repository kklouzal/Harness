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

test('an untitled conversation is titled by its first message', async () => {
  const { autoConversationTitle, DEFAULT_CONVERSATION_TITLE } = await import('./conversationCreation.ts')
  assert.equal(DEFAULT_CONVERSATION_TITLE, 'New conversation')
  assert.equal(autoConversationTitle('Plan a trip to Lisbon'), 'Plan a trip to Lisbon')
  assert.equal(autoConversationTitle('\n\n  Fix   the\tbuild \nand then deploy'), 'Fix the build')
  assert.equal(autoConversationTitle('Please review the pull request that changes the conversation rail ordering and tell me what breaks'),
    'Please review the pull request that changes the…')
  assert.equal(autoConversationTitle('x'.repeat(100)), `${'x'.repeat(60)}…`)
  assert.equal(autoConversationTitle('[Harness command /review · .harness/commands/review.md]\nReview pull request 12'), '/review')
  assert.equal(autoConversationTitle('   \n\t'), null)
})

test('the rail lists conversations by their newest turn, new ones first', async () => {
  const { orderConversationsByActivity } = await import('./conversationCreation.ts')
  const list = [
    { id: 'a', title: 'Alpha', lastActivityAt: '2026-11-01T10:00:00Z' },
    { id: 'b', title: 'Beta', lastActivityAt: '2026-11-09T10:00:00Z' },
    { id: 'c', title: 'New conversation' },
    { id: 'd', title: 'Delta', lastActivityAt: null },
    { id: 'e', title: 'Echo', lastActivityAt: '2026-11-09T10:00:00Z' },
  ]
  // Without a turn first, in listed order; equal times keep the listed order too.
  assert.deepEqual(orderConversationsByActivity(list).map((item) => item.id), ['c', 'd', 'b', 'e', 'a'])
  assert.deepEqual(list.map((item) => item.id), ['a', 'b', 'c', 'd', 'e'])
})

test('conversation search builds its request and decodes hits', async () => {
  const { conversationSearchPath, decodeConversationSearch } = await import('./conversationCreation.ts')
  assert.equal(conversationSearchPath('  trip & plan '), '/api/conversations/search?q=trip%20%26%20plan&limit=20')
  assert.deepEqual(decodeConversationSearch([{ id: 'c', agentId: 'a', agentName: 'Nova', title: 'Trip', projectId: null, lastActivityAt: '2026-11-09T10:00:00Z' },
    { id: 'd', agentId: 'b', agentName: 'Coder', title: 'Fix', projectId: 'p' }]), [
    { id: 'c', agentId: 'a', agentName: 'Nova', title: 'Trip', projectId: null, lastActivityAt: '2026-11-09T10:00:00Z' },
    { id: 'd', agentId: 'b', agentName: 'Coder', title: 'Fix', projectId: 'p', lastActivityAt: null },
  ])
  for (const invalid of [null, {}, [{}], [{ id: 'c', agentId: 'a', agentName: 'Nova', title: '' }], [{ id: 'c', agentId: 'a', agentName: 'Nova', title: 'T', projectId: 5 }]])
    assert.throws(() => decodeConversationSearch(invalid), /invalid data/)
})
