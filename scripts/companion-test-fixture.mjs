// What a browser fixture with no devices and no provider outage serves for the routes the App reads on every page since the
// companion: the shapes of docs/api.md (#nodes, GET /api/https, the binding tool list and an agent's active memory
// settings), for a Harness with nothing enrolled, HTTPS not managed and active memory at its defaults. A fixture that
// tests these features serves its own.
const harnessNode = {
  id: null, kind: 'harness', label: 'Harness', state: 'active', online: true, agentStopped: false, updating: false, removed: false,
  lastSeenAt: null, platform: null, capabilities: [], desktop: null,
}

const unmanagedHttps = {
  supported: false, configured: false, hostname: null, state: 'unavailable', message: null, httpsUrl: null, externalAddress: null,
  notBefore: null, notAfter: null, renewAt: null, caCertificateAvailable: false, caNotAfter: null,
  certificateDurationDays: 825, certificateRenewBeforeDays: 95, companion: null, trust: null,
}

/** A few of the switchable built-in tools (GET /api/channel-bindings/tools), which every binding editor reads. */
export const bindingToolCatalog = { tools: [
  { name: 'exec', group: 'Commands', label: 'Run commands' },
  { name: 'file_read', group: 'Files', label: 'Read files' },
  { name: 'file_search', group: 'Files', label: 'Search files' },
  { name: 'web_search', group: 'Web', label: 'Web search' },
  { name: 'web_fetch', group: 'Web', label: 'Read web pages' },
  { name: 'ssh', group: 'Devices', label: 'SSH hosts' },
] }

/** An agent's active memory settings read (GET /api/agents/{id}/active-memory) with the defaults, no embedding provider and
 * no history: what the Agents view's Active memory section reads for every agent it shows. */
export const defaultActiveMemoryView = { enabled: false, summarize: true, pastConversations: false, profile: null,
  usage: { since: '2026-11-02T00:00:00Z', evaluated: 0, injected: 0, outcomes: {} }, calibrations: [] }

/** An agent's heartbeat read (GET /api/agents/{id}/heartbeat) before the first save: what the Agents view's Heartbeat section
 * reads for every agent it shows. */
export const noHeartbeat = { timeZone: 'America/New_York', conversations: [], heartbeat: null }

/** An agent's instruction files read (GET /api/agents/{id}/instruction-files) for a workspace without any: what the Agents
 * view's Instruction files section reads for every agent it shows. */
export const noInstructionFiles = agentId => ({ available: true, workspacePath: `/workspaces/${agentId}`, deliveryLimitBytes: 32768, files: [] })

/** The response body for one of these reads, or null when `pathname` is none of them. */
export function companionFixtureBody(pathname, method = 'GET') {
  if (method !== 'GET') return null
  if (pathname === '/api/nodes') return { nodes: [harnessNode], hasActiveDevice: false }
  if (pathname === '/api/https') return unmanagedHttps
  // Settings marks providers that are down (GET /api/provider-outages) whenever it lists providers: none here.
  if (pathname === '/api/provider-outages') return []
  if (pathname === '/api/channel-bindings/tools') return bindingToolCatalog
  // Devices → device → Used by: nothing is set to the device.
  if (/^\/api\/devices\/[^/]+\/usage$/.test(pathname)) return { conversations: { count: 0, items: [] }, bindings: { count: 0, items: [] }, cronJobs: { count: 0, items: [] } }
  if (/^\/api\/agents\/[^/]+\/active-memory$/.test(pathname)) return defaultActiveMemoryView
  if (/^\/api\/agents\/[^/]+\/heartbeat$/.test(pathname)) return noHeartbeat
  const instructions = /^\/api\/agents\/([^/]+)\/instruction-files$/.exec(pathname)
  if (instructions) return noInstructionFiles(decodeURIComponent(instructions[1]))
  const selection = /^\/api\/conversations\/([^/]+)\/node-selection$/.exec(pathname)
  return selection && {
    conversationId: decodeURIComponent(selection[1]), source: 'web', editable: true, reason: null, hidden: true, scope: 'any_device',
    nodeId: null, node: harnessNode, options: [harnessNode],
  }
}
