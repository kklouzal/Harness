import { useState, type FormEvent, type ReactNode } from 'react'
import type { AccountSessionController } from './accountSession.ts'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import type { CapabilityLink } from './capabilityFragment.ts'
import { BrandMark } from './icons.tsx'

export const PASSWORD_HINT = 'Use at least 15 characters. A long phrase works well.'

export function AuthScreenFrame({ title, children }: { title: string; children: ReactNode }) {
  return <main className="auth-screen">
    <section aria-labelledby="auth-title" className="workspace-surface auth-card">
      <div className="auth-brand"><BrandMark /><span>Harness</span></div>
      <h1 id="auth-title">{title}</h1>
      {children}
    </section>
  </main>
}

export function LoginScreen({ controller, emailRecovery, notice }: { controller: AccountSessionController; emailRecovery: boolean; notice: string | null }) {
  const [mode, setMode] = useState<'login' | 'forgot'>('login')
  return mode === 'login'
    ? <LoginForm controller={controller} forgot={emailRecovery ? () => setMode('forgot') : null} notice={notice} />
    : <ForgotPasswordForm back={() => setMode('login')} />
}

function LoginForm({ controller, forgot, notice }: { controller: AccountSessionController; forgot: (() => void) | null; notice: string | null }) {
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  async function submit(event: FormEvent) {
    event.preventDefault()
    setBusy(true)
    setError(null)
    try {
      await api<unknown>('/api/auth/login', jsonRequest({ username, password }))
      setPassword('')
      await controller.completeLogin()
    } catch (failure) {
      setBusy(false)
      setError(failureText(failure, 'Harness could not be reached. Try again.'))
    }
  }
  return <AuthScreenFrame title="Sign in">
    {notice && <p className="storage-warning" role="status">{notice}</p>}
    <form onSubmit={(event) => void submit(event)}>
      <label>Username<input autoComplete="username" autoFocus disabled={busy} maxLength={64} name="username" onChange={(event) => setUsername(event.target.value)} required value={username} /></label>
      <label>Password<input autoComplete="current-password" disabled={busy} name="password" onChange={(event) => setPassword(event.target.value)} required type="password" value={password} /></label>
      {error && <p className="error" role="alert">{error}</p>}
      <div className="form-actions auth-actions">
        <button disabled={busy || username.length === 0 || password.length === 0} type="submit">{busy ? 'Signing in…' : 'Sign in'}</button>
        {forgot && <button className="secondary-button" disabled={busy} onClick={forgot} type="button">Forgot password?</button>}
      </div>
    </form>
  </AuthScreenFrame>
}

function ForgotPasswordForm({ back }: { back: () => void }) {
  const [username, setUsername] = useState('')
  const [busy, setBusy] = useState(false)
  const [sent, setSent] = useState(false)
  const [error, setError] = useState<string | null>(null)
  async function submit(event: FormEvent) {
    event.preventDefault()
    setBusy(true)
    setError(null)
    try {
      await api<void>('/api/auth/password-reset/request', jsonRequest({ username }))
      setSent(true)
    } catch (failure) {
      setError(failureText(failure, 'Harness could not be reached. Try again.'))
    } finally {
      setBusy(false)
    }
  }
  return <AuthScreenFrame title="Reset your password">
    {sent
      ? <p className="workspace-success" role="status">If that account has a verified recovery address, a reset link is on its way.</p>
      : <form onSubmit={(event) => void submit(event)}>
        <label>Username<input autoComplete="username" autoFocus disabled={busy} maxLength={64} onChange={(event) => setUsername(event.target.value)} required value={username} /></label>
        {error && <p className="error" role="alert">{error}</p>}
        <div className="form-actions"><button disabled={busy || username.length === 0} type="submit">{busy ? 'Sending…' : 'Send reset link'}</button></div>
      </form>}
    <div className="form-actions auth-actions"><button className="secondary-button" onClick={back} type="button">Back to sign in</button></div>
  </AuthScreenFrame>
}

const capabilityScreens = {
  activate: { title: 'Activate your account', action: 'Activate account', path: '/api/auth/activate', done: 'Your account is ready. Sign in with your new password.' },
  reset: { title: 'Choose a new password', action: 'Set password', path: '/api/auth/password-reset/complete', done: 'Your password changed and every earlier session ended. Sign in with the new one.' },
  'verify-email': { title: 'Confirm your recovery address', action: 'Confirm address', path: '/api/auth/recovery-email/verify', done: 'Your recovery address is confirmed.' },
} as const

/** Redeems a link's capability, held only in memory since the fragment was removed. Only an explicit submit sends it. */
export function CapabilityScreen({ link, controller }: { link: CapabilityLink; controller: AccountSessionController }) {
  const screen = capabilityScreens[link.kind]
  const needsPassword = link.kind !== 'verify-email'
  const [password, setPassword] = useState('')
  const [confirmation, setConfirmation] = useState('')
  const [busy, setBusy] = useState(false)
  const [done, setDone] = useState(false)
  const [error, setError] = useState<string | null>(link.capability === null ? 'This link is invalid or has expired.' : null)
  async function submit(event: FormEvent) {
    event.preventDefault()
    if (needsPassword && password !== confirmation) {
      setError('The two passwords differ.')
      return
    }
    setBusy(true)
    setError(null)
    try {
      await api<void>(screen.path, jsonRequest(needsPassword ? { capability: link.capability, password } : { capability: link.capability }))
      setPassword('')
      setConfirmation('')
      setDone(true)
    } catch (failure) {
      setError(failure instanceof ApiError && failure.status === 429
        ? 'Too many attempts. Wait a minute and try again.'
        : failureText(failure, 'Harness could not be reached. Try again.'))
    } finally {
      setBusy(false)
    }
  }
  const leave = <div className="form-actions auth-actions"><button className={done ? undefined : 'secondary-button'} onClick={() => controller.dismissCapability()} type="button">Continue to Harness</button></div>
  if (done) return <AuthScreenFrame title={screen.title}><p className="workspace-success" role="status">{screen.done}</p>{leave}</AuthScreenFrame>
  if (link.capability === null) return <AuthScreenFrame title={screen.title}><p className="error" role="alert">{error}</p>{leave}</AuthScreenFrame>
  return <AuthScreenFrame title={screen.title}>
    <form onSubmit={(event) => void submit(event)}>
      {needsPassword && <>
        <label>New password<input autoComplete="new-password" autoFocus disabled={busy} onChange={(event) => setPassword(event.target.value)} required type="password" value={password} /></label>
        <label>Repeat it<input autoComplete="new-password" disabled={busy} onChange={(event) => setConfirmation(event.target.value)} required type="password" value={confirmation} /></label>
        <p className="muted">{PASSWORD_HINT}</p>
      </>}
      {error && <p className="error" role="alert">{error}</p>}
      <div className="form-actions"><button disabled={busy || needsPassword && (password.length === 0 || confirmation.length === 0)} type="submit">{busy ? 'Working…' : screen.action}</button></div>
    </form>
    {leave}
  </AuthScreenFrame>
}
