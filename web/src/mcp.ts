import type { FileDiff, FileDiffLine } from './fileToolDiff.ts'
import { ApiError } from './appApi.ts'
import { isOneOf, isRecord } from './jsonValues.ts'

// MCP client (review/mcp-20261026/MCP-DESIGN.md, "Server API"): the owner's remote server registry
// (Settings → MCP servers) and each conversation's server and tool selection. Decoders are strict:
// an unknown enum value, a malformed row or an out-of-bound field rejects the whole response, so a
// contract mismatch is diagnosable and never rendered as partial data.

const MCP_SERVER_NAME_PATTERN = /^[a-z0-9][a-z0-9-]{0,31}$/
/** `sanitize(server) + "__" + sanitize(tool)`, at most 50 characters (MCP-DESIGN.md Naming). */
const HARNESS_NAME_PATTERN = /^[A-Za-z0-9_-]{1,50}$/
const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
const SHA256_PATTERN = /^[0-9a-f]{64}$/i
const PROTOCOL_ERA_PATTERN = /^[A-Za-z0-9._-]{1,32}$/
/** RFC 9110 field-name token. */
const HEADER_NAME_PATTERN = /^[!#$%&'*+.^_`|~0-9A-Za-z-]+$/

export const mcpTransports = ['auto', 'streamable_http', 'sse'] as const
export type McpTransport = typeof mcpTransports[number]
const mcpAuthKinds = ['none', 'headers', 'bearer', 'oauth'] as const
export type McpAuthKind = typeof mcpAuthKinds[number]
const mcpServerStatuses = ['connected', 'connecting', 'failed', 'sign_in_required', 'disabled'] as const
/** `last_status`; null until the server is first contacted. */
export type McpServerStatus = typeof mcpServerStatuses[number]
export type McpCredentialAction = 'keep' | 'replace' | 'remove'

// Contract bounds (MCP-DESIGN.md Storage).
const MCP_DEFAULT_CONNECT_TIMEOUT_SECONDS = 30
const MCP_DEFAULT_CALL_TIMEOUT_SECONDS = 120
export const MCP_MAX_CALL_TIMEOUT_SECONDS = 900
// Server limits (McpEndpoints validation): connect 1-300 s, model-facing result 1 KiB-256 KiB.
export const MCP_MAX_CONNECT_TIMEOUT_SECONDS = 300
export const MCP_MIN_RESULT_MODEL_BYTES = 1_024
export const MCP_MAX_RESULT_MODEL_BYTES = 262_144
const MCP_DEFAULT_RESULT_MODEL_BYTES = 32_768
const MCP_MAX_TOOL_DESCRIPTION = 10_000
const MCP_MAX_INSTRUCTIONS_BYTES = 2_048
// Display and input bounds of this page; the server validates its own limits and reports `field`.
const MAX_TOOL_NAME = 256
const MAX_TITLE = 1_000
const MAX_MESSAGE = 4_000
const MAX_URL = 2_048
const MAX_INFO = 256
export const MCP_MAX_HEADER_NAME = 256
export const MCP_MAX_SECRET = 16_384
/** UI refresh cadence while the registry reports a connection attempt in progress. */
export const MCP_STATUS_POLL_MILLISECONDS = 2_000

export type McpServerInfo = { name: string; version: string; title: string | null }
export type McpServer = {
  id: string
  name: string
  url: string
  transport: McpTransport
  authKind: McpAuthKind
  /** Write-only credential: whether one is stored and, for static headers, their names (never values). */
  credential: { configured: boolean; headerNames: string[] }
  allowPrivateNetwork: boolean
  trustAnnotations: boolean
  defaultEnabled: boolean
  connectTimeoutSeconds: number
  callTimeoutSeconds: number
  resultModelBytes: number
  status: McpServerStatus | null
  lastError: string | null
  lastCheckedAt: string | null
  protocolEra: string | null
  serverInfo: McpServerInfo | null
  /** Third-party text (untrusted), at most 2 KiB. */
  instructions: string | null
  revision: number
  createdAt: string
  updatedAt: string
}
export type McpToolDefinition = {
  title: string | null
  description: string | null
  inputSchema: Record<string, unknown>
  outputSchema: Record<string, unknown> | null
  annotations: Record<string, unknown> | null
}
export type McpTool = McpToolDefinition & {
  /** The server's own tool name; addresses the tool in the API. */
  name: string
  /** The model-facing name, or null when none could be assigned (see schemaError). */
  harnessName: string | null
  definitionSha256: string
  /** A changed definition the server now advertises, held until approved; the pinned one stays active. */
  pendingDefinition: McpToolDefinition | null
  pendingSha256: string | null
  defaultEnabled: boolean
  readOnly: boolean
  /** Set when the tool cannot be advertised (unsafe schema, name collision). */
  schemaError: string | null
  tokenEstimate: number
  firstSeenAt: string
  lastSeenAt: string
  removedAt: string | null
}
/** `POST .../test` and `POST .../refresh`: the server's new status and its tool list. */
export type McpConnectionResult = { server: McpServer; tools: McpTool[] }

export type McpConversationTool = {
  name: string
  harnessName: string | null
  title: string | null
  description: string | null
  enabled: boolean
  readOnly: boolean
  tokenEstimate: number
  /** A changed definition awaits approval in Settings; the pinned one is what the model sees. */
  pending: boolean
  unavailableReason: string | null
}
export type McpConversationServer = {
  serverId: string
  name: string
  status: McpServerStatus | null
  lastError: string | null
  enabled: boolean
  tools: McpConversationTool[]
}
export type McpConversationSelection = {
  /** A subagent child shows its parent's selection, which it cannot change. */
  readOnly: boolean
  servers: McpConversationServer[]
  totals: McpTotals
}
export type McpTotals = { enabledTools: number; tokenEstimate: number }

// Each failure names the offending field so a contract mismatch is diagnosable.
function fail(path: string): never {
  throw new Error(`Invalid MCP response: ${path}.`)
}
const record = (value: unknown, path: string): Record<string, unknown> => isRecord(value) ? value : fail(path)
const flag = (value: unknown, path: string): boolean => typeof value === 'boolean' ? value : fail(path)
const count = (value: unknown, path: string): number =>
  typeof value === 'number' && Number.isSafeInteger(value) && value >= 0 ? value : fail(path)
const positive = (value: unknown, path: string): number => count(value, path) > 0 ? value as number : fail(path)
const timestamp = (value: unknown, path: string): string =>
  typeof value === 'string' && Number.isFinite(Date.parse(value)) ? value : fail(path)
const optionalTimestamp = (value: unknown, path: string): string | null => value === null ? null : timestamp(value, path)
const text = (value: unknown, maximum: number, path: string): string =>
  typeof value === 'string' && value.length > 0 && value.length <= maximum ? value : fail(path)
const optionalText = (value: unknown, maximum: number, path: string): string | null =>
  value === null ? null : typeof value === 'string' && value.length <= maximum ? value : fail(path)
const pattern = (value: unknown, expression: RegExp, path: string): string =>
  typeof value === 'string' && expression.test(value) ? value : fail(path)
const optionalRecord = (value: unknown, path: string): Record<string, unknown> | null => value === null ? null : record(value, path)
const status = (value: unknown, path: string): McpServerStatus | null =>
  value === null ? null : isOneOf(mcpServerStatuses, value) ? value : fail(path)
const utf8Bytes = (value: string) => new TextEncoder().encode(value).length

function webUrl(value: unknown, path: string): string {
  if (typeof value !== 'string' || value.length > MAX_URL) fail(path)
  let protocol: string
  try { protocol = new URL(value).protocol } catch { fail(path) }
  return protocol === 'https:' || protocol === 'http:' ? value : fail(path)
}

export function readMcpServer(value: unknown, path = 'server'): McpServer {
  const s = record(value, path)
  const credential = record(s.credential, `${path}.credential`)
  const authKind = isOneOf(mcpAuthKinds, s.authKind) ? s.authKind : fail(`${path}.authKind`)
  const configured = flag(credential.configured, `${path}.credential.configured`)
  if (!Array.isArray(credential.headerNames)) fail(`${path}.credential.headerNames`)
  const headerNames = credential.headerNames.map((name, index) => typeof name === 'string' && name.length <= MCP_MAX_HEADER_NAME
    && HEADER_NAME_PATTERN.test(name) ? name : fail(`${path}.credential.headerNames[${index}]`))
  // Header names exist only for a stored static-header credential.
  if (headerNames.length > 0 && !(configured && authKind === 'headers')) fail(`${path}.credential.headerNames`)
  const info = s.serverInfo === null ? null : record(s.serverInfo, `${path}.serverInfo`)
  const instructions = optionalText(s.instructions, MCP_MAX_INSTRUCTIONS_BYTES, `${path}.instructions`)
  if (instructions !== null && utf8Bytes(instructions) > MCP_MAX_INSTRUCTIONS_BYTES) fail(`${path}.instructions`)
  const callTimeoutSeconds = positive(s.callTimeoutSeconds, `${path}.callTimeoutSeconds`)
  if (callTimeoutSeconds > MCP_MAX_CALL_TIMEOUT_SECONDS) fail(`${path}.callTimeoutSeconds`)
  return {
    id: pattern(s.id, UUID_PATTERN, `${path}.id`),
    name: pattern(s.name, MCP_SERVER_NAME_PATTERN, `${path}.name`),
    url: webUrl(s.url, `${path}.url`),
    transport: isOneOf(mcpTransports, s.transport) ? s.transport : fail(`${path}.transport`),
    authKind,
    credential: { configured, headerNames },
    allowPrivateNetwork: flag(s.allowPrivateNetwork, `${path}.allowPrivateNetwork`),
    trustAnnotations: flag(s.trustAnnotations, `${path}.trustAnnotations`),
    defaultEnabled: flag(s.defaultEnabled, `${path}.defaultEnabled`),
    connectTimeoutSeconds: positive(s.connectTimeoutSeconds, `${path}.connectTimeoutSeconds`),
    callTimeoutSeconds,
    resultModelBytes: positive(s.resultModelBytes, `${path}.resultModelBytes`),
    status: status(s.status, `${path}.status`),
    lastError: optionalText(s.lastError, MAX_MESSAGE, `${path}.lastError`),
    lastCheckedAt: optionalTimestamp(s.lastCheckedAt, `${path}.lastCheckedAt`),
    protocolEra: s.protocolEra === null ? null : pattern(s.protocolEra, PROTOCOL_ERA_PATTERN, `${path}.protocolEra`),
    serverInfo: info && {
      name: text(info.name, MAX_INFO, `${path}.serverInfo.name`),
      version: text(info.version, MAX_INFO, `${path}.serverInfo.version`),
      // MCP Implementation.title is optional.
      title: info.title === undefined ? null : optionalText(info.title, MAX_INFO, `${path}.serverInfo.title`),
    },
    instructions,
    revision: count(s.revision, `${path}.revision`),
    createdAt: timestamp(s.createdAt, `${path}.createdAt`),
    updatedAt: timestamp(s.updatedAt, `${path}.updatedAt`),
  }
}

/** `GET /api/mcp/servers`. Names are unique per owner (they are the tool prefix). */
export function readMcpServerList(value: unknown): McpServer[] {
  const body = record(value, 'body')
  if (!Array.isArray(body.servers)) fail('servers')
  const servers = body.servers.map((item, index) => readMcpServer(item, `servers[${index}]`))
  if (new Set(servers.map(server => server.id)).size !== servers.length) fail('servers (duplicate id)')
  if (new Set(servers.map(server => server.name)).size !== servers.length) fail('servers (duplicate name)')
  return servers
}

function readDefinition(d: Record<string, unknown>, path: string): McpToolDefinition {
  return {
    title: optionalText(d.title, MAX_TITLE, `${path}.title`),
    description: optionalText(d.description, MCP_MAX_TOOL_DESCRIPTION, `${path}.description`),
    inputSchema: record(d.inputSchema, `${path}.inputSchema`),
    outputSchema: optionalRecord(d.outputSchema, `${path}.outputSchema`),
    annotations: optionalRecord(d.annotations, `${path}.annotations`),
  }
}

export function readMcpTool(value: unknown, path = 'tool'): McpTool {
  const t = record(value, path)
  const pendingDefinition = t.pendingDefinition === null ? null : readDefinition(record(t.pendingDefinition, `${path}.pendingDefinition`), `${path}.pendingDefinition`)
  const pendingSha256 = t.pendingSha256 === null ? null : pattern(t.pendingSha256, SHA256_PATTERN, `${path}.pendingSha256`)
  if ((pendingDefinition === null) !== (pendingSha256 === null)) fail(`${path}.pendingSha256`)
  const definitionSha256 = pattern(t.definitionSha256, SHA256_PATTERN, `${path}.definitionSha256`)
  if (pendingSha256 !== null && pendingSha256.toLowerCase() === definitionSha256.toLowerCase()) fail(`${path}.pendingSha256`)
  return {
    name: text(t.name, MAX_TOOL_NAME, `${path}.name`),
    harnessName: t.harnessName === null ? null : pattern(t.harnessName, HARNESS_NAME_PATTERN, `${path}.harnessName`),
    ...readDefinition(t, path),
    definitionSha256,
    pendingDefinition,
    pendingSha256,
    defaultEnabled: flag(t.defaultEnabled, `${path}.defaultEnabled`),
    readOnly: flag(t.readOnly, `${path}.readOnly`),
    schemaError: optionalText(t.schemaError, MAX_MESSAGE, `${path}.schemaError`),
    tokenEstimate: count(t.tokenEstimate, `${path}.tokenEstimate`),
    firstSeenAt: timestamp(t.firstSeenAt, `${path}.firstSeenAt`),
    lastSeenAt: timestamp(t.lastSeenAt, `${path}.lastSeenAt`),
    removedAt: optionalTimestamp(t.removedAt, `${path}.removedAt`),
  }
}

function readTools(value: unknown, path: string): McpTool[] {
  if (!Array.isArray(value)) fail(path)
  const tools = value.map((item, index) => readMcpTool(item, `${path}[${index}]`))
  if (new Set(tools.map(tool => tool.name)).size !== tools.length) fail(`${path} (duplicate name)`)
  return tools
}

/** `GET /api/mcp/servers/{id}/tools`: every tool the server has advertised, removed ones included. */
export function readMcpToolList(value: unknown): McpTool[] {
  return readTools(record(value, 'body').tools, 'tools')
}

export function readMcpConnectionResult(value: unknown, serverId: string): McpConnectionResult {
  const body = record(value, 'body')
  const server = readMcpServer(body.server)
  if (server.id !== serverId) fail('server.id')
  return { server, tools: readTools(body.tools, 'tools') }
}

function readConversationTool(value: unknown, path: string): McpConversationTool {
  const t = record(value, path)
  return {
    name: text(t.name, MAX_TOOL_NAME, `${path}.name`),
    harnessName: t.harnessName === null ? null : pattern(t.harnessName, HARNESS_NAME_PATTERN, `${path}.harnessName`),
    title: optionalText(t.title, MAX_TITLE, `${path}.title`),
    description: optionalText(t.description, MCP_MAX_TOOL_DESCRIPTION, `${path}.description`),
    enabled: flag(t.enabled, `${path}.enabled`),
    readOnly: flag(t.readOnly, `${path}.readOnly`),
    tokenEstimate: count(t.tokenEstimate, `${path}.tokenEstimate`),
    pending: flag(t.pending, `${path}.pending`),
    unavailableReason: optionalText(t.unavailableReason, MAX_MESSAGE, `${path}.unavailableReason`),
  }
}

/** `GET` and `PUT /api/conversations/{id}/mcp`. */
export function readMcpConversationSelection(value: unknown): McpConversationSelection {
  const body = record(value, 'body')
  if (!Array.isArray(body.servers)) fail('servers')
  const servers = body.servers.map((item, index): McpConversationServer => {
    const path = `servers[${index}]`
    const s = record(item, path)
    if (!Array.isArray(s.tools)) fail(`${path}.tools`)
    const tools = s.tools.map((tool, position) => readConversationTool(tool, `${path}.tools[${position}]`))
    if (new Set(tools.map(tool => tool.name)).size !== tools.length) fail(`${path}.tools (duplicate name)`)
    return {
      serverId: pattern(s.serverId, UUID_PATTERN, `${path}.serverId`),
      name: pattern(s.name, MCP_SERVER_NAME_PATTERN, `${path}.name`),
      status: status(s.status, `${path}.status`),
      lastError: optionalText(s.lastError, MAX_MESSAGE, `${path}.lastError`),
      enabled: flag(s.enabled, `${path}.enabled`),
      tools,
    }
  })
  if (new Set(servers.map(server => server.serverId)).size !== servers.length) fail('servers (duplicate serverId)')
  const totals = record(body.totals, 'totals')
  return {
    readOnly: flag(body.readOnly, 'readOnly'),
    servers,
    totals: { enabledTools: count(totals.enabledTools, 'totals.enabledTools'), tokenEstimate: count(totals.tokenEstimate, 'totals.tokenEstimate') },
  }
}

export const mcpPaths = {
  servers: '/api/mcp/servers',
  server: (id: string) => `/api/mcp/servers/${encodeURIComponent(id)}`,
  deleteServer: (server: McpServer) => `/api/mcp/servers/${encodeURIComponent(server.id)}?expectedRevision=${server.revision}`,
  test: (id: string) => `/api/mcp/servers/${encodeURIComponent(id)}/test`,
  refresh: (id: string) => `/api/mcp/servers/${encodeURIComponent(id)}/refresh`,
  tools: (id: string) => `/api/mcp/servers/${encodeURIComponent(id)}/tools`,
  tool: (id: string, name: string) => `/api/mcp/servers/${encodeURIComponent(id)}/tools/${encodeURIComponent(name)}`,
  approve: (id: string, name: string) => `/api/mcp/servers/${encodeURIComponent(id)}/tools/${encodeURIComponent(name)}/approve`,
  conversation: (conversationId: string) => `/api/conversations/${encodeURIComponent(conversationId)}/mcp`,
}

// ---- Settings: the server form ----

export type McpHeaderDraft = { name: string; value: string }
export type McpServerDraft = {
  name: string
  url: string
  transport: McpTransport
  authKind: McpAuthKind
  allowPrivateNetwork: boolean
  trustAnnotations: boolean
  defaultEnabled: boolean
  connectTimeoutSeconds: string
  callTimeoutSeconds: string
  resultModelBytes: string
  /** Only meaningful for a saved server whose stored credential belongs to `authKind`. */
  credentialAction: McpCredentialAction
  headers: McpHeaderDraft[]
  token: string
}
export type McpServerField = 'name' | 'url' | 'transport' | 'authKind' | 'credential' | 'connectTimeoutSeconds' | 'callTimeoutSeconds'
  | 'resultModelBytes' | 'allowPrivateNetwork'
export type McpServerDraftErrors = Partial<Record<McpServerField, string>>

export const emptyMcpServerDraft = (): McpServerDraft => ({
  name: '', url: '', transport: 'auto', authKind: 'none', allowPrivateNetwork: false, trustAnnotations: false, defaultEnabled: false,
  connectTimeoutSeconds: String(MCP_DEFAULT_CONNECT_TIMEOUT_SECONDS), callTimeoutSeconds: String(MCP_DEFAULT_CALL_TIMEOUT_SECONDS),
  resultModelBytes: String(MCP_DEFAULT_RESULT_MODEL_BYTES), credentialAction: 'replace', headers: [{ name: '', value: '' }], token: '',
})

/** The edit form of a saved server. Secrets are write-only: the draft never holds a saved value. */
export const mcpServerDraft = (server: McpServer): McpServerDraft => ({
  name: server.name, url: server.url, transport: server.transport, authKind: server.authKind,
  allowPrivateNetwork: server.allowPrivateNetwork, trustAnnotations: server.trustAnnotations, defaultEnabled: server.defaultEnabled,
  connectTimeoutSeconds: String(server.connectTimeoutSeconds), callTimeoutSeconds: String(server.callTimeoutSeconds),
  resultModelBytes: String(server.resultModelBytes),
  credentialAction: server.credential.configured ? 'keep' : 'replace',
  headers: server.credential.headerNames.length > 0 ? server.credential.headerNames.map(name => ({ name, value: '' })) : [{ name: '', value: '' }],
  token: '',
})

export const mcpAuthNeedsSecret = (kind: McpAuthKind) => kind === 'headers' || kind === 'bearer'

/** The credential action this draft submits: a stored credential of another kind cannot be kept. */
export function mcpEffectiveCredentialAction(draft: McpServerDraft, saved: McpServer | null): McpCredentialAction {
  const stored = saved !== null && saved.credential.configured
  if (!mcpAuthNeedsSecret(draft.authKind)) return stored ? 'remove' : 'keep'
  if (!stored || saved.authKind !== draft.authKind) return 'replace'
  return draft.credentialAction
}

const integerText = /^\d{1,9}$/
const controlCharacters = /[\u0000-\u001f\u007f]/

export function validateMcpServerDraft(draft: McpServerDraft, saved: McpServer | null): McpServerDraftErrors {
  const errors: McpServerDraftErrors = {}
  if (saved === null && !MCP_SERVER_NAME_PATTERN.test(draft.name))
    errors.name = 'Use 1–32 lowercase letters, digits and hyphens, starting with a letter or digit.'
  const url = draft.url.trim()
  let parsed: URL | null = null
  try { parsed = new URL(url) } catch { parsed = null }
  if (url.length === 0) errors.url = 'Enter the server’s MCP endpoint URL.'
  else if (url.length > MAX_URL || parsed === null || (parsed.protocol !== 'https:' && parsed.protocol !== 'http:'))
    errors.url = 'Enter an absolute https:// URL.'
  else if (parsed.username || parsed.password) errors.url = 'Credentials do not belong in the URL; use the authentication settings below.'
  else if (parsed.protocol === 'http:' && !draft.allowPrivateNetwork)
    errors.url = 'Plain http:// is allowed only for a loopback or LAN server, with “Allow private network address” on.'
  const seconds = (value: string, maximum: number | null, label: string) => {
    if (!integerText.test(value.trim()) || Number(value) < 1) return `${label} must be a whole number of seconds, at least 1.`
    if (maximum !== null && Number(value) > maximum) return `${label} can be at most ${maximum} seconds.`
    return undefined
  }
  const connect = seconds(draft.connectTimeoutSeconds, MCP_MAX_CONNECT_TIMEOUT_SECONDS, 'The connection timeout')
  if (connect) errors.connectTimeoutSeconds = connect
  const call = seconds(draft.callTimeoutSeconds, MCP_MAX_CALL_TIMEOUT_SECONDS, 'The call timeout')
  if (call) errors.callTimeoutSeconds = call
  if (!integerText.test(draft.resultModelBytes.trim()) || Number(draft.resultModelBytes) < MCP_MIN_RESULT_MODEL_BYTES
      || Number(draft.resultModelBytes) > MCP_MAX_RESULT_MODEL_BYTES)
    errors.resultModelBytes = `The result size must be a whole number of bytes from ${MCP_MIN_RESULT_MODEL_BYTES} to ${MCP_MAX_RESULT_MODEL_BYTES}.`
  if (mcpEffectiveCredentialAction(draft, saved) === 'replace') {
    if (draft.authKind === 'bearer') {
      if (draft.token.length === 0) errors.credential = 'Enter the bearer token.'
      else if (controlCharacters.test(draft.token) || draft.token.length > MCP_MAX_SECRET) errors.credential = 'The token cannot contain line breaks or control characters.'
    } else if (draft.authKind === 'headers') {
      const names = new Set<string>()
      if (draft.headers.length === 0) errors.credential = 'Add at least one header.'
      for (const header of draft.headers) {
        const key = header.name.trim().toLowerCase()
        if (!HEADER_NAME_PATTERN.test(header.name.trim()) || header.name.trim().length > MCP_MAX_HEADER_NAME) {
          errors.credential = 'Header names use letters, digits and - (for example X-Api-Key).'; break
        }
        if (names.has(key)) { errors.credential = `The header ${header.name.trim()} is listed twice.`; break }
        names.add(key)
        if (header.value.length === 0 || controlCharacters.test(header.value) || header.value.length > MCP_MAX_SECRET) {
          errors.credential = `Enter a value for ${header.name.trim()} without line breaks or control characters.`; break
        }
      }
    }
  }
  return errors
}

/** `POST /api/mcp/servers` (saved null) or `PUT /api/mcp/servers/{id}` for a valid draft. */
export function mcpServerRequestBody(draft: McpServerDraft, saved: McpServer | null): Record<string, unknown> {
  const action = mcpEffectiveCredentialAction(draft, saved)
  const credential = action !== 'replace' ? { action }
    : draft.authKind === 'bearer' ? { action, token: draft.token }
      : { action, headers: Object.fromEntries(draft.headers.map(header => [header.name.trim(), header.value])) }
  const body: Record<string, unknown> = {
    ...(saved === null ? { name: draft.name } : { expectedRevision: saved.revision }),
    url: draft.url.trim(), transport: draft.transport, authKind: draft.authKind,
    allowPrivateNetwork: draft.allowPrivateNetwork, trustAnnotations: draft.trustAnnotations, defaultEnabled: draft.defaultEnabled,
    connectTimeoutSeconds: Number(draft.connectTimeoutSeconds), callTimeoutSeconds: Number(draft.callTimeoutSeconds),
    resultModelBytes: Number(draft.resultModelBytes),
  }
  // A new server sends a credential only when it has one; `keep` of nothing is no credential.
  if (saved !== null || action === 'replace') body.credential = credential
  return body
}

/** A draft that differs from the saved server (a typed secret always does). */
export function mcpServerDraftChanged(draft: McpServerDraft, saved: McpServer): boolean {
  const base = mcpServerDraft(saved)
  return draft.url !== base.url || draft.transport !== base.transport || draft.authKind !== base.authKind
    || draft.allowPrivateNetwork !== base.allowPrivateNetwork || draft.trustAnnotations !== base.trustAnnotations
    || draft.defaultEnabled !== base.defaultEnabled || draft.connectTimeoutSeconds !== base.connectTimeoutSeconds
    || draft.callTimeoutSeconds !== base.callTimeoutSeconds || draft.resultModelBytes !== base.resultModelBytes
    || mcpEffectiveCredentialAction(draft, saved) !== 'keep'
}

const serverFields: readonly McpServerField[] = ['name', 'url', 'transport', 'authKind', 'credential', 'connectTimeoutSeconds',
  'callTimeoutSeconds', 'resultModelBytes', 'allowPrivateNetwork']
/** The form field a `400 { error, field }` names (`credential.token` → credential), or null for a form-level error. */
export function mcpServerErrorField(failure: unknown): McpServerField | null {
  if (!(failure instanceof ApiError) || failure.status !== 400 || !isRecord(failure.details) || typeof failure.details.field !== 'string') return null
  const field = failure.details.field.split('.')[0]!
  return (serverFields as readonly string[]).includes(field) ? field as McpServerField : null
}

// ---- Presentation ----

const statusLabels: Record<McpServerStatus, string> = {
  connected: 'Connected', connecting: 'Connecting', failed: 'Failed', sign_in_required: 'Sign-in required', disabled: 'Disabled',
}
export const mcpStatusLabel = (value: McpServerStatus | null) => value === null ? 'Not checked' : statusLabels[value]
/** The shared status-chip tone. */
export function mcpStatusTone(value: McpServerStatus | null): '' | 'reachable' | 'checking' | 'unavailable' {
  if (value === 'connected') return 'reachable'
  if (value === 'connecting' || value === 'sign_in_required') return 'checking'
  return value === 'failed' ? 'unavailable' : ''
}
export const mcpTransportLabels: Record<McpTransport, string> = { auto: 'Auto', streamable_http: 'Streamable HTTP', sse: 'Legacy SSE' }

/** "~3.1k tokens": estimates are approximate, so they are shown at one significant decimal. */
export function approximateTokens(tokens: number): string {
  if (tokens < 1_000) return `~${tokens} token${tokens === 1 ? '' : 's'}`
  const thousands = tokens / 1_000
  return `~${thousands < 100 ? thousands.toFixed(1).replace(/\.0$/, '') : Math.round(thousands)}k tokens`
}
export const toolCount = (tools: number) => `${tools} tool${tools === 1 ? '' : 's'}`

/** Tools shown in Settings: removed tools are never advertised and are hidden. */
export const listedMcpTools = (tools: readonly McpTool[]) => tools.filter(tool => tool.removedAt === null)

/** What new conversations get from this server's defaults. */
export function mcpDefaultTotals(tools: readonly McpTool[]): McpTotals {
  const shown = listedMcpTools(tools).filter(tool => tool.defaultEnabled && tool.schemaError === null)
  return { enabledTools: shown.length, tokenEstimate: shown.reduce((sum, tool) => sum + tool.tokenEstimate, 0) }
}

const definitionText = (definition: McpToolDefinition) => JSON.stringify({
  title: definition.title, description: definition.description, inputSchema: definition.inputSchema,
  outputSchema: definition.outputSchema, annotations: definition.annotations,
}, null, 2)
// Bounds the line-diff table (old lines × new lines); larger definitions are shown removed then added.
const MAX_DIFF_CELLS = 4_000_000

/** Line diff of the pinned definition (old) against the pending one (new), as FileDiffView rows. */
export function mcpDefinitionDiff(pinned: McpToolDefinition, pending: McpToolDefinition): FileDiff {
  const before = definitionText(pinned).split('\n'), after = definitionText(pending).split('\n')
  const lines: FileDiffLine[] = []
  let added = 0, removed = 0
  const push = (kind: 'add' | 'remove' | 'context', oldLine: number | null, newLine: number | null, value: string) => {
    lines.push({ kind, oldLine, newLine, text: `${kind === 'add' ? '+' : kind === 'remove' ? '-' : ' '}${value}` })
    if (kind === 'add') added++
    if (kind === 'remove') removed++
  }
  if (before.length * after.length > MAX_DIFF_CELLS) {
    before.forEach((line, index) => push('remove', index + 1, null, line))
    after.forEach((line, index) => push('add', null, index + 1, line))
    return { lines, added, removed, truncated: false }
  }
  // Longest common subsequence from the end, then one forward walk.
  const width = after.length + 1
  const table = new Uint32Array((before.length + 1) * width)
  for (let i = before.length - 1; i >= 0; i--)
    for (let j = after.length - 1; j >= 0; j--)
      table[i * width + j] = before[i] === after[j] ? table[(i + 1) * width + j + 1]! + 1
        : Math.max(table[(i + 1) * width + j]!, table[i * width + j + 1]!)
  let i = 0, j = 0
  while (i < before.length || j < after.length) {
    if (i < before.length && j < after.length && before[i] === after[j]) { push('context', i + 1, j + 1, before[i]!); i++; j++ }
    // Removals before additions, as in a unified diff.
    else if (i < before.length && (j === after.length || table[(i + 1) * width + j]! >= table[i * width + j + 1]!)) { push('remove', i + 1, null, before[i]!); i++ }
    else { push('add', null, j + 1, after[j]!); j++ }
  }
  return { lines, added, removed, truncated: false }
}

// ---- Conversation selection ----

/** serverId → the server's switch and each tool's checkbox. */
export type McpSelectionDraft = Readonly<Record<string, Readonly<{ enabled: boolean; tools: Readonly<Record<string, boolean>> }>>>

export function mcpSelectionDraft(selection: McpConversationSelection): McpSelectionDraft {
  return Object.fromEntries(selection.servers.map(server => [server.serverId,
    { enabled: server.enabled, tools: Object.fromEntries(server.tools.map(tool => [tool.name, tool.enabled])) }]))
}

const entry = (draft: McpSelectionDraft, server: McpConversationServer) =>
  draft[server.serverId] ?? { enabled: server.enabled, tools: {} }
export const mcpDraftServerEnabled = (draft: McpSelectionDraft, server: McpConversationServer) => entry(draft, server).enabled
export const mcpDraftToolEnabled = (draft: McpSelectionDraft, server: McpConversationServer, tool: McpConversationTool) =>
  entry(draft, server).tools[tool.name] ?? tool.enabled

export function withMcpServerEnabled(draft: McpSelectionDraft, server: McpConversationServer, enabled: boolean): McpSelectionDraft {
  return { ...draft, [server.serverId]: { ...entry(draft, server), enabled } }
}
export function withMcpToolEnabled(draft: McpSelectionDraft, server: McpConversationServer, tool: McpConversationTool, enabled: boolean): McpSelectionDraft {
  const current = entry(draft, server)
  return { ...draft, [server.serverId]: { ...current, tools: { ...current.tools, [tool.name]: enabled } } }
}
/** The per-server "All" and "None" shortcuts: every listed tool's checkbox. */
export function withAllMcpTools(draft: McpSelectionDraft, server: McpConversationServer, enabled: boolean): McpSelectionDraft {
  return { ...draft, [server.serverId]: { ...entry(draft, server), tools: Object.fromEntries(server.tools.map(tool => [tool.name, enabled])) } }
}

/** A tool reaches the model when its server is on, it is checked, and nothing makes it unavailable. */
export function mcpServerTotals(draft: McpSelectionDraft, server: McpConversationServer): McpTotals & { checkedTools: number } {
  const checked = server.tools.filter(tool => mcpDraftToolEnabled(draft, server, tool))
  const effective = mcpDraftServerEnabled(draft, server) ? checked.filter(tool => tool.unavailableReason === null) : []
  return { checkedTools: checked.length, enabledTools: effective.length, tokenEstimate: effective.reduce((sum, tool) => sum + tool.tokenEstimate, 0) }
}
export function mcpSelectionTotals(draft: McpSelectionDraft, selection: McpConversationSelection): McpTotals {
  return selection.servers.reduce((sum, server) => {
    const totals = mcpServerTotals(draft, server)
    return { enabledTools: sum.enabledTools + totals.enabledTools, tokenEstimate: sum.tokenEstimate + totals.tokenEstimate }
  }, { enabledTools: 0, tokenEstimate: 0 })
}

/** The partial `PUT /api/conversations/{id}/mcp` body: changed servers with their changed tools, or null when unchanged. */
export function mcpSelectionChanges(selection: McpConversationSelection, draft: McpSelectionDraft):
  { servers: Array<{ serverId: string; enabled: boolean; tools: Array<{ name: string; enabled: boolean }> }> } | null {
  const servers = selection.servers.flatMap(server => {
    const enabled = mcpDraftServerEnabled(draft, server)
    const tools = server.tools.filter(tool => mcpDraftToolEnabled(draft, server, tool) !== tool.enabled)
      .map(tool => ({ name: tool.name, enabled: !tool.enabled }))
    return enabled !== server.enabled || tools.length > 0 ? [{ serverId: server.serverId, enabled, tools }] : []
  })
  return servers.length > 0 ? { servers } : null
}

/** The conversation header control's value beside its "MCP" label, e.g. "7 tools · ~3.1k tokens". */
export function mcpHeaderSummary(selection: McpConversationSelection): string {
  if (selection.servers.length === 0) return 'No servers'
  if (selection.totals.enabledTools === 0) return 'Off'
  return `${toolCount(selection.totals.enabledTools)} · ${approximateTokens(selection.totals.tokenEstimate)}`
}
/** An enabled server that cannot serve its tools right now. */
export const mcpServerNeedsAttention = (server: McpConversationServer) =>
  server.enabled && (server.status === 'failed' || server.status === 'sign_in_required')
