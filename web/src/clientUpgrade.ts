// Spec 17.3: retiring what a single-owner client left behind. The first load after the upgrade fetches an entry whose
// `Clear-Site-Data` response has the browser drop this origin's caches and storage, including old service workers, then
// reloads so no document from before that runs on. The marker is written after the response, and again by the reloaded
// document, where a browser that applied the clearing late can no longer wipe it. That reload carries a one-shot address
// flag, so the document it loads never upgrades again whatever storage then holds: the upgrade cannot loop.

export const CLIENT_UPGRADE_PATH = '/api/client/upgrade'
const CLIENT_UPGRADE_MARKER = 'harness:client-upgrade'
const CLIENT_UPGRADE_GENERATION = '1'
const CLIENT_UPGRADE_RELOAD_PARAMETER = 'harness-upgraded'

type Address = {
  location: Pick<Location, 'hash' | 'pathname' | 'search'>
  history: Pick<History, 'replaceState' | 'state'>
}

/** Whether this document is the upgrade's own reload. The flag leaves the address and this history entry at once. */
export function takeUpgradeReloadFlag({ location, history }: Address): boolean {
  const query = new URLSearchParams(location.search)
  if (!query.has(CLIENT_UPGRADE_RELOAD_PARAMETER)) return false
  query.delete(CLIENT_UPGRADE_RELOAD_PARAMETER)
  const rest = query.toString()
  const search = rest ? `?${rest}` : ''
  history.replaceState(history.state, '', location.pathname + search + location.hash)
  return true
}

/** Where the upgrade reloads to: this address with the flag, and `hash`, which a capability link may need back. */
export function upgradeReloadAddress(location: Pick<Location, 'pathname' | 'search'>, hash: string): string {
  const query = new URLSearchParams(location.search)
  query.set(CLIENT_UPGRADE_RELOAD_PARAMETER, '1')
  return `${location.pathname}?${query}${hash}`
}

export type ClientUpgradeEnvironment = {
  storage: () => Pick<Storage, 'getItem' | 'setItem'>
  fetch: (path: string, init: RequestInit) => Promise<Pick<Response, 'ok'>>
  /** This document is the upgrade's own reload (takeUpgradeReloadFlag). */
  reloaded: boolean
  /** Replaces the document with upgradeReloadAddress. */
  reload: () => void
}

/**
 * Returns whether the document is being replaced. Blocked storage or a failed request leaves the document usable: the
 * script-level retirement still ran, nothing is marked done, and the next load tries again.
 */
export async function retireWithClearSiteData(environment: ClientUpgradeEnvironment): Promise<boolean> {
  let storage: Pick<Storage, 'getItem' | 'setItem'>
  try {
    storage = environment.storage()
    if (environment.reloaded) {
      storage.setItem(CLIENT_UPGRADE_MARKER, CLIENT_UPGRADE_GENERATION)
      return false
    }
    if (storage.getItem(CLIENT_UPGRADE_MARKER) === CLIENT_UPGRADE_GENERATION) return false
  } catch {
    return false
  }
  try {
    const response = await environment.fetch(CLIENT_UPGRADE_PATH, { cache: 'no-store', credentials: 'same-origin' })
    if (!response.ok) return false
    storage.setItem(CLIENT_UPGRADE_MARKER, CLIENT_UPGRADE_GENERATION)
  } catch {
    return false
  }
  environment.reload()
  return true
}
