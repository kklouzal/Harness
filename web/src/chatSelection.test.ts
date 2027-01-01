import assert from 'node:assert/strict'
import test from 'node:test'
import { chatAfterDelete, conversationKind, listedChats, subagentNavigation, withinLoadedPages } from './chatSelection.ts'

const at = (hour: number) => `2026-12-01T${String(hour).padStart(2, '0')}:00:00Z`

test('what a conversation is follows from its own fields', () => {
  assert.equal(conversationKind({ projectId: null }), 'chat')
  assert.equal(conversationKind({ projectId: null, parentConversationId: null, cronJobId: null }), 'chat')
  assert.equal(conversationKind({ projectId: 'project' }), 'coding')
  assert.equal(conversationKind({ projectId: null, parentConversationId: 'parent' }), 'subagent')
  assert.equal(conversationKind({ projectId: null, cronJobId: 'job' }), 'scheduled')
})

test('Chats lists the chats of the loaded pages, newest activity first', () => {
  const held = [
    { id: 'older', projectId: null, lastActivityAt: at(3) },
    { id: 'newest', projectId: null, lastActivityAt: at(9) },
    { id: 'coding', projectId: 'project', lastActivityAt: at(10) },
    { id: 'child', projectId: null, parentConversationId: 'newest', lastActivityAt: at(11) },
    { id: 'job', projectId: null, cronJobId: 'job', lastActivityAt: at(12) },
    { id: 'edge', projectId: null, lastActivityAt: at(5) },
    { id: 'undated', projectId: null },
  ]
  assert.deepEqual(listedChats(held, null, null).map(({ id }) => id), ['newest', 'edge', 'older', 'undated'])
  // The pages reach back to 05:00. An older chat held for its draft would look like the one before it, so it waits.
  assert.deepEqual(listedChats(held, Date.parse(at(5)), null).map(({ id }) => id), ['newest', 'edge'])
  // The open chat is always listed, a coding conversation never.
  assert.deepEqual(listedChats(held, Date.parse(at(5)), 'older').map(({ id }) => id), ['newest', 'edge', 'older'])
  assert.deepEqual(listedChats(held, Date.parse(at(5)), 'coding').map(({ id }) => id), ['newest', 'edge'])
  assert.equal(withinLoadedPages(held[6], Date.parse(at(5))), false)
  assert.equal(withinLoadedPages(held[6], Number.NEGATIVE_INFINITY), true, 'the pages have reached the chats without a time')
  // In the person's own order the pages reach back to a place in it, whenever the chats were active.
  const placed = held.map((row, index) => ({ ...row, position: index + 1 }))
  assert.deepEqual(listedChats(placed, 2, null, true).map(({ id }) => id), ['undated', 'edge', 'newest'])
  assert.deepEqual(listedChats(placed, 2, 'older', true).map(({ id }) => id), ['undated', 'edge', 'newest', 'older'])
})

test('a subagent opens inside its parent, and not without it', () => {
  const parent = { id: 'parent', projectId: 'project-1', parentConversationId: null }
  const child = { id: 'child', projectId: null, parentConversationId: 'parent' }
  const ordinary = { id: 'ordinary', projectId: null, parentConversationId: null }
  assert.deepEqual(subagentNavigation([parent, child], child), { conversation: parent, subagentConversationId: 'child' })
  assert.deepEqual(subagentNavigation([parent, ordinary], ordinary), { conversation: ordinary, subagentConversationId: null })
  assert.equal(subagentNavigation([child], child), null)
})

test('deleting the open chat shows its neighbour: the next, else the one before', () => {
  const chats = [{ id: 'a' }, { id: 'b' }, { id: 'c' }]
  assert.equal(chatAfterDelete(chats, 'b')?.id, 'c')
  assert.equal(chatAfterDelete(chats, 'c')?.id, 'b')
  assert.equal(chatAfterDelete([{ id: 'a' }], 'a'), null)
  assert.equal(chatAfterDelete(chats, 'a-coding-conversation'), null)
})
