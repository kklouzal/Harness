import { useEffect, useMemo, useRef, useState } from 'react'
import { compactByteCount } from './byteCount.ts'
import { mcpReceiptResourceLinks, type McpResourceLink } from './mcp.ts'

/** The transcript's "Attach" on resource links of MCP tool receipts; null where nothing can be staged. */
export type McpResourceLinkActions = {
  /** The server's id in the conversation's MCP selection, or null when it is no longer known there. */
  serverId: (serverName: string) => string | null
  /** Stages the resource for the next turn; rejects with the server's refusal. */
  attach: (serverId: string, uri: string) => Promise<void>
}

/** The resource links of one MCP tool row's receipt, each with an Attach action. */
export function McpReceiptResourceLinks({ toolName, output, actions }: { toolName: string | null; output: string; actions: McpResourceLinkActions }) {
  const receipt = useMemo(() => mcpReceiptResourceLinks(toolName, output), [toolName, output])
  const serverId = receipt ? actions.serverId(receipt.server) : null
  if (!receipt || serverId === null) return null
  return <div aria-label={`Resource links from ${receipt.server}`} className="mcp-resource-links" role="group">
    <p className="mcp-resource-links-title">Resource links from {receipt.server} · attach one to send it with your next message</p>
    <ul>{receipt.links.map((link, index) => <ResourceLinkRow attach={actions.attach} key={`${index}:${link.uri}`} link={link} serverId={serverId} />)}</ul>
  </div>
}

type AttachState = { kind: 'idle' } | { kind: 'pending' } | { kind: 'attached' } | { kind: 'failed'; message: string }

function ResourceLinkRow({ link, serverId, attach }: { link: McpResourceLink; serverId: string; attach: McpResourceLinkActions['attach'] }) {
  const [state, setState] = useState<AttachState>({ kind: 'idle' })
  const mounted = useRef(true)
  // Set on every mount: StrictMode mounts, unmounts and mounts again.
  useEffect(() => { mounted.current = true; return () => { mounted.current = false } }, [])
  const label = link.title ?? link.name ?? link.uri
  const run = () => {
    setState({ kind: 'pending' })
    attach(serverId, link.uri).then(() => { if (mounted.current) setState({ kind: 'attached' }) },
      (reason: unknown) => { if (mounted.current) setState({ kind: 'failed', message: reason instanceof Error ? reason.message : 'The resource could not be attached.' }) })
  }
  return <li>
    <div className="mcp-resource-body">
      <strong>{label}</strong>
      {label !== link.uri && <code>{link.uri}</code>}
      {(link.mimeType !== null || link.size !== null) && <small>{[link.mimeType, link.size === null ? null : compactByteCount(link.size)].filter(Boolean).join(' · ')}</small>}
      {link.description && <p>{link.description}</p>}
    </div>
    <button aria-label={`Attach ${label}`} className="secondary-button" disabled={state.kind === 'pending' || state.kind === 'attached'} onClick={run} type="button">
      {state.kind === 'pending' ? 'Attaching…' : state.kind === 'attached' ? 'Attached' : 'Attach'}</button>
    {state.kind === 'attached' && <span className="mcp-resource-link-status" role="status">Staged; it is sent with your next message.</span>}
    {state.kind === 'failed' && <span className="mcp-resource-link-status error" role="alert">{state.message}</span>}
  </li>
}
