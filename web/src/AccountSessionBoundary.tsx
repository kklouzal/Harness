import { useEffect, useMemo, useState, useSyncExternalStore, type FormEvent } from 'react'
import { App } from './App'
import { AccountSessionContext } from './AccountSessionContext.ts'
import { reportInteractiveActivity } from './accountSessionBrowser.ts'
import { sessionKey, type AccountSession, type AccountSessionController } from './accountSession.ts'
import { api, failureText, jsonRequest } from './appApi.ts'
import { Dialog } from './AppPrimitives.tsx'
import { AuthScreenFrame, CapabilityScreen, LoginScreen } from './AuthScreens.tsx'

/**
 * Owns everything private on the page. It renders no application until the server names a session, and keys the
 * application by that session's identity, so a different user or context is a new mount rather than a cleanup.
 */
export function AccountSessionBoundary({ controller }: { controller: AccountSessionController }) {
  const { view, capability, reauthentication } = useSyncExternalStore(controller.subscribe, controller.getSnapshot)
  if (view.phase === 'loading') {
    return <AuthScreenFrame title="Harness"><p className="muted" role="status">Checking your session…</p></AuthScreenFrame>
  }
  if (view.phase === 'failed') {
    return <AuthScreenFrame title="Harness">
      <p className="error" role="alert">{view.message}</p>
      <div className="form-actions"><button onClick={() => void controller.revalidate()} type="button">Try again</button></div>
    </AuthScreenFrame>
  }
  if (capability) return <CapabilityScreen controller={controller} link={capability} />
  if (view.phase === 'signed-out') return <LoginScreen controller={controller} emailRecovery={view.emailRecovery} notice={view.notice} />
  return <div className="account-session" hidden={view.suspended}>
    <SignedInApplication controller={controller} key={sessionKey(view.session)} session={view.session} suspended={view.suspended} />
    {reauthentication && !view.suspended && <ReauthenticationDialog close={() => controller.dismissReauthentication()} username={view.session.user.username} />}
  </div>
}

function SignedInApplication({ session, controller, suspended }: { session: AccountSession; controller: AccountSessionController; suspended: boolean }) {
  const value = useMemo(() => ({ session, controller }), [session, controller])
  useEffect(() => suspended ? undefined : reportInteractiveActivity(), [suspended])
  return <AccountSessionContext.Provider value={value}><App session={session} /></AccountSessionContext.Provider>
}

/** A sensitive action was refused for lack of a recent password check. It is never replayed: the person repeats it. */
function ReauthenticationDialog({ close, username }: { close: () => void; username: string }) {
  const [password, setPassword] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [confirmed, setConfirmed] = useState(false)
  async function submit(event: FormEvent) {
    event.preventDefault()
    setBusy(true)
    setError(null)
    try {
      await api<void>('/api/auth/reauthenticate', jsonRequest({ password }))
      setPassword('')
      setConfirmed(true)
    } catch (failure) {
      setError(failureText(failure, 'Your password could not be confirmed.'))
    } finally {
      setBusy(false)
    }
  }
  return <Dialog busy={busy} onClose={close} size="small" title="Confirm your password"
    description={confirmed ? undefined : 'This action changes something sensitive, so it needs your password from the last five minutes.'}>
    {confirmed
      ? <>
        <p className="workspace-success" role="status">Password confirmed. Close this and repeat your action.</p>
        <div className="form-actions"><button data-autofocus onClick={close} type="button">Close</button></div>
      </>
      : <form onSubmit={(event) => void submit(event)}>
        <input autoComplete="username" hidden readOnly type="text" value={username} />
        <label>Password
          <input autoComplete="current-password" data-autofocus disabled={busy} onChange={(event) => setPassword(event.target.value)} required type="password" value={password} />
        </label>
        {error && <p className="error" role="alert">{error}</p>}
        <div className="form-actions"><button disabled={busy || password.length === 0} type="submit">{busy ? 'Confirming…' : 'Confirm'}</button></div>
      </form>}
  </Dialog>
}
