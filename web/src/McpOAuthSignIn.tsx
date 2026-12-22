import { useEffect, useId, useLayoutEffect, useRef, useState } from 'react'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import { Dialog } from './AppPrimitives.tsx'
import { mcpPaths, openMcpBrowserPage } from './mcp.ts'
import {
  MCP_MAX_CALLBACK_URL,
  MCP_STATUS_POLL_MILLISECONDS,
  readMcpOAuthStart,
  readMcpServer,
  readMcpServerResult,
  type McpOAuthStartResult,
  type McpServer,
} from './mcpRegistry.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import { formatTime } from './dateTime.ts'
import { keepingFocus } from './focusRestore.ts'

/**
 * A sign-in this page started and whose authorization page it opened; the server's `oauth.pendingFlow` tracks it.
 * `revision` and `updatedAt` are the server's as it started: storing the new tokens advances `updatedAt`.
 */
export type McpSignInFlow = { serverId: string; flowId: string; authorizationUrl: string; expiresAt: string; revision: number; updatedAt: string }

/**
 * Whether the sign-in that is no longer pending stored its tokens. A server that was signed in before keeps its
 * earlier tokens when the new attempt is denied or expires, so being signed in does not tell. Tokens are stored only
 * for the settings the sign-in started with.
 */
export const mcpSignInStored = (flow: McpSignInFlow, server: McpServer): boolean =>
  server.updatedAt !== flow.updatedAt && server.revision === flow.revision

/**
 * `POST .../oauth/start` with the server's revision, then the authorization page in a new tab (no opener,
 * no referrer) after its scheme is checked again here. Nothing is fetched from it first. A null URL means the
 * server connected without a browser step.
 */
export async function startMcpOAuthSignIn(request: typeof api, server: McpServer, signal: AbortSignal):
  Promise<{ result: McpOAuthStartResult; flow: McpSignInFlow | null }> {
  const result = readMcpOAuthStart(await request<unknown>(mcpPaths.oauthStart(server.id),
    { ...jsonRequest({ expectedRevision: server.revision }), signal }), server.id)
  if (signal.aborted || result.authorizationUrl === null) return { result, flow: null }
  openMcpBrowserPage(result.authorizationUrl)
  return { result, flow: { serverId: server.id, flowId: result.flowId!, authorizationUrl: result.authorizationUrl, expiresAt: result.expiresAt!,
    revision: result.server.revision, updatedAt: result.server.updatedAt } }
}

/** Why a sign-in could not start: a refused start names what to do next. */
export function mcpSignInFailureText(failure: unknown): string {
  const text = failureText(failure, 'Sign-in could not start.')
  if (failure instanceof ApiError && failure.status === 502) return `${text} The server’s status shows the details.`
  return text
}

/** The waiting state while the server reports a pending sign-in. */
export function McpSignInWaiting({ server, flow, disabled, onPaste }: {
  server: McpServer
  /** Set when this page opened the authorization page and can open it again. */
  flow: McpSignInFlow | null
  disabled: boolean
  onPaste: () => void
}) {
  const pending = server.oauth?.pendingFlow
  if (!pending) return null
  const reopen = flow?.serverId === server.id && flow.flowId === pending.flowId ? flow.authorizationUrl : null
  return <div className="mcp-signin-waiting">
    <p role="status"><strong>Waiting for sign-in in the other tab.</strong> The sign-in expires at <time dateTime={pending.expiresAt}>{formatTime(pending.expiresAt)}</time>;
      this page updates when it finishes.</p>
    <div className="settings-actions">
      {reopen && <button className="primary-button" disabled={disabled} type="button" onClick={() => openMcpBrowserPage(reopen)}>Open the sign-in page again</button>}
      <button aria-haspopup="dialog" className="secondary-button" disabled={disabled} type="button" onClick={onPaste}>Paste the address instead</button>
    </div>
  </div>
}

/**
 * The paste-the-address fallback: when the browser could not reach Harness after sign-in, the address bar holds the
 * whole callback address, which `POST .../oauth/complete` exchanges for tokens.
 */
export function McpOAuthCallbackDialog({ server, request, onClose, onCompleted }: {
  server: McpServer
  request: typeof api
  onClose: () => void
  onCompleted: (server: McpServer) => void
}) {
  const id = useId()
  const [value, setValue] = useState('')
  const [fieldError, setFieldError] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const lifetime = useRef<AbortController | null>(null)
  useEffect(() => {
    const controller = new AbortController()
    lifetime.current = controller
    return () => controller.abort()
  }, [])

  const submit = keepingFocus(async () => {
    const signal = lifetime.current?.signal
    const callbackUrl = value.trim()
    if (!signal || busy) return
    if (callbackUrl.length === 0) { setFieldError('Paste the full address from the address bar.'); return }
    if (callbackUrl.length > MCP_MAX_CALLBACK_URL) { setFieldError(`The address can be at most ${MCP_MAX_CALLBACK_URL} characters.`); return }
    setBusy(true); setFieldError(null); setError(null)
    try {
      const next = readMcpServerResult(await request<unknown>(mcpPaths.oauthComplete(server.id), { ...jsonRequest({ callbackUrl }), signal }), server.id)
      if (signal.aborted) return
      onCompleted(next)
    } catch (failure) {
      if (signal.aborted) return
      const text = failureText(failure, 'Sign-in could not be completed.')
      if (failure instanceof ApiError && failure.status === 400) setFieldError(text)
      else if (failure instanceof ApiError && failure.status === 409) setError(`${text} Close this and sign in again.`)
      else setError(text)
    } finally {
      if (!signal.aborted) setBusy(false)
    }
  })

  const redirect = server.oauth?.redirectUri
  return <Dialog busy={busy} className="mcp-callback-dialog" description={`Finish signing in to ${server.name} when the browser could not return to Harness.`}
    footer={<>
      <button disabled={busy} onClick={onClose} type="button">Cancel</button>
      <button className="primary-button" disabled={busy} form={`${id}-form`} type="submit">{busy ? 'Completing…' : 'Complete sign-in'}</button>
    </>} onClose={onClose} title="Paste the address">
    <form className="mcp-callback-form" id={`${id}-form`} noValidate onSubmit={event => { event.preventDefault(); void submit() }}>
      <ol>
        <li>Approve access in the sign-in tab.</li>
        <li>If that tab then shows an error or an unreachable page, copy the <strong>whole address</strong> from its address bar
          {redirect ? <> (it starts with <code>{redirect}</code>)</> : null}.</li>
        <li>Paste it here. It carries a one-time code; Harness exchanges it for the server’s tokens.</li>
      </ol>
      {error && <p className="error" role="alert">{error}</p>}
      <div className="mcp-field">
        <label htmlFor={`${id}-address`}>Address after sign-in</label>
        <textarea aria-describedby={fieldError ? `${id}-error` : undefined} aria-invalid={fieldError ? true : undefined} autoCapitalize="none"
          autoComplete="off" data-autofocus id={`${id}-address`} rows={3} spellCheck={false} value={value}
          onChange={event => { setValue(event.target.value); setFieldError(null) }} />
        {fieldError && <span className="field-error" id={`${id}-error`} role="alert">{fieldError}</span>}
      </div>
    </form>
  </Dialog>
}

type HeaderSignIn =
  | { phase: 'starting'; serverId: string }
  | { phase: 'waiting'; serverId: string; server: McpServer; flow: McpSignInFlow; pasting: boolean }
  | { phase: 'done'; serverId: string; text: string; tone: 'success' | 'error' }

async function readHeaderServer(request: typeof api, id: string, signal: AbortSignal) {
  const server = readMcpServer(await request<unknown>(mcpPaths.server(id), { signal }))
  if (server.id !== id) throw new Error('The sign-in response was for a different MCP server.')
  return server
}

/**
 * Sign-in from the conversation header: reads the server for its current revision, starts the same flow as
 * Settings and re-reads the server every 2 s while its sign-in is pending; `onSettled` then refreshes the selection.
 */
export function useMcpHeaderSignIn(request: typeof api, onSettled: () => void) {
  const [state, setState] = useState<HeaderSignIn | null>(null)
  const lifetime = useRef<AbortController | null>(null)
  useEffect(() => {
    const controller = new AbortController()
    lifetime.current = controller
    return () => controller.abort()
  }, [])
  const settledRef = useRef(onSettled)
  useEffect(() => { settledRef.current = onSettled })

  const finish = (server: McpServer) => {
    setState({ phase: 'done', serverId: server.id, tone: server.status === 'connected' ? 'success' : 'error',
      text: server.status === 'connected' ? `${server.name}: signed in and connected.`
        : `${server.name}: sign-in did not finish${server.lastError ? `: ${server.lastError}` : '.'}` })
    settledRef.current()
  }

  async function start(serverId: string) {
    const signal = lifetime.current?.signal
    if (!signal || state?.phase === 'starting' || state?.phase === 'waiting') return
    setState({ phase: 'starting', serverId })
    try {
      const server = await readHeaderServer(request, serverId, signal)
      if (signal.aborted) return
      if (server.authKind !== 'oauth' || !server.oauth) {
        setState({ phase: 'done', serverId, tone: 'error', text: `${server.name} does not use OAuth sign-in; update its credential in Settings → MCP servers.` })
        return
      }
      if (server.oauth.redirectUri === null) {
        setState({ phase: 'done', serverId, tone: 'error', text: `${server.name}: ${server.oauth.unavailableReason}` })
        return
      }
      const { result, flow } = await startMcpOAuthSignIn(request, server, signal)
      if (signal.aborted) return
      if (flow) setState({ phase: 'waiting', serverId, server: result.server, flow, pasting: false })
      else finish(result.server)
    } catch (failure) {
      if (!signal.aborted) setState({ phase: 'done', serverId, tone: 'error', text: mcpSignInFailureText(failure) })
    }
  }

  const setPasting = (pasting: boolean) => setState(current =>
    current?.phase === 'waiting' ? { ...current, pasting } : current)
  // The paste dialog owns the callback until completion or Cancel. Retire the
  // observer in the same commit so a late poll cannot take down the form or
  // abort its write. Cancel starts a fresh status read.
  const waiting = state?.phase === 'waiting' && !state.pasting ? state.flow : null
  useLayoutEffect(() => {
    if (!waiting) return
    const waitingId = waiting.serverId
    const controller = new AbortController()
    pollWhileVisible(async () => {
      try {
        const server = await readHeaderServer(request, waitingId, controller.signal)
        if (controller.signal.aborted) return
        if (server.oauth?.pendingFlow && server.oauth.pendingFlow.flowId !== waiting.flowId)
          throw new Error('Another sign-in replaced this one. Its original link is no longer valid.')
        if (server.oauth?.pendingFlow) setState(current => current?.phase === 'waiting' && current.flow === waiting ? { ...current, server } : current)
        else { controller.abort(); finish(server) }
      } catch (failure) {
        if (!controller.signal.aborted) setState({ phase: 'done', serverId: waitingId, tone: 'error', text: failureText(failure, 'The sign-in status could not be read.') })
        controller.abort()
      }
    }, () => MCP_STATUS_POLL_MILLISECONDS, controller.signal)
    return () => controller.abort()
    // request is a stable injected client; finish reads the latest onSettled through a ref.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [waiting, request])

  return { state, start, setPasting, finish }
}
