import { api as defaultApi } from './appApi.ts'
import type { Conversation } from './appTypes.ts'
import { hasServerText, isOneOf, isRecord } from './jsonValues.ts'
import { readMcpCommandPrompt, type McpCommandPrompt } from './mcp.ts'
import { decodeConversation } from './workspaceContracts.ts'

// Slash commands (CommandRegistry): the conversation's command listing, its
// composer grammar and menu state, and command execution results.

/** Canonical command and alias names (server CommandNames). */
export const COMMAND_NAME_PATTERN = /^[a-z0-9][a-z0-9_-]{0,31}$/

const commandSources = ['builtin', 'global', 'workspace', 'opencode', 'claude', 'mcp'] as const
export type CommandSource = typeof commandSources[number]
const commandTones = ['info', 'success', 'warning', 'error'] as const
export type CommandTone = typeof commandTones[number]

export type CommandSummary = {
  name: string
  description: string
  argumentHint: string | null
  source: CommandSource
  /** `control` acts immediately; `turn` admits a user turn. */
  kind: 'control' | 'turn'
  aliases: string[]
  /** Workspace-relative file of a file template, else null. */
  path: string | null
  /** The MCP prompt an `mcp` command runs (a turn command without aliases or path), else null. */
  mcp: McpCommandPrompt | null
}

export type CommandDiagnostic = {
  source: CommandSource
  path: string | null
  name: string | null
  /** `error`: not loaded. `warning`: loaded, something ignored or shadowed. */
  severity: 'error' | 'warning'
  message: string
}

export type CommandListing = { commands: CommandSummary[]; diagnostics: CommandDiagnostic[] }

export type SlashCommandInvocation = { name: string; arguments: string | null }

export type CommandResult = {
  command: string
  outcome: 'reply' | 'turn' | 'conversation'
  disposition: string
  tone: CommandTone
  /** Always present for `reply`. */
  message: string | null
  /** For `conversation` the new conversation to open; otherwise the updated
   * selection of the invoking conversation, or null when unchanged. */
  conversation: Conversation | null
  /** The `POST /turns` admission response (`{ message, run }`) when one was admitted. */
  turn: unknown
}

export const commandListPath = (conversationId: string) =>
  `/api/commands?conversation_id=${encodeURIComponent(conversationId)}`
export const commandExecutionPath = (conversationId: string) =>
  `/api/conversations/${encodeURIComponent(conversationId)}/commands`

const nullableString = (value: unknown): value is string | null => value === null || typeof value === 'string'

function decodeCommand(value: unknown): CommandSummary {
  if (!isRecord(value) || typeof value.name !== 'string' || !COMMAND_NAME_PATTERN.test(value.name)
      || typeof value.description !== 'string' || !nullableString(value.argumentHint) || !isOneOf(commandSources, value.source)
      || (value.kind !== 'control' && value.kind !== 'turn') || !Array.isArray(value.aliases)
      || !value.aliases.every((alias) => typeof alias === 'string' && COMMAND_NAME_PATTERN.test(alias))
      || !nullableString(value.path) || value.mcp === undefined || (value.source === 'mcp') !== (value.mcp !== null)
      || (value.source === 'mcp' && (value.kind !== 'turn' || value.aliases.length > 0 || value.path !== null)))
    throw new Error('Slash commands returned invalid data.')
  let mcp: McpCommandPrompt | null = null
  if (value.mcp !== null) {
    try { mcp = readMcpCommandPrompt(value.mcp) } catch { throw new Error('Slash commands returned invalid data.') }
  }
  return {
    name: value.name, description: value.description, argumentHint: value.argumentHint, source: value.source,
    kind: value.kind, aliases: [...value.aliases as string[]], path: value.path, mcp,
  }
}

function decodeDiagnostic(value: unknown): CommandDiagnostic {
  if (!isRecord(value) || !isOneOf(commandSources, value.source) || !nullableString(value.path) || !nullableString(value.name)
      || (value.severity !== 'error' && value.severity !== 'warning')
      || typeof value.message !== 'string' || !hasServerText(value.message))
    throw new Error('Slash commands returned invalid data.')
  return { source: value.source, path: value.path, name: value.name, severity: value.severity, message: value.message }
}

/** `GET /api/commands`. Names and aliases resolve one command each, so any
 * repeated name across both is a protocol error rather than an ambiguity. */
export function decodeCommandListing(value: unknown): CommandListing {
  if (!isRecord(value) || !Array.isArray(value.commands) || !Array.isArray(value.diagnostics))
    throw new Error('Slash commands returned invalid data.')
  const commands = value.commands.map(decodeCommand)
  const names = commands.flatMap((command) => [command.name, ...command.aliases])
  if (new Set(names).size !== names.length) throw new Error('Slash commands returned duplicate names.')
  return { commands, diagnostics: value.diagnostics.map(decodeDiagnostic) }
}

/** A 2xx `POST /api/conversations/{id}/commands` body. */
export function decodeCommandResult(value: unknown): CommandResult {
  if (!isRecord(value) || typeof value.command !== 'string' || !COMMAND_NAME_PATTERN.test(value.command)
      || (value.outcome !== 'reply' && value.outcome !== 'turn' && value.outcome !== 'conversation')
      || typeof value.disposition !== 'string' || !hasServerText(value.disposition)
      || !isOneOf(commandTones, value.tone)
      || !nullableString(value.message) || !(value.turn === null || isRecord(value.turn))
      || (value.outcome === 'reply' && (value.message === null || !hasServerText(value.message) || value.turn !== null))
      || (value.outcome === 'turn' && value.turn === null)
      || (value.outcome === 'conversation' && value.conversation === null))
    throw new Error('The command result is invalid.')
  let conversation: Conversation | null = null
  if (value.conversation !== null) {
    try { conversation = decodeConversation(value.conversation) } catch { throw new Error('The command result is invalid.') }
  }
  return {
    command: value.command, outcome: value.outcome, disposition: value.disposition, tone: value.tone,
    message: value.message, conversation, turn: value.turn,
  }
}

const invocationPattern = /^\/([a-z0-9][a-z0-9_-]{0,31})(?:\s+([\s\S]*))?$/i

/** `/name args`: a command-shaped draft (name case-insensitive, arguments are
 * everything after the separating whitespace). Whether it runs as a command
 * depends on the conversation's listing; see composerSubmission. */
export function parseSlashCommand(draft: string): SlashCommandInvocation | null {
  const match = invocationPattern.exec(draft)
  if (!match) return null
  const rest = match[2] ?? ''
  return { name: match[1]!.toLowerCase(), arguments: hasServerText(rest) ? rest : null }
}

export function findSlashCommand(listing: CommandListing, name: string): CommandSummary | null {
  const normalized = name.toLowerCase()
  return listing.commands.find((command) => command.name === normalized || command.aliases.includes(normalized)) ?? null
}

/** Listing order (built-ins, then templates by name) filtered by name or alias prefix. */
export function matchSlashCommands(commands: readonly CommandSummary[], query: string): CommandSummary[] {
  const prefix = query.toLowerCase()
  return commands.filter((command) => command.name.startsWith(prefix) || command.aliases.some((alias) => alias.startsWith(prefix)))
}

export const completeSlashCommand = (command: CommandSummary) => `/${command.name} `

/** Whether the menu query spells out this command's name or one of its aliases in full. */
export const slashCommandIsTyped = (command: CommandSummary | undefined, query: string): boolean =>
  command !== undefined && (command.name === query || command.aliases.includes(query))

export type ComposerSubmission =
  | { kind: 'message' }
  | { kind: 'load-commands'; name: string }
  | { kind: 'attachments-staged'; name: string }
  | { kind: 'command'; invocation: SlashCommandInvocation }

/** How a new (not queued-turn edit) composer draft is submitted. Text that is
 * not a listed command, including other text that starts with `/`, stays a message. */
export function composerSubmission(draft: string, listing: CommandListing | null, stagedFileCount: number): ComposerSubmission {
  const invocation = parseSlashCommand(draft)
  if (!invocation) return { kind: 'message' }
  if (!listing) return { kind: 'load-commands', name: invocation.name }
  if (!findSlashCommand(listing, invocation.name)) return { kind: 'message' }
  if (stagedFileCount > 0) return { kind: 'attachments-staged', name: invocation.name }
  return { kind: 'command', invocation }
}

/** `resumeRunId` is the composer's "Context to continue" choice, which a turn command continues like a message. */
export const commandExecutionRequest = (invocation: SlashCommandInvocation, requestId: string, resumeRunId?: string) =>
  ({ name: invocation.name, arguments: invocation.arguments, requestId, ...(resumeRunId ? { resumeRunId } : {}) })

/** `sideQuestion` is set for a `/btw` answer: the notice then shows a side answer (markdown)
 * under its question instead of a status line. It is never part of the transcript. */
export type CommandNotice = { conversationId: string; tone: CommandTone; text: string; pending: boolean; sideQuestion?: string }

/** The disposition of an answered side question (server SideQuestionCommands). */
const SIDE_ANSWER_DISPOSITION = 'side_answer'

/** The notice shown for a result's message; `turn` and `conversation` outcomes usually have none. */
export function commandResultNotice(conversationId: string, result: CommandResult,
  invocation?: SlashCommandInvocation): CommandNotice | null {
  if (result.message === null) return null
  const notice: CommandNotice = { conversationId, tone: result.tone, text: result.message, pending: false }
  return result.disposition === SIDE_ANSWER_DISPOSITION && invocation?.arguments
    ? { ...notice, sideQuestion: invocation.arguments.trim() }
    : notice
}

export type CommandCatalog = {
  /** The most recently fetched listing, only when it is for this conversation. */
  latest(conversationId: string): CommandListing | null
  load(conversationId: string, signal?: AbortSignal): Promise<CommandListing>
}

/** One chat owner's command listings. Only the most recently requested
 * successful read is kept, so a late response for an earlier request or
 * conversation never replaces newer data. */
export function createCommandCatalog(request: typeof defaultApi = defaultApi): CommandCatalog {
  let stored: { sequence: number; conversationId: string; listing: CommandListing } | null = null
  let requested = 0
  return {
    latest: (conversationId) => stored?.conversationId === conversationId ? stored.listing : null,
    async load(conversationId, signal) {
      const sequence = ++requested
      const listing = decodeCommandListing(await request<unknown>(commandListPath(conversationId), signal ? { signal } : undefined))
      if (!stored || sequence > stored.sequence) stored = { sequence, conversationId, listing }
      return listing
    },
  }
}

const menuTokenPattern = /^\/[a-z0-9_-]*$/i

/** The menu filter while the whole draft is the leading `/token`, else null. */
export function slashMenuQuery(draft: string): string | null {
  return menuTokenPattern.test(draft) ? draft.slice(1).toLowerCase() : null
}

/** Composer menu state. The active option belongs to the query it was chosen
 * for, so typing resets it to the first match without a synchronizing effect. */
export type SlashMenuState = Readonly<{
  focused: boolean
  /** The draft Escape closed the menu for; any edit reopens it. */
  dismissedDraft: string | null
  activeQuery: string | null
  activeIndex: number
}>

export const initialSlashMenuState: SlashMenuState = { focused: false, dismissedDraft: null, activeQuery: null, activeIndex: 0 }

export type SlashMenuView = { open: boolean; query: string; activeIndex: number }

/** `activeIndex` is -1 when no option is shown. */
export function slashMenuView(state: SlashMenuState, draft: string, enabled: boolean, optionCount: number): SlashMenuView {
  const query = enabled && state.focused && state.dismissedDraft !== draft ? slashMenuQuery(draft) : null
  if (query === null) return { open: false, query: '', activeIndex: -1 }
  const activeIndex = optionCount === 0 ? -1 : state.activeQuery === query ? Math.min(state.activeIndex, optionCount - 1) : 0
  return { open: true, query, activeIndex }
}

export type SlashMenuAction =
  | { type: 'focus' }
  | { type: 'blur' }
  | { type: 'activate'; query: string; index: number }
  | { type: 'dismiss'; draft: string }

export function slashMenuReducer(state: SlashMenuState, action: SlashMenuAction): SlashMenuState {
  switch (action.type) {
    case 'focus': return state.focused ? state : { ...state, focused: true }
    case 'blur': return state.focused ? { ...state, focused: false } : state
    case 'activate': return { ...state, activeQuery: action.query, activeIndex: action.index }
    case 'dismiss': return { ...state, dismissedDraft: action.draft }
  }
}

export type SlashMenuKey = { key: string; shiftKey: boolean; modified: boolean; composing: boolean }

export type SlashMenuKeyOutcome =
  | { handled: false }
  | { handled: true; action: SlashMenuAction | null; complete: number | null }

/** Keys the open menu consumes. Without options, Enter keeps submitting and
 * Tab keeps moving focus; IME composition and modified keys are never consumed.
 * `activeIsTyped`: the active option is the very name or alias the draft spells out, so
 * Enter has nothing to complete and runs the command (Tab still completes it). */
export function slashMenuKey(view: SlashMenuView, optionCount: number, draft: string, key: SlashMenuKey,
  activeIsTyped = false): SlashMenuKeyOutcome {
  if (!view.open || key.composing || key.modified) return { handled: false }
  if (key.key === 'Escape') return { handled: true, action: { type: 'dismiss', draft }, complete: null }
  if (optionCount === 0 || key.shiftKey) return { handled: false }
  if (key.key === 'ArrowDown' || key.key === 'ArrowUp') {
    const step = key.key === 'ArrowDown' ? 1 : -1
    return { handled: true, action: { type: 'activate', query: view.query, index: (view.activeIndex + step + optionCount) % optionCount }, complete: null }
  }
  if (key.key === 'Enter' && activeIsTyped) return { handled: false }
  if (key.key === 'Enter' || key.key === 'Tab') return { handled: true, action: null, complete: view.activeIndex }
  return { handled: false }
}
