import { useEffect, useId, useLayoutEffect, useReducer, useRef, useState, type FocusEvent, type KeyboardEvent, type ReactNode, type RefObject } from 'react'
import {
  completeSlashCommand,
  initialSlashMenuState,
  matchSlashCommands,
  slashCommandIsTyped,
  slashMenuKey,
  slashMenuReducer,
  slashMenuView,
  type CommandCatalog,
  type CommandListing,
  type CommandNotice,
} from './slashCommands.ts'
import { KeyboardScrollable, MessageBody } from './messageBody.ts'

type ListingRead = { conversationId: string; listing: CommandListing | null; error: string | null }

/**
 * Slash-command autocomplete for the composer textarea, which becomes its
 * combobox. Each opening re-reads the conversation's listing (templates are
 * files that may change on disk) while showing the last one for it meanwhile.
 * `complete` receives the replacement draft.
 */
export function useSlashCommandMenu({ catalog, conversationId, draft, enabled, complete }: {
  catalog: CommandCatalog
  conversationId: string | null
  draft: string
  enabled: boolean
  complete: (draft: string) => void
}): {
  inputProps: {
    ref: RefObject<HTMLTextAreaElement | null>
    role: 'combobox'
    'aria-autocomplete': 'list'
    'aria-controls': string
    'aria-expanded': boolean
    'aria-activedescendant': string | undefined
    onFocus: () => void
    onBlur: (event: FocusEvent) => void
  }
  /** True when the key was consumed by the menu. */
  handleKeyDown: (event: KeyboardEvent<HTMLTextAreaElement>) => boolean
  menu: ReactNode
} {
  const id = useId()
  const listboxId = `${id}-commands`
  const inputRef = useRef<HTMLTextAreaElement>(null)
  const popoverRef = useRef<HTMLDivElement>(null)
  const listboxRef = useRef<HTMLUListElement>(null)
  const [state, dispatch] = useReducer(slashMenuReducer, initialSlashMenuState)
  const [read, setRead] = useState<ListingRead | null>(null)
  const ready = enabled && conversationId !== null
  // Whether the menu is open does not depend on the listing, so the read keys on it.
  const opened = slashMenuView(state, draft, ready, 0)
  const currentRead = read?.conversationId === conversationId ? read : null
  const listing = currentRead?.listing ?? null
  const options = listing && opened.open ? matchSlashCommands(listing.commands, opened.query) : []
  const view = slashMenuView(state, draft, ready, options.length)
  const optionId = (index: number) => `${id}-command-${index}`

  // Layout phase: the last listing is shown in the first painted frame of an opening.
  useLayoutEffect(() => {
    if (!opened.open || !conversationId) return
    const controller = new AbortController()
    setRead((current) => ({
      conversationId,
      listing: current?.conversationId === conversationId ? current.listing : catalog.latest(conversationId),
      error: null,
    }))
    catalog.load(conversationId, controller.signal).then(
      (loaded) => { if (!controller.signal.aborted) setRead({ conversationId, listing: loaded, error: null }) },
      (reason: unknown) => {
        if (!controller.signal.aborted) setRead((current) => ({
          conversationId,
          listing: current?.conversationId === conversationId ? current.listing : null,
          error: reason instanceof Error ? reason.message : 'Slash commands could not be loaded.',
        }))
      },
    )
    return () => controller.abort()
  }, [opened.open, conversationId, catalog])

  useEffect(() => {
    if (view.activeIndex >= 0) listboxRef.current?.children[view.activeIndex]?.scrollIntoView({ block: 'nearest' })
  }, [view.activeIndex])

  const choose = (index: number) => {
    const command = options[index]
    if (command) complete(completeSlashCommand(command))
  }
  // Focus may move between the textarea and the menu's diagnostics; the menu
  // closes once it leaves both.
  const blur = (event: FocusEvent) => {
    const next = event.relatedTarget
    if (!(next instanceof Node && (next === inputRef.current || popoverRef.current?.contains(next)))) dispatch({ type: 'blur' })
  }

  const diagnostics = view.open ? listing?.diagnostics ?? [] : []
  const failure = currentRead?.error ? `Slash commands could not be loaded. ${currentRead.error}` : null
  const status = !view.open ? ''
    : !listing ? failure ?? 'Loading slash commands…'
      : `${options.length === 0 ? 'No matching slash commands' : `${options.length} slash command${options.length === 1 ? '' : 's'}`}${
        diagnostics.length > 0 ? `; ${diagnostics.length} template problem${diagnostics.length === 1 ? '' : 's'}` : ''}.`

  const menu = <>
    <span aria-atomic="true" aria-live="polite" className="visually-hidden" role="status">{status}</span>
    <div
      className="slash-command-menu"
      hidden={!view.open}
      onBlur={blur}
      onKeyDown={(event) => {
        if (event.key !== 'Escape') return
        event.preventDefault()
        dispatch({ type: 'dismiss', draft })
        inputRef.current?.focus()
      }}
      // Pointer selection keeps focus (and the caret) in the composer.
      onMouseDown={(event) => event.preventDefault()}
      ref={popoverRef}
    >
      <ul aria-label="Slash commands" className="slash-command-options" id={listboxId} ref={listboxRef} role="listbox">
        {options.map((command, index) => (
          <li
            aria-selected={index === view.activeIndex}
            className="slash-command-option"
            id={optionId(index)}
            key={command.name}
            onClick={() => choose(index)}
            onMouseMove={() => { if (index !== view.activeIndex) dispatch({ type: 'activate', query: view.query, index }) }}
            role="option"
          >
            <span className="slash-command-name">/{command.name}</span>
            {command.argumentHint && <span className="slash-command-hint">{command.argumentHint}</span>}
            {(command.description || command.mcp) && <span className="slash-command-description">
              {command.mcp && <span className="slash-command-source">MCP · {command.mcp.serverName}</span>}
              {command.description}
            </span>}
          </li>
        ))}
      </ul>
      {view.open && (!listing || options.length === 0) && <p className="slash-command-status">
        {listing ? 'No matching slash command. Enter sends this text as a message.' : failure ?? 'Loading slash commands…'}
      </p>}
      {view.open && listing && failure && <p className="slash-command-status">{failure} Showing the last loaded list.</p>}
      {diagnostics.length > 0 && <details className="slash-command-diagnostics">
        <summary>{diagnostics.length} command template problem{diagnostics.length === 1 ? '' : 's'}</summary>
        <ul>{diagnostics.map((diagnostic, index) => <li key={index}>
          <code>{diagnostic.path ?? `${diagnostic.source} template${diagnostic.name ? ` ${diagnostic.name}` : ''}`}</code>
          <span>{diagnostic.severity === 'warning' ? 'Warning: ' : 'Not loaded: '}{diagnostic.message}</span>
        </li>)}</ul>
      </details>}
    </div>
  </>

  return {
    inputProps: {
      ref: inputRef,
      role: 'combobox',
      'aria-autocomplete': 'list',
      'aria-controls': listboxId,
      'aria-expanded': view.open,
      'aria-activedescendant': view.activeIndex >= 0 ? optionId(view.activeIndex) : undefined,
      onFocus: () => dispatch({ type: 'focus' }),
      onBlur: blur,
    },
    handleKeyDown: (event) => {
      const outcome = slashMenuKey(view, options.length, draft, {
        key: event.key,
        shiftKey: event.shiftKey,
        modified: event.altKey || event.ctrlKey || event.metaKey,
        composing: event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229,
      }, slashCommandIsTyped(options[view.activeIndex], view.query))
      if (!outcome.handled) return false
      event.preventDefault()
      if (outcome.action) dispatch(outcome.action)
      if (outcome.complete !== null) choose(outcome.complete)
      return true
    },
    menu,
  }
}

/**
 * A command's reply near the composer; while the request runs it offers Cancel instead of Dismiss. Both forms
 * share one root element, so the live region that announced "Running /btw…" stays in the document
 * and announces the side answer that replaces it.
 */
export function SlashCommandNotice({ notice, dismiss, cancel }: { notice: CommandNotice; dismiss: () => void; cancel: () => void }) {
  if (notice.sideQuestion !== undefined) return <div aria-label="Side answer" className="slash-command-notice side-answer" role="status">
    <div className="side-answer-body">
      <p className="side-answer-label">Side answer · not added to the conversation</p>
      <p className="side-answer-question">{notice.sideQuestion}</p>
      <MessageBody content={notice.text} kind="assistant" />
    </div>
    <button aria-label="Dismiss side answer" onClick={dismiss} type="button">Dismiss</button>
  </div>
  // A long reply (such as an /mcp listing) scrolls inside the notice, by keyboard as well.
  return <div className={`slash-command-notice ${notice.tone}`} role="status">
    <KeyboardScrollable as="div" className="slash-command-notice-text" contentKey={notice.text} label="Command result">{notice.text}</KeyboardScrollable>
    {notice.pending
      ? <button aria-label="Cancel the running command" onClick={cancel} type="button">Cancel</button>
      : <button aria-label="Dismiss command result" onClick={dismiss} type="button">Dismiss</button>}
  </div>
}
