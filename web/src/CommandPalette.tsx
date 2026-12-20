import { useEffect, useId, useMemo, useState } from 'react'
import { Dialog } from './AppPrimitives.tsx'
import { filterPaletteItems, groupPaletteItems, mergePaletteItems, PALETTE_REMOTE_SEARCH_MIN, type PaletteItem } from './commandPalette.ts'
import { useFeedbackShell } from './FeedbackDialog.tsx'

/** A destination the palette offers; `run` goes there. */
export type PaletteDestination = PaletteItem & { run: () => void }

/**
 * "Go to": one search over the views, a few actions, the conversations (the current agent's at once; by title across
 * every agent once two characters are typed), the agents and (for an Administrator) the Settings sections. Typing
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
  const [active, setActive] = useState(0)
  const listId = useId()
  const text = query.trim()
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
  }, [searchConversations, text])
  const current = found?.text === text ? found : null
  const searching = searchConversations && text.length >= PALETTE_REMOTE_SEARCH_MIN && !current
  const feedback = useFeedbackShell()
  const offered = useMemo((): readonly PaletteDestination[] => {
    const local = feedback
      ? [...destinations, { id: 'action:feedback', group: 'Actions' as const, label: 'Send feedback', keywords: 'report problem idea question bug', run: feedback.open }]
      : destinations
    return current ? mergePaletteItems(local, current.items) : local
  }, [destinations, feedback, current])
  const sections = useMemo(() => groupPaletteItems(filterPaletteItems(offered, query)), [offered, query])
  const shown = useMemo(() => sections.flatMap((section) => section.items), [sections])
  const activeIndex = Math.min(active, shown.length - 1)
  const optionId = (index: number) => `${listId}-option-${index}`
  const go = (destination: PaletteDestination | undefined) => {
    if (!destination) return
    onClose()
    destination.run()
  }
  const move = (index: number) => {
    setActive(index)
    document.getElementById(optionId(index))?.scrollIntoView({ block: 'nearest' })
  }
  let position = 0
  return (
    <Dialog className="command-palette" description={`Use ↑ and ↓ to choose, then Enter to open. ${shortcut} opens this from anywhere.`}
      onClose={onClose} title="Go to">
      <input
        aria-activedescendant={shown.length > 0 ? optionId(activeIndex) : undefined}
        aria-autocomplete="list"
        aria-controls={listId}
        aria-expanded="true"
        aria-label="Search views, actions, conversations, agents and settings"
        autoComplete="off"
        data-autofocus
        onChange={(event) => { setQuery(event.target.value); setActive(0) }}
        onKeyDown={(event) => {
          if (event.nativeEvent.isComposing) return
          if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
            event.preventDefault()
            if (shown.length > 0) move((activeIndex + (event.key === 'ArrowDown' ? 1 : shown.length - 1)) % shown.length)
          } else if (event.key === 'Home' && shown.length > 0 && query === '') { event.preventDefault(); move(0) }
          else if (event.key === 'End' && shown.length > 0 && query === '') { event.preventDefault(); move(shown.length - 1) }
          else if (event.key === 'Enter') { event.preventDefault(); go(shown[activeIndex]) }
        }}
        placeholder="Find a view, action, conversation or agent…"
        role="combobox"
        spellCheck={false}
        type="text"
        value={query}
      />
      <div aria-label="Destinations" className="command-palette-list" id={listId} role="listbox">
        {sections.map((section) => (
          <div aria-label={section.group} key={section.group} role="group">
            <p aria-hidden="true" className="eyebrow">{section.group}</p>
            {section.items.map((item) => {
              const index = position++
              return (
                // The input keeps focus; a press goes to the destination without moving it first.
                <div aria-selected={index === activeIndex} className="command-palette-option" id={optionId(index)} key={item.id}
                  onClick={() => go(item)} onMouseDown={(event) => event.preventDefault()} onMouseMove={() => { if (index !== activeIndex) setActive(index) }} role="option">
                  <span title={item.label}>{item.label}</span>
                  {item.detail && <small title={item.detail}>{item.detail}</small>}
                </div>
              )
            })}
          </div>
        ))}
      </div>
      <p className="muted command-palette-empty" role="status">{searching ? 'Searching conversations…' : shown.length === 0 ? 'Nothing matches. Try a view, a conversation title or an agent name.' : ''}{
        current?.failed ? `${shown.length === 0 ? ' ' : ''}Other agents’ conversations could not be searched.` : ''}</p>
    </Dialog>
  )
}
