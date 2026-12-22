import { useEffect, useId, useRef, useState, type ChangeEventHandler, type FormEvent, type ReactNode } from 'react'
import type { AccountSessionController } from './accountSession.ts'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import type { CapabilityLink } from './capabilityFragment.ts'
import { BrandMark } from './icons.tsx'
import { isRecord } from './jsonValues.ts'
import { rememberFocus } from './focusRestore.ts'

export const PASSWORD_HINT = 'Use at least 15 characters. A long phrase works well.'

/**
 * The one part of the server's password rule a page can check by itself (HarnessPasswordValidator counts Unicode scalar
 * values, as this does): the message the server would give, or null. The common-password list stays the server's.
 */
export const passwordLengthProblem = (password: string): string | null =>
  [...password].length < 15 ? 'Use at least 15 characters.' : [...password].length > 128 ? 'Use at most 128 characters.' : null

export function AuthScreenFrame({ title, children }: { title: string; children: ReactNode }) {
  return <main className="auth-screen">
    <section aria-labelledby="auth-title" className="workspace-surface auth-card">
      <div className="auth-brand"><BrandMark /><span>Harness</span></div>
      <h1 id="auth-title">{title}</h1>
      {children}
    </section>
  </main>
}

/** `username` starts the form with the account a just-redeemed link named. */
export function LoginScreen({ controller, emailRecovery, notice, username = null, setupRequired = false }: {
  controller: AccountSessionController; emailRecovery: boolean; notice: string | null; username?: string | null
  /** No account exists yet: the page says how the first one is made instead of offering a sign-in nobody can pass. */
  setupRequired?: boolean
}) {
  const [mode, setMode] = useState<'login' | 'forgot'>('login')
  // What was typed survives a look at Forgot password? and goes with it, so nobody types the name twice.
  const [typed, setTyped] = useState(username ?? '')
  if (setupRequired) return <InitialSetup controller={controller} notice={notice} />
  return mode === 'login'
    ? <LoginForm controller={controller} forgot={emailRecovery ? () => setMode('forgot') : null} notice={notice} setUsername={setTyped} username={typed} />
    : <ForgotPasswordForm back={() => setMode('login')} setUsername={setTyped} username={typed} />
}

function InitialSetup({ controller, notice }: { controller: AccountSessionController; notice: string | null }) {
  const [checking, setChecking] = useState(false)
  const [checked, setChecked] = useState(false)
  async function check() {
    const restoreFocus = rememberFocus()
    setChecking(true)
    try {
      await controller.revalidate()
      setChecked(true)
    } finally {
      setChecking(false)
      restoreFocus()
    }
  }
  return <AuthScreenFrame title="Set up Harness">
    {notice && <p className="storage-warning" role="status">{notice}</p>}
    {checked && !checking && <p className="muted" role="status">Still waiting for the first account.</p>}
    <p>This Harness has no accounts yet. Ask the server operator for an activation link.</p>
    <p className="muted">If you run this server, create the first Administrator with
      {' '}<code className="auth-command">--bootstrap-admin</code>{' '}<code className="auth-command">--username &lt;name&gt;</code>.
      Open the one-time link it prints to choose a password.</p>
    <div className="form-actions auth-actions">
      <button disabled={checking} onClick={() => void check()} type="button">{checking ? 'Checking…' : 'Check setup status'}</button>
    </div>
  </AuthScreenFrame>
}

/** The field starts masked. Revealing one entry never reveals its confirmation. */
function PasswordField({ label, ...input }: {
  label: string
  name: 'password' | 'confirmation'
  autoComplete: 'new-password' | 'current-password'
  autoFocus?: boolean
  disabled: boolean
  value: string
  onChange: ChangeEventHandler<HTMLInputElement>
  'aria-describedby'?: string
}) {
  const id = useId()
  const [visible, setVisible] = useState(false)
  if (visible && input.disabled) setVisible(false)
  useEffect(() => {
    if (!visible) return
    const hide = () => setVisible(false)
    window.addEventListener('pagehide', hide)
    document.addEventListener('visibilitychange', hide)
    return () => {
      window.removeEventListener('pagehide', hide)
      document.removeEventListener('visibilitychange', hide)
    }
  }, [visible])
  return <div className="auth-password-field">
    <label htmlFor={id}>{label}</label>
    <input {...input} autoCapitalize="none" autoCorrect="off" id={id} required spellCheck={false} type={visible ? 'text' : 'password'} />
    <button aria-controls={id} className="link-button" disabled={input.disabled} onClick={() => setVisible(value => !value)} type="button">
      {visible ? 'Hide' : 'Show'}<span className="visually-hidden">{input.name === 'confirmation' ? ' repeated password' : ' password'}</span>
    </button>
  </div>
}

function LoginForm({ controller, forgot, notice, username, setUsername }: {
  controller: AccountSessionController; forgot: (() => void) | null; notice: string | null; username: string; setUsername: (value: string) => void
}) {
  const [password, setPassword] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  async function submit(event: FormEvent) {
    event.preventDefault()
    const restoreFocus = rememberFocus()
    setBusy(true)
    setError(null)
    try {
      await api<unknown>('/api/auth/login', jsonRequest({ username, password }))
      setPassword('')
      await controller.completeLogin()
    } catch (failure) {
      setBusy(false)
      restoreFocus()
      setError(failureText(failure, 'Harness could not be reached. Try again.'))
    }
  }
  return <AuthScreenFrame title="Sign in">
    {notice && <p className="storage-warning" role="status">{notice}</p>}
    <form onSubmit={(event) => void submit(event)}>
      <label>Username<input autoCapitalize="none" spellCheck={false} autoComplete="username" autoFocus={username.length === 0} disabled={busy} maxLength={64} name="username" onChange={(event) => setUsername(event.target.value)} required value={username} /></label>
      <PasswordField label="Password" autoComplete="current-password" autoFocus={username.length > 0} disabled={busy} name="password" onChange={(event) => setPassword(event.target.value)} value={password} />
      {error && <p className="error" role="alert">{error}</p>}
      <div className="form-actions auth-actions">
        <button disabled={busy} type="submit">{busy ? 'Signing in…' : 'Sign in'}</button>
        {forgot && <button className="secondary-button" disabled={busy} onClick={forgot} type="button">Forgot password?</button>}
      </div>
    </form>
    {/* Without email recovery there is no self-service way back, and an Administrator cannot reset a password either. */}
    {!forgot && <p className="muted auth-hint">Forgot your password? Ask the person who operates this Harness for a recovery link.</p>}
  </AuthScreenFrame>
}

function ForgotPasswordForm({ back, username, setUsername }: { back: () => void; username: string; setUsername: (value: string) => void }) {
  const [busy, setBusy] = useState(false)
  const [sent, setSent] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const backButton = useRef<HTMLButtonElement>(null)
  async function submit(event: FormEvent) {
    event.preventDefault()
    // The form goes once the request was accepted: Back to sign in is what remains.
    const restoreFocus = rememberFocus(() => backButton.current)
    setBusy(true)
    setError(null)
    try {
      await api<void>('/api/auth/password-reset/request', jsonRequest({ username }))
      setSent(true)
    } catch (failure) {
      setError(failureText(failure, 'Harness could not be reached. Try again.'))
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }
  return <AuthScreenFrame title="Reset your password">
    {sent
      ? <p className="workspace-success" role="status">If that account has a confirmed recovery address, a reset link is on its way. It is valid for 30 minutes. Without one, ask the person who operates this Harness for a recovery link.</p>
      : <form onSubmit={(event) => void submit(event)}>
        <label>Username<input autoCapitalize="none" spellCheck={false} autoComplete="username" autoFocus disabled={busy} maxLength={64} onChange={(event) => setUsername(event.target.value)} required value={username} /></label>
        {error && <p className="error" role="alert">{error}</p>}
        <div className="form-actions"><button disabled={busy || username.length === 0} type="submit">{busy ? 'Sending…' : 'Send reset link'}</button></div>
      </form>}
    <div className="form-actions auth-actions"><button className="secondary-button" disabled={busy} onClick={back} ref={backButton} type="button">Back to sign in</button></div>
  </AuthScreenFrame>
}

const capabilityScreens = {
  activate: {
    title: 'Activate your account', action: 'Activate account', path: '/api/auth/activate', done: 'Your password is set. Sign in with it.', check: '/api/auth/activate/check',
    spent: 'This activation link was already used, was replaced by a newer one, or has expired. If you have set your password, sign in with it; otherwise ask an Administrator for a new link.',
  },
  reset: {
    title: 'Choose a new password', action: 'Set password', path: '/api/auth/password-reset/complete', done: 'Your password changed and every earlier session ended. Sign in with the new one.', check: '/api/auth/password-reset/check',
    spent: 'This reset link was already used, was replaced by a newer one, or has expired (a link lasts 30 minutes). If you have set a new password, sign in with it; otherwise ask for another link with Forgot password? on the sign-in page.',
  },
  'verify-email': { title: 'Confirm your recovery address', action: 'Confirm address', path: '/api/auth/recovery-email/verify', done: 'Your recovery address is confirmed.', check: null, spent: null },
} as const

/** Redeems a link's capability, held only in memory since the fragment was removed. An explicit submit redeems it; an
 * activation or reset link is first asked about once on arrival (its `check` route, which changes nothing), so a used,
 * replaced or expired link says so instead of showing a form that can only be refused. */
export function CapabilityScreen({ link, controller }: { link: CapabilityLink; controller: AccountSessionController }) {
  const screen = capabilityScreens[link.kind]
  const needsPassword = link.kind !== 'verify-email'
  const [password, setPassword] = useState('')
  const [confirmation, setConfirmation] = useState('')
  const [busy, setBusy] = useState(false)
  const [done, setDone] = useState(false)
  // An activation answers with the account's username, which the person may never have been told.
  const [redeemedUsername, setRedeemedUsername] = useState<string | null>(null)
  // An operator's recovery link also works for a disabled account, which still cannot sign in.
  const [redeemedDisabled, setRedeemedDisabled] = useState(false)
  const [error, setError] = useState<string | null>(link.capability === null ? 'This link is invalid or has expired.' : null)
  const continueButton = useRef<HTMLButtonElement>(null)
  // 'unknown' (the check failed or is not offered for this kind of link) shows the form: the submit then decides, as before.
  const [validity, setValidity] = useState<'checking' | 'valid' | 'invalid' | 'unknown'>(screen.check !== null && link.capability !== null ? 'checking' : 'unknown')
  useEffect(() => {
    if (screen.check === null || link.capability === null) return
    const controller = new AbortController()
    api<unknown>(screen.check, { ...jsonRequest({ capability: link.capability }), signal: controller.signal })
      .then(answer => setValidity(isRecord(answer) && typeof answer.valid === 'boolean' ? (answer.valid ? 'valid' : 'invalid') : 'unknown'))
      .catch(() => { if (!controller.signal.aborted) setValidity('unknown') })
    return () => controller.abort()
  }, [screen.check, link.capability])
  // The form is gone: Continue to Harness is what remains for the keyboard.
  useEffect(() => { if (validity === 'invalid') continueButton.current?.focus() }, [validity])
  async function submit(event: FormEvent) {
    event.preventDefault()
    // A password the page itself refuses: the cursor goes back to it.
    const local = !needsPassword ? null : password !== confirmation ? 'The two passwords differ.' : passwordLengthProblem(password)
    if (local) {
      setError(local)
      const field = password !== confirmation ? 'confirmation' : 'password'
      ;(event.currentTarget as HTMLFormElement).querySelector<HTMLInputElement>(`input[name="${field}"]`)?.focus()
      return
    }
    // The form goes once the link is redeemed: Continue to Harness is what remains.
    const restoreFocus = rememberFocus(() => continueButton.current)
    setBusy(true)
    setError(null)
    try {
      const answer = await api<unknown>(screen.path, jsonRequest(needsPassword ? { capability: link.capability, password } : { capability: link.capability }))
      const named = isRecord(answer) && typeof answer.username === 'string' && answer.username.length > 0 ? answer.username : null
      setRedeemedUsername(named)
      setRedeemedDisabled(isRecord(answer) && answer.disabled === true)
      setPassword('')
      setConfirmation('')
      setDone(true)
    } catch (failure) {
      setError(failure instanceof ApiError && failure.status === 429
        ? 'Too many attempts. Wait a minute and try again.'
        : failureText(failure, 'Harness could not be reached. Try again.'))
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }
  const leave = <div className="form-actions auth-actions"><button className={done ? undefined : 'secondary-button'} disabled={busy} onClick={() => controller.dismissCapability(redeemedUsername)} ref={continueButton} type="button">Continue to Harness</button></div>
  if (done) return <AuthScreenFrame title={screen.title}>
    {redeemedDisabled
      ? <p className="storage-warning" role="status">Your password is set{redeemedUsername && <> for <strong>{redeemedUsername}</strong></>}, but this account is disabled, so it cannot sign in yet. An Administrator can reactivate it in Settings → Accounts.</p>
      : <p className="workspace-success" role="status">{screen.done}{redeemedUsername && <> Your username is <strong>{redeemedUsername}</strong>.</>}</p>}{leave}
  </AuthScreenFrame>
  if (link.capability === null) return <AuthScreenFrame title={screen.title}><p className="error" role="alert">{error}</p>{leave}</AuthScreenFrame>
  if (validity === 'checking') return <AuthScreenFrame title={screen.title}><p className="muted" role="status">Checking this link…</p>{leave}</AuthScreenFrame>
  if (validity === 'invalid') return <AuthScreenFrame title={screen.title}><p className="error" role="alert">{screen.spent}</p>{leave}</AuthScreenFrame>
  return <AuthScreenFrame title={screen.title}>
    <form onSubmit={(event) => void submit(event)}>
      {needsPassword && <>
        <PasswordField label="New password" aria-describedby="activation-password-help" name="password" autoComplete="new-password" autoFocus disabled={busy} onChange={(event) => setPassword(event.target.value)} value={password} />
        <PasswordField label="Repeat it" name="confirmation" autoComplete="new-password" disabled={busy} onChange={(event) => setConfirmation(event.target.value)} value={confirmation} />
        <p id="activation-password-help" className="muted">{PASSWORD_HINT}</p>
      </>}
      {error && <p className="error" role="alert">{error}</p>}
      {/* A link with nothing to type: its one action takes focus, as a password field does on the others. */}
      <div className="form-actions"><button autoFocus={!needsPassword} disabled={busy || needsPassword && (password.length === 0 || confirmation.length === 0)} type="submit">{busy ? 'Working…' : screen.action}</button></div>
    </form>
    {leave}
  </AuthScreenFrame>
}
