import { useEffect, useRef, useState } from 'react'
import { ApiError, api, failureText, jsonRequest } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import { Dialog } from './AppPrimitives.tsx'
import { mcpHeaderSummary, mcpNeedsOwnCredential, mcpOwnCredentialNoun, mcpPaths, mcpServerInUse, mcpServerNeedsAttention, readMcpConversationSelection, type McpConversationSelection } from './mcp.ts'
import type { McpSelectionLoad as Loaded } from './McpSelectionDialog.tsx'
import { McpSwitches } from './McpSwitches.tsx'
import { createMcpSwitches, NO_SWITCHES } from './mcpSwitches.ts'
import { LazyView, splitView } from './ViewLoading.tsx'
import { useStableCallback } from './workspaceControls.ts'

// The dialog loads on first open: the header needs only its summary at first paint.
const McpSelectionDialog = splitView(() => import('./McpSelectionDialog.tsx').then(module => module.McpSelectionDialog))

/**
 * The conversation header's MCP control: how many of the MCP servers are on here. It opens a popup with a switch per server
 * (McpSwitches.tsx), which leads to the dialog for single tools. The selection is read when the conversation is shown, when
 * the popup opens, whenever `refreshKey` changes (after an `/mcp` command) and when the chat is shown again (after
 * Settings, for one); the conversation stream does not carry it. A subagent child shows its parent's selection, read-only.
 */
export function McpConversationControl({ active, conversationId, contextTokens, subagent, refreshKey, onSelection, request = api }: {
  /** The chat is the view on screen. */
  active: boolean
  conversationId: string
  /** The conversation's prompt in tokens, when known: what a tool added during a run makes the agent read again. */
  contextTokens: number | null
  /** The shown conversation is a subagent child (its parent's selection applies). */
  subagent: boolean
  refreshKey: number
  /** Receives every selection read or saved here (the composer and transcript use it). */
  onSelection?: (conversationId: string, selection: McpConversationSelection) => void
  request?: typeof api
}) {
  const [loaded, setLoaded] = useState<Loaded>({ conversationId, selection: null, loading: true, error: null })
  const [open, setOpen] = useState<'switches' | 'dialog' | null>(null)
  const [openings, setOpenings] = useState(0)
  const generation = useRef(0)
  const button = useRef<HTMLButtonElement>(null)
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

  // Each conversation, panel opening, /mcp reply and return to the chat reads the current selection.
  useEffect(() => {
    if (!active) return
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
    // request is a stable injected client.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active, conversationId, refreshKey, openings])

  // A saved selection supersedes any read still in flight.
  const adopt = useStableCallback((savedFor: string, next: McpConversationSelection) => {
    if (savedFor === conversationId) {
      generation.current += 1
      setLoaded({ conversationId, selection: next, loading: false, error: null })
    }
    onSelection?.(savedFor, next)
  })
  const save = useStableCallback(async (savedFor: string, servers: { serverId: string; enabled: boolean }[]) => {
    adopt(savedFor, readMcpConversationSelection(await request<unknown>(mcpPaths.conversation(savedFor), jsonRequest({ servers }, 'PUT'))))
  })
  const [switches, setSwitches] = useState(NO_SWITCHES)
  const switcher = useRef<ReturnType<typeof createMcpSwitches> | null>(null)
  useEffect(() => {
    let shown = true
    const own = createMcpSwitches({
      save: servers => save(conversationId, servers), changed: state => { if (shown) setSwitches(state) },
      failure: reason => {
        // What the list says may be out of date, as when an Administrator switched the server off meanwhile.
        if (shown && reason instanceof ApiError) setOpenings(count => count + 1)
        return failureText(reason, 'The change was not saved.')
      },
    })
    switcher.current = own
    // Leaving the conversation saves what still waits.
    return () => { shown = false; switcher.current = null; own.flush(); setSwitches(NO_SWITCHES) }
  }, [conversationId, save])
  const close = () => {
    setOpen(null)
    // The person has read why a change was not saved; one that fails after closing is named on the button.
    setSwitches(previous => previous.error ? { ...previous, error: null } : previous)
    switcher.current?.flush()
  }

  // A different conversation closes the popup or dialog of the previous one.
  const [shownFor, setShownFor] = useState(conversationId)
  if (shownFor !== conversationId) { setShownFor(conversationId); setOpen(null) }

  const selection = current.selection
  const attention = selection?.servers.some(mcpServerNeedsAttention) ?? false
  // Sign-in is the one attention state the user can fix from here, so the control names it.
  const signIn = selection?.servers.some(server => server.enabled && server.status === 'sign_in_required') ?? false
  // A per-account server this account has not signed in to: the fix is the account's own, under Account → MCP servers.
  const needsOwn = selection?.servers.find(server => mcpServerInUse(server) && mcpNeedsOwnCredential(server)) ?? null
  const ownSignIn = needsOwn !== null
  // Named as Account → MCP servers names it: a sign-in for an OAuth server, a credential for a token or headers.
  const ownNoun = needsOwn ? mcpOwnCredentialNoun(needsOwn) : 'sign-in'
  const unsaved = open === null ? switches.error : null
  const summary = unsaved ? { text: 'Not saved', short: '' } : selection ? mcpHeaderSummary(selection, switches.wanted) : { text: current.error ? 'Unavailable' : 'Loading…', short: '' }
  return <>
    <button aria-expanded={open === 'switches'} aria-haspopup="dialog" className="conversation-mcp-button" data-empty={selection?.servers.length === 0 || undefined} data-attention={attention || unsaved ? 'true' : undefined}
      onClick={() => { if (open) close(); else { setOpen('switches'); setOpenings(count => count + 1) } }} ref={button} type="button"
      title={unsaved ?? (ownSignIn ? `An enabled MCP server needs your own ${ownNoun} (Account → MCP servers)` : signIn ? 'An enabled MCP server needs sign-in' : attention ? 'An enabled MCP server needs attention' : 'Switch this conversation’s MCP servers on and off')}>
      <span className="conversation-mcp-label">MCP</span>{' '}
      <span className="conversation-mcp-value">{summary.text}</span>
      {summary.short && !signIn && <span aria-hidden="true" className="conversation-mcp-count" data-count={summary.short} />}
      {signIn && <span className="conversation-mcp-signin"> · {ownSignIn ? `Needs your ${ownNoun}` : 'Sign-in required'}</span>}
      {attention && !signIn && <span className="visually-hidden">, an enabled server needs attention</span>}
    </button>
    {open === 'switches' && <McpSwitches button={button} contextTokens={contextTokens} error={current.error} loading={current.loading} onClose={close}
      // The dialog gives the focus back to what had it: the button, which stays.
      onDetails={() => { button.current?.focus(); switcher.current?.flush(); setOpen('dialog') }} onRetry={() => setOpenings(count => count + 1)}
      onSwitch={(server, enabled) => switcher.current?.set(server.serverId, enabled, server.enabled)} selection={selection} subagent={subagent} switches={switches} />}
    {open === 'dialog' && <LazyView label="MCP tools" wrap={content => <Dialog className="mcp-dialog" onClose={() => setOpen(null)} size="large" title="MCP tools">{content}</Dialog>}>
      <McpSelectionDialog conversationId={conversationId} loaded={current} contextTokens={contextTokens} onAdopt={next => adopt(conversationId, next)} onClose={() => setOpen(null)} onRefresh={() => setOpenings(count => count + 1)} request={request} subagent={subagent} />
    </LazyView>}
  </>
}
