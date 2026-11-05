// Settings → Accounts (spec 5.4, 14.5): administration over metadata. No route used here can read an account's
// private content. An activation link appears once, from memory, and is never stored.
import { useCallback, useEffect, useState, type FormEvent } from 'react'
import { useAccountSession } from './AccountSessionContext.ts'
import {
  accountPaths,
  allowlistRanges,
  decodeAuditEntries,
  decodeIssuedInvitation,
  decodeMailSettings,
  decodeManagedAccounts,
  type AuditEntry,
  type AccountListEntry,
  type IssuedInvitation,
  type MailSettings,
  type ManagedAccount,
  type RemovedAccount,
} from './accountApi.ts'
import { api, failureText, jsonRequest } from './appApi.ts'
import { ConfirmButton, CountBadge, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'

const AUDIT_PAGE = 100
const when = (value: string): string => new Date(value).toLocaleString()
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
  return <>
    {invitation && <InvitationLink close={() => setInvitation(null)} invitation={invitation} />}
    <CreateAccountForm onCreated={(issued, username) => { setInvitation({ ...issued, username }); void load() }} request={request} />
    <section aria-labelledby="accounts-list-title" className={workspaceClasses.surface}>
      <WorkspaceSurfaceHeader actions={<CountBadge count={accounts?.length ?? 0} label={`${accounts?.length ?? 0} accounts`} />} title="Accounts" titleId="accounts-list-title" />
      {listError && <div className="error" role="alert"><span>{listError}</span><button onClick={() => void load()} type="button">Retry</button></div>}
      {accounts === null && !listError && <p className="muted" role="status">Loading accounts…</p>}
      {accounts?.length === 0 && <p className="muted">No accounts exist yet.</p>}
      {accounts && accounts.length > 0 && <ul className="accounts-list">
        {accounts.map((account) => <li key={account.id}>
          {'removed' in account
            ? <RemovedAccountRow account={account} />
            : <AccountRow account={account} onChanged={() => void load()} onInvitation={(issued) => setInvitation({ ...issued, username: account.username })} request={request} />}
        </li>)}
      </ul>}
    </section>
    <AuditList request={request} />
    <MailSettingsForm request={request} />
  </>
}

function InvitationLink({ invitation, close }: { invitation: IssuedInvitation & { username: string }; close: () => void }) {
  const [copied, setCopied] = useState<string | null>(null)
  async function copy() {
    try {
      await navigator.clipboard.writeText(invitation.activationUrl)
      setCopied('Copied.')
    } catch {
      setCopied('This browser would not copy it. Select the link and copy it by hand.')
    }
  }
  return <section aria-labelledby="accounts-invitation-title" className={`${workspaceClasses.surface} devices-created`}>
    <WorkspaceSurfaceHeader description={`Expires ${when(invitation.expiresAt)}. This link is shown only now: anyone holding it can set this account's password, so send it privately.`}
      title={`Activation link for ${invitation.username}`} titleId="accounts-invitation-title" />
    <label>Activation link<input aria-label={`Activation link for ${invitation.username}`} onFocus={(event) => event.target.select()} readOnly value={invitation.activationUrl} /></label>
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
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  async function submit(event: FormEvent) {
    event.preventDefault()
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
    }
  }
  return <section aria-labelledby="accounts-create-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description="The new account gets its own empty space and private default agent, and a link to choose its password." title="Create an account" titleId="accounts-create-title" />
    <form onSubmit={(event) => void submit(event)}>
      <label>Username<input autoComplete="off" disabled={busy} maxLength={64} onChange={(event) => setUsername(event.target.value)} required value={username} /></label>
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
    <p className="muted" role="status">Removing its files{account.settlement.blocker ? `: waiting (${account.settlement.blocker})` : '…'}</p>
  </div>
}

function AccountRow({ account, onChanged, onInvitation, request }: {
  account: ManagedAccount
  onChanged: () => void
  onInvitation: (issued: IssuedInvitation) => void
  request: typeof api
}) {
  const { session } = useAccountSession()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const self = account.id === session.user.id
  async function act(work: () => Promise<void>, fallback: string) {
    setBusy(true)
    setError(null)
    setNotice(null)
    try {
      await work()
      onChanged()
    } catch (failure) {
      setError(failureText(failure, fallback))
    } finally {
      setBusy(false)
    }
  }
  const post = (action: string) => request<void>(accountPaths.account(account.id, action), { method: 'POST' })
  const name = account.displayName === account.username ? account.username : `${account.displayName} (${account.username})`
  return <details className="accounts-row">
    <summary>
      <strong>{name}</strong>
      <span className={`status-chip ${stateTones[account.state]}`}>{stateLabels[account.state]}</span>
      <small className="muted">{account.role}{self ? ' · you' : ''}{account.activatedAt ? ` · activated ${when(account.activatedAt)}` : ` · created ${when(account.createdAt)}`}</small>
    </summary>
    <div className="accounts-row-body">
      {/* What the deployment operator's --recover-account names, when no other recovery method is left (spec 5.3). */}
      <p className="muted">Account ID <code className="accounts-row-id">{account.id}</code></p>
      {error && <p className="error" role="alert">{error}</p>}
      {notice && <p className="workspace-success" role="status">{notice}</p>}
      {account.settlement && account.settlement.phase !== 'settled' && <p className="muted" role="status">
        {account.state === 'deleting' ? 'Deleting' : 'Stopping its work'}{account.settlement.blocker ? `: waiting (${account.settlement.blocker})` : '…'}
      </p>}
      <div className="form-actions">
        {account.state === 'pending' && <>
          <button disabled={busy} onClick={() => void act(async () => { onInvitation(decodeIssuedInvitation(await request<unknown>(accountPaths.account(account.id, 'invitation'), { method: 'POST' }))) }, 'A new link could not be issued.')} type="button">Issue a new link</button>
          <ConfirmButton className="danger-button" confirmLabel="Confirm revoke invitation" disabled={busy} label={`Revoke invitation for ${account.username}`} message="Revoke this invitation? Links already sent stop working, and the account can no longer be activated until a new link is issued."
            onConfirm={() => void act(() => request<void>(accountPaths.account(account.id, 'invitation'), { method: 'DELETE' }), 'The invitation could not be revoked.')}>Revoke invitation</ConfirmButton>
        </>}
        {account.state === 'active' && <ConfirmButton className="danger-button" confirmLabel="Confirm disable" disabled={busy} label={`Disable ${account.username}`} message={`Disable ${account.username}? It is signed out, stops admitting work and cannot sign in until reactivated. Nothing is deleted.`}
          onConfirm={() => void act(() => post('disable'), 'The account could not be disabled.')}>Disable</ConfirmButton>}
        {account.state === 'disabled' && <button disabled={busy} onClick={() => void act(() => post('reactivate'), 'The account could not be reactivated.')} type="button">Reactivate</button>}
        {account.state !== 'pending' && <ConfirmButton className="danger-button" confirmLabel="Confirm end sessions" disabled={busy} label={`End all sessions of ${account.username}`} message={`End every browser session of ${account.username}?${self ? ' That includes this one.' : ''} Durable work keeps running.`}
          onConfirm={() => void act(async () => {
            const { revoked } = await request<{ revoked: number }>(accountPaths.account(account.id, 'sessions/revoke'), { method: 'POST' })
            setNotice(`${revoked} ${revoked === 1 ? 'session' : 'sessions'} ended.`)
          }, 'The sessions could not be ended.')}>End all sessions</ConfirmButton>}
        <ConfirmButton confirmLabel={`Confirm make ${account.role === 'User' ? 'Administrator' : 'User'}`} disabled={busy} label={`Change role of ${account.username}`}
          message={account.role === 'User'
            ? `Make ${account.username} an Administrator? It can then manage this Harness's shared configuration and accounts, though never read another account's private content.`
            : `Make ${account.username} a User? It loses Settings, Channel Bindings and administrative tools. Its bindings stop until an active Administrator owns them.`}
          onConfirm={() => void act(() => request<void>(accountPaths.account(account.id, 'role'), jsonRequest({ role: account.role === 'User' ? 'Administrator' : 'User' }, 'PUT')), 'The role could not be changed.')}>
          Make {account.role === 'User' ? 'Administrator' : 'User'}</ConfirmButton>
        {account.state !== 'deleting' && <ConfirmButton className="danger-button" confirmLabel="Confirm delete" disabled={busy} label={`Delete ${account.username}`}
          message={`Delete ${account.username} and everything it owns? Its work stops, then its conversations, agents, projects, files, native sign-ins and device registrations are removed for good. Nothing moves to another account, and this cannot be undone.`}
          onConfirm={() => void act(() => request<void>(accountPaths.accountRoot(account.id), { method: 'DELETE' }), 'The account could not be deleted.')}>Delete account</ConfirmButton>}
      </div>
      <AllowlistForm account={account} onSaved={onChanged} request={request} />
    </div>
  </details>
}

/** CIDR ranges this account's execution Pod may reach besides the Internet. The server validates each range. */
function AllowlistForm({ account, onSaved, request }: { account: ManagedAccount; onSaved: () => void; request: typeof api }) {
  const saved = account.networkAllowlist.join('\n')
  const [ranges, setRanges] = useState(saved)
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState<{ text: string; failed: boolean } | null>(null)
  async function submit(event: FormEvent) {
    event.preventDefault()
    setBusy(true)
    setStatus(null)
    try {
      await request<void>(accountPaths.account(account.id, 'network-allowlist'), jsonRequest({ ranges: allowlistRanges(ranges) }, 'PUT'))
      setStatus({ text: 'Network allowlist saved.', failed: false })
      onSaved()
    } catch (failure) {
      setStatus({ text: failureText(failure, 'The allowlist could not be saved.'), failed: true })
    } finally {
      setBusy(false)
    }
  }
  return <form onSubmit={(event) => void submit(event)}>
    <label>Network allowlist
      <textarea aria-describedby={`allowlist-help-${account.id}`} disabled={busy} onChange={(event) => setRanges(event.target.value)} rows={Math.max(2, ranges.split('\n').length)} spellCheck={false} value={ranges} />
    </label>
    <small className="muted" id={`allowlist-help-${account.id}`}>One CIDR range a line, such as 192.168.20.0/24. Empty means Internet only. Other accounts, Harness itself and cluster services stay blocked whatever is listed.</small>
    {status && (status.failed ? <p className="error" role="alert">{status.text}</p> : <p className="workspace-success" role="status">{status.text}</p>)}
    <div className="form-actions"><button disabled={busy || ranges === saved} type="submit">{busy ? 'Saving…' : 'Save allowlist'}</button></div>
  </form>
}

function AuditList({ request }: { request: typeof api }) {
  const [entries, setEntries] = useState<AuditEntry[] | null>(null)
  const [more, setMore] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const read = useCallback(async (before: number | null, signal?: AbortSignal) => {
    setBusy(true)
    try {
      const query = new URLSearchParams({ limit: String(AUDIT_PAGE) })
      if (before !== null) query.set('before', String(before))
      const page = decodeAuditEntries(await request<unknown>(`/api/admin/audit?${query}`, signal ? { signal } : {}))
      if (signal?.aborted) return
      setEntries((current) => before === null ? page : [...current ?? [], ...page])
      setMore(page.length === AUDIT_PAGE)
      setError(null)
    } catch (failure) {
      if (!signal?.aborted) setError(failureText(failure, 'The audit list could not be read.'))
    } finally {
      if (!signal?.aborted) setBusy(false)
    }
  }, [request])
  useEffect(() => {
    const abort = new AbortController()
    void read(null, abort.signal)
    return () => abort.abort()
  }, [read])
  return <details className={`${workspaceClasses.surface} accounts-audit`}>
    <summary><strong>Audit</strong> <small className="muted">Who changed what, without content</small></summary>
    {error && <div className="error" role="alert"><span>{error}</span><button onClick={() => void read(null)} type="button">Retry</button></div>}
    {entries === null && !error && <p className="muted" role="status">Loading audit events…</p>}
    {entries?.length === 0 && <p className="muted">No audit events are recorded yet.</p>}
    {entries && entries.length > 0 && <table className="devices-table">
      <caption className="visually-hidden">Account audit events, newest first</caption>
      <thead><tr><th scope="col">When</th><th scope="col">Action</th><th scope="col">Outcome</th><th scope="col">Actor</th><th scope="col">Target</th></tr></thead>
      <tbody>{entries.map((entry) => <tr key={entry.id}>
        <td data-label="When">{when(entry.at)}</td>
        <td data-label="Action"><code>{entry.action}</code></td>
        <td data-label="Outcome">{entry.outcome}</td>
        <td data-label="Actor"><code>{entry.actorUserId ?? 'system'}</code></td>
        <td data-label="Target"><code>{entry.targetUserId ?? 'none'}</code></td>
      </tr>)}</tbody>
    </table>}
    {more && entries && <div className="form-actions"><button disabled={busy} onClick={() => void read(entries.at(-1)!.id)} type="button">{busy ? 'Loading…' : 'Show older events'}</button></div>}
  </details>
}

function MailSettingsForm({ request }: { request: typeof api }) {
  const { controller } = useAccountSession()
  const [settings, setSettings] = useState<MailSettings | null>(null)
  const [host, setHost] = useState('')
  const [port, setPort] = useState('587')
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [fromAddress, setFromAddress] = useState('')
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState<{ text: string; failed: boolean } | null>(null)
  const load = useCallback(async (signal?: AbortSignal) => {
    try {
      const value = decodeMailSettings(await request<unknown>('/api/admin/mail-settings', signal ? { signal } : {}))
      if (signal?.aborted) return
      setSettings(value)
      setHost(value.host ?? '')
      setPort(String(value.port ?? 587))
      setUsername(value.username ?? '')
      setFromAddress(value.fromAddress ?? '')
      setPassword('')
    } catch (failure) {
      if (!signal?.aborted) setStatus({ text: failureText(failure, 'Mail settings could not be read.'), failed: true })
    }
  }, [request])
  useEffect(() => {
    const abort = new AbortController()
    void load(abort.signal)
    return () => abort.abort()
  }, [load])
  async function act(work: () => Promise<void>, done: string, fallback: string) {
    setBusy(true)
    setStatus(null)
    try {
      await work()
      await load()
      // Whether Login offers "Forgot password?" and Account offers a recovery address follows this.
      await controller.revalidate()
      setStatus({ text: done, failed: false })
    } catch (failure) {
      setStatus({ text: failureText(failure, fallback), failed: true })
    } finally {
      setBusy(false)
    }
  }
  function submit(event: FormEvent) {
    event.preventDefault()
    void act(() => request<void>('/api/admin/mail-settings', jsonRequest({ host, port: Number(port), username: username || null, password: password || null, fromAddress }, 'PUT')),
      'Mail settings saved.', 'Mail settings could not be saved.')
  }
  return <section aria-labelledby="accounts-mail-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description="Optional. With a server here, people can confirm a recovery address and reset a forgotten password by email." title="Email recovery (SMTP)" titleId="accounts-mail-title"
      meta={settings ? (settings.configured ? 'Configured' : 'Not configured') : undefined} />
    <form onSubmit={submit}>
      <label>SMTP host<input autoComplete="off" disabled={busy} onChange={(event) => setHost(event.target.value)} required value={host} /></label>
      <label>Port<input disabled={busy} max={65535} min={1} onChange={(event) => setPort(event.target.value)} required type="number" value={port} /></label>
      <label>Username<input autoComplete="off" disabled={busy} onChange={(event) => setUsername(event.target.value)} value={username} /></label>
      <label>Password<input autoComplete="new-password" disabled={busy} onChange={(event) => setPassword(event.target.value)} placeholder={settings?.hasPassword ? 'Saved. Leave blank to keep it.' : undefined} type="password" value={password} /></label>
      <label>Sender address<input autoComplete="off" disabled={busy} onChange={(event) => setFromAddress(event.target.value)} required type="email" value={fromAddress} /></label>
      {status && (status.failed ? <p className="error" role="alert">{status.text}</p> : <p className="workspace-success" role="status">{status.text}</p>)}
      <div className="form-actions">
        <button disabled={busy || !host || !fromAddress} type="submit">{busy ? 'Saving…' : 'Save mail settings'}</button>
        {settings?.configured && <ConfirmButton className="danger-button" confirmLabel="Confirm remove" disabled={busy} message="Remove mail settings? Password reset by email stops working."
          onConfirm={() => void act(() => request<void>('/api/admin/mail-settings', { method: 'DELETE' }), 'Mail settings removed.', 'Mail settings could not be removed.')}>Remove</ConfirmButton>}
      </div>
    </form>
  </section>
}
