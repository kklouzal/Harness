import type { Attachment } from './appTypes.ts'
import { ApiError } from './appApi.ts'
import { decodeUploadInventory, MAX_UPLOAD_FILES } from './attachmentUploads.ts'
import { isOneOf, isRecord } from './jsonValues.ts'

// MCP client: what the chat needs at first paint —
// each conversation's server and tool selection, phase M3's prompts (slash commands), resources
// (attachments) and completions, elicitation requests and tool progress — plus the decoding rules the
// lazily loaded MCP modules share: mcpRegistry.ts (Settings → MCP servers, OAuth sign-in, the selection
// panel) and mcpElicitationAnswers.ts (the elicitation card's form). Decoders are strict:
// an unknown enum value, a malformed row or an out-of-bound field rejects the whole response, so a
// contract mismatch is diagnosable and never rendered as partial data.

export const MCP_SERVER_NAME_PATTERN = /^[a-z0-9][a-z0-9-]{0,31}$/
/** `sanitize(server) + "__" + sanitize(tool)`, at most 50 characters. */
export const HARNESS_NAME_PATTERN = /^[A-Za-z0-9_-]{1,50}$/
export const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
/** A prompt argument name (server-validated); it is also the `key` of `key=value` in a prompt command. */
const PROMPT_ARGUMENT_PATTERN = /^[A-Za-z0-9_.-]{1,64}$/

const mcpServerStatuses = ['connected', 'connecting', 'failed', 'sign_in_required', 'disabled'] as const
/** `last_status`; null until the server is first contacted. */
export type McpServerStatus = typeof mcpServerStatuses[number]
/** `tool` is the server's own; the resource kinds are Harness-defined tools over the server's resources. */
const mcpToolKinds = ['tool', 'resource_read', 'resource_list'] as const
export type McpToolKind = typeof mcpToolKinds[number]
/** The fixed tool names of Harness's resource tools. */
const resourceToolNames: Record<Exclude<McpToolKind, 'tool'>, string> = { resource_read: 'harness:read_resource', resource_list: 'harness:list_resources' }

// Contract bounds.
export const MCP_MAX_TOOL_DESCRIPTION = 10_000
// Display and input bounds of this page; the server validates its own limits and reports `field`.
export const MAX_TOOL_NAME = 256
export const MAX_TITLE = 1_000
export const MAX_MESSAGE = 4_000
export const MAX_URL = 2_048
// Prompt, resource and completion bounds (the M3 wire contract); titles without a stated bound use MAX_TITLE.
export const MAX_PROMPT_NAME = 256
const MAX_PROMPT_ARGUMENTS = 32
const MAX_ARGUMENT_NAME = 64
const MAX_ARGUMENT_DESCRIPTION = 1_000
const MAX_RESOURCE_NAME = 256
const MAX_RESOURCE_DESCRIPTION = 2_000
const MAX_MIME_TYPE = 200
/** Variables are bounded by their template (`{a,b}` spends at least two characters per name). */
const MAX_TEMPLATE_VARIABLES = MAX_URL / 2
const MAX_CURSOR = 8_192
const MAX_COMPLETION_VALUES = 100
const MAX_COMPLETION_VALUE = 1_000
/** Completion requests wait this long after the last keystroke. */
export const MCP_COMPLETION_DEBOUNCE_MILLISECONDS = 250
/** Suggestions shown at once. */
export const MCP_MAX_SUGGESTIONS = 10

/** Whose credential a server's connections carry: one for everyone, or each account's own. */
export const mcpCredentialModes = ['shared', 'per_account'] as const
export type McpCredentialMode = typeof mcpCredentialModes[number]
export const mcpOwnCredentialKinds = ['sign_in', 'credential'] as const
export type McpOwnCredentialKind = typeof mcpOwnCredentialKinds[number]

/** What the server advertised at its last connection. */
export type McpCapabilities = { prompts: boolean; resources: boolean; completions: boolean }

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
  /** This conversation's choice, which stays while the server itself is off (status `disabled`). */
  enabled: boolean
  /** Status `disabled` because an Administrator removed the server, not because it is switched off. */
  removed: boolean
  capabilities: McpCapabilities | null
  offerPrompts: boolean
  credentialMode: McpCredentialMode
  /** On a per-account server: this account has entered its own credential (false: none of the server's tools is
   * offered to its runs until it does, in Account → MCP servers). Null on a shared server. */
  ownCredential: boolean | null
  /** On a per-account server: what the account enters, a browser sign-in (an oauth server) or a credential (a token or
   * headers), so the page can name it. Null on a shared server. */
  ownCredentialKind: McpOwnCredentialKind | null
  tools: McpConversationTool[]
}
export type McpConversationSelection = {
  /** A subagent child shows its parent's selection, which it cannot change. */
  readOnly: boolean
  /** When a tool switched on now is available: the running agent's next step, or the next turn. */
  newToolsAt: McpNewToolsAt
  servers: McpConversationServer[]
  totals: McpTotals
}
export const mcpNewToolsAt = ['next_step', 'next_turn'] as const
export type McpNewToolsAt = typeof mcpNewToolsAt[number]
export type McpTotals = { enabledTools: number; tokenEstimate: number }

export type McpPromptArgument = { name: string; title: string | null; description: string | null; required: boolean }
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

// ---- Decoding (shared with mcpRegistry.ts and mcpElicitationAnswers.ts) ----

// The message is shown to the person as it is, so it says what happened and what to do; the offending field
// stays in it (and as the cause) so a contract mismatch is diagnosable.
export function fail(path: string): never {
  throw new Error(`The MCP data could not be read: the server’s answer was not in the expected form (${path}). `
    + 'Reload the page; if it keeps happening, the web app and the server are different versions.', { cause: path })
}
export const record = (value: unknown, path: string): Record<string, unknown> => isRecord(value) ? value : fail(path)
export const flag = (value: unknown, path: string): boolean => typeof value === 'boolean' ? value : fail(path)
export const count = (value: unknown, path: string): number =>
  typeof value === 'number' && Number.isSafeInteger(value) && value >= 0 ? value : fail(path)
export const timestamp = (value: unknown, path: string): string =>
  typeof value === 'string' && Number.isFinite(Date.parse(value)) ? value : fail(path)
export const text = (value: unknown, maximum: number, path: string): string =>
  typeof value === 'string' && value.length > 0 && value.length <= maximum ? value : fail(path)
export const optionalText = (value: unknown, maximum: number, path: string): string | null =>
  value === null ? null : typeof value === 'string' && value.length <= maximum ? value : fail(path)
export const pattern = (value: unknown, expression: RegExp, path: string): string =>
  typeof value === 'string' && expression.test(value) ? value : fail(path)
export const status = (value: unknown, path: string): McpServerStatus | null =>
  value === null ? null : isOneOf(mcpServerStatuses, value) ? value : fail(path)
const optionalCount = (value: unknown, path: string): number | null => value === null ? null : count(value, path)
const array = (value: unknown, maximum: number, path: string): unknown[] => Array.isArray(value) && value.length <= maximum ? value : fail(path)

export function capabilities(value: unknown, path: string): McpCapabilities | null {
  if (value === null) return null
  const c = record(value, path)
  return { prompts: flag(c.prompts, `${path}.prompts`), resources: flag(c.resources, `${path}.resources`), completions: flag(c.completions, `${path}.completions`) }
}

/** A tool's kind; Harness's resource tools carry their fixed names and are always read-only. */
export function toolKind(t: Record<string, unknown>, path: string): McpToolKind {
  const kind = isOneOf(mcpToolKinds, t.kind) ? t.kind : fail(`${path}.kind`)
  if (kind !== 'tool' && t.name !== resourceToolNames[kind]) fail(`${path}.name`)
  if (kind !== 'tool' && t.readOnly !== true) fail(`${path}.readOnly`)
  return kind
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

export function browserUrl(value: unknown, maximum: number, path: string): string {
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
    const credentialMode = isOneOf(mcpCredentialModes, s.credentialMode) ? s.credentialMode : fail(`${path}.credentialMode`)
    // A boolean exactly for a per-account server.
    if ((credentialMode === 'per_account') !== (typeof s.ownCredential === 'boolean') || (credentialMode === 'shared' && s.ownCredential !== null))
      fail(`${path}.ownCredential`)
    if (credentialMode === 'per_account' ? !isOneOf(mcpOwnCredentialKinds, s.ownCredentialKind) : s.ownCredentialKind != null)
      fail(`${path}.ownCredentialKind`)
    return {
      serverId: pattern(s.serverId, UUID_PATTERN, `${path}.serverId`),
      name: pattern(s.name, MCP_SERVER_NAME_PATTERN, `${path}.name`),
      status: status(s.status, `${path}.status`),
      lastError: optionalText(s.lastError, MAX_MESSAGE, `${path}.lastError`),
      enabled: flag(s.enabled, `${path}.enabled`),
      // A server older than the field sends none.
      removed: s.removed === undefined ? false : flag(s.removed, `${path}.removed`),
      capabilities: capabilities(s.capabilities, `${path}.capabilities`),
      offerPrompts: flag(s.offerPrompts, `${path}.offerPrompts`),
      credentialMode,
      ownCredential: credentialMode === 'per_account' ? s.ownCredential as boolean : null,
      ownCredentialKind: credentialMode === 'per_account' ? s.ownCredentialKind as McpOwnCredentialKind : null,
      tools,
    }
  })
  if (new Set(servers.map(server => server.serverId)).size !== servers.length) fail('servers (duplicate serverId)')
  const totals = record(body.totals, 'totals')
  return {
    readOnly: flag(body.readOnly, 'readOnly'),
    // A server older than the field sends none.
    newToolsAt: body.newToolsAt === undefined ? 'next_turn' : isOneOf(mcpNewToolsAt, body.newToolsAt) ? body.newToolsAt : fail('newToolsAt'),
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
  deleteServer: (server: { id: string; revision: number }) => `/api/mcp/servers/${encodeURIComponent(server.id)}?expectedRevision=${server.revision}`,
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
  oauthCancel: (id: string) => `/api/mcp/servers/${encodeURIComponent(id)}/oauth/cancel`,
  oauthSignOut: (id: string) => `/api/mcp/servers/${encodeURIComponent(id)}/oauth/sign-out`,
  accountCredentials: '/api/account/mcp-credentials',
  accountCredential: (id: string) => `/api/account/mcp-credentials/${encodeURIComponent(id)}`,
  accountOAuthStart: (id: string) => `/api/account/mcp-credentials/${encodeURIComponent(id)}/oauth/start`,
  accountOAuthCancel: (id: string) => `/api/account/mcp-credentials/${encodeURIComponent(id)}/oauth/cancel`,
  accountOAuthComplete: (id: string) => `/api/account/mcp-credentials/${encodeURIComponent(id)}/oauth/complete`,
  elicitation: (conversationId: string, elicitationId: string) =>
    `/api/conversations/${encodeURIComponent(conversationId)}/mcp/elicitations/${encodeURIComponent(elicitationId)}`,
}

/** The `field` of a `400 { error, field }` refusal, or null for any other failure. */
export function badRequestField(failure: unknown): string | null {
  return failure instanceof ApiError && failure.status === 400 && isRecord(failure.details) && typeof failure.details.field === 'string'
    ? failure.details.field : null
}

// ---- Conversation header ----

/**
 * "~3.1k tokens": estimates are approximate, so they are shown as the count below 1,000, then as thousands with one
 * decimal (a ".0" dropped) below 100k and as whole thousands from there, halves rounding up. Whole-number arithmetic,
 * so the /mcp command's reply (McpCommands.ApproximateTokens) writes exactly the same text; both suites pin the
 * same examples.
 */
export function approximateTokens(tokens: number): string {
  if (tokens < 1_000) return `~${tokens} token${tokens === 1 ? '' : 's'}`
  if (tokens >= 100_000) return `~${Math.floor((tokens + 500) / 1_000)}k tokens`
  const tenths = Math.floor((tokens + 50) / 100)
  return `~${Math.floor(tenths / 10)}${tenths % 10 === 0 ? '' : `.${tenths % 10}`}k tokens`
}
export const toolCount = (tools: number) => `${tools} tool${tools === 1 ? '' : 's'}`

/** The conversation header control's value beside its "MCP" label, e.g. "2 of 3 on", and "2/3" where that has no room; `wanted` holds switches on their way to the server. */
export function mcpHeaderSummary(selection: McpConversationSelection, wanted: ReadonlyMap<string, boolean> = new Map()): { text: string; short: string } {
  const { servers } = selection
  if (servers.length === 0) return { text: 'No servers', short: '' }
  const on = servers.filter(server => server.status !== 'disabled' && (wanted.get(server.serverId) ?? server.enabled)).length
  return on === 0 ? { text: 'Off', short: 'Off' } : { text: `${on} of ${servers.length} on`, short: `${on}/${servers.length}` }
}
/** On in this conversation and not switched off or removed by an Administrator. */
export const mcpServerInUse = (server: McpConversationServer) => server.enabled && server.status !== 'disabled'
/** A per-account server this account has not entered its own credential for: its tools are not offered to this account's runs. */
export const mcpNeedsOwnCredential = (server: McpConversationServer) => server.credentialMode === 'per_account' && server.ownCredential === false
/** What the account enters for a per-account server, in the words Account → MCP servers uses: "sign-in" or "credential". */
export const mcpOwnCredentialNoun = (server: McpConversationServer) => server.ownCredentialKind === 'credential' ? 'credential' : 'sign-in'
/** An enabled server that cannot serve its tools right now. One that an Administrator switched off is as intended. */
export const mcpServerNeedsAttention = (server: McpConversationServer) =>
  server.enabled && (server.status === 'failed' || server.status === 'sign_in_required' || server.removed)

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
export const mcpElicitationStatuses = ['accepted', 'declined', 'cancelled'] as const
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
