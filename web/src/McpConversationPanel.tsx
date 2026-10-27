import { useEffect, useId, useRef, useState } from 'react'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import { Dialog } from './AppPrimitives.tsx'
import {
  approximateTokens,
  isMcpResourceTool,
  mcpDraftServerEnabled,
  mcpDraftToolEnabled,
  mcpHeaderSummary,
  mcpPaths,
  mcpSelectionChanges,
  mcpSelectionDraft,
  mcpSelectionTotals,
  mcpServerNeedsAttention,
  mcpServerTotals,
  mcpStatusLabel,
  mcpStatusTone,
  readMcpConversationSelection,
  toolCount,
  withAllMcpTools,
  withMcpServerEnabled,
  withMcpToolEnabled,
  type McpConversationSelection,
  type McpConversationServer,
  type McpConversationTool,
  type McpSelectionDraft,
} from './mcp.ts'
import { conversationSelectionLockedNote } from './providerSelection.ts'

type Loaded = { conversationId: string; selection: McpConversationSelection | null; loading: boolean; error: string | null }

/**
 * The conversation header's MCP control (Chat and Coding): a summary of the conversation's selected
 * MCP tools that opens the selection panel. The selection is read when the conversation is shown, when
 * the panel opens and whenever `refreshKey` changes (after an `/mcp` command); the conversation stream
 * does not carry it. A subagent child shows its parent's selection, read-only.
 */
export function McpConversationControl({ conversationId, locked, subagent, refreshKey, onSelection, request = api }: {
  conversationId: string
  /** A run is active or turns are queued: the selection can be read but not changed. */
  locked: boolean
  /** The shown conversation is a subagent child (its parent's selection applies). */
  subagent: boolean
  refreshKey: number
  /** Receives every selection read or saved here (the composer and transcript use it). */
  onSelection?: (conversationId: string, selection: McpConversationSelection) => void
  request?: typeof api
}) {
  const [loaded, setLoaded] = useState<Loaded>({ conversationId, selection: null, loading: true, error: null })
  const [open, setOpen] = useState(false)
  const [openings, setOpenings] = useState(0)
  const generation = useRef(0)
  const current = loaded.conversationId === conversationId ? loaded : { conversationId, selection: null, loading: true, error: null }

  async function load(signal: AbortSignal) {
    const isCurrent = latestRequestGuard(generation, signal)
    setLoaded(previous => ({ conversationId, selection: previous.conversationId === conversationId ? previous.selection : null, loading: true, error: null }))
    try {
      const selection = readMcpConversationSelection(await request<unknown>(mcpPaths.conversation(conversationId), { signal }))
      if (!isCurrent()) return
      setLoaded({ conversationId, selection, loading: false, error: null })
      onSelection?.(conversationId, selection)
    } catch (failure) {
      if (isCurrent()) setLoaded(previous => ({ conversationId, selection: previous.conversationId === conversationId ? previous.selection : null,
        loading: false, error: failureText(failure, 'The MCP selection could not be loaded.') }))
    }
  }

  // Each conversation, panel opening and /mcp reply reads the current selection.
  useEffect(() => {
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
    // request is a stable injected client.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [conversationId, refreshKey, openings])

  // A different conversation closes the panel of the previous one.
  const [shownFor, setShownFor] = useState(conversationId)
  if (shownFor !== conversationId) { setShownFor(conversationId); setOpen(false) }

  const selection = current.selection
  const attention = selection?.servers.some(mcpServerNeedsAttention) ?? false
  const summary = selection ? mcpHeaderSummary(selection) : current.error ? 'Unavailable' : 'Loading…'
  return <>
    <button aria-haspopup="dialog" className="conversation-mcp-button" data-attention={attention ? 'true' : undefined}
      onClick={() => { setOpen(true); setOpenings(count => count + 1) }} title={attention ? 'An enabled MCP server needs attention' : undefined} type="button">
      <span className="conversation-mcp-label">MCP</span>{' '}
      <span className="conversation-mcp-value">{summary}</span>
      {attention && <span className="visually-hidden">, an enabled server needs attention</span>}
    </button>
    {open && <McpSelectionDialog conversationId={conversationId} loaded={current} locked={locked} onAdopt={next => {
      // A saved selection supersedes any read still in flight.
      generation.current += 1
      setLoaded({ conversationId, selection: next, loading: false, error: null })
      onSelection?.(conversationId, next)
    }} onClose={() => setOpen(false)} request={request} subagent={subagent} />}
  </>
}

function McpSelectionDialog({ conversationId, loaded, locked, subagent, request, onAdopt, onClose }: {
  conversationId: string
  loaded: Loaded
  locked: boolean
  subagent: boolean
  request: typeof api
  onAdopt: (selection: McpConversationSelection) => void
  onClose: () => void
}) {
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
  // The first read starts the draft; a later read (an /mcp reply elsewhere) replaces an unchanged draft only.
  if (selection !== null && selection !== base && (base === null || mcpSelectionChanges(base, draft) === null)) {
    setBase(selection); setDraft(mcpSelectionDraft(selection))
    if (base === null && selection.servers.length === 1) setExpanded(new Set([selection.servers[0]!.serverId]))
  }
  const view = base ?? selection
  const readOnly = subagent || (view?.readOnly ?? false)
  const editable = !readOnly && !locked && !saving
  const changes = view ? mcpSelectionChanges(view, draft) : null
  const totals = view ? mcpSelectionTotals(draft, view) : null

  async function save() {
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
      setError(failure instanceof ApiError && failure.status === 409
        ? `${failureText(failure, 'The selection was not saved.')} ${conversationSelectionLockedNote} Your choices are kept; save again when the conversation is idle.`
        : failureText(failure, 'The selection was not saved.'))
    } finally {
      if (!signal.aborted) setSaving(false)
    }
  }

  const toggleExpanded = (serverId: string) => setExpanded(current => {
    const next = new Set(current)
    if (!next.delete(serverId)) next.add(serverId)
    return next
  })
  return <Dialog busy={saving} className="mcp-dialog" description={readOnly
    ? 'This subagent uses its parent conversation’s MCP selection.'
    : 'Choose the servers and tools this conversation’s agents can use. Changes apply from the next turn.'}
  footer={<>
    {totals && <p className="mcp-dialog-total" aria-live="polite">Selected: <strong>{toolCount(totals.enabledTools)}</strong> · {approximateTokens(totals.tokenEstimate)}</p>}
    <button disabled={saving} onClick={onClose} type="button">{readOnly ? 'Close' : 'Cancel'}</button>
    {!readOnly && <button className="primary-button" disabled={!editable || changes === null} onClick={() => void save()} type="button">{saving ? 'Saving…' : 'Save'}</button>}
  </>} onClose={onClose} size="large" title="MCP tools">
    {readOnly && <p className="provider-switch-note mcp-dialog-note">Subagents inherit the parent conversation’s MCP selection; change it from the
      parent conversation.</p>}
    {!readOnly && locked && <p className="provider-switch-note mcp-dialog-note" role="status">{conversationSelectionLockedNote}</p>}
    {error && <p className="error" role="alert">{error}</p>}
    {loaded.error && <p className="error" role="alert">{view ? `The selection could not be refreshed: ${loaded.error}` : loaded.error}</p>}
    {!view && loaded.loading && <p className="muted" role="status">Loading MCP servers…</p>}
    {view && view.servers.length === 0 && <p className="muted">No MCP servers are configured. Add one in Settings → MCP servers; it then
      appears here for every conversation.</p>}
    {view && view.servers.length > 0 && <ul className="mcp-panel-servers" aria-label="MCP servers">
      {view.servers.map(server => <McpPanelServer disabled={!editable} draft={draft} expanded={expanded.has(server.serverId)} key={server.serverId}
        onChange={setDraft} onToggle={() => toggleExpanded(server.serverId)} server={server} />)}
    </ul>}
  </Dialog>
}

function McpPanelServer({ server, draft, disabled, expanded, onChange, onToggle }: {
  server: McpConversationServer
  draft: McpSelectionDraft
  disabled: boolean
  expanded: boolean
  onChange: (draft: McpSelectionDraft) => void
  onToggle: () => void
}) {
  const id = useId()
  const enabled = mcpDraftServerEnabled(draft, server)
  const totals = mcpServerTotals(draft, server)
  const attention = enabled && (server.status === 'failed' || server.status === 'sign_in_required')
  return <li className={`mcp-panel-server${enabled ? '' : ' off'}`} aria-labelledby={`${id}-name`}>
    <div className="mcp-panel-server-heading">
      <label className="checkbox-label mcp-server-switch">
        <input aria-describedby={`${id}-summary`} checked={enabled} disabled={disabled} role="switch" type="checkbox"
          onChange={event => onChange(withMcpServerEnabled(draft, server, event.target.checked))} />
        <span><strong id={`${id}-name`}>{server.name}</strong></span>
      </label>
      <span className={`status-chip ${mcpStatusTone(server.status)}`}>{mcpStatusLabel(server.status)}</span>
      <small className="mcp-panel-summary" id={`${id}-summary`}>
        {enabled ? `${totals.enabledTools} of ${toolCount(server.tools.length)} · ${approximateTokens(totals.tokenEstimate)}`
          : `Off · ${totals.checkedTools} of ${toolCount(server.tools.length)} checked`}</small>
      <button aria-controls={`${id}-tools`} aria-expanded={expanded} aria-label={`${expanded ? 'Hide' : 'Show'} ${server.name} tools`}
        className="secondary-button mcp-expand" onClick={onToggle} type="button">{expanded ? 'Hide tools' : 'Tools'}</button>
    </div>
    {attention && <p className="mcp-panel-warning">{server.status === 'failed' ? `The server is failing${server.lastError ? `: ${server.lastError}` : '.'}`
      : 'The server needs sign-in.'} Its tools cannot be called until it is reachable.</p>}
    <div hidden={!expanded} id={`${id}-tools`}>
      {server.tools.length === 0 ? <p className="muted mcp-panel-empty">This server lists no tools yet. Test it in Settings → MCP servers.</p> : <>
        <div className="mcp-panel-shortcuts" role="group" aria-label={`${server.name} shortcuts`}>
          <button className="secondary-button" disabled={disabled} type="button" aria-label={`Select every ${server.name} tool`}
            onClick={() => onChange(withAllMcpTools(draft, server, true))}>All</button>
          <button className="secondary-button" disabled={disabled} type="button" aria-label={`Select no ${server.name} tools`}
            onClick={() => onChange(withAllMcpTools(draft, server, false))}>None</button>
        </div>
        <ul className="mcp-panel-tools" aria-label={`${server.name} tools`}>
          {server.tools.map(tool => <McpPanelTool disabled={disabled} draft={draft} key={tool.name} onChange={onChange} server={server} tool={tool} />)}
        </ul>
      </>}
    </div>
  </li>
}

function McpPanelTool({ server, tool, draft, disabled, onChange }: {
  server: McpConversationServer
  tool: McpConversationTool
  draft: McpSelectionDraft
  disabled: boolean
  onChange: (draft: McpSelectionDraft) => void
}) {
  const id = useId()
  const checked = mcpDraftToolEnabled(draft, server, tool)
  return <li className={`mcp-panel-tool${tool.unavailableReason ? ' unavailable' : ''}`}>
    <input aria-describedby={`${id}-details`} checked={checked} disabled={disabled} id={id} type="checkbox"
      onChange={event => onChange(withMcpToolEnabled(draft, server, tool, event.target.checked))} />
    <div className="mcp-panel-tool-body">
      <label className="mcp-panel-tool-name" htmlFor={id}><code>{tool.name}</code>{tool.title && <span>{tool.title}</span>}</label>
      <div className="mcp-panel-tool-details" id={`${id}-details`}>
        {tool.description && <span className="mcp-panel-tool-description">{tool.description}</span>}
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
