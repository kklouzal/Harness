// Account → MCP servers (docs/mcp.md#per-account-credentials): the signed-in account's own credential or sign-in for
// each MCP server an Administrator set to per-account credentials. Every role has it; it shows only this account's
// state and never a server's address. Values are write-only.
import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { latestRequestGuard } from './appState.ts'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import { ConfirmButton, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { CredentialHeaderRows } from './CredentialFields.tsx'
import { formatDateTime, formatTime } from './dateTime.ts'
import { catchDroppedFocus, keepFocusInSection, keepingFocus } from './focusRestore.ts'
import { emptyCredentialHeaders, MAX_CREDENTIAL_TOKEN, type CredentialHeaderDraft } from './httpCredential.ts'
import { mcpPaths, openMcpBrowserPage } from './mcp.ts'
import {
  MCP_MAX_CALLBACK_URL, MCP_STATUS_POLL_MILLISECONDS, mcpAccountCredentialBody, mcpStatusLabel, mcpStatusTone,
  readMcpAccountOAuthStart, readMcpAccountServerList, readMcpAccountServerResult, type McpAccountServer,
} from './mcpRegistry.ts'
import { useReportUnsavedChanges } from './settingsDirty.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { pollWhileVisible } from './visiblePolling.ts'

/** What the account's own credential is called for this server. */
const noun = (server: McpAccountServer) => server.authKind === 'oauth' ? 'sign-in' : server.authKind === 'bearer' ? 'token' : 'headers'

/** The state chip: this account's own connection once it has a credential, otherwise what is missing. */
export function mcpAccountState(server: McpAccountServer): { label: string; tone: string } {
  if (!server.enabled) return { label: 'Disabled', tone: 'unavailable' }
  if (!server.credential.configured) return { label: server.authKind === 'oauth' ? 'Needs your sign-in' : 'Needs your credential', tone: 'checking' }
  if (server.status === null) return { label: server.authKind === 'oauth' ? 'Signed in' : 'Credential saved', tone: 'reachable' }
  return { label: mcpStatusLabel(server.status), tone: mcpStatusTone(server.status) }
}

export function McpAccountPanel({ request = api }: { request?: typeof api }) {
  const [servers, setServers] = useState<McpAccountServer[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const lifetime = useRef<AbortController | null>(null)
  const generation = useRef(0)
  const updatedDuringRead = useRef<Set<string> | null>(null)
  const load = useCallback(async (signal: AbortSignal) => {
    const isCurrent = latestRequestGuard(generation, signal)
    const updated = new Set<string>()
    updatedDuringRead.current = updated
    try {
      const next = readMcpAccountServerList(await request<unknown>(mcpPaths.accountCredentials, { signal }))
      if (!isCurrent()) return
      // Preserve only the rows changed after this read began. Another server's
      // removal or completed sign-in still has to reach the panel.
      setServers(current => {
        if (!current || !updated.size) return next
        const newer = new Map(current.filter(row => updated.has(row.serverId)).map(row => [row.serverId, row]))
        return next.map(row => {
          const saved = newer.get(row.serverId)
          return saved && saved.revision >= row.revision ? saved : row
        })
      })
      setError(null)
    } catch (failure) {
      if (isCurrent()) setError(failureText(failure, 'Your MCP servers could not be read.'))
    } finally {
      if (updatedDuringRead.current === updated) updatedDuringRead.current = null
    }
  }, [request])
  useEffect(() => {
    const controller = new AbortController()
    lifetime.current = controller
    void load(controller.signal)
    return () => controller.abort()
  }, [load])
  const adopt = (server: McpAccountServer) => {
    // A poll started before a save or cancellation must not reinstate the old status.
    updatedDuringRead.current?.add(server.serverId)
    setServers(current => current?.map(item => item.serverId === server.serverId && item.revision <= server.revision ? server : item) ?? current)
  }
  // A sign-in finishes in another tab: the list is read again while one waits.
  const waiting = servers?.some(server => server.oauth?.pendingFlow) ?? false
  useEffect(() => {
    if (!waiting) return
    const controller = new AbortController()
    pollWhileVisible(() => load(controller.signal), () => MCP_STATUS_POLL_MILLISECONDS, controller.signal)
    return () => controller.abort()
  }, [waiting, load])

  return <section aria-labelledby="account-mcp-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader title="Your MCP sign-ins" titleId="account-mcp-title"
      description="Your agents use only your credentials for these servers. Harness stores them encrypted and never displays them again." />
    {error && <div className="error" role="alert"><span>{error}</span>
      <button onClick={keepFocusInSection(async () => { if (lifetime.current) await load(lifetime.current.signal) })} type="button">Retry</button></div>}
    {servers === null && !error && <p className="muted" role="status">Loading your MCP servers…</p>}
    {servers?.length === 0 && <p className="muted">No MCP server needs your own credentials. To choose tools from shared servers, open MCP in a conversation.</p>}
    {servers && servers.length > 0 && <ul className="mcp-account-servers" aria-label="MCP servers with per-account credentials">
      {servers.map(server => <McpAccountServerRow key={server.serverId} onChanged={adopt} request={request} server={server}
        onReload={() => lifetime.current && void load(lifetime.current.signal)} />)}
    </ul>}
  </section>
}

function McpAccountServerRow({ server, request, onChanged, onReload }: {
  server: McpAccountServer
  request: typeof api
  onChanged: (server: McpAccountServer) => void
  onReload: () => void
}) {
  const id = useId()
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState<{ text: string; failed: boolean } | null>(null)
  const [editing, setEditing] = useState(false)
  const [token, setToken] = useState('')
  const [headers, setHeaders] = useState<CredentialHeaderDraft[]>(emptyCredentialHeaders)
  const [fieldError, setFieldError] = useState<string | null>(null)
  const [authorization, setAuthorization] = useState<{ url: string; flowId: string | null } | null>(null)
  const [pasting, setPasting] = useState(false)
  const [pasted, setPasted] = useState('')
  // A typed token, header or pasted address is asked about before another panel or view replaces this one.
  const enteredCredential = token !== '' || headers.some(header => header.name.trim() !== '' || header.value !== '')
  useReportUnsavedChanges(`mcp-credential:${server.serverId}`, enteredCredential || pasted.trim() !== '')
  const state = mcpAccountState(server)
  const configured = server.credential.configured
  const pending = server.oauth?.pendingFlow ?? null
  const authorizationUrl = authorization?.flowId === pending?.flowId ? authorization?.url : null
  // Another server's OAuth poll can also report a change to this server. Never
  // submit a credential typed for the old configuration against the new revision.
  const [revision, setRevision] = useState(server.revision)
  if (revision !== server.revision) {
    setRevision(server.revision)
    setEditing(false)
    setFieldError(null)
    if (enteredCredential) {
      setToken(''); setHeaders(emptyCredentialHeaders())
      setNotice({ text: `The settings for ${server.name} changed. Check the server and enter your credential again.`, failed: true })
    }
  }
  // A sign-in that was waiting and no longer is has finished, one way or the other.
  const previousFlow = useRef<string | null>(null)
  // When the credential in use as that sign-in started was stored: a denied or expired attempt leaves it in place.
  const storedBefore = useRef<string | null>(null)
  // Set when this account cancelled the waiting sign-in itself: that is said as such, not as a failure.
  const cancelled = useRef(false)
  useEffect(() => {
    if (previousFlow.current && previousFlow.current !== pending?.flowId) {
      setPasting(false); setPasted(''); setFieldError(null); setAuthorization(null)
      if (pending) setNotice({ text: 'A new sign-in has started. Use the address from that sign-in.', failed: false })
      else if (cancelled.current) cancelled.current = false
      else setNotice(configured && server.credential.updatedAt !== storedBefore.current ? { text: `Signed in to ${server.name}.`, failed: false }
        : configured ? { text: `The new sign-in to ${server.name} did not finish. Your earlier sign-in is kept.`, failed: true }
        : { text: `The sign-in to ${server.name} did not finish${server.lastError ? `: ${server.lastError}` : '.'}`, failed: true })
    }
    previousFlow.current = pending?.flowId ?? null
    storedBefore.current = server.credential.updatedAt
    // Only the pending state drives this.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [pending?.flowId])

  // The controls are disabled while a request runs, and its result can replace the one that started it.
  const run = keepingFocus(async (action: () => Promise<void>, fallback: string, fieldSubmission = false) => {
    setBusy(true); setNotice(null); setFieldError(null)
    try { await action() } catch (failure) {
      const text = failureText(failure, fallback)
      if (failure instanceof ApiError && failure.status === 400 && fieldSubmission) setFieldError(text)
      else setNotice({ text, failed: true })
      // The server changed under this row (its revision is stale): read it again, so the next save is made against what is there now.
      if (failure instanceof ApiError && failure.status === 409) onReload()
    } finally { setBusy(false) }
  })

  const save = () => {
    if (server.authKind === 'oauth') return
    const built = mcpAccountCredentialBody(server.authKind, token, headers)
    if ('error' in built) { setFieldError(built.error); return }
    // Write-only: the typed values leave the page with the request, whatever its outcome.
    setToken(''); setHeaders(current => current.map(header => ({ ...header, value: '' })))
    void run(async () => {
      onChanged(readMcpAccountServerResult(await request<unknown>(mcpPaths.accountCredential(server.serverId), jsonRequest({ ...built.body, expectedRevision: server.revision }, 'PUT')), server.serverId))
      setEditing(false); setHeaders(emptyCredentialHeaders())
      setNotice({ text: `Your ${noun(server)} for ${server.name} ${configured ? 'was replaced' : 'is saved'}. Your agents use it from their next call.`, failed: false })
    }, 'Your credential was not saved.', true)
  }
  const remove = () => void run(async () => {
    await request<void>(mcpPaths.accountCredential(server.serverId), { method: 'DELETE' })
    setAuthorization(null); setPasting(false)
    setNotice({ text: `Your ${noun(server)} for ${server.name} was removed. Its tools are not offered to your agents until you ${server.authKind === 'oauth' ? 'sign in' : 'enter it'} again.`, failed: false })
    onReload()
  }, 'Your credential was not removed.')
  // Ends the sign-in that waits for the other tab and nothing else: a sign-in the account already has stays in use
  // (Sign out removes that), so it needs no confirmation.
  const cancelSignIn = () => void run(async () => {
    cancelled.current = true
    try {
      onChanged(readMcpAccountServerResult(await request<unknown>(mcpPaths.accountOAuthCancel(server.serverId), { method: 'POST' }), server.serverId))
    } catch (failure) { cancelled.current = false; throw failure }
    setAuthorization(null); setPasting(false)
    setNotice({ text: configured ? `The new sign-in to ${server.name} was cancelled. You are still signed in.`
      : `The sign-in to ${server.name} was cancelled.`, failed: false })
  }, 'The sign-in was not cancelled.')
  const signIn = () => void run(async () => {
    cancelled.current = false
    const started = readMcpAccountOAuthStart(await request<unknown>(mcpPaths.accountOAuthStart(server.serverId), jsonRequest({})), server.serverId)
    onChanged(started.server)
    if (started.authorizationUrl === null) {
      setNotice({ text: `Signed in to ${server.name}.`, failed: false })
      return
    }
    setAuthorization({ url: started.authorizationUrl, flowId: started.flowId })
    openMcpBrowserPage(started.authorizationUrl)
  }, 'Sign-in could not start.')
  const complete = () => {
    const callbackUrl = pasted.trim()
    if (callbackUrl.length === 0) { setFieldError('Paste the full address from the address bar.'); return }
    if (callbackUrl.length > MCP_MAX_CALLBACK_URL) { setFieldError(`The address can be at most ${MCP_MAX_CALLBACK_URL} characters.`); return }
    void run(async () => {
      onChanged(readMcpAccountServerResult(await request<unknown>(mcpPaths.accountOAuthComplete(server.serverId), jsonRequest({ callbackUrl })), server.serverId))
      setPasted(''); setPasting(false)
    }, 'Sign-in could not be completed.', true)
  }

  const showForm = server.authKind !== 'oauth' && (editing || !configured)
  return <li className="mcp-account-server" aria-labelledby={`${id}-name`} data-configured={configured ? 'true' : 'false'} onClick={catchDroppedFocus}>
    <div className="mcp-account-heading">
      <strong id={`${id}-name`}>{server.name}</strong>
      <span className={`status-chip ${state.tone}`}>{state.label}</span>
    </div>
    {!server.enabled && <p className="muted">An Administrator disabled this server for every account. What you entered is kept.</p>}
    {server.enabled && !configured && !pending && <p className="mcp-account-note">{server.authKind === 'oauth'
      ? 'Sign in with your own account at this service. Until then its tools are not offered to your agents.'
      : `Enter your own ${noun(server)} for this service. Until then its tools are not offered to your agents.`}</p>}
    {configured && <p className="mcp-account-note">{server.authKind === 'oauth'
      ? <>Signed in{server.oauth?.issuer ? <> at <code>{server.oauth.issuer}</code></> : null}
        {server.oauth?.scope ? <> with scope <code>{server.oauth.scope}</code></> : null}
        {server.oauth?.expiresAt ? <>; the access token is renewed after {formatDateTime(server.oauth.expiresAt)}</> : null}.</>
      : server.authKind === 'bearer' ? 'Your token is stored.' : `Your headers are stored: ${server.credential.headerNames.join(', ')}.`}
      {server.credential.updatedAt ? ` Entered ${formatDateTime(server.credential.updatedAt)}.` : ''}</p>}
    {configured && server.lastError && <p className="mcp-panel-warning">{server.lastError}</p>}
    {server.oauth?.stepUpScope && <p className="mcp-panel-warning">The service asked for more permission (<code>{server.oauth.stepUpScope}</code>). Sign in again to grant it.</p>}
    {server.oauth?.unavailableReason && <p className="mcp-panel-warning">Sign-in is unavailable: {server.oauth.unavailableReason}</p>}
    {pending && <div className="mcp-signin-waiting">
      <p role="status"><strong>Waiting for sign-in in the other tab.</strong> It expires at <time dateTime={pending.expiresAt}>{formatTime(pending.expiresAt)}</time>;
        this page updates when it finishes.</p>
      <div className="settings-actions">
        {authorizationUrl && <button className="secondary-button" disabled={busy} type="button" onClick={() => openMcpBrowserPage(authorizationUrl)}>Open the sign-in page again</button>}
        <button aria-controls={pasting ? `${id}-paste` : undefined} aria-expanded={pasting} className="secondary-button" disabled={busy}
          type="button" onClick={() => setPasting(value => !value)}>{pasting ? 'Hide address field' : 'Paste the address instead'}</button>
      </div>
      {pasting && <form className="mcp-account-form" id={`${id}-paste`} noValidate onSubmit={event => { event.preventDefault(); complete() }}>
        <div className="mcp-field"><label htmlFor={`${id}-address`}>Address after sign-in</label>
          <textarea aria-describedby={fieldError ? `${id}-error` : `${id}-address-help`} aria-invalid={fieldError ? true : undefined} autoCapitalize="none"
            autoComplete="off" autoFocus id={`${id}-address`} rows={3} spellCheck={false} value={pasted} onChange={event => { setPasted(event.target.value); setFieldError(null) }} />
          <small id={`${id}-address-help`}>If the sign-in tab ended on an error or an unreachable page, copy its whole address and paste it here.</small></div>
        {fieldError && <span className="field-error" id={`${id}-error`} role="alert">{fieldError}</span>}
        <div className="settings-actions"><button disabled={busy} type="submit">{busy ? 'Completing…' : 'Complete sign-in'}</button></div>
      </form>}
    </div>}
    {showForm && server.enabled && <form className="mcp-account-form" noValidate onSubmit={event => { event.preventDefault(); save() }}>
      {server.authKind === 'bearer' && <div className="mcp-field"><label htmlFor={`${id}-token`}>{configured ? 'New token' : 'Your token'}</label>
        <input aria-describedby={fieldError ? `${id}-error` : `${id}-token-help`} aria-invalid={fieldError ? true : undefined} autoCapitalize="none"
          autoComplete="new-password" autoFocus={editing} id={`${id}-token`} maxLength={MAX_CREDENTIAL_TOKEN} spellCheck={false} type="password" value={token}
          onChange={event => { setToken(event.target.value); setFieldError(null) }} />
        <small id={`${id}-token-help`}>Sent as <code>Authorization: Bearer …</code> on your agents’ calls to this server only.</small></div>}
      {server.authKind === 'headers' && <fieldset className="mcp-headers" aria-describedby={fieldError ? `${id}-error` : undefined}>
        <legend>{configured ? 'New headers (replace all of yours)' : 'Your headers'}</legend>
        <CredentialHeaderRows firstNameId={`${id}-header`} headers={headers} id={id} invalid={Boolean(fieldError)}
          onChange={next => { setHeaders(next); setFieldError(null) }} />
      </fieldset>}
      {fieldError && <span className="field-error" id={`${id}-error`} role="alert">{fieldError}</span>}
      <div className="settings-actions">
        <button disabled={busy} type="submit">{busy ? 'Saving…' : configured ? `Replace ${noun(server)}` : `Save ${noun(server)}`}</button>
        {configured && <button disabled={busy} type="button" onClick={() => { setEditing(false); setToken(''); setHeaders(emptyCredentialHeaders()); setFieldError(null) }}>Cancel</button>}
      </div>
    </form>}
    {notice && <p className={notice.failed ? 'error' : 'workspace-success'} role={notice.failed ? 'alert' : 'status'}>{notice.text}</p>}
    {server.enabled && !showForm && <div className="settings-actions mcp-account-actions">
      {server.authKind === 'oauth' && !pending && <button disabled={busy || server.oauth?.unavailableReason != null} type="button"
        aria-label={`${configured ? 'Sign in again to' : 'Sign in to'} ${server.name}`} onClick={signIn}>{busy ? 'Starting…' : configured ? 'Sign in again' : 'Sign in'}</button>}
      {server.authKind !== 'oauth' && configured && <button disabled={busy} type="button" aria-label={`Replace your ${noun(server)} for ${server.name}`}
        onClick={() => setEditing(true)}>Replace</button>}
      {pending && <button className="secondary-button" disabled={busy} type="button" aria-label={`Cancel the sign-in to ${server.name}`}
        onClick={cancelSignIn}>Cancel sign-in</button>}
      {configured && <ConfirmButton className="danger-button" confirmLabel={`Confirm removing your ${noun(server)} for ${server.name}`} disabled={busy}
        label={`${server.authKind === 'oauth' ? 'Sign out of' : 'Remove your credential for'} ${server.name}`}
        message={`Remove your ${noun(server)} for ${server.name}? Its tools are then not offered to your agents until you ${server.authKind === 'oauth' ? 'sign in' : 'enter it'} again. Nobody else is affected.`}
        onConfirm={remove}>{server.authKind === 'oauth' ? 'Sign out' : 'Remove'}</ConfirmButton>}
    </div>}
  </li>
}
