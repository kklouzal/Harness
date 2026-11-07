import { useLayoutEffect, useMemo, useRef, useState, type UIEvent, type WheelEvent } from 'react'
import {
  applyChatScrollLayout, createChatScrollState, forceChatScrollToBottom,
  layoutChatScroll, updateChatScrollFromUser,
} from './chatScroll.ts'
import { windowTranscript } from './transcriptWindow.ts'

type Row = { key: string; kind: string }
type Anchor = { key: string; contentTop: number }
const topThreshold = 32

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
  return key ? { key, contentTop: row.getBoundingClientRect().top - top + element.scrollTop } : null
}

/** `loadEarlier` reads what precedes the loaded rows: an older summary boundary, or (resolving true) an older window of
 * history rows, which is then shown at once instead of reading on to the next boundary. `onFollow` is called after a
 * commit, a resize or a scroll that leaves the view following the newest rows (at the bottom, no older section opened,
 * nothing loading): the owner may then let go of older history (historyWindow.ts releasedHistoryFloor). */
export function useChatHistory<T extends Row>(
  rows: T[], conversationKey: string, active: boolean,
  hasEarlier: boolean, loadEarlier: (signal: AbortSignal) => Promise<boolean | void>,
  retainedKey: string | null = null, onFollow: (() => void) | null = null,
) {
  const messagesRef = useRef<HTMLDivElement>(null)
  const contentRef = useRef<HTMLDivElement>(null)
  const scroll = useRef(createChatScrollState())
  const userScrollPending = useRef(false)
  const unreportedScroll = useRef(0)
  const anchor = useRef<Anchor | null>(null)
  const [selection, setSelection] = useState<{ key: string; start: string | null } | null>(null)
  const [request, setRequest] = useState<{ key: string; loading: boolean; error: string | null } | null>(null)
  const controller = useRef<AbortController | null>(null)
  const revealing = useRef(false)
  const loadedRows = useRef(false)
  const selectedStart = selection?.key === conversationKey ? selection.start : undefined
  const window = useMemo(() => windowTranscript(rows, selectedStart, retainedKey), [rows, selectedStart, retainedKey])
  const loadingOlder = request?.key === conversationKey && request.loading
  const olderError = request?.key === conversationKey ? request.error : null
  const hasOlder = window.hasOlder || hasEarlier
  const latest = useRef({ conversationKey, window, hasEarlier, loadEarlier, onFollow, pinned: selectedStart !== undefined })
  useLayoutEffect(() => { latest.current = { conversationKey, window, hasEarlier, loadEarlier, onFollow, pinned: selectedStart !== undefined } })
  const follow = () => {
    if (scroll.current.bottomLocked && !revealing.current && !latest.current.pinned) latest.current.onFollow?.()
  }

  const sync = () => {
    const element = messagesRef.current
    if (!element) return
    const key = latest.current.conversationKey
    if (scroll.current.conversationKey !== key) {
      anchor.current = null
      userScrollPending.current = false
      unreportedScroll.current = 0
    } else {
      const movement = element.scrollTop - scroll.current.lastScrollTop
      // A commit may observe a native scroll before its event. Keep its direction
      // until onScroll handles top loading / bottom release, even after layout
      // records the new position. Content shrinkage that clamps scrollTop is not input.
      if (Math.abs(movement) >= 0.25 && (userScrollPending.current || !scroll.current.bottomLocked)
        && scroll.current.lastScrollTop <= Math.max(0, element.scrollHeight - element.clientHeight))
        unreportedScroll.current = Math.sign(movement)
    }
    if (userScrollPending.current && element.scrollTop < scroll.current.lastScrollTop) {
      scroll.current = updateChatScrollFromUser(scroll.current, element)
      anchor.current = captureAnchor(element)
    } else if (!scroll.current.bottomLocked) {
      const currentAnchor = anchor.current
      const row = currentAnchor ? element.querySelector<HTMLElement>(
        `[data-transcript-key="${CSS.escape(currentAnchor.key)}"]`,
      ) : null
      if (row && currentAnchor) {
        // Native scrolling can advance between its event and this commit. Compare
        // content coordinates so that only layout movement restores the anchor;
        // writing the previous viewport offset would cancel animated keyboard scroll.
        const contentTop = row.getBoundingClientRect().top - element.getBoundingClientRect().top + element.scrollTop
        const delta = contentTop - currentAnchor.contentTop
        if (Math.abs(delta) > 0.25) element.scrollTop += delta
        anchor.current = { ...currentAnchor, contentTop }
      }
      scroll.current = { ...scroll.current, lastScrollTop: element.scrollTop }
    }
    scroll.current = applyChatScrollLayout(layoutChatScroll(
      scroll.current, key, element, userScrollPending.current,
    ), element)
    userScrollPending.current = false
    follow()
  }
  // Synchronous layout work only when the mounted history or its identity changes
  // (anchor restoration must precede paint). Every other size change - streamed partials,
  // expanded details, a resized viewport - reaches sync through the observer after the
  // browser's own layout, so unrelated parent renders never force a transcript layout.
  useLayoutEffect(sync, [window.rows, conversationKey, active])
  useLayoutEffect(() => {
    if (!active || !contentRef.current || !messagesRef.current) return
    const observer = new ResizeObserver(sync)
    observer.observe(contentRef.current)
    observer.observe(messagesRef.current)
    return () => observer.disconnect()
  }, [active])
  useLayoutEffect(() => {
    controller.current?.abort()
    controller.current = null
    revealing.current = false
    loadedRows.current = false
    setSelection(null)
    setRequest(null)
    return () => { controller.current?.abort() }
  }, [conversationKey])

  const loadOlder = () => {
    const current = latest.current
    const element = messagesRef.current
    if (!element || revealing.current || (!current.window.hasOlder && !current.hasEarlier)) return
    revealing.current = true
    anchor.current = captureAnchor(element)
    scroll.current = { ...scroll.current, bottomLocked: false, lastScrollTop: element.scrollTop }
    setSelection({ key: current.conversationKey, start: current.window.startKey })
    setRequest({ key: current.conversationKey, loading: true, error: null })
  }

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

  const forceBottom = () => {
    controller.current?.abort(); controller.current = null
    revealing.current = false
    loadedRows.current = false
    setSelection(null); setRequest(null)
    anchor.current = null; userScrollPending.current = false; unreportedScroll.current = 0
    const element = messagesRef.current
    if (element) scroll.current = applyChatScrollLayout(
      forceChatScrollToBottom(scroll.current, conversationKey, element), element,
    )
    else scroll.current = { ...scroll.current, bottomLocked: true }
    // Following again; the cleared selection need not change the mounted rows, so no commit may report it.
    latest.current.onFollow?.()
  }

  const onScroll = (event: UIEvent<HTMLDivElement>) => {
    const element = event.currentTarget
    const movement = element.scrollTop - scroll.current.lastScrollTop
    const movedUp = Math.abs(movement) >= 0.25 ? movement < 0 : unreportedScroll.current < 0
    // Layout restoration also emits scroll events; those must not fetch a page
    // or turn an explicit history expansion back into a bottom lock.
    if (Math.abs(movement) < 0.25 && unreportedScroll.current === 0) return
    unreportedScroll.current = 0
    userScrollPending.current = false
    scroll.current = updateChatScrollFromUser(scroll.current, element)
    if (scroll.current.bottomLocked) {
      if (selection?.key === conversationKey) forceBottom()
      else follow()
    } else {
      anchor.current = captureAnchor(element)
      if (selectedStart === undefined) setSelection({ key: conversationKey, start: window.startKey })
      if (movedUp && element.scrollTop <= topThreshold) loadOlder()
    }
  }
  const onWheel = (event: WheelEvent<HTMLDivElement>) => {
    if (event.deltaY >= 0) return
    userScrollPending.current = true
    // A wheel gesture cannot leave live-follow mode when the short transcript
    // has nowhere to scroll. loadOlder pins explicitly if history is available.
    if (selectedStart === undefined && event.currentTarget.scrollTop > 0)
      setSelection({ key: conversationKey, start: window.startKey })
    if (event.currentTarget.scrollTop <= topThreshold) loadOlder()
  }
  return {
    rows: window.rows, hasOlder, loadingOlder, olderError, loadOlder,
    messagesRef, contentRef, forceBottom, onScroll, onWheel,
    onTouchMove: () => { userScrollPending.current = true },
  }
}
