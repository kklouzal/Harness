import assert from 'node:assert/strict'
import test from 'node:test'
import {
  isHarnessNotification,
  isNotificationState,
  notificationText,
  pushSubscriptionPath,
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
