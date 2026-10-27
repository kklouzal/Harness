import type { Attachment } from './appTypes.ts'
import type { FileDiff, FileDiffLine } from './fileToolDiff.ts'
import { ApiError } from './appApi.ts'
import { decodeUploadInventory, MAX_UPLOAD_FILES } from './attachmentUploads.ts'
import { isOneOf, isRecord } from './jsonValues.ts'

// MCP client (review/mcp-20261026/MCP-DESIGN.md, "Server API"): the owner's remote server registry
// (Settings → MCP servers), each conversation's server and tool selection, and phase M3's prompts
// (slash commands), resources (attachments) and completions. Decoders are strict:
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
/** A prompt argument name (server-validated); it is also the `key` of `key=value` in a prompt command. */
const PROMPT_ARGUMENT_PATTERN = /^[A-Za-z0-9_.-]{1,64}$/
/** A command name (server CommandNames). */
const COMMAND_NAME_PATTERN = /^[a-z0-9][a-z0-9_-]{0,31}$/

export const mcpTransports = ['auto', 'streamable_http', 'sse'] as const
export type McpTransport = typeof mcpTransports[number]
const mcpAuthKinds = ['none', 'headers', 'bearer', 'oauth'] as const
export type McpAuthKind = typeof mcpAuthKinds[number]
const mcpServerStatuses = ['connected', 'connecting', 'failed', 'sign_in_required', 'disabled'] as const
/** `last_status`; null until the server is first contacted. */
export type McpServerStatus = typeof mcpServerStatuses[number]
export type McpCredentialAction = 'keep' | 'replace' | 'remove'
/** `tool` is the server's own; the resource kinds are Harness-defined tools over the server's resources. */
const mcpToolKinds = ['tool', 'resource_read', 'resource_list'] as const
export type McpToolKind = typeof mcpToolKinds[number]
/** The fixed tool names of Harness's resource tools. */
const resourceToolNames: Record<Exclude<McpToolKind, 'tool'>, string> = { resource_read: 'harness:read_resource', resource_list: 'harness:list_resources' }

// Contract bounds (MCP-DESIGN.md Storage).
const MCP_DEFAULT_CONNECT_TIMEOUT_SECONDS = 30
const MCP_DEFAULT_CALL_TIMEOUT_SECONDS = 120
export const MCP_MAX_CALL_TIMEOUT_SECONDS = 900
// Server limits (McpEndpoints validation): connect 1-300 s, model-facing result 1 KiB-256 KiB.
const MCP_MAX_CONNECT_TIMEOUT_SECONDS = 300
const MCP_MIN_RESULT_MODEL_BYTES = 1_024
const MCP_MAX_RESULT_MODEL_BYTES = 262_144
const MCP_DEFAULT_RESULT_MODEL_BYTES = 32_768
const MCP_MAX_TOOL_DESCRIPTION = 10_000
const MCP_MAX_INSTRUCTIONS_BYTES = 2_048
// Display and input bounds of this page; the server validates its own limits and reports `field`.
const MAX_TOOL_NAME = 256
const MAX_TITLE = 1_000
const MAX_MESSAGE = 4_000
const MAX_URL = 2_048
const MAX_INFO = 256
// Prompt, resource and completion bounds (the M3 wire contract); titles without a stated bound use MAX_TITLE.
const MAX_PROMPT_NAME = 256
const MAX_PROMPT_TITLE = 200
const MAX_PROMPT_DESCRIPTION = 2_000
const MAX_PROMPT_ARGUMENTS = 32
const MAX_ARGUMENT_NAME = 64
const MAX_ARGUMENT_DESCRIPTION = 1_000
const MAX_COMMAND_ERROR = 1_000
const MAX_RESOURCE_NAME = 256
const MAX_RESOURCE_DESCRIPTION = 2_000
const MAX_MIME_TYPE = 200
/** Variables are bounded by their template (`{a,b}` spends at least two characters per name). */
const MAX_TEMPLATE_VARIABLES = MAX_URL / 2
const MAX_CURSOR = 8_192
const MAX_COMPLETION_VALUES = 100
const MAX_COMPLETION_VALUE = 1_000
export const MCP_MAX_HEADER_NAME = 256
export const MCP_MAX_SECRET = 16_384
/** UI refresh cadence while the registry reports a connection attempt or a sign-in in progress. */
export const MCP_STATUS_POLL_MILLISECONDS = 2_000
/** Completion requests wait this long after the last keystroke. */
export const MCP_COMPLETION_DEBOUNCE_MILLISECONDS = 250
/** Suggestions shown at once. */
export const MCP_MAX_SUGGESTIONS = 10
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
/** What the server advertised at its last connection. */
export type McpCapabilities = { prompts: boolean; resources: boolean; completions: boolean }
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
  kind: McpToolKind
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
  capabilities: McpCapabilities | null
  offerPrompts: boolean
  tools: McpConversationTool[]
}
export type McpConversationSelection = {
  /** A subagent child shows its parent's selection, which it cannot change. */
  readOnly: boolean
  servers: McpConversationServer[]
  totals: McpTotals
}
export type McpTotals = { enabledTools: number; tokenEstimate: number }

export type McpPromptArgument = { name: string; title: string | null; description: string | null; required: boolean }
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
/** A slash command's MCP prompt (`GET /api/commands`, source `mcp`). */
export type McpCommandPrompt = { serverId: string; serverName: string; prompt: string; arguments: McpPromptArgument[]; completions: boolean }
export type McpResource = { uri: string; name: string; title: string | null; description: string | null; mimeType: string | null; size: number | null }
export type McpResourceTemplate = {
  uriTemplate: string
  name: string
  title: string | null
  description: string | null
  mimeType: string | null
  /** The RFC 6570 variable names, in order. */
  variables: string[]
}
/** One page of a server's resources and templates; either may be empty. */
export type McpResourcePage = { serverId: string; resources: McpResource[]; templates: McpResourceTemplate[]; nextCursor: string | null }
export type McpCompletionRef = { type: 'prompt'; name: string } | { type: 'resource_template'; uri: string }
/** `POST /api/conversations/{id}/mcp/complete`: suggestions for one argument's value. */
export type McpCompletionRequest = {
  serverId: string
  ref: McpCompletionRef
  argument: string
  value: string
  /** The other arguments already entered, or null when there are none. */
  context: Record<string, string> | null
}
export type McpCompletion = { values: string[]; total: number | null; hasMore: boolean }
/** `POST /api/conversations/{id}/mcp/resources/attach`: a resource, or a template with its variables. */
export type McpAttachRequest = { serverId: string; uri: string } | { serverId: string; template: string; arguments: Record<string, string> }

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
const optionalCount = (value: unknown, path: string): number | null => value === null ? null : count(value, path)
const array = (value: unknown, maximum: number, path: string): unknown[] => Array.isArray(value) && value.length <= maximum ? value : fail(path)

function capabilities(value: unknown, path: string): McpCapabilities | null {
  if (value === null) return null
  const c = record(value, path)
  return { prompts: flag(c.prompts, `${path}.prompts`), resources: flag(c.resources, `${path}.resources`), completions: flag(c.completions, `${path}.completions`) }
}

/** A tool's kind; Harness's resource tools carry their fixed names and are always read-only. */
function toolKind(t: Record<string, unknown>, path: string): McpToolKind {
  const kind = isOneOf(mcpToolKinds, t.kind) ? t.kind : fail(`${path}.kind`)
  if (kind !== 'tool' && t.name !== resourceToolNames[kind]) fail(`${path}.name`)
  if (kind !== 'tool' && t.readOnly !== true) fail(`${path}.readOnly`)
  return kind
}
const utf8Bytes = (value: string) => new TextEncoder().encode(value).length

function webUrl(value: unknown, path: string): string {
  if (typeof value !== 'string' || value.length > MAX_URL) fail(path)
  let protocol: string
  try { protocol = new URL(value).protocol } catch { fail(path) }
  return protocol === 'https:' || protocol === 'http:' ? value : fail(path)
}

// WHATWG URL hostnames: lowercased, IPv4 normalized (127.1 → 127.0.0.1), IPv6 bracketed.
const LOOPBACK_HOSTS: ReadonlySet<string> = new Set(['localhost', '127.0.0.1', '[::1]'])

/**
 * A page the user may open from an MCP flow (an OAuth authorization URL, a URL-mode elicitation): absolute
 * `https:`, or `http:` on a loopback host only. Anything else, including other schemes, is never opened.
 */
export function mcpBrowserUrl(value: string): URL | null {
  let url: URL
  try { url = new URL(value) } catch { return null }
  if (url.protocol === 'https:') return url
  return url.protocol === 'http:' && LOOPBACK_HOSTS.has(url.hostname) ? url : null
}

function browserUrl(value: unknown, maximum: number, path: string): string {
  return typeof value === 'string' && value.length <= maximum && mcpBrowserUrl(value) !== null ? value : fail(path)
}

/**
 * Opens an MCP page in a new tab without an opener or referrer, after re-validating its scheme here (the
 * server already did). Only ever called from an explicit user action; nothing is fetched before it.
 * Returns false (and opens nothing) for a URL that fails validation.
 */
export function openMcpBrowserPage(value: string): boolean {
  const url = mcpBrowserUrl(value)
  if (url === null) return false
  window.open(url.href, '_blank', 'noopener,noreferrer')
  return true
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
  const headerNames = credential.headerNames.map((name, index) => typeof name === 'string' && name.length <= MCP_MAX_HEADER_NAME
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
  return {
    id: pattern(s.id, UUID_PATTERN, `${path}.id`),
    name: pattern(s.name, MCP_SERVER_NAME_PATTERN, `${path}.name`),
    url: webUrl(s.url, `${path}.url`),
    transport: isOneOf(mcpTransports, s.transport) ? s.transport : fail(`${path}.transport`),
    authKind,
    credential: { configured, headerNames },
    oauth: readOAuthState(s.oauth, authKind, `${path}.oauth`),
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
    kind: toolKind(t, path),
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

function readConversationTool(value: unknown, path: string): McpConversationTool {
  const t = record(value, path)
  return {
    name: text(t.name, MAX_TOOL_NAME, `${path}.name`),
    kind: toolKind(t, path),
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
      capabilities: capabilities(s.capabilities, `${path}.capabilities`),
      offerPrompts: flag(s.offerPrompts, `${path}.offerPrompts`),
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

/** Prompt arguments: declared order, unique names. A command's arguments match the `key=value` grammar; the
 * prompt list also shows prompts that cannot be offered, whose names may not (`loose`). */
function readMcpPromptArguments(value: unknown, path: string, loose = false): McpPromptArgument[] {
  const items = array(value, MAX_PROMPT_ARGUMENTS, path).map((item, index): McpPromptArgument => {
    const a = record(item, `${path}[${index}]`)
    return {
      name: loose ? text(a.name, MAX_ARGUMENT_NAME, `${path}[${index}].name`) : pattern(a.name, PROMPT_ARGUMENT_PATTERN, `${path}[${index}].name`),
      title: optionalText(a.title, MAX_TITLE, `${path}[${index}].title`),
      description: optionalText(a.description, MAX_ARGUMENT_DESCRIPTION, `${path}[${index}].description`),
      required: flag(a.required, `${path}[${index}].required`),
    }
  })
  if (new Set(items.map(item => item.name)).size !== items.length) fail(`${path} (duplicate name)`)
  return items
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

/** A listed command's `mcp` metadata (non-null exactly for source `mcp`). */
export function readMcpCommandPrompt(value: unknown, path = 'mcp'): McpCommandPrompt {
  const m = record(value, path)
  return {
    serverId: pattern(m.serverId, UUID_PATTERN, `${path}.serverId`),
    serverName: pattern(m.serverName, MCP_SERVER_NAME_PATTERN, `${path}.serverName`),
    prompt: text(m.prompt, MAX_PROMPT_NAME, `${path}.prompt`),
    arguments: readMcpPromptArguments(m.arguments, `${path}.arguments`),
    completions: flag(m.completions, `${path}.completions`),
  }
}

/** `GET /api/conversations/{id}/mcp/resources?serverId=…`: one page, for the requested server. */
export function readMcpResourcePage(value: unknown, serverId: string): McpResourcePage {
  const body = record(value, 'body')
  if (pattern(body.serverId, UUID_PATTERN, 'serverId').toLowerCase() !== serverId.toLowerCase()) fail('serverId')
  if (!Array.isArray(body.resources)) fail('resources')
  if (!Array.isArray(body.templates)) fail('templates')
  const resources = body.resources.map((item, index): McpResource => {
    const path = `resources[${index}]`
    const r = record(item, path)
    return {
      uri: text(r.uri, MAX_URL, `${path}.uri`),
      name: text(r.name, MAX_RESOURCE_NAME, `${path}.name`),
      title: optionalText(r.title, MAX_TITLE, `${path}.title`),
      description: optionalText(r.description, MAX_RESOURCE_DESCRIPTION, `${path}.description`),
      mimeType: optionalText(r.mimeType, MAX_MIME_TYPE, `${path}.mimeType`),
      size: optionalCount(r.size, `${path}.size`),
    }
  })
  const templates = body.templates.map((item, index): McpResourceTemplate => {
    const path = `templates[${index}]`
    const t = record(item, path)
    const variables = array(t.variables, MAX_TEMPLATE_VARIABLES, `${path}.variables`)
      .map((name, position) => text(name, MAX_URL, `${path}.variables[${position}]`))
    if (new Set(variables).size !== variables.length) fail(`${path}.variables (duplicate name)`)
    return {
      uriTemplate: text(t.uriTemplate, MAX_URL, `${path}.uriTemplate`),
      name: text(t.name, MAX_RESOURCE_NAME, `${path}.name`),
      title: optionalText(t.title, MAX_TITLE, `${path}.title`),
      description: optionalText(t.description, MAX_RESOURCE_DESCRIPTION, `${path}.description`),
      mimeType: optionalText(t.mimeType, MAX_MIME_TYPE, `${path}.mimeType`),
      variables,
    }
  })
  return { serverId, resources, templates, nextCursor: body.nextCursor === null ? null : text(body.nextCursor, MAX_CURSOR, 'nextCursor') }
}

/** `POST …/mcp/resources/attach` (201): the staged attachments, in the upload path's shape. */
export function readMcpAttachResult(value: unknown): Attachment[] {
  const body = record(value, 'body')
  if (!Array.isArray(body.attachments) || body.attachments.length === 0 || body.attachments.length > MAX_UPLOAD_FILES) fail('attachments')
  return decodeUploadInventory(body.attachments)
}

/** `POST …/mcp/complete`. */
export function readMcpCompletion(value: unknown): McpCompletion {
  const body = record(value, 'body')
  return {
    values: array(body.values, MAX_COMPLETION_VALUES, 'values').map((item, index) =>
      typeof item === 'string' && item.length <= MAX_COMPLETION_VALUE ? item : fail(`values[${index}]`)),
    total: optionalCount(body.total, 'total'),
    hasMore: flag(body.hasMore, 'hasMore'),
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
  prompts: (id: string) => `/api/mcp/servers/${encodeURIComponent(id)}/prompts`,
  conversation: (conversationId: string) => `/api/conversations/${encodeURIComponent(conversationId)}/mcp`,
  resources: (conversationId: string, serverId: string, cursor: string | null) =>
    `/api/conversations/${encodeURIComponent(conversationId)}/mcp/resources?serverId=${encodeURIComponent(serverId)}${cursor === null ? '' : `&cursor=${encodeURIComponent(cursor)}`}`,
  attachResource: (conversationId: string) => `/api/conversations/${encodeURIComponent(conversationId)}/mcp/resources/attach`,
  complete: (conversationId: string) => `/api/conversations/${encodeURIComponent(conversationId)}/mcp/complete`,
  oauthStart: (id: string) => `/api/mcp/servers/${encodeURIComponent(id)}/oauth/start`,
  oauthComplete: (id: string) => `/api/mcp/servers/${encodeURIComponent(id)}/oauth/complete`,
  oauthSignOut: (id: string) => `/api/mcp/servers/${encodeURIComponent(id)}/oauth/sign-out`,
  elicitation: (conversationId: string, elicitationId: string) =>
    `/api/conversations/${encodeURIComponent(conversationId)}/mcp/elicitations/${encodeURIComponent(elicitationId)}`,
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
  offerPrompts: boolean
  connectTimeoutSeconds: string
  callTimeoutSeconds: string
  resultModelBytes: string
  /** Only meaningful for a saved server whose stored credential belongs to `authKind`. For oauth, `remove`
   * deletes the stored pre-registered client; typing a client replaces it. */
  credentialAction: McpCredentialAction
  headers: McpHeaderDraft[]
  token: string
  /** oauth: an optional pre-registered client. Write-only like every credential; empty means none typed. */
  clientId: string
  clientSecret: string
}
export type McpServerField = 'name' | 'url' | 'transport' | 'authKind' | 'credential' | 'connectTimeoutSeconds' | 'callTimeoutSeconds'
  | 'resultModelBytes' | 'allowPrivateNetwork'
export type McpServerDraftErrors = Partial<Record<McpServerField, string>>

export const emptyMcpServerDraft = (): McpServerDraft => ({
  name: '', url: '', transport: 'auto', authKind: 'none', allowPrivateNetwork: false, trustAnnotations: false, defaultEnabled: false,
  offerPrompts: true, connectTimeoutSeconds: String(MCP_DEFAULT_CONNECT_TIMEOUT_SECONDS), callTimeoutSeconds: String(MCP_DEFAULT_CALL_TIMEOUT_SECONDS),
  resultModelBytes: String(MCP_DEFAULT_RESULT_MODEL_BYTES), credentialAction: 'replace', headers: [{ name: '', value: '' }], token: '',
  clientId: '', clientSecret: '',
})

/** The edit form of a saved server. Secrets are write-only: the draft never holds a saved value. */
export const mcpServerDraft = (server: McpServer): McpServerDraft => ({
  name: server.name, url: server.url, transport: server.transport, authKind: server.authKind,
  allowPrivateNetwork: server.allowPrivateNetwork, trustAnnotations: server.trustAnnotations, defaultEnabled: server.defaultEnabled,
  offerPrompts: server.offerPrompts, connectTimeoutSeconds: String(server.connectTimeoutSeconds), callTimeoutSeconds: String(server.callTimeoutSeconds),
  resultModelBytes: String(server.resultModelBytes),
  credentialAction: server.credential.configured ? 'keep' : 'replace',
  headers: server.credential.headerNames.length > 0 ? server.credential.headerNames.map(name => ({ name, value: '' })) : [{ name: '', value: '' }],
  token: '', clientId: '', clientSecret: '',
})

export const mcpAuthNeedsSecret = (kind: McpAuthKind) => kind === 'headers' || kind === 'bearer'

/** The credential action this draft submits: a stored credential of another kind cannot be kept. */
export function mcpEffectiveCredentialAction(draft: McpServerDraft, saved: McpServer | null): McpCredentialAction {
  const stored = saved !== null && saved.credential.configured
  if (draft.authKind === 'oauth') {
    // The pre-registered client is optional: a typed client replaces any stored credential; otherwise a stored
    // client is kept unless removed, and a static credential of another kind is removed.
    if (draft.clientId.length > 0 || draft.clientSecret.length > 0) return 'replace'
    if (stored && saved.authKind === 'oauth') return draft.credentialAction === 'remove' ? 'remove' : 'keep'
    return stored ? 'remove' : 'keep'
  }
  if (!mcpAuthNeedsSecret(draft.authKind)) return stored ? 'remove' : 'keep'
  if (!stored || saved.authKind !== draft.authKind) return 'replace'
  return draft.credentialAction
}

const integerText = /^\d{1,9}$/
const controlCharacters = /[\u0000-\u001f\u007f]/
/** OAuth client_id and client_secret characters (RFC 6749 Appendix A, VSCHAR). */
const printableAscii = /^[\x20-\x7e]+$/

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
    if (draft.authKind === 'oauth') {
      if (draft.clientId.length === 0) errors.credential = 'Enter the client ID that goes with this client secret.'
      else if (draft.clientId.length > MCP_MAX_CLIENT_ID || !printableAscii.test(draft.clientId))
        errors.credential = `The client ID is 1–${MCP_MAX_CLIENT_ID} printable ASCII characters.`
      else if (draft.clientSecret.length > MCP_MAX_CLIENT_SECRET || (draft.clientSecret.length > 0 && !printableAscii.test(draft.clientSecret)))
        errors.credential = `The client secret is up to ${MCP_MAX_CLIENT_SECRET} printable ASCII characters.`
    } else if (draft.authKind === 'bearer') {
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
    : draft.authKind === 'oauth' ? { action, clientId: draft.clientId, ...(draft.clientSecret.length > 0 ? { clientSecret: draft.clientSecret } : {}) }
      : draft.authKind === 'bearer' ? { action, token: draft.token }
        : { action, headers: Object.fromEntries(draft.headers.map(header => [header.name.trim(), header.value])) }
  const body: Record<string, unknown> = {
    ...(saved === null ? { name: draft.name } : { expectedRevision: saved.revision }),
    url: draft.url.trim(), transport: draft.transport, authKind: draft.authKind,
    allowPrivateNetwork: draft.allowPrivateNetwork, trustAnnotations: draft.trustAnnotations, defaultEnabled: draft.defaultEnabled,
    offerPrompts: draft.offerPrompts, connectTimeoutSeconds: Number(draft.connectTimeoutSeconds), callTimeoutSeconds: Number(draft.callTimeoutSeconds),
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
    || draft.defaultEnabled !== base.defaultEnabled || draft.offerPrompts !== base.offerPrompts || draft.connectTimeoutSeconds !== base.connectTimeoutSeconds
    || draft.callTimeoutSeconds !== base.callTimeoutSeconds || draft.resultModelBytes !== base.resultModelBytes
    || mcpEffectiveCredentialAction(draft, saved) !== 'keep'
}

/** The `field` of a `400 { error, field }` refusal, or null for any other failure. */
function badRequestField(failure: unknown): string | null {
  return failure instanceof ApiError && failure.status === 400 && isRecord(failure.details) && typeof failure.details.field === 'string'
    ? failure.details.field : null
}

const serverFields: readonly McpServerField[] = ['name', 'url', 'transport', 'authKind', 'credential', 'connectTimeoutSeconds',
  'callTimeoutSeconds', 'resultModelBytes', 'allowPrivateNetwork']
/** The form field a `400 { error, field }` names (`credential.token` → credential), or null for a form-level error. */
export function mcpServerErrorField(failure: unknown): McpServerField | null {
  const field = badRequestField(failure)?.split('.')[0]
  return field !== undefined && (serverFields as readonly string[]).includes(field) ? field as McpServerField : null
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

// ---- Completions (composer arguments and resource-template variables) ----

export type McpCompletionView = {
  status: 'idle' | 'loading' | 'loaded' | 'failed'
  /** At most MCP_MAX_SUGGESTIONS; the last ones for the same argument stay shown while the next load. */
  values: string[]
  hasMore: boolean
  error: string | null
}
export type McpSuggestionKeyOutcome = { handled: false } | { handled: true; choose: number | null; dismiss: boolean; step: 1 | -1 | null }

/**
 * Keys an open suggestion list consumes: Up/Down move, Tab takes the active (or first) suggestion, Enter
 * takes only an active one (so Enter still sends the message when none was chosen), Escape closes.
 * IME composition and modified keys are never consumed.
 */
export function mcpSuggestionKey(open: boolean, count: number, activeIndex: number,
  key: { key: string; shiftKey: boolean; modified: boolean; composing: boolean }): McpSuggestionKeyOutcome {
  if (!open || key.composing || key.modified) return { handled: false }
  if (key.key === 'Escape') return { handled: true, choose: null, dismiss: true, step: null }
  if (count === 0 || key.shiftKey) return { handled: false }
  if (key.key === 'ArrowDown' || key.key === 'ArrowUp') return { handled: true, choose: null, dismiss: false, step: key.key === 'ArrowDown' ? 1 : -1 }
  if (key.key === 'Tab') return { handled: true, choose: activeIndex >= 0 ? activeIndex : 0, dismiss: false, step: null }
  if (key.key === 'Enter' && activeIndex >= 0) return { handled: true, choose: activeIndex, dismiss: false, step: null }
  return { handled: false }
}

/** The visible quiet status of a completion read. */
export function mcpCompletionStatus(view: McpCompletionView): string | null {
  if (view.status === 'failed') return `Suggestions unavailable: ${view.error}`
  if (view.status === 'loading' && view.values.length === 0) return 'Loading suggestions…'
  if (view.status === 'loaded' && view.values.length === 0) return 'No suggestions.'
  if (view.hasMore) return 'More matches exist; keep typing to narrow them.'
  return null
}

// ---- Transcript: resource links in MCP tool receipts ----

export type McpResourceLink = { uri: string; name: string | null; title: string | null; description: string | null; mimeType: string | null; size: number | null }
/** Links shown per receipt; the receipt itself is bounded by the server's model-facing result size. */
const MAX_RECEIPT_LINKS = 50
const optionalString = (value: unknown, maximum: number) => typeof value === 'string' && value.length > 0 && value.length <= maximum ? value : null

/**
 * The `resource_link` items of an MCP tool receipt (docs/mcp.md, Results): `{status, server, tool, content, …}`
 * produced for the tool `<server>__…`. This is transcript output, not an API response, so anything that is not
 * such a receipt yields null and a malformed item is skipped rather than failing the row.
 */
export function mcpReceiptResourceLinks(toolName: string | null, output: string): { server: string; links: McpResourceLink[] } | null {
  const prefix = toolName?.split('__', 1)[0]
  if (!toolName || !prefix || prefix === toolName || !MCP_SERVER_NAME_PATTERN.test(prefix)) return null
  let receipt: unknown
  try { receipt = JSON.parse(output) } catch { return null }
  if (!isRecord(receipt) || receipt.server !== prefix || typeof receipt.tool !== 'string' || !Array.isArray(receipt.content)) return null
  const links = receipt.content.flatMap((item): McpResourceLink[] => {
    if (!isRecord(item) || item.type !== 'resource_link' || typeof item.uri !== 'string' || item.uri.length === 0 || item.uri.length > MAX_URL) return []
    return [{
      uri: item.uri,
      name: optionalString(item.name, MAX_RESOURCE_NAME),
      title: optionalString(item.title, MAX_TITLE),
      description: optionalString(item.description, MAX_RESOURCE_DESCRIPTION),
      mimeType: optionalString(item.mime_type, MAX_MIME_TYPE),
      size: typeof item.size === 'number' && Number.isSafeInteger(item.size) && item.size >= 0 ? item.size : null,
    }]
  }).slice(0, MAX_RECEIPT_LINKS)
  return links.length > 0 ? { server: prefix, links } : null
}

// ---- Elicitation (M2 wire contract §4): a server asks the user for input during one of its tool calls ----

const mcpElicitationFieldTypes = ['string', 'number', 'integer', 'boolean', 'enum', 'multi_enum'] as const
export type McpElicitationFieldType = typeof mcpElicitationFieldTypes[number]
const mcpStringFormats = ['email', 'uri', 'date', 'date-time'] as const
export type McpStringFormat = typeof mcpStringFormats[number]
const mcpElicitationModes = ['form', 'url'] as const
const mcpElicitationStatuses = ['accepted', 'declined', 'cancelled'] as const
export type McpElicitationAction = 'accept' | 'decline' | 'cancel'
export type McpElicitationStatus = typeof mcpElicitationStatuses[number]
const MAX_ELICITATIONS = 8
const MAX_ELICITATION_FIELDS = 32
const MAX_ELICITATION_OPTIONS = 100
const MAX_FIELD_NAME = 64
const MAX_FIELD_TITLE = 200
const MAX_FIELD_DESCRIPTION = 1_000
const MAX_ELICITATION_TOOL_NAME = 128
const MAX_PROGRESS_MESSAGE = 200
/** The server's storage bound on any text answer (McpElicitationForm.MaxStringValueLength), in UTF-16 code units. */
const MAX_TEXT_ANSWER = 10_000

export type McpElicitationOption = { value: string; title: string }
export type McpElicitationField = {
  name: string
  type: McpElicitationFieldType
  title: string | null
  description: string | null
  required: boolean
  /** string only. */
  format: McpStringFormat | null
  /** string only, in Unicode code points (JSON Schema, as the server measures them). */
  minLength: number | null
  maxLength: number | null
  /** number and integer only. */
  minimum: number | null
  maximum: number | null
  /** enum and multi_enum only. */
  options: McpElicitationOption[] | null
  /** multi_enum only. */
  minItems: number | null
  maxItems: number | null
  default: string | number | boolean | string[] | null
}
export type McpElicitation = {
  id: string
  serverId: string
  serverName: string
  runId: string
  toolExecutionId: string
  toolName: string
  mode: 'form' | 'url'
  /** Third-party text, shown as plain text only. */
  message: string
  /** form: 1–32 fields; url: null. */
  fields: McpElicitationField[] | null
  /** url: the page to open (https, or http on loopback); form: null. */
  url: string | null
  createdAt: string
  expiresAt: string
}

const finite = (value: unknown, path: string): number => typeof value === 'number' && Number.isFinite(value) ? value : fail(path)
const optionalFinite = (value: unknown, path: string): number | null => value === null ? null : finite(value, path)
/** A bound pair that belongs to some field types only, and is ordered when both are set. */
function bounds(low: number | null, high: number | null, allowed: boolean, path: string, names: [string, string]) {
  if (!allowed && (low !== null || high !== null)) fail(`${path}.${low !== null ? names[0] : names[1]}`)
  if (low !== null && high !== null && low > high) fail(`${path}.${names[0]}`)
}

function readElicitationDefault(value: unknown, type: McpElicitationFieldType, path: string): McpElicitationField['default'] {
  if (value === null) return null
  const valid = type === 'string' || type === 'enum' ? typeof value === 'string'
    : type === 'number' ? typeof value === 'number' && Number.isFinite(value)
      : type === 'integer' ? typeof value === 'number' && Number.isInteger(value)
        : type === 'boolean' ? typeof value === 'boolean'
          : Array.isArray(value) && value.every(item => typeof item === 'string')
  return valid ? value as McpElicitationField['default'] : fail(path)
}

function readElicitationField(value: unknown, path: string): McpElicitationField {
  const f = record(value, path)
  const type = isOneOf(mcpElicitationFieldTypes, f.type) ? f.type : fail(`${path}.type`)
  const format = f.format === null ? null : isOneOf(mcpStringFormats, f.format) ? f.format : fail(`${path}.format`)
  if (format !== null && type !== 'string') fail(`${path}.format`)
  const minLength = optionalCount(f.minLength, `${path}.minLength`), maxLength = optionalCount(f.maxLength, `${path}.maxLength`)
  bounds(minLength, maxLength, type === 'string', path, ['minLength', 'maxLength'])
  const minimum = optionalFinite(f.minimum, `${path}.minimum`), maximum = optionalFinite(f.maximum, `${path}.maximum`)
  bounds(minimum, maximum, type === 'number' || type === 'integer', path, ['minimum', 'maximum'])
  const minItems = optionalCount(f.minItems, `${path}.minItems`), maxItems = optionalCount(f.maxItems, `${path}.maxItems`)
  bounds(minItems, maxItems, type === 'multi_enum', path, ['minItems', 'maxItems'])
  const choices = type === 'enum' || type === 'multi_enum'
  let options: McpElicitationOption[] | null = null
  if (!choices) { if (f.options !== null) fail(`${path}.options`) }
  else {
    if (!Array.isArray(f.options) || f.options.length === 0 || f.options.length > MAX_ELICITATION_OPTIONS) fail(`${path}.options`)
    options = f.options.map((item, index) => {
      const option = record(item, `${path}.options[${index}]`)
      if (typeof option.value !== 'string') fail(`${path}.options[${index}].value`)
      if (typeof option.title !== 'string') fail(`${path}.options[${index}].title`)
      return { value: option.value, title: option.title }
    })
    if (new Set(options.map(option => option.value)).size !== options.length) fail(`${path}.options (duplicate value)`)
  }
  return {
    name: text(f.name, MAX_FIELD_NAME, `${path}.name`),
    type,
    title: optionalText(f.title, MAX_FIELD_TITLE, `${path}.title`),
    description: optionalText(f.description, MAX_FIELD_DESCRIPTION, `${path}.description`),
    required: flag(f.required, `${path}.required`),
    format, minLength, maxLength, minimum, maximum, options, minItems, maxItems,
    default: readElicitationDefault(f.default, type, `${path}.default`),
  }
}

export function readMcpElicitation(value: unknown, path = 'elicitation'): McpElicitation {
  const e = record(value, path)
  const mode = isOneOf(mcpElicitationModes, e.mode) ? e.mode : fail(`${path}.mode`)
  let fields: McpElicitationField[] | null = null
  if (mode === 'form') {
    if (!Array.isArray(e.fields) || e.fields.length === 0 || e.fields.length > MAX_ELICITATION_FIELDS) fail(`${path}.fields`)
    fields = e.fields.map((field, index) => readElicitationField(field, `${path}.fields[${index}]`))
    if (new Set(fields.map(field => field.name)).size !== fields.length) fail(`${path}.fields (duplicate name)`)
  } else if (e.fields !== null) fail(`${path}.fields`)
  const url = mode === 'url' ? browserUrl(e.url, MAX_URL, `${path}.url`) : e.url === null ? null : fail(`${path}.url`)
  return {
    id: pattern(e.id, UUID_PATTERN, `${path}.id`),
    serverId: pattern(e.serverId, UUID_PATTERN, `${path}.serverId`),
    serverName: pattern(e.serverName, MCP_SERVER_NAME_PATTERN, `${path}.serverName`),
    runId: pattern(e.runId, UUID_PATTERN, `${path}.runId`),
    toolExecutionId: pattern(e.toolExecutionId, UUID_PATTERN, `${path}.toolExecutionId`),
    toolName: text(e.toolName, MAX_ELICITATION_TOOL_NAME, `${path}.toolName`),
    mode,
    message: text(e.message, MAX_MESSAGE, `${path}.message`),
    fields,
    url,
    createdAt: timestamp(e.createdAt, `${path}.createdAt`),
    expiresAt: timestamp(e.expiresAt, `${path}.expiresAt`),
  }
}

/** The snapshot's `mcpElicitations`: pending requests only, 1–8 (the section is omitted when none is pending), each once. */
export function readMcpElicitations(value: unknown): McpElicitation[] {
  if (!Array.isArray(value) || value.length === 0 || value.length > MAX_ELICITATIONS) fail('mcpElicitations')
  const items = value.map((item, index) => readMcpElicitation(item, `mcpElicitations[${index}]`))
  if (new Set(items.map(item => item.id)).size !== items.length) fail('mcpElicitations (duplicate id)')
  return items
}

/** Snapshot-decoder form of readMcpElicitations (appState.isConversationState). */
export function isMcpElicitationList(value: unknown): value is McpElicitation[] {
  try { readMcpElicitations(value); return true } catch { return false }
}

const answerStatus: Record<McpElicitationAction, McpElicitationStatus> = { accept: 'accepted', decline: 'declined', cancel: 'cancelled' }

/** `200 { id, status }` of an answer: the request it answered, settled as asked. */
export function readMcpElicitationAnswer(value: unknown, elicitationId: string, action: McpElicitationAction): { id: string; status: McpElicitationStatus } {
  const body = record(value, 'body')
  if (body.id !== elicitationId) fail('id')
  const settled = isOneOf(mcpElicitationStatuses, body.status) ? body.status : fail('status')
  return settled === answerStatus[action] ? { id: elicitationId, status: settled } : fail('status')
}

/** Display name of a field: its title, else its name. */
export const mcpFieldLabel = (field: McpElicitationField) => field.title && field.title.length > 0 ? field.title : field.name

/** A field whose name or title asks for something secret-like; servers must not ask for these (MCP elicitation). */
export const mcpFieldLooksSecret = (field: McpElicitationField) =>
  /pass(?:word|wd|phrase)|secret|token|api[\s_-]?key/i.test(`${field.name} ${field.title ?? ''}`)

/** The editable value of one field: text for string, number, integer and enum; a flag; or the checked options. */
export type McpElicitationValue = string | boolean | string[]
export type McpElicitationDraft = Readonly<Record<string, McpElicitationValue>>
export type McpElicitationContent = Record<string, string | number | boolean | string[]>

/** The form's starting values: each field's default when it fits the field, else empty. */
export function mcpElicitationDraft(fields: readonly McpElicitationField[]): McpElicitationDraft {
  return Object.fromEntries(fields.map((field): [string, McpElicitationValue] => {
    const value = field.default
    const values = new Set(field.options?.map(option => option.value) ?? [])
    switch (field.type) {
      case 'boolean': return [field.name, value === true]
      case 'multi_enum': return [field.name, Array.isArray(value) ? value.filter(item => values.has(item)) : []]
      case 'enum': return [field.name, typeof value === 'string' && values.has(value) ? value : '']
      // A whole default beyond 2^53 is shown in its exact digits, which the field takes back exactly.
      case 'number': case 'integer': return [field.name, typeof value !== 'number' ? ''
        : field.type === 'integer' && !Number.isSafeInteger(value) ? BigInt(value).toString() : String(value)]
      default: return [field.name, typeof value === 'string' ? value : '']
    }
  }))
}

// The answer rules mirror the server's McpElicitationForm.Validate and Check exactly (one contract, two
// implementations): whatever this accepts the server accepts, and the reverse.
const numberInput = /^-?(?:\d+\.?\d*|\.\d+)(?:[eE][+-]?\d+)?$/
// The format grammars are the server's, character for character: one explicit whitespace set, ASCII digits.
const space = '\\t\\n\\v\\f\\r \\u0085\\u00A0\\u1680\\u2000-\\u200A\\u2028\\u2029\\u202F\\u205F\\u3000\\uFEFF'
const emailInput = new RegExp(`^[^@${space}]+@[^@${space}]+\\.[^@${space}]+$`)
// RFC 3986 URI at the character level (scheme ":" ...; at most one "#"); relative references and IRIs are refused.
const uriInput = /^[A-Za-z][A-Za-z0-9+.\-]*:(?:[A-Za-z0-9\-._~!$&'()*+,;=:@/?[\]]|%[0-9A-Fa-f]{2})*(?:#(?:[A-Za-z0-9\-._~!$&'()*+,;=:@/?]|%[0-9A-Fa-f]{2})*)?$/
const dateInput = /^([0-9]{4})-([0-9]{2})-([0-9]{2})$/
// RFC 3339 with upper-case T and Z, seconds and an offset.
const dateTimeInput = /^([0-9]{4})-([0-9]{2})-([0-9]{2})T([0-9]{2}):([0-9]{2}):([0-9]{2})(?:\.[0-9]+)?(?:Z|[+-]([0-9]{2}):([0-9]{2}))$/

/** A calendar date of years 0001–9999 (proleptic Gregorian, as the server's DateTime.DaysInMonth). */
function validCalendarDate(year: number, month: number, day: number) {
  const leap = year % 4 === 0 && (year % 100 !== 0 || year % 400 === 0)
  const days = [31, leap ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31][month - 1]
  return year >= 1 && days !== undefined && day >= 1 && day <= days
}

function formatProblem(format: McpStringFormat, value: string): string | null {
  if (format === 'email') return emailInput.test(value) ? null : 'Enter an email address.'
  if (format === 'uri') return uriInput.test(value) ? null : 'Enter an absolute address, such as https://example.com.'
  const match = (format === 'date' ? dateInput : dateTimeInput).exec(value)
  const part = (index: number) => Number(match![index])
  const valid = match !== null && validCalendarDate(part(1), part(2), part(3))
    && (format === 'date' || part(4) < 24 && part(5) < 60 && part(6) < 60 && (match[7] === undefined || part(7) < 24 && part(8) < 60))
  return valid ? null : format === 'date' ? 'Enter a date as YYYY-MM-DD.' : 'Enter a date and time such as 2026-10-27T14:30:00Z.'
}

/** The server's TextBounds.IsPersistable: no NUL and no unpaired surrogate. */
function persistable(value: string) {
  return !/\0|[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]/.test(value)
}

/** The integer a decimal numeral denotes exactly, or null when it is not whole. */
function exactInteger(typed: string): bigint | null {
  const match = /^(-?)(\d*)(?:\.(\d*))?(?:[eE]([+-]?\d+))?$/.exec(typed)
  if (match === null) return null
  const [, sign, whole = '', fraction = '', exponent = '0'] = match
  const digits = BigInt(whole + fraction || '0')
  const scale = Number(exponent) - fraction.length
  if (!Number.isSafeInteger(scale)) return null
  const factor = 10n ** BigInt(Math.abs(scale))
  if (scale < 0 && digits % factor !== 0n) return null
  const value = scale < 0 ? digits / factor : digits * factor
  return sign === '-' ? -value : value
}

/**
 * A number as typed, or null. The server takes any finite JSON number, and for an integer field a whole one;
 * the value is sent as a JSON number. A whole number beyond 2^53 is taken only when it is exactly that number,
 * so typed digits are never rounded silently (every whole number the server accepts can be typed exactly).
 */
function parsedNumber(field: McpElicitationField, entered: string): number | null {
  const typed = entered.trim()
  const parsed = Number(typed)
  if (!numberInput.test(typed) || !Number.isFinite(parsed)) return null
  if (field.type !== 'integer') return parsed
  if (!Number.isInteger(parsed)) return null
  return Number.isSafeInteger(parsed) || exactInteger(typed) === BigInt(parsed) ? parsed : null
}

/** Whether the field's value is sent: a flag always; a required text and a required list always (an empty one
 * satisfies `required`, which means present); otherwise a value that was entered. */
function answered(field: McpElicitationField, value: McpElicitationValue | undefined): boolean {
  if (field.type === 'boolean') return true
  if (field.type === 'multi_enum') return field.required || (Array.isArray(value) && value.length > 0)
  if (field.type === 'string' && field.required) return true
  return typeof value === 'string' && value.length > 0
}

function fieldProblem(field: McpElicitationField, value: McpElicitationValue | undefined): string | null {
  if (!answered(field, value)) return field.required ? field.type === 'enum' ? 'Choose an option.' : 'This answer is required.' : null
  if (field.type === 'boolean') return null
  if (field.type === 'multi_enum') {
    const chosen = Array.isArray(value) ? value : []
    if (chosen.some(item => !field.options!.some(option => option.value === item))) return 'Choose only the listed options.'
    if (new Set(chosen).size !== chosen.length) return 'Choose each option once.'
    if (field.minItems !== null && chosen.length < field.minItems)
      return field.minItems === 1 ? 'Choose at least one option.' : `Choose at least ${field.minItems} options.`
    if (field.maxItems !== null && chosen.length > field.maxItems) return `Choose at most ${field.maxItems} option${field.maxItems === 1 ? '' : 's'}.`
    return null
  }
  const entered = typeof value === 'string' ? value : ''
  if (field.type === 'enum') return field.options!.some(option => option.value === entered) ? null : 'Choose one of the options.'
  if (field.type === 'integer' || field.type === 'number') {
    const parsed = parsedNumber(field, entered)
    if (parsed === null) return field.type === 'integer' ? 'Enter a whole number.' : 'Enter a number.'
    if (field.minimum !== null && parsed < field.minimum) return `Enter ${field.minimum} or more.`
    if (field.maximum !== null && parsed > field.maximum) return `Enter ${field.maximum} or less.`
    return null
  }
  if (entered.length > MAX_TEXT_ANSWER || !persistable(entered))
    return `Enter at most ${MAX_TEXT_ANSWER.toLocaleString()} UTF-16 code units of valid text (most emoji count as two).`
  // JSON Schema lengths count code points: an emoji is one character.
  const length = [...entered].length
  if (field.minLength !== null && length < field.minLength) return `Enter at least ${field.minLength} character${field.minLength === 1 ? '' : 's'}.`
  if (field.maxLength !== null && length > field.maxLength) return `Enter at most ${field.maxLength} character${field.maxLength === 1 ? '' : 's'}.`
  return field.format === null ? null : formatProblem(field.format, entered)
}

/** field name → the problem with its value, mirroring the server's validation of `content`. Empty when valid. */
export function validateMcpElicitation(fields: readonly McpElicitationField[], draft: McpElicitationDraft): Record<string, string> {
  const problems: Record<string, string> = {}
  for (const field of fields) {
    const problem = fieldProblem(field, draft[field.name])
    if (problem !== null) problems[field.name] = problem
  }
  return problems
}

/** The `content` of an accept for a valid draft, typed per field (integer and number as JSON numbers). */
export function mcpElicitationContent(fields: readonly McpElicitationField[], draft: McpElicitationDraft): McpElicitationContent {
  const content: McpElicitationContent = {}
  for (const field of fields) {
    const value = draft[field.name]
    if (!answered(field, value)) continue
    if (field.type === 'boolean') content[field.name] = value === true
    else if (field.type === 'multi_enum') {
      // Sent in the server's option order, whatever order they were checked in.
      const chosen = new Set(Array.isArray(value) ? value : [])
      content[field.name] = field.options!.map(option => option.value).filter(item => chosen.has(item))
    } else if (field.type === 'integer' || field.type === 'number') content[field.name] = Number((value as string).trim())
    else content[field.name] = typeof value === 'string' ? value : ''
  }
  return content
}

/** How the review step shows one field's answer. */
export function mcpElicitationAnswerText(field: McpElicitationField, draft: McpElicitationDraft): string {
  const value = draft[field.name]
  if (!answered(field, value)) return 'Not answered'
  const title = (item: string) => field.options?.find(option => option.value === item)?.title || item
  if (field.type === 'boolean') return value === true ? 'Yes' : 'No'
  if (field.type === 'multi_enum') return Array.isArray(value) && value.length > 0
    ? field.options!.filter(option => value.includes(option.value)).map(option => title(option.value)).join(', ') : 'None'
  if (field.type === 'enum') return title(value as string)
  if (field.type === 'integer' || field.type === 'number') return String(Number((value as string).trim()))
  return typeof value === 'string' && value.length > 0 ? value : 'Empty answer'
}

/** The field a `400 { error, field: "content.<name>" }` names, or null for a request-level refusal. */
export function mcpElicitationErrorField(failure: unknown, fields: readonly McpElicitationField[] | null): string | null {
  const field = badRequestField(failure)
  const name = field?.startsWith('content.') ? field.slice('content.'.length) : null
  return name !== null && fields?.some(item => item.name === name) ? name : null
}

/** A URL split for display: the host emphasized, with what makes it risky to open. */
export type McpUrlPresentation = {
  /** The normalized address that opens (hosts in punycode, as the browser shows them). */
  href: string
  before: string
  host: string
  after: string
  /** A host label is an internationalized (punycode) name, which can imitate another site's name. */
  punycode: boolean
  /** Plain http: the page and what you enter are not encrypted. */
  insecure: boolean
  /** A user name before the host (https://bank.example@other.example) disguises the real host. */
  userInfo: boolean
}

export function mcpUrlPresentation(value: string): McpUrlPresentation | null {
  const url = mcpBrowserUrl(value)
  if (url === null) return null
  const credentials = url.username || url.password ? `${url.username}${url.password ? `:${url.password}` : ''}@` : ''
  const before = `${url.protocol}//${credentials}`
  // `host` keeps a non-default port; the highlighted part is the name the page is served from.
  const host = url.host
  if (!url.href.startsWith(before + host)) return null
  return {
    href: url.href, before, host, after: url.href.slice(before.length + host.length),
    punycode: url.hostname.split('.').some(label => label.toLowerCase().startsWith('xn--')),
    insecure: url.protocol === 'http:',
    userInfo: credentials.length > 0,
  }
}

/** "4 min 05 s left", "35 s left" or "Expired", from the request's server-side expiry. */
export function mcpRemainingText(expiresAt: string, now: number): string {
  const seconds = Math.floor((Date.parse(expiresAt) - now) / 1_000)
  if (!(seconds > 0)) return 'Expired'
  if (seconds < 60) return `${seconds} s left`
  const minutes = Math.floor(seconds / 60)
  if (minutes < 60) return `${minutes} min ${String(seconds % 60).padStart(2, '0')} s left`
  return `${Math.floor(minutes / 60)} h ${String(minutes % 60).padStart(2, '0')} min left`
}

// ---- Tool progress (M2 wire contract §5) ----

/** The `tool-progress` event: the latest progress an MCP server reported for one running tool call. */
export type McpToolProgress = {
  conversationId: string
  runId: string
  sequence: number
  toolExecutionId: string
  progress: number
  /** Null when the server does not know the total. */
  total: number | null
  message: string | null
}

export function isMcpToolProgress(value: unknown, conversationId: string): value is McpToolProgress {
  return isRecord(value) && value.conversationId === conversationId &&
    typeof value.runId === 'string' && UUID_PATTERN.test(value.runId) &&
    typeof value.toolExecutionId === 'string' && UUID_PATTERN.test(value.toolExecutionId) &&
    typeof value.sequence === 'number' && Number.isSafeInteger(value.sequence) && value.sequence >= 0 &&
    typeof value.progress === 'number' && Number.isFinite(value.progress) && value.progress >= 0 &&
    (value.total === null || typeof value.total === 'number' && Number.isFinite(value.total) && value.total > 0) &&
    (value.message === null || typeof value.message === 'string' && value.message.length <= MAX_PROGRESS_MESSAGE)
}

/** toolExecutionId → its latest progress. */
export type McpToolProgressMap = ReadonlyMap<string, McpToolProgress>

/** Latest wins per tool call; a report older than the one shown (a lower sequence of the same run) is ignored. */
export function applyMcpToolProgress(current: McpToolProgressMap, event: McpToolProgress): McpToolProgressMap {
  const shown = current.get(event.toolExecutionId)
  if (shown && shown.runId === event.runId && shown.sequence > event.sequence) return current
  return new Map(current).set(event.toolExecutionId, event)
}

/**
 * Keeps progress only for calls that are still running: dropped once the snapshot lists the execution as
 * finished, and once its run is no longer active (a run change). A call the bounded snapshot does not list
 * keeps its progress while its run is active. Returns `current` when nothing is dropped.
 */
export function retainMcpToolProgress(current: McpToolProgressMap,
  tools: readonly { id: string; status: string }[], runs: readonly { id: string; status: string }[]): McpToolProgressMap {
  if (current.size === 0) return current
  const statuses = new Map(tools.map(tool => [tool.id, tool.status]))
  const active = new Set(runs.filter(run => run.status === 'queued' || run.status === 'running').map(run => run.id))
  const kept = [...current].filter(([id, progress]) => {
    const status = statuses.get(id)
    return active.has(progress.runId) && (status === undefined || status === 'pending' || status === 'running')
  })
  return kept.length === current.size ? current : new Map(kept)
}

/** "3 of 10", or "3" when the total is unknown. */
export function mcpProgressText(progress: McpToolProgress): string {
  const number = (value: number) => value.toLocaleString(undefined, { maximumFractionDigits: 2 })
  return progress.total === null ? number(progress.progress) : `${number(Math.min(progress.progress, progress.total))} of ${number(progress.total)}`
}
