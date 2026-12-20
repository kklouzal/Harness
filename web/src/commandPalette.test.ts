import assert from 'node:assert/strict'
import test from 'node:test'
import { filterPaletteItems, groupPaletteItems, paletteResults, isApplePlatform, isPaletteShortcut, mergePaletteItems, paletteShortcutLabel, type PaletteItem } from './commandPalette.ts'

const items: PaletteItem[] = [
  { id: 'view:chat', group: 'Views', label: 'Chat' },
  { id: 'view:channel-bindings', group: 'Views', label: 'Channel Bindings', keywords: 'cloak voice' },
  { id: 'settings:runtime', group: 'Settings', label: 'Runtime', detail: 'Settings', keywords: 'context limits' },
  { id: 'agent:1', group: 'Agents', label: 'Claudia', detail: 'Agent' },
  { id: 'conversation:1', group: 'Conversations', label: 'Release check', detail: 'Claudia' },
  { id: 'conversation:2', group: 'Conversations', label: 'Search the changelog', detail: 'Claudia' },
]
const ids = (found: PaletteItem[]) => found.map((item) => item.id)

test('an empty query keeps every item in the given order, up to the limit', () => {
  assert.deepEqual(ids(filterPaletteItems(items, '  ')), ids(items))
  assert.deepEqual(ids(filterPaletteItems(items, '', 2)), ['view:chat', 'view:channel-bindings'])
})

test('every term must occur in the label, detail or keywords, ignoring case', () => {
  assert.deepEqual(ids(filterPaletteItems(items, 'CLAUDIA')), ['agent:1', 'conversation:1', 'conversation:2'])
  assert.deepEqual(ids(filterPaletteItems(items, 'claudia check')), ['conversation:1'])
  assert.deepEqual(ids(filterPaletteItems(items, 'voice')), ['view:channel-bindings'])
  assert.deepEqual(ids(filterPaletteItems(items, 'nothing here')), [])
})

test('a label that starts with the query comes first, then a word start, then other matches', () => {
  // "ch": Chat and Channel Bindings start with it; "Release check" and "Search the changelog" have a word that does.
  assert.deepEqual(ids(filterPaletteItems(items, 'ch')), ['view:chat', 'view:channel-bindings', 'conversation:1', 'conversation:2'])
  // "ea" starts no word: both matches are plain substrings, in the given order.
  assert.deepEqual(ids(filterPaletteItems(items, 'ea')), ['conversation:1', 'conversation:2'])
  assert.deepEqual(ids(filterPaletteItems(items, 'search')), ['conversation:2'])
})

test('Help suggestions use spare slots and leave direct searches and their keyboard order alone', () => {
  const topics: PaletteItem[] = [{ id: 'help:chat', label: 'Chat', group: 'Help', detail: 'Help', keywords: 'conversation attachment' }]
  const full: PaletteItem[] = Array.from({ length: 60 }, (_, n) => ({ id: String(n), label: `Review my chat ${n}`, group: 'Conversations' }))
  assert.deepEqual(ids(paletteResults(full, topics, 'chat')), ids(full))
  assert.deepEqual(ids(paletteResults(full.slice(0, 1), topics, 'chat')), ['0'])
  assert.deepEqual(ids(paletteResults([...items, { id: 'action', group: 'Actions', label: 'New conversation' }], topics, 'conversation')), ['action'])
  assert.deepEqual(ids(paletteResults(items, topics, 'attachment')), ['help:chat'])
  assert.deepEqual(ids(paletteResults(items, topics, 'help chat')), ['help:chat'])
  assert.deepEqual(ids(paletteResults(items, topics, '')), ids(items))
  assert.deepEqual(ids(paletteResults(items, topics, 'c')), ids(filterPaletteItems(items, 'c')))
  const agents: PaletteItem[] = full.map(item => ({ ...item, group: 'Agents' }))
  assert.deepEqual(ids(paletteResults(agents, topics, 'chat')), ids(agents))
  assert.deepEqual(ids(paletteResults(agents.slice(1), topics, 'chat')), [...ids(agents.slice(1)), 'help:chat'])
})

test('groups are shown in one fixed order and empty groups are left out', () => {
  assert.deepEqual(groupPaletteItems(filterPaletteItems(items, 'claudia')).map((section) => [section.group, ids(section.items)]),
    [['Conversations', ['conversation:1', 'conversation:2']], ['Agents', ['agent:1']]])
})

test('the shortcut is Control+K, or Command+K on Apple platforms, with no other modifier', () => {
  const key = (overrides: object) => ({ key: 'k', ctrlKey: false, metaKey: false, altKey: false, shiftKey: false, ...overrides })
  assert.equal(isPaletteShortcut(key({ ctrlKey: true }), false), true)
  assert.equal(isPaletteShortcut(key({ ctrlKey: true, key: 'K' }), false), true)
  assert.equal(isPaletteShortcut(key({ metaKey: true }), false), false)
  assert.equal(isPaletteShortcut(key({ ctrlKey: true, shiftKey: true }), false), false)
  assert.equal(isPaletteShortcut(key({ ctrlKey: true, altKey: true }), false), false)
  assert.equal(isPaletteShortcut(key({ ctrlKey: true, key: 'j' }), false), false)
  assert.equal(isPaletteShortcut(key({ metaKey: true }), true), true)
  // Control+K deletes to the end of the line in an Apple text field; it stays the field's.
  assert.equal(isPaletteShortcut(key({ ctrlKey: true }), true), false)
  assert.equal(isApplePlatform('MacIntel'), true)
  assert.equal(isApplePlatform('iPhone'), true)
  assert.equal(isApplePlatform('Linux x86_64'), false)
  assert.equal(isApplePlatform('Win32'), false)
  assert.equal(paletteShortcutLabel(true), '⌘K')
  assert.equal(paletteShortcutLabel(false), 'Ctrl+K')
})

test('conversations found on the server join the list once each, after the local ones, and actions follow the views', () => {
  const found: PaletteItem[] = [
    { id: 'conversation:1', group: 'Conversations', label: 'Release check', detail: 'Claudia' },
    { id: 'conversation:9', group: 'Conversations', label: 'Release notes', detail: 'Other agent' },
  ]
  const merged = mergePaletteItems(items, found)
  assert.deepEqual(ids(merged), [...ids(items), 'conversation:9'])
  assert.deepEqual(ids(filterPaletteItems(merged, 'release')), ['conversation:1', 'conversation:9'])
  const withAction = [...merged, { id: 'action:new', group: 'Actions' as const, label: 'New conversation' }]
  assert.deepEqual(groupPaletteItems(filterPaletteItems(withAction, 'c')).map((section) => section.group),
    ['Views', 'Actions', 'Conversations', 'Agents', 'Settings'])
})
