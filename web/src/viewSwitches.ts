import { useCallback, useState } from 'react'

// What an account shows or hides in this browser: a convenience, shown unless turned off; the task ledger is one line until
// opened, and a phone has no room for the figures of the latest reply until they are asked for.
export type ViewSwitch = 'chat.show-channel-chatter.v1' | 'chat.show-usage.v1' | 'chat.show-header-controls.v1' | 'chat.show-task-ledger.v1'
  | 'chat.show-subagents.v1'
export const onPhone = () => typeof globalThis.matchMedia === 'function' && globalThis.matchMedia('(max-width: 720px)').matches
const initiallyShown = (name: ViewSwitch): boolean => name !== 'chat.show-task-ledger.v1' && !(name === 'chat.show-usage.v1' && onPhone())

export function readViewSwitch(storage: Pick<Storage, 'getItem'>, name: ViewSwitch): boolean {
  try {
    const stored = storage.getItem(name)
    return stored === 'true' || (stored !== 'false' && initiallyShown(name))
  } catch { return initiallyShown(name) }
}
export function writeViewSwitch(storage: Pick<Storage, 'setItem'>, name: ViewSwitch, shown: boolean): void {
  try { storage.setItem(name, String(shown)) } catch { /* The choice then lasts for this page only. */ }
}

export function useViewSwitch(storage: Pick<Storage, 'getItem' | 'setItem'>, name: ViewSwitch): [boolean, (shown: boolean) => void] {
  const [shown, setShown] = useState(() => readViewSwitch(storage, name))
  return [shown, useCallback((next: boolean) => { setShown(next); writeViewSwitch(storage, name, next) }, [storage, name])]
}
