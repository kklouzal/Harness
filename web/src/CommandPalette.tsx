import { useEffect, useId, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { Dialog } from './AppPrimitives.tsx'
import { Icon, type IconName } from './icons.tsx'
import { paletteResults, groupPaletteItems, mergePaletteItems, PALETTE_REMOTE_SEARCH_MIN, type PaletteGroup, type PaletteItem } from './commandPalette.ts'
import { useFeedbackShell } from './FeedbackDialog.tsx'

/** A destination the palette offers; `run` goes there. */
export type PaletteDestination = PaletteItem & { run: () => void; icon?: IconName; searchOnly?: boolean }

const groupIcons: Record<PaletteGroup, IconName> = {
  Views: 'monitor', Actions: 'plus', Conversations: 'chat', Agents: 'agent', Account: 'account', Settings: 'sliders', Help: 'help',
}

/**
 * "Go to": one search over the views, a few actions, the conversations (the current agent's at once; by title across
 * every agent once two characters are typed), the agents, Account panels and (for an Administrator) the Settings sections. Typing
 * narrows the list, the arrow keys move through it and Enter goes to the highlighted destination. It is a modal
 * dialog: Escape or a press outside closes it and focus returns to where it was.
 */
export function CommandPalette({ destinations, searchConversations, shortcut, onClose }: {
  destinations: readonly PaletteDestination[]
  /** Conversations of any agent whose title contains the text (GET /api/conversations/search), as destinations. */
  searchConversations?: (text: string, signal: AbortSignal) => Promise<PaletteDestination[]>
  /** The key that opens it, shown as a reminder. */
  shortcut: string
  onClose: () => void
}) {
  const [query, setQuery] = useState('')
  const [activeId, setActiveId] = useState<string | null>(null)
  const list = useRef<HTMLDivElement>(null)
  const listId = useId()
  const text = query.trim()
  const [searchAttempt, setSearchAttempt] = useState(0)
  const [found, setFound] = useState<{ text: string; items: PaletteDestination[]; failed: boolean } | null>(null)
  useEffect(() => {
    if (!searchConversations || text.length < PALETTE_REMOTE_SEARCH_MIN) { setFound(null); return }
    const controller = new AbortController()
    // A short pause, so a typed word is one request; what is already listed stays usable meanwhile.
    const timer = window.setTimeout(() => {
      searchConversations(text, controller.signal).then(
        (items) => { if (!controller.signal.aborted) setFound({ text, items, failed: false }) },
        () => { if (!controller.signal.aborted) setFound({ text, items: [], failed: true }) })
    }, 250)
    return () => { window.clearTimeout(timer); controller.abort() }
  }, [searchConversations, text, searchAttempt])
  const current = found?.text === text ? found : null
  const searching = searchConversations && text.length >= PALETTE_REMOTE_SEARCH_MIN && !current
  const feedback = useFeedbackShell()
  const topics = useMemo(() => destinations.filter(item => item.searchOnly), [destinations])
  const offered = useMemo((): readonly PaletteDestination[] => {
    const available = destinations.filter(item => !item.searchOnly)
    const local: readonly PaletteDestination[] = feedback
      ? [...available, { id: 'action:feedback', group: 'Actions', label: 'Send feedback', icon: 'feedback', keywords: 'report problem idea question bug', run: feedback.open }]
      : available
    return current ? mergePaletteItems(local, current.items) : local
  }, [destinations, feedback, current])
  const sections = useMemo(() => groupPaletteItems(paletteResults(offered, topics, query)), [offered, topics, query])
  const shown = useMemo(() => sections.flatMap((section) => section.items), [sections])
  // A title search can add rows above a keyboard selection. Keep the
  // destination itself selected instead of opening whatever now has its index.
  const chosenIndex = activeId === null ? -1 : shown.findIndex(item => item.id === activeId)
  const activeIndex = activeId === null && shown.length ? 0 : chosenIndex
  useLayoutEffect(() => {
    if (list.current) list.current.scrollTop = 0
  }, [query])
  const optionId = (index: number) => `${listId}-option-${index}`
  const go = (destination: PaletteDestination | undefined) => {
    if (!destination) return
    onClose()
    destination.run()
  }
  const move = (index: number) => setActiveId(shown[index]!.id)
  // Keep a selected row in view after an asynchronous insertion, too.
  useLayoutEffect(() => {
    if (chosenIndex >= 0) list.current?.querySelector('[aria-selected="true"]')?.scrollIntoView({ block: 'nearest' })
  }, [chosenIndex])
  let position = 0
  return (
    <Dialog className="command-palette" description="Find a view, action, conversation, agent, setting or Help topic."
      footer={<div className="palette-shortcuts"><span><kbd>↑</kbd> <kbd>↓</kbd> Choose</span><span><kbd>Enter</kbd> Open</span><span><kbd>Esc</kbd> Close</span><kbd>{shortcut}</kbd></div>}
      onClose={onClose} title="Go to">
      <input
        aria-activedescendant={activeIndex >= 0 ? optionId(activeIndex) : undefined}
        aria-autocomplete="list"
        aria-controls={listId}
        aria-expanded="true"
        aria-label="Search views, actions, conversations, agents and settings"
        autoComplete="off"
        data-autofocus
        onChange={(event) => { setQuery(event.target.value); setActiveId(null) }}
        onKeyDown={(event) => {
          if (event.nativeEvent.isComposing || event.nativeEvent.keyCode === 229 || event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return
          if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
            event.preventDefault()
            if (shown.length > 0) {
              const down = event.key === 'ArrowDown'
              if (activeIndex < 0) move(down ? 0 : shown.length - 1)
              else move((activeIndex + (down ? 1 : shown.length - 1)) % shown.length)
            }
          } else if (event.key === 'Home' && shown.length > 0 && query === '') { event.preventDefault(); move(0) }
          else if (event.key === 'End' && shown.length > 0 && query === '') { event.preventDefault(); move(shown.length - 1) }
          else if (event.key === 'Enter') { event.preventDefault(); go(shown[activeIndex]) }
        }}
        placeholder="Search Harness…"
        role="combobox"
        spellCheck={false}
        type="text"
        value={query}
      />
      <div aria-label="Destinations" className="command-palette-list" id={listId} ref={list} role="listbox">
        {sections.map((section) => (
          <div aria-label={section.group} className={section.group === 'Help' ? 'palette-help' : undefined} key={section.group} role="group">
            <p aria-hidden="true" className="eyebrow">{section.group}</p>
            {section.items.map((item) => {
              const index = position++
              return (
                // The input keeps focus; a press goes to the destination without moving it first.
                <div aria-selected={index === activeIndex} className="command-palette-option" id={optionId(index)} key={item.id}
                  onClick={() => go(item)} onMouseDown={(event) => event.preventDefault()} onMouseMove={() => { if (index !== activeIndex) setActiveId(item.id) }} role="option">
                  <Icon name={item.icon ?? groupIcons[item.group]} />
                  <span title={item.label}>{item.label}</span>
                  {item.detail && <small title={item.detail}>{item.detail}</small>}
                </div>
              )
            })}
          </div>
        ))}
      </div>
      <p className="muted command-palette-empty" role="status">{searching ? 'Searching conversations…'
        : current?.failed ? <>Could not search other agents’ conversations. <button className="link-button" onClick={() => {
          list.current?.closest('dialog')?.querySelector('input')?.focus()
          setFound(null)
          setSearchAttempt(value => value + 1)
        }} type="button">Retry search</button></>
        : shown.length === 0 ? 'Nothing matches. Try a view, a conversation title or an agent name.'
        : activeIndex < 0 ? 'Results changed. Choose a destination.' : ''}</p>
    </Dialog>
  )
}
