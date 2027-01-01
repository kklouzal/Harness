// Spec 9.1, 9.2.4: a person's own Codex and Claude Code. Opening or returning to this panel reads what the last check
// learned and starts nothing; only Check now or sign-in reaches the native client. Shared services live in Settings.
// It stays mounted while hidden (AccountView), so a sign-in in progress survives a visit elsewhere.
import { useCallback, useEffect, useRef, useState, type FormEvent } from 'react'
import { accountProviderPaths, decodeAccountProviders, type AccountProviders, type NativeProviderKind } from './accountApi.ts'
import { api, failureText, jsonRequest } from './appApi.ts'
import { ConfirmButton, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { useSessionDraft } from './DiscardChangesDialog.tsx'
import { formatProviderAuthenticationExpiry, maxProviderAuthorizationCodeLength } from './providerAuth.ts'
import { decodeProviderPlugins, MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS, type ProviderPluginDescriptor } from './providerRegistry.ts'
import { secondsInWords, timeoutReading } from './providerTimeout.ts'
import { useProviderSignIn } from './useProviderSignIn.ts'
import { workspaceClasses } from './viewArchitecture.ts'
import { SettingsShortcuts } from './SettingsShortcuts.tsx'
import { rememberFocus } from './focusRestore.ts'
import { formatDateTime } from './dateTime.ts'

const DEFAULT_NATIVE_TIMEOUT_SECONDS = 120

/** An owner's edit of one native configuration; the type never changes. */
type ConfigurationDraft = { id: string; name: string; model: string; timeout: string; enabled: boolean; displayOrder: number }

const validTimeout = (text: string): boolean => {
  const seconds = Number(text)
  return text.trim() !== '' && Number.isInteger(seconds) && seconds >= 1 && seconds <= MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS
}

const stateLabel = (kind: NativeProviderKind): string => kind.status.state === 'signed_in'
  ? 'Signed in when last checked'
  : kind.status.state === 'sign_in_required' ? 'Sign-in required when last checked' : 'Not checked yet'

/** `onChanged` follows every change made here (after this panel's own reread), for the views that list providers. */
export function ProvidersPanel({ active, onChanged }: { active: boolean; onChanged: () => void }) {
  const [providers, setProviders] = useState<AccountProviders | null>(null)
  const [plugins, setPlugins] = useState<ProviderPluginDescriptor[]>([])
  const [error, setError] = useState<string | null>(null)
  // A slow earlier read must not replace what a later one showed.
  const latestLoad = useRef(0)
  const load = useCallback(async (signal?: AbortSignal) => {
    const generation = ++latestLoad.current
    try {
      const init = signal ? { signal } : {}
      const [value, descriptors] = await Promise.all([
        api<unknown>(accountProviderPaths.list, init),
        api<unknown>('/api/provider-plugins', init),
      ])
      if (signal?.aborted || generation !== latestLoad.current) return false
      const next = decodeAccountProviders(value)
      const nextPlugins = decodeProviderPlugins(descriptors)
      setProviders(next)
      setPlugins(nextPlugins)
      setError(null)
      return true
    } catch (failure) {
      if (!signal?.aborted && generation === latestLoad.current) setError(failureText(failure, 'Your providers could not be read.'))
      return false
    }
  }, [])
  useEffect(() => {
    if (!active) return
    const abort = new AbortController()
    void load(abort.signal)
    return () => abort.abort()
  }, [active, load])
  // The cards reread after each of their changes; Chat's provider pickers and the system status follow it.
  const reloadChanged = useCallback(async (signal?: AbortSignal) => {
    const published = await load(signal)
    if (!signal?.aborted) onChanged()
    return published
  }, [load, onChanged])
  return <>
    {error && <div className="error" role="alert"><span>{error}{providers && ' The list below may be out of date.'}</span><button onClick={() => void load()} type="button">Retry</button></div>}
    {!providers && !error && <p className="muted" role="status">Loading providers…</p>}
    {providers && providers.kinds.length > 0 && <SettingsShortcuts targets={Object.fromEntries(
      providers.kinds.map(kind => [`account-provider-${kind.kind}-title`, kind.displayName]))} />}
    {providers && <DefaultChatCard providers={providers} reload={reloadChanged} />}
    {providers?.kinds.map((kind) => <NativeKindCard active={active} kind={kind} key={kind.kind} plugin={plugins.find((plugin) => plugin.type === kind.kind)} reload={reloadChanged} />)}
  </>
}

function DefaultChatCard({ providers, reload }: { providers: AccountProviders; reload: (signal?: AbortSignal) => Promise<boolean> }) {
  const { personalProviderId, instanceDefault, options, personalUnavailable } = providers.defaultChat
  const [status, setStatus] = useState<string | null>(null)
  const [pending, setPending] = useState<string | null>(null)
  async function choose(providerId: string) {
    if (pending !== null) return
    const restoreFocus = rememberFocus()
    setPending(providerId)
    setStatus(null)
    try {
      await api<void>(accountProviderPaths.defaultChat(providerId || undefined), { method: providerId ? 'PUT' : 'DELETE' })
      await reload()
    } catch (failure) {
      setStatus(failureText(failure, 'Your default could not be saved.'))
    } finally {
      setPending(null)
      restoreFocus()
    }
  }
  return <section aria-labelledby="account-default-chat-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description="Used for new conversations. It changes nothing for anyone else, and existing conversations keep their provider." title="Default for new chats" titleId="account-default-chat-title" />
    {!instanceDefault && !personalProviderId && !personalUnavailable && <p className="muted">{options.length > 0
      ? 'Choose a default provider below to start new conversations.'
      : 'This Harness has no shared chat service yet. Sign in below and add a configuration, or ask an Administrator to set up a shared provider.'}</p>}
    {personalUnavailable && <p className="warning-notice" role="alert">Your default, {personalUnavailable.name}, can no longer be used for conversations, so new conversations fail to start. Choose another provider here.</p>}
    <label>Default provider<select id="personal-provider-default" disabled={pending !== null || !personalProviderId && !personalUnavailable && options.length === 0} onChange={(event) => void choose(event.target.value)} value={pending ?? personalUnavailable?.id ?? personalProviderId ?? ''}>
      <option value="">{instanceDefault ? `This Harness's default (${instanceDefault.name})` : 'None'}</option>
      {personalUnavailable && <option disabled value={personalUnavailable.id}>{personalUnavailable.name} · {personalUnavailable.model} (unavailable)</option>}
      {options.map((option) => <option key={option.id} value={option.id}>{option.name} · {option.model}</option>)}
    </select></label>
    {pending !== null && <p className="muted" role="status">Saving your default…</p>}
    {status && <p className="field-error" role="alert">{status}</p>}
  </section>
}

function NativeKindCard({ active, kind, plugin, reload }: {
  active: boolean
  kind: NativeProviderKind
  plugin: ProviderPluginDescriptor | undefined
  reload: (signal?: AbortSignal) => Promise<boolean>
}) {
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState<string | null>(null)
  const [name, setName] = useState('')
  const [model, setModel] = useState('')
  const lastAddedModel = useRef<string | null>(null)
  const [editing, setEditing] = useState<ConfigurationDraft | null>(null)
  const signIn = useProviderSignIn({
    active,
    authenticationPlugin: plugin,
    loadProviders: async signal => {
      let checked = true
      try {
        await api<unknown>(accountProviderPaths.refresh(kind.kind), { method: 'POST', ...(signal && { signal }) })
      } catch {
        if (signal?.aborted) return false
        checked = false
        setStatus('Sign-in status could not be verified. Use Check now to try again.')
      }
      const published = await reload(signal)
      return checked && published
    },
    setProviderError: setStatus,
  })
  // Removed in another tab: its form is gone from the list, and nothing of the edit can be saved.
  const savedEdit = editing && kind.configurations.find((item) => item.id === editing.id)
  useSessionDraft('Account → Providers', () => {
    // A successful add clears the name but leaves the last model selected.
    if (name || model && model !== (lastAddedModel.current ?? kind.models[0]?.id)) return true
    if (!editing || !savedEdit) return false
    return editing.name !== savedEdit.name || editing.model !== savedEdit.model
      || editing.timeout !== String(savedEdit.requestTimeoutSeconds) || editing.enabled !== savedEdit.enabled
  })
  async function act(action: () => Promise<unknown>, failed: string) {
    if (busy) return
    const restoreFocus = rememberFocus()
    setBusy(true)
    setStatus(null)
    try {
      await action()
      await reload()
    } catch (failure) {
      setStatus(failureText(failure, failed))
    } finally {
      setBusy(false)
      restoreFocus()
    }
  }
  // A refreshed catalog may no longer contain a deliberate choice. Keep it
  // visible and prompt for a replacement instead of submitting a hidden id.
  const chosen = model || kind.models[0]?.id
  const unavailable = model !== '' && !kind.models.some(option => option.id === model)
  function addConfiguration(event: FormEvent) {
    event.preventDefault()
    if (!chosen || unavailable || !name.trim()) return
    void act(async () => {
      await api<unknown>('/api/providers', jsonRequest({
        name: name.trim(), type: kind.kind, model: chosen, requestTimeoutSeconds: DEFAULT_NATIVE_TIMEOUT_SECONDS,
        enabled: true, displayOrder: kind.configurations.length, configuration: {},
      }))
      lastAddedModel.current = chosen
      setName('')
    }, 'That configuration could not be added.')
  }
  function saveConfiguration(event: FormEvent) {
    event.preventDefault()
    if (!editing || !editing.name.trim() || !validTimeout(editing.timeout)) return
    const draft = editing
    void act(async () => {
      await api<void>(`/api/providers/${encodeURIComponent(draft.id)}`, jsonRequest({
        name: draft.name.trim(), type: kind.kind, model: draft.model, requestTimeoutSeconds: Number(draft.timeout),
        enabled: draft.enabled, displayOrder: draft.displayOrder, configuration: {},
      }, 'PUT'))
      setEditing(null)
    }, 'That configuration could not be saved.')
  }
  const titleId = `account-provider-${kind.kind}-title`
  const login = signIn.providerLogin
  return <section aria-labelledby={titleId} className={`${workspaceClasses.surface} provider-auth-card`}>
    <WorkspaceSurfaceHeader
      actions={<button className="secondary-button" disabled={busy} onClick={() => void act(() => api<unknown>(accountProviderPaths.refresh(kind.kind), { method: 'POST' }), 'The check could not run.')} type="button">Check now</button>}
      description={`Your own ${kind.displayName} sign-in. No other account can use it.`}
      title={kind.displayName}
      titleId={titleId}
    />
    <p role="status"><strong>{stateLabel(kind)}</strong>{kind.status.verifiedAt && <small> · {formatDateTime(kind.status.verifiedAt)}</small>}</p>
    {kind.status.refreshFailed && <p className="muted">The last check could not reach {kind.displayName}, so this may be out of date.</p>}
    {kind.status.state === 'signed_in' && (kind.status.displayIdentifier || kind.status.planType) && <dl className="provider-detail-grid provider-auth-details">
      {kind.status.displayIdentifier && <div><dt>Account</dt><dd>{kind.status.displayIdentifier}</dd></div>}
      {kind.status.planType && <div><dt>Plan</dt><dd>{kind.status.planType}</dd></div>}
    </dl>}
    {status && <p className="field-error" role="alert">{status}</p>}
    {signIn.providerAccountError && <p className="provider-auth-login-error" role="alert">{signIn.providerAccountError}</p>}
    {signIn.providerLoginError && <p className="provider-auth-login-error" role="alert">{signIn.providerLoginError}</p>}
    {!login && signIn.providerLoginCancelled && <p className="provider-auth-login-error" role="status">Sign-in cancelled. {kind.displayName} is unavailable until a new sign-in completes.</p>}
    {!login && !signIn.providerLoginCancelled && plugin && kind.status.state === 'signed_in' && <p className="muted">Reconnecting replaces this sign-in. Once it starts, cancelling leaves {kind.displayName} unavailable until a new sign-in completes.</p>}
    {!login && plugin && <button className="provider-auth-connect-button" disabled={busy || signIn.providerLoginStarting} onClick={() => void signIn.startProviderLogin()} type="button">{signIn.providerLoginStarting ? `Starting ${kind.displayName} sign-in…` : signIn.providerLoginCancelled ? `Start ${kind.displayName} sign-in again` : `${kind.status.state === 'signed_in' ? 'Reconnect' : 'Sign in to'} ${kind.displayName}`}</button>}
    {login && <div className="provider-auth-login-flow">
      <p className="provider-auth-login-status" role="status"><strong>{signIn.providerLoginCancelling ? 'Cancelling sign-in' : signIn.providerLoginError ? 'Sign-in needs attention' : 'Waiting for sign-in'}</strong><span>Complete sign-in before {formatProviderAuthenticationExpiry(login.expiresAt)}.</span></p>
      {login.flowKind === 'deviceCode' && <p aria-label={`${kind.displayName} sign-in code: ${login.userCode}`} className="provider-auth-user-code">{login.userCode}</p>}
      <a className="provider-auth-verification-link" href={login.verificationUrl} rel="noopener noreferrer" target="_blank">Open {kind.displayName} verification page</a>
      {login.flowKind === 'deviceCode' && <ol>
        <li>Open the verification page in a new tab.</li>
        <li>Enter the code shown above.</li>
        <li>Finish sign-in and keep this page open.</li>
      </ol>}
      {login.flowKind === 'browserAuthorizationCode' && <p>Sign in on the verification page, then paste the full authorization code it shows. Keep this page open while sign-in completes.</p>}
      {login.flowKind === 'browserAuthorizationCode' && (signIn.providerCodeSubmission === 'idle'
        ? <form onSubmit={(event) => void signIn.submitProviderAuthorizationCode(event)}>
          <label htmlFor={`${kind.kind}-authorization-code`}>Authorization code</label>
          <input autoCapitalize="none" autoComplete="off" disabled={signIn.providerLoginCancelling} id={`${kind.kind}-authorization-code`}
            maxLength={maxProviderAuthorizationCodeLength} name="authorizationCode" onChange={(event) => signIn.setProviderAuthorizationCode(event.target.value)}
            onPaste={signIn.pasteProviderAuthorizationCode} ref={signIn.providerAuthorizationCodeInputRef} spellCheck={false} type="password" value={signIn.providerAuthorizationCode} />
          {signIn.providerAuthorizationCode && signIn.providerAuthorizationCodeError && <p className="field-error" role="alert">{signIn.providerAuthorizationCodeError}</p>}
          <button disabled={signIn.providerLoginCancelling || Boolean(signIn.providerAuthorizationCodeError)} type="submit">Submit authorization code</button>
        </form>
        : <p role="status">{signIn.providerCodeSubmission === 'submitting' ? 'Submitting authorization code…'
          : signIn.providerCodeSubmission === 'accepted' ? 'Authorization code submitted. Waiting for sign-in to finish.'
            : 'Waiting for sign-in status. Your pasted code has been cleared.'}</p>)}
      <p className="muted">If you cancel, {kind.displayName} stays unavailable until a new sign-in completes.</p>
      <button className="secondary-button" disabled={signIn.providerLoginCancelling} onClick={() => void signIn.cancelProviderLogin()} type="button">{signIn.providerLoginCancelling ? 'Cancelling sign-in…' : 'Cancel sign-in'}</button>
    </div>}
    <div className="provider-configurations">
      <h3>Configurations</h3>
      <p className="muted">A configuration is one {kind.displayName} model under a name of your choice. Each appears in the provider pickers of your conversations, projects and scheduled jobs.</p>
      {kind.configurations.length === 0 && <p className="muted">{kind.status.state === 'signed_in'
        ? `None yet: add one below to use ${kind.displayName} in conversations.`
        : `None yet. Sign in to ${kind.displayName} first, then add one.`}</p>}
      {kind.configurations.length > 0 && <ul className="provider-list">
        {kind.configurations.map((configuration) => <li key={configuration.id}>
          {editing?.id === configuration.id
            ? <form aria-label={`Edit ${configuration.name}`} className="provider-configuration-editor" onSubmit={saveConfiguration}>
              <label>Name<input disabled={busy} maxLength={100} onChange={(event) => setEditing({ ...editing, name: event.target.value })} required value={editing.name} /></label>
              <label>Model<select disabled={busy} onChange={(event) => setEditing({ ...editing, model: event.target.value })} value={editing.model}>
                {!kind.models.some((option) => option.id === editing.model) && <option value={editing.model}>{editing.model}</option>}
                {kind.models.map((option) => <option key={option.id} value={option.id}>{option.displayName ?? option.id}</option>)}
              </select></label>
              <label>Timeout (seconds)<input disabled={busy} aria-describedby={`${configuration.id}-timeout-help`} max={MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS} min={1} onChange={(event) => setEditing({ ...editing, timeout: event.target.value })} required type="number" value={editing.timeout} /></label>
              <small id={`${configuration.id}-timeout-help`}>{timeoutReading(editing.timeout)}How long {kind.displayName} may send nothing, not how long a turn may take: any sign of life starts the time again, and time spent running tools does not count. Raise it for models that think or write for a long time without a word. At most {MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS.toLocaleString()} (24 hours).</small>
              <label className="provider-checkbox"><input disabled={busy} checked={editing.enabled} onChange={(event) => setEditing({ ...editing, enabled: event.target.checked })} type="checkbox" /> Enabled</label>
              <div className="form-actions">
                <button disabled={busy || !editing.name.trim() || !validTimeout(editing.timeout)} type="submit">Save configuration</button>
                <button className="secondary-button" disabled={busy} onClick={() => setEditing(null)} type="button">Cancel</button>
              </div>
            </form>
            : <>
              <span><strong>{configuration.name}</strong><small> {kind.models.find((option) => option.id === configuration.model)?.displayName ?? configuration.model} · timeout {secondsInWords(configuration.requestTimeoutSeconds) ?? `${configuration.requestTimeoutSeconds} s`}{configuration.enabled ? '' : ' · disabled'}{configuration.isPersonalDefaultChat ? ' · your default' : ''}</small></span>
              <span className="provider-list-actions">
                <button aria-label={`Edit ${configuration.name}`} className="secondary-button" disabled={busy || Boolean(savedEdit)} onClick={() => setEditing({ id: configuration.id, name: configuration.name, model: configuration.model, timeout: String(configuration.requestTimeoutSeconds), enabled: configuration.enabled, displayOrder: configuration.displayOrder })} type="button">Edit</button>
                <ConfirmButton className="danger-button" confirmLabel={`Confirm remove ${configuration.name}`} disabled={busy} label={`Remove ${configuration.name}`}
                  message={`Remove ${configuration.name}? Your ${kind.displayName} sign-in stays in place for your other configurations.`}
                  onConfirm={() => void act(() => api<void>(`/api/providers/${encodeURIComponent(configuration.id)}`, { method: 'DELETE' }), 'That configuration could not be removed.')}>Remove</ConfirmButton>
              </span>
            </>}
        </li>)}
      </ul>}
      {kind.status.state === 'signed_in' && <form aria-label={`Add a ${kind.displayName} configuration`} className="provider-configuration-editor" onSubmit={addConfiguration}>
        <h4>Add a configuration</h4>
        <label>Name<input disabled={busy} maxLength={100} onChange={(event) => setName(event.target.value)} placeholder={`For example: ${kind.displayName} main`} required value={name} /></label>
        <label>Model<select disabled={busy || kind.models.length === 0} onChange={(event) => setModel(event.target.value)} value={chosen ?? ''}>
          {unavailable && <option disabled value={model}>{model} (unavailable)</option>}
          {kind.models.map((option) => <option key={option.id} value={option.id}>{option.displayName ?? option.id}</option>)}
        </select></label>
        {unavailable && kind.models.length > 0 && <p className="field-error" role="alert">The selected model is no longer available. Choose another model.</p>}
        {kind.models.length === 0 && <p className="muted">Use Check now to list the models your account offers.</p>}
        <div className="form-actions">
          <button className="primary-button" disabled={busy || unavailable || !chosen || !name.trim()} type="submit">Add configuration</button>
          {kind.configurations.some(item => item.enabled) && <button type="button" className="secondary-button" disabled={busy}
            onClick={() => document.getElementById('personal-provider-default')?.focus()}>Choose default for new chats</button>}
        </div>
      </form>}
    </div>
    {!login && <details className="provider-account-erase">
      <summary>Remove saved {kind.displayName} sign-in</summary>
      <div data-confirm-scope>
        <p>Removes the sign-in and session files Harness keeps for you. Your configurations stay and need a new sign-in to work.</p>
        <ConfirmButton className="danger-button" confirmLabel={`Confirm erase ${kind.displayName} account`} disabled={busy || signIn.providerLoginStarting} label={`Erase ${kind.displayName} account`}
          message={`This removes the ${kind.displayName} sign-in and session files Harness keeps for you, which may start your environment. Tokens already issued stay valid at the provider until they expire.`}
          onConfirm={() => void act(() => api<unknown>(accountProviderPaths.erase(kind.kind), { method: 'POST' }), 'That account could not be erased. Work may still be using it.')}>Erase account</ConfirmButton>
      </div>
    </details>}
  </section>
}
