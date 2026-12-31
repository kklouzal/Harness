import assert from 'node:assert/strict'
import { SessionEndedError, sessionTransport } from './sessionTransport.ts'
import test, { type TestContext } from 'node:test'
import {
  attentionSummary,
  memoryRequestAttentionText,
  decodePushConfiguration,
  isHarnessNotification,
  attentionPagePath,
  decodeAttentionPage,
  isAttentionInvalidation,
  notificationText,
  questionConversations,
  pushSubscriptionPath,
  updatePushPreferences,
  disablePush,
  inspectPushState,
  reconcilePushSubscription,
  defaultPushPreferences,
  enablePush,
} from './notifications.ts'

// These requests go through the session choke point, as every /api/ request does.
sessionTransport.bind({ sessionContext: 'context-under-test', userId: 'user-under-test' })

const pending = {
  conversationId: 'conversation-a', agentId: 'agent-a', runId: 'run-a',
  executionId: 'execution-a', conversationTitle: 'Deploy', agentName: 'Builder',
  createdAt: '2026-09-04T12:00:00Z', reminderDueAt: '2026-09-04T12:15:00Z',
}

const cursor = `a1767225600123456.${'0'.repeat(31)}1`
const page = {
  protocol: 'attention-pages-v1', totalCount: 51, pendingQuestions: [pending],
  previousCursor: null, nextCursor: cursor, pendingConversationIds: ['conversation-a'], selected: null,
  deviceConfirmations: { totalCount: 0, conversations: [] },
  memoryRequests: { totalCount: 0, requests: [] },
}
const approval = {
  conversationId: 'conversation-b', agentId: 'agent-a', conversationTitle: 'Clean up', agentName: 'Builder', count: 2,
  createdAt: '2026-09-04T12:00:00Z', expiresAt: '2026-09-04T12:10:00Z',
}
const unscoped = { cursor: null, conversationId: null }
const memoryRequest = {
  id: 'memory-a', agentId: 'agent-a', agentName: 'Builder', action: 'remember' as const, snippet: 'The user prefers tea',
  truncated: false, failedAt: '2026-11-12T09:04:00Z',
}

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
  // A conversation can have several open questions, each once.
  assert.equal(decodeAttentionPage({ ...page, pendingQuestions: [pending, { ...pending, executionId: 'other' }] }, unscoped)?.pendingQuestions.length, 2)
  assert.equal(decodeAttentionPage({ ...page, pendingQuestions: [pending, pending] }, unscoped), null)
  assert.equal(decodeAttentionPage({ ...page, nextCursor: 'a1.0' }, unscoped), null)
})

test('attention pages carry the device confirmations waiting, exactly', () => {
  const withApprovals = { ...page, deviceConfirmations: { totalCount: 3, conversations: [approval] } }
  assert.deepEqual(decodeAttentionPage(withApprovals, unscoped)?.deviceConfirmations, { totalCount: 3, conversations: [approval] })
  const refused = (deviceConfirmations: unknown, why: string) =>
    assert.equal(decodeAttentionPage({ ...page, deviceConfirmations }, unscoped), null, why)
  refused(undefined, 'an older server without the section')
  refused(null, 'null')
  refused({ totalCount: 1, conversations: [approval] }, 'more listed than the total')
  refused({ totalCount: 4, conversations: [approval, approval] }, 'a conversation twice')
  refused({ totalCount: -1, conversations: [] }, 'a negative total')
  refused({ totalCount: 9, conversations: [{ ...approval, count: 9 }] }, 'more than eight in one conversation')
  refused({ totalCount: 2, conversations: [{ ...approval, count: 0 }] }, 'an empty conversation')
  refused({ totalCount: 2, conversations: [{ ...approval, expiresAt: 'soon' }] }, 'an unreadable expiry')
  refused({ totalCount: 2, conversations: [{ ...approval, conversationTitle: '' }] }, 'no title')
  refused({ totalCount: 60, conversations: Array.from({ length: 51 }, (_, index) => ({ ...approval, count: 1, conversationId: `c-${index}` })) },
    'more than one page')
})

test('the badge counts questions, device approvals and failed memory requests together and names each', () => {
  const noMemory = { totalCount: 0, requests: [] }
  assert.deepEqual(attentionSummary(null), { count: 0, label: '' })
  assert.deepEqual(attentionSummary({ totalCount: 1, deviceConfirmations: { totalCount: 0, conversations: [] }, memoryRequests: noMemory }),
    { count: 1, label: '1 question needs an answer' })
  assert.deepEqual(attentionSummary({ totalCount: 0, deviceConfirmations: { totalCount: 1, conversations: [approval] }, memoryRequests: noMemory }),
    { count: 1, label: '1 device action needs approval' })
  assert.deepEqual(attentionSummary({ totalCount: 2, deviceConfirmations: { totalCount: 3, conversations: [approval] }, memoryRequests: noMemory }),
    { count: 5, label: '2 questions need an answer, 3 device actions need approval' })
  assert.deepEqual(attentionSummary({ totalCount: 0, deviceConfirmations: { totalCount: 0, conversations: [] },
    memoryRequests: { totalCount: 2, requests: [memoryRequest] } }), { count: 2, label: '2 memory requests failed' })
})

test('attention pages carry the failed memory requests, exactly, and say what failed and what to do', () => {
  const withMemory = { ...page, memoryRequests: { totalCount: 1, requests: [memoryRequest] } }
  assert.deepEqual(decodeAttentionPage(withMemory, unscoped)?.memoryRequests, { totalCount: 1, requests: [memoryRequest] })
  const refused = (memoryRequests: unknown, why: string) =>
    assert.equal(decodeAttentionPage({ ...page, memoryRequests }, unscoped), null, why)
  refused(undefined, 'an older server without the section')
  refused({ totalCount: 0, requests: [memoryRequest] }, 'more listed than the total')
  refused({ totalCount: 2, requests: [memoryRequest, memoryRequest] }, 'a request twice')
  refused({ totalCount: 1, requests: [{ ...memoryRequest, action: 'delete' }] }, 'an unknown action')
  refused({ totalCount: 1, requests: [{ ...memoryRequest, snippet: '' }] }, 'no content')
  assert.deepEqual(memoryRequestAttentionText({ ...memoryRequest, truncated: true }), {
    title: 'A memory request failed: The user prefers tea…',
    next: 'Requeue or review it in Memory status; it stays searchable meanwhile.' })
  assert.equal(memoryRequestAttentionText({ ...memoryRequest, action: 'revise' }).next,
    'Requeue or review it in Memory status; the correction has not been made.')
})

test('attention pages name every waiting conversation and answer exactly the selected one', () => {
  const request = { cursor: null, conversationId: 'conversation-a' }
  const scoped = { ...page, pendingConversationIds: ['conversation-z', 'conversation-a'],
    selected: { conversationId: 'conversation-a', pendingQuestions: [pending, { ...pending, executionId: 'execution-b' }] } }
  const decoded = decodeAttentionPage(scoped, request)
  assert.deepEqual(decoded?.pendingConversationIds, ['conversation-z', 'conversation-a'])
  for (const invalid of [undefined, null, 'conversation-a', [''], [3], Array.from({ length: 1001 }, (_, index) => `conversation-${index}`)])
    assert.equal(decodeAttentionPage({ ...scoped, pendingConversationIds: invalid }, request), null)
  assert.deepEqual(decoded?.selected?.pendingQuestions.map((question) => question.executionId), ['execution-a', 'execution-b'])
  assert.deepEqual(decodeAttentionPage({ ...scoped, selected: { conversationId: 'conversation-a', pendingQuestions: [] } },
    request)?.selected?.pendingQuestions, [])
  assert.equal(decodeAttentionPage(scoped, unscoped), null)
  assert.equal(decodeAttentionPage({ ...scoped, selected: { conversationId: 'conversation-b', pendingQuestions: [] } }, request), null)
  assert.equal(decodeAttentionPage({ ...scoped, selected: { conversationId: 'conversation-a',
    pendingQuestions: [{ ...pending, conversationId: 'conversation-b' }] } }, request), null)
  assert.equal(attentionPagePath(unscoped), '/api/notifications/state/v2')
  assert.equal(attentionPagePath({ ...request, cursor }),
    `/api/notifications/state/v2?cursor=${cursor}&conversationId=conversation-a`)
})

test('the list names a waiting conversation once, with the number of its questions', () => {
  const other = { ...pending, conversationId: 'conversation-b', executionId: 'execution-b' }
  assert.deepEqual(questionConversations([pending, other, { ...pending, executionId: 'execution-c' }]),
    [{ question: pending, count: 2 }, { question: other, count: 1 }])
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

function memoryStorage(initial: Record<string, string> = {}) {
  const entries = new Map(Object.entries(initial))
  return {
    entries,
    getItem: (key: string) => entries.get(key) ?? null,
    setItem: (key: string, value: string) => { entries.set(key, value) },
    removeItem: (key: string) => { entries.delete(key) },
  }
}

const blockedStorage = () => {
  const blocked = () => { throw new DOMException('Storage blocked', 'SecurityError') }
  return { getItem: blocked, setItem: blocked, removeItem: blocked }
}

test('push enable requests new permission synchronously before registration or network I/O', async (context) => {
  const browser = pushBrowser(context, 'default')
  const enabling = enablePush(pushConfiguration, defaultPushPreferences, memoryStorage())
  assert.deepEqual(browser.calls, ['permission'])
  await enabling
  assert.deepEqual(browser.calls, ['permission', 'register', 'lookup', 'subscribe', 'save'])
})

test('push enable does not request already-granted permission again', async (context) => {
  const browser = pushBrowser(context)
  await enablePush(pushConfiguration, defaultPushPreferences, memoryStorage())
  assert.deepEqual(browser.calls, ['register', 'lookup', 'subscribe', 'save'])
})

test('push permission dismissal is distinguished from a blocked site without subscription work', async (context) => {
  const browser = pushBrowser(context, 'default')
  context.mock.method(browser.notification, 'requestPermission', async () => 'default')
  await assert.rejects(enablePush(pushConfiguration, defaultPushPreferences, memoryStorage()), /dismissed or suppressed/)
  browser.notification.permission = 'denied'
  await assert.rejects(enablePush(pushConfiguration, defaultPushPreferences, memoryStorage()), /blocked for this site/)
  assert.deepEqual(browser.calls, [])
})

test('granted site permission plus rejected push identifies the stage and preserves the cause', async (context) => {
  const browser = pushBrowser(context)
  const rejection = new DOMException('Registration failed - permission denied', 'NotAllowedError')
  context.mock.method(browser.pushManager, 'subscribe', async () => { throw rejection })
  await assert.rejects(enablePush(pushConfiguration, defaultPushPreferences, memoryStorage()), (error: Error) => {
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
  await assert.rejects(enablePush(pushConfiguration, defaultPushPreferences, memoryStorage()), /Service-worker registration failed/)
  assert.deepEqual(browser.calls, [])
})

test('a valid subscription is reused and server-save failures identify Harness', async (context) => {
  const browser = pushBrowser(context)
  context.mock.method(browser.pushManager, 'getSubscription', async () => browser.subscription)
  context.mock.method(globalThis, 'fetch', async () => { throw new Error('Connection unavailable') })
  await assert.rejects(enablePush(pushConfiguration, defaultPushPreferences, memoryStorage()), /Saving the push subscription in Harness failed/)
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
  // A device confirmation's question asks for approval, not input.
  const approval = { ...event, runId: null, deviceConfirmationId: 'confirmation-a' }
  assert.equal(isHarnessNotification(approval), true)
  assert.deepEqual(notificationText(approval), { title: 'Builder needs approval', body: 'Deploy' })
  assert.deepEqual(notificationText({ ...event, deviceConfirmationId: null }), { title: 'Builder needs input', body: 'Deploy' })
  assert.equal(isHarnessNotification({ ...event, deviceConfirmationId: 7 }), false)
  // A heartbeat's own events say so; its question is like any other.
  const heartbeat = { ...event, kind: 'turn_completed' as const, questionExecutionId: null, heartbeat: true }
  assert.equal(isHarnessNotification(heartbeat), true)
  assert.equal(notificationText(heartbeat).title, 'Heartbeat report from Builder')
  assert.equal(notificationText({ ...heartbeat, kind: 'turn_failed' }).title, 'Builder’s heartbeat was switched off')
  assert.equal(notificationText({ ...event, heartbeat: true }).title, 'Builder needs input')
  assert.equal(isHarnessNotification({ ...heartbeat, heartbeat: 1 }), false)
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
  const descriptor = Object.getOwnPropertyDescriptor(globalThis, 'navigator')
  context.after(() => {
    if (descriptor) Object.defineProperty(globalThis, 'navigator', descriptor)
    else Reflect.deleteProperty(globalThis, 'navigator')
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
  const storage = memoryStorage({ 'harness-push-subscription-id-v1': 'not-a-uuid' })
  await assert.rejects(updatePushPreferences(defaultPushPreferences, storage),
    /Desktop notifications are not enabled/)
  await disablePush(storage)
  assert.equal(storage.entries.has('harness-push-subscription-id-v1'), false)
})

test('successful push registration is not undone by blocked optional storage', async (context) => {
  const browser = pushBrowser(context)
  await enablePush(pushConfiguration, defaultPushPreferences, blockedStorage())
  assert.ok(browser.calls.includes('save'))
})

test('browser unsubscribe happens despite blocked storage and precedes server cleanup', async (context) => {
  const browser = pushBrowser(context)
  let unsubscribed = false
  Object.assign(browser.serviceWorker, { async getRegistration() {
    return { pushManager: { async getSubscription() { return { async unsubscribe() { unsubscribed = true; return true } } } } }
  } })
  await disablePush(blockedStorage())
  assert.equal(unsubscribed, true)
  assert.equal(browser.calls.includes('save'), false)
})

test('failed server cleanup cannot prevent successful browser unsubscribe', async (context) => {
  const browser = pushBrowser(context)
  const calls: string[] = []
  Object.assign(browser.serviceWorker, { async getRegistration() {
    return { pushManager: { async getSubscription() { return { async unsubscribe() { calls.push('unsubscribe'); return true } } } } }
  } })
  const storage = memoryStorage({ 'harness-push-subscription-id-v1': '12345678-1234-1234-1234-123456789abc' })
  context.mock.method(storage, 'removeItem', () => { calls.push('cache') })
  context.mock.method(globalThis, 'fetch', async () => { calls.push('server'); throw new Error('Offline') })
  await disablePush(storage)
  assert.deepEqual(calls, ['unsubscribe', 'cache', 'server'])
})

test('browser unsubscribe failure remains visible and does not delete the saved subscription', async (context) => {
  const browser = pushBrowser(context)
  const failure = new Error('Browser unsubscribe failed')
  Object.assign(browser.serviceWorker, { async getRegistration() {
    return { pushManager: { async getSubscription() { return { async unsubscribe() { throw failure } } } } }
  } })
  const storage = memoryStorage({ 'harness-push-subscription-id-v1': '12345678-1234-1234-1234-123456789abc' })
  await assert.rejects(disablePush(storage), (error) => error === failure)
  assert.equal(storage.entries.has('harness-push-subscription-id-v1'), true)
  assert.equal(browser.calls.includes('save'), false)
})

test('a browser subscription this account did not record is retired, never adopted', async (context) => {
  const browser = pushBrowser(context)
  let unsubscribed = 0
  const existing = { ...browser.subscription, async unsubscribe() { unsubscribed += 1; return true } }
  context.mock.method(browser.pushManager, 'getSubscription', async () => existing)
  // Another account enabled notifications here: this account's scoped storage names no subscription.
  assert.equal(await reconcilePushSubscription(pushConfiguration, defaultPushPreferences, memoryStorage()), 'disabled')
  assert.equal(unsubscribed, 1)
  assert.equal(browser.calls.includes('save'), false)
  assert.equal(await inspectPushState(pushConfiguration, memoryStorage()), 'disabled', 'the panel retires it too')
  assert.equal(unsubscribed, 2)
  // The account that recorded it keeps it, and saves any endpoint the worker renewed.
  const own = memoryStorage({ 'harness-push-subscription-id-v1': '12345678-1234-1234-1234-123456789abc' })
  assert.equal(await reconcilePushSubscription(pushConfiguration, defaultPushPreferences, own), 'enabled')
  assert.equal(unsubscribed, 2)
  assert.equal(browser.calls.filter((call) => call === 'save').length, 1)
})

test('opening the Notifications panel inspects without saving the subscription again', async (context) => {
  const browser = pushBrowser(context)
  context.mock.method(browser.pushManager, 'getSubscription', async () => ({ ...browser.subscription, async unsubscribe() { throw new Error('must stay') } }))
  const own = memoryStorage({ 'harness-push-subscription-id-v1': '12345678-1234-1234-1234-123456789abc' })
  assert.equal(await inspectPushState(pushConfiguration, own), 'enabled')
  assert.equal(await inspectPushState(pushConfiguration, own), 'enabled')
  assert.deepEqual(browser.calls.filter((call) => call === 'save'), [])
})

test('a subscription lookup started by the previous account cannot change or save the new account’s subscription', async (context) => {
  const browser = pushBrowser(context)
  const original = sessionTransport.current()!
  context.after(() => { sessionTransport.bind(original) })
  const subscription = { ...browser.subscription, async unsubscribe() { assert.fail('The old account must not unsubscribe') } }
  let finishLookup!: (value: typeof subscription) => void
  const result = new Promise<typeof subscription>((resolve) => { finishLookup = resolve })
  Object.assign(browser.serviceWorker, { getRegistration: async () => ({ pushManager: { getSubscription: () => result } }) })
  const remove = disablePush(memoryStorage())
  const update = updatePushPreferences(defaultPushPreferences, memoryStorage())
  sessionTransport.bind({ sessionContext: 'replacement-context', userId: 'replacement-user' })
  finishLookup(subscription)
  await assert.rejects(remove, SessionEndedError)
  await assert.rejects(update, SessionEndedError)
  assert.equal(browser.calls.includes('save'), false)
})

test('push configuration follows the server contract: available exactly when a key is configured', () => {
  const configured = { available: true, publicKey: 'BKey', reminderSeconds: 900, secureContextRequired: true }
  assert.deepEqual(decodePushConfiguration(configured), configured)
  assert.equal(decodePushConfiguration({ ...configured, available: false, publicKey: null }).available, false)
  for (const invalid of [{ available: false }, { publicKey: null }, { publicKey: '' }, { reminderSeconds: 0 },
    { secureContextRequired: undefined }, { enabled: false, available: undefined }])
    assert.throws(() => decodePushConfiguration({ ...configured, ...invalid }), /configuration is invalid/, JSON.stringify(invalid))
})

test('a turn that ended in the conversation on screen does not toast; a question always does', async () => {
  const { toastRepeatsVisibleChat } = await import('./notifications.ts')
  const view = { chatActive: true, selectedConversationId: 'c1', pageVisible: true }
  for (const kind of ['turn_completed', 'turn_failed', 'turn_cancelled'] as const) {
    assert.equal(toastRepeatsVisibleChat({ kind, conversationId: 'c1' }, view), true, kind)
    assert.equal(toastRepeatsVisibleChat({ kind, conversationId: 'c2' }, view), false)
    assert.equal(toastRepeatsVisibleChat({ kind, conversationId: 'c1' }, { ...view, chatActive: false }), false)
    assert.equal(toastRepeatsVisibleChat({ kind, conversationId: 'c1' }, { ...view, pageVisible: false }), false)
  }
  assert.equal(toastRepeatsVisibleChat({ kind: 'needs_input', conversationId: 'c1' }, view), false)
  assert.equal(toastRepeatsVisibleChat({ kind: 'needs_input_reminder', conversationId: 'c1' }, view), false)
})

test('the reminder delay is stated in the unit that gives it exactly', async () => {
  const { reminderDelayText } = await import('./notifications.ts')
  assert.equal(reminderDelayText(900), '15 minutes')
  assert.equal(reminderDelayText(60), '1 minute')
  assert.equal(reminderDelayText(7200), '2 hours')
  assert.equal(reminderDelayText(90), '90 seconds')
})

test('a test push goes to this browser\'s saved subscription, and without one nothing is requested', async () => {
  const { sendTestPush } = await import('./notifications.ts')
  const id = '11111111-1111-4111-8111-111111111111'
  const requests: string[] = []
  const request = async (path: string, init: RequestInit) => { requests.push(`${init.method} ${path}`) }
  const stored = (value: string | null) => ({ getItem: () => value, setItem: () => undefined, removeItem: () => undefined })
  await sendTestPush(stored(id) as never, request)
  assert.deepEqual(requests, [`POST /api/push/subscriptions/${id}/test`])
  await assert.rejects(sendTestPush(stored(null) as never, request), /no saved notification subscription/)
  await assert.rejects(sendTestPush(stored('not-a-uuid') as never, request), /no saved notification subscription/)
  await assert.rejects(sendTestPush({ getItem: () => { throw new Error('blocked') } } as never, request), /no saved notification subscription/)
  assert.equal(requests.length, 1)
})
