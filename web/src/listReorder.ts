// Moving a row of the rail's lists by hand (listOrder.ts keeps the order): with the mouse, by touch after a long press, and
// with Alt and the arrow keys. The lists are plain rows in one direction, so this follows the pointer itself: nothing renders
// while a row is dragged, a press still opens a row at once, and a finger still scrolls.
//
// The markup says what can be moved: `data-reorder-list` on a list, `data-reorder-id` on each of its rows, which are its
// children, and `data-reorder-grip` on the row's button (or the row, when that is the button). `data-reorder-extra` marks a row
// that is shown below the others although the list does not reach that far (the open chat from before the loaded pages):
// nothing can go below it.

/** `after`: the row directly above the new place, null for the top. `place` counts from 1. */
export type RowMove = { list: string; id: string; after: string | null; name: string; place: number; total: number }

/** A mouse moved further than this drags; less is a click. */
const MOUSE_SLACK = 5
/** A finger or a pen held this long takes the row, before the browser's own long press. One that moves further than the slack scrolls. */
const HOLD_MS = 400
const TOUCH_SLACK = 8
/** Near the edge of the list it scrolls, by up to this many pixels in a millisecond. */
const EDGE = 40
const EDGE_SPEED = 0.7

type RowPlace = { id: string; middle: number; extra: boolean }

/** The row that one dropped at `y` goes below: null for the top, undefined when that is where it is. */
export function dropBelow(rows: readonly RowPlace[], id: string, y: number): string | null | undefined {
  let after: string | null = null, above: string | null = null, passed = false
  for (const row of rows) {
    if (row.id === id) { passed = true; continue }
    if (row.extra) continue
    if (!passed) above = row.id
    if (y > row.middle) after = row.id
  }
  return after === above ? undefined : after
}

/** The row that a step up (-1) or down (1) puts `id` below; undefined at the end of the list. */
export function stepBelow(ids: readonly string[], id: string, step: -1 | 1): string | null | undefined {
  const index = ids.indexOf(id), to = index + step
  if (index < 0 || to < 0 || to >= ids.length) return undefined
  return step > 0 ? ids[to]! : ids[to - 1] ?? null
}

type Grip = { grip: HTMLElement; row: HTMLElement; list: HTMLElement; id: string }

function gripOf(target: EventTarget | null): Grip | null {
  const grip = target instanceof Element ? target.closest<HTMLElement>('[data-reorder-grip]') : null
  const row = grip?.closest<HTMLElement>('[data-reorder-id]')
  const list = row?.parentElement
  return grip && row && list?.dataset.reorderList ? { grip, row, list, id: row.dataset.reorderId! } : null
}

const rowsOf = (list: HTMLElement) => [...list.querySelectorAll<HTMLElement>(':scope > [data-reorder-id]')]
const isExtra = (row: HTMLElement) => row.dataset.reorderExtra !== undefined

/** The move that puts the grip's row below `after`, in the words of its list. */
function rowMove({ grip, list, id }: Grip, after: string | null): RowMove {
  const others = rowsOf(list).filter((row) => row.dataset.reorderId !== id && !isExtra(row)).map((row) => row.dataset.reorderId!)
  return { list: list.dataset.reorderList!, id, after, name: grip.querySelector('strong')?.textContent ?? '',
    place: after === null ? 1 : others.indexOf(after) + 2, total: others.length + 1 }
}

function scrollerOf(element: HTMLElement): HTMLElement | null {
  for (let next: HTMLElement | null = element; next; next = next.parentElement)
    if (next.scrollHeight > next.clientHeight && /auto|scroll/.test(getComputedStyle(next).overflowY)) return next
  return null
}

/** The row's button again, under the pointer: a picture, which nothing but the eye finds. */
function pictureOf(grip: HTMLElement): HTMLElement {
  const picture = grip.cloneNode(true) as HTMLElement
  for (const element of [picture, ...picture.querySelectorAll<HTMLElement>('*')])
    for (const name of element.getAttributeNames()) if (name === 'id' || name.startsWith('data-reorder') || name === 'aria-controls') element.removeAttribute(name)
  const { left, width, height } = grip.getBoundingClientRect()
  picture.classList.add('reorder-picture')
  picture.setAttribute('aria-hidden', 'true')
  picture.inert = true
  Object.assign(picture.style, { left: `${left}px`, width: `${width}px`, height: `${height}px` })
  return picture
}

/** Lets the rows inside `container` be moved until the returned function is called. `moved` hears of each move. */
export function attachReorder(container: HTMLElement, moved: (move: RowMove) => void): () => void {
  const attached = new AbortController()
  /** The button or finger is down on a row; `drag` once that row moves with it. */
  let press: Grip & { pointerId: number; touch: boolean; x: number; y: number; moved: boolean; offset: number; ended: AbortController; hold: ReturnType<typeof setTimeout> | null } | null = null
  let drag: { picture: HTMLElement; line: HTMLElement; scroller: HTMLElement | null; frame: number; last: number; after: string | null | undefined } | null = null

  const end = () => {
    if (drag) {
      cancelAnimationFrame(drag.frame)
      drag.picture.remove()
      drag.line.remove()
      delete press!.row.dataset.reordering
      delete document.documentElement.dataset.reordering
      drag = null
      // A finger that only stayed a little long still opens the row.
      if (press!.moved) ignoreClick()
    }
    if (press?.hold) clearTimeout(press.hold)
    press?.ended.abort()
    press = null
  }

  /** The click that ends a drag opens nothing. */
  const ignoreClick = () => {
    const over = new AbortController()
    window.addEventListener('click', (event) => { event.preventDefault(); event.stopImmediatePropagation(); over.abort() }, { capture: true, signal: over.signal })
    window.addEventListener('pointerdown', () => over.abort(), { capture: true, signal: over.signal })
    setTimeout(() => over.abort(), 300)
  }

  const follow = (now: number) => {
    if (!press || !drag) return
    const { row, list, y, offset } = press
    if (!row.isConnected || !list.isConnected) { end(); return }
    const { scroller, picture, line } = drag
    const bounds = scroller?.getBoundingClientRect()
    if (scroller && bounds) {
      const beyond = y < bounds.top + EDGE ? y - bounds.top - EDGE : y > bounds.bottom - EDGE ? y - bounds.bottom + EDGE : 0
      if (beyond !== 0) scroller.scrollTop += Math.max(-1, Math.min(1, beyond / EDGE)) * EDGE_SPEED * (now - drag.last)
    }
    drag.last = now
    const rows = rowsOf(list), boxes = rows.map((item) => item.getBoundingClientRect())
    const after = drag.after = dropBelow(rows.map((item, index) => ({ id: item.dataset.reorderId!, extra: isExtra(item),
      middle: boxes[index]!.top + boxes[index]!.height / 2 })), row.dataset.reorderId!, y)
    picture.style.top = `${y - offset}px`
    const above = after ? rows.findIndex((item) => item.dataset.reorderId === after) : -1
    const at = above < 0 ? boxes[0]!.top : boxes[above]!.bottom
    line.hidden = after === undefined || bounds !== undefined && (at < bounds.top - 1 || at > bounds.bottom + 1)
    Object.assign(line.style, { top: `${at}px`, left: `${boxes[0]!.left}px`, width: `${boxes[0]!.width}px` })
  }

  const begin = () => {
    if (!press || drag || rowsOf(press.list).length < 2) return
    const { grip, row, pointerId } = press
    const line = document.createElement('div')
    line.className = 'reorder-line'
    line.setAttribute('aria-hidden', 'true')
    drag = { picture: pictureOf(grip), line, scroller: scrollerOf(container), frame: 0, last: performance.now(), after: undefined }
    container.append(drag.picture, line)
    row.dataset.reordering = ''
    document.documentElement.dataset.reordering = ''
    // Its moves arrive wherever the pointer goes, over an embedded page too.
    try { grip.setPointerCapture(pointerId) } catch { /* The pointer is gone: its end follows. */ }
    const frame = (now: number) => {
      follow(now)
      if (drag) drag.frame = requestAnimationFrame(frame)
    }
    frame(drag.last)
  }

  container.addEventListener('pointerdown', (event) => {
    // A second finger, or a press whose end never came.
    if (press) { end(); return }
    const held = event.isPrimary && event.button === 0 && !event.ctrlKey ? gripOf(event.target) : null
    if (!held) return
    // A pen scrolls too.
    const ended = new AbortController(), touch = event.pointerType !== 'mouse'
    press = { ...held, pointerId: event.pointerId, touch, x: event.clientX, y: event.clientY, moved: false,
      offset: event.clientY - held.grip.getBoundingClientRect().top, ended, hold: touch ? setTimeout(begin, HOLD_MS) : null }
    const { x, y } = press, during = { signal: ended.signal }
    window.addEventListener('pointermove', (next) => {
      if (!press || next.pointerId !== press.pointerId) return
      const far = Math.hypot(next.clientX - x, next.clientY - y)
      if (!drag && press.touch && far > TOUCH_SLACK) { end(); return }
      press.y = next.clientY
      if (far < MOUSE_SLACK) return
      press.moved = true
      if (!press.touch) begin()
    }, during)
    window.addEventListener('pointerup', (last) => {
      if (!press || last.pointerId !== press.pointerId) return
      press.y = last.clientY
      if (drag) follow(performance.now())
      const move = drag && drag.after !== undefined ? rowMove(press, drag.after) : null
      end()
      if (move) moved(move)
    }, during)
    // The browser took the finger for scrolling, the window lost the pointer, or Escape: everything stays as it was.
    window.addEventListener('pointercancel', (last) => { if (last.pointerId === press?.pointerId) end() }, during)
    window.addEventListener('blur', end, during)
    window.addEventListener('keydown', (key) => {
      if (!drag || key.key !== 'Escape') return
      key.preventDefault()
      key.stopImmediatePropagation()
      end()
    }, { capture: true, ...during })
  }, { signal: attached.signal })

  // There before the touch begins, or the browser does not wait for its answer.
  container.addEventListener('touchmove', (event) => { if (drag && event.cancelable) event.preventDefault() }, { passive: false, signal: attached.signal })
  container.addEventListener('contextmenu', (event) => { if (press?.touch) event.preventDefault() }, { signal: attached.signal })

  container.addEventListener('keydown', (event) => {
    const step = event.key === 'ArrowUp' ? -1 : event.key === 'ArrowDown' ? 1 : 0
    if (step === 0 || !event.altKey || event.ctrlKey || event.metaKey || event.shiftKey || drag) return
    const held = gripOf(event.target)
    if (!held) return
    event.preventDefault()
    const ids = rowsOf(held.list).filter((row) => row === held.row || !isExtra(row)).map((row) => row.dataset.reorderId!)
    const after = stepBelow(ids, held.id, step)
    if (after === undefined) return
    moved(rowMove(held, after))
    // Its button keeps the focus (React gives it back), wherever the row went.
    requestAnimationFrame(() => held.grip.scrollIntoView({ block: 'nearest' }))
  }, { signal: attached.signal })

  return () => { end(); attached.abort() }
}
