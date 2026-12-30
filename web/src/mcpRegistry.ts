import type { FileDiff, FileDiffLine } from './fileToolDiff.ts'
import {
  credentialHeaderMap, credentialHeadersError, emptyCredentialHeaders, HEADER_NAME_PATTERN, MAX_CREDENTIAL_HEADER_NAME, MAX_CREDENTIAL_TOKEN,
  TRANSPORT_HEADERS, VISIBLE_ASCII, type CredentialAction, type CredentialHeaderDraft,
} from './httpCredential.ts'
import { isOneOf } from './jsonValues.ts'
import {
  approximateTokens, badRequestField, browserUrl, capabilities, count, fail, flag, HARNESS_NAME_PATTERN, MAX_MESSAGE, MAX_PROMPT_NAME, MAX_TITLE, MAX_TOOL_NAME, MAX_URL,
  MCP_MAX_TOOL_DESCRIPTION, MCP_SERVER_NAME_PATTERN, optionalText, pattern, readMcpPromptArguments,
  mcpCredentialModes, mcpNeedsOwnCredential, record, status, text, timestamp, toolCount, toolKind, UUID_PATTERN,
  type McpCapabilities, type McpCredentialMode, type McpConversationSelection, type McpConversationServer, type McpConversationTool, type McpNewToolsAt, type McpPromptArgument,
  type McpServerStatus, type McpToolKind, type McpTotals,
} from './mcp.ts'
import { COMMAND_NAME_PATTERN } from './slashCommands.ts'

// The instance's MCP server registry (Settings → MCP servers), OAuth sign-in, and the
// conversation selection panel's editing. Loaded with those views, not at first paint; the decoding rules are
// mcp.ts's.

// ---- Decoding ----

const positive = (value: unknown, path: string): number => count(value, path) > 0 ? value as number : fail(path)
const optionalTimestamp = (value: unknown, path: string): string | null => value === null ? null : timestamp(value, path)
const optionalRecord = (value: unknown, path: string): Record<string, unknown> | null => value === null ? null : record(value, path)

const SHA256_PATTERN = /^[0-9a-f]{64}$/i
const PROTOCOL_ERA_PATTERN = /^[A-Za-z0-9._-]{1,32}$/

export const mcpTransports = ['auto', 'streamable_http', 'sse'] as const
export type McpTransport = typeof mcpTransports[number]
const mcpAuthKinds = ['none', 'headers', 'bearer', 'oauth'] as const
export type McpAuthKind = typeof mcpAuthKinds[number]

// Contract bounds.
const MCP_DEFAULT_CONNECT_TIMEOUT_SECONDS = 30
const MCP_DEFAULT_CALL_TIMEOUT_SECONDS = 120
export const MCP_MAX_CALL_TIMEOUT_SECONDS = 900
// Server limits (McpEndpoints validation): connect 1-300 s, model-facing result 1 KiB-256 KiB.
const MCP_MAX_CONNECT_TIMEOUT_SECONDS = 300
const MCP_MIN_RESULT_MODEL_BYTES = 1_024
const MCP_MAX_RESULT_MODEL_BYTES = 262_144
const MCP_DEFAULT_RESULT_MODEL_BYTES = 32_768
const MCP_MAX_INSTRUCTIONS_BYTES = 2_048
// Display and input bounds of this page; the server validates its own limits and reports `field`.
const MAX_INFO = 256
// Prompt bounds (the M3 wire contract).
const MAX_PROMPT_TITLE = 200
const MAX_PROMPT_DESCRIPTION = 2_000
const MAX_COMMAND_ERROR = 1_000
// Static credential bounds (server McpStaticCredential) are httpCredential.ts's.
/** Headers the MCP transport sets itself; a credential cannot configure them (with any `mcp-param-` name). */
const MCP_RESERVED_HEADERS = new Set([...TRANSPORT_HEADERS, 'mcp-session-id', 'mcp-protocol-version', 'mcp-method', 'mcp-name', 'last-event-id'])
const mcpReservedHeader = (name: string) => MCP_RESERVED_HEADERS.has(name) || name.startsWith('mcp-param-')
/** UI refresh cadence while the registry reports a connection attempt or a sign-in in progress. */
export const MCP_STATUS_POLL_MILLISECONDS = 2_000
// OAuth bounds (M2 wire contract §1-2).
const MAX_ISSUER = 2_048
const MAX_SCOPE = 4_096
const MAX_UNAVAILABLE_REASON = 500
export const MCP_MAX_CLIENT_ID = 512
export const MCP_MAX_CLIENT_SECRET = 4_096
export const MCP_MAX_CALLBACK_URL = 8_192
// The authorization URL carries the PKCE challenge, state, scopes and resource; the contract gives it no
// length, so it is bounded like the callback address the same flow returns.
const MAX_AUTHORIZATION_URL = MCP_MAX_CALLBACK_URL

export type McpServerInfo = { name: string; version: string; title: string | null }
/** Resource and template counts from the last connection or refresh; `complete: false` means the
 * listing stopped at Harness's bound, so there are at least this many. */
export type McpResourceCounts = { count: number; templateCount: number; complete: boolean }
/** A sign-in started with `oauth/start` that waits for the browser (the authorization server's redirect). */
export type McpOAuthPendingFlow = { flowId: string; expiresAt: string }
/** An oauth server's sign-in state; tokens themselves never leave the server. */
export type McpOAuthState = {
  /** Tokens are stored. */
  signedIn: boolean
  /** The authorization server that issued the stored tokens. */
  issuer: string | null
  /** The granted scope of the stored tokens. */
  scope: string | null
  /** Access-token expiry; null when unknown or none is stored. */
  expiresAt: string | null
  /** The callback Harness registers; null when sign-in is unavailable (see unavailableReason). */
  redirectUri: string | null
  /** Non-null exactly when redirectUri is null: why sign-in cannot start, and what fixes it. */
  unavailableReason: string | null
  pendingFlow: McpOAuthPendingFlow | null
  /** The server asked for more scope (insufficient_scope); signing in again grants it. */
  stepUpScope: string | null
}
export type McpServer = {
  id: string
  name: string
  url: string
  transport: McpTransport
  authKind: McpAuthKind
  /** Write-only credential: whether one is stored and, for static headers, their names (never values). For an
   * oauth server it is the optional pre-registered client (id and secret are never returned). */
  credential: { configured: boolean; headerNames: string[] }
  /** Null unless authKind is oauth. */
  oauth: McpOAuthState | null
  /** `per_account`: each account enters its own credential or signs in for itself; the server stores no shared one. */
  credentialMode: McpCredentialMode
  /** A per-account server: how many accounts have entered their own credential (a count, never who), and whether the
   * viewing Administrator has (Test and Refresh use it). Null on a shared server. */
  accountCredentials: { count: number; own: boolean } | null
  allowPrivateNetwork: boolean
  trustAnnotations: boolean
  defaultEnabled: boolean
  /** Off fences every account: no new selection, session or call. */
  enabled: boolean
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
  /** The server's prompts are offered as slash commands. */
  offerPrompts: boolean
  /** Null until the server was first connected. */
  capabilities: McpCapabilities | null
  /** Prompts the server currently lists (removed ones excluded). */
  promptCount: number
  /** Null when unknown or the server has no resources capability. */
  resources: McpResourceCounts | null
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
  /** The server's own tool name, or a resource tool's fixed name; addresses the tool in the API. */
  name: string
  /** Resource tools are Harness's own (always read-only); their read-only flag cannot be changed. */
  kind: McpToolKind
  /** The model-facing name, or null when none could be assigned (see schemaError). */
  harnessName: string | null
  definitionSha256: string
  /** A changed definition the server now advertises, held until approved; the pinned one stays active. */
  pendingDefinition: McpToolDefinition | null
  pendingSha256: string | null
  defaultEnabled: boolean
  readOnly: boolean
  /** Automatic discovery found it; no conversation can use it until an Administrator approves it. */
  awaitingApproval: boolean
  /** Set when the tool cannot be advertised (unsafe schema, name collision). */
  schemaError: string | null
  tokenEstimate: number
  firstSeenAt: string
  lastSeenAt: string
  removedAt: string | null
}
/** `POST .../test` and `POST .../refresh`: the server's new status and its tool list, and why the attempt failed
 * (null when it listed the server; a listing can fail on a session that stays connected). */
export type McpConnectionResult = { server: McpServer; tools: McpTool[]; error: string | null }

export type McpPrompt = {
  /** The server's prompt name. */
  name: string
  title: string | null
  description: string | null
  arguments: McpPromptArgument[]
  /** The slash command it is offered as (without `/`), or null. */
  commandName: string | null
  /** Why it cannot be offered (for example a name collision). */
  commandError: string | null
  firstSeenAt: string
  lastSeenAt: string
  removedAt: string | null
}

const utf8Bytes = (value: string) => new TextEncoder().encode(value).length

function webUrl(value: unknown, path: string): string {
  if (typeof value !== 'string' || value.length > MAX_URL) fail(path)
  let protocol: string
  try { protocol = new URL(value).protocol } catch { fail(path) }
  return protocol === 'https:' || protocol === 'http:' ? value : fail(path)
}

function readOAuthState(value: unknown, authKind: McpAuthKind, path: string): McpOAuthState | null {
  if (authKind !== 'oauth') return value === null ? null : fail(path)
  const o = record(value, path)
  const redirectUri = o.redirectUri === null ? null : webUrl(o.redirectUri, `${path}.redirectUri`)
  const unavailableReason = o.unavailableReason === null ? null : text(o.unavailableReason, MAX_UNAVAILABLE_REASON, `${path}.unavailableReason`)
  if ((redirectUri === null) !== (unavailableReason !== null)) fail(`${path}.unavailableReason`)
  const pending = o.pendingFlow === null ? null : record(o.pendingFlow, `${path}.pendingFlow`)
  return {
    signedIn: flag(o.signedIn, `${path}.signedIn`),
    issuer: optionalText(o.issuer, MAX_ISSUER, `${path}.issuer`),
    scope: optionalText(o.scope, MAX_SCOPE, `${path}.scope`),
    expiresAt: optionalTimestamp(o.expiresAt, `${path}.expiresAt`),
    redirectUri,
    unavailableReason,
    pendingFlow: pending && {
      flowId: pattern(pending.flowId, UUID_PATTERN, `${path}.pendingFlow.flowId`),
      expiresAt: timestamp(pending.expiresAt, `${path}.pendingFlow.expiresAt`),
    },
    stepUpScope: optionalText(o.stepUpScope, MAX_SCOPE, `${path}.stepUpScope`),
  }
}

export function readMcpServer(value: unknown, path = 'server'): McpServer {
  const s = record(value, path)
  const credential = record(s.credential, `${path}.credential`)
  const authKind = isOneOf(mcpAuthKinds, s.authKind) ? s.authKind : fail(`${path}.authKind`)
  const configured = flag(credential.configured, `${path}.credential.configured`)
  if (!Array.isArray(credential.headerNames)) fail(`${path}.credential.headerNames`)
  const headerNames = credential.headerNames.map((name, index) => typeof name === 'string' && name.length <= MAX_CREDENTIAL_HEADER_NAME
    && HEADER_NAME_PATTERN.test(name) ? name : fail(`${path}.credential.headerNames[${index}]`))
  // Header names exist only for a stored static-header credential.
  if (headerNames.length > 0 && !(configured && authKind === 'headers')) fail(`${path}.credential.headerNames`)
  const info = s.serverInfo === null ? null : record(s.serverInfo, `${path}.serverInfo`)
  const instructions = optionalText(s.instructions, MCP_MAX_INSTRUCTIONS_BYTES, `${path}.instructions`)
  if (instructions !== null && utf8Bytes(instructions) > MCP_MAX_INSTRUCTIONS_BYTES) fail(`${path}.instructions`)
  const callTimeoutSeconds = positive(s.callTimeoutSeconds, `${path}.callTimeoutSeconds`)
  if (callTimeoutSeconds > MCP_MAX_CALL_TIMEOUT_SECONDS) fail(`${path}.callTimeoutSeconds`)
  const advertised = capabilities(s.capabilities, `${path}.capabilities`)
  const counts = s.resources === null ? null : record(s.resources, `${path}.resources`)
  // Counts exist only for a server that advertised resources.
  if (counts !== null && advertised?.resources !== true) fail(`${path}.resources`)
  const credentialMode = isOneOf(mcpCredentialModes, s.credentialMode) ? s.credentialMode : fail(`${path}.credentialMode`)
  // The count exists exactly for a per-account server.
  if ((credentialMode === 'per_account') === (s.accountCredentials === null)) fail(`${path}.accountCredentials`)
  const accounts = s.accountCredentials === null ? null : record(s.accountCredentials, `${path}.accountCredentials`)
  return {
    id: pattern(s.id, UUID_PATTERN, `${path}.id`),
    name: pattern(s.name, MCP_SERVER_NAME_PATTERN, `${path}.name`),
    url: webUrl(s.url, `${path}.url`),
    transport: isOneOf(mcpTransports, s.transport) ? s.transport : fail(`${path}.transport`),
    authKind,
    credential: { configured, headerNames },
    oauth: readOAuthState(s.oauth, authKind, `${path}.oauth`),
    credentialMode,
    accountCredentials: accounts && {
      count: count(accounts.count, `${path}.accountCredentials.count`),
      own: flag(accounts.own, `${path}.accountCredentials.own`),
    },
    allowPrivateNetwork: flag(s.allowPrivateNetwork, `${path}.allowPrivateNetwork`),
    trustAnnotations: flag(s.trustAnnotations, `${path}.trustAnnotations`),
    defaultEnabled: flag(s.defaultEnabled, `${path}.defaultEnabled`),
    enabled: flag(s.enabled, `${path}.enabled`),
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
    offerPrompts: flag(s.offerPrompts, `${path}.offerPrompts`),
    capabilities: advertised,
    promptCount: count(s.promptCount, `${path}.promptCount`),
    resources: counts && {
      count: count(counts.count, `${path}.resources.count`),
      templateCount: count(counts.templateCount, `${path}.resources.templateCount`),
      complete: flag(counts.complete, `${path}.resources.complete`),
    },
    revision: count(s.revision, `${path}.revision`),
    createdAt: timestamp(s.createdAt, `${path}.createdAt`),
    updatedAt: timestamp(s.updatedAt, `${path}.updatedAt`),
  }
}

// ---- Account: one's own credential for a per-account server ----

/** A per-account server as the signed-in account sees it for its own credential: never its address or anyone else's state. */
export type McpAccountServer = {
  serverId: string
  name: string
  authKind: Exclude<McpAuthKind, 'none'>
  enabled: boolean
  /** The server's revision as this view saw it: a credential save names it, and one entered for an earlier revision
   * (an Administrator changed the server meanwhile) is refused. */
  revision: number
  /** This account's own credential: whether one is stored, its header names (static headers) and when it was entered. */
  credential: { configured: boolean; headerNames: string[]; updatedAt: string | null }
  /** This account's own sign-in; null unless authKind is oauth. */
  oauth: (Pick<McpOAuthState, 'signedIn' | 'issuer' | 'scope' | 'expiresAt' | 'unavailableReason' | 'pendingFlow' | 'stepUpScope'>) | null
  /** This account's own connection. */
  status: McpServerStatus | null
  lastError: string | null
}

export function readMcpAccountServer(value: unknown, path = 'server'): McpAccountServer {
  const s = record(value, path)
  const authKind = isOneOf(mcpAuthKinds, s.authKind) && s.authKind !== 'none' ? s.authKind : fail(`${path}.authKind`)
  const credential = record(s.credential, `${path}.credential`)
  const configured = flag(credential.configured, `${path}.credential.configured`)
  if (!Array.isArray(credential.headerNames)) fail(`${path}.credential.headerNames`)
  const headerNames = credential.headerNames.map((name, index) => typeof name === 'string' && name.length <= MAX_CREDENTIAL_HEADER_NAME
    && HEADER_NAME_PATTERN.test(name) ? name : fail(`${path}.credential.headerNames[${index}]`))
  if (headerNames.length > 0 && !(configured && authKind === 'headers')) fail(`${path}.credential.headerNames`)
  let oauth: McpAccountServer['oauth'] = null
  if (authKind === 'oauth') {
    const o = record(s.oauth, `${path}.oauth`)
    const pending = o.pendingFlow === null ? null : record(o.pendingFlow, `${path}.oauth.pendingFlow`)
    oauth = {
      signedIn: flag(o.signedIn, `${path}.oauth.signedIn`),
      issuer: optionalText(o.issuer, MAX_ISSUER, `${path}.oauth.issuer`),
      scope: optionalText(o.scope, MAX_SCOPE, `${path}.oauth.scope`),
      expiresAt: optionalTimestamp(o.expiresAt, `${path}.oauth.expiresAt`),
      unavailableReason: o.unavailableReason === null ? null : text(o.unavailableReason, MAX_UNAVAILABLE_REASON, `${path}.oauth.unavailableReason`),
      pendingFlow: pending && {
        flowId: pattern(pending.flowId, UUID_PATTERN, `${path}.oauth.pendingFlow.flowId`),
        expiresAt: timestamp(pending.expiresAt, `${path}.oauth.pendingFlow.expiresAt`),
      },
      stepUpScope: optionalText(o.stepUpScope, MAX_SCOPE, `${path}.oauth.stepUpScope`),
    }
    // Signed in is exactly a stored credential.
    if (oauth.signedIn !== configured) fail(`${path}.oauth.signedIn`)
  } else if (s.oauth !== null) fail(`${path}.oauth`)
  return {
    serverId: pattern(s.serverId, UUID_PATTERN, `${path}.serverId`),
    name: pattern(s.name, MCP_SERVER_NAME_PATTERN, `${path}.name`),
    authKind,
    enabled: flag(s.enabled, `${path}.enabled`),
    revision: count(s.revision, `${path}.revision`),
    credential: { configured, headerNames, updatedAt: optionalTimestamp(credential.updatedAt, `${path}.credential.updatedAt`) },
    oauth,
    status: status(s.status, `${path}.status`),
    lastError: optionalText(s.lastError, MAX_MESSAGE, `${path}.lastError`),
  }
}

/** `GET /api/account/mcp-credentials`: the per-account servers, by name. */
export function readMcpAccountServerList(value: unknown): McpAccountServer[] {
  const body = record(value, 'body')
  if (!Array.isArray(body.servers)) fail('servers')
  const servers = body.servers.map((item, index) => readMcpAccountServer(item, `servers[${index}]`))
  if (new Set(servers.map(server => server.serverId)).size !== servers.length) fail('servers (duplicate serverId)')
  return servers
}

/** `{ server }`: a saved credential or a completed sign-in. */
export function readMcpAccountServerResult(value: unknown, serverId: string): McpAccountServer {
  const server = readMcpAccountServer(record(value, 'body').server)
  return server.serverId === serverId ? server : fail('server.serverId')
}

/** `POST /api/account/mcp-credentials/{id}/oauth/start`; the flow fields are set together, as for the shared sign-in. */
export type McpAccountOAuthStart = { authorizationUrl: string | null; flowId: string | null; expiresAt: string | null; server: McpAccountServer }
export function readMcpAccountOAuthStart(value: unknown, serverId: string): McpAccountOAuthStart {
  const body = record(value, 'body')
  const server = readMcpAccountServerResult(value, serverId)
  const authorizationUrl = body.authorizationUrl === null ? null : browserUrl(body.authorizationUrl, MAX_AUTHORIZATION_URL, 'authorizationUrl')
  const flowId = body.flowId === null ? null : pattern(body.flowId, UUID_PATTERN, 'flowId')
  const expiresAt = optionalTimestamp(body.expiresAt, 'expiresAt')
  if ((authorizationUrl === null) !== (flowId === null)) fail('flowId')
  if ((authorizationUrl === null) !== (expiresAt === null)) fail('expiresAt')
  return { authorizationUrl, flowId, expiresAt, server }
}

/** The `PUT /api/account/mcp-credentials/{id}` body for a typed credential, or the problem with it. */
export function mcpAccountCredentialBody(authKind: 'headers' | 'bearer', token: string, headers: CredentialHeaderDraft[]):
  { body: Record<string, unknown> } | { error: string } {
  if (authKind === 'bearer') {
    if (token.length === 0) return { error: 'Enter your token.' }
    if (token.length > MAX_CREDENTIAL_TOKEN || !VISIBLE_ASCII.test(token))
      return { error: `The token is 1–${MAX_CREDENTIAL_TOKEN.toLocaleString('en-US')} ASCII characters without spaces or line breaks.` }
    return { body: { token } }
  }
  const problem = credentialHeadersError(headers, mcpReservedHeader, 'The MCP transport')
  return problem ? { error: problem } : { body: { headers: credentialHeaderMap(headers) } }
}

/** `GET /api/mcp/servers`, for Administrators. Names are unique on the instance (they are the tool prefix). */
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
    kind: toolKind(t, path),
    harnessName: t.harnessName === null ? null : pattern(t.harnessName, HARNESS_NAME_PATTERN, `${path}.harnessName`),
    ...readDefinition(t, path),
    definitionSha256,
    pendingDefinition,
    pendingSha256,
    defaultEnabled: flag(t.defaultEnabled, `${path}.defaultEnabled`),
    readOnly: flag(t.readOnly, `${path}.readOnly`),
    awaitingApproval: flag(t.awaitingApproval, `${path}.awaitingApproval`),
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
  // Absent from servers older than the field.
  return { server, tools: readTools(body.tools, 'tools'), error: body.error === undefined ? null : optionalText(body.error, MAX_MESSAGE, 'error') }
}

/**
 * What a finished Test or Refresh tells the Administrator: a success notice, or the failure when the server's own
 * status does not already show it (`lastError`, in the Connection section). A server that is off (`disabled`) can be
 * tested; it stays off, and its `lastError` is then the failed attempt's.
 */
export function mcpConnectionOutcome(kind: 'test' | 'refresh', result: McpConnectionResult): { notice: string | null; error: string | null } {
  const { server } = result
  const reached = result.error === null && (server.status === 'connected' || (server.status === 'disabled' && server.lastError === null))
  if (!reached) return { notice: null, error: result.error !== null && server.lastError === null ? result.error : null }
  const tools = `${toolCount(listedMcpTools(result.tools).length)} listed`
  const off = server.status === 'disabled' ? ' It is still off.' : ''
  return { notice: `${server.name}: ${kind === 'test' ? `connected, ${tools}` : `tool list refreshed, ${tools}`}.${off}`, error: null }
}

/**
 * What follows a saved server without another click: `test` after a new server or a change to what the connection
 * uses (URL, transport, authentication, credential, private-network allowance), `sign-in` when that leaves an oauth
 * server signed out, nothing after any other change or for a server that is off. The follow-up reads; the save stays the
 * edit's one revision.
 */
export function mcpSaveFollowUp(draft: McpServerDraft, saved: McpServer | null, result: McpServer): 'test' | 'sign-in' | null {
  if (!result.enabled) return null
  const connectionChanged = saved === null || result.url !== saved.url || result.transport !== saved.transport
    || result.authKind !== saved.authKind || result.allowPrivateNetwork !== saved.allowPrivateNetwork
    || mcpEffectiveCredentialAction(draft, saved) !== 'keep' || result.credentialMode !== (saved?.credentialMode ?? 'shared')
  if (!connectionChanged) return null
  // A per-account server is tested with the Administrator's own credential, entered in Account, not here.
  if (result.accountCredentials !== null) return result.accountCredentials.own ? 'test' : null
  return result.oauth !== null && !result.oauth.signedIn ? 'sign-in' : 'test'
}

/** The notice for a saved server. A following test replaces it with `mcpSavedTestOutcome` when it ends. */
export function mcpSavedNotice(created: boolean, server: McpServer, followUp: 'test' | 'sign-in' | null): string {
  const saved = created ? `${server.name} added.` : `${server.name}: settings saved.`
  if (followUp === 'test') return saved
  if (followUp === 'sign-in') return server.oauth?.redirectUri == null ? `${saved} Sign-in is unavailable; the Sign-in section below says why.`
    : `${saved} Sign in below to ${created ? 'list' : 'use'} its tools.`
  if (server.accountCredentials !== null && !server.accountCredentials.own)
    return `${saved} Each account now enters its own credential in Account → MCP servers. Enter yours there, then test the connection to list its tools.`
  return created ? `${saved} Test the connection to list its tools.` : saved
}

/** The outcome of the test that follows a save: the save is confirmed either way, and a failed test says why. */
export function mcpSavedTestOutcome(created: boolean, result: McpConnectionResult): { notice: string; error: string | null } {
  const { server } = result
  const saved = created ? `${server.name} added.` : `${server.name}: settings saved.`
  const outcome = mcpConnectionOutcome('test', result)
  if (outcome.notice !== null) return { notice: `${saved} Connection test: ${outcome.notice.slice(server.name.length + 2)}`, error: null }
  return { notice: saved, error: outcome.error ?? `The connection test failed${server.lastError ? `: ${server.lastError}` : '.'} Check the URL and authentication below, then test again.` }
}

/** `POST .../oauth/start`. All three flow fields are set together; null means the server connected without a browser step. */
export type McpOAuthStartResult = { authorizationUrl: string | null; flowId: string | null; expiresAt: string | null; server: McpServer }

export function readMcpOAuthStart(value: unknown, serverId: string): McpOAuthStartResult {
  const body = record(value, 'body')
  const server = readMcpServer(body.server)
  if (server.id !== serverId) fail('server.id')
  const authorizationUrl = body.authorizationUrl === null ? null : browserUrl(body.authorizationUrl, MAX_AUTHORIZATION_URL, 'authorizationUrl')
  const flowId = body.flowId === null ? null : pattern(body.flowId, UUID_PATTERN, 'flowId')
  const expiresAt = optionalTimestamp(body.expiresAt, 'expiresAt')
  if ((authorizationUrl === null) !== (flowId === null)) fail('flowId')
  if ((authorizationUrl === null) !== (expiresAt === null)) fail('expiresAt')
  return { authorizationUrl, flowId, expiresAt, server }
}

/** `{ server }`: `oauth/complete` and `oauth/sign-out`. */
export function readMcpServerResult(value: unknown, serverId: string): McpServer {
  const server = readMcpServer(record(value, 'body').server)
  return server.id === serverId ? server : fail('server.id')
}

function readPrompt(value: unknown, path: string): McpPrompt {
  const p = record(value, path)
  return {
    name: text(p.name, MAX_PROMPT_NAME, `${path}.name`),
    title: optionalText(p.title, MAX_PROMPT_TITLE, `${path}.title`),
    description: optionalText(p.description, MAX_PROMPT_DESCRIPTION, `${path}.description`),
    arguments: readMcpPromptArguments(p.arguments, `${path}.arguments`, true),
    commandName: p.commandName === null ? null : pattern(p.commandName, COMMAND_NAME_PATTERN, `${path}.commandName`),
    commandError: optionalText(p.commandError, MAX_COMMAND_ERROR, `${path}.commandError`),
    firstSeenAt: timestamp(p.firstSeenAt, `${path}.firstSeenAt`),
    lastSeenAt: timestamp(p.lastSeenAt, `${path}.lastSeenAt`),
    removedAt: optionalTimestamp(p.removedAt, `${path}.removedAt`),
  }
}

/** `GET /api/mcp/servers/{id}/prompts`: present prompts first, then removed ones. */
export function readMcpPromptList(value: unknown): McpPrompt[] {
  const body = record(value, 'body')
  if (!Array.isArray(body.prompts)) fail('prompts')
  const prompts = body.prompts.map((item, index) => readPrompt(item, `prompts[${index}]`))
  if (new Set(prompts.map(prompt => prompt.name)).size !== prompts.length) fail('prompts (duplicate name)')
  const firstRemoved = prompts.findIndex(prompt => prompt.removedAt !== null)
  if (firstRemoved >= 0 && prompts.slice(firstRemoved).some(prompt => prompt.removedAt === null)) fail('prompts (order)')
  return prompts
}

// ---- Settings: the server form ----

export type McpServerDraft = {
  name: string
  url: string
  transport: McpTransport
  authKind: McpAuthKind
  allowPrivateNetwork: boolean
  trustAnnotations: boolean
  defaultEnabled: boolean
  offerPrompts: boolean
  connectTimeoutSeconds: string
  callTimeoutSeconds: string
  resultModelBytes: string
  /** Only meaningful for a saved server whose stored credential belongs to `authKind`. For oauth, `remove`
   * deletes the stored pre-registered client; typing a client replaces it. */
  credentialAction: CredentialAction
  headers: CredentialHeaderDraft[]
  token: string
  /** oauth: an optional pre-registered client. Write-only like every credential; empty means none typed. */
  clientId: string
  clientSecret: string
  credentialMode: McpCredentialMode
}
export type McpServerField = 'name' | 'url' | 'transport' | 'authKind' | 'credential' | 'connectTimeoutSeconds' | 'callTimeoutSeconds'
  | 'resultModelBytes' | 'allowPrivateNetwork'
export type McpServerDraftErrors = Partial<Record<McpServerField, string>>

export const emptyMcpServerDraft = (): McpServerDraft => ({
  name: '', url: '', transport: 'auto', authKind: 'none', allowPrivateNetwork: false, trustAnnotations: false, defaultEnabled: false,
  offerPrompts: true, connectTimeoutSeconds: String(MCP_DEFAULT_CONNECT_TIMEOUT_SECONDS), callTimeoutSeconds: String(MCP_DEFAULT_CALL_TIMEOUT_SECONDS),
  resultModelBytes: String(MCP_DEFAULT_RESULT_MODEL_BYTES), credentialAction: 'replace', headers: emptyCredentialHeaders(), token: '',
  clientId: '', clientSecret: '', credentialMode: 'shared',
})

/** The edit form of a saved server. Secrets are write-only: the draft never holds a saved value. */
export const mcpServerDraft = (server: McpServer): McpServerDraft => ({
  name: server.name, url: server.url, transport: server.transport, authKind: server.authKind,
  allowPrivateNetwork: server.allowPrivateNetwork, trustAnnotations: server.trustAnnotations, defaultEnabled: server.defaultEnabled,
  offerPrompts: server.offerPrompts, connectTimeoutSeconds: String(server.connectTimeoutSeconds), callTimeoutSeconds: String(server.callTimeoutSeconds),
  resultModelBytes: String(server.resultModelBytes),
  credentialAction: server.credential.configured ? 'keep' : 'replace',
  headers: server.credential.headerNames.length > 0 ? server.credential.headerNames.map(name => ({ name, value: '' })) : emptyCredentialHeaders(),
  token: '', clientId: '', clientSecret: '', credentialMode: server.credentialMode,
})

export const mcpAuthNeedsSecret = (kind: McpAuthKind) => kind === 'headers' || kind === 'bearer'

/** The credential action this draft submits: a stored credential of another kind cannot be kept. */
export function mcpEffectiveCredentialAction(draft: McpServerDraft, saved: McpServer | null): CredentialAction {
  const stored = saved !== null && saved.credential.configured
  if (draft.authKind === 'oauth') {
    // The pre-registered client is optional: a typed client replaces any stored credential; otherwise a stored
    // client is kept unless removed, and a static credential of another kind is removed.
    if (draft.clientId.length > 0 || draft.clientSecret.length > 0) return 'replace'
    if (stored && saved.authKind === 'oauth') return draft.credentialAction === 'remove' ? 'remove' : 'keep'
    return stored ? 'remove' : 'keep'
  }
  if (!mcpAuthNeedsSecret(draft.authKind)) return stored ? 'remove' : 'keep'
  // A per-account server takes no shared static credential (the server deletes a stored one with the save).
  if (draft.credentialMode === 'per_account') return 'keep'
  if (!stored || saved.authKind !== draft.authKind) return 'replace'
  return draft.credentialAction
}

/**
 * What saving a changed credential mode deletes, said in the form before the save (docs/mcp.md#per-account-credentials);
 * null when the mode is unchanged or nothing is stored that the change would delete.
 */
export function mcpCredentialModeChangeNote(draft: McpServerDraft, saved: McpServer | null): string | null {
  if (saved === null || draft.credentialMode === saved.credentialMode) return null
  if (draft.credentialMode === 'per_account') {
    const shared = saved.authKind === 'oauth' ? (saved.oauth?.signedIn ? 'the shared sign-in' : null) : saved.credential.configured ? 'the stored shared credential' : null
    return `Saving ${shared ? `deletes ${shared} and ` : ''}closes every account’s connection to this server. From then on each account uses only the credential it enters for itself in Account → MCP servers; until it does, the server shows as needing its sign-in and its tools are not offered to that account’s runs.${saved.authKind === 'oauth' && saved.credential.configured ? ' The pre-registered client stays.' : ''}`
  }
  const accounts = saved.accountCredentials?.count ?? 0
  return `Saving deletes the credential ${accounts === 1 ? 'the 1 account' : `each of the ${accounts} accounts`} entered for this server${accounts === 0 ? ' (none has yet)' : ''} and closes every account’s connection. Every account then uses the one shared credential you ${draft.authKind === 'oauth' ? 'sign in with below' : 'enter here'}.`
}

/** While a server stays per-account: a change that deletes every account's own credential for it, or null. */
export function mcpAccountCredentialsLostNote(draft: McpServerDraft, saved: McpServer | null): string | null {
  if (saved === null || saved.credentialMode !== 'per_account' || draft.credentialMode !== 'per_account') return null
  const what = draft.url.trim() !== saved.url ? 'the URL' : draft.authKind !== saved.authKind ? 'the method'
    : draft.authKind === 'oauth' && mcpEffectiveCredentialAction(draft, saved) !== 'keep' ? 'the pre-registered client' : null
  if (what === null) return null
  const accounts = saved.accountCredentials?.count ?? 0
  return `Changing ${what} deletes the credential ${accounts === 1 ? 'the 1 account has' : `the ${accounts} accounts have`} entered for this server: a personal credential is only ever sent where, and as what, its owner entered it for. Each account enters it again in Account → MCP servers.`
}

const integerText = /^\d{1,9}$/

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
  else if (url.includes('#')) errors.url = 'Remove the #fragment; the server URL cannot have one.'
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
  if (draft.credentialMode === 'per_account' && draft.authKind === 'none')
    errors.authKind = 'Per-account credentials need a method: with None there is no credential for an account to enter.'
  if (mcpEffectiveCredentialAction(draft, saved) === 'replace') {
    if (draft.authKind === 'oauth') {
      if (draft.clientId.length === 0) errors.credential = 'Enter the client ID that goes with this client secret.'
      else if (draft.clientId.length > MCP_MAX_CLIENT_ID || !VISIBLE_ASCII.test(draft.clientId))
        errors.credential = `The client ID is 1–${MCP_MAX_CLIENT_ID} ASCII characters without spaces.`
      else if (draft.clientSecret.length > MCP_MAX_CLIENT_SECRET || (draft.clientSecret.length > 0 && !VISIBLE_ASCII.test(draft.clientSecret)))
        errors.credential = `The client secret is up to ${MCP_MAX_CLIENT_SECRET} ASCII characters without spaces.`
    } else if (draft.authKind === 'bearer') {
      if (draft.token.length === 0) errors.credential = 'Enter the bearer token.'
      else if (draft.token.length > MAX_CREDENTIAL_TOKEN || !VISIBLE_ASCII.test(draft.token))
        errors.credential = `The token is 1–${MAX_CREDENTIAL_TOKEN.toLocaleString('en-US')} ASCII characters without spaces or line breaks.`
    } else if (draft.authKind === 'headers') {
      const headers = credentialHeadersError(draft.headers, mcpReservedHeader, 'The MCP transport')
      if (headers) errors.credential = headers
    }
  }
  return errors
}

/** `POST /api/mcp/servers` (saved null) or `PUT /api/mcp/servers/{id}` for a valid draft. */
export function mcpServerRequestBody(draft: McpServerDraft, saved: McpServer | null): Record<string, unknown> {
  const action = mcpEffectiveCredentialAction(draft, saved)
  const credential = action !== 'replace' ? { action }
    : draft.authKind === 'oauth' ? { action, clientId: draft.clientId, ...(draft.clientSecret.length > 0 ? { clientSecret: draft.clientSecret } : {}) }
      : draft.authKind === 'bearer' ? { action, token: draft.token }
        : { action, headers: credentialHeaderMap(draft.headers) }
  const body: Record<string, unknown> = {
    ...(saved === null ? { name: draft.name } : { expectedRevision: saved.revision }),
    url: draft.url.trim(), transport: draft.transport, authKind: draft.authKind,
    allowPrivateNetwork: draft.allowPrivateNetwork, trustAnnotations: draft.trustAnnotations, defaultEnabled: draft.defaultEnabled,
    offerPrompts: draft.offerPrompts, connectTimeoutSeconds: Number(draft.connectTimeoutSeconds), callTimeoutSeconds: Number(draft.callTimeoutSeconds),
    resultModelBytes: Number(draft.resultModelBytes), credentialMode: draft.credentialMode,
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
    || draft.defaultEnabled !== base.defaultEnabled || draft.offerPrompts !== base.offerPrompts || draft.connectTimeoutSeconds !== base.connectTimeoutSeconds
    || draft.callTimeoutSeconds !== base.callTimeoutSeconds || draft.resultModelBytes !== base.resultModelBytes
    || draft.credentialMode !== base.credentialMode
    || mcpEffectiveCredentialAction(draft, saved) !== 'keep'
}

/** The form that was started from `base` may go on from `next`: a newer save changed nothing the form edits (the server's switch, for one). */
export const mcpServerFormUnaffected = (base: McpServer, next: McpServer) => !mcpServerDraftChanged(mcpServerDraft(next), base)
  && base.credential.configured === next.credential.configured
  && base.credential.headerNames.join('\n') === next.credential.headerNames.join('\n')

/** What the switch of a server says after it was used. */
export const mcpSwitchedNotice = (server: McpServer) => server.enabled ? `${server.name} is on.`
  : `${server.name} is off for every account. Its settings and what each conversation chose are kept.`

const serverFields: readonly McpServerField[] = ['name', 'url', 'transport', 'authKind', 'credential', 'connectTimeoutSeconds',
  'callTimeoutSeconds', 'resultModelBytes', 'allowPrivateNetwork']
/** The form field a `400 { error, field }` names (`credential.token` → credential), or null for a form-level error. */
export function mcpServerErrorField(failure: unknown): McpServerField | null {
  const field = badRequestField(failure)?.split('.')[0]
  return field !== undefined && (serverFields as readonly string[]).includes(field) ? field as McpServerField : null
}

// ---- Presentation ----

const statusLabels: Record<McpServerStatus, string> = {
  connected: 'Connected', connecting: 'Connecting', failed: 'Failed', sign_in_required: 'Sign-in required', disabled: 'Off',
}
export const mcpStatusLabel = (value: McpServerStatus | null) => value === null ? 'Not checked' : statusLabels[value]
/** The shared status-chip tone. */
export function mcpStatusTone(value: McpServerStatus | null): '' | 'reachable' | 'checking' | 'unavailable' {
  if (value === 'connected') return 'reachable'
  if (value === 'connecting' || value === 'sign_in_required') return 'checking'
  return value === 'failed' ? 'unavailable' : ''
}
export const mcpTransportLabels: Record<McpTransport, string> = { auto: 'Auto', streamable_http: 'Streamable HTTP', sse: 'Legacy SSE' }

/** "Prompts, resources" from the capabilities the server advertised. */
export function mcpCapabilityLabel(value: McpCapabilities | null): string {
  if (value === null) return 'Not connected yet'
  const offered = [value.prompts && 'Prompts', value.resources && 'Resources', value.completions && 'Completions'].filter(Boolean)
  return offered.length === 0 ? 'Tools only' : offered.join(', ')
}
/** "12 resources · 3 templates", or "500+ resources · 20+ templates" when the listing stopped at Harness's bound. */
export function mcpResourceCountLabel(counts: McpResourceCounts): string {
  const more = counts.complete ? '' : '+'
  return `${counts.count}${more} resource${counts.count === 1 && counts.complete ? '' : 's'} · ${counts.templateCount}${more} template${counts.templateCount === 1 && counts.complete ? '' : 's'}`
}
export const isMcpResourceTool = (tool: { kind: McpToolKind }) => tool.kind !== 'tool'
export const mcpResourceToolSummary = (kind: Exclude<McpToolKind, 'tool'>) => kind === 'resource_read'
  ? 'Defined by Harness: lets the model read one of this server’s resources by URI.'
  : 'Defined by Harness: lets the model list this server’s resources and resource templates.'

/** Use the same disclosure rule in the conversation picker and the administrator's tool list. */
export const mcpLongToolDescription = (description: string) => description.length > 240 || description.includes('\n')

/** Tools shown in Settings: removed tools are never advertised and are hidden. */
export const listedMcpTools = (tools: readonly McpTool[]) => tools.filter(tool => tool.removedAt === null)

/** What new conversations get from this server's defaults. */
export function mcpDefaultTotals(tools: readonly McpTool[]): McpTotals {
  const shown = listedMcpTools(tools).filter(tool => tool.defaultEnabled && tool.schemaError === null && !tool.awaitingApproval)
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

// ---- Conversation selection panel ----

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
/** An Administrator switched the server off or removed it: nothing of it can be switched on (the server refuses it).
 * What the conversation chose of a removed one can still be cleared; of one that is off it stays for when it is on again. */
export const mcpServerFenced = (server: McpConversationServer) => server.status === 'disabled'

/** The per-server "All" and "None" shortcuts: every listed tool's checkbox. */
export function withAllMcpTools(draft: McpSelectionDraft, server: McpConversationServer, enabled: boolean): McpSelectionDraft {
  return { ...draft, [server.serverId]: { ...entry(draft, server), tools: Object.fromEntries(server.tools.map(tool => [tool.name, enabled])) } }
}

/** A tool reaches the model when its server is on, it is checked, and nothing makes it unavailable. */
export function mcpServerTotals(draft: McpSelectionDraft, server: McpConversationServer): McpTotals & { checkedTools: number } {
  const checked = server.tools.filter(tool => mcpDraftToolEnabled(draft, server, tool))
  // A per-account server offers nothing to an account that has not entered its own credential (the server decides the same).
  const effective = mcpDraftServerEnabled(draft, server) && !mcpNeedsOwnCredential(server) ? checked.filter(tool => tool.unavailableReason === null) : []
  return { checkedTools: checked.length, enabledTools: effective.length, tokenEstimate: effective.reduce((sum, tool) => sum + tool.tokenEstimate, 0) }
}
export function mcpSelectionTotals(draft: McpSelectionDraft, selection: McpConversationSelection): McpTotals {
  return selection.servers.reduce((sum, server) => {
    const totals = mcpServerTotals(draft, server)
    return { enabledTools: sum.enabledTools + totals.enabledTools, tokenEstimate: sum.tokenEstimate + totals.tokenEstimate }
  }, { enabledTools: 0, tokenEstimate: 0 })
}

/** When a change of the selection takes effect (docs/mcp.md#changes-during-a-run). `contextTokens`: the conversation's prompt, when known. */
export function mcpSelectionEffect(newToolsAt: McpNewToolsAt, contextTokens: number | null): string {
  return `Switched-off tools stop at once. ${newToolsAt === 'next_turn' ? 'New tools are available from the next turn.'
    : `New tools reach the running agent at its next step; its prompt is then read again once${contextTokens === null ? '' : ` (${approximateTokens(contextTokens)})`}.`}`
}

/**
 * The partial `PUT /api/conversations/{id}/mcp` body: changed servers with their changed tools, or null when unchanged.
 * `enabled` is sent only when the switch changed: the server refuses `enabled: true` for a server an Administrator
 * switched off or removed, and unchecking one of its tools must still work.
 */
export function mcpSelectionChanges(selection: McpConversationSelection, draft: McpSelectionDraft):
  { servers: Array<{ serverId: string; enabled?: boolean; tools: Array<{ name: string; enabled: boolean }> }> } | null {
  const servers = selection.servers.flatMap(server => {
    const enabled = mcpDraftServerEnabled(draft, server)
    const tools = server.tools.filter(tool => mcpDraftToolEnabled(draft, server, tool) !== tool.enabled)
      .map(tool => ({ name: tool.name, enabled: !tool.enabled }))
    return enabled !== server.enabled || tools.length > 0
      ? [{ serverId: server.serverId, ...(enabled !== server.enabled ? { enabled } : {}), tools }] : []
  })
  return servers.length > 0 ? { servers } : null
}
