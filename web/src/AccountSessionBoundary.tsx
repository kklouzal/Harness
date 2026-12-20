import { useEffect, useMemo, useState, useSyncExternalStore, type FormEvent } from 'react'
import { App } from './App'
import { AccountSessionContext } from './AccountSessionContext.ts'
import { reportInteractiveActivity } from './accountSessionBrowser.ts'
import { sessionKey, type AccountSession, type AccountSessionController } from './accountSession.ts'
import { api, failureText, jsonRequest } from './appApi.ts'
import { Dialog } from './AppPrimitives.tsx'
import { AuthScreenFrame, CapabilityScreen, LoginScreen } from './AuthScreens.tsx'
import { rememberFocus } from './focusRestore.ts'

/**
 * Owns everything private on the page. It renders no application until the server names a session, and keys the
 * application by that session's identity, so a different user or context is a new mount rather than a cleanup.
 */
export function AccountSessionBoundary({ controller }: { controller: AccountSessionController }) {
  const { view, capability, capabilityRevision, reauthentication, suggestedUsername } = useSyncExternalStore(controller.subscribe, controller.getSnapshot)
  if (view.phase === 'loading') {
    return <AuthScreenFrame title="Harness"><p className="muted" role="status">Checking your session…</p></AuthScreenFrame>
  }
  if (view.phase === 'failed') {
    return <AuthScreenFrame title="Harness">
      <p className="error" role="alert">{view.message}</p>
      <div className="form-actions"><button onClick={() => void controller.revalidate()} type="button">Try again</button></div>
    </AuthScreenFrame>
  }
  if (capability) return <CapabilityScreen controller={controller} key={capabilityRevision} link={capability} />
  if (view.phase === 'signed-out') return <LoginScreen controller={controller} emailRecovery={view.emailRecovery} notice={view.notice} setupRequired={view.setupRequired === true} username={suggestedUsername} />
  return <div className="account-session" hidden={view.suspended}>
    <SignedInApplication controller={controller} key={sessionKey(view.session)} session={view.session} suspended={view.suspended} />
    {reauthentication && !view.suspended && <ReauthenticationDialog cancel={() => controller.dismissReauthentication()} confirmed={() => controller.completeReauthentication()} username={view.session.user.username} />}
  </div>
}

function SignedInApplication({ session, controller, suspended }: { session: AccountSession; controller: AccountSessionController; suspended: boolean }) {
  const value = useMemo(() => ({ session, controller }), [session, controller])
  useEffect(() => suspended ? undefined : reportInteractiveActivity(), [suspended])
  return <AccountSessionContext.Provider value={value}><App session={session} /></AccountSessionContext.Provider>
}

/**
 * A sensitive action needs a password confirmed in the last five minutes. Confirm checks it and the action runs, since the
 * server refused it before it did anything; Cancel leaves it undone.
 */
function ReauthenticationDialog({ cancel, confirmed, username }: { cancel: () => void; confirmed: () => void; username: string }) {
  const [password, setPassword] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  async function submit(event: FormEvent) {
    event.preventDefault()
    // A refused password leaves the dialog open: the cursor goes back into the field instead of nowhere.
    const restoreFocus = rememberFocus()
    setBusy(true)
    setError(null)
    try {
      await api<void>('/api/auth/reauthenticate', jsonRequest({ password }))
      setPassword('')
      confirmed()
    } catch (failure) {
      setError(failureText(failure, 'Your password could not be confirmed.'))
      setBusy(false)
      restoreFocus()
    }
  }
  return <Dialog busy={busy} onClose={cancel} size="small" title="Confirm your password"
    description="This action changes something sensitive. Enter your password to continue.">
    <form onSubmit={(event) => void submit(event)}>
      <input autoComplete="username" hidden readOnly type="text" value={username} />
      <label>Password
        <input autoComplete="current-password" data-autofocus disabled={busy} onChange={(event) => setPassword(event.target.value)} required type="password" value={password} />
      </label>
      {error && <p className="error" role="alert">{error}</p>}
      <div className="form-actions">
        <button disabled={busy || password.length === 0} type="submit">{busy ? 'Confirming…' : 'Confirm'}</button>
        <button className="secondary-button" disabled={busy} onClick={cancel} type="button">Cancel</button>
      </div>
    </form>
  </Dialog>
}
