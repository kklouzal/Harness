import { memo, useEffect, useLayoutEffect, useRef, useState, type KeyboardEvent, type PointerEvent } from 'react'
import { Icon } from './icons.tsx'
import { readRailWidth, railWidthAt, steppedRailWidth, usualRailWidth, writeRailWidth, type RailWidth } from './railWidth.ts'

/** A press that moved less than this is a click. */
const SLACK = 3
const DOUBLE_CLICK_MS = 600

/** The second click of a double click that has just opened the list falls on what is there now: it opens nothing. */
function ignoreSecondClick(): void {
  const over = new AbortController()
  window.addEventListener('click', (event) => {
    if (event.detail > 1) { event.preventDefault(); event.stopImmediatePropagation() }
    over.abort()
  }, { capture: true, signal: over.signal })
  setTimeout(() => over.abort(), DOUBLE_CLICK_MS)
}

/** What the frame's columns need to know (styles.css), without a render of the page. */
function applyRailWidth(frame: HTMLElement, { width, shut }: RailWidth): void {
  if (width === null) frame.style.removeProperty('--rail-chosen')
  else frame.style.setProperty('--rail-chosen', `${width}px`)
  if (shut) frame.dataset.rail = 'shut'
  else delete frame.dataset.rail
}

/**
 * The edge between Chat's list and its conversation, which changes the list's width: by dragging, with the arrow keys, and
 * back to the usual width by a double click. Far enough to the left the list is shut and this stays as a handle at the edge.
 * Only the frame's own columns change, so nothing in the conversation renders again. Phones show one pane at a time and have
 * no such edge.
 */
export const RailDivider = memo(function RailDivider({ railId, waiting }: {
  railId: string
  /** What waits for the person in the list, in words: a shut list says so here. */
  waiting: string
}) {
  const handle = useRef<HTMLDivElement>(null)
  /** Stands across the page: its smallest width is the list's, and its width the list's largest. */
  const measure = useRef<HTMLSpanElement>(null)
  const [choice, setChoice] = useState(() => readRailWidth(() => window.localStorage))
  const drag = useRef<{ pointerId: number; x: number; grab: number; moved: boolean; next: RailWidth; frame: number; ended: AbortController } | null>(null)
  /** The click that ends a drag. */
  const dragged = useRef(false)
  const frameOf = () => handle.current!.parentElement!
  const railOf = () => document.getElementById(railId)!
  /** The list's narrowest and widest, as the page's size and its open panels allow them now. */
  const limits = () => ({ least: parseFloat(getComputedStyle(measure.current!).minWidth), most: measure.current!.getBoundingClientRect().width })
  const choose = (next: RailWidth) => {
    setChoice(next)
    writeRailWidth(() => window.localStorage, next)
  }

  // Before the first paint, so the page never shows another width first.
  useLayoutEffect(() => applyRailWidth(frameOf(), choice), [choice])
  // What the separator says is what is on the screen: the window or a panel can leave less room than was chosen.
  const shut = choice.shut
  useLayoutEffect(() => {
    const element = handle.current!, rail = railOf()
    const say = () => {
      const now = frameOf().dataset.rail === 'shut' ? 0 : Math.round(rail.getBoundingClientRect().width)
      element.setAttribute('aria-valuenow', String(now))
      element.setAttribute('aria-valuemax', String(Math.max(now, Math.round(limits().most))))
      element.setAttribute('aria-valuetext', now === 0 ? 'Closed' : `${now} pixels wide`)
    }
    say()
    const observer = new ResizeObserver(say)
    observer.observe(rail)
    observer.observe(frameOf())
    return () => observer.disconnect()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [railId, shut])

  const release = () => {
    const current = drag.current
    if (!current) return null
    drag.current = null
    cancelAnimationFrame(current.frame)
    current.ended.abort()
    delete document.documentElement.dataset.railDragging
    return current
  }
  const cancel = () => { if (release()) applyRailWidth(frameOf(), choice) }
  useEffect(() => () => { release() }, [])

  const press = (event: PointerEvent<HTMLDivElement>) => {
    if (drag.current || !event.isPrimary || event.button !== 0) return
    dragged.current = false
    const left = frameOf().getBoundingClientRect().left
    const ended = new AbortController()
    drag.current = { pointerId: event.pointerId, x: event.clientX, moved: false, next: choice, frame: 0, ended,
      // The edge keeps its distance from the pointer, except that a shut list has no edge yet.
      grab: choice.shut ? 0 : event.clientX - left - railOf().getBoundingClientRect().width }
    event.currentTarget.setPointerCapture(event.pointerId)
    window.addEventListener('blur', cancel, { signal: ended.signal })
    window.addEventListener('keydown', (key) => {
      if (key.key !== 'Escape') return
      key.preventDefault()
      key.stopImmediatePropagation()
      cancel()
    }, { capture: true, signal: ended.signal })
  }
  const move = (event: PointerEvent<HTMLDivElement>) => {
    const current = drag.current
    if (!current || event.pointerId !== current.pointerId || !current.moved && Math.abs(event.clientX - current.x) < SLACK) return
    if (!current.moved) document.documentElement.dataset.railDragging = ''
    current.moved = true
    const x = event.clientX
    cancelAnimationFrame(current.frame)
    current.frame = requestAnimationFrame(() => {
      const frame = frameOf()
      current.next = railWidthAt(x - frame.getBoundingClientRect().left - current.grab, limits(), choice)
      applyRailWidth(frame, current.next)
    })
  }
  const drop = (event: PointerEvent<HTMLDivElement>) => {
    if (event.pointerId !== drag.current?.pointerId) return
    const { moved, grab } = release()!
    dragged.current = moved
    if (moved) choose(railWidthAt(event.clientX - frameOf().getBoundingClientRect().left - grab, limits(), choice))
  }
  // Of a press without a drag, and of a screen reader.
  const click = () => {
    if (dragged.current || !choice.shut) return
    ignoreSecondClick()
    choose({ ...choice, shut: false })
  }
  const step = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.altKey || event.ctrlKey || event.metaKey || event.shiftKey || drag.current) return
    const next = steppedRailWidth(event.key, choice, railOf().getBoundingClientRect().width, limits())
    if (!next) return
    event.preventDefault()
    choose(next)
  }
  const waits = choice.shut ? waiting : ''
  return <><span className="rail-divider-measure" ref={measure} /><div aria-controls={railId} aria-description={waits || undefined} aria-label="Width of the conversation list" aria-orientation="vertical" aria-valuemin={0} className="rail-divider"
    onClick={click} onDoubleClick={() => choose(usualRailWidth)}
    onKeyDown={step} onLostPointerCapture={cancel} onPointerDown={press} onPointerMove={move} onPointerUp={drop} ref={handle} role="separator" tabIndex={0}
    title={choice.shut ? ['Show the conversation list', waits].filter(Boolean).join('. ') : 'Drag to change the width. Double-click for the usual width.'}>
    {choice.shut && <Icon name="chevronRight" />}
    {waits !== '' && <span className="rail-divider-waiting" />}
  </div></>
})
