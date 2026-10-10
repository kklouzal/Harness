import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import test from 'node:test'
import vm from 'node:vm'

const source = readFileSync(new URL('../public/service-worker.js', import.meta.url), 'utf8')

function worker(windows: unknown[] = []) {
  const handlers = new Map<string, (event: unknown) => void>()
  const calls: { notification?: { title: string; options: Record<string, unknown> }; opened?: string; matched: number; skippedWaiting: number } = { matched: 0, skippedWaiting: 0 }
  vm.runInNewContext(source, { URL, self: {
    location: { origin: 'https://harness.example' },
    addEventListener(type: string, handler: (event: unknown) => void) { handlers.set(type, handler) },
    async skipWaiting() { calls.skippedWaiting++ },
    registration: { async showNotification(title: string, options: Record<string, unknown>) { calls.notification = { title, options } } },
    clients: { async matchAll() { calls.matched++; return windows }, async openWindow(url: string) { calls.opened = url } },
  } })
  const dispatch = async (type: string, fields: Record<string, unknown>) => {
    let pending: Promise<unknown> | undefined
    handlers.get(type)!({ ...fields, waitUntil(value: Promise<unknown>) { pending = value } })
    assert.ok(pending)
    await pending
  }
  return { calls, dispatch }
}

test('push URL boundary allows only credential-free same-origin HTTP destinations', async () => {
  const payload = { title: 'Needs input', body: 'Conversation', conversationId: 'conversation-a', agentId: 'agent-a', url: '/?conversation=conversation-a' }
  const valid = worker()
  await valid.dispatch('push', { data: { json: () => payload } })
  assert.equal((valid.calls.notification?.options.data as { url: string }).url, 'https://harness.example/?conversation=conversation-a')
  for (const url of ['https://external.example/', '//external.example/', 'javascript:alert(1)',
    'blob:https://harness.example/id', 'https://user:password@harness.example/', 'x'.repeat(4097)]) {
    const invalid = worker()
    await invalid.dispatch('push', { data: { json: () => ({ ...payload, url }) } })
    assert.equal(invalid.calls.notification, undefined)
  }
  const malformed = worker()
  await malformed.dispatch('push', { data: { json() { throw new SyntaxError('malformed') } } })
  assert.equal(malformed.calls.notification, undefined)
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

test('a new worker version activates without waiting for every open tab to close', async () => {
  // No fetch handler or caches exist, so immediate activation cannot mix page and worker versions.
  assert.doesNotMatch(source, /addEventListener\(\s*'fetch'|caches\./)
  const installed = worker()
  await installed.dispatch('install', {})
  assert.equal(installed.calls.skippedWaiting, 1)
})
