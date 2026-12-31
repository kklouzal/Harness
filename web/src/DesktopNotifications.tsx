import { useEffect, useMemo, useRef, useState } from 'react'
import { ApiError, api, failureText } from './appApi.ts'
import { useAccountSession } from './AccountSessionContext.ts'
import { scopedStorage, type ScopedStorage, type StorageScope } from './accountStorage.ts'
import { WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import {
  decodePushConfiguration,
  disablePush,
  enablePush,
  inspectPushState,
  readPushPreferences,
  reminderDelayText,
  sendTestPush,
  reconcilePushSubscription,
  updatePushPreferences,
  writePushPreferences,
  type PushConfiguration,
  type PushPreferences,
  type PushUiState,
} from './notifications.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { rememberFocus } from './focusRestore.ts'
import { sessionTransport } from './sessionTransport.ts'
import { inCompanionWindow } from './companionWindow.ts'

// Where local storage is blocked, choices last for this page.
const pushStorage = (scope: StorageScope): ScopedStorage => scopedStorage(() => window.localStorage, scope)

/** At each sign-in: this browser's subscription is saved for the account, or retired if it is someone else's. */
export async function reconcilePushDelivery(scope: StorageScope): Promise<void> {
  const binding = sessionTransport.current()
  if (!binding || binding.userId !== scope.userId) return
  const configuration = decodePushConfiguration(await api<unknown>('/api/push/configuration', undefined, undefined, binding))
  const storage = pushStorage(scope)
  await reconcilePushSubscription(configuration, readPushPreferences(storage), storage, binding)
}

export function DesktopNotificationsCard() {
  return inCompanionWindow ? <CompanionNotificationsCard /> : <BrowserNotificationsCard />
}

/** The companion shows them itself, for the whole computer, and its window takes no Web Push. */
function CompanionNotificationsCard() {
  return <section aria-labelledby="desktop-notifications-title" className={`${workspaceClasses.surface} desktop-notification-settings`}>
    <WorkspaceSurfaceHeader description="Finished turns, failures and questions." meta="Attention" title="Desktop notifications" titleId="desktop-notifications-title" />
    <div>
      <strong>Shown by Harness Companion</strong>
      <p>Harness Companion shows notifications on this computer, also while this window is closed. Choose which ones in its Settings, from the menu of its tray icon.</p>
    </div>
  </section>
}

function BrowserNotificationsCard() {
  const { session } = useAccountSession()
  const storage = useMemo(() => pushStorage(session.scope), [session.scope])
  const [configuration, setConfiguration] = useState<PushConfiguration | null>(null)
  const [preferences, setPreferences] = useState<PushPreferences>(() => readPushPreferences(storage))
  const [state, setState] = useState<PushUiState>('checking')
  const [attempt, setAttempt] = useState(0)
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState<string | null>(null)
  /** The status is a failed test: an error to read, with notifications still enabled. */
  const [testFailed, setTestFailed] = useState(false)
  // Every action disables its button, and Enable, Disable and an expired test replace the buttons: focus then goes to
  // the button the card offers now.
  const card = useRef<HTMLElement>(null)
  const keepFocus = () => rememberFocus(() => card.current?.querySelector<HTMLElement>('button:not(:disabled)') ?? card.current)

  useEffect(() => {
    const controller = new AbortController()
    const { signal } = controller
    async function inspect() {
      try {
        const decoded = decodePushConfiguration(await api<unknown>('/api/push/configuration', { signal }))
        if (signal.aborted) return
        const inspected = await inspectPushState(decoded, storage)
        if (signal.aborted) return
        setConfiguration(decoded)
        setState(inspected)
      } catch (failure) {
        if (signal.aborted) return
        setState('error')
        setStatus(failureText(failure, 'Desktop notification settings could not be checked.'))
      }
    }
    void inspect()
    return () => controller.abort()
  }, [attempt, storage])

  function retry() {
    setStatus(null)
    setTestFailed(false)
    setState('checking')
    setAttempt(value => value + 1)
  }

  async function enable() {
    if (!configuration || busy) return
    const restoreFocus = keepFocus()
    setBusy(true)
    setStatus(null)
    setTestFailed(false)
    try {
      await enablePush(configuration, preferences, storage)
      setState('enabled')
      setStatus('Desktop notifications enabled for this browser.')
    } catch (error) {
      setState('Notification' in window && Notification.permission === 'denied' ? 'denied' : 'error')
      setStatus(error instanceof Error ? error.message : 'Desktop notifications could not be enabled.')
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }

  async function disable() {
    if (busy) return
    const restoreFocus = keepFocus()
    setBusy(true)
    setStatus(null)
    setTestFailed(false)
    try {
      await disablePush(storage)
      setState('disabled')
      setStatus('Desktop notifications disabled for this browser.')
    } catch (error) {
      setState('error')
      setStatus(error instanceof Error ? error.message : 'Desktop notifications could not be disabled.')
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }

  // A push that reaches the push service may still be hidden by the OS, so the result says what to look for.
  async function test() {
    if (busy) return
    const restoreFocus = keepFocus()
    setBusy(true)
    setStatus(null)
    setTestFailed(false)
    try {
      await sendTestPush(storage, (path, init) => api<unknown>(path, init))
      setStatus('A test notification was sent to this browser. It should appear within a few seconds; if it does not, check this site’s notification permission and the operating system’s notification settings.')
    } catch (error) {
      // The server removed a subscription the push service had forgotten: this browser is no longer enabled. The browser
      // lets go of it too, or Enable would save the same dead endpoint again.
      if (error instanceof ApiError && (error.code === 'subscription_expired' || error.code === 'subscription_not_found')) {
        try { await disablePush(storage) } catch { /* Enable reports what still stands in the way. */ }
        setState('disabled')
      }
      setTestFailed(true)
      setStatus(failureText(error, 'The test notification could not be sent.'))
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }

  async function save(next: PushPreferences) {
    const previous = preferences
    setPreferences(next)
    if (state !== 'enabled') {
      // Kept for when notifications are enabled here.
      try { writePushPreferences(storage, next) } catch { /* Still applies this session. */ }
      return
    }
    const restoreFocus = keepFocus()
    setBusy(true)
    setStatus(null)
    setTestFailed(false)
    try {
      await updatePushPreferences(next, storage)
      setStatus('Notification preferences saved.')
    } catch (error) {
      // The server still sends what it did before.
      setPreferences(previous)
      setState('error')
      setStatus(error instanceof Error ? error.message : 'Notification preferences could not be saved.')
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }

  return <section aria-labelledby="desktop-notifications-title" className={`${workspaceClasses.surface} desktop-notification-settings`} ref={card} tabIndex={-1}>
    <WorkspaceSurfaceHeader description="No provider call is made by reminders." meta="Attention" title="Desktop notifications" titleId="desktop-notifications-title" />
    <div>
      <strong>{state === 'enabled' ? 'Enabled in this browser' : 'Optional browser notifications'}</strong>
      {state === 'checking' && <p role="status">Checking notification settings…</p>}
      <p>Harness always shows in-app attention badges and toasts. Web Push can also notify you when this page is closed; unanswered questions receive one reminder{configuration ? ` after ${reminderDelayText(configuration.reminderSeconds)}` : ''}. A notification only says there is something to review: opening Harness shows what, after you sign in.</p>
      {state === 'unavailable' && <p className="muted">Closed-browser notifications require the configured HTTPS Harness address and a browser with Web Push support.</p>}
      {state === 'denied' && <p className="error">Notifications are blocked in this browser’s site permissions.</p>}
      {status && <p className={state === 'error' || state === 'denied' || testFailed ? 'error' : 'workspace-success'} role="status">{status}</p>}
    </div>
    <fieldset disabled={busy || state !== 'enabled' && state !== 'disabled'}>
      <legend>Notify me when</legend>
      <label><input checked={preferences.notifyNeedsInput} onChange={(event) => void save({ ...preferences, notifyNeedsInput: event.target.checked })} type="checkbox" /> An agent needs input, including the one-time reminder</label>
      <label><input checked={preferences.notifyTurnCompleted} onChange={(event) => void save({ ...preferences, notifyTurnCompleted: event.target.checked })} type="checkbox" /> A turn completes</label>
      <label><input checked={preferences.notifyTurnFailed} onChange={(event) => void save({ ...preferences, notifyTurnFailed: event.target.checked })} type="checkbox" /> A turn fails or is cancelled</label>
    </fieldset>
    {state === 'enabled'
      ? <div className="form-actions">
        <button className="secondary-button" disabled={busy} onClick={() => void test()} type="button">Send test notification</button>
        <button disabled={busy} onClick={() => void disable()} type="button">{busy ? 'Working…' : 'Disable desktop notifications'}</button>
      </div>
      : state === 'disabled'
        ? <button className="primary-button" disabled={busy} onClick={() => void enable()} type="button">{busy ? 'Enabling…' : 'Enable desktop notifications'}</button>
        : <button className="secondary-button" disabled={busy || state === 'checking'} onClick={retry} type="button">Check notification settings again</button>}
  </section>
}
