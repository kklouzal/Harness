import assert from 'node:assert/strict'
import test from 'node:test'
import {
  WORKSPACE_NAVIGATION_KEY,
  readWorkspaceNavigation,
  writeWorkspaceNavigation,
  type WorkspaceNavigation,
} from './workspaceNavigation.ts'

function storageWith(value: string | null) {
  let stored = value
  return {
    getItem(key: string) { return key === WORKSPACE_NAVIGATION_KEY ? stored : null },
    setItem(key: string, next: string) { if (key === WORKSPACE_NAVIGATION_KEY) stored = next },
    value() { return stored },
  }
}

const navigation: WorkspaceNavigation = {
  view: 'memory-wiki',
  agentId: 'agent-1',
  conversationId: 'conversation-1',
  settingsSection: 'runtime',
  settingsRegistry: 'providers',
  wikiAgentId: 'agent-2',
  chatMode: 'conversation',
  otherModeSelection: null,
  agentPlaces: { 'agent-1': { conversation: 'conversation-1', coding: 'coding-1', wikiPage: 'page-1' }, 'agent-2': { wikiPage: 'page-2' } },
}

test('round-trips a validated workspace navigation snapshot', () => {
  const storage = storageWith(null)
  writeWorkspaceNavigation(storage, navigation)
  assert.deepEqual(readWorkspaceNavigation(storage), navigation)
})

test('rejects malformed or unsupported workspace navigation snapshots', () => {
  assert.equal(readWorkspaceNavigation(storageWith('{')), null)
  assert.equal(readWorkspaceNavigation(storageWith(JSON.stringify({ ...navigation, view: 'unknown' }))), null)
  assert.equal(readWorkspaceNavigation(storageWith(JSON.stringify({ ...navigation, settingsSection: 'unknown' }))), null)
  assert.equal(readWorkspaceNavigation(storageWith(JSON.stringify({ ...navigation, settingsRegistry: 'unknown' }))), null)
  assert.equal(readWorkspaceNavigation(storageWith(JSON.stringify({ ...navigation, chatMode: 'projects' }))), null)
})

test('the Chat page mode persists, and snapshots from before Coding mode restore Chat mode', () => {
  const value: WorkspaceNavigation = { ...navigation, view: 'chat', chatMode: 'coding' }
  const storage = storageWith(null)
  writeWorkspaceNavigation(storage, value)
  assert.deepEqual(readWorkspaceNavigation(storage), value)
  const { chatMode: _mode, ...older } = navigation
  assert.deepEqual(readWorkspaceNavigation(storageWith(JSON.stringify(older))), navigation)
})

test('both Chat page modes’ selections persist; a snapshot with one selection holds only its own mode’s', () => {
  const value: WorkspaceNavigation = { ...navigation, view: 'chat', chatMode: 'coding', conversationId: 'coding-1',
    otherModeSelection: { agentId: 'agent-2', conversationId: 'conversation-1' } }
  const storage = storageWith(null)
  writeWorkspaceNavigation(storage, value)
  assert.deepEqual(readWorkspaceNavigation(storage), value)
  // The other mode may have an agent but no open conversation.
  const agentOnly: WorkspaceNavigation = { ...value, otherModeSelection: { agentId: 'agent-2', conversationId: null } }
  assert.deepEqual(readWorkspaceNavigation(storageWith(JSON.stringify(agentOnly))), agentOnly)
  // Written before per-mode selections: the selection is the snapshot's mode's, the other mode has none.
  const { otherModeSelection: _other, ...older } = value
  assert.deepEqual(readWorkspaceNavigation(storageWith(JSON.stringify(older))), { ...value, otherModeSelection: null })
  for (const malformed of [{ agentId: '' }, { conversationId: 'conversation-1' }, 'agent-2', 7, { agentId: 3, conversationId: 'x' }])
    assert.equal(readWorkspaceNavigation(storageWith(JSON.stringify({ ...value, otherModeSelection: malformed })))?.otherModeSelection, null)
  assert.deepEqual(readWorkspaceNavigation(storageWith(JSON.stringify({ ...value, otherModeSelection: { agentId: 'agent-2', conversationId: '' } })))
    ?.otherModeSelection, { agentId: 'agent-2', conversationId: null })
})

test('normalizes empty persisted identifiers to no selection', () => {
  const storage = storageWith(JSON.stringify({ ...navigation, agentId: '', conversationId: 42, wikiAgentId: '' }))
  assert.deepEqual(readWorkspaceNavigation(storage), { ...navigation, agentId: null, conversationId: null, wikiAgentId: null })
})


test('Channel Bindings restores independently of the Settings registry', () => {
  for (const registry of ['providers', 'channels', 'mcp'] as const) {
    const value: WorkspaceNavigation = { ...navigation, view: 'channel-bindings', settingsRegistry: registry }
    const storage = storageWith(null)
    writeWorkspaceNavigation(storage, value)
    assert.deepEqual(readWorkspaceNavigation(storage), value)
  }
})

test('the Commands settings section persists and restores', () => {
  const value: WorkspaceNavigation = { ...navigation, view: 'settings', settingsSection: 'commands' }
  const storage = storageWith(null)
  writeWorkspaceNavigation(storage, value)
  assert.deepEqual(readWorkspaceNavigation(storage), value)
})

test('every Settings section restores, including instance-wide tool services', () => {
  for (const section of ['connections', 'channels', 'mcp', 'runtime', 'storage', 'web-search', 'rules', 'commands', 'language-packs'] as const) {
    const value: WorkspaceNavigation = { ...navigation, view: 'settings', settingsSection: section }
    const storage = storageWith(null)
    writeWorkspaceNavigation(storage, value)
    assert.deepEqual(readWorkspaceNavigation(storage), value)
  }
})

test('snapshots from before per-agent places restore none, and the Wiki picks its agent when first shown', () => {
  const { wikiAgentId: _agent, agentPlaces: _places, ...older } = navigation
  assert.deepEqual(readWorkspaceNavigation(storageWith(JSON.stringify({ ...older, wikiPageId: 'wiki:summary' }))),
    { ...navigation, wikiAgentId: null, agentPlaces: {} })
})
