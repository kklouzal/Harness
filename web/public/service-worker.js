'use strict'

// Caches the single-owner worker wrote. This worker keeps nothing: it has no fetch handler, so no private API,
// media or authentication response ever passes through it, and activation retires what an older version left.
const legacyCaches = ['harness-push-v1']

function sameOriginDestination(value) {
  if (typeof value !== 'string' || value.length === 0 || value.length > 4096) return null
  try {
    const destination = new URL(value, self.location.origin)
    return (destination.protocol === 'http:' || destination.protocol === 'https:') &&
      destination.origin === self.location.origin && !destination.username && !destination.password
      ? destination : null
  } catch {
    return null
  }
}

// This worker has no fetch handler, so pages never load resources through it. Activate a
// new version at once; otherwise push/click fixes wait for every tab to close.
self.addEventListener('install', (event) => {
  event.waitUntil(self.skipWaiting())
})

self.addEventListener('activate', (event) => {
  event.waitUntil(Promise.all(legacyCaches.map((name) => self.caches.delete(name))))
})

// A userVisibleOnly push must show a notification, and the OS keeps what it shows outside any sign-in, on a
// computer possibly shared by accounts. So titles and bodies are always fixed, whatever a payload says. Only
// identifiers stay in its data, for the click: the page resolves them after authorizing the current account.
// The app icon identifies Harness in the OS notification list (icons ship from web/public).
const notificationIcon = '/icon-192.png'
const notificationTitle = 'Harness'
const notificationBody = 'Open Harness to review recent activity.'

const showGenericNotification = () => self.registration.showNotification(notificationTitle, {
  body: notificationBody,
  icon: notificationIcon,
  tag: 'harness-generic',
  data: { url: new URL('/', self.location.origin).href, generic: true },
})

self.addEventListener('push', (event) => {
  event.waitUntil((async () => {
    let payload
    try {
      payload = event.data?.json()
    } catch {
      payload = null
    }
    // A test from Account → Notifications: fixed text like every other, and renotified so a second test is seen.
    if (payload && payload.kind === 'test') {
      await self.registration.showNotification(notificationTitle, {
        body: 'Test notification: desktop notifications work in this browser.',
        icon: notificationIcon,
        tag: 'harness-test',
        renotify: true,
        data: { url: new URL('/', self.location.origin).href, generic: true },
      })
      return
    }
    const destination = payload ? sameOriginDestination(payload.url) : null
    if (!payload || typeof payload.conversationId !== 'string' || !destination) {
      await showGenericNotification()
      return
    }

    await self.registration.showNotification(notificationTitle, {
      body: notificationBody,
      icon: notificationIcon,
      tag: typeof payload.tag === 'string' ? payload.tag : undefined,
      data: { url: destination.href, conversationId: payload.conversationId,
        agentId: typeof payload.agentId === 'string' ? payload.agentId : null },
      renotify: payload.kind === 'needs_input_reminder',
    })
  })())
})

self.addEventListener('notificationclick', (event) => {
  event.notification.close()
  event.waitUntil((async () => {
    const data = event.notification.data || {}
    // Notification data persists across worker versions and is a separate input boundary.
    const destination = sameOriginDestination(data.url)
    if (!destination) return
    const generic = data.generic === true
    if (!generic && (typeof data.conversationId !== 'string' || !data.conversationId ||
        typeof data.agentId !== 'string' || !data.agentId)) return
    const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true })
    for (const client of windows) {
      if (!generic) client.postMessage({ type: 'harness-open-conversation',
        conversationId: data.conversationId, agentId: data.agentId })
      await client.focus()
      return
    }
    await self.clients.openWindow(destination.href)
  })())
})

// The push service replaced or expired the subscription. A worker holds no session, so it cannot tell the server:
// it only keeps this browser subscribed. The signed-in account's next page load saves the new endpoint, or retires
// it if the account signed in then is not the one that enabled notifications here.
async function renewPushSubscription(event) {
  if (event.newSubscription) return
  const key = event.oldSubscription?.options?.applicationServerKey
  if (!key) return
  await self.registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key })
}

self.addEventListener('pushsubscriptionchange', (event) => {
  event.waitUntil(renewPushSubscription(event))
})
