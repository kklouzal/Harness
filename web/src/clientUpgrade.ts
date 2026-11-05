// Spec 17.3: retiring what a single-owner client left behind. The first load after the upgrade fetches an entry whose
// `Clear-Site-Data` response has the browser drop this origin's caches and storage, including old service workers, then
// reloads so no document from before that runs on. The marker is written after the response, so it survives the clearing.

export const CLIENT_UPGRADE_PATH = '/api/client/upgrade'
const CLIENT_UPGRADE_MARKER = 'harness:client-upgrade'
const CLIENT_UPGRADE_GENERATION = '1'

export type ClientUpgradeEnvironment = {
  storage: () => Pick<Storage, 'getItem' | 'setItem'>
  fetch: (path: string, init: RequestInit) => Promise<Pick<Response, 'ok'>>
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
