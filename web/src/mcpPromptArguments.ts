import type { McpCommandPrompt, McpCompletionRequest, McpPromptArgument } from './mcp.ts'
import { findSlashCommand, type CommandListing, type CommandSummary } from './slashCommands.ts'

// MCP prompt commands in the composer (`/github-review repo=acme/web focus="error handling"`). The server
// parses the invocation; this follows its grammar only to find the argument the caret is in, the values
// already entered (the completion context) and where a chosen suggestion goes. Grammar: whitespace-separated
// tokens; `key=value` names a declared argument; any other token is positional and fills the arguments not
// named, in declared order, the last of them taking every remaining positional token (joined by single
// spaces). A value that starts with `"` or `'` runs to the next matching quote followed by whitespace or the
// end; while that quote is still open (being typed) it runs to the end of the draft.

export type McpArgumentSlot = {
  argument: McpPromptArgument
  /** The draft range a chosen value replaces (quotes included). */
  start: number
  end: number
  /** The value typed so far (up to the caret, without quotes). */
  value: string
}
export type McpPromptDraft = {
  command: CommandSummary
  prompt: McpCommandPrompt
  /** Values already entered, by argument name. */
  values: Readonly<Record<string, string>>
  /** The argument the caret is in, or null (in the command name, or in a `key=`). */
  slot: McpArgumentSlot | null
}

type Token = { start: number; end: number; key: string | null; valueStart: number; value: string; quoted: boolean }

const invocationPattern = /^\/([a-z0-9][a-z0-9_-]{0,31})\s/i
const keyPattern = /^([A-Za-z0-9_.-]{1,64})=/
const space = (character: string | undefined) => character !== undefined && /\s/.test(character)

function readValue(draft: string, at: number): { end: number; value: string; quoted: boolean } {
  const quote = draft[at]
  if (quote === '"' || quote === "'") {
    for (let index = draft.indexOf(quote, at + 1); index >= 0; index = draft.indexOf(quote, index + 1))
      if (index + 1 === draft.length || space(draft[index + 1])) return { end: index + 1, value: draft.slice(at + 1, index), quoted: true }
    return { end: draft.length, value: draft.slice(at + 1), quoted: true }
  }
  let end = at
  while (end < draft.length && !space(draft[end])) end++
  return { end, value: draft.slice(at, end), quoted: false }
}

function tokenize(draft: string, from: number, names: ReadonlySet<string>): Token[] {
  const tokens: Token[] = []
  for (let index = from; index < draft.length;) {
    if (space(draft[index])) { index++; continue }
    const key = keyPattern.exec(draft.slice(index, index + 66))?.[1]
    const named = key !== undefined && names.has(key) ? key : null
    const valueStart = named === null ? index : index + named.length + 1
    const value = readValue(draft, valueStart)
    tokens.push({ start: index, end: value.end, key: named, valueStart, value: value.value, quoted: value.quoted })
    index = Math.max(value.end, index + 1)
  }
  return tokens
}

/** The text of `token` from its value start up to `caret`, without its quotes. */
function valueBefore(draft: string, token: Token, caret: number): string {
  const end = Math.min(caret, token.end)
  if (!token.quoted) return draft.slice(token.valueStart, end)
  // A closed quote spans two characters more than its value; after it the whole value is typed.
  const closed = token.end - token.valueStart === token.value.length + 2
  return closed && caret >= token.end ? token.value : draft.slice(token.valueStart + 1, Math.max(end, token.valueStart + 1))
}

/** Assigns positional tokens to the arguments not named, the last taking the rest. */
function positionalArguments(args: readonly McpPromptArgument[], tokens: readonly Token[]) {
  const named = new Set(tokens.flatMap(token => token.key === null ? [] : [token.key]))
  return { unfilled: args.filter(argument => !named.has(argument.name)), positional: tokens.filter(token => token.key === null) }
}

function enteredValues(args: readonly McpPromptArgument[], tokens: readonly Token[]): Record<string, string> {
  const values: Record<string, string> = {}
  for (const token of tokens) if (token.key !== null) values[token.key] = token.value
  const { unfilled, positional } = positionalArguments(args, tokens)
  unfilled.forEach((argument, index) => {
    const taken = index === unfilled.length - 1 ? positional.slice(index) : positional.slice(index, index + 1)
    if (taken.length > 0) values[argument.name] = taken.map(token => token.value).join(' ')
  })
  return values
}

/** The MCP prompt command `draft` invokes (by the conversation's listing) and the argument at `caret`. */
export function readMcpPromptDraft(draft: string, caret: number, listing: CommandListing | null): McpPromptDraft | null {
  const match = invocationPattern.exec(draft)
  if (!match || !listing) return null
  const command = findSlashCommand(listing, match[1]!)
  if (!command?.mcp) return null
  const prompt = command.mcp
  const argsStart = match[0].length
  const tokens = tokenize(draft, argsStart, new Set(prompt.arguments.map(argument => argument.name)))
  const values = enteredValues(prompt.arguments, tokens)
  const result = (slot: McpArgumentSlot | null): McpPromptDraft => ({ command, prompt, values, slot })
  if (caret < argsStart || caret > draft.length) return result(null)
  const current = tokens.find(token => token.start <= caret && caret <= token.end) ?? null
  if (current !== null && current.key !== null) {
    if (caret < current.valueStart) return result(null)
    const key = current.key
    const argument = prompt.arguments.find(item => item.name === key)!
    return result({ argument, start: current.valueStart, end: current.end, value: valueBefore(draft, current, caret) })
  }
  // Between tokens the caret starts a new, still empty positional value.
  const token = current ?? { start: caret, end: caret, key: null, valueStart: caret, value: '', quoted: false }
  const { unfilled, positional } = positionalArguments(prompt.arguments, current ? tokens : [...tokens, token].sort((a, b) => a.start - b.start))
  if (unfilled.length === 0) return result(null)
  const index = positional.indexOf(token)
  if (index < unfilled.length - 1) return result({ argument: unfilled[index]!, start: token.start, end: token.end, value: valueBefore(draft, token, caret) })
  // The last unfilled argument takes the rest; a chosen value replaces all of it unless a named token lies inside.
  const rest = positional.slice(unfilled.length - 1, index + 1)
  const first = rest[0]!
  const interrupted = tokens.some(item => item.key !== null && item.start > first.start && item.start < token.start)
  if (rest.length === 1 || interrupted)
    return result({ argument: unfilled.at(-1)!, start: token.start, end: token.end, value: valueBefore(draft, token, caret) })
  return result({ argument: unfilled.at(-1)!, start: first.start, end: token.end,
    value: [...rest.slice(0, -1).map(item => item.value), valueBefore(draft, token, caret)].join(' ') })
}

/** The completion request for the argument at the caret, with the other entered values as context. */
export function mcpPromptCompletionRequest(prompt: McpPromptDraft): McpCompletionRequest | null {
  const slot = prompt.slot
  if (!slot || !prompt.prompt.completions) return null
  const context = Object.fromEntries(Object.entries(prompt.values).filter(([name]) => name !== slot.argument.name))
  return { serverId: prompt.prompt.serverId, ref: { type: 'prompt', name: prompt.prompt.prompt }, argument: slot.argument.name, value: slot.value,
    context: Object.keys(context).length > 0 ? context : null }
}

/** A value as one token: quoted when it holds whitespace, is empty, or would read as a quote or `key=`. */
export function quoteMcpArgumentValue(value: string): string {
  if (value !== '' && !/\s/.test(value) && !/^["']/.test(value) && !keyPattern.test(value)) return value
  return value.includes('"') && !value.includes("'") ? `'${value}'` : `"${value}"`
}

/** The draft with `value` in place of the slot's text, and the caret after it (a space follows at the end). */
export function withMcpArgumentValue(draft: string, slot: McpArgumentSlot, value: string): { draft: string; caret: number } {
  const inserted = quoteMcpArgumentValue(value)
  const tail = draft.slice(slot.end)
  const separator = tail.length === 0 ? ' ' : ''
  return { draft: draft.slice(0, slot.start) + inserted + separator + tail, caret: slot.start + inserted.length + separator.length }
}
