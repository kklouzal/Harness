'use strict'

// Written by the page (notifications.ts) after the server accepts a subscription: the
// service worker cannot read localStorage, and a renewal must keep the user's choices.
const registeredPreferencesCache = 'harness-push-v1'
const registeredPreferencesPath = '/harness-push-registered-preferences'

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

// A userVisibleOnly push must show a notification. An undecodable or invalid payload gets a
// fixed generic one: none of its content is displayed or used as a destination.
// The app icon identifies Harness in the OS notification list (icons ship from web/public).
const notificationIcon = '/icon-192.png'

const showGenericNotification = () => self.registration.showNotification('Harness', {
  body: 'Open Harness to review recent activity.',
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
    const destination = payload ? sameOriginDestination(payload.url) : null
    if (!payload || typeof payload.title !== 'string' || typeof payload.body !== 'string' ||
        typeof payload.conversationId !== 'string' || !destination) {
      await showGenericNotification()
      return
    }

    await self.registration.showNotification(payload.title, {
      body: payload.body,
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

async function registeredPreferences() {
  try {
    const cache = await self.caches.open(registeredPreferencesCache)
    const response = await cache.match(registeredPreferencesPath)
    const value = response ? await response.json() : null
    return value && typeof value.notifyNeedsInput === 'boolean' &&
      typeof value.notifyTurnCompleted === 'boolean' && typeof value.notifyTurnFailed === 'boolean'
      ? { notifyNeedsInput: value.notifyNeedsInput, notifyTurnCompleted: value.notifyTurnCompleted,
        notifyTurnFailed: value.notifyTurnFailed }
      : null
  } catch {
    return null
  }
}

async function configuredApplicationServerKey() {
  const response = await fetch('/api/push/configuration', { cache: 'no-store' })
  if (!response.ok) return null
  const value = await response.json()
  return value && value.available === true && typeof value.publicKey === 'string' && value.publicKey
    ? value.publicKey : null
}

// The push service replaced or expired the subscription. Renew it with the same server key
// and re-register it through the same owner-scoped API the page uses (the trusted-LAN
// identity is server-side; no page secret is involved). Without registered preferences
// (never enabled here, disabled, or unreadable) nothing is guessed: the next page load
// reconciles. The server prunes the old endpoint when the push service reports it gone.
async function renewPushSubscription(event) {
  const preferences = await registeredPreferences()
  if (!preferences) return
  let subscription = event.newSubscription || null
  if (!subscription) {
    const key = event.oldSubscription?.options?.applicationServerKey || await configuredApplicationServerKey()
    if (!key) return
    subscription = await self.registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key })
  }
  const serialized = subscription.toJSON()
  if (!serialized.endpoint || !serialized.keys?.p256dh || !serialized.keys?.auth) return
  const response = await fetch('/api/push/subscriptions', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ endpoint: serialized.endpoint, p256dh: serialized.keys.p256dh,
      auth: serialized.keys.auth, ...preferences }),
  })
  if (!response.ok) throw new Error(`Push subscription renewal was not saved (${response.status}).`)
}

self.addEventListener('pushsubscriptionchange', (event) => {
  event.waitUntil(renewPushSubscription(event))
})
