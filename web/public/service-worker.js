'use strict'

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

// This worker has no fetch handler and no caches, so pages never depend on its version.
// Activate a new version at once; otherwise push/click fixes wait for every tab to close.
self.addEventListener('install', (event) => {
  event.waitUntil(self.skipWaiting())
})

self.addEventListener('push', (event) => {
  event.waitUntil((async () => {
    let payload
    try {
      payload = event.data?.json()
    } catch {
      payload = null
    }
    if (!payload || typeof payload.title !== 'string' || typeof payload.body !== 'string' ||
        typeof payload.conversationId !== 'string' || typeof payload.url !== 'string') return
    const destination = sameOriginDestination(payload.url)
    if (!destination) return

    await self.registration.showNotification(payload.title, {
      body: payload.body,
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
    if (!destination || typeof data.conversationId !== 'string' || !data.conversationId ||
        typeof data.agentId !== 'string' || !data.agentId) return
    const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true })
    for (const client of windows) {
      client.postMessage({ type: 'harness-open-conversation',
        conversationId: data.conversationId, agentId: data.agentId })
      await client.focus()
      return
    }
    await self.clients.openWindow(destination.href)
  })())
})
