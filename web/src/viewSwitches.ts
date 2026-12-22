import { useCallback, useState } from 'react'

// What an account shows or hides in this browser: a convenience, shown unless turned off.
export type ViewSwitch = 'chat.show-channel-chatter.v1' | 'chat.show-usage.v1' | 'chat.show-header-controls.v1'

export function readViewSwitch(storage: Pick<Storage, 'getItem'>, name: ViewSwitch): boolean {
  try { return storage.getItem(name) !== 'false' } catch { return true }
}
export function writeViewSwitch(storage: Pick<Storage, 'setItem'>, name: ViewSwitch, shown: boolean): void {
  try { storage.setItem(name, String(shown)) } catch { /* The choice then lasts for this page only. */ }
}

export function useViewSwitch(storage: Pick<Storage, 'getItem' | 'setItem'>, name: ViewSwitch): [boolean, (shown: boolean) => void] {
  const [shown, setShown] = useState(() => readViewSwitch(storage, name))
  return [shown, useCallback((next: boolean) => { setShown(next); writeViewSwitch(storage, name, next) }, [storage, name])]
}
