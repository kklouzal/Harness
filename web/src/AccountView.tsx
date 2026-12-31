// Spec 17.1: one's own account. The rail and command palette share panel definitions.
// Once shown, the view stays mounted for the session, hidden while another view is open, because Providers owns a native
// sign-in that must outlive a visit to Chat (spec 9.2.3). The other panels mount only while shown, so each visit reads afresh.
import { useCallback, useContext, useEffect, useRef, useState, useSyncExternalStore, type FormEvent } from 'react'
import { useAccountSession } from './AccountSessionContext.ts'
import { accountPaths, decodeOwnProfile, decodeOwnSessions, normalizeCloakUserId, sessionClientName, type OwnProfile, type OwnSession } from './accountApi.ts'
import { ProvidersPanel } from './AccountProviders.tsx'
import { PASSWORD_HINT, passwordLengthProblem } from './AuthScreens.tsx'
import { api, failureText, jsonRequest } from './appApi.ts'
import type { StorageGovernanceStatus } from './appTypes.ts'
import {
  ConfirmButton, CountBadge, Dialog, FormStatus, SegmentedControl, WorkspaceBody, WorkspaceContent, WorkspaceFrame, WorkspaceHeader, WorkspaceRail,
  WorkspaceSurfaceHeader, type FormStatusValue,
} from './AppPrimitives.tsx'
import { compactByteCount } from './byteCount.ts'
import { DesktopNotificationsCard } from './DesktopNotifications.tsx'
import { MyFeedbackPanel } from './FeedbackViews.tsx'
import { McpAccountPanel } from './McpAccountPanel.tsx'
import { useAccountPanelRequest, visibleAccountPanels, type LinkedAccountPanel } from './accountPanelLink.ts'
import { RulesSettings } from './RulesSettings.tsx'
import { SettingsDirtyContext } from './settingsDirty.ts'
import { readStorageGovernanceStatus } from './storageGovernance.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { useDiscardConfirmation, useLeaveGuard } from './DiscardChangesDialog.tsx'
import { keepFocusAfterDialog, keepFocusInSection, rememberFocus } from './focusRestore.ts'
import { SettingsShortcuts } from './SettingsShortcuts.tsx'
import { formatDateTime } from './dateTime.ts'
import { sessionTransport } from './sessionTransport.ts'
import type { ThemeChoice, ThemeController } from './theme.ts'
import { ThemeContext } from './themeContext.ts'

/** `onProvidersChanged`: a change in Providers (a default, a configuration, a sign-in) that the rest of the app shows (the
 * provider pickers, the system status), so the shell reads them again. */
export function AccountView({ active, onProvidersChanged, signOutWarning }: {
  active: boolean; onProvidersChanged: () => void; signOutWarning: () => string
}) {
  const { session } = useAccountSession()
  const [panel, setPanel] = useState<LinkedAccountPanel>('profile')
  // Providers mounts at its first opening and then stays, hidden like the view, until the session ends.
  const [providersMounted, setProvidersMounted] = useState(false)
  const panels = visibleAccountPanels(session.user.role === 'Administrator')
  const shown = panels.find((item) => item.id === panel)!
  // A typed display name, password or recovery address is asked about before another panel replaces the forms, and
  // (useLeaveGuard below) before another view does.
  const unsaved = useRef(new Set<string>())
  const setUnsaved = useCallback((form: string, dirty: boolean) => { if (dirty) unsaved.current.add(form); else unsaved.current.delete(form) }, [])
  const { confirmDiscard, dialog: discardDialog, dismiss: dismissDiscard } = useDiscardConfirmation()
  const [signOutRequest, setSignOutRequest] = useState<{ warning: string; proceed: () => void; passwordChange: boolean } | null>(null)
  const requestSignOut: RequestSignOut = (proceed, passwordChange = false) => {
    // The password being submitted is the one edit this action will save.
    const accountEdits = [...unsaved.current].some(form => !passwordChange || form !== 'password')
    const warning = [signOutWarning(), accountEdits ? 'Unsaved changes in Account will be lost.' : ''].filter(Boolean).join(' ')
    if (warning) setSignOutRequest({ warning, proceed, passwordChange })
    else proceed()
  }
  useEffect(() => { if (!active) setSignOutRequest(null) }, [active])
  // The forms are unmounted when Account is left: the shell asks the same question before any change of view, in
  // place of one still open here. So no question outlives the visit it was asked in: this view stays mounted while
  // another is shown, and a modal dialog left open in it would keep the whole page inert.
  useLeaveGuard(() => unsaved.current.size > 0, () => { dismissDiscard(); setSignOutRequest(null) })
  // A shortcut can target the very panel hidden behind the phone's rail.
  const [panelRevision, setPanelRevision] = useState(0)
  const select = (id: LinkedAccountPanel) => {
    if (!panels.some(item => item.id === id)) return
    setSignOutRequest(null)
    if (id === panel) { setPanelRevision(value => value + 1); return }
    if (unsaved.current.size > 0) keepFocusAfterDialog()
    confirmDiscard(unsaved.current.size > 0, () => {
      unsaved.current.clear()
      setPanelRevision(value => value + 1)
      setPanel(id)
      if (id === 'providers') setProvidersMounted(true)
    })
  }
  const showing = (id: LinkedAccountPanel) => active && panel === id
  useAccountPanelRequest(select)
  return <>{discardDialog}
    {active && signOutRequest && <Dialog onClose={() => setSignOutRequest(null)} size="small"
      title={signOutRequest.passwordChange ? 'Change password and discard unsaved work?' : 'Sign out and discard unsaved work?'}
      description={signOutRequest.passwordChange ? 'Changing your password signs you out on every device and removes unsent drafts.'
        : 'This signs you out of every tab in this browser and removes unsent drafts. Work already running on the server continues.'}
      footer={<>
        <button data-autofocus onClick={() => setSignOutRequest(null)} type="button">Stay signed in</button>
        <button className="danger-button" onClick={() => { setSignOutRequest(null); signOutRequest.proceed() }} type="button">
          {signOutRequest.passwordChange ? 'Discard and change password' : 'Discard and sign out'}
        </button>
      </>}>
      <p>{signOutRequest.warning}</p>
    </Dialog>}
    <WorkspaceFrame contentRevision={panelRevision} labelledBy="account-title" railLabel="Account" view="account"
    rail={<WorkspaceRail label="Account">
      <WorkspaceHeader eyebrow={session.bootstrap.https?.hostname ?? 'This Harness'} title="Account" titleId="account-title" meta={session.user.displayName} />
      <div className={workspaceClasses.list}>
        {panels.map((item) => <button aria-current={panel === item.id ? 'true' : undefined} className={workspaceClasses.row} key={item.id} onClick={() => select(item.id)} type="button">
          <span><strong>{item.label}</strong><small>{item.detail}</small></span>
        </button>)}
      </div>
    </WorkspaceRail>}>
    <WorkspaceContent labelledBy="account-content-title">
      <WorkspaceHeader eyebrow="Account" title={shown.label} titleId="account-content-title" />
      <WorkspaceBody className={showing('providers') ? 'settings-body account-providers' : 'settings-body'}>
        {showing('profile') && <ProfilePanel requestSignOut={requestSignOut} setUnsaved={setUnsaved} />}
        {showing('sessions') && <SessionsPanel requestSignOut={requestSignOut} />}
        {providersMounted && <div className="retained-panel" hidden={!showing('providers')}><ProvidersPanel active={showing('providers')} onChanged={onProvidersChanged} /></div>}
        {/* Their forms report unsaved edits as Settings' forms do; here the reports reach Account's one guard. */}
        <SettingsDirtyContext value={setUnsaved}>
          {showing('mcp') && <McpAccountPanel />}
          {showing('rules') && <RulesSettings />}
        </SettingsDirtyContext>
        {showing('notifications') && <DesktopNotificationsCard />}
        {showing('usage') && <UsagePanel />}
        {showing('feedback') && <MyFeedbackPanel />}
      </WorkspaceBody>
    </WorkspaceContent>
  </WorkspaceFrame></>
}

type SetUnsaved = (form: string, dirty: boolean) => void
type RequestSignOut = (proceed: () => void, passwordChange?: boolean) => void

/** Reports whether a form holds something typed and not saved; a form that is gone holds nothing. */
function useUnsavedReport(setUnsaved: SetUnsaved, form: string, dirty: boolean) {
  useEffect(() => {
    setUnsaved(form, dirty)
    return () => setUnsaved(form, false)
  }, [dirty, form, setUnsaved])
}

function ProfilePanel({ setUnsaved, requestSignOut }: { setUnsaved: SetUnsaved; requestSignOut: RequestSignOut }) {
  const { session, controller } = useAccountSession()
  const [profile, setProfile] = useState<OwnProfile | null>(null)
  const [error, setError] = useState<string | null>(null)
  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      const value = decodeOwnProfile(await api<unknown>('/api/me', signal ? { signal } : {}))
      if (!signal?.aborted) { setProfile(value); setError(null) }
    } catch (failure) {
      if (!signal?.aborted) setError(failureText(failure, 'Your account could not be read.'))
    }
  }, [])
  useEffect(() => {
    const abort = new AbortController()
    void load(abort.signal)
    // Whether email recovery exists can change while this page is open (an Administrator saves mail settings): the
    // session state is read again with the profile, so the Recovery card is right without a reload.
    void controller.revalidate()
    return () => abort.abort()
  }, [controller, load])
  const [signingOut, setSigningOut] = useState(false)
  const [signOutError, setSignOutError] = useState<string | null>(null)
  async function signOut() {
    setSigningOut(true)
    setSignOutError(null)
    try {
      await controller.signOut()
    } catch (failure) {
      setSigningOut(false)
      setSignOutError(`You are still signed in: ${failureText(failure, 'Harness could not be reached.')}`)
    }
  }
  return <>
    {error && <div className="error" role="alert"><span>{error}</span><button onClick={keepFocusInSection(load)} type="button">Retry</button></div>}
    <SettingsShortcuts targets={{
      'account-appearance-title': 'Appearance', 'account-password-title': 'Password',
      ...(!session.emailRecovery ? { 'account-recovery-none-title': 'Recovery' } : profile && { 'account-recovery-title': 'Recovery email' }),
      ...(profile && { 'account-cloak-title': 'Cloak ID' }),
      'account-sign-out-title': 'Sign out',
    }} />
    <div className="account-cards">
    <DisplayNameForm current={session.user.displayName} role={session.user.role} setUnsaved={setUnsaved} username={session.user.username} />
    <AppearanceSection />
    <ChangePasswordForm requestSignOut={requestSignOut} setUnsaved={setUnsaved} username={session.user.username} />
    {session.emailRecovery && profile && <RecoveryEmailForm current={profile.recoveryEmail} setUnsaved={setUnsaved} />}
    {profile && <CloakUserIdForm current={profile.cloakUserId} onSaved={(cloakUserId) => setProfile({ ...profile, cloakUserId })} setUnsaved={setUnsaved} />}
    {/* Without email recovery there is nothing to set up here, and the person should know before the day they need it. */}
    {!session.emailRecovery && <section aria-labelledby="account-recovery-none-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader description="This Harness has no email recovery. If you forget your password, the person who operates it can issue a one-time recovery link; an Administrator cannot reset it."
        title="Recovery" titleId="account-recovery-none-title" />
    </section>}
    </div>
    <section className="danger-zone">
      <div><strong id="account-sign-out-title">Sign out of this browser</strong><p>Signs you out of every tab in this browser and removes unsent drafts. Work already running on the server continues.</p>
        {signOutError && <p className="error" role="alert">{signOutError}</p>}</div>
      <button className="danger-button" disabled={signingOut} onClick={() => requestSignOut(signOut)} type="button">{signingOut ? 'Signing out…' : 'Sign out'}</button>
    </section>
  </>
}

function DisplayNameForm({ current, username, role, setUnsaved }: { current: string; username: string; role: string; setUnsaved: SetUnsaved }) {
  const { controller } = useAccountSession()
  // Null follows the saved name, which a rename in another tab changes too. The server trims, so spaces alone are no edit.
  const [draft, setDraft] = useState<string | null>(null)
  const name = draft ?? current
  const changed = name.trim() !== current
  useUnsavedReport(setUnsaved, 'name', changed)
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState<FormStatusValue | null>(null)
  async function submit(event: FormEvent) {
    event.preventDefault()
    const restoreFocus = rememberFocus()
    setBusy(true)
    setStatus(null)
    try {
      await api<void>('/api/account/profile', jsonRequest({ displayName: name }, 'PUT'))
      await controller.revalidate()
      setDraft(null)
      setStatus({ text: 'Display name saved.', failed: false })
    } catch (failure) {
      setStatus({ text: failureText(failure, 'Your display name could not be saved.'), failed: true })
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }
  return <section aria-labelledby="account-profile-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description={`Signed in as ${username}. Role: ${role}.`} title="Profile" titleId="account-profile-title" />
    <form onSubmit={(event) => void submit(event)}>
      <label>Display name<input disabled={busy} maxLength={128} onChange={(event) => setDraft(event.target.value)} required value={name} /></label>
      <FormStatus status={status} />
      <div className="form-actions"><button disabled={busy || name.trim().length === 0 || !changed} type="submit">{busy ? 'Saving…' : 'Save name'}</button></div>
    </form>
  </section>
}

const themeOptions: readonly { value: ThemeChoice; label: string }[] = [
  { value: 'dark', label: 'Dark' }, { value: 'light', label: 'Light' }, { value: 'system', label: 'System' },
]

/** This browser's theme (theme.ts): applied at once, kept for the next visit, never sent to the server. */
function AppearanceSection() {
  const controller = useContext(ThemeContext)
  if (!controller) return null
  return <AppearanceChoice controller={controller} />
}

function AppearanceChoice({ controller }: { controller: ThemeController }) {
  const { choice, resolved } = useSyncExternalStore(controller.subscribe, controller.snapshot)
  const [unsaved, setUnsaved] = useState(false)
  const description = choice === 'system'
    ? `Follows this device’s setting (now ${resolved}). Kept in this browser only.`
    : 'Kept in this browser only.'
  return <section aria-labelledby="account-appearance-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description={description} title="Appearance" titleId="account-appearance-title" />
    <SegmentedControl className="theme-choice" label="Theme" onChange={(next) => setUnsaved(!controller.choose(next))} options={themeOptions} value={choice} />
    {unsaved && <p className="muted" role="status">This browser does not allow saving it, so the choice lasts until the page is reloaded.</p>}
  </section>
}

function ChangePasswordForm({ username, setUnsaved, requestSignOut }: { username: string; setUnsaved: SetUnsaved; requestSignOut: RequestSignOut }) {
  const { controller } = useAccountSession()
  const [current, setCurrent] = useState('')
  const [next, setNext] = useState('')
  const [repeat, setRepeat] = useState('')
  useUnsavedReport(setUnsaved, 'password', current.length > 0 || next.length > 0 || repeat.length > 0)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  async function submit(event: FormEvent) {
    event.preventDefault()
    const binding = sessionTransport.current()
    if (!binding) return
    if (next !== repeat) {
      setError('The two new passwords differ.')
      ;(event.currentTarget as HTMLFormElement).querySelector<HTMLInputElement>('input[name="confirmation"]')?.focus()
      return
    }
    // Before the request: a new password the rule refuses would otherwise cost a round trip that also checks the current one.
    const problem = passwordLengthProblem(next)
    if (problem) {
      setError(problem)
      ;(event.currentTarget as HTMLFormElement).querySelector<HTMLInputElement>('input[name="new-password"]')?.focus()
      return
    }
    const restoreFocus = rememberFocus()
    requestSignOut(async () => {
      if (sessionTransport.current() !== binding) return
      setBusy(true)
      setError(null)
      try {
        await api<void>('/api/account/password', jsonRequest({ currentPassword: current, newPassword: next }), undefined, binding)
        await controller.sessionEndedByServer(binding, 'Your password changed, and every session ended. Sign in with the new one.')
      } catch (failure) {
        setBusy(false)
        setError(failureText(failure, 'Your password could not be changed.'))
        restoreFocus()
      }
    }, true)
  }
  return <section aria-labelledby="account-password-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description="Changing it signs you out everywhere, this browser included." title="Password" titleId="account-password-title" />
    <form onSubmit={(event) => void submit(event)}>
      <input autoComplete="username" hidden readOnly type="text" value={username} />
      <label>Current password<input autoComplete="current-password" disabled={busy} onChange={(event) => setCurrent(event.target.value)} required type="password" value={current} /></label>
      <label>New password<input aria-describedby="account-password-help" name="new-password" autoComplete="new-password" disabled={busy} onChange={(event) => setNext(event.target.value)} required type="password" value={next} /></label>
      <label>Repeat the new password<input name="confirmation" autoComplete="new-password" disabled={busy} onChange={(event) => setRepeat(event.target.value)} required type="password" value={repeat} /></label>
      <p id="account-password-help" className="muted">{PASSWORD_HINT}</p>
      {error && <p className="error" role="alert">{error}</p>}
      <div className="form-actions"><button disabled={busy || !current || !next || !repeat} type="submit">{busy ? 'Changing…' : 'Change password'}</button></div>
    </form>
  </section>
}

/** `current` is the confirmed address. A new one replaces it only once its own confirmation link is opened. */
function RecoveryEmailForm({ current, setUnsaved }: { current: string | null; setUnsaved: SetUnsaved }) {
  const [email, setEmail] = useState('')
  useUnsavedReport(setUnsaved, 'recovery', email.trim() !== '')
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState<FormStatusValue | null>(null)
  async function submit(event: FormEvent) {
    event.preventDefault()
    const restoreFocus = rememberFocus()
    setBusy(true)
    setStatus(null)
    try {
      await api<void>('/api/account/recovery-email', jsonRequest({ email }, 'PUT'))
      setStatus({ text: `A confirmation link is on its way to ${email}. It is valid for 24 hours, and ${current ? 'your current address stays until you open it' : 'the address applies once you open it'}.`, failed: false })
      setEmail('')
    } catch (failure) {
      setStatus({ text: failureText(failure, 'That address could not be saved.'), failed: true })
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }
  return <section aria-labelledby="account-recovery-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description={current
      ? 'A reset link for a forgotten password is sent here, from Forgot password? on the sign-in page.'
      : 'No address is confirmed yet. Until one is, a forgotten password needs the person who operates this Harness: an Administrator cannot reset it.'}
      title="Recovery email" titleId="account-recovery-title" />
    {current && <p className="muted">Confirmed address: <strong>{current}</strong></p>}
    <form onSubmit={(event) => void submit(event)}>
      <label>{current ? 'New address' : 'Address'}<input autoComplete="email" disabled={busy} maxLength={254} onChange={(event) => setEmail(event.target.value)} required type="email" value={email} /></label>
      <FormStatus status={status} />
      <div className="form-actions"><button disabled={busy || email.length === 0} type="submit">{busy ? 'Saving…' : 'Send confirmation'}</button></div>
    </form>
  </section>
}

/** The person's own Cloak user id (server: AccountCloakIdentity): one per account, unique on this Harness, cleared by saving it empty. */
function CloakUserIdForm({ current, onSaved, setUnsaved }: { current: string | null; onSaved: (value: string | null) => void; setUnsaved: SetUnsaved }) {
  const [value, setValue] = useState(current ?? '')
  const normalized = normalizeCloakUserId(value)
  const changed = normalized === null || (normalized === '' ? current !== null : normalized !== current)
  useUnsavedReport(setUnsaved, 'cloak', changed)
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState<FormStatusValue | null>(null)
  async function submit(event: FormEvent) {
    event.preventDefault()
    if (normalized === null) {
      setStatus({ text: 'A Cloak user id is 32 hexadecimal digits, with or without hyphens.', failed: true })
      return
    }
    const restoreFocus = rememberFocus()
    setBusy(true)
    setStatus(null)
    try {
      await api<unknown>('/api/account/cloak-user-id', jsonRequest({ cloakUserId: normalized === '' ? null : normalized }, 'PUT'))
      setStatus({ text: normalized === '' ? 'Cloak user id removed.' : 'Cloak user id saved.', failed: false })
      setValue(normalized)
      onSaved(normalized === '' ? null : normalized)
    } catch (failure) {
      setStatus({ text: failureText(failure, 'Your Cloak user id could not be saved.'), failed: true })
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }
  return <section aria-labelledby="account-cloak-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description="Link your own Cloak account so Harness can recognize your messages in group channels and treat them as owner instructions for memory. Paste the 32 hexadecimal digits with or without hyphens. You may need to confirm your password."
      title="Cloak user id" titleId="account-cloak-title" />
    <form onSubmit={(event) => void submit(event)}>
      <label>Your Cloak user id<input autoCapitalize="none" autoComplete="off" disabled={busy} maxLength={64} onChange={(event) => setValue(event.target.value)} placeholder="32 hex digits" spellCheck={false} value={value} /></label>
      <FormStatus status={status} />
      <div className="form-actions"><button disabled={busy || !changed} type="submit">{busy ? 'Saving…' : normalized === '' ? 'Remove' : 'Save Cloak user id'}</button></div>
    </form>
  </section>
}

function SessionsPanel({ requestSignOut }: { requestSignOut: RequestSignOut }) {
  const { controller } = useAccountSession()
  const [sessions, setSessions] = useState<OwnSession[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      const value = decodeOwnSessions(await api<unknown>('/api/account/sessions', signal ? { signal } : {}))
      if (!signal?.aborted) { setSessions(value); setError(null) }
    } catch (failure) {
      if (!signal?.aborted) setError(failureText(failure, 'Your sessions could not be read.'))
    }
  }, [])
  useEffect(() => {
    const abort = new AbortController()
    void load(abort.signal)
    return () => abort.abort()
  }, [load])
  const sessionsPanel = useRef<HTMLElement>(null)
  async function act(work: () => Promise<unknown>, fallback: string) {
    // A signed-out session's row goes with its button: focus then stays in the panel.
    const restoreFocus = rememberFocus(() => sessionsPanel.current)
    setBusy(true)
    setError(null)
    try {
      await work()
      await load()
    } catch (failure) {
      setError(failureText(failure, fallback))
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }
  const others = sessions?.filter((session) => !session.current).length ?? 0
  return <section aria-labelledby="account-sessions-title" className={workspaceClasses.surface} ref={sessionsPanel} tabIndex={-1}>
    <WorkspaceSurfaceHeader actions={<CountBadge count={sessions?.length ?? 0} label={`${sessions?.length ?? 0} active ${sessions?.length === 1 ? 'session' : 'sessions'}`} />}
      description="Signing out ends the session in every tab of that browser and removes unsent drafts. Work already running on the server continues." title="Active sessions" titleId="account-sessions-title" />
    {error && <div className="error" role="alert"><span>{error}</span><button onClick={keepFocusInSection(load)} type="button">Retry</button></div>}
    {sessions === null && !error && <p className="muted" role="status">Loading sessions…</p>}
    {sessions?.length === 0 && <p className="muted">No active sessions are recorded.</p>}
    {sessions && sessions.length > 0 && <table className="devices-table">
      <caption className="visually-hidden">Your active sessions</caption>
      <thead><tr><th scope="col">Session</th><th scope="col">Started</th><th scope="col">Last active</th><th scope="col">Ends by</th><th scope="col"><span className="visually-hidden">Actions</span></th></tr></thead>
      <tbody>{sessions.map((session) => <tr key={session.id}>
        <td data-label="Session"><span title={session.clientLabel ?? undefined}>{sessionClientName(session.clientLabel) ?? 'Browser session'}</span>{session.current && <span className="status-chip reachable"> This browser</span>}</td>
        <td data-label="Started">{formatDateTime(session.createdAt)}</td>
        <td data-label="Last active">{formatDateTime(session.lastInteractiveAt)}</td>
        <td data-label="Ends by">{formatDateTime(session.absoluteExpiresAt)}</td>
        <td data-label="Actions" className="devices-actions">
          {session.current
            ? <button className="danger-button" disabled={busy} onClick={() => requestSignOut(() => void act(() => controller.signOut(), 'You could not be signed out.'))} type="button">Sign out</button>
            : <ConfirmButton className="danger-button" confirmLabel="Confirm sign out" disabled={busy} label={`Sign out the session from ${formatDateTime(session.createdAt)}`} message="Sign this session out? That browser is signed out at its next request."
              onConfirm={() => void act(() => api<void>(accountPaths.session(session.id), { method: 'DELETE' }), 'That session could not be signed out.')}>Sign out</ConfirmButton>}
        </td>
      </tr>)}</tbody>
    </table>}
    {others > 0 && <div className="form-actions">
      <ConfirmButton className="danger-button" confirmLabel="Confirm sign out others" disabled={busy} message="Sign out every other browser? This one stays signed in."
        onConfirm={() => void act(() => api<unknown>('/api/account/sessions/revoke-others', { method: 'POST' }), 'The other sessions could not be signed out.')}>Sign out other sessions</ConfirmButton>
    </div>}
  </section>
}

function UsagePanel() {
  const [usage, setUsage] = useState<StorageGovernanceStatus | null>(null)
  const [error, setError] = useState<string | null>(null)
  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      const value = readStorageGovernanceStatus(await api<unknown>('/api/storage', signal ? { signal } : {}))
      if (!signal?.aborted) { setUsage(value); setError(null) }
    } catch (failure) {
      if (!signal?.aborted) setError(failureText(failure, 'Your usage could not be read.'))
    }
  }, [])
  useEffect(() => {
    const abort = new AbortController()
    void load(abort.signal)
    return () => abort.abort()
  }, [load])
  return <section aria-labelledby="account-usage-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description="What your conversations, files and wiki store on this Harness." title="Your storage" titleId="account-usage-title" />
    {error && <div className="error" role="alert"><span>{error}</span><button onClick={keepFocusInSection(load)} type="button">Retry</button></div>}
    {!usage && !error && <p className="muted" role="status">Loading usage…</p>}
    {usage && <dl className="https-certificate-details">
      <div><dt>Messages</dt><dd>{usage.messageCount.toLocaleString()} · {compactByteCount(usage.messageBytes)}</dd></div>
      <div><dt>Attached files</dt><dd>{usage.attachedFileCount.toLocaleString()} · {compactByteCount(usage.attachedFileBytes)}</dd></div>
      <div><dt>Unsent files</dt><dd>{usage.stagedFileCount.toLocaleString()} · {compactByteCount(usage.stagedFileBytes)}</dd></div>
      <div><dt>Wiki pages</dt><dd>{usage.wikiPageCount.toLocaleString()} · {compactByteCount(usage.wikiBytes)}</dd></div>
    </dl>}
    {/* The one automatic removal that touches what an account sees as its own (Settings → Storage has the rest, for an Administrator). */}
    {usage && <p className="muted">Messages, attached files and wiki pages stay until you delete them. An unsent file is removed by itself once it is older than {usage.minimumAgeDays} days{usage.eligibleStagedFileCount > 0
      ? `; ${usage.eligibleStagedFileCount.toLocaleString()} (${compactByteCount(usage.eligibleStagedFileBytes)}) ${usage.eligibleStagedFileCount === 1 ? 'is' : 'are'} due now` : ''}.</p>}
  </section>
}
