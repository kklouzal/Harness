import { AccountSessionController, createActivityReporter, isSessionChange, type SessionChange } from './accountSession.ts'
import { api } from './appApi.ts'
import { retireUnscopedStorage, scopedStorage, type StorageScope } from './accountStorage.ts'
import { captureCapabilityFragment, type CapabilityLink } from './capabilityFragment.ts'
import { CLIENT_BOOTSTRAP_PATH } from './clientBootstrap.ts'
import { closeOutstandingNotifications, retirePushDelivery } from './notifications.ts'
import { sessionTransport } from './sessionTransport.ts'
import { beginStartupReads } from './startupReads.ts'

// The controller's bindings to this browser: its channel, storage, service worker and page lifecycle.

const SESSION_CHANNEL = 'harness-account-session'
const CLEANUP_BOUND_MILLISECONDS = 5_000
const legacyServiceWorkerCache = 'harness-push-v1'

/**
 * Upgrade from the single-owner client (spec 17.3), on the network-fetched document before any account is admitted:
 * unattributable storage and worker caches go, a worker from another script is unregistered, and the current worker
 * is refetched so an old one replaces itself.
 */
export function retireLegacyBrowserState(): void {
  for (const area of ['localStorage', 'sessionStorage'] as const) {
    try { retireUnscopedStorage(window[area]) } catch { /* Blocked storage holds nothing to remove. */ }
  }
  void globalThis.caches?.delete(legacyServiceWorkerCache).catch(() => undefined)
  void navigator.serviceWorker?.getRegistrations().then(async (registrations) => {
    for (const registration of registrations) {
      const worker = registration.active ?? registration.waiting ?? registration.installing
      if (worker && new URL(worker.scriptURL).pathname === '/service-worker.js') await registration.update()
      else await registration.unregister()
    }
  }).catch(() => undefined)
}

const withinBound = (work: Promise<void>): Promise<void> => Promise.race([
  work.catch(() => undefined),
  new Promise<void>((resolve) => { setTimeout(resolve, CLEANUP_BOUND_MILLISECONDS) }),
])

export function createBrowserSessionController(capability: CapabilityLink | null, commitNow: (update: () => void) => void): AccountSessionController {
  const channel = new BroadcastChannel(SESSION_CHANNEL)
  const controller = new AccountSessionController({
    transport: sessionTransport,
    readState: () => api<unknown>('/api/auth/state', { cache: 'no-store' }),
    readBootstrap: () => api<unknown>(CLIENT_BOOTSTRAP_PATH),
    sessionBound: (userId) => beginStartupReads(userId, window),
    postLogout: (binding) => api<void>('/api/auth/logout', { method: 'POST' }, undefined, binding),
    channel: {
      post: (change: SessionChange) => channel.postMessage(change),
      subscribe: (listener) => {
        channel.addEventListener('message', (event: MessageEvent) => { if (isSessionChange(event.data)) listener(event.data) })
      },
    },
    privateStorage: () => window.sessionStorage,
    clearApplicationRoute: () => window.history.replaceState(null, '', window.location.pathname),
    commitNow,
    retirePushDelivery: (scope: StorageScope) => withinBound(retirePushDelivery(scopedStorage(() => window.localStorage, scope))),
    closeNotifications: () => withinBound(closeOutstandingNotifications()),
  }, capability)
  // Hidden synchronously, before the browser can store the page or stop running it.
  window.addEventListener('pagehide', () => controller.suspend())
  document.addEventListener('freeze', () => controller.suspend())
  window.addEventListener('pageshow', (event) => { if (event.persisted) controller.resume() })
  document.addEventListener('resume', () => controller.resume())
  // A link pasted into a tab that is already open.
  window.addEventListener('hashchange', () => {
    const link = captureCapabilityFragment(window)
    if (link) controller.openCapability(link)
  })
  return controller
}

/** Real input while this tab is showing counts as activity; polling and background tabs never do (spec 6.1). */
export function reportInteractiveActivity(): () => void {
  const report = createActivityReporter({
    send: () => { void api<void>('/api/auth/activity', { method: 'POST' }).catch(() => undefined) },
    now: () => Date.now(),
    visible: () => document.visibilityState === 'visible',
  })
  const events = ['pointerdown', 'keydown', 'wheel'] as const
  for (const type of events) window.addEventListener(type, report, { capture: true, passive: true })
  return () => { for (const type of events) window.removeEventListener(type, report, { capture: true }) }
}
