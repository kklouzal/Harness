import assert from 'node:assert/strict'
import test, { afterEach } from 'node:test'
import { openingPaths } from './conversationPaths.ts'
import { sessionTransport } from './sessionTransport.ts'
import { beginStartupReads } from './startupReads.ts'
import { WORKSPACE_NAVIGATION_KEY } from './workspaceNavigation.ts'

const nativeFetch = globalThis.fetch
afterEach(() => { sessionTransport.unbind(); globalThis.fetch = nativeFetch })

/** What the page asks for at the start, signed in as alice, with these places left in the tab. */
async function asked({ search = '', hash = '', places = {}, conversations = [] }: {
  search?: string; hash?: string; places?: Record<string, object>; conversations?: object[]
}): Promise<string[]> {
  const paths: string[] = []
  globalThis.fetch = (async (path: RequestInfo | URL) => { paths.push(String(path)); return Response.json({ conversations }) }) as typeof fetch
  sessionTransport.bind({ sessionContext: 'context', userId: 'alice' })
  const stored = Object.entries(places).map(([user, place]) => [`harness:instance:${user}:${WORKSPACE_NAVIGATION_KEY}`, JSON.stringify(place)] as const)
  beginStartupReads('alice', { location: { search, hash }, sessionStorage: {
    length: stored.length, key: (index: number) => stored[index]?.[0] ?? null, getItem: (key: string) => stored.find(([name]) => name === key)?.[1] ?? null,
  } as unknown as Storage })
  await new Promise((resolve) => setTimeout(resolve, 5))
  return paths
}

const lists = ['/api/agents', '/api/conversations?limit=50']
const byId = (id: string) => `/api/conversations?ids=${id}`
const place = (view: string, conversationId: string | null) => ({ view, agentId: 'agent', conversationId, settingsSection: 'runtime', settingsRegistry: 'providers' })

test('the place this tab was left in is asked for with the lists', async () => {
  assert.deepEqual(await asked({ places: { alice: place('chat', 'c1') } }), [...lists, byId('c1'), ...openingPaths('c1', {})])
})

test('a linked conversation comes before the place, and opens in Chat', async () => {
  assert.deepEqual(await asked({ search: '?conversation=c2', hash: '#/settings', places: { alice: place('settings', 'c1') } }),
    [...lists, byId('c2'), ...openingPaths('c2', {})])
})

test('a page that opens elsewhere asks for no transcript', async () => {
  assert.deepEqual(await asked({ places: { alice: place('settings', 'c1') } }), [...lists, byId('c1')])
})

test('without a place the newest chat is asked for once the list names it, and no other kind of conversation', async () => {
  const conversations = [
    { id: 'older', projectId: null, lastActivityAt: '2026-01-01T00:00:00Z' }, { id: 'newest', projectId: null, lastActivityAt: '2026-01-02T00:00:00Z' },
    { id: 'coding', projectId: 'p', lastActivityAt: '2026-01-03T00:00:00Z' }, { id: 'child', projectId: null, parentConversationId: 'newest', lastActivityAt: '2026-01-04T00:00:00Z' },
  ]
  assert.deepEqual(await asked({ conversations }), [...lists, ...openingPaths('newest', {})])
  // In the person's own order it is the first of the list, as Chat then opens it.
  assert.deepEqual(await asked({ conversations: conversations.map((row, index) => ({ ...row, position: 10 - index })) }), [...lists, ...openingPaths('older', {})])
})

test('another account’s place in this tab is not looked at', async () => {
  assert.deepEqual(await asked({ places: { mallory: place('chat', 'theirs') } }), lists)
})
