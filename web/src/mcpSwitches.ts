import {
  approximateTokens, mcpNeedsOwnCredential, mcpOwnCredentialNoun, toolCount, type McpConversationSelection, type McpConversationServer,
} from './mcp.ts'

// The on/off switches of a conversation's MCP servers (McpSwitches.tsx): each acts at once, without a Save button.

/** How long after a switch its save waits for the next one. Each saved change of the tools costs the model one reading of the
 * conversation, so switches flicked one after the other are one change. */
const GATHER_MS = 700

export type McpSwitchState = {
  /** What the person switched and the server has not confirmed yet, by server ID. */
  wanted: ReadonlyMap<string, boolean>
  error: string | null
}
export const NO_SWITCHES: McpSwitchState = { wanted: new Map(), error: null }

/** One conversation's switches: gathers them, saves one change at a time and reports every new state. A save that fails puts its
 * switches back. */
export function createMcpSwitches({ save, failure, changed, gather = GATHER_MS }: {
  save: (servers: { serverId: string; enabled: boolean }[]) => Promise<void>
  failure: (reason: unknown) => string
  changed: (state: McpSwitchState) => void
  gather?: number
}) {
  let wanted = new Map<string, boolean>(), sending: ReadonlyMap<string, boolean> = new Map(), error: string | null = null
  let timer: ReturnType<typeof setTimeout> | undefined
  const report = () => changed({ wanted: new Map(wanted), error })
  const flush = async () => {
    clearTimeout(timer)
    if (sending.size > 0 || wanted.size === 0) return
    sending = new Map(wanted)
    try {
      await save([...sending].map(([serverId, enabled]) => ({ serverId, enabled })))
    } catch (reason) {
      error = failure(reason)
    }
    // One that was switched again meanwhile waits for its own save.
    for (const [serverId, enabled] of sending) if (wanted.get(serverId) === enabled) wanted.delete(serverId)
    sending = new Map()
    report()
    await flush()
  }
  return {
    /** `stored`: what the server has. A switch that is back where it was asks for nothing. */
    set(serverId: string, enabled: boolean, stored: boolean) {
      if (enabled === stored && !sending.has(serverId)) wanted.delete(serverId)
      else wanted.set(serverId, enabled)
      error = null
      report()
      clearTimeout(timer)
      timer = setTimeout(() => void flush(), gather)
    },
    /** Saves what waits now, as when the popup closes. */
    flush: () => void flush(),
  }
}

/** Beside a server's name in the popup: why it cannot serve this conversation, or its tools and their size. `on` is the switch as
 * shown, `stored` what the listed tools belong to. */
export function mcpSwitchNote(server: McpConversationServer, on: boolean): { text: string; attention: boolean } {
  if (server.removed) return { text: 'Removed by an Administrator', attention: on }
  if (server.status === 'disabled') return { text: 'Switched off by an Administrator', attention: false }
  if (mcpNeedsOwnCredential(server)) return { text: `Needs your ${mcpOwnCredentialNoun(server)}`, attention: on }
  const offered = server.tools.filter((tool) => tool.unavailableReason === null)
  const chosen = offered.filter((tool) => tool.enabled)
  const tools = !on || !server.enabled ? (offered.length === 0 ? 'No tools yet' : toolCount(offered.length))
    : offered.length === 0 ? 'No tools yet' : chosen.length === 0 ? 'No tools chosen'
    : `${chosen.length === offered.length ? toolCount(chosen.length) : `${chosen.length} of ${toolCount(offered.length)}`} · ${approximateTokens(chosen.reduce((sum, tool) => sum + tool.tokenEstimate, 0))}`
  if (server.status === 'sign_in_required') return { text: `Needs sign-in · ${tools}`, attention: on }
  if (server.status === 'failed') return { text: `Not reachable · ${tools}`, attention: on }
  return { text: tools, attention: false }
}

/** When a switch counts and what it costs. `contextTokens`: the conversation's prompt, when known. */
export function mcpSwitchEffect(selection: McpConversationSelection, contextTokens: number | null): string {
  return `Switching off takes effect at once, switching on with ${selection.newToolsAt === 'next_turn' ? 'the next message' : 'the agent’s next step'}. After a change the model reads the conversation again once${
    contextTokens === null ? '' : ` (${approximateTokens(contextTokens)})`}.`
}
