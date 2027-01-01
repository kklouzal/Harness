import { useEffect, useId, useRef, useState } from 'react'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import { useMcpToolFilter } from './McpToolFilter.tsx'
import { useDialogDraft } from './useDialogDraft.ts'
import { Dialog } from './AppPrimitives.tsx'
import {
  approximateTokens,
  mcpNeedsOwnCredential, mcpOwnCredentialNoun,
  mcpPaths,
  readMcpConversationSelection,
  toolCount,
  type McpConversationSelection,
  type McpConversationServer,
  type McpConversationTool,
} from './mcp.ts'
import {
  isMcpResourceTool,
  mcpLongToolDescription,
  mcpDraftServerEnabled,
  mcpDraftToolEnabled,
  mcpSelectionChanges,
  mcpSelectionDraft,
  mcpSelectionEffect,
  mcpSelectionTotals,
  mcpServerFenced,
  mcpServerTotals,
  mcpStatusLabel,
  mcpStatusTone,
  withAllMcpTools,
  withMcpServerEnabled,
  withMcpToolEnabled,
  type McpSelectionDraft,
} from './mcpRegistry.ts'
import { useIsAdministrator } from './AccountSessionContext.ts'
import { McpOAuthCallbackDialog, McpSignInWaiting, useMcpHeaderSignIn } from './McpOAuthSignIn.tsx'
import { openAccountMcpServers } from './accountPanelLink.ts'
import { viewRouteHash } from './viewRoute.ts'
import { keepingFocus, useFocusAfter } from './focusRestore.ts'

/** The header control's latest read of the conversation's selection. */
export type McpSelectionLoad = { conversationId: string; selection: McpConversationSelection | null; loading: boolean; error: string | null }

/** The conversation's MCP selection panel, opened from the header control (McpConversationPanel.tsx). */
export function McpSelectionDialog({ conversationId, loaded, contextTokens, subagent, request, onAdopt, onClose, onRefresh }: {
  conversationId: string
  loaded: McpSelectionLoad
  /** The conversation's prompt in tokens, when known. */
  contextTokens: number | null
  subagent: boolean
  request: typeof api
  onAdopt: (selection: McpConversationSelection) => void
  onClose: () => void
  /** Re-reads the selection (a sign-in finished, or a read failed and is retried). */
  onRefresh: () => void
}) {
  const administrator = useIsAdministrator()
  const selection = loaded.selection
  const [draft, setDraft] = useState<McpSelectionDraft>({})
  const [base, setBase] = useState<McpConversationSelection | null>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [expanded, setExpanded] = useState<ReadonlySet<string>>(new Set())
  const lifetime = useRef<AbortController | null>(null)
  useEffect(() => {
    const controller = new AbortController()
    lifetime.current = controller
    return () => controller.abort()
  }, [])
  // The first read starts the draft; a later read (an /mcp reply elsewhere or a finished sign-in) replaces an unchanged draft only.
  if (selection !== null && selection !== base && (base === null || mcpSelectionChanges(base, draft) === null)) {
    setBase(selection); setDraft(mcpSelectionDraft(selection))
    if (base === null && selection.servers.length === 1) setExpanded(new Set([selection.servers[0]!.serverId]))
  }
  const view = base ?? selection
  const readOnly = subagent || (view?.readOnly ?? false)
  const editable = !readOnly && !saving
  const changes = view ? mcpSelectionChanges(view, draft) : null
  const { leave, dialog } = useDialogDraft(() => changes !== null)
  const totals = view ? mcpSelectionTotals(draft, view) : null
  // Signing in changes the registry, not this conversation's selection.
  const signIn = useMcpHeaderSignIn(request, onRefresh)
  const waiting = signIn.state?.phase === 'waiting' ? signIn.state : null

  const focusAfterRead = useFocusAfter(loaded.loading)
  const save = keepingFocus(async () => {
    const signal = lifetime.current?.signal
    if (!view || !changes || !editable || !signal) return
    setSaving(true); setError(null)
    try {
      const next = readMcpConversationSelection(await request<unknown>(mcpPaths.conversation(conversationId), { ...jsonRequest(changes, 'PUT'), signal }))
      if (signal.aborted) return
      onAdopt(next)
      onClose()
    } catch (failure) {
      if (signal.aborted) return
      const text = failureText(failure, 'The selection was not saved.')
      // A server an Administrator switched off or removed meanwhile cannot be saved again as it is.
      setError(failure instanceof ApiError && failure.code === 'server_disabled'
        ? `${text} Undo your changes to it, or cancel and open this panel again to see its current state.` : text)
    } finally {
      if (!signal.aborted) setSaving(false)
    }
  })

  const toggleExpanded = (serverId: string) => setExpanded(current => {
    const next = new Set(current)
    if (!next.delete(serverId)) next.add(serverId)
    return next
  })
  return <><Dialog busy={saving} className="mcp-dialog" description={readOnly
    ? 'This subagent uses its parent conversation’s MCP selection.'
    : `Choose the servers and tools this conversation’s agents can use.${view ? ` ${mcpSelectionEffect(view.newToolsAt, contextTokens)}` : ''}`}
  footer={<>
    {totals && <p className="mcp-dialog-total" aria-live="polite">Selected: <strong>{toolCount(totals.enabledTools)}</strong> · {approximateTokens(totals.tokenEstimate)}</p>}
    <button disabled={saving} onClick={onClose} type="button">{readOnly ? 'Close' : 'Cancel'}</button>
    {!readOnly && <button className="primary-button" disabled={!editable || changes === null} onClick={() => void save()} type="button">{saving ? 'Saving…' : 'Save'}</button>}
  </>} onClose={onClose} size="large" title="MCP tools">
    {readOnly && <p className="provider-switch-note mcp-dialog-note">Subagents inherit the parent conversation’s MCP selection; change it from the
      parent conversation.</p>}
    {error && <p className="error" role="alert">{error}</p>}
    {loaded.error && <p className="error" role="alert">{view ? `The selection could not be refreshed: ${loaded.error}` : loaded.error}{' '}
      <button className="link-button" disabled={loaded.loading} onClick={() => { focusAfterRead(); onRefresh() }} type="button">Retry</button></p>}
    {!view && loaded.loading && <p className="muted" role="status">Loading MCP servers…</p>}
    {view && view.servers.length === 0 && <p className="muted">No MCP servers are configured.{' '}
      {administrator ? <a href={viewRouteHash('settings', 'mcp')}>Open Settings → MCP servers</a>
        : 'Ask an Administrator to add a server before choosing tools.'}</p>}
    {view && view.servers.length > 0 && <ul className="mcp-panel-servers" aria-label="MCP servers">
      {view.servers.map(server => <McpPanelServer disabled={!editable} draft={draft} expanded={expanded.has(server.serverId)} key={server.serverId}
        onChange={setDraft} onToggle={() => toggleExpanded(server.serverId)} server={server} signIn={signIn.state?.serverId === server.serverId ? signIn.state : null}
        signInBusy={saving || signIn.state?.phase === 'starting' || signIn.state?.phase === 'waiting'} onSignIn={() => void signIn.start(server.serverId)}
        onPaste={() => signIn.setPasting(true)} onOpenAccount={saving ? null : () =>
          leave(() => { onClose(); openAccountMcpServers() })} />)}
    </ul>}
    {waiting?.pasting && <McpOAuthCallbackDialog key={waiting.flow.flowId} onClose={() => signIn.setPasting(false)} onCompleted={signIn.finish} request={request}
      server={waiting.server} />}
  </Dialog>{dialog}</>
}

function McpPanelServer({ server, draft, disabled, expanded, onChange, onToggle, signIn, signInBusy, onSignIn, onPaste, onOpenAccount }: {
  server: McpConversationServer
  draft: McpSelectionDraft
  disabled: boolean
  expanded: boolean
  onChange: (draft: McpSelectionDraft) => void
  onToggle: () => void
  /** This server's sign-in from the header, when one was started here. */
  signIn: ReturnType<typeof useMcpHeaderSignIn>['state']
  /** A sign-in (of any server) is starting or waiting. */
  signInBusy: boolean
  onSignIn: () => void
  onPaste: () => void
  /** Leaves for Account → MCP servers, where this account enters its own credential for a per-account server. */
  onOpenAccount: (() => void) | null
}) {
  const id = useId()
  const enabled = mcpDraftServerEnabled(draft, server)
  // A per-account server: this account's own credential, entered in Account by every role, never an Administrator's sign-in here.
  const perAccount = server.credentialMode === 'per_account'
  const needsOwn = mcpNeedsOwnCredential(server)
  // "sign-in" for an OAuth server, "credential" for a token or headers: the words Account → MCP servers uses.
  const ownNoun = mcpOwnCredentialNoun(server)
  const ownSignsIn = ownNoun === 'sign-in'
  const totals = mcpServerTotals(draft, server)
  const { filter, filtered, filtering } = useMcpToolFilter(server.name, server.tools)
  const attention = enabled && server.status === 'failed'
  const signInRequired = server.status === 'sign_in_required'
  // Nothing of a server an Administrator switched off or removed can be switched on. A removed one can be cleared here
  // (and, until saved, put back); one that is off is shown as off, and what this conversation chose waits as it is.
  const fenced = mcpServerFenced(server)
  const off = fenced && !server.removed
  const locked = disabled || off
  const administrator = useIsAdministrator()
  return <li className={`mcp-panel-server${enabled && !off ? '' : ' off'}`} aria-labelledby={`${id}-name`}>
    <div className="mcp-panel-server-heading">
      <label className="checkbox-label mcp-server-switch">
        <input aria-describedby={`${id}-summary`} checked={enabled && !off} disabled={locked || (fenced && !enabled && !server.enabled)} role="switch" type="checkbox"
          onChange={event => {
            onChange(withMcpServerEnabled(draft, server, event.target.checked))
            // On with no tool checked offers nothing: the tools to choose from open.
            if (event.target.checked && totals.checkedTools === 0 && !expanded) onToggle()
          }} />
        <span><strong id={`${id}-name`}>{server.name}</strong></span>
      </label>
      <span className={`status-chip ${needsOwn && server.status === 'sign_in_required' ? 'checking' : mcpStatusTone(server.status)}`}>{needsOwn && server.status === 'sign_in_required'
        ? `Needs your ${ownNoun}` : perAccount && server.status === null ? `Your ${ownNoun} is saved` : server.removed ? 'Removed' : mcpStatusLabel(server.status)}</span>
      <small className="mcp-panel-summary" id={`${id}-summary`}>
        {off ? `${enabled ? 'On' : 'Off'} here once it is on again · ${totals.checkedTools} of ${toolCount(server.tools.length)} checked`
          : enabled && needsOwn ? `Not offered yet · ${totals.checkedTools} of ${toolCount(server.tools.length)} checked`
          : enabled ? `${totals.enabledTools} of ${toolCount(server.tools.length)} · ${approximateTokens(totals.tokenEstimate)}`
          : `Off · ${totals.checkedTools} of ${toolCount(server.tools.length)} checked`}</small>
      <button aria-controls={`${id}-tools`} aria-expanded={expanded} aria-label={`${expanded ? 'Hide' : 'Show'} ${server.name} tools`}
        className="secondary-button mcp-expand" onClick={onToggle} type="button">{expanded ? 'Hide tools' : 'Tools'}</button>
    </div>
    {attention && <p className="mcp-panel-warning">The server is failing{server.lastError ? `: ${server.lastError}` : '.'} Its tools cannot be called until it is reachable.
      To retry your own connection now, send <code>/mcp reconnect {server.name}</code>.</p>}
    {fenced && <p className="mcp-panel-warning">{server.lastError ?? 'An Administrator switched this server off for every account.'}{' '}
      {off ? 'What this conversation chose is kept and counts again when the server is switched on.' : 'Its tools cannot be called.'}
      {off && administrator && <>{' '}<a href={viewRouteHash('settings', 'mcp')}>Settings → MCP servers</a></>}</p>}
    {perAccount && signInRequired && <div className="mcp-panel-signin mcp-panel-own-signin">
      <p className="mcp-panel-warning">{needsOwn
        ? `This server uses per-account credentials: everyone ${ownSignsIn ? 'signs in for themselves' : 'enters their own'}, and your agents use only yours. Until you have ${ownSignsIn ? 'signed in' : 'entered it'}, none of its tools is offered to your agents; what you select here is kept.`
        : `${server.lastError ?? (ownSignsIn ? 'Your sign-in to this server needs renewing.' : 'Your credential for this server needs entering again.')} Its tools cannot be called until then.`}</p>
      <button className="secondary-button" disabled={!onOpenAccount} type="button" onClick={onOpenAccount ?? undefined}
        aria-label={`Open Account → MCP servers to ${ownSignsIn ? 'sign in to' : 'enter your credential for'} ${server.name}`}>
        {needsOwn ? `${ownSignsIn ? 'Sign in' : 'Enter your credential'} under Account → MCP servers` : 'Open Account → MCP servers'}</button>
    </div>}
    {!perAccount && (signInRequired || signIn !== null) && <div className="mcp-panel-signin">
      {signInRequired && signIn?.phase !== 'waiting' && <>
        {administrator
          ? <>
            <p className="mcp-panel-warning">Sign-in required{server.lastError ? `: ${server.lastError}` : '.'} Its tools cannot be called until you sign in.</p>
            <button className="secondary-button" disabled={signInBusy} type="button" aria-label={`Sign in to ${server.name}`} onClick={onSignIn}>
              {signIn?.phase === 'starting' ? 'Starting sign-in…' : 'Sign in'}</button>
          </>
          : <p className="mcp-panel-warning">Sign-in required. Its tools cannot be called until an Administrator signs this server in; your selection here is kept.</p>}
      </>}
      {signIn?.phase === 'waiting' && <McpSignInWaiting disabled={false} flow={signIn.flow} onPaste={onPaste} server={signIn.server} />}
      {signIn?.phase === 'done' && <p className={signIn.tone === 'success' ? 'workspace-success' : 'error'} role={signIn.tone === 'success' ? 'status' : 'alert'}>{signIn.text}</p>}
    </div>}
    <div hidden={!expanded} id={`${id}-tools`}>
      {server.tools.length === 0 ? <p className="muted mcp-panel-empty">This server lists no tools yet. An Administrator can test it in Settings → MCP servers.</p> : <>
        {filter}
        {!filtering && <div className="mcp-panel-shortcuts" role="group" aria-label={`${server.name} shortcuts`}>
          <button className="secondary-button" disabled={locked || fenced} type="button" aria-label={`Select every ${server.name} tool`}
            onClick={() => onChange(withAllMcpTools(draft, server, true))}>All</button>
          <button className="secondary-button" disabled={locked} type="button" aria-label={`Select no ${server.name} tools`}
            onClick={() => onChange(withAllMcpTools(draft, server, false))}>None</button>
        </div>}
        <ul className="mcp-panel-tools" aria-label={`${server.name} tools`}>
          {filtered.map(tool => <McpPanelTool disabled={locked} draft={draft} fenced={fenced} key={tool.name} onChange={onChange} server={server} tool={tool} />)}
        </ul>
      </>}
    </div>
  </li>
}

function McpPanelTool({ server, tool, draft, disabled, fenced, onChange }: {
  server: McpConversationServer
  tool: McpConversationTool
  draft: McpSelectionDraft
  disabled: boolean
  /** The server was removed: a tool that is on can be unchecked; one that is off cannot be checked. */
  fenced: boolean
  onChange: (draft: McpSelectionDraft) => void
}) {
  const id = useId()
  const checked = mcpDraftToolEnabled(draft, server, tool)
  const [expanded, setExpanded] = useState(false)
  const long = tool.description && mcpLongToolDescription(tool.description)
  return <li className={`mcp-panel-tool${tool.unavailableReason ? ' unavailable' : ''}`}>
    <input aria-describedby={tool.description ? `${id}-description ${id}-details` : `${id}-details`} checked={checked} disabled={disabled || (fenced && !checked && !tool.enabled)} id={id} type="checkbox"
      onChange={event => onChange(withMcpToolEnabled(draft, server, tool, event.target.checked))} />
    <div className="mcp-panel-tool-body">
      <label className="mcp-panel-tool-name" htmlFor={id}><code>{tool.name}</code>{tool.title && <span>{tool.title}</span>}</label>
      {tool.description && <span className={`mcp-panel-tool-description${long && !expanded ? ' clamped' : ''}`}
        id={`${id}-description`}>{tool.description}</span>}
      {long && <button aria-controls={`${id}-description`} aria-expanded={expanded} className="link-button"
        onClick={() => setExpanded(value => !value)} type="button">{expanded ? 'Show less' : 'Show full description'}</button>}
      <div className="mcp-panel-tool-details" id={`${id}-details`}>
        <span className="mcp-panel-tool-badges">
          {isMcpResourceTool(tool) && <span className="tone-badge">Resources · by Harness</span>}
          {tool.readOnly && <span className="tone-badge tone-info">Read-only</span>}
          {tool.pending && <span className="tone-badge tone-warning">Changed · approved version used</span>}
          <span className="mcp-token-estimate">{approximateTokens(tool.tokenEstimate)}</span>
        </span>
        {tool.unavailableReason && <span className="mcp-panel-unavailable">Unavailable: {tool.unavailableReason}</span>}
      </div>
    </div>
  </li>
}
