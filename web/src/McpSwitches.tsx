import { useEffect, useId, useLayoutEffect, useRef, type RefObject } from 'react'
import { useIsAdministrator } from './AccountSessionContext.ts'
import { openAccountMcpServers } from './accountPanelLink.ts'
import { mcpNeedsOwnCredential, type McpConversationSelection, type McpConversationServer } from './mcp.ts'
import { mcpSwitchEffect, mcpSwitchNote, type McpSwitchState } from './mcpSwitches.ts'
import { viewRouteHash } from './viewRoute.ts'

/**
 * The popup of the conversation header's MCP button: one line per server with a switch that acts at once. Single tools and
 * sign-ins are in the dialog behind it (McpSelectionDialog.tsx). On a phone it is a sheet along the bottom of the screen.
 */
export function McpSwitches({ selection, loading, error, switches, contextTokens, subagent, button, onSwitch, onDetails, onRetry, onClose }: {
  selection: McpConversationSelection | null
  loading: boolean
  /** Why the selection could not be read. */
  error: string | null
  switches: McpSwitchState
  /** The conversation's prompt in tokens, when known. */
  contextTokens: number | null
  subagent: boolean
  /** The button that opened it, which gets the focus back. */
  button: RefObject<HTMLButtonElement | null>
  onSwitch: (server: McpConversationServer, enabled: boolean) => void
  /** Opens the dialog for single tools. */
  onDetails: () => void
  onRetry: () => void
  onClose: () => void
}) {
  const administrator = useIsAdministrator()
  const panel = useRef<HTMLDivElement>(null)
  const id = useId()
  const readOnly = subagent || (selection?.readOnly ?? false)
  const servers = selection?.servers ?? null
  const loaded = servers !== null
  // The first switch, once there is one; until then the popup itself, so that Escape and Tab work from the start.
  useLayoutEffect(() => {
    const own = panel.current
    if (own && (!own.contains(document.activeElement) || document.activeElement === own)) (own.querySelector<HTMLElement>('input:not(:disabled)') ?? own).focus()
  }, [loaded])
  const latest = useRef(onClose)
  useEffect(() => { latest.current = onClose })
  useEffect(() => {
    const outside = (event: PointerEvent) => {
      if (event.target instanceof Node && !panel.current?.contains(event.target) && !button.current?.contains(event.target)) latest.current()
    }
    document.addEventListener('pointerdown', outside)
    return () => document.removeEventListener('pointerdown', outside)
  }, [button])
  const close = () => { onClose(); button.current?.focus() }
  return <div aria-labelledby={`${id}-title`} className="mcp-switches" ref={panel} role="dialog" tabIndex={-1}
    onBlur={(event) => { if (event.relatedTarget instanceof Node && !event.currentTarget.contains(event.relatedTarget) && !button.current?.contains(event.relatedTarget)) onClose() }}
    onKeyDown={(event) => {
      if (event.key !== 'Escape') return
      event.preventDefault()
      event.stopPropagation()
      close()
    }}>
    <div className="composer-popover-heading">
      <strong id={`${id}-title`}>MCP servers in this conversation</strong>
      <button className="link-button" onClick={close} type="button">Done</button>
    </div>
    {error && <p className="error" role="alert">{selection ? `The list could not be refreshed: ${error}` : error}{' '}
      <button className="link-button" disabled={loading} onClick={onRetry} type="button">Retry</button></p>}
    {switches.error && <p className="error" role="alert">{switches.error}</p>}
    {!servers && loading && <p className="muted" role="status">Loading MCP servers…</p>}
    {servers?.length === 0 && <p className="muted">No MCP servers are set up.{' '}
      {administrator ? <a href={viewRouteHash('settings', 'mcp')} onClick={onClose}>Add one in Settings → MCP servers</a> : 'An Administrator can add one.'}</p>}
    {servers && servers.length > 0 && <>
      <ul aria-labelledby={`${id}-title`}>
        {servers.map((server) => {
          const on = switches.wanted.get(server.serverId) ?? server.enabled
          const note = mcpSwitchNote(server, on)
          // Nothing of a server that is off for everyone can be switched here; a removed one can still be cleared.
          const fixed = readOnly || (server.status === 'disabled' && !(server.removed && server.enabled))
          return <li key={server.serverId}>
            <label className="mcp-server-switch">
              <input aria-describedby={`${id}-${server.serverId}`} checked={on && !(server.status === 'disabled' && !server.removed)} disabled={fixed} role="switch" type="checkbox"
                onChange={(event) => onSwitch(server, event.target.checked)} />
              <span><strong>{server.name}</strong><small data-attention={note.attention || undefined} id={`${id}-${server.serverId}`}>{note.text}</small></span>
            </label>
            {on && !readOnly && server.status !== 'disabled' && (mcpNeedsOwnCredential(server)
              ? <button className="link-button" onClick={() => { onClose(); openAccountMcpServers() }} type="button">{server.ownCredentialKind === 'credential' ? 'Enter it' : 'Sign in'}<span className="visually-hidden"> for {server.name}</span></button>
              : server.status === 'sign_in_required' && administrator
                && <button className="link-button" onClick={onDetails} type="button">Sign in<span className="visually-hidden"> to {server.name}</span></button>)}
          </li>
        })}
      </ul>
      <p className="muted">{readOnly ? 'A subagent uses the servers of its main conversation. Switch them there.' : mcpSwitchEffect(selection!, contextTokens)}</p>
      <button className="secondary-button" onClick={onDetails} type="button">{readOnly ? 'Show the tools' : 'Choose single tools'}</button>
    </>}
  </div>
}
