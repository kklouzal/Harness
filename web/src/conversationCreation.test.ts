import assert from 'node:assert/strict'
import test from 'node:test'
import { conflictsWithChatCreation, createdConversationId, createdConversationNavigation } from './conversationCreation.ts'

test('a creation Location can only identify a conversation on this installation', () => {
  const id = '147fc158-f81a-4c04-b11d-382871c44fc1'
  assert.equal(createdConversationId('/api/conversations/' + id.toUpperCase()), id)
  for (const location of [null, '', 'https://example.test/api/conversations/' + id, '//example.test/' + id,
    '/api/conversations/' + id + '?other', '/api/conversations/' + id + '/messages', '/api/agents/' + id,
    '/api/conversations/..', '/api/conversations/00000000-0000-0000-0000-000000000000'])
    assert.equal(createdConversationId(location), null)
})

test('a partial body cannot redirect a created chat to a different record or project', () => {
  for (const value of [undefined, null, {}, { id: 'chat' }, { agentId: 'agent', parentConversationId: null, projectId: null }])
    assert.equal(conflictsWithChatCreation(value, 'agent', 'chat'), false)
  for (const value of [{ id: 'second' }, { agentId: 'another' }, { projectId: 'coding' }, { parentConversationId: 'a-parent' }])
    assert.equal(conflictsWithChatCreation(value, 'agent', 'chat'), true)
})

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
  // The 60-unit cut falls inside the emoji: half of it could not be stored.
  assert.equal(autoConversationTitle(`${'x'.repeat(59)}🚀${'y'.repeat(20)}`), `${'x'.repeat(59)}…`)
  assert.equal(autoConversationTitle('[Harness command /review · .harness/commands/review.md]\nReview pull request 12'), '/review')
  assert.equal(autoConversationTitle('   \n\t'), null)
})

test('the rail lists conversations by when they were last active, newest first, and undated ones last', async () => {
  const { conversationActivityTime, orderConversationsByActivity } = await import('./conversationCreation.ts')
  const list = [
    { id: 'a', title: 'Alpha', lastActivityAt: '2026-11-01T10:00:00Z', createdAt: '2026-10-01T10:00:00Z' },
    { id: 'b', title: 'Beta', lastActivityAt: '2026-11-09T10:00:00Z' },
    // Legacy conversations without a turn: the server knows no time for them.
    { id: 'c', title: 'New conversation' },
    { id: 'd', title: 'Delta', lastActivityAt: null, createdAt: null },
    { id: 'e', title: 'Echo', lastActivityAt: '2026-11-09T10:00:00Z' },
    // Just created, no turn yet: the server dates it by its creation, which is the newest time here.
    { id: 'f', title: 'New conversation', lastActivityAt: '2026-11-10T08:00:00Z', createdAt: '2026-11-10T08:00:00Z' },
    // A row that carries only its creation (no activity field) is dated by it.
    { id: 'g', title: 'Created only', createdAt: '2026-11-05T10:00:00Z' },
  ]
  // The new one leads; equal times keep the listed order; the undated ones are last, in listed order.
  assert.deepEqual(orderConversationsByActivity(list).map((item) => item.id), ['f', 'b', 'e', 'g', 'a', 'c', 'd'])
  assert.deepEqual(list.map((item) => item.id), ['a', 'b', 'c', 'd', 'e', 'f', 'g'])
  assert.equal(conversationActivityTime(list[0]), Date.parse('2026-11-01T10:00:00Z'))
  assert.equal(conversationActivityTime(list[6]), Date.parse('2026-11-05T10:00:00Z'))
  assert.equal(conversationActivityTime(list[2]), null)
  assert.equal(conversationActivityTime({ lastActivityAt: 'not a time' }), null)
})

test('conversation search builds its request and decodes hits', async () => {
  const { conversationSearchPath, decodeConversationSearch } = await import('./conversationCreation.ts')
  assert.equal(conversationSearchPath('  trip & plan '), '/api/conversations/search?q=trip%20%26%20plan&limit=20')
  assert.deepEqual(decodeConversationSearch([{ id: 'c', agentId: 'a', agentName: 'Nova', title: 'Trip', projectId: null, lastActivityAt: '2026-11-09T10:00:00Z', createdAt: '2026-11-08T10:00:00Z' },
    { id: 'd', agentId: 'b', agentName: 'Coder', title: 'Fix', projectId: 'p' }]), [
    { id: 'c', agentId: 'a', agentName: 'Nova', title: 'Trip', projectId: null, lastActivityAt: '2026-11-09T10:00:00Z', createdAt: '2026-11-08T10:00:00Z' },
    { id: 'd', agentId: 'b', agentName: 'Coder', title: 'Fix', projectId: 'p', lastActivityAt: null, createdAt: null },
  ])
  for (const invalid of [null, {}, [{}], [{ id: 'c', agentId: 'a', agentName: 'Nova', title: '' }], [{ id: 'c', agentId: 'a', agentName: 'Nova', title: 'T', projectId: 5 }]])
    assert.throws(() => decodeConversationSearch(invalid), /invalid data/)
})

test('message search builds its request and decodes hits', async () => {
  const { decodeMessageSearch, messageSearchPath } = await import('./conversationCreation.ts')
  assert.equal(messageSearchPath(' hotel alfama '), '/api/conversations/message-search?q=hotel%20alfama&limit=20')
  const hit = { conversationId: 'c', agentId: 'a', agentName: 'Nova', title: 'Trip', projectId: null, messageId: 'm', role: 'assistant',
    createdAt: '2026-11-09T10:00:00Z', snippet: 'Stayed at Hotel Alfama' }
  // A hit names its run (the position its conversation is opened at); one without a run, or from an older server, has none.
  assert.deepEqual(decodeMessageSearch([hit]), [{ ...hit, runId: null }])
  assert.deepEqual(decodeMessageSearch([{ ...hit, runId: 'r' }, { ...hit, runId: null }]).map((found) => found.runId), ['r', null])
  for (const invalid of [null, [{ ...hit, messageId: '' }], [{ ...hit, createdAt: 'soon' }], [{ ...hit, snippet: 5 }], [{ ...hit, agentName: undefined }], [{ ...hit, runId: 7 }], [{ ...hit, runId: '' }]])
    assert.throws(() => decodeMessageSearch(invalid), /invalid data/)
})
