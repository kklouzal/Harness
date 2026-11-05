import assert from 'node:assert/strict'
import test from 'node:test'
import {
  removeOtherAccountsSessionState,
  removeSessionPrivateState,
  retireUnscopedStorage,
  scopedStorage,
  scopedStorageKey,
} from './accountStorage.ts'
import { COMPOSER_SESSION_KEY, decodeComposerSession, encodeComposerSession, recoverComposerSession } from './composerSession.ts'
import { WORKSPACE_NAVIGATION_KEY } from './workspaceNavigation.ts'

const alice = { instanceId: 'instance-1', userId: 'alice' }
const bob = { instanceId: 'instance-1', userId: 'bob' }
const otherInstance = { instanceId: 'instance-2', userId: 'alice' }

function browserStorage(initial: Record<string, string> = {}) {
  const entries = new Map(Object.entries(initial))
  return {
    entries,
    get length() { return entries.size },
    key: (index: number) => [...entries.keys()][index] ?? null,
    getItem: (key: string) => entries.get(key) ?? null,
    setItem: (key: string, value: string) => { entries.set(key, value) },
    removeItem: (key: string) => { entries.delete(key) },
  }
}

test('each account and instance reads only what it wrote', () => {
  const storage = browserStorage()
  scopedStorage(storage, alice).setItem('draft', 'alice draft')
  assert.equal(scopedStorage(storage, alice).getItem('draft'), 'alice draft')
  assert.equal(scopedStorage(storage, bob).getItem('draft'), null)
  assert.equal(scopedStorage(storage, otherInstance).getItem('draft'), null)
  assert.equal(storage.getItem('draft'), null)
  assert.deepEqual([...storage.entries.keys()], ['harness:instance-1:alice:draft'])
})

test('blocked storage fails at each use, where it is tolerated, and not when the scope is made', () => {
  const storage = scopedStorage(() => { throw new DOMException('Storage blocked', 'SecurityError') }, alice)
  assert.throws(() => storage.getItem('draft'), /Storage blocked/)
})

test('a composer draft written for one account cannot be recovered by the next', () => {
  const storage = browserStorage()
  const session = decodeComposerSession(encodeComposerSession({ drafts: { c1: 'private words' }, queues: {}, conversations: { c1: { agentId: 'a1', title: 'T' } } }))
  scopedStorage(storage, alice).setItem(COMPOSER_SESSION_KEY, encodeComposerSession(session))
  assert.equal(recoverComposerSession(scopedStorage(storage, alice)).drafts.c1, 'private words')
  assert.deepEqual(recoverComposerSession(scopedStorage(storage, bob)).drafts, {})
})

test('single-owner keys are removed before anyone signs in, leaving scoped ones', () => {
  const scoped = scopedStorageKey(alice, COMPOSER_SESSION_KEY)
  const storage = browserStorage({
    [COMPOSER_SESSION_KEY]: 'unattributable draft',
    [WORKSPACE_NAVIGATION_KEY]: 'unattributable place',
    'harness-push-preferences-v1': '{}',
    'harness-push-subscription-id-v1': 'id',
    [scoped]: 'kept',
    unrelated: 'kept too',
  })
  retireUnscopedStorage(storage)
  assert.deepEqual([...storage.entries.keys()], [scoped, 'unrelated'])
})

test('signing in removes every other account’s session state from this tab', () => {
  const own = scopedStorageKey(bob, COMPOSER_SESSION_KEY)
  const storage = browserStorage({
    [scopedStorageKey(alice, COMPOSER_SESSION_KEY)]: 'alice',
    [scopedStorageKey(otherInstance, COMPOSER_SESSION_KEY)]: 'other instance',
    [own]: 'bob',
    unrelated: 'kept',
  })
  removeOtherAccountsSessionState(storage, bob)
  assert.deepEqual([...storage.entries.keys()], [own, 'unrelated'])
})

test('a user id that prefixes another does not match it', () => {
  const storage = browserStorage({ [scopedStorageKey({ instanceId: 'i', userId: 'ab' }, 'x')]: 'keep' })
  removeSessionPrivateState(storage, { instanceId: 'i', userId: 'a' })
  assert.equal(storage.entries.size, 1)
})

test('an ended session’s drafts, queues and navigation go, and only that account’s', () => {
  const storage = browserStorage({
    [scopedStorageKey(alice, COMPOSER_SESSION_KEY)]: 'alice draft',
    [scopedStorageKey(alice, WORKSPACE_NAVIGATION_KEY)]: 'alice place',
    [scopedStorageKey(bob, COMPOSER_SESSION_KEY)]: 'bob draft',
  })
  removeSessionPrivateState(storage, alice)
  assert.deepEqual([...storage.entries.keys()], [scopedStorageKey(bob, COMPOSER_SESSION_KEY)])
})
