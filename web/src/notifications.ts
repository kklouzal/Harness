import { api, jsonRequest } from './appApi.ts'

export type PendingUserQuestion = {
  conversationId: string
  agentId: string
  runId: string
  executionId: string
  conversationTitle: string
  agentName: string
  createdAt: string
  reminderDueAt: string
}

export type HarnessNotification = {
  id: number
  kind: 'needs_input' | 'needs_input_reminder' | 'turn_completed' | 'turn_failed' | 'turn_cancelled'
  conversationId: string
  agentId: string
  runId: string | null
  questionExecutionId: string | null
  conversationTitle: string
  agentName: string
  createdAt: string
}

export type NotificationState = { pendingQuestions: PendingUserQuestion[] }

export type PushConfiguration = {
  available: boolean
  publicKey: string | null
  reminderSeconds: number
  secureContextRequired: boolean
}

export type PushPreferences = {
  notifyNeedsInput: boolean
  notifyTurnCompleted: boolean
  notifyTurnFailed: boolean
}

export type PushUiState = 'checking' | 'unavailable' | 'disabled' | 'enabled' | 'denied' | 'error'

export const defaultPushPreferences: PushPreferences = {
  notifyNeedsInput: true,
  notifyTurnCompleted: true,
  notifyTurnFailed: true,
}

const subscriptionIdKey = 'harness-push-subscription-id-v1'
const preferencesKey = 'harness-push-preferences-v1'
const canonicalUuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

export const pushSubscriptionPath = (id: string): string | null => canonicalUuid.test(id)
  ? `/api/push/subscriptions/${encodeURIComponent(id)}`
  : null

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value)
const isId = (value: unknown): value is string => typeof value === 'string' && value.length > 0
const isTimestamp = (value: unknown): value is string =>
  typeof value === 'string' && Number.isFinite(Date.parse(value))

export function isNotificationState(value: unknown): value is NotificationState {
  return isRecord(value) && Array.isArray(value.pendingQuestions) &&
    value.pendingQuestions.every((question) => isRecord(question) &&
      isId(question.conversationId) && isId(question.agentId) && isId(question.runId) &&
      isId(question.executionId) && isId(question.conversationTitle) &&
      isId(question.agentName) && isTimestamp(question.createdAt) &&
      isTimestamp(question.reminderDueAt))
}

export function isHarnessNotification(value: unknown): value is HarnessNotification {
  return isRecord(value) && typeof value.id === 'number' && Number.isSafeInteger(value.id) &&
    value.id > 0 && ['needs_input', 'needs_input_reminder', 'turn_completed',
      'turn_failed', 'turn_cancelled'].includes(value.kind as string) &&
    isId(value.conversationId) && isId(value.agentId) &&
    (value.runId === null || isId(value.runId)) &&
    (value.questionExecutionId === null || isId(value.questionExecutionId)) &&
    isId(value.conversationTitle) && isId(value.agentName) && isTimestamp(value.createdAt)
}

export function readPushPreferences(storage: Storage): PushPreferences {
  try {
    const value: unknown = JSON.parse(storage.getItem(preferencesKey) ?? 'null')
    if (isRecord(value) && typeof value.notifyNeedsInput === 'boolean' &&
        typeof value.notifyTurnCompleted === 'boolean' &&
        typeof value.notifyTurnFailed === 'boolean') return value as PushPreferences
  } catch {
    // Fall through to bounded defaults.
  }
  return defaultPushPreferences
}

export function writePushPreferences(storage: Storage, value: PushPreferences) {
  storage.setItem(preferencesKey, JSON.stringify(value))
}

export function notificationText(notification: HarnessNotification) {
  switch (notification.kind) {
    case 'needs_input':
      return { title: `${notification.agentName} needs input`, body: notification.conversationTitle }
    case 'needs_input_reminder':
      return { title: `${notification.agentName} is still waiting`, body: notification.conversationTitle }
    case 'turn_failed':
      return { title: 'Turn failed', body: notification.conversationTitle }
    case 'turn_cancelled':
      return { title: 'Turn cancelled', body: notification.conversationTitle }
    default:
      return { title: 'Turn complete', body: notification.conversationTitle }
  }
}

export async function registerHarnessServiceWorker(): Promise<ServiceWorkerRegistration | null> {
  if (!window.isSecureContext || !('serviceWorker' in navigator)) return null
  return navigator.serviceWorker.register('/service-worker.js', { scope: '/' })
}

function applicationServerKey(value: string): Uint8Array<ArrayBuffer> {
  const normalized = value.replace(/-/g, '+').replace(/_/g, '/')
  const decoded = atob(normalized + '='.repeat((4 - normalized.length % 4) % 4))
  const bytes = new Uint8Array(new ArrayBuffer(decoded.length))
  for (let index = 0; index < decoded.length; index++) bytes[index] = decoded.charCodeAt(index)
  return bytes
}

function subscriptionUsesKey(subscription: PushSubscription, value: string): boolean {
  const actual = subscription.options.applicationServerKey
  if (!actual) return false
  const expected = applicationServerKey(value)
  const bytes = new Uint8Array(actual)
  return bytes.length === expected.length && bytes.every((byte, index) => byte === expected[index])
}

async function removeSavedSubscription(subscription?: PushSubscription | null): Promise<void> {
  const id = localStorage.getItem(subscriptionIdKey)
  if (id) {
    const path = pushSubscriptionPath(id)
    if (path) {
      try {
        await api(path, { method: 'DELETE' })
      } catch {
        // Unsubscribing in the browser invalidates the endpoint even if server cleanup fails.
      }
    }
  }
  if (subscription) await subscription.unsubscribe()
  localStorage.removeItem(subscriptionIdKey)
}

async function saveSubscription(
  subscription: PushSubscription,
  preferences: PushPreferences,
): Promise<string> {
  const serialized = subscription.toJSON()
  if (!serialized.endpoint || !serialized.keys?.p256dh || !serialized.keys.auth)
    throw new Error('The browser returned an incomplete push subscription.')
  const result = await api<{ id: string }>('/api/push/subscriptions', jsonRequest({
    endpoint: serialized.endpoint,
    p256dh: serialized.keys.p256dh,
    auth: serialized.keys.auth,
    ...preferences,
  }))
  if (!isId(result.id) || pushSubscriptionPath(result.id) === null)
    throw new Error('The server returned an invalid push subscription.')
  localStorage.setItem(subscriptionIdKey, result.id)
  writePushPreferences(localStorage, preferences)
  return result.id
}

export async function inspectPushState(
  configuration: PushConfiguration,
  preferences: PushPreferences,
): Promise<PushUiState> {
  if (!configuration.available || !configuration.publicKey || !window.isSecureContext ||
      !('serviceWorker' in navigator) || !('PushManager' in window) || !('Notification' in window))
    return 'unavailable'
  if (Notification.permission === 'denied') {
    const registration = await navigator.serviceWorker.getRegistration('/')
    const subscription = await registration?.pushManager.getSubscription()
    await removeSavedSubscription(subscription)
    return 'denied'
  }
  const registration = await registerHarnessServiceWorker()
  const subscription = await registration?.pushManager.getSubscription()
  if (!subscription) return 'disabled'
  if (!subscriptionUsesKey(subscription, configuration.publicKey)) {
    await removeSavedSubscription(subscription)
    return 'disabled'
  }
  await saveSubscription(subscription, preferences)
  return 'enabled'
}

export async function enablePush(
  configuration: PushConfiguration,
  preferences: PushPreferences,
): Promise<void> {
  if (!configuration.available || !configuration.publicKey || !window.isSecureContext)
    throw new Error('Desktop notifications require the configured HTTPS Harness origin.')
  const permission = await Notification.requestPermission()
  if (permission !== 'granted') throw new Error('Browser notification permission was not granted.')
  const registration = await registerHarnessServiceWorker()
  if (!registration) throw new Error('This browser does not support service-worker notifications.')
  let existing = await registration.pushManager.getSubscription()
  if (existing && !subscriptionUsesKey(existing, configuration.publicKey)) {
    await removeSavedSubscription(existing)
    existing = null
  }
  const subscription = existing ?? await registration.pushManager.subscribe({
    userVisibleOnly: true,
    applicationServerKey: applicationServerKey(configuration.publicKey),
  })
  await saveSubscription(subscription, preferences)
}

export async function updatePushPreferences(preferences: PushPreferences): Promise<void> {
  const registration = await navigator.serviceWorker.getRegistration('/')
  const subscription = await registration?.pushManager.getSubscription()
  if (!subscription) throw new Error('Desktop notifications are not enabled in this browser.')
  await saveSubscription(subscription, preferences)
}

export async function disablePush(): Promise<void> {
  const registration = await navigator.serviceWorker.getRegistration('/')
  const subscription = await registration?.pushManager.getSubscription()
  await removeSavedSubscription(subscription)
}
