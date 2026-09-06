import assert from 'node:assert/strict'
import test from 'node:test'
import {
  isHarnessNotification,
  isNotificationState,
  notificationText,
  pushSubscriptionPath,
  updatePushPreferences,
  disablePush,
  defaultPushPreferences,
} from './notifications.ts'

const pending = {
  conversationId: 'conversation-a', agentId: 'agent-a', runId: 'run-a',
  executionId: 'execution-a', conversationTitle: 'Deploy', agentName: 'Builder',
  createdAt: '2026-09-04T12:00:00Z', reminderDueAt: '2026-09-04T12:15:00Z',
}

test('attention state validates durable pending question identity and times', () => {
  assert.equal(isNotificationState({ pendingQuestions: [pending] }), true)
  assert.equal(isNotificationState({ pendingQuestions: [{ ...pending, executionId: '' }] }), false)
  assert.equal(isNotificationState({ pendingQuestions: [{ ...pending, reminderDueAt: 'later' }] }), false)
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
