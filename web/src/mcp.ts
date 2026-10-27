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
/** UI refresh cadence while the registry reports a connection attempt in progress. */
export const MCP_STATUS_POLL_MILLISECONDS = 2_000
/** Completion requests wait this long after the last keystroke. */
export const MCP_COMPLETION_DEBOUNCE_MILLISECONDS = 250
/** Suggestions shown at once. */
export const MCP_MAX_SUGGESTIONS = 10

export type McpServerInfo = { name: string; version: string; title: string | null }
/** What the server advertised at its last connection. */
export type McpCapabilities = { prompts: boolean; resources: boolean; completions: boolean }
/** Resource and template counts from the last connection or refresh; `complete: false` means the
 * listing stopped at Harness's bound, so there are at least this many. */
export type McpResourceCounts = { count: number; templateCount: number; complete: boolean }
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
export function readMcpPromptArguments(value: unknown, path: string, loose = false): McpPromptArgument[] {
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
  offerPrompts: true, connectTimeoutSeconds: String(MCP_DEFAULT_CONNECT_TIMEOUT_SECONDS), callTimeoutSeconds: String(MCP_DEFAULT_CALL_TIMEOUT_SECONDS),
  resultModelBytes: String(MCP_DEFAULT_RESULT_MODEL_BYTES), credentialAction: 'replace', headers: [{ name: '', value: '' }], token: '',
})

/** The edit form of a saved server. Secrets are write-only: the draft never holds a saved value. */
export const mcpServerDraft = (server: McpServer): McpServerDraft => ({
  name: server.name, url: server.url, transport: server.transport, authKind: server.authKind,
  allowPrivateNetwork: server.allowPrivateNetwork, trustAnnotations: server.trustAnnotations, defaultEnabled: server.defaultEnabled,
  offerPrompts: server.offerPrompts, connectTimeoutSeconds: String(server.connectTimeoutSeconds), callTimeoutSeconds: String(server.callTimeoutSeconds),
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
