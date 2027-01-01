import { useMcpToolFilter } from './McpToolFilter.tsx'
import { useReportUnsavedChanges } from './settingsDirty.ts'
import { Fragment, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import { ConfirmButton, SegmentedControl, WorkspaceSurfaceHeader } from './AppPrimitives.tsx'
import { compactByteCount } from './byteCount.ts'
import { CredentialHeaderRows, StoredCredentialActions } from './CredentialFields.tsx'
import { MAX_CREDENTIAL_TOKEN } from './httpCredential.ts'
import { Icon } from './icons.tsx'
import { approximateTokens, mcpPaths, toolCount } from './mcp.ts'
import {
  emptyMcpServerDraft,
  isMcpResourceTool,
  listedMcpTools,
  mcpLongToolDescription,
  mcpAccountCredentialsLostNote,
  mcpAuthNeedsSecret,
  mcpCredentialModeChangeNote,
  mcpCapabilityLabel,
  mcpConnectionOutcome,
  mcpDefaultTotals,
  mcpDefinitionDiff,
  mcpEffectiveCredentialAction,
  mcpResourceCountLabel,
  mcpResourceToolSummary,
  mcpSavedNotice,
  mcpSavedTestOutcome,
  mcpSaveFollowUp,
  mcpServerDraft,
  mcpServerDraftChanged,
  mcpServerErrorField,
  mcpServerFormUnaffected,
  mcpServerRequestBody,
  mcpStatusLabel,
  mcpStatusTone,
  mcpSwitchedNotice,
  mcpTransportLabels,
  mcpTransports,
  MCP_MAX_CALL_TIMEOUT_SECONDS,
  MCP_MAX_CLIENT_ID,
  MCP_MAX_CLIENT_SECRET,
  MCP_STATUS_POLL_MILLISECONDS,
  readMcpConnectionResult,
  readMcpPromptList,
  readMcpServer,
  readMcpServerList,
  readMcpServerResult,
  readMcpTool,
  readMcpToolList,
  validateMcpServerDraft,
  type McpAuthKind,
  type McpPrompt,
  type McpServer,
  type McpServerDraft,
  type McpServerDraftErrors,
  type McpServerField,
  type McpTool,
} from './mcpRegistry.ts'
import { KeyboardScrollable } from './messageBody.ts'
import { openAccountMcpServers } from './accountPanelLink.ts'
import { McpOAuthCallbackDialog, McpSignInWaiting, mcpSignInFailureText, mcpSignInStored, startMcpOAuthSignIn, type McpSignInFlow } from './McpOAuthSignIn.tsx'
import { FileDiffView } from './ToolCallDetails.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { pollWhileVisible } from './visiblePolling.ts'
import { formatDate, formatDateTime } from './dateTime.ts'
import { catchDroppedFocus, keepFocusInSection, keepingFocus } from './focusRestore.ts'

export type McpRegistryView = { count: number; rail: ReactNode; detail: ReactNode; title: string; description: string }
type Selection = { kind: 'none' } | { kind: 'add' } | { kind: 'server'; id: string }
type ToolsState = { serverId: string; tools: McpTool[] | null; loading: boolean; error: string | null }
type PromptsState = { serverId: string; prompts: McpPrompt[] | null; loading: boolean; error: string | null }

const when = (timestamp: string) => formatDateTime(timestamp)
const host = (url: string) => { try { return new URL(url).host } catch { return url } }

/**
 * Settings → MCP servers, for Administrators: the instance's remote MCP server registry, its connection status, each
 * server's advertised tools (defaults, read-only flags, pinned-definition review) and its prompts
 * (offered as slash commands) and resource counts. Like the
 * Channels registry it renders its own rail and detail through `children`. Unmounting stops every
 * request; reads load only while `active`.
 */
export function McpServerRegistry({ active, onSelect, request = api, children }: {
  active: boolean
  /** Shows the MCP detail pane (Settings section) when a rail item is chosen. */
  onSelect: (proceed?: () => void) => void
  request?: typeof api
  children: (view: McpRegistryView) => ReactNode
}) {
  const [servers, setServers] = useState<McpServer[] | null>(null)
  const [loading, setLoading] = useState(active)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [selection, setSelection] = useState<Selection>({ kind: 'none' })
  const [tools, setTools] = useState<ToolsState | null>(null)
  const [prompts, setPrompts] = useState<PromptsState | null>(null)
  const [busy, setBusy] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  // The sign-in this page started (its authorization page can be opened again) and the paste fallback's server.
  const [flow, setFlow] = useState<McpSignInFlow | null>(null)
  const [pasting, setPasting] = useState<string | null>(null)
  // The oauth server a save left signed out: its Sign in button takes focus once, so the next step is at hand.
  const [leadToSignIn, setLeadToSignIn] = useState<string | null>(null)
  // Counts the tests that followed a save: their outcome is shown at the top of the page, which the form is far below.
  const [revealOutcome, setRevealOutcome] = useState(0)
  const detailRef = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    if (revealOutcome > 0) detailRef.current?.querySelector(':scope > [role="alert"], :scope > [role="status"]')?.scrollIntoView({ block: 'nearest' })
  }, [revealOutcome])
  const lifetime = useRef<AbortController | null>(null)
  const listGeneration = useRef(0)
  const toolsGeneration = useRef(0)
  const promptsGeneration = useRef(0)
  const busyRef = useRef(false)
  // The server whose tools and prompts are shown: a result for another server (a test or sign-in that finished
  // after the Administrator chose a different one) must not replace them.
  const shownRef = useRef<string | null>(null)

  // Reads default to the registry's lifetime; there is none while inactive or after unmount, and then nothing is read.
  async function loadServers(signal = lifetime.current?.signal, announce = false) {
    if (!signal) return
    const isCurrent = latestRequestGuard(listGeneration, signal)
    if (announce) setLoading(true)
    try {
      const next = readMcpServerList(await request<unknown>(mcpPaths.servers, { signal }))
      if (!isCurrent()) return
      setServers(next); setLoadError(null)
    } catch (failure) {
      if (isCurrent()) setLoadError(failureText(failure, 'MCP servers could not be loaded.'))
    } finally {
      if (announce && !signal.aborted) setLoading(false)
    }
  }

  async function loadTools(serverId: string, signal = lifetime.current?.signal) {
    if (!signal || shownRef.current !== serverId) return
    const isCurrent = latestRequestGuard(toolsGeneration, signal)
    setTools(current => ({ serverId, tools: current?.serverId === serverId ? current.tools : null, loading: true, error: null }))
    try {
      const next = readMcpToolList(await request<unknown>(mcpPaths.tools(serverId), { signal }))
      if (isCurrent()) setTools({ serverId, tools: next, loading: false, error: null })
    } catch (failure) {
      if (isCurrent()) setTools(current => ({ serverId, tools: current?.serverId === serverId ? current.tools : null, loading: false,
        error: failureText(failure, 'The tool list could not be loaded.') }))
    }
  }

  async function loadPrompts(serverId: string, signal = lifetime.current?.signal) {
    if (!signal || shownRef.current !== serverId) return
    const isCurrent = latestRequestGuard(promptsGeneration, signal)
    setPrompts(current => ({ serverId, prompts: current?.serverId === serverId ? current.prompts : null, loading: true, error: null }))
    try {
      const next = readMcpPromptList(await request<unknown>(mcpPaths.prompts(serverId), { signal }))
      if (isCurrent()) setPrompts({ serverId, prompts: next, loading: false, error: null })
    } catch (failure) {
      if (isCurrent()) setPrompts(current => ({ serverId, prompts: current?.serverId === serverId ? current.prompts : null, loading: false,
        error: failureText(failure, 'The prompt list could not be loaded.') }))
    }
  }

  useEffect(() => {
    if (!active) return
    const controller = new AbortController()
    lifetime.current = controller
    void loadServers(controller.signal, true)
    return () => { controller.abort(); lifetime.current = null; busyRef.current = false; setBusy(null) }
    // request is a stable injected client; activation starts a new request generation.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active, request])

  const selectedId = selection.kind === 'server' ? selection.id : null
  useEffect(() => {
    shownRef.current = selectedId
    if (!active || selectedId === null) return
    void loadTools(selectedId)
    void loadPrompts(selectedId)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active, selectedId])

  // Connection attempts and sign-ins waiting for the browser settle on the server; both are re-read every 2 s.
  const connecting = active && (servers?.some(server => server.status === 'connecting' || server.oauth?.pendingFlow != null) ?? false)
  useEffect(() => {
    if (!connecting) return
    const controller = new AbortController()
    let first = true
    // The first refresh would repeat the read that just reported the attempt.
    pollWhileVisible(async () => { if (first) { first = false; return } await loadServers(controller.signal) },
      () => MCP_STATUS_POLL_MILLISECONDS, controller.signal)
    return () => controller.abort()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [connecting, request])

  const selected = selectedId === null ? null : servers?.find(server => server.id === selectedId) ?? null
  // A deleted or vanished server is no selection.
  if (selection.kind === 'server' && servers !== null && selected === null) setSelection({ kind: 'none' })
  // The sign-in this page started has finished once the server no longer reports it pending.
  const flowServer = flow === null ? null : servers?.find(server => server.id === flow.serverId) ?? null
  const flowSettled = flow !== null && servers !== null && flowServer?.oauth?.pendingFlow?.flowId !== flow.flowId
  useEffect(() => {
    if (!flowSettled) return
    setFlow(null)
    setPasting(null)
    if (flow === null || flowServer === null) return
    const stored = mcpSignInStored(flow, flowServer)
    if (stored && flowServer.status === 'connected') {
      setNotice(`${flowServer.name}: signed in and connected.`); setError(null)
      // The sign-in published the server's whole listing.
      void loadTools(flowServer.id)
      void loadPrompts(flowServer.id)
    } else if (!flowServer.oauth?.signedIn) setError(`${flowServer.name}: sign-in did not finish${flowServer.lastError ? `: ${flowServer.lastError}` : '.'}`)
    else if (!stored) setError(`${flowServer.name}: the new sign-in did not finish. The earlier sign-in is kept.`)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [flowSettled])

  function adoptServer(server: McpServer) {
    listGeneration.current += 1
    setServers(current => current === null ? [server]
      : current.some(item => item.id === server.id) ? current.map(item => item.id === server.id ? server : item) : [...current, server])
  }
  function adoptTool(serverId: string, tool: McpTool) {
    if (shownRef.current !== serverId) return
    toolsGeneration.current += 1
    setTools(current => current?.serverId === serverId && current.tools
      ? { ...current, loading: false, error: null, tools: current.tools.map(item => item.name === tool.name ? tool : item) } : current)
  }

  /**
   * One registry mutation at a time; the result is shown as the page's notice or error. The controls are disabled
   * while it runs, so the keyboard focus returns to the one that started it, or stays in its section.
   */
  const mutate = <T,>(key: string, action: (signal: AbortSignal) => Promise<T>, success: (value: T) => string | null,
    failed: (failure: unknown) => string | null): Promise<T | null> => keepingFocus(async () => {
    const signal = lifetime.current?.signal
    if (!signal) return null
    // The controls are disabled while a change runs, but a second action can arrive before that renders; say why
    // it did nothing instead of dropping it.
    if (busyRef.current) {
      setError('Another change to MCP servers is still in progress; try again when it finishes.')
      return null
    }
    busyRef.current = true
    setBusy(key); setError(null); setNotice(null)
    try {
      const value = await action(signal)
      if (signal.aborted) return null
      setNotice(success(value))
      return value
    } catch (failure) {
      if (!signal.aborted) setError(failed(failure))
      return null
    } finally {
      if (!signal.aborted) { busyRef.current = false; setBusy(null) }
    }
  }, { preventScroll: true, formField: false })()

  /** Resolves with the saved server; rejects with the failure, which the form shows at the field the server named. */
  async function saveServer(draft: McpServerDraft, saved: McpServer | null): Promise<McpServer> {
    let rejection: unknown = new Error('The request did not complete.')
    const result = await mutate(saved ? 'save' : 'create',
      async signal => readMcpServer(await request<unknown>(saved ? mcpPaths.server(saved.id) : mcpPaths.servers,
        { ...jsonRequest(mcpServerRequestBody(draft, saved), saved ? 'PUT' : 'POST'), signal })),
      server => mcpSavedNotice(saved === null, server, mcpSaveFollowUp(draft, saved, server)),
      failure => {
        rejection = failure
        if (mcpServerErrorField(failure) !== null) return null
        const text = failureText(failure, 'The server could not be saved.')
        return failure instanceof ApiError && failure.status === 409 && saved
          ? `${text} Its current settings are being loaded; review them and make your change again.` : text
      })
    if (result === null) {
      // Another Administrator changed or deleted the server: show what is there now (the form then offers to load it).
      if (saved && rejection instanceof ApiError && (rejection.status === 409 || rejection.status === 404)) void loadServers()
      throw rejection
    }
    adoptServer(result)
    // Offering prompts decides their command names and errors.
    if (saved && saved.offerPrompts !== result.offerPrompts) void loadPrompts(result.id)
    if (!saved) setSelection({ kind: 'server', id: result.id })
    // A new server, or one whose connection settings changed, is tested (or led to its sign-in) without another click.
    const followUp = mcpSaveFollowUp(draft, saved, result)
    if (followUp === 'test') void connect(result, 'test', saved === null ? 'created' : 'saved')
    else if (followUp === 'sign-in') setLeadToSignIn(result.id)
    return result
  }

  /** The server's one switch for every account. It is saved at once and leaves a changed form as it is. */
  async function switchServer(server: McpServer, enabled: boolean) {
    const result = await mutate(`switch:${server.id}`, async signal => readMcpServer(await request<unknown>(mcpPaths.server(server.id),
      { ...jsonRequest({ expectedRevision: server.revision, enabled, credential: { action: 'keep' } }, 'PUT'), signal })), mcpSwitchedNotice,
    failure => `${server.name}: ${failureText(failure, 'the switch was not saved.')} Reloading current servers.`)
    if (result) adoptServer(result)
    else void loadServers()
  }

  async function deleteServer(server: McpServer) {
    const done = await mutate('delete', async signal => { await request<unknown>(mcpPaths.deleteServer(server), { method: 'DELETE', signal }); return true },
      () => `${server.name} deleted.`, failure => `${failureText(failure, 'The server could not be deleted.')} Reloading current servers.`)
    if (done) {
      listGeneration.current += 1
      setServers(current => current?.filter(item => item.id !== server.id) ?? null)
      setSelection({ kind: 'none' })
    } else void loadServers()
  }

  /** `after`: the test follows a save of this server, whose notice it completes. */
  async function connect(server: McpServer, kind: 'test' | 'refresh', after?: 'created' | 'saved') {
    const result = await mutate(kind, async signal => readMcpConnectionResult(await request<unknown>(kind === 'test' ? mcpPaths.test(server.id)
      : mcpPaths.refresh(server.id), { ...jsonRequest({ expectedRevision: server.revision }), signal }), server.id),
    value => after ? mcpSavedTestOutcome(after === 'created', value).notice : mcpConnectionOutcome(kind, value).notice,
    failure => failureText(failure, kind === 'test' ? 'The connection test failed.' : 'The tool list could not be refreshed.'))
    // The save itself succeeded, whatever became of its test.
    if (after && !result && !lifetime.current?.signal.aborted) setNotice(mcpSavedNotice(after === 'created', server, null))
    if (after && !lifetime.current?.signal.aborted) setRevealOutcome(count => count + 1)
    if (result) {
      adoptServer(result.server)
      // After a save, why the test failed; otherwise a failure the server's status does not show (a listing that
      // failed on a connected session).
      const failed = after ? mcpSavedTestOutcome(after === 'created', result).error : mcpConnectionOutcome(kind, result).error
      if (failed !== null) setError(failed)
      if (shownRef.current === server.id) {
        toolsGeneration.current += 1
        setTools({ serverId: server.id, tools: result.tools, loading: false, error: null })
        // The connection also re-listed the server's prompts.
        void loadPrompts(server.id)
      }
    } else {
      // The attempt may have changed the recorded status.
      void loadServers()
    }
  }

  async function signIn(server: McpServer) {
    const started = await mutate('sign-in', signal => startMcpOAuthSignIn(request, server, signal),
      ({ result }) => result.authorizationUrl !== null ? null
        : result.server.status === 'connected' ? `${result.server.name}: connected without a browser sign-in.` : null,
      failure => {
        const text = mcpSignInFailureText(failure)
        return failure instanceof ApiError && failure.status === 409 ? `${text} Reloading the server.` : text
      })
    if (started) {
      adoptServer(started.result.server)
      setFlow(started.flow)
    } else {
      // A refused or failed start may have changed the recorded status or revision.
      void loadServers()
    }
  }

  async function signOut(server: McpServer) {
    const result = await mutate('sign-out', async signal => readMcpServerResult(await request<unknown>(mcpPaths.oauthSignOut(server.id),
      { ...jsonRequest({ expectedRevision: server.revision }), signal }), server.id),
    value => `${value.name}: signed out. Its tools cannot be used until you sign in again.`,
    failure => `${failureText(failure, 'Signing out failed.')} Reloading the server.`)
    if (result) { adoptServer(result); setFlow(null) }
    else void loadServers()
  }

  // Ends the sign-in waiting for the browser; a server that was signed in before the new attempt stays signed in.
  async function cancelSignIn(server: McpServer) {
    const result = await mutate('cancel-sign-in', async signal => readMcpServerResult(await request<unknown>(mcpPaths.oauthCancel(server.id),
      { method: 'POST', signal }), server.id),
    value => value.oauth?.signedIn ? `${value.name}: the new sign-in was cancelled. The server is still signed in.` : `${value.name}: the sign-in was cancelled.`,
    failure => `${failureText(failure, 'The sign-in was not cancelled.')} Reloading the server.`)
    if (result) { adoptServer(result); setFlow(null) }
    else void loadServers()
  }

  async function changeTool(server: McpServer, tool: McpTool, change: { defaultEnabled: boolean } | { readOnly: boolean }) {
    const result = await mutate(`tool:${tool.name}`, async signal => readMcpTool(await request<unknown>(mcpPaths.tool(server.id, tool.name),
      { ...jsonRequest(change, 'PUT'), signal })), () => null,
    failure => `${tool.name}: ${failureText(failure, 'the change was not saved.')}`)
    if (result) adoptTool(server.id, result)
    else void loadTools(server.id)
  }

  async function approveTool(server: McpServer, tool: McpTool) {
    const result = await mutate(`tool:${tool.name}`, async signal => readMcpTool(await request<unknown>(mcpPaths.approve(server.id, tool.name),
      { ...jsonRequest({ pendingSha256: tool.pendingSha256 ?? tool.definitionSha256 }), signal })),
    () => tool.pendingSha256 === null ? `${tool.name}: approved; it can now be selected in conversations.`
      : `${tool.name}: the changed definition is approved; conversations that use it see it from their next turn.`,
    failure => `${tool.name}: ${failureText(failure, 'the definition was not approved.')} Reloading the tool list.`)
    if (result) adoptTool(server.id, result)
    else void loadTools(server.id)
  }

  // The Settings owner must confirm before replacing the mounted form, including
  // when selecting another server in this registry.
  const choose = (next: Selection) => {
    // The selected row stays in the rail alongside other Settings sections.
    // Reveal it through the section guard without replacing an open draft.
    if (selection.kind === next.kind && (next.kind !== 'server' || selectedId === next.id)) {
      onSelect()
      return
    }
    onSelect(() => {
      setSelection(next); setNotice(null); setError(null)
      // The list may be minutes old: an opened server shows its current status and revision.
      if (next.kind === 'server') void loadServers()
    })
  }
  const messages = <>
    {error && <p className="error" role="alert">{error}</p>}
    {notice && <p className="workspace-success" role="status">{notice}</p>}
  </>

  const changingRegistry = busy === 'create' || busy === 'delete'
  const rail = <>
    <button className="rail-action" disabled={changingRegistry} onClick={() => choose({ kind: 'add' })} type="button">
      <span className="rail-action-icon" aria-hidden="true"><Icon name="plus" /></span>
      <span><strong>Add server</strong><small>Connect a remote MCP server</small></span>
      <span className="row-arrow" aria-hidden="true">›</span>
    </button>
    <div className="provider-rail-list settings-registry-list" aria-busy={loading}>
      {loading && <p className="muted" role="status">Loading MCP servers…</p>}
      {!loading && loadError && servers === null && <p className="error" role="alert">{loadError}</p>}
      {!loading && servers?.length === 0 && <p className="muted">No MCP servers yet.</p>}
      {servers?.map(server => <article className={`provider-rail-card ${selectedId === server.id ? 'selected' : ''}`} key={server.id}>
        <button aria-current={selectedId === server.id ? 'true' : undefined} className="provider-card-select" disabled={changingRegistry} onClick={() => choose({ kind: 'server', id: server.id })} type="button">
          <span><strong>{server.name}</strong><small>{host(server.url)}</small></span>
          {server.enabled && <span className={`status-chip ${mcpStatusTone(server.status)}`}>{mcpStatusLabel(server.status)}</span>}
        </button>
        <div className="mcp-rail-foot">
          <div className="provider-badges">
            <span>{mcpTransportLabels[server.transport]}</span>
            {server.defaultEnabled && <span>On by default</span>}
            {server.credentialMode === 'per_account' && <span>Per account</span>}
            {server.allowPrivateNetwork && <span>Private network</span>}
          </div>
          <McpServerSwitch disabled={busy !== null} label={`Use ${server.name}`} onChange={enabled => void switchServer(server, enabled)} server={server} />
        </div>
      </article>)}
    </div>
  </>

  const busyAny = busy !== null
  const detail = <div className="settings-group mcp-settings" ref={detailRef}>
    {loadError && servers !== null && <p className="error" role="alert">Servers could not be refreshed: {loadError}</p>}
    {messages}
    {selection.kind === 'none' && <McpIntroduction servers={servers} loading={loading} onAdd={() => choose({ kind: 'add' })}
      onReload={keepFocusInSection(() => loadServers(undefined, true))} />}
    {selection.kind === 'add' && <McpServerForm busy={busyAny} key="new" onCancel={() => choose({ kind: 'none' })}
      onSave={saveServer} saved={null} />}
    {/* The editor, filter and tool list share one lifetime per server. */}
    {selected && <Fragment key={selected.id}>
      <McpServerStatus busy={busy} onConnect={kind => void connect(selected, kind)} onSwitch={enabled => void switchServer(selected, enabled)} server={selected} />
      {selected.accountCredentials && <McpPerAccountSection accounts={selected.accountCredentials} server={selected} />}
      {selected.oauth && selected.credentialMode === 'shared' && <McpOAuthSection busy={busy} flow={flow} lead={leadToSignIn === selected.id} oauth={selected.oauth}
        onLed={() => setLeadToSignIn(null)} onPaste={() => setPasting(selected.id)}
        onCancelSignIn={() => void cancelSignIn(selected)} onSignIn={() => void signIn(selected)} onSignOut={() => void signOut(selected)} server={selected} />}
      {pasting === selected.id && <McpOAuthCallbackDialog onClose={() => setPasting(null)} request={request} server={selected}
        onCompleted={server => { adoptServer(server); setPasting(null) }} />}
      <McpToolList busy={busy} onApprove={tool => void approveTool(selected, tool)} onChange={(tool, change) => void changeTool(selected, tool, change)}
        onReload={keepFocusInSection(() => loadTools(selected.id))} server={selected}
        state={tools?.serverId === selected.id ? tools : null} />
      <McpPromptList onReload={keepFocusInSection(() => loadPrompts(selected.id))} server={selected}
        state={prompts?.serverId === selected.id ? prompts : null} />
      <McpServerForm busy={busyAny} onSave={saveServer} saved={selected}
        onReload={() => void loadServers()} />
      <section aria-labelledby="mcp-server-delete-title" className={`${workspaceClasses.surface} mcp-danger`}>
        <WorkspaceSurfaceHeader title="Delete server" titleId="mcp-server-delete-title"
          description="Removes the server, its stored credential and its tools for every account. A conversation that had it on shows it as removed." />
        <div className="settings-actions">
          <ConfirmButton key={`${selected.id}:${selected.revision}`} className="danger" confirmLabel="Confirm deletion" disabled={busyAny} label={`Delete ${selected.name}`}
            message={`Delete ${selected.name}? Its tools disappear from every conversation from the next turn and its stored credential is deleted. Past transcripts keep their tool calls.`}
            onConfirm={() => void deleteServer(selected)}>Delete server</ConfirmButton>
        </div>
      </section>
    </Fragment>}
  </div>

  return children({
    count: servers?.length ?? 0,
    rail,
    detail,
    title: selection.kind === 'add' ? 'Add MCP server' : selected?.name ?? 'MCP servers',
    description: selection.kind === 'add' ? 'Connect a remote MCP server; its tools become available to your agents.'
      : selected ? selected.url : 'Remote MCP servers whose tools your agents can use, server by server and tool by tool.',
  })
}

function McpIntroduction({ servers, loading, onAdd, onReload }: {
  servers: McpServer[] | null; loading: boolean; onAdd: () => void; onReload: () => void
}) {
  return <section aria-labelledby="mcp-intro-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader title="MCP servers" titleId="mcp-intro-title" meta="Tool servers"
      actions={<><button type="button" disabled={loading} onClick={onReload}>Reload</button>
        <button className="primary-button" type="button" onClick={onAdd}>Add server</button></>} />
    <p>Harness connects from its own server to remote MCP servers (Streamable HTTP, or legacy SSE) and offers their tools to your agents as
      ordinary tools. Nothing runs locally, and credentials never reach a sandbox.</p>
    <p className="muted">Each conversation chooses its servers and tools in the <strong>MCP</strong> control of its header; these settings decide what new
      conversations start with. Tool descriptions and results come from a third party and are treated as untrusted data. Deny rules and
      Plan mode apply as for every tool, and a changed tool definition waits here for your approval.</p>
    {servers !== null && servers.length > 0 && <p className="muted">{servers.length} server{servers.length === 1 ? '' : 's'} configured. Choose one to see its status and tools.</p>}
  </section>
}

/** Whether anyone's agents use the server at all. */
function McpServerSwitch({ server, label, disabled, describedBy, onChange }: {
  server: McpServer; label: string; disabled: boolean; describedBy?: string; onChange: (enabled: boolean) => void
}) {
  return <label className="checkbox-label mcp-server-switch">
    <input aria-describedby={describedBy} aria-label={label} checked={server.enabled} disabled={disabled} role="switch" type="checkbox"
      onChange={event => onChange(event.target.checked)} />
    <span aria-hidden="true">{server.enabled ? 'On' : 'Off'}</span>
  </label>
}

function McpServerStatus({ server, busy, onConnect, onSwitch }: {
  server: McpServer; busy: string | null; onConnect: (kind: 'test' | 'refresh') => void; onSwitch: (enabled: boolean) => void
}) {
  return <section aria-labelledby="mcp-status-title" className={workspaceClasses.surface} aria-busy={busy === 'test' || busy === 'refresh'}>
    <WorkspaceSurfaceHeader title="Connection" titleId="mcp-status-title"
      description="Tests and refreshes use the saved settings. Save changes first."
      meta={<span className={`status-chip ${mcpStatusTone(server.status)}`}>{mcpStatusLabel(server.status)}</span>}
      actions={<>
        <button type="button" className="secondary-button" disabled={busy !== null} onClick={event => {
          const field = event.currentTarget.closest('.mcp-settings')?.querySelector<HTMLInputElement>('.mcp-server-form input[type="url"]')
          field?.focus()
          field?.scrollIntoView({ block: 'center' })
        }}>Edit settings</button>
        <button type="button" disabled={busy !== null} onClick={() => onConnect('test')}>{busy === 'test' ? 'Testing…' : 'Test connection'}</button>
        <button type="button" disabled={busy !== null} onClick={() => onConnect('refresh')}>{busy === 'refresh' ? 'Refreshing…' : 'Refresh tools'}</button>
      </>} />
    <div className="mcp-server-power" data-off={!server.enabled || undefined}>
      <McpServerSwitch describedBy="mcp-server-power-help" disabled={busy !== null} label="Use this server" onChange={onSwitch} server={server} />
      <p id="mcp-server-power-help">{server.enabled
        ? 'Every account can use this server. Switched off, its tools and instructions leave every conversation and Harness no longer connects to it.'
        : 'Off for every account: no agent gets its tools or instructions, and Harness does not connect to it. A test or refresh here connects once and closes again.'}
        {' '}Its settings and what each conversation chose are kept. After a switch, each conversation that uses the server reads its context once more.</p>
    </div>
    {(busy === 'test' || busy === 'refresh') && <p className="muted" role="status">{busy === 'test' ? 'Connecting and listing tools…' : 'Listing tools…'}</p>}
    {server.status === 'failed' && <p className="error">{server.lastError ?? 'The last connection attempt failed.'}</p>}
    {server.accountCredentials && <p className="muted mcp-own-credential-note">This server uses per-account credentials, so a test or refresh connects once with
      <strong> your own</strong> {server.authKind === 'oauth' ? 'sign-in' : 'credential'} and closes again{server.accountCredentials.own ? '.' : '; you have not entered it yet (Account → MCP servers).'}</p>}
    {server.status === 'sign_in_required' && <p className="storage-warning">
      {server.accountCredentials ? 'Open Account → MCP servers to update your own credential.'
        : server.oauth?.pendingFlow ? 'Finish the pending sign-in below.'
          : server.oauth?.unavailableReason ? 'See Sign-in below for the setup needed to connect.'
            : server.authKind === 'oauth' ? 'Connect this server in the Sign-in section below.' : 'Check the saved credential below.'}
      {(!server.oauth || server.accountCredentials) && server.lastError && <> {server.lastError}</>}</p>}
    {server.status === 'disabled' && server.lastError && <p className="error">The last connection attempt failed: {server.lastError}</p>}
    {server.status === null && <p className="muted">Not contacted yet. Test the connection to list its tools.</p>}
    <dl className="provider-detail-grid mcp-facts">
      <div><dt>Last checked</dt><dd>{server.lastCheckedAt ? when(server.lastCheckedAt) : 'Never'}</dd></div>
      <div><dt>Protocol</dt><dd>{server.protocolEra ?? 'Not negotiated yet'}</dd></div>
      <div><dt>Server</dt><dd>{server.serverInfo ? `${server.serverInfo.title ?? server.serverInfo.name} ${server.serverInfo.version}` : 'Unknown'}</dd></div>
      <div><dt>Transport</dt><dd>{mcpTransportLabels[server.transport]}</dd></div>
      <div><dt>Offers</dt><dd>{mcpCapabilityLabel(server.capabilities)}</dd></div>
      <div><dt>Resources</dt><dd>{server.resources ? mcpResourceCountLabel(server.resources)
        : server.capabilities === null ? 'Not connected yet' : server.capabilities.resources ? 'Not counted yet' : 'None'}</dd></div>
    </dl>
    {server.instructions && <details className="mcp-details">
      <summary>Server instructions <small>third-party text, given to the model as untrusted</small></summary>
      <KeyboardScrollable as="pre" className="mcp-code" label={`${server.name} instructions`}>{server.instructions}</KeyboardScrollable>
    </details>}
  </section>
}

/** A per-account server: what the mode means, how many accounts have entered a credential (never who), and the way to one's own. */
function McpPerAccountSection({ server, accounts }: { server: McpServer; accounts: { count: number; own: boolean } }) {
  const noun = server.authKind === 'oauth' ? 'signed in' : 'entered a credential'
  return <section aria-labelledby="mcp-per-account-title" className={workspaceClasses.surface}>
    <WorkspaceSurfaceHeader title="Per-account credentials" titleId="mcp-per-account-title"
      description="Each account uses only its own credential on this server; Harness stores no shared one, and nobody’s is used for anyone else."
      meta={<span className="status-chip" data-testid="mcp-account-count">{accounts.count === 1 ? '1 account has' : `${accounts.count} accounts have`} {noun}</span>} />
    <p className="muted">Every account {server.authKind === 'oauth' ? 'signs in' : 'enters its credential'} under <strong>Account → MCP servers</strong>. Until an
      account has, the server shows it as needing its sign-in and its tools are not offered to that account’s agents. Who has is not shown here.</p>
    <p className="muted">The tools and prompts listed here are what <strong>your</strong> credential sees. Each account is offered only those its own
      credential lists with the same definition, so what one account’s credential alone can see is never shown to another.</p>
    <p className={accounts.own ? 'muted' : 'storage-warning'}>{accounts.own
      ? `You have ${noun} for your own account; Test connection and Refresh tools use it.`
      : `You have not ${noun} for your own account yet, so Test connection and Refresh tools cannot list this server’s tools.`}</p>
    <div className="settings-actions"><button className="secondary-button" type="button" onClick={openAccountMcpServers}>
      {accounts.own ? 'Open Account → MCP servers' : `${server.authKind === 'oauth' ? 'Sign in' : 'Enter your credential'} under Account → MCP servers`}</button></div>
  </section>
}

/** An oauth server's sign-in: state, the granted access, and Sign in / Sign out. */
function McpOAuthSection({ server, oauth, flow, busy, lead, onLed, onSignIn, onSignOut, onCancelSignIn, onPaste }: {
  /** Ends the waiting sign-in and keeps what was signed in before it. */
  onCancelSignIn: () => void
  server: McpServer
  oauth: NonNullable<McpServer['oauth']>
  flow: McpSignInFlow | null
  busy: string | null
  /** A save just left this server signed out: bring the section into view and focus Sign in, once. */
  lead: boolean
  onLed: () => void
  onSignIn: () => void
  onSignOut: () => void
  onPaste: () => void
}) {
  const available = oauth.redirectUri !== null
  const signInButton = useRef<HTMLButtonElement>(null)
  useEffect(() => {
    // The button is disabled while the save is still reported as busy.
    if (!lead || busy !== null) return
    signInButton.current?.closest('section')?.scrollIntoView({ block: 'nearest' })
    signInButton.current?.scrollIntoView({ block: 'nearest' })
    signInButton.current?.focus({ preventScroll: true })
    onLed()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [lead, busy])
  const pending = oauth.pendingFlow
  const chip = pending ? <span className="status-chip checking">Waiting for sign-in</span>
    : oauth.signedIn && server.status !== 'sign_in_required' ? <span className="status-chip reachable">Signed in</span>
      : !server.enabled ? <span className="status-chip">Not signed in</span>
      : <span className="status-chip checking">Sign-in required</span>
  return <section aria-labelledby="mcp-oauth-title" className={`${workspaceClasses.surface} mcp-oauth`} aria-busy={busy === 'sign-in' || busy === 'sign-out'}>
    <WorkspaceSurfaceHeader title="Sign-in" titleId="mcp-oauth-title" meta={chip}
      description="OAuth: you approve access in the server’s own sign-in page; Harness keeps the tokens encrypted and refreshes them."
      actions={<>
        {pending
          ? <button className="secondary-button" disabled={busy !== null} type="button" onClick={onCancelSignIn}>
            {busy === 'cancel-sign-in' ? 'Cancelling…' : 'Cancel sign-in'}</button>
          : <button className={oauth.signedIn ? undefined : 'primary-button'} disabled={busy !== null || !available} ref={signInButton} type="button" onClick={onSignIn}>
            {busy === 'sign-in' ? 'Starting sign-in…' : oauth.signedIn ? 'Sign in again' : 'Sign in'}</button>}
        {oauth.signedIn && <ConfirmButton key={`sign-out:${server.revision}:${oauth.pendingFlow?.flowId ?? ''}`}
          className="danger-button" confirmLabel="Confirm sign out" disabled={busy !== null}
          message={`Sign out of ${server.name} for every account? This removes the shared tokens, closes all sessions for this server and cancels any pending sign-in. A pre-registered client stays configured.`}
          onConfirm={onSignOut}>{busy === 'sign-out' ? 'Signing out…' : 'Sign out'}</ConfirmButton>}
      </>} />
    {!available && <p className="storage-warning" role="note">Sign-in is unavailable: {oauth.unavailableReason}</p>}
    {oauth.stepUpScope && <p className="storage-warning">The server asks for more access (<code>{oauth.stepUpScope}</code>).
      {available && !pending && ' Sign in again to grant it.'}</p>}
    {oauth.signedIn && <p className="muted mcp-oauth-hint">Signing out removes the shared tokens and closes every account’s sessions on this server.
      {pending && ' Cancel sign-in stops only the new attempt.'}</p>}
    {available && !pending && server.status === 'sign_in_required' && !oauth.stepUpScope && <p className="error">{server.lastError ?? 'Sign in to use this server’s tools.'}</p>}
    {pending && <>
      <McpSignInWaiting disabled={busy !== null} flow={flow} onPaste={onPaste} server={server} />
      <div className="settings-actions">
        <small>Restarting replaces the waiting sign-in and invalidates its link.</small>
        <ConfirmButton key={pending.flowId} className="secondary-button" disabled={busy !== null || !available}
          confirmLabel="Confirm restart" onConfirm={onSignIn}
          message="Restart sign-in? The current attempt will stop and its link will no longer work.">
          {busy === 'sign-in' ? 'Restarting…' : 'Restart sign-in'}
        </ConfirmButton>
      </div>
    </>}
    <dl className="provider-detail-grid mcp-facts">
      <div><dt>Issuer</dt><dd>{oauth.issuer ?? (oauth.signedIn ? 'Unknown' : 'Not signed in')}</dd></div>
      <div><dt>Granted scope</dt><dd>{oauth.scope ? <code>{oauth.scope}</code> : oauth.signedIn ? 'None reported' : 'Not signed in'}</dd></div>
      <div><dt>Access token expires</dt><dd>{oauth.expiresAt ? when(oauth.expiresAt) : oauth.signedIn ? 'Not reported' : 'Not signed in'}</dd></div>
      <div><dt>Redirect URI</dt><dd>{oauth.redirectUri ? <code>{oauth.redirectUri}</code> : 'Unavailable'}</dd></div>
    </dl>
    {available && <p className="muted mcp-oauth-hint">A pre-registered client (below) must allow the redirect URI above; without one, Harness registers itself
      with the authorization server when it supports that.</p>}
  </section>
}

function McpToolList({ server, state, busy, onChange, onApprove, onReload }: {
  server: McpServer
  state: ToolsState | null
  busy: string | null
  onChange: (tool: McpTool, change: { defaultEnabled: boolean } | { readOnly: boolean }) => void
  onApprove: (tool: McpTool) => void
  onReload: () => void
}) {
  const all = state?.tools ?? null
  const tools = all ? listedMcpTools(all) : null
  const removed = all && tools ? all.length - tools.length : 0
  const defaults = tools ? mcpDefaultTotals(tools) : null
  const { filter, filtered } = useMcpToolFilter(server.name, tools ?? [])
  const pending = tools?.filter(tool => tool.pendingDefinition !== null).length ?? 0
  const held = tools?.filter(tool => tool.awaitingApproval && tool.pendingDefinition === null).length ?? 0
  return <section aria-labelledby="mcp-tools-title" className={workspaceClasses.surface} aria-busy={state?.loading ?? true}>
    <WorkspaceSurfaceHeader title="Tools" titleId="mcp-tools-title"
      description={tools ? `${toolCount(tools.length)} advertised · ${toolCount(defaults!.enabledTools)} on by default (${approximateTokens(defaults!.tokenEstimate)})` : undefined}
      meta={pending + held > 0 ? <span className="tone-badge tone-warning">{pending + held} awaiting approval</span> : undefined}
      actions={<button type="button" disabled={busy?.startsWith('tool:') || (state?.loading ?? true)} onClick={onReload}>Reload</button>} />
    {state?.loading && <p className="muted" role="status">Loading tools…</p>}
    {state?.error && <p className="error" role="alert">{state.error}</p>}
    {pending > 0 && <p className="storage-warning">The server changed {pending === 1 ? 'a tool definition' : `${pending} tool definitions`}. Conversations keep
      using the approved definition until you review the change and approve it.</p>}
    {held > 0 && <p className="storage-warning">The server added {held === 1 ? 'a tool' : `${held} tools`} since the last refresh. No conversation can select {held === 1 ? 'it' : 'them'} until you approve {held === 1 ? 'it' : 'them'} or refresh the tools.</p>}
    {tools && tools.length === 0 && <p className="muted">No tools listed yet. Test the connection or refresh the tools.</p>}
    {tools && tools.length > 0 && <p className="muted">Tools discovered later start off everywhere. “On by default” applies to new conversations only;
      each conversation keeps its own selection.</p>}
    {filter}
    {filtered.length > 0 && <ul className="mcp-tool-list" aria-label={`${server.name} tools`}>
      {filtered.map(tool => <McpToolRow busy={state?.loading ? 'reload' : busy} key={tool.name} onApprove={() => onApprove(tool)} onChange={change => onChange(tool, change)}
        server={server} tool={tool} />)}
    </ul>}
    {removed > 0 && <p className="muted">{removed} tool{removed === 1 ? '' : 's'} the server no longer lists {removed === 1 ? 'is' : 'are'} hidden and never offered to the model.</p>}
  </section>
}

function McpPromptList({ server, state, onReload }: { server: McpServer; state: PromptsState | null; onReload: () => void }) {
  const prompts = state?.prompts ?? null
  const present = prompts?.filter(prompt => prompt.removedAt === null) ?? []
  const commands = present.filter(prompt => prompt.commandName !== null && prompt.commandError === null).length
  return <section aria-labelledby="mcp-prompts-title" className={workspaceClasses.surface} aria-busy={state?.loading ?? true}>
    <WorkspaceSurfaceHeader title="Prompts" titleId="mcp-prompts-title"
      description={prompts ? `${present.length} prompt${present.length === 1 ? '' : 's'} listed${server.offerPrompts
        ? ` · ${commands} offered as slash command${commands === 1 ? '' : 's'}` : ' · not offered as commands'}` : undefined}
      actions={<button type="button" disabled={state?.loading ?? true} onClick={onReload}>Reload</button>} />
    {state?.loading && <p className="muted" role="status">Loading prompts…</p>}
    {state?.error && <p className="error" role="alert">{state.error}</p>}
    {prompts && prompts.length === 0 && <p className="muted">{server.capabilities === null ? 'Not connected yet. Test the connection to list its prompts.'
      : server.capabilities.prompts ? 'The server lists no prompts.' : 'This server offers no prompts.'}</p>}
    {present.length > 0 && <p className="muted">{server.offerPrompts
      ? <>Each prompt is a slash command in conversations where {server.name} is on: type <code>/</code> in the composer. Its text comes from the server and is third-party content.</>
      : <>“Offer prompts as commands” is off in the server settings below, so these prompts are not slash commands.</>}</p>}
    {prompts && prompts.length > 0 && <ul className="mcp-tool-list" aria-label={`${server.name} prompts`}>
      {prompts.map(prompt => <McpPromptRow key={prompt.name} prompt={prompt} />)}
    </ul>}
  </section>
}

function McpPromptRow({ prompt }: { prompt: McpPrompt }) {
  const id = useId()
  const removed = prompt.removedAt !== null
  return <li aria-labelledby={`${id}-name`} className={`mcp-tool mcp-prompt${removed ? ' removed' : ''}`}>
    <div className="mcp-tool-heading">
      <span className="mcp-tool-name" id={`${id}-name`}><code>{prompt.commandName ? `/${prompt.commandName}` : prompt.name}</code>
        {prompt.title && <span>{prompt.title}</span>}</span>
      <span className="mcp-tool-badges">
        {removed && <span className="tone-badge">Removed {formatDate(prompt.removedAt!)}</span>}
        {!removed && prompt.commandError && <span className="tone-badge tone-danger">Not offered</span>}
      </span>
    </div>
    {prompt.commandName && <p className="mcp-tool-meta">Server prompt <code>{prompt.name}</code></p>}
    {removed && <p className="mcp-tool-meta">The server no longer lists this prompt; it is not offered.</p>}
    {!removed && prompt.commandError && <p className="error">Not offered as a command: {prompt.commandError}</p>}
    {prompt.description && <div className="mcp-tool-description"><p>{prompt.description}</p></div>}
    {prompt.arguments.length === 0 ? <p className="mcp-tool-meta">No arguments.</p>
      : <ul aria-label={`${prompt.name} arguments`} className="mcp-prompt-arguments">
        {prompt.arguments.map(argument => <li key={argument.name}>
          <code>{argument.name}</code>
          <span className={argument.required ? 'mcp-argument-required' : 'mcp-argument-optional'}>{argument.required ? 'required' : 'optional'}</span>
          {argument.title && <span>{argument.title}</span>}
          {argument.description && <small>{argument.description}</small>}
        </li>)}
      </ul>}
  </li>
}

function McpToolRow({ server, tool, busy, onChange, onApprove }: {
  server: McpServer
  tool: McpTool
  busy: string | null
  onChange: (change: { defaultEnabled: boolean } | { readOnly: boolean }) => void
  onApprove: () => void
}) {
  const id = useId()
  const [expanded, setExpanded] = useState(false)
  const description = tool.description ?? ''
  const long = mcpLongToolDescription(description)
  const disabled = busy !== null
  const resourceTool = isMcpResourceTool(tool)
  const hintedReadOnly = tool.annotations?.readOnlyHint === true
  // The line diff is up to MAX_DIFF_CELLS of work; the registry re-renders on every status poll and
  // busy change, while a tool object changes only when that tool is re-read or updated.
  const pendingDiff = useMemo(() => tool.pendingDefinition && mcpDefinitionDiff(tool, tool.pendingDefinition), [tool])
  return <li className="mcp-tool" aria-labelledby={`${id}-name`}>
    <div className="mcp-tool-heading">
      <span className="mcp-tool-name" id={`${id}-name`}><code>{tool.name}</code>{tool.title && <span>{tool.title}</span>}</span>
      <span className="mcp-tool-badges">
        {resourceTool && <span className="tone-badge">Resources · by Harness</span>}
        {tool.pendingDefinition && <span className="tone-badge tone-warning">Changed · awaiting approval</span>}
        {tool.awaitingApproval && tool.pendingDefinition === null && <span className="tone-badge tone-warning">New · awaiting approval</span>}
        {tool.schemaError && <span className="tone-badge tone-danger">Not offered</span>}
        {tool.readOnly && <span className="tone-badge tone-info">Read-only</span>}
        <span className="mcp-token-estimate">{approximateTokens(tool.tokenEstimate)}</span>
      </span>
    </div>
    {tool.harnessName && <p className="mcp-tool-meta">The model sees <code>{tool.harnessName}</code></p>}
    {tool.kind !== 'tool' && <p className="mcp-tool-meta">{mcpResourceToolSummary(tool.kind)} Always read-only.</p>}
    {tool.schemaError && <p className="error">This tool is never offered to the model: {tool.schemaError}</p>}
    {description && <div className="mcp-tool-description">
      <p className={long && !expanded ? 'clamped' : undefined} id={`${id}-description`}>{description}</p>
      {long && <button aria-controls={`${id}-description`} aria-expanded={expanded} className="link-button" onClick={() => setExpanded(!expanded)}
        type="button">{expanded ? 'Show less' : 'Show full description'}</button>}
    </div>}
    <fieldset className="mcp-tool-toggles" disabled={disabled}>
      <legend className="visually-hidden">{tool.name} settings</legend>
      <Check checked={tool.defaultEnabled} help="Checked in new conversations while the server is on." id={`${id}-default`}
        label="On by default" onChange={defaultEnabled => onChange({ defaultEnabled })} />
      {!resourceTool && <Check checked={tool.readOnly} id={`${id}-read-only`} label="Read-only (usable in Plan mode)" onChange={readOnly => onChange({ readOnly })}
        help={<>Plan mode refuses MCP tools that are not marked read-only.{hintedReadOnly && !server.trustAnnotations && !tool.readOnly
          && <> The server says this tool is read-only; that hint is used only when you trust its annotations.</>}</>} />}
    </fieldset>
    <details className="mcp-details">
      <summary>Input schema</summary>
      <KeyboardScrollable as="pre" className="mcp-code" label={`${tool.name} input schema`}>{JSON.stringify(tool.inputSchema, null, 2)}</KeyboardScrollable>
      {tool.outputSchema && <><p className="mcp-details-label">Output schema</p>
        <KeyboardScrollable as="pre" className="mcp-code" label={`${tool.name} output schema`}>{JSON.stringify(tool.outputSchema, null, 2)}</KeyboardScrollable></>}
      {tool.annotations && <><p className="mcp-details-label">Annotations (hints from the server)</p>
        <KeyboardScrollable as="pre" className="mcp-code" label={`${tool.name} annotations`}>{JSON.stringify(tool.annotations, null, 2)}</KeyboardScrollable></>}
    </details>
    {tool.awaitingApproval && tool.pendingDefinition === null && <div className="settings-actions">
      <ConfirmButton key={tool.pendingSha256 ?? tool.definitionSha256} confirmLabel="Confirm approval" disabled={disabled} label={`Approve the new tool ${tool.name}`}
        message={`Approve ${tool.name}? Every account can then select it in its conversations.`} onConfirm={onApprove}>Approve tool</ConfirmButton>
    </div>}
    {pendingDiff && <details className="mcp-details mcp-pending" open>
      <summary>Review the changed definition</summary>
      <p className="muted">Lines marked − are the approved definition the model sees now; lines marked + are what the server advertises instead.</p>
      <div className="mcp-definition-diff"><FileDiffView diff={pendingDiff} label={`${tool.name} definition changes`} /></div>
      <div className="settings-actions">
        <ConfirmButton key={tool.pendingSha256 ?? tool.definitionSha256} confirmLabel="Confirm approval" disabled={disabled} label={`Approve the changed definition of ${tool.name}`}
          message={`Approve the new definition of ${tool.name}? Conversations that use it are offered the new definition from their next turn.`}
          onConfirm={onApprove}>Approve change</ConfirmButton>
      </div>
    </details>}
  </li>
}

/** One labelled form control with its error and help text kept out of its accessible name. */
function Field({ id, label, error, help, children }: {
  id: string; label: ReactNode; error?: string | undefined; help?: ReactNode; children: (described: {
    id: string; 'aria-describedby': string | undefined; 'aria-invalid': true | undefined }) => ReactNode
}) {
  const described = [error ? `${id}-error` : null, help ? `${id}-help` : null].filter(Boolean).join(' ') || undefined
  return <div className="mcp-field">
    <label htmlFor={id}>{label}</label>
    {children({ id, 'aria-describedby': described, 'aria-invalid': error ? true : undefined })}
    {error && <span className="field-error" id={`${id}-error`}>{error}</span>}
    {help && <small id={`${id}-help`}>{help}</small>}
  </div>
}

/** A checkbox whose name is its short label; the explanation is its description. */
function Check({ id, label, help, checked, onChange, invalid }: {
  id: string; label: string; help: ReactNode; checked: boolean; onChange: (checked: boolean) => void; invalid?: boolean
}) {
  return <div className="mcp-check">
    <input aria-describedby={`${id}-help`} aria-invalid={invalid || undefined} checked={checked} id={id} type="checkbox"
      onChange={event => onChange(event.target.checked)} />
    <div><label htmlFor={id}>{label}</label><small id={`${id}-help`}>{help}</small></div>
  </div>
}

function McpServerForm({ saved, busy, onSave, onCancel, onReload }: {
  saved: McpServer | null
  busy: boolean
  /** Resolves with the saved server, or rejects with the request failure. */
  onSave: (draft: McpServerDraft, base: McpServer | null) => Promise<McpServer>
  onCancel?: () => void
  onReload?: () => void
}) {
  const id = useId()
  const [base, setBase] = useState(saved)
  const [draft, setDraft] = useState<McpServerDraft>(() => saved ? mcpServerDraft(saved) : emptyMcpServerDraft())
  const [errors, setErrors] = useState<McpServerDraftErrors>({})
  const [submitted, setSubmitted] = useState(false)
  const dirty = base === null || mcpServerDraftChanged(draft, base)
  // The form is unmounted by a section switch and when Settings is left: Settings asks before a typed draft would go
  // with it (settingsDirty.ts). A new server's form counts once something was typed.
  const [blank] = useState(emptyMcpServerDraft)
  useReportUnsavedChanges('mcp-server', base === null ? JSON.stringify(draft) !== JSON.stringify(blank) : dirty)
  // A newer saved server replaces an unchanged form; a changed form keeps its draft and, when what it edits changed, reports the newer revision.
  if (saved !== null && saved !== base && !dirty) {
    setBase(saved); setDraft(mcpServerDraft(saved))
  } else if (saved !== null && base !== null && saved.revision !== base.revision && mcpServerFormUnaffected(base, saved)) setBase(saved)
  const stale = saved !== null && base !== null && saved.revision !== base.revision
  const set = (change: Partial<McpServerDraft>) => {
    const next = { ...draft, ...change }
    // Do not restore a typed secret after the user deselects its credential method.
    if (next.authKind !== draft.authKind || next.credentialAction !== draft.credentialAction
      || (next.credentialMode !== draft.credentialMode && next.authKind !== 'oauth')) {
      next.token = ''; next.clientId = ''; next.clientSecret = ''
      next.headers = base && base.authKind === next.authKind ? mcpServerDraft(base).headers : blank.headers
      if (next.authKind !== draft.authKind || next.credentialMode !== draft.credentialMode)
        next.credentialAction = base?.authKind === next.authKind && base.credential.configured ? 'keep' : 'replace'
    }
    setDraft(next)
    if (submitted) setErrors(validateMcpServerDraft(next, base))
  }
  const action = mcpEffectiveCredentialAction(draft, base)
  const perAccount = draft.credentialMode === 'per_account'
  const modeNote = mcpCredentialModeChangeNote(draft, base)
  const lostNote = mcpAccountCredentialsLostNote(draft, base)
  const storedForKind = base !== null && base.credential.configured && base.authKind === draft.authKind
  const field = (name: McpServerField) => `${id}-${name}`

  async function submit() {
    if (stale || !dirty) return
    setSubmitted(true)
    const found = validateMcpServerDraft(draft, base)
    setErrors(found)
    if (Object.keys(found).length > 0) {
      window.requestAnimationFrame(() => document.querySelector<HTMLElement>(`[data-mcp-form="${CSS.escape(id)}"] [aria-invalid="true"]`)?.focus())
      return
    }
    const submittedDraft = draft
    // Secrets are write-only: the typed values leave the page with the request, whatever its outcome.
    setDraft(current => ({ ...current, token: '', clientId: '', clientSecret: '', headers: current.headers.map(header => ({ ...header, value: '' })) }))
    try {
      const result = await onSave(submittedDraft, base)
      setBase(result); setDraft(mcpServerDraft(result)); setSubmitted(false); setErrors({})
    } catch (failure) {
      const name = mcpServerErrorField(failure)
      if (name) {
        setErrors({ [name]: failureText(failure, 'The server refused this value.') })
        window.requestAnimationFrame(() => document.getElementById(field(name))?.focus())
      }
    }
  }

  const titleId = `${id}-title`
  return <section aria-labelledby={titleId} className={workspaceClasses.surface} onClick={catchDroppedFocus}>
    <WorkspaceSurfaceHeader title={saved ? 'Server settings' : 'New MCP server'} titleId={titleId}
      description={saved ? `Revision ${saved.revision} · updated ${when(saved.updatedAt)}` : 'Remote servers only: Harness connects to an existing MCP server; it runs none itself.'} />
    {stale && <p className="storage-warning" role="status">This server changed after you started editing (revision {saved!.revision}), so saving will be refused.
      {' '}<button className="link-button" disabled={busy} type="button" onClick={() => { setBase(saved); setDraft(mcpServerDraft(saved!)); setErrors({}); onReload?.() }}>Discard your changes and load it</button></p>}
    <form className="settings-form settings-columns mcp-server-form" data-mcp-form={id} noValidate onSubmit={event => { event.preventDefault(); void submit() }}>
      <fieldset className="settings-timeouts" disabled={busy}>
        <legend>Connection</legend>
        {saved ? <div className="mcp-fixed-name"><span>Name and tool prefix</span><code>{saved.name}</code>
          <small>Every tool of this server reaches the model as <code>{saved.name}__<em>tool</em></code>. The name cannot change; add a new server to use another prefix.</small></div>
          : <Field error={errors.name} id={field('name')} label="Name" help={<>Lowercase letters, digits and hyphens. It becomes the tool prefix: the model sees
            this server’s <code>search</code> tool as <code>{draft.name || 'name'}__search</code>. It cannot be changed later.</>}>
            {props => <input {...props} autoCapitalize="none" autoComplete="off" maxLength={32} required spellCheck={false} value={draft.name}
              onChange={event => set({ name: event.target.value })} />}
          </Field>}
        <Field error={errors.url} id={field('url')} label="URL" help="The server’s MCP endpoint. Do not put tokens in the URL; use the authentication below.">
          {props => <input {...props} autoCapitalize="none" autoComplete="off" inputMode="url" maxLength={2048} placeholder="https://mcp.example.com/mcp"
            required spellCheck={false} type="url" value={draft.url} onChange={event => set({ url: event.target.value })} />}
        </Field>
        <div className="mcp-field">
          <span>Transport</span>
          <SegmentedControl className="mcp-transport" label="Transport" onChange={transport => set({ transport })} disabled={busy}
            options={mcpTransports.map(value => ({ value, label: mcpTransportLabels[value] }))} value={draft.transport} />
          {errors.transport && <span className="field-error">{errors.transport}</span>}
          <small>{draft.transport === 'auto' ? 'Streamable HTTP, falling back to the legacy HTTP+SSE transport when the server only offers that.'
            : draft.transport === 'streamable_http' ? 'Streamable HTTP only (current MCP servers).' : 'The legacy HTTP+SSE transport only (older servers).'}</small>
        </div>
      </fieldset>
      <fieldset className="settings-timeouts" disabled={busy}>
        <legend>Authentication</legend>
        <Field error={errors.authKind} id={field('authKind')} label="Method" help={draft.authKind === 'none'
          ? `Requests carry no credential.${base?.credential.configured ? ' Saving removes the stored credential.' : ''}` : undefined}>
          {props => <select {...props} value={draft.authKind} onChange={event => set({ authKind: event.target.value as McpAuthKind,
            // Without a method there is no credential for an account to enter.
            ...(event.target.value === 'none' ? { credentialMode: 'shared' as const } : {}) })}>
            <option value="none">None</option>
            <option value="headers">Static headers</option>
            <option value="bearer">Bearer token</option>
            <option value="oauth">OAuth sign-in</option>
          </select>}
        </Field>
        {draft.authKind !== 'none' && <div className="mcp-field mcp-credential-mode">
          <span id={`${id}-mode-label`}>Credential</span>
          <SegmentedControl className="mcp-transport" label="Credential" disabled={busy} value={draft.credentialMode}
            onChange={credentialMode => set({ credentialMode })}
            options={[{ value: 'shared', label: 'Shared (one for everyone)' }, { value: 'per_account', label: 'Per account (each person signs in)' }]} />
          <small>{perAccount
            ? `Each account ${draft.authKind === 'oauth' ? 'signs in' : 'enters its own credential'} under Account → MCP servers, and its agents use only that. For a service with per-person data, such as a ticket system or a mailbox.`
            : 'Every account’s agents act with the one credential you enter here. Choose Per account for a service where each person has their own data.'}</small>
          {modeNote && <p className="storage-warning mcp-mode-change-note" role="note">{modeNote}</p>}
          {lostNote && <p className="storage-warning mcp-mode-change-note" role="note">{lostNote}</p>}
        </div>}
        {draft.authKind === 'oauth' && <fieldset aria-describedby={[errors.credential ? `${field('credential')}-error` : null, `${id}-client-help`].filter(Boolean).join(' ')}
          className="mcp-headers mcp-oauth-client">
          <legend>Pre-registered client (optional)</legend>
          {storedForKind && <div className="mcp-check">
            <input checked={draft.credentialAction === 'remove'} id={`${id}-client-remove`} type="checkbox" aria-describedby={`${id}-client-remove-help`}
              onChange={event => set({ credentialAction: event.target.checked ? 'remove' : 'keep', clientId: '', clientSecret: '' })} />
            <div><label htmlFor={`${id}-client-remove`}>Remove the stored client</label>
              <small id={`${id}-client-remove-help`}>Harness then registers itself with the authorization server, if it allows that. Removing it signs you out.</small></div>
          </div>}
          {!(storedForKind && draft.credentialAction === 'remove') && <>
            <div className="mcp-field"><label htmlFor={field('credential')}>{storedForKind ? 'New client ID' : 'Client ID'}</label>
              <input aria-invalid={errors.credential ? true : undefined} autoCapitalize="none" autoComplete="off" id={field('credential')}
                maxLength={MCP_MAX_CLIENT_ID} spellCheck={false} value={draft.clientId} onChange={event => set({ clientId: event.target.value })}
                placeholder={storedForKind ? 'A client is stored; leave empty to keep it' : 'Leave empty to register automatically'} /></div>
            <div className="mcp-field"><label htmlFor={`${id}-client-secret`}>{storedForKind ? 'New client secret' : 'Client secret'}</label>
              <input aria-invalid={errors.credential ? true : undefined} autoCapitalize="none" autoComplete="new-password" id={`${id}-client-secret`}
                maxLength={MCP_MAX_CLIENT_SECRET} spellCheck={false} type="password" value={draft.clientSecret}
                onChange={event => set({ clientSecret: event.target.value })}
                placeholder={storedForKind ? 'Replaced with the client; leave empty for a public client' : 'Leave empty for a public client'} /></div>
          </>}
          {errors.credential && <span className="field-error" id={`${field('credential')}-error`}>{errors.credential}</span>}
          <small id={`${id}-client-help`}>Only for an authorization server that needs a client registered in advance. Both values are write-only: stored
            encrypted, never shown again, logged or given to the model. Saving a new client signs you out; sign in again afterwards.
            {!storedForKind && base?.credential.configured ? ' Saving removes the stored credential of the previous method.' : ''}</small>
        </fieldset>}
        {mcpAuthNeedsSecret(draft.authKind) && perAccount && <p className="muted mcp-per-account-static">No credential is entered here: each account enters its own
          {draft.authKind === 'bearer' ? ' token' : ' headers'} under Account → MCP servers.</p>}
        {mcpAuthNeedsSecret(draft.authKind) && !perAccount && <>
          {storedForKind && <StoredCredentialActions id={id} value={draft.credentialAction} onChange={credentialAction => set({ credentialAction })}
            summary={<>{draft.authKind === 'bearer' ? 'A bearer token is stored.' : `Stored headers: ${base!.credential.headerNames.join(', ')}.`}
              {' '}Values are write-only and never shown.</>}>
            {draft.credentialAction === 'remove' && <small>The server is then contacted without a credential.</small>}
          </StoredCredentialActions>}
          {!storedForKind && base?.credential.configured && <small>The stored credential belongs to the previous method and is replaced.</small>}
          {action === 'replace' && draft.authKind === 'bearer' && <Field error={errors.credential} id={field('credential')}
            label={storedForKind ? 'New bearer token' : 'Bearer token'}
            help={<>Sent as <code>Authorization: Bearer …</code>. Stored encrypted; never shown again, logged or given to the model.</>}>
            {props => <input {...props} autoCapitalize="none" autoComplete="new-password" maxLength={MAX_CREDENTIAL_TOKEN} spellCheck={false} type="password"
              value={draft.token} onChange={event => set({ token: event.target.value })} />}
          </Field>}
          {action === 'replace' && draft.authKind === 'headers' && <fieldset aria-describedby={[errors.credential ? `${field('credential')}-error` : null, `${id}-headers-help`].filter(Boolean).join(' ')}
            className="mcp-headers">
            <legend>{storedForKind ? 'New headers (replace all stored headers)' : 'Headers'}</legend>
            <CredentialHeaderRows firstNameId={field('credential')} headers={draft.headers} id={id} invalid={Boolean(errors.credential)}
              onChange={headers => set({ headers })} />
            {errors.credential && <span className="field-error" id={`${field('credential')}-error`}>{errors.credential}</span>}
            <small id={`${id}-headers-help`}>Sent with every request. Values are stored encrypted and never shown again, logged or given to the model.</small>
          </fieldset>}
        </>}
      </fieldset>
      <fieldset className="settings-timeouts" disabled={busy}>
        <legend>Network, trust and defaults</legend>
        <Check checked={draft.allowPrivateNetwork} help="For a server on your LAN or this host (also allows plain http://)." id={field('allowPrivateNetwork')}
          invalid={Boolean(errors.allowPrivateNetwork)} label="Allow private network address" onChange={allowPrivateNetwork => set({ allowPrivateNetwork })} />
        {errors.allowPrivateNetwork && <span className="field-error">{errors.allowPrivateNetwork}</span>}
        {draft.allowPrivateNetwork && <p className="storage-warning mcp-risk-note" role="note">Risk: Harness will then send requests from its own server to
          private and loopback addresses, including services that are not meant to be reachable from outside. Only allow this for a
          server you run and trust; a hostname that later resolves elsewhere is followed as well.</p>}
        <Check checked={draft.trustAnnotations} id={`${id}-trust`} label="Trust this server’s annotations" onChange={trustAnnotations => set({ trustAnnotations })}
          help={<>Pre-fills “Read-only” from the server’s own <code>readOnlyHint</code> for tools it lists. Annotations are claims by the server, not
            guarantees; leave this off unless you trust it.</>} />
        <Check checked={draft.defaultEnabled} id={`${id}-default`} label="Server on by default in new conversations" onChange={defaultEnabled => set({ defaultEnabled })}
          help="New conversations start with this server on and its “On by default” tools checked. Existing conversations keep their own selection. Each conversation can switch it with the MCP button above the chat." />
        <Check checked={draft.offerPrompts} id={`${id}-offer-prompts`} label="Offer prompts as commands" onChange={offerPrompts => set({ offerPrompts })}
          help={<>The server’s prompts become slash commands such as <code>/{draft.name || 'name'}-review</code> in conversations where the server is on.</>} />
      </fieldset>
      <fieldset className="settings-timeouts mcp-limits" disabled={busy}>
        <legend>Limits</legend>
        <Field error={errors.connectTimeoutSeconds} help="Seconds to connect and list tools." id={field('connectTimeoutSeconds')} label="Connection timeout (seconds)">
          {props => <input {...props} inputMode="numeric" value={draft.connectTimeoutSeconds} onChange={event => set({ connectTimeoutSeconds: event.target.value })} />}
        </Field>
        <Field error={errors.callTimeoutSeconds} id={field('callTimeoutSeconds')} label="Call timeout (seconds)"
          help={`One tool call may take 1–${MCP_MAX_CALL_TIMEOUT_SECONDS} seconds. Progress from the server can extend it up to a hard maximum.`}>
          {props => <input {...props} inputMode="numeric" value={draft.callTimeoutSeconds} onChange={event => set({ callTimeoutSeconds: event.target.value })} />}
        </Field>
        <Field error={errors.resultModelBytes} id={field('resultModelBytes')} label="Result size shown to the model (bytes)"
          help={`${/^\d+$/.test(draft.resultModelBytes) && Number(draft.resultModelBytes) > 0 ? `${compactByteCount(Number(draft.resultModelBytes))} of each result goes into the conversation; ` : ''}the full result is saved to a file the agent can read.`}>
          {props => <input {...props} inputMode="numeric" value={draft.resultModelBytes} onChange={event => set({ resultModelBytes: event.target.value })} />}
        </Field>
      </fieldset>
      <div className="settings-actions">
        <button disabled={busy || stale || !dirty} type="submit">{saved ? 'Save changes' : 'Add server'}</button>
        {saved && !stale && <button disabled={busy || !dirty} type="button" onClick={() => { setDraft(mcpServerDraft(base ?? saved)); setErrors({}); setSubmitted(false) }}>Discard changes</button>}
        {onCancel && <button disabled={busy} type="button" onClick={onCancel}>Cancel</button>}
      </div>
    </form>
  </section>
}
