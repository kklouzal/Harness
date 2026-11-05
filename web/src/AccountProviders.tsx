// Spec 9.1, 9.2.4: a person's own Codex and Claude Code. Opening or returning to this panel reads what the last check
// learned and starts nothing; only Check now or sign-in reaches the native client. Shared services live in Settings.
// It stays mounted while hidden (AccountView), so a sign-in in progress survives a visit elsewhere.
import { useCallback, useEffect, useRef, useState, type FormEvent } from 'react'
import { accountProviderPaths, decodeAccountProviders, type AccountProviders, type NativeProviderKind } from './accountApi.ts'
import { api, failureText, jsonRequest } from './appApi.ts'
import { ConfirmButton, formatLocalDateTime, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { formatProviderAuthenticationExpiry, maxProviderAuthorizationCodeLength } from './providerAuth.ts'
import { decodeProviderPlugins, type ProviderPluginDescriptor } from './providerRegistry.ts'
import { useProviderSignIn } from './useProviderSignIn.ts'
import { workspaceClasses } from './viewArchitecture.ts'

const DEFAULT_NATIVE_TIMEOUT_SECONDS = 120

const stateLabel = (kind: NativeProviderKind): string => kind.status.state === 'signed_in'
  ? 'Signed in when last checked'
  : kind.status.state === 'sign_in_required' ? 'Sign-in required when last checked' : 'Not checked yet'

export function ProvidersPanel({ active }: { active: boolean }) {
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
      if (signal?.aborted || generation !== latestLoad.current) return
      setProviders(decodeAccountProviders(value))
      setPlugins(decodeProviderPlugins(descriptors))
      setError(null)
    } catch (failure) {
      if (!signal?.aborted && generation === latestLoad.current) setError(failureText(failure, 'Your providers could not be read.'))
    }
  }, [])
  useEffect(() => {
    if (!active) return
    const abort = new AbortController()
    void load(abort.signal)
    return () => abort.abort()
  }, [active, load])
  return <>
    {error && <div className="error" role="alert"><span>{error}</span><button onClick={() => void load()} type="button">Retry</button></div>}
    {!providers && !error && <p className="muted" role="status">Loading providers…</p>}
    {providers && <DefaultChatCard providers={providers} reload={load} />}
    {providers?.kinds.map((kind) => <NativeKindCard active={active} kind={kind} key={kind.kind} plugin={plugins.find((plugin) => plugin.type === kind.kind)} reload={load} />)}
  </>
}

function DefaultChatCard({ providers, reload }: { providers: AccountProviders; reload: (signal?: AbortSignal) => Promise<void> }) {
  const { personalProviderId, instanceDefault, options } = providers.defaultChat
  const [status, setStatus] = useState<string | null>(null)
  async function choose(providerId: string) {
    setStatus(null)
    try {
      await api<void>(accountProviderPaths.defaultChat(providerId || undefined), { method: providerId ? 'PUT' : 'DELETE' })
      await reload()
    } catch (failure) {
      setStatus(failureText(failure, 'Your default could not be saved.'))
    }
  }
  return <section aria-labelledby="account-default-chat-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader description="Used for new conversations. It changes nothing for anyone else, and existing conversations keep their provider." title="Default for new chats" titleId="account-default-chat-title" />
    {!instanceDefault && <p className="muted">This Harness has no shared chat service available right now. Sign in below to chat with your own Codex or Claude Code.</p>}
    <label>Default provider<select onChange={(event) => void choose(event.target.value)} value={personalProviderId ?? ''}>
      <option value="">{instanceDefault ? `This Harness's default (${instanceDefault.name})` : 'None'}</option>
      {options.map((option) => <option key={option.id} value={option.id}>{option.name} · {option.model}</option>)}
    </select></label>
    {status && <p className="field-error" role="alert">{status}</p>}
  </section>
}

function NativeKindCard({ active, kind, plugin, reload }: {
  active: boolean
  kind: NativeProviderKind
  plugin: ProviderPluginDescriptor | undefined
  reload: (signal?: AbortSignal) => Promise<void>
}) {
  const [busy, setBusy] = useState(false)
  const [status, setStatus] = useState<string | null>(null)
  const [name, setName] = useState('')
  const [model, setModel] = useState('')
  const signIn = useProviderSignIn({
    active,
    authenticationPlugin: plugin,
    loadProviders: async () => {
      await api<unknown>(accountProviderPaths.refresh(kind.kind), { method: 'POST' }).catch(() => undefined)
      await reload()
      return true
    },
    setProviderError: setStatus,
  })
  async function act(action: () => Promise<unknown>, failed: string) {
    setBusy(true)
    setStatus(null)
    try {
      await action()
      await reload()
    } catch (failure) {
      setStatus(failureText(failure, failed))
    } finally {
      setBusy(false)
    }
  }
  function addConfiguration(event: FormEvent) {
    event.preventDefault()
    const chosen = model || kind.models[0]?.id
    if (!chosen || !name.trim()) return
    void act(async () => {
      await api<unknown>('/api/providers', jsonRequest({
        name: name.trim(), type: kind.kind, model: chosen, requestTimeoutSeconds: DEFAULT_NATIVE_TIMEOUT_SECONDS,
        enabled: true, displayOrder: kind.configurations.length, configuration: {},
      }))
      setName('')
    }, 'That configuration could not be added.')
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
    <p role="status"><strong>{stateLabel(kind)}</strong>{kind.status.verifiedAt && <small> · {formatLocalDateTime(kind.status.verifiedAt)}</small>}</p>
    {kind.status.refreshFailed && <p className="muted">The last check could not reach {kind.displayName}, so this may be out of date.</p>}
    {kind.status.state === 'signed_in' && (kind.status.displayIdentifier || kind.status.planType) && <dl className="provider-detail-grid provider-auth-details">
      {kind.status.displayIdentifier && <div><dt>Account</dt><dd>{kind.status.displayIdentifier}</dd></div>}
      {kind.status.planType && <div><dt>Plan</dt><dd>{kind.status.planType}</dd></div>}
    </dl>}
    {status && <p className="field-error" role="alert">{status}</p>}
    {!login && <ConfirmButton className="danger-button" confirmLabel={`Confirm erase ${kind.displayName} account`} disabled={busy} label={`Erase ${kind.displayName} account`}
      message={`This removes the ${kind.displayName} sign-in and session files Harness keeps for you, which may start your environment. Tokens already issued stay valid at the provider until they expire.`}
      onConfirm={() => void act(() => api<unknown>(accountProviderPaths.erase(kind.kind), { method: 'POST' }), 'That account could not be erased. Work may still be using it.')}>Erase account</ConfirmButton>}
    {signIn.providerAccountError && <p className="provider-auth-login-error" role="alert">{signIn.providerAccountError}</p>}
    {signIn.providerLoginError && <p className="provider-auth-login-error" role="alert">{signIn.providerLoginError}</p>}
    {!login && signIn.providerLoginCancelled && <p className="provider-auth-login-error" role="status">Sign-in cancelled. {kind.displayName} is unavailable until a new sign-in completes.</p>}
    {!login && !signIn.providerLoginCancelled && plugin && kind.status.state === 'signed_in' && <p className="muted">Reconnecting replaces this sign-in. Once it starts, cancelling leaves {kind.displayName} unavailable until a new sign-in completes.</p>}
    {!login && plugin && <button className="provider-auth-connect-button" disabled={signIn.providerLoginStarting} onClick={() => void signIn.startProviderLogin()} type="button">{signIn.providerLoginStarting ? `Starting ${kind.displayName} sign-in…` : signIn.providerLoginCancelled ? `Start ${kind.displayName} sign-in again` : `${kind.status.state === 'signed_in' ? 'Reconnect' : 'Sign in to'} ${kind.displayName}`}</button>}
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
    {kind.configurations.length > 0 && <ul className="provider-list">
      {kind.configurations.map((configuration) => <li key={configuration.id}>
        <span><strong>{configuration.name}</strong><small> {configuration.model}{configuration.enabled ? '' : ' · disabled'}{configuration.isPersonalDefaultChat ? ' · your default' : ''}</small></span>
        <ConfirmButton className="danger-button" confirmLabel={`Confirm remove ${configuration.name}`} disabled={busy} label={`Remove ${configuration.name}`}
          message={`Remove ${configuration.name}? Your ${kind.displayName} sign-in stays in place for your other configurations.`}
          onConfirm={() => void act(() => api<void>(`/api/providers/${encodeURIComponent(configuration.id)}`, { method: 'DELETE' }), 'That configuration could not be removed.')}>Remove</ConfirmButton>
      </li>)}
    </ul>}
    {kind.status.state === 'signed_in' && <form onSubmit={addConfiguration}>
      <label>Name<input maxLength={100} onChange={(event) => setName(event.target.value)} required value={name} /></label>
      <label>Model<select onChange={(event) => setModel(event.target.value)} value={model}>
        {kind.models.map((option) => <option key={option.id} value={option.id}>{option.displayName ?? option.id}</option>)}
      </select></label>
      {kind.models.length === 0 && <p className="muted">Use Check now to list the models your account offers.</p>}
      <button disabled={busy || kind.models.length === 0 || !name.trim()} type="submit">Add configuration</button>
    </form>}
  </section>
}
