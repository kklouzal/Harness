import { useCallback, useLayoutEffect, useMemo, useRef, useState } from 'react'
import {
  applyChatScroll, beginChatScrollInput, createChatScrollState, lockChatScroll, LOCK_THRESHOLD, observeChatScroll,
  releaseChatScrollInput, scrollsUp,
} from './chatScroll.ts'
import { revealWindowStart, windowTranscript } from './transcriptWindow.ts'
import { focusableByScript } from './focusRestore.ts'

type Row = { key: string; kind: string }
// The row at the scroller's top and its offset in the content; the row element is kept while its scroller is mounted,
// since React keeps a keyed row's node through prepends and merges, so restoring needs no query of the transcript.
type Anchor = { key: string; row: HTMLElement | null; contentTop: number }
const topThreshold = 32
// How far (CSS px, on each axis) a middle press may move and still toggle autoscroll on release: Chromium's
// kNoMiddleClickAutoscrollRadius. A press that once moved further autoscrolls only while held.
const autoscrollRadius = 15
// How long a revealed row stays marked (CSS: [data-found]).
const FOUND_MARK_MS = 2600

// Only mounted rows are inspected, using binary search rather than measuring
// every message on each scroll. The row identity survives prepends and SSE merges.
function captureAnchor(element: HTMLElement): Anchor | null {
  const children = element.querySelector('[data-transcript-history]')?.children
  if (!children?.length) return null
  const top = element.getBoundingClientRect().top
  let low = 0; let high = children.length
  while (low < high) {
    const middle = (low + high) >>> 1
    if (children[middle]!.getBoundingClientRect().bottom <= top) low = middle + 1
    else high = middle
  }
  const row = children[low] as HTMLElement | undefined
  const key = row?.dataset.transcriptKey
  return key ? { key, row, contentTop: row.getBoundingClientRect().top - top + element.scrollTop } : null
}

// Content coordinates, so only layout movement above the anchor moves the position: writing a previous viewport offset
// would cancel the reader's own scroll in progress (an animated keyboard scroll).
function restoreAnchor(element: HTMLElement, anchor: Anchor): Anchor {
  const row = anchor.row && element.contains(anchor.row) ? anchor.row
    : element.querySelector<HTMLElement>(`[data-transcript-key="${CSS.escape(anchor.key)}"]`)
  if (!row) return anchor
  const contentTop = row.getBoundingClientRect().top - element.getBoundingClientRect().top + element.scrollTop
  const delta = contentTop - anchor.contentTop
  if (Math.abs(delta) > 0.25) element.scrollTop += delta
  return { key: anchor.key, row, contentTop }
}

const inTextField = (target: EventTarget | null) =>
  target instanceof HTMLElement && (target.isContentEditable || target.closest('input, textarea, select') !== null)

/** A windowed transcript in a scroller that stays locked to its bottom (chatScroll.ts). Attach `scrollerRef` to the
 * scrolling element and `contentRef` to its one content child; the hook observes both and the reader's input itself.
 *
 * `loadEarlier` reads what precedes the loaded rows: an older summary boundary, or (resolving true) an older window of
 * history rows, which is then shown at once instead of reading on to the next boundary. `onFollow` is called after a
 * commit, a resize or a scroll that leaves the view following the newest rows (locked, no older section opened, nothing
 * loading): the owner may then let go of older history (historyWindow.ts releasedHistoryFloor).
 *
 * `reveal(key)` shows one loaded row (a search hit): it mounts the section that holds the row, lets go of the bottom,
 * puts the row near the top of the view, marks it for a moment and moves focus to it. The view then behaves as if the
 * reader had scrolled there: it holds that position against layout above it and follows again once they return to the
 * bottom. */
export function useChatHistory<T extends Row>(
  rows: T[], conversationKey: string,
  hasEarlier: boolean, loadEarlier: (signal: AbortSignal) => Promise<boolean | void>,
  retainedKey: string | null = null, onFollow: (() => void) | null = null,
) {
  const messagesRef = useRef<HTMLDivElement | null>(null)
  const contentRef = useRef<HTMLDivElement>(null)
  const scroll = useRef(createChatScrollState())
  // The browser reset the scroller's position since the last observation: it was mounted, or hidden (display: none).
  const reset = useRef(false)
  const inputEnd = useRef<number | null>(null)
  const anchor = useRef<Anchor | null>(null)
  const [selection, setSelection] = useState<{ key: string; start: string | null } | null>(null)
  const [request, setRequest] = useState<{ key: string; loading: boolean; error: string | null } | null>(null)
  // Whether the view follows the newest rows, for the owner's "Jump to latest" control. Set only when the lock flips.
  const [following, publishFollowing] = useState(true)
  const followingNow = useRef(true)
  // Called from layout effects and observers on every observation: an update is scheduled only when the lock flips, so
  // an unchanged observation never asks React for a (synchronous) render that would also flush the owner's pending work.
  const setFollowing = (value: boolean) => {
    if (followingNow.current === value) return
    followingNow.current = value
    publishFollowing(value)
  }
  const controller = useRef<AbortController | null>(null)
  const revealing = useRef(false)
  const loadedRows = useRef(false)
  // The row reveal() is showing, until its element is mounted and placed; the counter commits a reveal whose row is
  // already mounted (no row or selection changes then).
  const found = useRef<string | null>(null)
  const foundMark = useRef<{ row: HTMLElement; timer: ReturnType<typeof setTimeout> } | null>(null)
  const [, setFoundRequests] = useState(0)
  const selectedStart = selection?.key === conversationKey ? selection.start : undefined
  const window = useMemo(() => windowTranscript(rows, selectedStart, retainedKey), [rows, selectedStart, retainedKey])
  const loadingOlder = request?.key === conversationKey && request.loading
  const olderError = request?.key === conversationKey ? request.error : null
  const hasOlder = window.hasOlder || hasEarlier
  // Observers and listeners outlive renders: everything they read comes from here or from refs.
  const latest = useRef({ conversationKey, rows, window, hasEarlier, loadEarlier, onFollow, pinned: selectedStart !== undefined })
  useLayoutEffect(() => { latest.current = { conversationKey, rows, window, hasEarlier, loadEarlier, onFollow, pinned: selectedStart !== undefined } })
  const follow = () => {
    if (scroll.current.locked && !revealing.current && !latest.current.pinned) latest.current.onFollow?.()
  }

  const loadOlder = () => {
    const current = latest.current
    const element = messagesRef.current
    if (!element || revealing.current || (!current.window.hasOlder && !current.hasEarlier)) return
    revealing.current = true
    anchor.current = captureAnchor(element)
    scroll.current = { ...scroll.current, locked: false }
    setFollowing(false)
    setSelection({ key: current.conversationKey, start: current.window.startKey })
    setRequest({ key: current.conversationKey, loading: true, error: null })
  }

  const clearFoundMark = () => {
    if (!foundMark.current) return
    clearTimeout(foundMark.current.timer)
    foundMark.current.row.removeAttribute('data-found')
    foundMark.current = null
  }

  const reveal = (key: string): boolean => {
    const current = latest.current
    const start = revealWindowStart(current.rows, key)
    if (start === undefined) return false
    controller.current?.abort(); controller.current = null
    revealing.current = false
    loadedRows.current = false
    found.current = key
    anchor.current = null
    scroll.current = { ...scroll.current, locked: false }
    setFollowing(false)
    setRequest(null)
    setSelection({ key: current.conversationKey, start })
    setFoundRequests((count) => count + 1)
    return true
  }

  const forceBottom = () => {
    found.current = null
    controller.current?.abort(); controller.current = null
    revealing.current = false
    loadedRows.current = false
    setSelection(null); setRequest(null)
    anchor.current = null
    const element = messagesRef.current
    if (element) scroll.current = applyChatScroll(lockChatScroll(scroll.current, latest.current.conversationKey, element), element)
    else scroll.current = { ...scroll.current, locked: true }
    setFollowing(true)
    // Following again; the cleared selection need not change the mounted rows, so no commit may report it.
    latest.current.onFollow?.()
  }

  // Every scroll event, size change, commit of the mounted rows and end of an input arrives here.
  const observe = () => {
    const element = messagesRef.current
    if (!element) return
    if (element.clientHeight === 0) { reset.current = true; return }
    const restored = reset.current
    reset.current = false
    const current = latest.current
    const before = scroll.current
    if (before.conversationKey !== current.conversationKey) anchor.current = null
    const now = performance.now()
    let decision = observeChatScroll(before, current.conversationKey, element, now, restored)
    // A reveal of older history (loadOlder) places the view itself, at its anchor. Arriving near the bottom meanwhile, by a
    // clamp or scroll anchoring while its rows change, is not the reader returning there: locking would cancel the reveal.
    // The same holds while a found row (reveal) waits for its element.
    if ((revealing.current || found.current !== null) && !before.locked && decision.state.locked && before.conversationKey === current.conversationKey)
      decision = { state: { ...decision.state, locked: false }, scrollTop: null, readerMoved: false }
    scroll.current = applyChatScroll(decision, element)
    if (!scroll.current.locked) {
      // Hold the reading position against layout above it (older rows, a block opening or closing, a release).
      if (anchor.current) anchor.current = restoreAnchor(element, anchor.current)
      if (decision.readerMoved || !anchor.current) anchor.current = captureAnchor(element)
      scroll.current = { ...scroll.current, scrollTop: element.scrollTop }
    } else anchor.current = null
    setFollowing(scroll.current.locked)
    if (inputEnd.current !== null) { clearTimeout(inputEnd.current); inputEnd.current = null }
    if (scroll.current.locked && Number.isFinite(scroll.current.intentUntil) && scroll.current.intentUntil > now)
      // The input's end pins the bottom again unless the reader left it by then.
      inputEnd.current = setTimeout(() => { inputEnd.current = null; listeners.current.observe() }, scroll.current.intentUntil - now + 1)
    if (before.conversationKey === current.conversationKey) {
      if (before.locked && !scroll.current.locked) {
        // The reader left the newest rows: keep the ones they browse in the window.
        if (!current.pinned) setSelection({ key: current.conversationKey, start: current.window.startKey })
      } else if (!before.locked && scroll.current.locked && current.pinned) {
        forceBottom()
        return
      }
      if (decision.readerMoved && element.scrollTop < before.scrollTop && element.scrollTop <= topThreshold) loadOlder()
    }
    follow()
  }

  const input = (held = false) => { scroll.current = beginChatScrollInput(scroll.current, performance.now(), held) }
  const release = () => {
    scroll.current = releaseChatScrollInput(scroll.current, performance.now())
    observe()
  }
  const listeners = useRef({ observe, input, release, loadOlder })
  useLayoutEffect(() => { listeners.current = { observe, input, release, loadOlder } })

  // The scroller's lifetime bounds its observer and listeners; its first observation (the observer's initial report,
  // after layout and before paint) opens it at the bottom, or back at the reader's position when it was remounted.
  const scrollerRef = useCallback((element: HTMLDivElement | null) => {
    messagesRef.current = element
    if (!element) return
    reset.current = true
    const onObserve = () => listeners.current.observe()
    const onWheel = (event: WheelEvent) => {
      if (event.deltaY >= 0) return
      listeners.current.input()
      // A short transcript cannot scroll to its top: the wheel itself asks for older history there.
      if (element.scrollTop <= topThreshold) listeners.current.loadOlder()
    }
    const onKey = (event: KeyboardEvent) => {
      if (!scrollsUp(event.key, event.shiftKey) || inTextField(event.target)) return
      if (event.target === document.body || event.target instanceof Node && element.contains(event.target)) listeners.current.input()
    }
    // A touch ends where it started, also when that node has left the document since (a streamed or live row replaced
    // under the finger), whose events no longer reach the scroller: so its end is heard at its start node.
    const onTouchStart = (event: TouchEvent) => {
      listeners.current.input(true)
      const target = event.target ?? element
      const onTouchEnd = () => {
        target.removeEventListener('touchend', onTouchEnd)
        target.removeEventListener('touchcancel', onTouchEnd)
        listeners.current.release()
      }
      target.addEventListener('touchend', onTouchEnd, { passive: true })
      target.addEventListener('touchcancel', onTouchEnd, { passive: true })
    }
    // The scrollbar and middle-button autoscroll are held until the button is released, however long the press waits
    // before it moves. A press on the scroller itself (not on its content) covers classic scrollbars, outside the client
    // box, and overlay scrollbars (macOS), drawn inside it. The release is heard on the page (`globalThis`, as `window`
    // here is the history window), where it arrives also when the pointer has left the scroller. Losing focus or a
    // context menu (which takes the release on macOS and Linux) ends the hold when no release comes. A touch is held by
    // its touch events: the pointercancel the browser sends when it starts panning is not the finger lifting.
    // A middle press released near where it was pressed toggles autoscroll (Chromium and Edge on Windows), which scrolls
    // on after the release in steps too small to leave the bottom: it stays held until the press, key or focus change
    // that ends it. The browser takes the press or key down that stops autoscroll, so the page hears only its release.
    // A middle click that starts no autoscroll (other platforms, a link or control, a transcript that cannot scroll)
    // fires auxclick, which the browser suppresses for one that does: it is not held past its release.
    let pressListeners: [string, EventListener, boolean][] = []
    const dropPress = () => {
      for (const [type, listener, capture] of pressListeners) globalThis.removeEventListener(type, listener, capture)
      pressListeners = []
    }
    const holdUntil = (events: [string, boolean][], listener: EventListener) => {
      dropPress()
      pressListeners = events.map(([type, capture]) => [type, listener, capture])
      for (const [type, capture] of events) globalThis.addEventListener(type, listener, capture)
    }
    const endPress = () => {
      dropPress()
      listeners.current.release()
    }
    const onPointerDown = (event: PointerEvent) => {
      if (event.pointerType === 'touch' || event.button !== 1 && event.target !== element) return
      listeners.current.input(true)
      let toggles = event.button === 1
      const onRelease = (released: Event) => {
        if (released instanceof PointerEvent && (released.type === 'pointermove' || released.type === 'pointerup'))
          toggles &&= Math.abs(released.clientX - event.clientX) <= autoscrollRadius
            && Math.abs(released.clientY - event.clientY) <= autoscrollRadius
        if (released.type === 'pointermove') return
        if (toggles && released.type === 'pointerup' && (released as PointerEvent).button === 1)
          holdUntil([['pointerdown', true], ['pointerup', true], ['keydown', true], ['keyup', true], ['auxclick', true],
            ['contextmenu', true], ['blur', false]], endPress)
        else endPress()
      }
      holdUntil([['pointerup', true], ['pointercancel', true], ['contextmenu', true], ['blur', false],
        ...(toggles ? [['pointermove', true] as [string, boolean]] : [])], onRelease)
    }
    const observer = new ResizeObserver(onObserve)
    observer.observe(element)
    if (contentRef.current) observer.observe(contentRef.current)
    element.addEventListener('scroll', onObserve, { passive: true })
    element.addEventListener('wheel', onWheel, { passive: true })
    element.addEventListener('touchstart', onTouchStart, { passive: true })
    element.addEventListener('pointerdown', onPointerDown)
    document.addEventListener('keydown', onKey)
    return () => {
      observer.disconnect()
      element.removeEventListener('scroll', onObserve)
      element.removeEventListener('wheel', onWheel)
      element.removeEventListener('touchstart', onTouchStart)
      element.removeEventListener('pointerdown', onPointerDown)
      document.removeEventListener('keydown', onKey)
      if (inputEnd.current !== null) { clearTimeout(inputEnd.current); inputEnd.current = null }
      if (messagesRef.current === element) messagesRef.current = null
      // A press on this scroller ends with it: the hook outlives it, and a hold left on would stop the next one following.
      if (pressListeners.length) endPress()
      // Hold no node of the unmounted transcript: the hook outlives it (another page, a subagent's transcript).
      if (anchor.current) anchor.current = { ...anchor.current, row: null }
    }
  }, [])

  // Synchronous layout work only when the mounted history or its identity changes (anchor restoration must precede
  // paint). Every other size change - streamed partials, expanded details, a resized viewport - reaches observe through
  // the observer after the browser's own layout, so unrelated parent renders never force a transcript layout.
  useLayoutEffect(observe, [window.rows, conversationKey])
  // After that observation: a revealed row, once mounted, is placed below the top edge (a quarter of the view at most,
  // so what precedes it shows it in context) and becomes the held reading position. A row in the last screenful
  // leaves the view at the bottom, which keeps following.
  useLayoutEffect(() => {
    const key = found.current
    const element = messagesRef.current
    if (key === null || !element || element.clientHeight === 0) return
    const row = element.querySelector<HTMLElement>(`[data-transcript-key="${CSS.escape(key)}"]`)
    if (!row) return
    found.current = null
    const contentTop = row.getBoundingClientRect().top - element.getBoundingClientRect().top + element.scrollTop
    element.scrollTop = Math.max(0, contentTop - Math.min(96, element.clientHeight / 4))
    const atBottom = element.scrollHeight - element.clientHeight - element.scrollTop <= LOCK_THRESHOLD
    scroll.current = { ...scroll.current, conversationKey, locked: atBottom, scrollTop: element.scrollTop,
      scrollHeight: element.scrollHeight, clientHeight: element.clientHeight, intentUntil: -Infinity }
    anchor.current = atBottom ? null : { key, row, contentTop }
    setFollowing(atBottom)
    clearFoundMark()
    row.setAttribute('data-found', '')
    row.tabIndex = -1
    row.focus({ preventScroll: true })
    foundMark.current = { row, timer: setTimeout(() => { row.removeAttribute('data-found'); foundMark.current = null }, FOUND_MARK_MS) }
  })
  useLayoutEffect(() => clearFoundMark, [])
  useLayoutEffect(() => {
    found.current = null
    controller.current?.abort()
    controller.current = null
    revealing.current = false
    loadedRows.current = false
    setSelection(null)
    setRequest(null)
    return () => { controller.current?.abort() }
  }, [conversationKey])

  // Older metadata is requested only when the next section has no known boundary.
  // Each response is bounded; abort on navigation/return to live history. A page
  // containing only failed summaries advances its cursor before another request.
  useLayoutEffect(() => {
    if (!loadingOlder || !revealing.current || controller.current) return
    if (window.olderStartKey !== null || !hasEarlier || loadedRows.current) {
      loadedRows.current = false
      setSelection({ key: conversationKey, start: window.olderStartKey })
      setRequest(null)
      revealing.current = false
      return
    }
    const pending = new AbortController()
    controller.current = pending
    void loadEarlier(pending.signal).then((rowsLoaded) => {
      if (pending.signal.aborted) return
      controller.current = null
      loadedRows.current = rowsLoaded === true
      setRequest({ key: conversationKey, loading: true, error: null })
    }).catch((error: unknown) => {
      if (pending.signal.aborted) return
      controller.current = null
      revealing.current = false
      setRequest({ key: conversationKey, loading: false,
        error: error instanceof Error ? error.message : 'Could not load older history.' })
    })
  })

  // The explicit jump removes its own button. Only this action should return
  // keyboard focus to the transcript. Sending a message keeps the composer.
  const jumpToLatest = () => {
    focusableByScript(messagesRef.current)?.focus({ preventScroll: true })
    forceBottom()
  }
  return { rows: window.rows, hasOlder, loadingOlder, olderError, loadOlder, scrollerRef, contentRef, forceBottom, jumpToLatest, following, reveal }
}
