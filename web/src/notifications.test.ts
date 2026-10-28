import assert from 'node:assert/strict'
import test, { type TestContext } from 'node:test'
import {
  decodePushConfiguration,
  isHarnessNotification,
  attentionPagePath,
  decodeAttentionPage,
  isAttentionInvalidation,
  notificationText,
  pushSubscriptionPath,
  updatePushPreferences,
  disablePush,
  defaultPushPreferences,
  enablePush,
} from './notifications.ts'

const pending = {
  conversationId: 'conversation-a', agentId: 'agent-a', runId: 'run-a',
  executionId: 'execution-a', conversationTitle: 'Deploy', agentName: 'Builder',
  createdAt: '2026-09-04T12:00:00Z', reminderDueAt: '2026-09-04T12:15:00Z',
}

const cursor = `a1767225600123456.${'0'.repeat(31)}1`
const page = {
  protocol: 'attention-pages-v1', totalCount: 51, pendingQuestions: [pending],
  previousCursor: null, nextCursor: cursor, agent: null, selected: null,
}
const unscoped = { cursor: null, agentId: null, conversationId: null }

test('attention pages validate durable pending question identity and times', () => {
  assert.deepEqual(decodeAttentionPage(page, unscoped)?.pendingQuestions, [pending])
  assert.equal(decodeAttentionPage({ ...page, pendingQuestions: [{ ...pending, executionId: '' }] }, unscoped), null)
  assert.equal(decodeAttentionPage({ ...page, pendingQuestions: [{ ...pending, reminderDueAt: 'later' }] }, unscoped), null)
})

test('attention pages reject an older shape, more than one page and inconsistent counts', () => {
  assert.equal(decodeAttentionPage({ pendingQuestions: [pending] }, unscoped), null)
  assert.equal(decodeAttentionPage({ ...page, protocol: 'attention-pages-v2' }, unscoped), null)
  const rows = Array.from({ length: 51 }, (_, index) => ({
    ...pending, conversationId: `conversation-${index}`, executionId: `execution-${index}` }))
  assert.equal(decodeAttentionPage({ ...page, totalCount: 51, pendingQuestions: rows }, unscoped), null)
  assert.equal(decodeAttentionPage({ ...page, totalCount: 51, pendingQuestions: rows.slice(0, 50) }, unscoped)?.pendingQuestions.length, 50)
  assert.equal(decodeAttentionPage({ ...page, totalCount: 0 }, unscoped), null)
  assert.equal(decodeAttentionPage({ ...page, totalCount: 2 ** 53 }, unscoped), null)
  assert.equal(decodeAttentionPage({ ...page, pendingQuestions: [pending, { ...pending, executionId: 'other' }] }, unscoped), null)
  assert.equal(decodeAttentionPage({ ...page, nextCursor: 'a1.0' }, unscoped), null)
})

test('attention pages answer exactly the requested agent and selected conversation', () => {
  const request = { cursor: null, agentId: 'agent-a', conversationId: 'conversation-a' }
  const scoped = { ...page, agent: { agentId: 'agent-a', pendingConversationIds: ['conversation-a'] },
    selected: { conversationId: 'conversation-a', pendingQuestion: pending } }
  const decoded = decodeAttentionPage(scoped, request)
  assert.deepEqual(decoded?.agent, { agentId: 'agent-a', pendingConversationIds: ['conversation-a'] })
  assert.equal(decoded?.selected?.pendingQuestion?.executionId, 'execution-a')
  assert.equal(decodeAttentionPage({ ...scoped, selected: { conversationId: 'conversation-a', pendingQuestion: null } },
    request)?.selected?.pendingQuestion, null)
  assert.equal(decodeAttentionPage(scoped, unscoped), null)
  assert.equal(decodeAttentionPage({ ...scoped, agent: { ...scoped.agent, agentId: 'agent-b' } }, request), null)
  assert.equal(decodeAttentionPage({ ...scoped, selected: { conversationId: 'conversation-b', pendingQuestion: null } }, request), null)
  assert.equal(decodeAttentionPage({ ...scoped, selected: { conversationId: 'conversation-a',
    pendingQuestion: { ...pending, conversationId: 'conversation-b' } } }, request), null)
  assert.equal(attentionPagePath(unscoped), '/api/notifications/state/v2')
  assert.equal(attentionPagePath({ ...request, cursor }),
    `/api/notifications/state/v2?cursor=${cursor}&agentId=agent-a&conversationId=conversation-a`)
})

test('attention invalidations are the one constant protocol event', () => {
  assert.equal(isAttentionInvalidation('{"protocol":"attention-pages-v1"}'), true)
  assert.equal(isAttentionInvalidation('{"protocol":"attention-pages-v1","pendingQuestions":[]}'), false)
  assert.equal(isAttentionInvalidation('{"pendingQuestions":[]}'), false)
  assert.equal(isAttentionInvalidation('not json'), false)
})

const pushConfiguration = {
  available: true, publicKey: 'AQID', reminderSeconds: 900, secureContextRequired: true,
}

function pushBrowser(context: TestContext, permission: NotificationPermission = 'granted') {
  const calls: string[] = []
  const notification = {
    permission,
    async requestPermission(): Promise<NotificationPermission> { calls.push('permission'); return 'granted' },
  }
  const subscription = {
    options: { applicationServerKey: new Uint8Array([1, 2, 3]).buffer },
    toJSON() { return { endpoint: 'https://push.example.test/subscription', keys: { p256dh: 'public', auth: 'auth' } } },
  }
  const pushManager = {
    async getSubscription(): Promise<typeof subscription | null> { calls.push('lookup'); return null },
    async subscribe(options: PushSubscriptionOptionsInit) {
      calls.push('subscribe')
      assert.equal(options.userVisibleOnly, true)
      assert.deepEqual(options.applicationServerKey, new Uint8Array([1, 2, 3]))
      return subscription
    },
  }
  const serviceWorker = {
    async register() { calls.push('register'); return { pushManager, active: { state: 'activated' } } },
  }
  const globals = {
    window: { isSecureContext: true, Notification: notification, PushManager: {} },
    Notification: notification,
    navigator: { serviceWorker },
    localStorage: { getItem() { return null }, setItem() {}, removeItem() {} },
    fetch: async () => {
      calls.push('save')
      return new Response(JSON.stringify({ id: '12345678-1234-1234-1234-123456789abc' }),
        { headers: { 'Content-Type': 'application/json' } })
    },
  }
  for (const [key, value] of Object.entries(globals)) {
    const descriptor = Object.getOwnPropertyDescriptor(globalThis, key)
    context.after(() => {
      if (descriptor) Object.defineProperty(globalThis, key, descriptor)
      else Reflect.deleteProperty(globalThis, key)
    })
    Object.defineProperty(globalThis, key, { configurable: true, writable: true, value })
  }
  return { calls, notification, pushManager, serviceWorker, subscription }
}

test('push enable requests new permission synchronously before registration or network I/O', async (context) => {
  const browser = pushBrowser(context, 'default')
  const enabling = enablePush(pushConfiguration, defaultPushPreferences)
  assert.deepEqual(browser.calls, ['permission'])
  await enabling
  assert.deepEqual(browser.calls, ['permission', 'register', 'lookup', 'subscribe', 'save'])
})

test('push enable does not request already-granted permission again', async (context) => {
  const browser = pushBrowser(context)
  await enablePush(pushConfiguration, defaultPushPreferences)
  assert.deepEqual(browser.calls, ['register', 'lookup', 'subscribe', 'save'])
})

test('push permission dismissal is distinguished from a blocked site without subscription work', async (context) => {
  const browser = pushBrowser(context, 'default')
  context.mock.method(browser.notification, 'requestPermission', async () => 'default')
  await assert.rejects(enablePush(pushConfiguration, defaultPushPreferences), /dismissed or suppressed/)
  browser.notification.permission = 'denied'
  await assert.rejects(enablePush(pushConfiguration, defaultPushPreferences), /blocked for this site/)
  assert.deepEqual(browser.calls, [])
})

test('granted site permission plus rejected push identifies the stage and preserves the cause', async (context) => {
  const browser = pushBrowser(context)
  const rejection = new DOMException('Registration failed - permission denied', 'NotAllowedError')
  context.mock.method(browser.pushManager, 'subscribe', async () => { throw rejection })
  await assert.rejects(enablePush(pushConfiguration, defaultPushPreferences), (error: Error) => {
    assert.match(error.message, /Push subscription failed \(NotAllowedError:/)
    assert.match(error.message, /Website permission is granted/)
    assert.match(error.message, /operating-system notification settings/)
    assert.equal(error.cause, rejection)
    return true
  })
  assert.deepEqual(browser.calls, ['register', 'lookup'])
})

test('worker registration failures are not mislabeled as push permission failures', async (context) => {
  const browser = pushBrowser(context)
  context.mock.method(browser.serviceWorker, 'register', async () => { throw new Error('Worker unavailable') })
  await assert.rejects(enablePush(pushConfiguration, defaultPushPreferences), /Service-worker registration failed/)
  assert.deepEqual(browser.calls, [])
})

test('a valid subscription is reused and server-save failures identify Harness', async (context) => {
  const browser = pushBrowser(context)
  context.mock.method(browser.pushManager, 'getSubscription', async () => browser.subscription)
  context.mock.method(globalThis, 'fetch', async () => { throw new Error('Connection unavailable') })
  await assert.rejects(enablePush(pushConfiguration, defaultPushPreferences), /Saving the push subscription in Harness failed/)
  assert.deepEqual(browser.calls, ['register'])
})

test('notification events are bounded and produce concise user-facing copy', () => {
  const event = {
    id: 4, kind: 'needs_input', conversationId: 'conversation-a', agentId: 'agent-a',
    runId: 'run-a', questionExecutionId: 'execution-a', conversationTitle: 'Deploy',
    agentName: 'Builder', createdAt: '2026-09-04T12:00:00Z',
  }
  assert.equal(isHarnessNotification(event), true)
  assert.deepEqual(notificationText(event), { title: 'Builder needs input', body: 'Deploy' })
  assert.equal(isHarnessNotification({ ...event, kind: 'unknown' }), false)
  assert.equal(isHarnessNotification({ ...event, id: -1 }), false)
})

test('stored subscription IDs remain one encoded URL segment', () => {
  assert.equal(
    pushSubscriptionPath('12345678-1234-1234-1234-123456789abc'),
    '/api/push/subscriptions/12345678-1234-1234-1234-123456789abc',
  )
  assert.equal(pushSubscriptionPath('../../agents/agent-a?force=true'), null)
  assert.equal(pushSubscriptionPath('\ud800'), null)
})

test('notification controls settle when the service-worker registration disappeared', async (context) => {
  const navigatorDescriptor = Object.getOwnPropertyDescriptor(globalThis, 'navigator')
  const storageDescriptor = Object.getOwnPropertyDescriptor(globalThis, 'localStorage')
  const removed: string[] = []
  context.after(() => {
    if (navigatorDescriptor) Object.defineProperty(globalThis, 'navigator', navigatorDescriptor)
    else Reflect.deleteProperty(globalThis, 'navigator')
    if (storageDescriptor) Object.defineProperty(globalThis, 'localStorage', storageDescriptor)
    else Reflect.deleteProperty(globalThis, 'localStorage')
  })
  Object.defineProperty(globalThis, 'navigator', { configurable: true, value: {
    serviceWorker: {
      get ready() { throw new Error('Must not wait for a future worker registration.') },
      async getRegistration(scope: string) {
        assert.equal(scope, '/')
        return undefined
      },
    },
  } })
  Object.defineProperty(globalThis, 'localStorage', { configurable: true, value: {
    getItem() { return null },
    removeItem(key: string) { removed.push(key) },
  } })
  await assert.rejects(updatePushPreferences(defaultPushPreferences),
    /Desktop notifications are not enabled/)
  await disablePush()
  assert.deepEqual(removed, ['harness-push-subscription-id-v1'])
})

test('successful push registration is not undone by blocked optional storage', async (context) => {
  const browser = pushBrowser(context)
  context.mock.method(globalThis.localStorage, 'setItem', () => { throw new DOMException('Storage blocked', 'SecurityError') })
  await enablePush(pushConfiguration, defaultPushPreferences)
  assert.ok(browser.calls.includes('save'))
})

test('browser unsubscribe happens despite blocked storage and precedes server cleanup', async (context) => {
  const browser = pushBrowser(context)
  let unsubscribed = false
  Object.assign(browser.serviceWorker, { async getRegistration() {
    return { pushManager: { async getSubscription() { return { async unsubscribe() { unsubscribed = true; return true } } } } }
  } })
  context.mock.method(globalThis.localStorage, 'getItem', () => { throw new DOMException('Storage blocked', 'SecurityError') })
  context.mock.method(globalThis.localStorage, 'removeItem', () => { throw new DOMException('Storage blocked', 'SecurityError') })
  await disablePush()
  assert.equal(unsubscribed, true)
  assert.equal(browser.calls.includes('save'), false)
})

test('failed server cleanup cannot prevent successful browser unsubscribe', async (context) => {
  const browser = pushBrowser(context)
  const calls: string[] = []
  Object.assign(browser.serviceWorker, { async getRegistration() {
    return { pushManager: { async getSubscription() { return { async unsubscribe() { calls.push('unsubscribe'); return true } } } } }
  } })
  context.mock.method(globalThis.localStorage, 'getItem', () => '12345678-1234-1234-1234-123456789abc')
  context.mock.method(globalThis.localStorage, 'removeItem', () => { calls.push('cache') })
  context.mock.method(globalThis, 'fetch', async () => { calls.push('server'); throw new Error('Offline') })
  await disablePush()
  assert.deepEqual(calls, ['unsubscribe', 'cache', 'server'])
})

test('browser unsubscribe failure remains visible and does not delete the saved subscription', async (context) => {
  const browser = pushBrowser(context)
  const failure = new Error('Browser unsubscribe failed')
  Object.assign(browser.serviceWorker, { async getRegistration() {
    return { pushManager: { async getSubscription() { return { async unsubscribe() { throw failure } } } } }
  } })
  let cacheRemoved = false
  context.mock.method(globalThis.localStorage, 'getItem', () => '12345678-1234-1234-1234-123456789abc')
  context.mock.method(globalThis.localStorage, 'removeItem', () => { cacheRemoved = true })
  await assert.rejects(disablePush(), (error) => error === failure)
  assert.equal(cacheRemoved, false)
  assert.equal(browser.calls.includes('save'), false)
})

test('registered push preferences are mirrored where the service worker can renew with them', async () => {
  const { mirrorRegisteredPushPreferences } = await import('./notifications.ts')
  const entries = new Map<string, string>()
  const storage = { async open(name: string) {
    assert.equal(name, 'harness-push-v1')
    return {
      async put(path: string, response: Response) { entries.set(path, await response.text()) },
      async delete(path: string) { return entries.delete(path) },
    } as unknown as Cache
  } }
  await mirrorRegisteredPushPreferences({ notifyNeedsInput: false, notifyTurnCompleted: true, notifyTurnFailed: true,
    extra: 'not mirrored' } as never, storage)
  // Same path and shape the worker reads (public/service-worker.js registeredPreferences).
  assert.deepEqual(JSON.parse(entries.get('/harness-push-registered-preferences')!),
    { notifyNeedsInput: false, notifyTurnCompleted: true, notifyTurnFailed: true })
  await mirrorRegisteredPushPreferences(null, storage)
  assert.equal(entries.size, 0)
  await mirrorRegisteredPushPreferences(null, { async open() { throw new DOMException('blocked', 'SecurityError') } })
  await mirrorRegisteredPushPreferences(null, undefined)
})

test('push configuration follows the server contract: available exactly when a key is configured', () => {
  const configured = { available: true, publicKey: 'BKey', reminderSeconds: 900, secureContextRequired: true }
  assert.deepEqual(decodePushConfiguration(configured), configured)
  assert.equal(decodePushConfiguration({ ...configured, available: false, publicKey: null }).available, false)
  for (const invalid of [{ available: false }, { publicKey: null }, { publicKey: '' }, { reminderSeconds: 0 },
    { secureContextRequired: undefined }, { enabled: false, available: undefined }])
    assert.throws(() => decodePushConfiguration({ ...configured, ...invalid }), /configuration is invalid/, JSON.stringify(invalid))
})
