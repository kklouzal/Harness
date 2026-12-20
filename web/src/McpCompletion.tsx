import { useEffect, useId, useRef, useState, type FocusEvent, type KeyboardEvent, type ReactNode, type RefObject } from 'react'
import { api, failureText, jsonRequest } from './appApi.ts'
import {
  mcpCompletionStatus,
  mcpPaths,
  MCP_COMPLETION_DEBOUNCE_MILLISECONDS,
  MCP_MAX_SUGGESTIONS,
  readMcpCompletion,
  mcpSuggestionKey,
  type McpCompletionRequest,
  type McpCompletionView,
} from './mcp.ts'
import { mcpPromptCompletionRequest, readMcpPromptDraft, withMcpArgumentValue } from './mcpPromptArguments.ts'
import { parseSlashCommand, type CommandCatalog } from './slashCommands.ts'

// MCP completions (`POST /api/conversations/{id}/mcp/complete`) for prompt-command arguments in the
// composer and for resource-template variables in the resource picker. Requests are debounced, a changed
// value aborts the one in flight, and a failure is a quiet status line: suggestions never block typing.

type CompletionRead = McpCompletionView & { key: string; slot: string }

const idle: McpCompletionView = { status: 'idle', values: [], hasMore: false, error: null }

export function useMcpCompletion(conversationId: string | null, body: McpCompletionRequest | null, request: typeof api = api): McpCompletionView {
  const key = conversationId !== null && body !== null ? JSON.stringify([conversationId, body]) : null
  const slot = conversationId !== null && body !== null ? JSON.stringify([conversationId, body.serverId, body.ref, body.argument]) : null
  const [read, setRead] = useState<CompletionRead | null>(null)
  useEffect(() => {
    if (key === null || slot === null || conversationId === null || body === null) return
    const controller = new AbortController()
    const timer = window.setTimeout(() => {
      setRead(current => ({ key, slot, status: 'loading', values: current?.slot === slot ? current.values : [], hasMore: false, error: null }))
      request<unknown>(mcpPaths.complete(conversationId), { ...jsonRequest(body), signal: controller.signal }).then(value => {
        const completion = readMcpCompletion(value)
        if (!controller.signal.aborted) setRead({ key, slot, status: 'loaded', values: completion.values.slice(0, MCP_MAX_SUGGESTIONS),
          hasMore: completion.hasMore || completion.values.length > MCP_MAX_SUGGESTIONS, error: null })
      }).catch((failure: unknown) => {
        if (!controller.signal.aborted) setRead({ key, slot, status: 'failed', values: [], hasMore: false, error: failureText(failure, 'The server did not answer.') })
      })
    }, MCP_COMPLETION_DEBOUNCE_MILLISECONDS)
    return () => { window.clearTimeout(timer); controller.abort() }
    // The key is the request body; request is a stable injected client.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key])
  if (key === null || read === null || read.slot !== slot) return key === null ? idle : { ...idle, status: 'loading' }
  return read.key === key ? read : { ...read, status: 'loading', error: null }
}

/** The active suggestion belongs to the list it was chosen in (`listKey`), so a new list starts with none. */
export function useSuggestionCursor(listKey: string | null, count: number) {
  const [cursor, setCursor] = useState<{ listKey: string | null; index: number }>({ listKey: null, index: -1 })
  const activeIndex = cursor.listKey === listKey && listKey !== null ? Math.min(cursor.index, count - 1) : -1
  return {
    activeIndex,
    move: (step: 1 | -1) => setCursor({ listKey, index: activeIndex < 0 ? (step === 1 ? 0 : count - 1) : (activeIndex + step + count) % count }),
    activate: (index: number) => { if (index !== activeIndex) setCursor({ listKey, index }) },
  }
}

export const keyOf = (event: KeyboardEvent) => ({
  key: event.key, shiftKey: event.shiftKey, modified: event.altKey || event.ctrlKey || event.metaKey,
  composing: event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229,
})

/** The suggestion listbox; pointer choice keeps focus (and the caret) in the input. */
export function McpSuggestionList({ id, label, values, activeIndex, onChoose, onActivate }: {
  id: string; label: string; values: readonly string[]; activeIndex: number; onChoose: (index: number) => void; onActivate: (index: number) => void
}) {
  const list = useRef<HTMLUListElement>(null)
  useEffect(() => {
    if (activeIndex >= 0) list.current?.children[activeIndex]?.scrollIntoView({ block: 'nearest' })
  }, [activeIndex])
  return <ul aria-label={label} className="slash-command-options mcp-suggestions" id={id} onMouseDown={event => event.preventDefault()} ref={list} role="listbox">
    {values.map((value, index) => <li aria-selected={index === activeIndex} className="slash-command-option mcp-suggestion" id={`${id}-${index}`} key={`${index}:${value}`}
      onClick={() => onChoose(index)} onMouseMove={() => onActivate(index)} role="option">
      <span className="mcp-suggestion-value">{value === '' ? '(empty)' : value}</span>
    </li>)}
  </ul>
}

/**
 * Argument help for an MCP prompt command in the composer textarea: the prompt's arguments with the
 * current one marked, and (when the server offers completions) value suggestions for the argument at
 * the caret. `complete` receives the new draft and caret.
 */
export function useMcpArgumentMenu({ catalog, conversationId, draft, caret, enabled, inputRef, complete, request = api }: {
  catalog: CommandCatalog
  conversationId: string | null
  draft: string
  caret: number
  enabled: boolean
  inputRef: RefObject<HTMLTextAreaElement | null>
  complete: (draft: string, caret: number) => void
  request?: typeof api
}): {
  /** Combobox attributes while suggestions are offered, else null (the slash menu's apply). */
  comboboxProps: { 'aria-controls': string | undefined; 'aria-expanded': boolean; 'aria-activedescendant': string | undefined } | null
  onFocus: () => void
  onBlur: (event: FocusEvent) => void
  handleKeyDown: (event: KeyboardEvent<HTMLTextAreaElement>) => boolean
  menu: ReactNode
} {
  const id = useId()
  const listboxId = `${id}-suggestions`
  const popoverRef = useRef<HTMLDivElement>(null)
  const [focused, setFocused] = useState(false)
  const [dismissedDraft, setDismissedDraft] = useState<string | null>(null)
  const [loadedFor, setLoadedFor] = useState<string | null>(null)
  const listing = conversationId === null ? null : catalog.latest(conversationId)
  const commandShaped = enabled && focused && conversationId !== null && parseSlashCommand(draft) !== null && /\s/.test(draft)
  // A restored or pasted draft may name a prompt before the slash menu ever loaded the listing.
  useEffect(() => {
    if (!commandShaped || listing !== null || conversationId === null || loadedFor === conversationId) return
    const controller = new AbortController()
    catalog.load(conversationId, controller.signal).then(() => { if (!controller.signal.aborted) setLoadedFor(conversationId) },
      () => { if (!controller.signal.aborted) setLoadedFor(conversationId) })
    return () => controller.abort()
  }, [catalog, commandShaped, conversationId, listing, loadedFor])

  const prompt = commandShaped ? readMcpPromptDraft(draft, caret, listing) : null
  const open = prompt !== null && prompt.prompt.arguments.length > 0 && dismissedDraft !== draft
  const body = open ? mcpPromptCompletionRequest(prompt) : null
  const completion = useMcpCompletion(conversationId, body, request)
  const offered = body !== null
  const values = offered ? completion.values : []
  const listKey = offered ? JSON.stringify([body.argument, completion.values]) : null
  const cursor = useSuggestionCursor(listKey, values.length)

  const choose = (index: number) => {
    const value = values[index]
    if (value === undefined || !prompt?.slot) return
    const next = withMcpArgumentValue(draft, prompt.slot, value)
    complete(next.draft, next.caret)
  }
  const blur = (event: FocusEvent) => {
    const next = event.relatedTarget
    if (!(next instanceof Node && (next === inputRef.current || popoverRef.current?.contains(next)))) setFocused(false)
  }
  const status = offered ? mcpCompletionStatus(completion) : null
  const slot = prompt?.slot ?? null
  const menu = <>
    <span aria-atomic="true" aria-live="polite" className="visually-hidden" role="status">
      {open && offered && completion.status === 'loaded' ? `${values.length} suggestion${values.length === 1 ? '' : 's'} for ${body.argument}.` : ''}
    </span>
    <div className="slash-command-menu mcp-argument-menu" hidden={!open} onBlur={blur} onMouseDown={event => event.preventDefault()} ref={popoverRef}>
      {open && <>
        <p className="mcp-argument-heading">
          <span className="slash-command-name">/{prompt.command.name}</span>
          <span className="slash-command-source">MCP · {prompt.prompt.serverName}</span>
          <span className="mcp-argument-help">{slot ? `Value for ${slot.argument.name}` : 'Arguments'}: name=value or in order; quote values with spaces.</span>
        </p>
        <ul aria-label={`/${prompt.command.name} arguments`} className="mcp-argument-names">
          {prompt.prompt.arguments.map(argument => <li aria-current={slot?.argument.name === argument.name ? 'true' : undefined}
            className={prompt.values[argument.name] !== undefined ? 'filled' : undefined} key={argument.name}>
            <code>{argument.name}</code>{argument.required ? <small>required</small> : <small>optional</small>}
          </li>)}
        </ul>
        {slot?.argument.description && <p className="slash-command-status mcp-argument-description">{slot.argument.description}</p>}
        {offered && values.length > 0 && <McpSuggestionList activeIndex={cursor.activeIndex} id={listboxId} label={`Suggestions for ${body.argument}`}
          onActivate={cursor.activate} onChoose={choose} values={values} />}
        {status && <p className="slash-command-status">{status}</p>}
      </>}
    </div>
  </>
  return {
    comboboxProps: open && offered ? {
      'aria-controls': values.length > 0 ? listboxId : undefined,
      'aria-expanded': values.length > 0,
      'aria-activedescendant': cursor.activeIndex >= 0 ? `${listboxId}-${cursor.activeIndex}` : undefined,
    } : null,
    onFocus: () => setFocused(true),
    onBlur: blur,
    handleKeyDown: (event) => {
      const outcome = mcpSuggestionKey(open, values.length, cursor.activeIndex, keyOf(event))
      if (!outcome.handled) return false
      event.preventDefault()
      if (outcome.dismiss) setDismissedDraft(draft)
      if (outcome.step !== null) cursor.move(outcome.step)
      if (outcome.choose !== null) choose(outcome.choose)
      return true
    },
    menu,
  }
}
