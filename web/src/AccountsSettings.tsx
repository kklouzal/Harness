// Settings → Accounts (spec 5.4, 14.5): administration over metadata. No route used here can read an account's
// private content. An activation link appears once, from memory, and is never stored.
import { SettingsShortcuts } from './SettingsShortcuts.tsx'
import { useReportUnsavedChanges } from './settingsDirty.ts'
import { useCallback, useEffect, useRef, useState, type FormEvent } from 'react'
import { useAccountSession } from './AccountSessionContext.ts'
import {
  accountPaths,
  auditAreas,
  auditQuery,
  allowlistRanges,
  decodeAuditEntries,
  decodeIssuedInvitation,
  decodeMailSettings,
  decodeManagedAccounts,
  settlementBlockerText,
  type AuditEntry,
  type AccountListEntry,
  type IssuedInvitation,
  type MailSettings,
  type ManagedAccount,
  type RemovedAccount,
} from './accountApi.ts'
import { api, failureText, jsonRequest } from './appApi.ts'
import { decodeRemoteRoots, parseRemoteRootLines, remoteRootLine, remoteRootPaths } from './remoteRoots.ts'
import { ConfirmButton, CountBadge, FormStatus, WorkspaceSurfaceHeader, type FormStatusValue } from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import { keepFocusInSection, rememberFocus } from './focusRestore.ts'
import { formatDateTime } from './dateTime.ts'
import { Icon } from './icons.tsx'

const AUDIT_PAGE = 100
/** How often the list is reread while a disablement or deletion is still settling. */
const SETTLING_POLL_MS = 5_000
/** And otherwise: an invitation someone redeems, or another Administrator's change, shows without a reload. */
const LIST_POLL_MS = 15_000
const stateLabels: Record<ManagedAccount['state'], string> = { pending: 'Invited', active: 'Active', disabled: 'Disabled', deleting: 'Deleting' }
const stateTones: Record<ManagedAccount['state'], string> = { pending: 'checking', active: 'reachable', disabled: 'unavailable', deleting: 'unavailable' }

export function AccountsSettings({ request = api }: { request?: typeof api }) {
  const [accounts, setAccounts] = useState<AccountListEntry[] | null>(null)
  const [listError, setListError] = useState<string | null>(null)
  const [invitation, setInvitation] = useState<(IssuedInvitation & { username: string }) | null>(null)
  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      const value = decodeManagedAccounts(await request<unknown>('/api/admin/accounts', signal ? { signal } : {}))
      if (!signal?.aborted) { setAccounts(value); setListError(null) }
    } catch (failure) {
      if (!signal?.aborted) setListError(failureText(failure, 'The account list could not be read.'))
    }
  }, [request])
  useEffect(() => {
    const abort = new AbortController()
    void load(abort.signal)
    return () => abort.abort()
  }, [load])
  // The list changes without this page acting: an invited person activates, a disablement or deletion settles in the
  // background. Reread it while visible, quickly while something is still settling.
  const settling = accounts?.some(accountSettling) ?? false
  useEffect(() => {
    const abort = new AbortController()
    let skip = !document.hidden
    pollWhileVisible(async () => { if (skip) skip = false; else await load(abort.signal) }, () => settling ? SETTLING_POLL_MS : LIST_POLL_MS, abort.signal)
    return () => abort.abort()
  }, [load, settling])
  return <>
    {invitation && <InvitationLink invitation={invitation} close={() => {
      // The panel goes, and focus with it: on to the row of the account the link was for.
      const username = invitation.username
      setInvitation(null)
      requestAnimationFrame(() => (document.querySelector<HTMLElement>(`.accounts-row[data-username="${CSS.escape(username)}"] > summary`)
        ?? document.querySelector<HTMLElement>('[aria-labelledby="accounts-create-title"] input'))?.focus())
    }} />}
    <SettingsShortcuts targets={{ 'accounts-list-title': 'Manage accounts', 'accounts-audit-title': 'Audit', 'accounts-mail-title': 'Recovery mail' }} />
    <CreateAccountForm onCreated={(issued, username) => { setInvitation({ ...issued, username }); void load() }} request={request} />
    <section aria-labelledby="accounts-list-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader actions={<CountBadge count={accounts?.length ?? 0} label={`${accounts?.length ?? 0} ${accounts?.length === 1 ? 'account' : 'accounts'}`} />} title="Accounts" titleId="accounts-list-title" />
      {listError && <div className="error" role="alert"><span>{listError}</span><button onClick={keepFocusInSection(load)} type="button">Retry</button></div>}
      {accounts === null && !listError && <p className="muted" role="status">Loading accounts…</p>}
      {accounts?.length === 0 && <p className="muted">No accounts exist yet.</p>}
      {accounts && accounts.length > 0 && <ul className="accounts-list">
        {accounts.map((account) => <li key={account.id}>
          {'removed' in account
            ? <RemovedAccountRow account={account} />
            : <AccountRow account={account} onChanged={load} onInvitation={(issued) => setInvitation({ ...issued, username: account.username })} request={request} />}
        </li>)}
      </ul>}
    </section>
    <AuditList accounts={accounts} request={request} />
    <MailSettingsForm request={request} />
  </>
}

/** Whether an entry still owes work: a deletion whose files are being removed, or a disablement or deletion not yet
 * settled (`settled` and `completed` are the settlement's final phases, AccountSchema.cs). */
const accountSettling = (account: AccountListEntry) => 'removed' in account
  || (account.settlement !== null && account.settlement.phase !== 'settled' && account.settlement.phase !== 'completed')

function InvitationLink({ invitation, close }: { invitation: IssuedInvitation & { username: string }; close: () => void }) {
  const [copied, setCopied] = useState<string | null>(null)
  // The panel replaces nothing that had focus, and it is what the Administrator acts on next.
  const link = useRef<HTMLInputElement>(null)
  useEffect(() => { link.current?.focus() }, [invitation.activationUrl])
  async function copy() {
    try {
      await navigator.clipboard.writeText(invitation.activationUrl)
      setCopied('Copied.')
    } catch {
      setCopied('This browser would not copy it. Select the link and copy it by hand.')
    }
  }
  return <section aria-labelledby="accounts-invitation-title" className={`${workspaceClasses.surface} devices-created`}>
    <WorkspaceSurfaceHeader description={`Expires ${formatDateTime(invitation.expiresAt)}. This link is shown only now: anyone holding it can set this account's password, so send it privately.`}
      title={`Activation link for ${invitation.username}`} titleId="accounts-invitation-title" />
    <label>Activation link<input aria-label={`Activation link for ${invitation.username}`} onFocus={(event) => event.target.select()} readOnly ref={link} value={invitation.activationUrl} /></label>
    {copied && <p className="muted" role="status">{copied}</p>}
    <div className="form-actions">
      <button onClick={() => void copy()} type="button">Copy link</button>
      <button className="secondary-button" onClick={close} type="button">I have sent it</button>
    </div>
  </section>
}

function CreateAccountForm({ onCreated, request }: { onCreated: (issued: IssuedInvitation, username: string) => void; request: typeof api }) {
  const [username, setUsername] = useState('')
  const [displayName, setDisplayName] = useState('')
  const [role, setRole] = useState<ManagedAccount['role']>('User')
  useReportUnsavedChanges('create-account', username.trim() !== '' || displayName.trim() !== '' || role !== 'User')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  async function submit(event: FormEvent) {
    event.preventDefault()
    const restoreFocus = rememberFocus()
    setBusy(true)
    setError(null)
    try {
      const issued = decodeIssuedInvitation(await request<unknown>('/api/admin/accounts', jsonRequest({ username, displayName, role })))
      setUsername('')
      setDisplayName('')
      setRole('User')
      onCreated(issued, username)
    } catch (failure) {
      setError(failureText(failure, 'The account could not be created.'))
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }
  return <section aria-labelledby="accounts-create-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description="The new account gets its own empty space and private default agent, and a link to choose its password." title="Create an account" titleId="accounts-create-title" />
    <form onSubmit={(event) => void submit(event)}>
      <label>Username<input autoCapitalize="none" spellCheck={false} autoComplete="off" disabled={busy} maxLength={64} onChange={(event) => setUsername(event.target.value)} required value={username} /></label>
      <label>Display name<input autoComplete="off" disabled={busy} maxLength={128} onChange={(event) => setDisplayName(event.target.value)} value={displayName} /></label>
      <label>Role
        <select disabled={busy} onChange={(event) => setRole(event.target.value as ManagedAccount['role'])} value={role}>
          <option value="User">User</option>
          <option value="Administrator">Administrator</option>
        </select>
      </label>
      {error && <p className="error" role="alert">{error}</p>}
      <div className="form-actions"><button disabled={busy || username.length === 0} type="submit">{busy ? 'Creating…' : 'Create account'}</button></div>
    </form>
  </section>
}

/** Its account row is gone, so there is nothing to act on: what is left to remove, and what it waits for. */
function RemovedAccountRow({ account }: { account: RemovedAccount }) {
  return <div className="accounts-row">
    <strong>Deleted account <code className="accounts-row-id">{account.id}</code></strong>
    <span className={`status-chip ${stateTones.deleting}`}>{stateLabels.deleting}</span>
    <p className="muted" role="status">Removing its files{account.settlement.blocker ? `: waiting, ${settlementBlockerText(account.settlement.blocker)}` : '…'}</p>
  </div>
}

function AccountRow({ account, onChanged, onInvitation, request }: {
  account: ManagedAccount
  onChanged: () => Promise<void>
  onInvitation: (issued: IssuedInvitation) => void
  request: typeof api
}) {
  const { session } = useAccountSession()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const self = account.id === session.user.id
  const row = useRef<HTMLDetailsElement>(null)
  async function act(work: () => Promise<void>, fallback: string) {
    // An action often removes its own button (Disable becomes Reactivate): focus then goes to the row's summary.
    const restoreFocus = rememberFocus(() => row.current?.querySelector('summary'))
    setBusy(true)
    setError(null)
    setNotice(null)
    try {
      await work()
      // The reread list may remove the button that acted (Delete account, Disable): the row stays busy until it is
      // shown, so focus is not handed back to a button that is about to go.
      await onChanged()
    } catch (failure) {
      setError(failureText(failure, fallback))
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }
  const post = (action: string) => request<void>(accountPaths.account(account.id, action), { method: 'POST' })
  const name = account.displayName === account.username ? account.username : `${account.displayName} (${account.username})`
  // Read when the row is first opened, not for every account on the page.
  const [opened, setOpened] = useState(false)
  return <details className="accounts-row" data-username={account.username} onToggle={(event) => { if (event.currentTarget.open) setOpened(true) }} ref={row}>
    <summary>
      <Icon className="account-row-chevron" name="chevronRight" />
      <strong>{name}</strong>
      <span className={`status-chip ${stateTones[account.state]}`}>{stateLabels[account.state]}</span>
      <small className="muted">{account.role}{self ? ' · you' : ''}{account.activatedAt ? ` · activated ${formatDateTime(account.activatedAt)}` : ` · created ${formatDateTime(account.createdAt)}`}
        {account.state !== 'pending' && ` · ${account.lastSignInAt ? `last sign-in ${formatDateTime(account.lastSignInAt)}` : 'no sign-in recorded'}`}</small>
    </summary>
    <div className="accounts-row-body">
      {/* What the deployment operator's --recover-account names, when no other recovery method is left (spec 5.3). */}
      <p className="muted">Account ID <code className="accounts-row-id">{account.id}</code></p>
      {/* Whether this person can get back in alone: without it, a forgotten password is the operator's to recover. */}
      {account.state !== 'pending' && account.state !== 'deleting' && <p className="muted">
        {account.recoveryEmailConfirmed ? 'Recovery email confirmed: this account can reset a forgotten password by email.' : 'No recovery email confirmed: a forgotten password needs the deployment operator.'}</p>}
      {error && <p className="error" role="alert">{error}</p>}
      {notice && <p className="workspace-success" role="status">{notice}</p>}
      {accountSettling(account) && <p className="muted" role="status">
        {account.state === 'deleting' ? 'Deleting' : 'Stopping its work'}{account.settlement?.blocker ? `: waiting, ${settlementBlockerText(account.settlement.blocker)}` : '…'}
      </p>}
      {/* Visible, not only in the Confirm tooltip, which touch devices never show: this one cannot be undone. */}
      {account.state !== 'deleting' && <p className="muted">Delete account removes everything this account owns, for good.</p>}
      <div className="form-actions">
        {account.state === 'pending' && <>
          <button disabled={busy} onClick={() => void act(async () => { onInvitation(decodeIssuedInvitation(await request<unknown>(accountPaths.account(account.id, 'invitation'), { method: 'POST' }))) }, 'A new link could not be issued.')} type="button">Issue a new link</button>
          <ConfirmButton className="danger-button" confirmLabel="Confirm revoke invitation" disabled={busy} label={`Revoke invitation for ${account.username}`} message="Revoke this invitation? Links already sent stop working, and the account can no longer be activated until a new link is issued."
            onConfirm={() => void act(() => request<void>(accountPaths.account(account.id, 'invitation'), { method: 'DELETE' }), 'The invitation could not be revoked.')}>Revoke invitation</ConfirmButton>
        </>}
        {account.state === 'active' && <ConfirmButton className="danger-button" confirmLabel="Confirm disable" disabled={busy} label={`Disable ${account.username}`} message={`Disable ${account.username}? It is signed out, stops admitting work and cannot sign in until reactivated. Nothing is deleted.`}
          onConfirm={() => void act(() => post('disable'), 'The account could not be disabled.')}>Disable</ConfirmButton>}
        {account.state === 'disabled' && <button disabled={busy} onClick={() => void act(() => post('reactivate'), 'The account could not be reactivated.')} type="button">Reactivate</button>}
        {(account.state === 'active' || account.state === 'disabled') && <ConfirmButton className="danger-button" confirmLabel="Confirm sign out everywhere" disabled={busy} label={`Sign out ${account.username} everywhere`} message={`Sign ${account.username} out of every browser?${self ? ' That includes this one.' : ''} Durable work keeps running.`}
          onConfirm={() => void act(async () => {
            const { revoked } = await request<{ revoked: number }>(accountPaths.account(account.id, 'sessions/revoke'), { method: 'POST' })
            setNotice(`${revoked} ${revoked === 1 ? 'session' : 'sessions'} signed out.`)
          }, 'The sessions could not be signed out.')}>Sign out everywhere</ConfirmButton>}
        {account.state !== 'deleting' && <ConfirmButton confirmLabel={`Confirm make ${account.role === 'User' ? 'Administrator' : 'User'}`} disabled={busy} label={`Change role of ${account.username}`}
          message={account.role === 'User'
            ? `Make ${account.username} an Administrator? It can then manage this Harness's shared configuration and accounts, though never read another account's private content.`
            : `Make ${account.username} a User? It loses Settings, Channel Bindings and administrative tools. Its bindings stop until an active Administrator owns them.`}
          onConfirm={() => void act(() => request<void>(accountPaths.account(account.id, 'role'), jsonRequest({ role: account.role === 'User' ? 'Administrator' : 'User' }, 'PUT')), 'The role could not be changed.')}>
          Make {account.role === 'User' ? 'Administrator' : 'User'}</ConfirmButton>}
        {account.state !== 'deleting' && <ConfirmButton className="danger-button" confirmLabel="Confirm delete" disabled={busy} label={`Delete ${account.username}`}
          message={`Delete ${account.username} and everything it owns? Its work stops, then its conversations, agents, projects, files, native sign-ins and device registrations are removed for good. Nothing moves to another account, and this cannot be undone.`}
          onConfirm={() => void act(() => request<void>(accountPaths.accountRoot(account.id), { method: 'DELETE' }), 'The account could not be deleted.')}>Delete account</ConfirmButton>}
      </div>
      {/* A deleting account runs nothing and mounts nothing again, and the server refuses changes to it. */}
      {account.state !== 'deleting' && <AllowlistForm account={account} onSaved={onChanged} request={request} />}
      {account.state !== 'deleting' && opened && <RemoteRootsForm account={account} request={request} />}
    </div>
  </details>
}

/** CIDR ranges this account's execution Pod may reach besides the Internet. The server validates each range. */
function AllowlistForm({ account, onSaved, request }: { account: ManagedAccount; onSaved: () => void; request: typeof api }) {
  const saved = account.networkAllowlist.join('\n')
  const [ranges, setRanges] = useState(saved)
  // The draft follows a newly stored value, which another Administrator may have set, unless it holds unsaved edits. After
  // this form's own save it takes the stored value as the server canonicalized it.
  const [shownSaved, setShownSaved] = useState(saved)
  const [replaceOnReload, setReplaceOnReload] = useState(false)
  useReportUnsavedChanges(`allowlist:${account.id}`, ranges !== saved)
  if (shownSaved !== saved) {
    setShownSaved(saved)
    if (replaceOnReload || ranges === shownSaved) setRanges(saved)
    setReplaceOnReload(false)
  }
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState<FormStatusValue | null>(null)
  const field = useRef<HTMLTextAreaElement>(null)
  async function submit(event: FormEvent) {
    event.preventDefault()
    const restoreFocus = rememberFocus()
    setBusy(true)
    setStatus(null)
    try {
      const sent = allowlistRanges(ranges)
      await request<void>(accountPaths.account(account.id, 'network-allowlist'), jsonRequest({ ranges: sent }, 'PUT'))
      setRanges(sent.join('\n'))
      setReplaceOnReload(true)
      setStatus({ text: 'Network allowlist saved.', failed: false })
      onSaved()
      // The reread list makes the draft equal the stored value, which disables Save a moment later: to the field now.
      requestAnimationFrame(() => setTimeout(() => field.current?.focus(), 0))
    } catch (failure) {
      setStatus({ text: failureText(failure, 'The allowlist could not be saved.'), failed: true })
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }
  return <form onSubmit={(event) => void submit(event)}>
    <label>Network allowlist
      <textarea aria-describedby={`allowlist-help-${account.id}`} disabled={busy} onChange={(event) => { setRanges(event.target.value); setReplaceOnReload(false) }} ref={field} rows={Math.max(2, ranges.split('\n').length)} spellCheck={false} value={ranges} />
    </label>
    <small className="muted" id={`allowlist-help-${account.id}`}>One CIDR range a line, such as 192.168.20.0/24. Empty means Internet only. Other accounts, Harness itself and cluster services stay blocked whatever is listed.</small>
    <FormStatus status={status} />
    <div className="form-actions"><button disabled={busy || ranges === saved} type="submit">{busy ? 'Saving…' : 'Save allowlist'}</button></div>
  </form>
}

/** Where this account may create projects on NFS or SMB (spec 12.3). The server validates each root and refuses overlap with another account. */
function RemoteRootsForm({ account, request }: { account: ManagedAccount; request: typeof api }) {
  const [saved, setSaved] = useState<string | null>(null)
  const [attempt, setAttempt] = useState(0)
  const [lines, setLines] = useState('')
  useReportUnsavedChanges(`remote-roots:${account.id}`, saved !== null && lines !== saved)
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState<FormStatusValue | null>(null)
  const field = useRef<HTMLTextAreaElement>(null)
  useEffect(() => {
    const abort = new AbortController()
    request<unknown>(remoteRootPaths.account(account.id), { signal: abort.signal }).then((value) => {
      if (abort.signal.aborted) return
      const text = decodeRemoteRoots(value).map(remoteRootLine).join('\n')
      setSaved(text)
      setLines(text)
    }).catch((failure: unknown) => { if (!abort.signal.aborted) setStatus({ text: failureText(failure, 'The remote roots could not be read.'), failed: true }) })
    return () => abort.abort()
  }, [account.id, request, attempt])
  async function submit(event: FormEvent) {
    event.preventDefault()
    const parsed = parseRemoteRootLines(lines)
    if ('error' in parsed) {
      setStatus({ text: parsed.error, failed: true })
      field.current?.focus()
      return
    }
    const restoreFocus = rememberFocus()
    setBusy(true)
    setStatus(null)
    try {
      const text = decodeRemoteRoots(await request<unknown>(remoteRootPaths.account(account.id), jsonRequest({ roots: parsed.roots }, 'PUT')))
        .map(remoteRootLine).join('\n')
      setSaved(text)
      setLines(text)
      setStatus({ text: 'Remote roots saved.', failed: false })
    } catch (failure) {
      setStatus({ text: failureText(failure, 'The remote roots could not be saved.'), failed: true })
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }
  return <form onSubmit={(event) => void submit(event)}>
    <label>Remote roots
      <textarea aria-describedby={`remote-roots-help-${account.id}`} disabled={busy || saved === null} onChange={(event) => setLines(event.target.value)}
        placeholder="nas.lan:/exports/alice" ref={field} rows={Math.max(2, lines.split('\n').length)} spellCheck={false} value={lines} />
    </label>
    <small className="muted" id={`remote-roots-help-${account.id}`}>Where this account may create projects on a share, one a line: <code>nas.lan:/exports/alice</code> for
      NFS or <code>//files.lan/projects/alice</code> for SMB. Two accounts’ roots cannot overlap, since the share sees the same machine for both. Removing a
      root unmounts the projects it covered.</small>
    <FormStatus status={status} />
    {saved === null && (status?.failed ? <button type="button" onClick={() => { setStatus(null); setAttempt(value => value + 1) }}>Retry remote roots</button>
      : <p className="muted" role="status">Loading remote roots…</p>)}
    <div className="form-actions"><button disabled={busy || saved === null || lines === saved} type="submit">{busy ? 'Saving…' : 'Save remote roots'}</button></div>
  </form>
}

/** Read when first opened, like an account row's remote roots: most visits to Accounts never look at it. */
function AuditList({ accounts, request }: { accounts: AccountListEntry[] | null; request: typeof api }) {
  const [opened, setOpened] = useState(false)
  const [entries, setEntries] = useState<AuditEntry[] | null>(null)
  const [more, setMore] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [area, setArea] = useState('')
  const [account, setAccount] = useState('')
  const read = useCallback(async (before: number | null, signal?: AbortSignal) => {
    setBusy(true)
    try {
      const page = decodeAuditEntries(await request<unknown>(auditQuery(AUDIT_PAGE, before, area, account), signal ? { signal } : {}))
      if (signal?.aborted) return
      setEntries((current) => before === null ? page : [...current ?? [], ...page])
      setMore(page.length === AUDIT_PAGE)
      setError(null)
    } catch (failure) {
      if (!signal?.aborted) setError(failureText(failure, 'The audit list could not be read.'))
    } finally {
      if (!signal?.aborted) setBusy(false)
    }
  }, [account, area, request])
  // Also when a filter changes: `read` is new then, and the list starts again from the newest matching event.
  // An older page still on its way belongs to the filters it was asked with, so a filter change ends it too.
  const older = useRef<AbortController | null>(null)
  useEffect(() => {
    if (!opened) return
    const abort = new AbortController()
    void read(null, abort.signal)
    return () => { abort.abort(); older.current?.abort() }
  }, [opened, read])
  const summary = useRef<HTMLElement>(null)
  const readOlder = (before: number) => {
    older.current = new AbortController()
    // The last page takes the button away: focus then goes to the list's heading row.
    const restoreFocus = rememberFocus(() => summary.current)
    void read(before, older.current.signal).finally(restoreFocus)
  }
  // An account the list names reads as its username; any other (removed, or the list not loaded) by its ID.
  const usernames = new Map(accounts?.flatMap((account) => 'removed' in account ? [] : [[account.id, account.username] as const]))
  const who = (id: string | null, none: string) => id === null ? none : usernames.get(id) ?? <code>{id}</code>
  return <details className={`${workspaceClasses.surface} accounts-audit`} onToggle={(event) => { if (event.currentTarget.open) setOpened(true) }}>
    <summary id="accounts-audit-title" ref={summary}><strong>Audit</strong> <small className="muted">Who changed what, without content</small></summary>
    <div className="accounts-audit-filters">
      <label>Area
        <select onChange={(event) => setArea(event.target.value)} value={area}>
          <option value="">All areas</option>
          {auditAreas.map((item) => <option key={item.value} value={item.value}>{item.label}</option>)}
        </select>
      </label>
      <label>Account
        <select onChange={(event) => setAccount(event.target.value)} value={account}>
          <option value="">All accounts</option>
          {accounts?.flatMap((item) => 'removed' in item ? [] : [<option key={item.id} value={item.id}>{item.username}</option>])}
        </select>
      </label>
    </div>
    {error && <div className="error" role="alert"><span>{error}</span><button onClick={() => { const restoreFocus = rememberFocus(() => summary.current); void read(null).finally(restoreFocus) }} type="button">Retry</button></div>}
    {entries === null && !error && <p className="muted" role="status">Loading audit events…</p>}
    {entries?.length === 0 && <p className="muted">{area || account ? 'No audit events match these filters.' : 'No audit events are recorded yet.'}</p>}
    {entries && entries.length > 0 && <table className="devices-table">
      <caption className="visually-hidden">Account audit events, newest first</caption>
      <thead><tr><th scope="col">When</th><th scope="col">Action</th><th scope="col">Outcome</th><th scope="col">Actor</th><th scope="col">Target</th></tr></thead>
      <tbody>{entries.map((entry) => <tr key={entry.id}>
        <td data-label="When">{formatDateTime(entry.at)}</td>
        <td data-label="Action"><code>{entry.action}</code></td>
        <td data-label="Outcome">{entry.outcome}</td>
        <td data-label="Actor">{who(entry.actorUserId, 'system')}</td>
        <td data-label="Target">{who(entry.targetUserId, 'none')}</td>
      </tr>)}</tbody>
    </table>}
    {more && entries && <div className="form-actions"><button disabled={busy} onClick={() => readOlder(entries.at(-1)!.id)} type="button">{busy ? 'Loading…' : 'Show older events'}</button></div>}
  </details>
}

function MailSettingsForm({ request }: { request: typeof api }) {
  const { controller } = useAccountSession()
  const [attempt, setAttempt] = useState(0)
  const [settings, setSettings] = useState<MailSettings | null>(null)
  const [host, setHost] = useState('')
  const [port, setPort] = useState('587')
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [fromAddress, setFromAddress] = useState('')
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState<FormStatusValue | null>(null)
  // Dirty against what was loaded; a typed password always counts (it is never loaded).
  useReportUnsavedChanges('mail-settings', settings !== null && (host !== (settings.host ?? '') || port !== String(settings.port ?? 587)
    || username !== (settings.username ?? '') || fromAddress !== (settings.fromAddress ?? '') || password !== ''))
  const load = useCallback(async (signal?: AbortSignal, acknowledged = false) => {
    try {
      const value = decodeMailSettings(await request<unknown>('/api/admin/mail-settings', signal ? { signal } : {}))
      if (signal?.aborted) return false
      setSettings(value)
      setHost(value.host ?? '')
      setPort(String(value.port ?? 587))
      setUsername(value.username ?? '')
      setFromAddress(value.fromAddress ?? '')
      setPassword('')
      return true
    } catch (failure) {
      if (!signal?.aborted) {
        setSettings(null)
        const detail = failureText(failure, 'Mail settings could not be read.')
        setStatus({ text: acknowledged ? `The mail change was accepted, but the saved settings could not be verified. ${detail}` : detail, failed: true })
      }
      return false
    }
  }, [request])
  useEffect(() => {
    const abort = new AbortController()
    void load(abort.signal)
    return () => abort.abort()
  }, [load, attempt])
  async function act(work: () => Promise<void>, done: string, fallback: string) {
    const restoreFocus = rememberFocus()
    setBusy(true)
    setStatus(null)
    // A test's result was about the settings as they were saved then.
    setTestStatus(null)
    try {
      await work()
      setPassword('')
      const verified = await load(undefined, true)
      // Whether Login offers "Forgot password?" and Account offers a recovery address follows this.
      await controller.revalidate()
      if (verified) setStatus({ text: done, failed: false })
    } catch (failure) {
      setStatus({ text: failureText(failure, fallback), failed: true })
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }
  function submit(event: FormEvent) {
    event.preventDefault()
    void act(() => request<void>('/api/admin/mail-settings', jsonRequest({ host, port: Number(port), username: username || null, password: password || null, fromAddress }, 'PUT')),
      'Mail settings saved. Send a test message below to check that they work.', 'Mail settings could not be saved.')
  }
  // Recovery mail is sent after its request returns and a failure is only logged, so the test is the one way to see these settings work.
  const [testTo, setTestTo] = useState('')
  const [testing, setTesting] = useState(false)
  const [testStatus, setTestStatus] = useState<FormStatusValue | null>(null)
  async function sendTest(event: FormEvent) {
    event.preventDefault()
    const restoreFocus = rememberFocus()
    setTesting(true)
    setTestStatus(null)
    try {
      await request<void>('/api/admin/mail-settings/test', jsonRequest({ to: testTo }))
      setTestStatus({ text: `The mail server accepted a test message for ${testTo}. Check that it arrives.`, failed: false })
    } catch (failure) {
      setTestStatus({ text: failureText(failure, 'The test message could not be sent.'), failed: true })
    } finally {
      setTesting(false)
      restoreFocus()
    }
  }
  const unsaved = settings !== null && settings.configured
    && (host !== (settings.host ?? '') || port !== String(settings.port ?? 587) || username !== (settings.username ?? '') || fromAddress !== (settings.fromAddress ?? '') || password !== '')
  return <section aria-labelledby="accounts-mail-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description="Optional. With a server here, people can confirm a recovery address and reset a forgotten password by email." title="Email recovery (SMTP)" titleId="accounts-mail-title"
      meta={settings ? (settings.configured ? 'Configured' : 'Not configured') : undefined} />
    {!settings ? <>
      <FormStatus status={status} />
      {status?.failed ? <button type="button" disabled={busy} onClick={() => { setStatus(null); setAttempt(value => value + 1) }}>Retry mail settings</button>
        : <p className="muted" role="status">Loading mail settings…</p>}
    </> : <form onSubmit={submit}>
      <label>SMTP host<input autoComplete="off" disabled={busy} onChange={(event) => setHost(event.target.value)} required value={host} /></label>
      <label>Port<input disabled={busy} max={65535} min={1} onChange={(event) => setPort(event.target.value)} required type="number" value={port} /></label>
      <label>Username<input autoCapitalize="none" spellCheck={false} autoComplete="off" disabled={busy} onChange={(event) => setUsername(event.target.value)} value={username} /></label>
      <label>Password<input autoComplete="new-password" disabled={busy} onChange={(event) => setPassword(event.target.value)} placeholder={settings?.hasPassword ? 'Saved. Leave blank to keep it.' : undefined} type="password" value={password} /></label>
      <label>Sender address<input autoComplete="off" disabled={busy} onChange={(event) => setFromAddress(event.target.value)} required type="email" value={fromAddress} /></label>
      <FormStatus status={status} />
      <div className="form-actions">
        <button disabled={busy || testing || !host || !fromAddress} type="submit">{busy ? 'Saving…' : 'Save mail settings'}</button>
        {settings?.configured && <ConfirmButton className="danger-button" confirmLabel="Confirm remove" disabled={busy || testing} message="Remove mail settings? Password reset by email stops working."
          onConfirm={() => void act(() => request<void>('/api/admin/mail-settings', { method: 'DELETE' }), 'Mail settings removed.', 'Mail settings could not be removed.')}>Remove</ConfirmButton>}
      </div>
    </form>}
    {settings?.configured && <form className="accounts-mail-test" onSubmit={(event) => void sendTest(event)}>
      <label>Send a test message to<input aria-describedby="accounts-mail-test-help" autoComplete="email" disabled={testing || busy} maxLength={254} onChange={(event) => setTestTo(event.target.value)} required type="email" value={testTo} /></label>
      <small className="muted" id="accounts-mail-test-help">Uses the saved settings{unsaved ? ', not the unsaved changes above' : ''}, and waits up to 30 seconds for the mail server’s answer.</small>
      <FormStatus status={testStatus} />
      <div className="form-actions"><button className="secondary-button" disabled={testing || busy || testTo.length === 0} type="submit">{testing ? 'Sending…' : 'Send test message'}</button></div>
    </form>}
  </section>
}
