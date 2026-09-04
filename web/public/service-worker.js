'use strict'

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
    let destination
    try {
      destination = new URL(payload.url, self.location.origin)
    } catch {
      return
    }
    if (destination.origin !== self.location.origin) return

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
    const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true })
    for (const client of windows) {
      client.postMessage({ type: 'harness-open-conversation',
        conversationId: data.conversationId, agentId: data.agentId })
      await client.focus()
      return
    }
    if (typeof data.url === 'string') await self.clients.openWindow(data.url)
  })())
})
