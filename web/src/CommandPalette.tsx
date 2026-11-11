import { useId, useMemo, useState } from 'react'
import { Dialog } from './AppPrimitives.tsx'
import { filterPaletteItems, groupPaletteItems, type PaletteItem } from './commandPalette.ts'

/** A destination the palette offers; `run` goes there. */
export type PaletteDestination = PaletteItem & { run: () => void }

/**
 * "Go to": one search over the views, the current agent's conversations, the agents and (for an Administrator) the
 * Settings sections. Typing narrows the list, the arrow keys move through it and Enter goes to the highlighted
 * destination. It is a modal dialog: Escape or a press outside closes it and focus returns to where it was.
 */
export function CommandPalette({ destinations, shortcut, onClose }: {
  destinations: readonly PaletteDestination[]
  /** The key that opens it, shown as a reminder. */
  shortcut: string
  onClose: () => void
}) {
  const [query, setQuery] = useState('')
  const [active, setActive] = useState(0)
  const listId = useId()
  const sections = useMemo(() => groupPaletteItems(filterPaletteItems(destinations, query)), [destinations, query])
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
    <Dialog className="command-palette" description={`Type to search; ↑ and ↓ move, Enter opens. ${shortcut} opens this from anywhere.`}
      onClose={onClose} title="Go to">
      <input
        aria-activedescendant={shown.length > 0 ? optionId(activeIndex) : undefined}
        aria-autocomplete="list"
        aria-controls={listId}
        aria-expanded="true"
        aria-label="Search views, conversations, agents and settings"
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
        placeholder="Search…"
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
                  <span>{item.label}</span>
                  {item.detail && <small>{item.detail}</small>}
                </div>
              )
            })}
          </div>
        ))}
      </div>
      <p className="muted command-palette-empty" role="status">{shown.length === 0 ? 'Nothing matches. Try a view, a conversation title or an agent name.' : ''}</p>
    </Dialog>
  )
}
