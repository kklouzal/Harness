import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import vm from 'node:vm'

const source = readFileSync(new URL('../public/service-worker.js', import.meta.url), 'utf8')
type Notification = { title: string; options: Record<string, unknown> }
type Calls = {
  notification?: Notification; opened?: string; matched: number; skippedWaiting: number
  subscribed: unknown[]; fetched: Array<{ url: string; init?: RequestInit }>
}
type WorkerOptions = {
  windows?: unknown[]
  preferences?: unknown
  configuration?: unknown
  postStatus?: number
}

function worker(options: WorkerOptions | unknown[] = {}) {
  const settings: WorkerOptions = Array.isArray(options) ? { windows: options } : options
  const handlers = new Map<string, (event: unknown) => void>()
  const calls: Calls = { matched: 0, skippedWaiting: 0, subscribed: [], fetched: [] }
  const renewed = { endpoint: 'https://fcm.googleapis.com/fcm/send/renewed', keys: { p256dh: 'p256dh-key', auth: 'auth-key' } }
  vm.runInNewContext(source, { URL, JSON, fetch: async (url: string, init?: RequestInit) => {
    calls.fetched.push({ url, ...(init ? { init } : {}) })
    if (url === '/api/push/configuration') return { ok: true, json: async () => settings.configuration ?? null }
    return { ok: (settings.postStatus ?? 201) < 300, status: settings.postStatus ?? 201, json: async () => ({ id: 'id' }) }
  }, self: {
    location: { origin: 'https://harness.example' },
    addEventListener(type: string, handler: (event: unknown) => void) { handlers.set(type, handler) },
    async skipWaiting() { calls.skippedWaiting++ },
    caches: { async open(name: string) {
      assert.equal(name, 'harness-push-v1')
      return { async match(path: string) {
        assert.equal(path, '/harness-push-registered-preferences')
        return settings.preferences === undefined ? undefined : { json: async () => settings.preferences }
      } }
    } },
    registration: {
      async showNotification(title: string, options: Record<string, unknown>) { calls.notification = { title, options } },
      pushManager: { async subscribe(options: unknown) { calls.subscribed.push(options); return { toJSON: () => renewed } } },
    },
    clients: { async matchAll() { calls.matched++; return settings.windows ?? [] }, async openWindow(url: string) { calls.opened = url } },
  } })
  const dispatch = async (type: string, fields: Record<string, unknown>) => {
    let pending: Promise<unknown> | undefined
    handlers.get(type)!({ ...fields, waitUntil(value: Promise<unknown>) { pending = value } })
    assert.ok(pending)
    await pending
  }
  return { calls, dispatch }
}

const assertGeneric = (notification: Notification | undefined, ...forbidden: string[]) => {
  assert.equal(notification?.title, 'Harness')
  assert.equal(notification?.options.body, 'Open Harness to review recent activity.')
  assert.equal(notification?.options.tag, 'harness-generic')
  assert.deepEqual(JSON.parse(JSON.stringify(notification?.options.data)), { url: 'https://harness.example/', generic: true })
  for (const text of forbidden) assert.doesNotMatch(JSON.stringify(notification), new RegExp(text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')))
}

test('push URL boundary allows only credential-free same-origin HTTP destinations', async () => {
  const payload = { title: 'Needs input', body: 'Conversation', conversationId: 'conversation-a', agentId: 'agent-a', url: '/?conversation=conversation-a' }
  const valid = worker()
  await valid.dispatch('push', { data: { json: () => payload } })
  assert.equal((valid.calls.notification?.options.data as { url: string }).url, 'https://harness.example/?conversation=conversation-a')
  assert.equal(valid.calls.notification?.options.icon, '/icon-192.png')
  for (const url of ['https://external.example/', '//external.example/', 'javascript:alert(1)',
    'blob:https://harness.example/id', 'https://user:password@harness.example/', 'x'.repeat(4097)]) {
    const invalid = worker()
    await invalid.dispatch('push', { data: { json: () => ({ ...payload, title: 'Injected title', body: 'Injected body', url }) } })
    // userVisibleOnly requires a notification; it carries none of the rejected payload.
    assertGeneric(invalid.calls.notification, 'Injected', 'external.example', 'javascript')
  }
  const malformed = worker()
  await malformed.dispatch('push', { data: { json() { throw new SyntaxError('malformed') } } })
  assertGeneric(malformed.calls.notification)
  assert.equal(malformed.calls.notification?.options.icon, '/icon-192.png')
  const empty = worker()
  await empty.dispatch('push', {})
  assertGeneric(empty.calls.notification)
})

test('persisted notification click data is revalidated before focusing or opening clients', async () => {
  const data = { conversationId: 'conversation-a', agentId: 'agent-a', url: '/?conversation=conversation-a' }
  for (const replacement of [{ url: 'https://external.example/' }, { url: 'blob:https://harness.example/id' },
    { url: 'https://user:password@harness.example/' }, { url: null }, { agentId: null }, { conversationId: '' }]) {
    const invalid = worker()
    let closed = false
    await invalid.dispatch('notificationclick', { notification: { data: { ...data, ...replacement }, close() { closed = true } } })
    assert.equal(closed, true)
    assert.equal(invalid.calls.matched, 0)
    assert.equal(invalid.calls.opened, undefined)
  }
  const opened = worker()
  await opened.dispatch('notificationclick', { notification: { data, close() {} } })
  assert.equal(opened.calls.opened, 'https://harness.example/?conversation=conversation-a')
  const calls: string[] = []
  const focused = worker([{ postMessage(value: { conversationId: string }) { calls.push(value.conversationId) },
    async focus() { calls.push('focused') } }])
  await focused.dispatch('notificationclick', { notification: { data, close() {} } })
  assert.deepEqual(calls, ['conversation-a', 'focused'])
  assert.equal(focused.calls.opened, undefined)
})

test('a generic notification click focuses Harness or opens its root without routing', async () => {
  const data = { url: 'https://harness.example/', generic: true }
  const calls: string[] = []
  const focused = worker([{ postMessage() { calls.push('posted') }, async focus() { calls.push('focused') } }])
  await focused.dispatch('notificationclick', { notification: { data, close() {} } })
  assert.deepEqual(calls, ['focused'])
  const opened = worker()
  await opened.dispatch('notificationclick', { notification: { data, close() {} } })
  assert.equal(opened.calls.opened, 'https://harness.example/')
  const forged = worker()
  await forged.dispatch('notificationclick', { notification: { data: { ...data, url: 'https://external.example/' }, close() {} } })
  assert.equal(forged.calls.opened, undefined)
})

test('a new worker version activates without waiting for every open tab to close', async () => {
  // No fetch handler exists, so immediate activation cannot mix page and worker resource versions.
  assert.doesNotMatch(source, /addEventListener\(\s*'fetch'/)
  const installed = worker()
  await installed.dispatch('install', {})
  assert.equal(installed.calls.skippedWaiting, 1)
})

const preferences = { notifyNeedsInput: true, notifyTurnCompleted: false, notifyTurnFailed: true }
const postedBody = (calls: Calls) => {
  const post = calls.fetched.find((call) => call.url === '/api/push/subscriptions')
  assert.equal(post?.init?.method, 'POST')
  return JSON.parse(String(post!.init!.body)) as Record<string, unknown>
}

test('a replaced push subscription is renewed with the same key and registered preferences', async () => {
  const key = new Uint8Array([4, 1, 2]).buffer
  const renewed = worker({ preferences })
  await renewed.dispatch('pushsubscriptionchange', { oldSubscription: { options: { applicationServerKey: key } } })
  assert.equal(renewed.calls.subscribed.length, 1)
  assert.equal((renewed.calls.subscribed[0] as { userVisibleOnly: boolean }).userVisibleOnly, true)
  assert.equal((renewed.calls.subscribed[0] as { applicationServerKey: unknown }).applicationServerKey, key)
  assert.deepEqual(postedBody(renewed.calls), {
    endpoint: 'https://fcm.googleapis.com/fcm/send/renewed', p256dh: 'p256dh-key', auth: 'auth-key', ...preferences,
  })
  // Without the old subscription's options, the server's configured key is used.
  const configured = worker({ preferences, configuration: { available: true, publicKey: 'BPublicKey' } })
  await configured.dispatch('pushsubscriptionchange', { oldSubscription: null })
  assert.deepEqual(JSON.parse(JSON.stringify(configured.calls.subscribed)), [{ userVisibleOnly: true, applicationServerKey: 'BPublicKey' }])
  assert.equal(postedBody(configured.calls).notifyTurnCompleted, false)
  // A browser-supplied replacement is registered without subscribing again.
  const supplied = worker({ preferences })
  await supplied.dispatch('pushsubscriptionchange', { newSubscription: { toJSON: () => ({ endpoint: 'https://fcm.googleapis.com/fcm/send/new', keys: { p256dh: 'p', auth: 'a' } }) } })
  assert.deepEqual(supplied.calls.subscribed, [])
  assert.equal(postedBody(supplied.calls).endpoint, 'https://fcm.googleapis.com/fcm/send/new')
})

test('renewal never guesses preferences and reports an unsaved registration', async () => {
  for (const stored of [undefined, { notifyNeedsInput: 'yes', notifyTurnCompleted: true, notifyTurnFailed: true }, null]) {
    const skipped = worker(stored === undefined ? {} : { preferences: stored })
    await skipped.dispatch('pushsubscriptionchange', { oldSubscription: { options: { applicationServerKey: new ArrayBuffer(1) } } })
    assert.deepEqual(skipped.calls.subscribed, [])
    assert.deepEqual(skipped.calls.fetched, [])
  }
  const unavailable = worker({ preferences, configuration: { available: false, publicKey: null } })
  await unavailable.dispatch('pushsubscriptionchange', { oldSubscription: null })
  assert.deepEqual(unavailable.calls.subscribed, [])
  const rejected = worker({ preferences, postStatus: 503 })
  await assert.rejects(rejected.dispatch('pushsubscriptionchange', { oldSubscription: { options: { applicationServerKey: new ArrayBuffer(1) } } }), /not saved \(503\)/)
})
