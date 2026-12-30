import { lazy, useEffect, useRef, useState } from 'react'
import { api, failureText } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import { Dialog } from './AppPrimitives.tsx'
import { mcpHeaderSummary, mcpNeedsOwnCredential, mcpOwnCredentialNoun, mcpPaths, mcpServerInUse, mcpServerNeedsAttention, readMcpConversationSelection, type McpConversationSelection } from './mcp.ts'
import type { McpSelectionLoad as Loaded } from './McpSelectionDialog.tsx'
import { LazyView } from './ViewLoading.tsx'

// The panel loads on first open: the header needs only its summary at first paint.
const McpSelectionDialog = lazy(() => import('./McpSelectionDialog.tsx').then(module => ({ default: module.McpSelectionDialog })))


/**
 * The conversation header's MCP control: a summary of the conversation's selected
 * MCP tools that opens the selection panel. The selection is read when the conversation is shown, when
 * the panel opens, whenever `refreshKey` changes (after an `/mcp` command) and when the chat is shown again (after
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

  // Each conversation, panel opening, /mcp reply and return to the chat reads the current selection.
  useEffect(() => {
    if (!active) return
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
    // request is a stable injected client.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active, conversationId, refreshKey, openings])

  // A different conversation closes the panel of the previous one.
  const [shownFor, setShownFor] = useState(conversationId)
  if (shownFor !== conversationId) { setShownFor(conversationId); setOpen(false) }

  const selection = current.selection
  const attention = selection?.servers.some(mcpServerNeedsAttention) ?? false
  // Sign-in is the one attention state the user can fix from here, so the control names it.
  const signIn = selection?.servers.some(server => server.enabled && server.status === 'sign_in_required') ?? false
  // A per-account server this account has not signed in to: the fix is the account's own, under Account → MCP servers.
  const needsOwn = selection?.servers.find(server => mcpServerInUse(server) && mcpNeedsOwnCredential(server)) ?? null
  const ownSignIn = needsOwn !== null
  // Named as Account → MCP servers names it: a sign-in for an OAuth server, a credential for a token or headers.
  const ownNoun = needsOwn ? mcpOwnCredentialNoun(needsOwn) : 'sign-in'
  const summary = selection ? mcpHeaderSummary(selection) : current.error ? 'Unavailable' : 'Loading…'
  return <>
    <button aria-haspopup="dialog" className="conversation-mcp-button" data-empty={selection?.servers.length === 0 || undefined} data-attention={attention ? 'true' : undefined}
      onClick={() => { setOpen(true); setOpenings(count => count + 1) }} type="button"
      title={ownSignIn ? `An enabled MCP server needs your own ${ownNoun} (Account → MCP servers)` : signIn ? 'An enabled MCP server needs sign-in' : attention ? 'An enabled MCP server needs attention' : undefined}>
      <span className="conversation-mcp-label">MCP</span>{' '}
      <span className="conversation-mcp-value">{summary}</span>
      {signIn && <span className="conversation-mcp-signin"> · {ownSignIn ? `Needs your ${ownNoun}` : 'Sign-in required'}</span>}
      {attention && !signIn && <span className="visually-hidden">, an enabled server needs attention</span>}
    </button>
    {open && <LazyView label="MCP tools" wrap={content => <Dialog className="mcp-dialog" onClose={() => setOpen(false)} size="large" title="MCP tools">{content}</Dialog>}>
      <McpSelectionDialog conversationId={conversationId} loaded={current} contextTokens={contextTokens} onAdopt={next => {
        // A saved selection supersedes any read still in flight.
        generation.current += 1
        setLoaded({ conversationId, selection: next, loading: false, error: null })
        onSelection?.(conversationId, next)
      }} onClose={() => setOpen(false)} onRefresh={() => setOpenings(count => count + 1)} request={request} subagent={subagent} />
    </LazyView>}
  </>
}
