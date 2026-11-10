/** The bottom lock of a scrolling transcript (useChatHistory). A transcript follows its newest content until the reader
 * deliberately scrolls away from the bottom, and follows again once the reader scrolls back to it.
 *
 * A scroll event cannot tell the reader from the layout: the browser also moves (clamps) the position when the content
 * shrinks or the viewport grows, and that event can arrive before any observer reports the size change. So the lock lets
 * go only of an upward move away from the bottom that is the reader's: one while an upward input (wheel, keys, touch,
 * scrollbar) is active, or one with the scroll geometry unchanged since the last observation (find in page, a focus
 * move), which no layout change produces. The lock's own writes are recorded, so they never count as moves. */
export type ChatScrollMetrics = {
  scrollTop: number
  scrollHeight: number
  clientHeight: number
}

export type ChatScrollState = {
  conversationKey: string | null
  locked: boolean
  /** The position and geometry at the last observation, after any write it made. */
  scrollTop: number
  scrollHeight: number
  clientHeight: number
  /** Until when (performance.now() milliseconds) an upward input may move the transcript; Infinity while held. */
  intentUntil: number
}

export type ChatScrollDecision = {
  state: ChatScrollState
  /** The position to write, or null to leave it. */
  scrollTop: number | null
  /** The reader moved the transcript (not the layout or a write): their reading position changed. */
  readerMoved: boolean
}

/** How far from the bottom (px) still counts as at it: fractional zoom cannot reach the exact bottom, and a streaming
 * transcript's bottom moves away while the reader returns to it. */
export const LOCK_THRESHOLD = 32
/** How long after an upward input (ms) a scroll counts as the reader's; each further move of theirs extends it. */
export const INTENT_WINDOW = 300
const EPSILON = 0.5

export const createChatScrollState = (): ChatScrollState => ({
  conversationKey: null, locked: true, scrollTop: 0, scrollHeight: 0, clientHeight: 0, intentUntil: -Infinity,
})

const bottomOf = ({ scrollHeight, clientHeight }: ChatScrollMetrics): number => Math.max(0, scrollHeight - clientHeight)
const record = (state: ChatScrollState, metrics: ChatScrollMetrics, locked = state.locked): ChatScrollState => ({
  ...state, locked, scrollTop: metrics.scrollTop, scrollHeight: metrics.scrollHeight, clientHeight: metrics.clientHeight,
})

/** One observation: a scroll event, a size change, a commit or the end of an input. `restored` means the browser reset
 * the position without the reader (a remounted or re-shown scroller): a locked transcript goes back to its bottom, an
 * unlocked one to the reader's position. Apply the decision with applyChatScroll. */
export function observeChatScroll(
  state: ChatScrollState,
  conversationKey: string,
  metrics: ChatScrollMetrics,
  now: number,
  restored = false,
): ChatScrollDecision {
  // Another conversation opens at its bottom.
  if (state.conversationKey !== conversationKey) return lockChatScroll(state, conversationKey, metrics)
  if (restored) return { state: record(state, metrics), scrollTop: state.locked ? bottomOf(metrics) : state.scrollTop, readerMoved: false }

  const moved = metrics.scrollTop - state.scrollTop
  const distance = bottomOf(metrics) - metrics.scrollTop
  const input = now < state.intentUntil
  const layoutChanged = metrics.scrollHeight !== state.scrollHeight || metrics.clientHeight !== state.clientHeight
  const next = record(input && moved < -EPSILON ? { ...state, intentUntil: Math.max(state.intentUntil, now + INTENT_WINDOW) } : state, metrics)
  if (state.locked) {
    if (moved < -EPSILON && distance > LOCK_THRESHOLD && (input || !layoutChanged))
      return { state: { ...next, locked: false }, scrollTop: null, readerMoved: true }
    // A write during the reader's upward input would cancel its smooth scroll; the input's end pins again.
    return { state: next, scrollTop: input || distance < 1 ? null : bottomOf(metrics), readerMoved: false }
  }
  // Unlocked, every move is the reader's (the layout does not move an unlocked transcript, writes are recorded), except a
  // clamp to the bottom, which locks it just as returning there does. Returning is a move down to within the threshold;
  // a clamp is a move up that lands at the bottom itself. A move up that stops short of it is leaving the bottom, also
  // when the whole transcript overflows by less than the threshold (an older section just revealed at the top).
  if (moved > EPSILON ? distance <= LOCK_THRESHOLD : moved < -EPSILON && distance < 1)
    return { state: { ...next, locked: true }, scrollTop: distance < 1 ? null : bottomOf(metrics), readerMoved: false }
  return { state: next, scrollTop: null, readerMoved: Math.abs(moved) > EPSILON }
}

/** Locks the transcript at its bottom at once: a conversation opened, a turn sent, the Latest control. Any input so far
 * belongs to what was shown before. */
export function lockChatScroll(state: ChatScrollState, conversationKey: string, metrics: ChatScrollMetrics): ChatScrollDecision {
  return { state: { ...record(state, metrics, true), conversationKey, intentUntil: -Infinity }, scrollTop: bottomOf(metrics), readerMoved: false }
}

/** Writes a decided position and records where the browser put it (it clamps to the scroll range). */
export function applyChatScroll(decision: ChatScrollDecision, target: { scrollTop: number }): ChatScrollState {
  if (decision.scrollTop === null) return decision.state
  // Within a pixel is there already: a fractional bottom can lie just short of scrollHeight - clientHeight.
  if (Math.abs(target.scrollTop - decision.scrollTop) >= 1) target.scrollTop = decision.scrollTop
  return { ...decision.state, scrollTop: target.scrollTop }
}

/** An upward input began: it may scroll for INTENT_WINDOW, or until released when `held` (a touch, a scrollbar or middle-button press). */
export const beginChatScrollInput = (state: ChatScrollState, now: number, held = false): ChatScrollState =>
  ({ ...state, intentUntil: held ? Infinity : Math.max(state.intentUntil, now + INTENT_WINDOW) })

/** A held input ended; its momentum may still scroll for INTENT_WINDOW. */
export const releaseChatScrollInput = (state: ChatScrollState, now: number): ChatScrollState =>
  state.intentUntil === Infinity ? { ...state, intentUntil: now + INTENT_WINDOW } : state

/** Keys that scroll a transcript up when focus is not in a text field. */
export const scrollsUp = (key: string, shiftKey: boolean): boolean =>
  key === 'ArrowUp' || key === 'PageUp' || key === 'Home' || key === ' ' && shiftKey
