import { isRecord } from './jsonValues.ts'
import { api, jsonRequest } from './appApi.ts'
import type { ScopedStorage } from './accountStorage.ts'
import { SessionEndedError, sessionTransport, type SessionBinding } from './sessionTransport.ts'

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
  /** Set when the question is a device confirmation waiting for approval (docs/design/device-protections.md). */
  deviceConfirmationId?: string | null
  /** About the agent's heartbeat: a report, or (turn_failed) that failures switched it off. */
  heartbeat?: boolean
}

/** A conversation whose device calls wait for the owner's confirmation (docs/design/device-protections.md). */
export type DeviceConfirmationAttention = {
  conversationId: string
  agentId: string
  conversationTitle: string
  agentName: string
  /** Its pending confirmations: at most eight. */
  count: number
  /** The oldest one's creation and expiry. */
  createdAt: string
  expiresAt: string
}

/** A failed explicit memory request (remember, revise or forget) that a requeue in Memory status would schedule. */
export type MemoryRequestAttention = {
  id: string
  agentId: string
  agentName: string
  action: 'remember' | 'revise' | 'forget'
  /** The request's first characters; `truncated` when there is more. */
  snippet: string
  truncated: boolean
  failedAt: string
}

/**
 * One bounded attention read (`GET /api/notifications/state/v2`, docs/api.md): at most
 * `attentionPageSize` questions, the exact owner total, keyset cursors, the conversations of every agent with a
 * pending question (`pendingConversationIds`: the newest questions' first, bounded by the server) and the selected
 * conversation's questions, oldest first. One question is one ask_user call, and a conversation can have several open.
 * A `null` selected means that none was requested; a non-null selected without questions is authoritative absence.
 * `deviceConfirmations` is the exact total of pending device confirmations and the conversations
 * holding them, oldest first, at most `attentionPageSize`. `memoryRequests` is the exact total of failed explicit memory
 * requests across the owner's agents and the newest of them, at most `attentionPageSize`.
 */
export type AttentionPage = {
  totalCount: number
  pendingQuestions: PendingUserQuestion[]
  previousCursor: string | null
  nextCursor: string | null
  pendingConversationIds: string[]
  selected: { conversationId: string, pendingQuestions: PendingUserQuestion[] } | null
  deviceConfirmations: { totalCount: number, conversations: DeviceConfirmationAttention[] }
  memoryRequests: { totalCount: number, requests: MemoryRequestAttention[] }
}

export type AttentionRequest = { cursor: string | null, conversationId: string | null }

const attentionPageSize = 50
const maxPendingConversations = 1_000
const attentionProtocol = 'attention-pages-v1'
const attentionCursorShape = /^[ab](0|-?[1-9][0-9]{0,18})\.[0-9a-f]{32}$/

export function attentionPagePath(request: AttentionRequest): string {
  const query = new URLSearchParams()
  if (request.cursor !== null) query.set('cursor', request.cursor)
  if (request.conversationId !== null) query.set('conversationId', request.conversationId)
  const text = query.toString()
  return `/api/notifications/state/v2${text ? `?${text}` : ''}`
}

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

const isId = (value: unknown): value is string => typeof value === 'string' && value.length > 0
const isTimestamp = (value: unknown): value is string =>
  typeof value === 'string' && Number.isFinite(Date.parse(value))

function isPendingQuestion(question: unknown): question is PendingUserQuestion {
  return isRecord(question) &&
    isId(question.conversationId) && isId(question.agentId) && isId(question.runId) &&
    isId(question.executionId) && isId(question.conversationTitle) &&
    isId(question.agentName) && isTimestamp(question.createdAt) &&
    isTimestamp(question.reminderDueAt)
}

const distinctQuestions = (questions: readonly PendingUserQuestion[]): boolean =>
  new Set(questions.map((question) => question.executionId)).size === questions.length

/** The questions' conversations in their order, each once, with how many of the questions are its own. */
export function questionConversations(questions: readonly PendingUserQuestion[]): { question: PendingUserQuestion, count: number }[] {
  const rows = new Map<string, { question: PendingUserQuestion, count: number }>()
  for (const question of questions) {
    const row = rows.get(question.conversationId)
    if (row) row.count += 1
    else rows.set(question.conversationId, { question, count: 1 })
  }
  return [...rows.values()]
}

/** The server's bound on pending device confirmations per conversation. */
const maxConfirmationsPerConversation = 8
const isCount = (value: unknown, minimum: number, maximum = Number.MAX_SAFE_INTEGER): value is number =>
  typeof value === 'number' && Number.isSafeInteger(value) && value >= minimum && value <= maximum

function isDeviceConfirmationAttention(value: unknown): value is DeviceConfirmationAttention {
  return isRecord(value) && isId(value.conversationId) && isId(value.agentId) && isId(value.conversationTitle) &&
    isId(value.agentName) && isCount(value.count, 1, maxConfirmationsPerConversation) &&
    isTimestamp(value.createdAt) && isTimestamp(value.expiresAt)
}

/** The page's device confirmations, exactly: each conversation once, and no more listed than the total. */
function decodeDeviceConfirmations(value: unknown): AttentionPage['deviceConfirmations'] | null {
  if (!isRecord(value) || !isCount(value.totalCount, 0) || !Array.isArray(value.conversations) ||
      value.conversations.length > attentionPageSize || !value.conversations.every(isDeviceConfirmationAttention)) return null
  const conversations = value.conversations.map(({ conversationId, agentId, conversationTitle, agentName, count, createdAt, expiresAt }) =>
    ({ conversationId, agentId, conversationTitle, agentName, count, createdAt, expiresAt }))
  if (new Set(conversations.map((item) => item.conversationId)).size !== conversations.length ||
      conversations.reduce((sum, item) => sum + item.count, 0) > value.totalCount) return null
  return { totalCount: value.totalCount, conversations }
}

function isMemoryRequestAttention(value: unknown): value is MemoryRequestAttention {
  return isRecord(value) && isId(value.id) && isId(value.agentId) && isId(value.agentName) &&
    ['remember', 'revise', 'forget'].includes(value.action as string) && isId(value.snippet) &&
    typeof value.truncated === 'boolean' && isTimestamp(value.failedAt)
}

/** The page's failed memory requests, exactly: each once, and no more listed than the total. */
function decodeMemoryRequests(value: unknown): AttentionPage['memoryRequests'] | null {
  if (!isRecord(value) || !isCount(value.totalCount, 0) || !Array.isArray(value.requests) ||
      value.requests.length > attentionPageSize || value.requests.length > value.totalCount ||
      !value.requests.every(isMemoryRequestAttention)) return null
  const requests = value.requests.map(({ id, agentId, agentName, action, snippet, truncated, failedAt }) =>
    ({ id, agentId, agentName, action, snippet, truncated, failedAt }))
  if (new Set(requests.map((item) => item.id)).size !== requests.length) return null
  return { totalCount: value.totalCount, requests }
}

const isCursor = (value: unknown): value is string | null =>
  value === null || (typeof value === 'string' && attentionCursorShape.test(value))

/**
 * Strictly decodes the bounded page answering `request`; anything else (an older server's
 * shape, a mismatched selection, more rows than one page) is null, never partial state.
 */
export function decodeAttentionPage(value: unknown, request: AttentionRequest): AttentionPage | null {
  if (!isRecord(value) || value.protocol !== attentionProtocol) return null
  const { totalCount, pendingQuestions, previousCursor, nextCursor, pendingConversationIds, selected } = value
  const deviceConfirmations = decodeDeviceConfirmations(value.deviceConfirmations)
  if (deviceConfirmations === null) return null
  const memoryRequests = decodeMemoryRequests(value.memoryRequests)
  if (memoryRequests === null) return null
  if (typeof totalCount !== 'number' || !Number.isSafeInteger(totalCount) || totalCount < 0) return null
  if (!Array.isArray(pendingQuestions) || pendingQuestions.length > attentionPageSize ||
      pendingQuestions.length > totalCount || !pendingQuestions.every(isPendingQuestion)) return null
  if (!distinctQuestions(pendingQuestions)) return null
  if (!isCursor(previousCursor) || !isCursor(nextCursor)) return null
  if (!Array.isArray(pendingConversationIds) || pendingConversationIds.length > maxPendingConversations ||
      !pendingConversationIds.every(isId)) return null
  let decodedSelected: AttentionPage['selected'] = null
  if (request.conversationId === null ? selected !== null : !isRecord(selected) ||
      selected.conversationId !== request.conversationId ||
      !Array.isArray(selected.pendingQuestions) || !selected.pendingQuestions.every(isPendingQuestion) ||
      !distinctQuestions(selected.pendingQuestions) ||
      selected.pendingQuestions.some((question) => question.conversationId !== request.conversationId)) return null
  if (isRecord(selected))
    decodedSelected = { conversationId: request.conversationId!, pendingQuestions: selected.pendingQuestions as PendingUserQuestion[] }
  return { totalCount, pendingQuestions, previousCursor, nextCursor, pendingConversationIds, selected: decodedSelected, deviceConfirmations,
    memoryRequests }
}

/**
 * What needs the owner across Harness (the badge and the tab title): the questions that wait for an answer, the device
 * calls that wait for an approval and the failed memory requests, counted together, and a label naming each.
 */
export function attentionSummary(page: Pick<AttentionPage, 'totalCount' | 'deviceConfirmations' | 'memoryRequests'> | null): { count: number, label: string } {
  const questions = page?.totalCount ?? 0
  const approvals = page?.deviceConfirmations.totalCount ?? 0
  const memory = page?.memoryRequests.totalCount ?? 0
  const parts = [
    ...questions > 0 ? [`${questions} ${questions === 1 ? 'question needs' : 'questions need'} an answer`] : [],
    ...approvals > 0 ? [`${approvals} device ${approvals === 1 ? 'action needs' : 'actions need'} approval`] : [],
    ...memory > 0 ? [`${memory} memory ${memory === 1 ? 'request' : 'requests'} failed`] : [],
  ]
  return { count: questions + approvals + memory, label: parts.join(', ') }
}

/** A failed memory request's row: what failed, and the next step. */
export function memoryRequestAttentionText(request: MemoryRequestAttention): { title: string, next: string } {
  return {
    title: `A memory request failed: ${request.snippet}${request.truncated ? '…' : ''}`,
    next: request.action === 'remember'
      ? 'Requeue or review it in Memory status; it stays searchable meanwhile.'
      : `Requeue or review it in Memory status; the ${request.action === 'revise' ? 'correction' : 'removal'} has not been made.`,
  }
}

/** The constant `attention-invalidated` event of `/api/notifications/events/v2`. */
export function isAttentionInvalidation(data: unknown): boolean {
  if (typeof data !== 'string' || data.length > 64) return false
  try {
    const value: unknown = JSON.parse(data)
    return isRecord(value) && Object.keys(value).length === 1 && value.protocol === attentionProtocol
  } catch { return false }
}

export function isHarnessNotification(value: unknown): value is HarnessNotification {
  return isRecord(value) && typeof value.id === 'number' && Number.isSafeInteger(value.id) &&
    value.id > 0 && ['needs_input', 'needs_input_reminder', 'turn_completed',
      'turn_failed', 'turn_cancelled'].includes(value.kind as string) &&
    isId(value.conversationId) && isId(value.agentId) &&
    (value.runId === null || isId(value.runId)) &&
    (value.questionExecutionId === null || isId(value.questionExecutionId)) &&
    isId(value.conversationTitle) && isId(value.agentName) && isTimestamp(value.createdAt) &&
    (value.deviceConfirmationId === undefined || value.deviceConfirmationId === null || isId(value.deviceConfirmationId)) &&
    (value.heartbeat === undefined || typeof value.heartbeat === 'boolean')
}

export function readPushPreferences(storage: Pick<ScopedStorage, 'getItem'>): PushPreferences {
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

export function writePushPreferences(storage: Pick<ScopedStorage, 'setItem'>, value: PushPreferences) {
  storage.setItem(preferencesKey, JSON.stringify(value))
}

export function notificationText(notification: HarnessNotification) {
  if (notification.heartbeat && notification.kind === 'turn_completed')
    return { title: `Heartbeat report from ${notification.agentName}`, body: 'Open Run history to read it.' }
  if (notification.heartbeat && notification.kind === 'turn_failed')
    return { title: `${notification.agentName}’s heartbeat was switched off`, body: 'It failed five times in a row.' }
  switch (notification.kind) {
    case 'needs_input':
      return {
        title: `${notification.agentName} ${notification.deviceConfirmationId ? 'needs approval' : 'needs input'}`,
        body: notification.conversationTitle,
      }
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

async function registerHarnessServiceWorker(): Promise<ServiceWorkerRegistration | null> {
  if (!window.isSecureContext || !('serviceWorker' in navigator)) return null
  const registration = await navigator.serviceWorker.register('/service-worker.js', { scope: '/' })
  await waitForActiveWorker(registration)
  return registration
}

export async function waitForActiveWorker(
  registration: ServiceWorkerRegistration,
  timeoutMilliseconds = 15_000,
): Promise<void> {
  if (registration.active && registration.active.state !== 'redundant') return
  await new Promise<void>((resolve, reject) => {
    const observed = new Set<ServiceWorker>()
    let settled = false
    const finish = (error?: Error) => {
      if (settled) return
      settled = true
      clearTimeout(timeout)
      registration.removeEventListener('updatefound', inspect)
      for (const worker of observed) worker.removeEventListener('statechange', inspect)
      if (error) reject(error)
      else resolve()
    }
    const inspect = () => {
      if (registration.active && registration.active.state !== 'redundant') {
        finish()
        return
      }
      const candidates = [registration.installing, registration.waiting].filter(
        (worker): worker is ServiceWorker => worker !== null,
      )
      for (const worker of candidates) if (!observed.has(worker)) {
        observed.add(worker)
        worker.addEventListener('statechange', inspect)
      }
      if (observed.size > 0 && [...observed].every((worker) => worker.state === 'redundant') &&
          candidates.every((worker) => worker.state === 'redundant'))
        finish(new Error('The notification service worker failed to activate. Reload and try again.'))
    }
    const timeout = setTimeout(() => finish(new Error(
      'The notification service worker did not become active. Reload and try again.',
    )), timeoutMilliseconds)
    registration.addEventListener('updatefound', inspect)
    inspect()
  })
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

function requirePushSession(binding = sessionTransport.current()): SessionBinding {
  if (!binding || binding !== sessionTransport.current()) throw new SessionEndedError()
  return binding
}

/** Unsubscribes the browser, then removes the server's association while this session can still reach it. */
async function removeSavedSubscription(subscription: PushSubscription | null | undefined, storage: ScopedStorage, binding: SessionBinding): Promise<void> {
  requirePushSession(binding)
  let id: string | null = null
  try { id = storage.getItem(subscriptionIdKey) } catch { /* The cache is optional. */ }
  // Invalidate the browser endpoint first. Neither blocked storage nor a failed
  // server cleanup may prevent the user's unsubscribe operation.
  if (subscription) await subscription.unsubscribe()
  try { storage.removeItem(subscriptionIdKey) } catch { /* Best-effort local cache cleanup. */ }
  const path = id ? pushSubscriptionPath(id) : null
  if (path) {
    const deadline = new AbortController()
    const timeout = setTimeout(() => deadline.abort(), 5_000)
    try { await api(path, { method: 'DELETE', signal: deadline.signal }, undefined, binding) }
    catch { /* The invalidated endpoint cannot deliver even if server cleanup fails. */ }
    finally { clearTimeout(timeout) }
  }
}

async function saveSubscription(
  subscription: PushSubscription,
  preferences: PushPreferences,
  storage: ScopedStorage,
  binding: SessionBinding,
): Promise<string> {
  const serialized = subscription.toJSON()
  if (!serialized.endpoint || !serialized.keys?.p256dh || !serialized.keys.auth)
    throw new Error('The browser returned an incomplete push subscription.')
  const result = await api<{ id: string }>('/api/push/subscriptions', jsonRequest({
    endpoint: serialized.endpoint,
    p256dh: serialized.keys.p256dh,
    auth: serialized.keys.auth,
    ...preferences,
  }), undefined, binding)
  requirePushSession(binding)
  if (!isId(result.id) || pushSubscriptionPath(result.id) === null)
    throw new Error('The server returned an invalid push subscription.')
  try {
    storage.setItem(subscriptionIdKey, result.id)
    writePushPreferences(storage, preferences)
  } catch {
    // The browser and server subscription succeeded; optional storage is not
    // grounds to report that notifications were never enabled.
  }
  return result.id
}

/**
 * This browser's delivery state for the signed-in account. A subscription this account did not record belongs to
 * whoever enabled it here before, so it is retired rather than adopted (spec 17.3); `subscription` is set only when the
 * account keeps it.
 */
async function classifyPushState(
  configuration: PushConfiguration,
  storage: ScopedStorage,
  binding: SessionBinding,
): Promise<{ state: PushUiState; subscription: PushSubscription | null }> {
  if (!configuration.available || !configuration.publicKey || !window.isSecureContext ||
      !('serviceWorker' in navigator) || !('PushManager' in window) || !('Notification' in window))
    return { state: 'unavailable', subscription: null }
  if (Notification.permission === 'denied') {
    const registration = await navigator.serviceWorker.getRegistration('/')
    const subscription = await registration?.pushManager.getSubscription()
    await removeSavedSubscription(subscription, storage, binding)
    return { state: 'denied', subscription: null }
  }
  const registration = await registerHarnessServiceWorker()
  const subscription = await registration?.pushManager.getSubscription()
  if (!subscription) return { state: 'disabled', subscription: null }
  let recorded: string | null = null
  try { recorded = storage.getItem(subscriptionIdKey) } catch { /* Unknowable, so not this account's. */ }
  if (recorded === null || !subscriptionUsesKey(subscription, configuration.publicKey)) {
    await removeSavedSubscription(subscription, storage, binding)
    return { state: 'disabled', subscription: null }
  }
  return { state: 'enabled', subscription }
}

/** What the Notifications panel shows. It saves nothing: the sign-in reconciliation already did. */
export async function inspectPushState(configuration: PushConfiguration, storage: ScopedStorage): Promise<PushUiState> {
  return (await classifyPushState(configuration, storage, requirePushSession())).state
}

/**
 * Once per signed-in page: the subscription this account keeps is saved again, which records an endpoint the worker
 * renewed (MW7) and returns the endpoint's delivery claim to this account; any other subscription is retired.
 */
export async function reconcilePushSubscription(
  configuration: PushConfiguration,
  preferences: PushPreferences,
  storage: ScopedStorage,
  binding = requirePushSession(),
): Promise<PushUiState> {
  const { state, subscription } = await classifyPushState(configuration, storage, binding)
  if (subscription) await saveSubscription(subscription, preferences, storage, binding)
  return state
}

export async function enablePush(
  configuration: PushConfiguration,
  preferences: PushPreferences,
  storage: ScopedStorage,
): Promise<void> {
  const binding = requirePushSession()
  if (!configuration.available || !configuration.publicKey || !window.isSecureContext)
    throw new Error('Desktop notifications require the configured HTTPS Harness origin.')
  if (!('Notification' in window) || !('PushManager' in window) || !('serviceWorker' in navigator))
    throw new Error('This browser does not support desktop push notifications.')
  // Keep a new permission request on the original click stack, before any I/O.
  const permission = Notification.permission === 'default'
    ? await Notification.requestPermission() : Notification.permission
  if (permission === 'denied')
    throw new Error('Notifications are blocked for this site. Allow them in the browser’s site permissions, then reload.')
  if (permission !== 'granted')
    throw new Error('The browser did not grant notification permission. Check its address-bar permission indicator; the request may have been dismissed or suppressed.')
  const registration = await pushSetupStep('Service-worker registration', registerHarnessServiceWorker)
  if (!registration) throw new Error('This browser does not support service-worker notifications.')
  let existing = await pushSetupStep('Existing push subscription lookup',
    () => registration.pushManager.getSubscription())
  if (existing && !subscriptionUsesKey(existing, configuration.publicKey)) {
    await pushSetupStep('Outdated push subscription removal', () => removeSavedSubscription(existing, storage, binding))
    existing = null
  }
  const key = applicationServerKey(configuration.publicKey)
  requirePushSession(binding)
  const subscription = existing ?? await pushSetupStep('Push subscription', () => registration.pushManager.subscribe({
    userVisibleOnly: true,
    applicationServerKey: key,
  }))
  await pushSetupStep('Saving the push subscription in Harness', () => saveSubscription(subscription, preferences, storage, binding))
}

async function pushSetupStep<T>(stage: string, operation: () => Promise<T>): Promise<T> {
  try {
    return await operation()
  } catch (error) {
    const detail = error instanceof Error ? `${error.name}: ${error.message}`.slice(0, 300) : 'Unknown error'
    const guidance = stage === 'Push subscription' && error instanceof Error &&
      error.name === 'NotAllowedError' && Notification.permission === 'granted'
      ? ' Website permission is granted, but the browser rejected push registration. Check operating-system notification settings for the browser and managed browser policies. No push subscription was saved in Harness.'
      : ''
    throw new Error(`${stage} failed (${detail}).${guidance}`, { cause: error })
  }
}

export async function updatePushPreferences(preferences: PushPreferences, storage: ScopedStorage): Promise<void> {
  const binding = requirePushSession()
  const registration = await navigator.serviceWorker.getRegistration('/')
  const subscription = await registration?.pushManager.getSubscription()
  if (!subscription) throw new Error('Desktop notifications are not enabled in this browser.')
  await saveSubscription(subscription, preferences, storage, binding)
}

export async function disablePush(storage: ScopedStorage): Promise<void> {
  const binding = requirePushSession()
  const registration = await navigator.serviceWorker.getRegistration('/')
  const subscription = await registration?.pushManager.getSubscription()
  await removeSavedSubscription(subscription, storage, binding)
}

/**
 * Asks the server for one test push to this browser's saved subscription. Resolves once the browser's push service
 * accepted it; whether the OS then shows it is for the person to see. Without a saved subscription there is nothing to test.
 */
export async function sendTestPush(storage: ScopedStorage, request: (path: string, init: RequestInit) => Promise<unknown>): Promise<void> {
  let id: string | null = null
  try { id = storage.getItem(subscriptionIdKey) } catch { /* Read as none saved. */ }
  const path = id ? pushSubscriptionPath(id) : null
  if (!path) throw new Error('This browser has no saved notification subscription. Disable and enable desktop notifications again.')
  await request(`${path}/test`, { method: 'POST' })
}

/** At logout: this account stops receiving delivery in this browser. */
export async function retirePushDelivery(storage: ScopedStorage): Promise<void> {
  if (!('serviceWorker' in navigator)) return
  await disablePush(storage)
}

/** Closes what this application has showing in the OS, where the browser supports listing them. */
export async function closeOutstandingNotifications(): Promise<void> {
  if (!('serviceWorker' in navigator)) return
  const registration = await navigator.serviceWorker.getRegistration('/')
  for (const notification of await registration?.getNotifications() ?? []) notification.close()
}

/** GET /api/push/configuration: whether Web Push is configured, its VAPID
 * public key (absent when unconfigured) and the reminder delay. */
export function decodePushConfiguration(value: unknown): PushConfiguration {
  if (!isRecord(value) || typeof value.available !== 'boolean'
      || !(value.publicKey === null || typeof value.publicKey === 'string' && value.publicKey.length > 0)
      || value.available !== (value.publicKey !== null)
      || typeof value.reminderSeconds !== 'number' || !Number.isSafeInteger(value.reminderSeconds) || value.reminderSeconds <= 0
      || typeof value.secureContextRequired !== 'boolean')
    throw new Error('Desktop notification configuration is invalid.')
  return { available: value.available, publicKey: value.publicKey, reminderSeconds: value.reminderSeconds,
    secureContextRequired: value.secureContextRequired }
}

/**
 * Whether an in-page toast would only repeat what the user is looking at: a turn that ended in the conversation shown
 * in Chat while the page is visible (its transcript and status line already say so, and a cancellation there is the
 * user's own Stop). A question or approval still toasts: it may sit above the scrolled position.
 */
export function toastRepeatsVisibleChat(notification: Pick<HarnessNotification, 'kind' | 'conversationId'>,
  view: { chatActive: boolean; selectedConversationId: string | null; pageVisible: boolean }): boolean {
  return notification.kind.startsWith('turn_') && view.chatActive && view.pageVisible
    && notification.conversationId === view.selectedConversationId
}

/** The reminder delay the server reports, in the largest unit that states it exactly. */
export const reminderDelayText = (seconds: number): string => {
  const [count, unit] = seconds % 3600 === 0 ? [seconds / 3600, 'hour'] : seconds % 60 === 0 ? [seconds / 60, 'minute'] : [seconds, 'second']
  return `${count} ${unit}${count === 1 ? '' : 's'}`
}
