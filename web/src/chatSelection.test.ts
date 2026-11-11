import assert from 'node:assert/strict'
import test from 'node:test'
import {
  acceptsNavigationTarget,
  conversationMode,
  defaultModeConversationId,
  modeSwitchStep,
  otherChatMode,
  subagentNavigation,
  recordShownSelection,
  restoredModeSelections,
  type ChatModeSelections,
} from './chatSelection.ts'

const plain = { id: 'plain', projectId: null }
const later = { id: 'later', projectId: null }
const coding = { id: 'coding', projectId: 'project-1' }
const agentList = [coding, plain, later]
const none: ChatModeSelections = { conversation: null, coding: null }

test('a conversation belongs to Coding mode exactly when it has a project', () => {
  assert.equal(conversationMode(plain), 'conversation')
  assert.equal(conversationMode(coding), 'coding')
  assert.equal(otherChatMode('conversation'), 'coding')
  assert.equal(otherChatMode('coding'), 'conversation')
})

test('without an explicit choice Chat mode opens its first ordinary conversation and Coding mode none', () => {
  assert.equal(defaultModeConversationId(agentList, 'conversation'), 'plain')
  assert.equal(defaultModeConversationId([coding], 'conversation'), null)
  assert.equal(defaultModeConversationId(agentList, 'coding'), null)
  assert.equal(defaultModeConversationId([], 'conversation'), null)
})

test('only a settled selection of the shown mode is recorded, and an unchanged one keeps its identity', () => {
  const settled = { mode: 'conversation' as const, agentId: 'a', conversationId: 'plain', reconciledAgentId: 'a', conversations: agentList }
  const recorded = recordShownSelection(none, settled)
  assert.deepEqual(recorded, { conversation: { agentId: 'a', conversationId: 'plain' }, coding: null })
  assert.equal(recordShownSelection(recorded, settled), recorded)
  // The agent's list is loading (a navigation in flight) or the conversation is not in it yet.
  assert.equal(recordShownSelection(recorded, { ...settled, agentId: 'b', conversationId: null }), recorded)
  assert.equal(recordShownSelection(recorded, { ...settled, conversationId: 'created' }), recorded)
  assert.equal(recordShownSelection(recorded, { ...settled, agentId: null, reconciledAgentId: null, conversationId: null }), recorded)
  // A conversation of the other mode is never recorded as this mode's.
  assert.equal(recordShownSelection(recorded, { ...settled, conversationId: 'coding' }), recorded)
  // A mode's empty state is its selection: the agent with no conversation.
  assert.deepEqual(recordShownSelection(recorded, { ...settled, mode: 'coding', conversationId: null }),
    { conversation: { agentId: 'a', conversationId: 'plain' }, coding: { agentId: 'a', conversationId: null } })
  assert.deepEqual(recordShownSelection(recorded, { ...settled, mode: 'coding', conversationId: 'coding' }).coding,
    { agentId: 'a', conversationId: 'coding' })
})

test('switching restores the entered mode’s selection on the same agent, or its empty state', () => {
  const current = { agentIds: ['a', 'b'], agentId: 'a', reconciledAgentId: 'a', conversations: agentList }
  assert.deepEqual(modeSwitchStep(null, 'coding', current), { navigate: false, conversationId: null })
  assert.deepEqual(modeSwitchStep({ agentId: 'a', conversationId: 'coding' }, 'coding', current), { navigate: false, conversationId: 'coding' })
  assert.deepEqual(modeSwitchStep({ agentId: 'a', conversationId: 'plain' }, 'conversation', current),
    { navigate: false, conversationId: 'plain' })
  assert.deepEqual(modeSwitchStep({ agentId: 'a', conversationId: null }, 'conversation', current), { navigate: false, conversationId: null })
  // Deleted since, or (from a tampered snapshot) a conversation of the other mode: the empty state.
  assert.deepEqual(modeSwitchStep({ agentId: 'a', conversationId: 'deleted' }, 'coding', current), { navigate: false, conversationId: null })
  assert.deepEqual(modeSwitchStep({ agentId: 'a', conversationId: 'plain' }, 'coding', current), { navigate: false, conversationId: null })
  // A deleted agent's selection is no selection; the current agent stays.
  assert.deepEqual(modeSwitchStep({ agentId: 'gone', conversationId: 'plain' }, 'conversation', current), { navigate: false, conversationId: null })
})

test('switching to a selection of another agent, or before the list is reconciled, navigates through a list load', () => {
  const current = { agentIds: ['a', 'b'], agentId: 'a', reconciledAgentId: 'a', conversations: agentList }
  assert.deepEqual(modeSwitchStep({ agentId: 'b', conversationId: 'parser' }, 'coding', current),
    { navigate: true, agentId: 'b', conversationId: 'parser' })
  assert.deepEqual(modeSwitchStep({ agentId: 'b', conversationId: null }, 'conversation', current),
    { navigate: true, agentId: 'b', conversationId: null })
  // Coding mode's empty state lists every agent's projects: it keeps the current agent.
  assert.deepEqual(modeSwitchStep({ agentId: 'b', conversationId: null }, 'coding', current), { navigate: false, conversationId: null })
  assert.deepEqual(modeSwitchStep({ agentId: 'a', conversationId: 'plain' }, 'conversation', { ...current, reconciledAgentId: null, conversations: [] }),
    { navigate: true, agentId: 'a', conversationId: 'plain' })
})

test('a mode-restoring navigation accepts only its mode’s conversation; others carry the UI into the target’s mode', () => {
  assert.equal(acceptsNavigationTarget(coding, 'coding'), true)
  assert.equal(acceptsNavigationTarget(plain, 'coding'), false)
  assert.equal(acceptsNavigationTarget(coding, 'conversation'), false)
  assert.equal(acceptsNavigationTarget(coding, undefined), true)
  assert.equal(acceptsNavigationTarget(plain, undefined), true)
})

test('a restored snapshot seeds both modes, and an older one only its own mode', () => {
  assert.deepEqual(restoredModeSelections(null), none)
  assert.deepEqual(restoredModeSelections({ chatMode: 'coding', agentId: 'a', conversationId: 'coding',
    otherModeSelection: { agentId: 'b', conversationId: 'plain' } }),
  { coding: { agentId: 'a', conversationId: 'coding' }, conversation: { agentId: 'b', conversationId: 'plain' } })
  assert.deepEqual(restoredModeSelections({ chatMode: 'conversation', agentId: 'a', conversationId: 'plain', otherModeSelection: null }),
    { conversation: { agentId: 'a', conversationId: 'plain' }, coding: null })
  assert.deepEqual(restoredModeSelections({ chatMode: 'conversation', agentId: null, conversationId: null, otherModeSelection: null }), none)
})

test('a subagent child is never a default and opens inside its parent, in the parent’s mode', () => {
  const parent = { id: 'parent', projectId: 'project-1', parentConversationId: null }
  const child = { id: 'child', projectId: null, parentConversationId: 'parent' }
  const ordinary = { id: 'ordinary', projectId: null, parentConversationId: null }
  assert.equal(defaultModeConversationId([child, ordinary], 'conversation'), 'ordinary')
  assert.equal(defaultModeConversationId([child], 'conversation'), null)
  assert.deepEqual(subagentNavigation([parent, child], child), { conversation: parent, subagentConversationId: 'child' })
  assert.equal(conversationMode(subagentNavigation([parent, child], child)!.conversation), 'coding')
  assert.deepEqual(subagentNavigation([parent, ordinary], ordinary), { conversation: ordinary, subagentConversationId: null })
  assert.equal(subagentNavigation([child], child), null, 'no parent listed: nothing to open')
})

test('without an explicit choice Chat opens the conversation that was active last', () => {
  const list = [
    { id: 'a', projectId: null, lastActivityAt: '2026-11-01T10:00:00Z' },
    // A legacy conversation without a turn has no time: it is never preferred over a dated one.
    { id: 'b', projectId: null },
    { id: 'c', projectId: null, lastActivityAt: '2026-11-09T10:00:00Z' },
    { id: 'coding', projectId: 'p', lastActivityAt: '2026-11-10T10:00:00Z' },
    { id: 'child', projectId: null, parentConversationId: 'a', lastActivityAt: '2026-11-10T11:00:00Z' },
  ]
  assert.equal(defaultModeConversationId(list, 'conversation'), 'c')
  // A conversation created after the newest turn (no turn of its own yet) is the one last active.
  assert.equal(defaultModeConversationId([...list, { id: 'new', projectId: null, lastActivityAt: '2026-11-09T12:00:00Z', createdAt: '2026-11-09T12:00:00Z' }], 'conversation'), 'new')
  // None has a time: the first listed, as before.
  assert.equal(defaultModeConversationId([{ id: 'x', projectId: null }, { id: 'y', projectId: null }], 'conversation'), 'x')
  assert.equal(defaultModeConversationId(list, 'coding'), null)
})
