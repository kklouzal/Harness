// Browser storage per account (spec 17.2). Everything persisted lives under a key naming its instance and
// user, so nothing private can restore before authentication or to whoever signs in next.

export type StorageScope = Readonly<{ instanceId: string; userId: string }>

export type ScopedStorage = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>

const SCOPED_PREFIX = 'harness:'
// Keys the single-owner client wrote: harness.composer-session.v1, harness.workspace-navigation.v1,
// harness-push-preferences-v1 and harness-push-subscription-id-v1.
const legacyKey = /^harness[.-]/

export const scopedStorageKey = (scope: StorageScope, name: string): string =>
  `${SCOPED_PREFIX}${scope.instanceId}:${scope.userId}:${name}`

/** The named-key interface the state modules read and write, confined to one account. */
export function scopedStorage(storage: ScopedStorage, scope: StorageScope): ScopedStorage {
  return {
    getItem: (name) => storage.getItem(scopedStorageKey(scope, name)),
    setItem: (name, value) => storage.setItem(scopedStorageKey(scope, name), value),
    removeItem: (name) => storage.removeItem(scopedStorageKey(scope, name)),
  }
}

type EnumerableStorage = Pick<Storage, 'key' | 'length' | 'removeItem'>

function removeMatching(storage: EnumerableStorage, matches: (key: string) => boolean): void {
  const keys: string[] = []
  for (let index = 0; index < storage.length; index += 1) {
    const key = storage.key(index)
    if (key !== null && matches(key)) keys.push(key)
  }
  for (const key of keys) storage.removeItem(key)
}

/** Unattributable single-owner keys are removed, never shown to the account that signs in next. */
export function retireUnscopedStorage(storage: EnumerableStorage): void {
  removeMatching(storage, (key) => legacyKey.test(key))
}

/** A tab's session storage after sign-in holds only that account's state, even if an earlier one could not clean up. */
export function removeOtherAccountsSessionState(storage: EnumerableStorage, scope: StorageScope): void {
  const own = scopedStorageKey(scope, '')
  removeMatching(storage, (key) => key.startsWith(SCOPED_PREFIX) && !key.startsWith(own))
}

/** Drafts, queues and navigation of an ended session. */
export function removeSessionPrivateState(storage: EnumerableStorage, scope: StorageScope): void {
  const own = scopedStorageKey(scope, '')
  removeMatching(storage, (key) => key.startsWith(own))
}
