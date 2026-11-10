import assert from 'node:assert/strict'
import test from 'node:test'
import {
  INTENT_WINDOW,
  LOCK_THRESHOLD,
  applyChatScroll,
  beginChatScrollInput,
  createChatScrollState,
  lockChatScroll,
  observeChatScroll,
  releaseChatScrollInput,
  scrollsUp,
  type ChatScrollMetrics,
  type ChatScrollState,
} from './chatScroll.ts'

const metrics = (
  scrollTop: number,
  scrollHeight = 1_000,
  clientHeight = 400,
): ChatScrollMetrics => ({ scrollTop, scrollHeight, clientHeight })

// One observation of a scroller at `scroll`, applied to it as the hook does; returns the state and where it scrolled.
function observe(state: ChatScrollState, scroll: ChatScrollMetrics, { key = 'conversation-a', now = 0, restored = false } = {}) {
  const decision = observeChatScroll(state, key, scroll, now, restored)
  const target = { scrollTop: scroll.scrollTop }
  return { state: applyChatScroll(decision, target), scrollTop: target.scrollTop, decision }
}
const opened = () => observe(createChatScrollState(), metrics(0)).state
// A reader's upward input at `now`.
const withInput = (state: ChatScrollState, now = 0) => beginChatScrollInput(state, now)

test('a conversation opens locked at its bottom and follows each later growth', () => {
  const initial = observe(createChatScrollState(), metrics(0))
  assert.equal(initial.scrollTop, 600)
  assert.equal(initial.state.locked, true)
  let current = initial.state
  for (const scrollHeight of [1_050, 1_200, 1_475]) {
    const grown = observe(current, metrics(current.scrollTop, scrollHeight))
    assert.equal(grown.scrollTop, scrollHeight - 400)
    assert.equal(grown.state.scrollTop, scrollHeight - 400)
    assert.equal(grown.state.locked, true)
    current = grown.state
  }
})

test('an upward input beyond the threshold lets go; one within it stays locked', () => {
  const away = observe(withInput(opened()), metrics(600 - LOCK_THRESHOLD - 1), { now: 10 })
  assert.equal(away.state.locked, false)
  assert.equal(away.decision.readerMoved, true)
  assert.equal(away.scrollTop, 600 - LOCK_THRESHOLD - 1, 'the reader keeps the position they scrolled to')

  const nudged = observe(withInput(opened()), metrics(600 - LOCK_THRESHOLD), { now: 10 })
  assert.equal(nudged.state.locked, true)
  assert.equal(nudged.scrollTop, 600 - LOCK_THRESHOLD, 'no write while the input may still be scrolling')
  const ended = observe(nudged.state, metrics(600 - LOCK_THRESHOLD), { now: 10 + INTENT_WINDOW })
  assert.equal(ended.scrollTop, 600, 'the end of the input pins the bottom again')
})

test('the layout clamping the position up never lets go, even before any size observation', () => {
  // The viewport grows by 35 px (a status line below the transcript goes): the browser clamps 600 to 565 and its
  // scroll event arrives before the observer reports the new size.
  const viewportGrew = observe(opened(), metrics(565, 1_000, 435))
  assert.equal(viewportGrew.state.locked, true)
  // A live reasoning block becomes a short durable row: the content shrinks by 300 px and is clamped.
  const shrank = observe(opened(), metrics(300, 700))
  assert.equal(shrank.state.locked, true)
  // It shrank, was clamped, then the reply grew it again before anything observed: a move up away from the new bottom.
  const shrankThenGrew = observe(opened(), metrics(300, 1_200))
  assert.equal(shrankThenGrew.state.locked, true)
  assert.equal(shrankThenGrew.scrollTop, 800, 'and it pins the new bottom')
})

test('a move with no input lets go only when the layout did not change', () => {
  // Find in page or a focus move scrolls up with the geometry as last observed.
  const found = observe(opened(), metrics(200))
  assert.equal(found.state.locked, false)
  assert.equal(found.scrollTop, 200)
  // The same move while content streamed in is indistinguishable from the layout's: the lock pins the bottom.
  const streaming = observe(opened(), metrics(200, 1_100))
  assert.equal(streaming.state.locked, true)
  assert.equal(streaming.scrollTop, 700)
})

test('the reader scrolling up while content streams lets go, and their input stays active while they move', () => {
  const first = observe(withInput(opened(), 0), metrics(560, 1_100), { now: 250 })
  assert.equal(first.state.locked, false)
  assert.equal(first.state.intentUntil, 250 + INTENT_WINDOW, 'each move of theirs extends the input')
})

test('a held input (a touch) lasts until released, then for its momentum', () => {
  const held = beginChatScrollInput(opened(), 0, true)
  assert.equal(observe(held, metrics(500, 1_200), { now: 10_000 }).state.locked, false, 'a slow drag still counts')
  const released = releaseChatScrollInput(held, 5_000)
  assert.equal(released.intentUntil, 5_000 + INTENT_WINDOW)
  assert.equal(releaseChatScrollInput(withInput(opened(), 0), 5_000).intentUntil, INTENT_WINDOW, 'an unheld input is unchanged')
})

test('a write records the position the browser clamped it to, so it never counts as a move', () => {
  const decision = observeChatScroll(createChatScrollState(), 'conversation-a', metrics(0), 0)
  const target = {
    value: 0,
    get scrollTop() { return this.value },
    set scrollTop(value: number) { this.value = Math.min(value, 525) },
  }
  const applied = applyChatScroll(decision, target)
  assert.equal(target.scrollTop, 525)
  assert.equal(applied.scrollTop, 525)
  const next = observe(applied, metrics(525))
  assert.equal(next.state.locked, true)
  assert.equal(next.decision.readerMoved, false)
})

test('a fractional bottom just short of scrollHeight - clientHeight counts as the bottom without rewrites', () => {
  const decision = observeChatScroll(opened(), 'conversation-a', metrics(599.4), 0)
  assert.equal(decision.scrollTop, null)
  assert.equal(decision.state.locked, true)
})

test('an unlocked transcript keeps the reader position through growth and locks again near its bottom', () => {
  let current = observe(withInput(opened()), metrics(450), { now: 1 }).state
  assert.equal(current.locked, false)
  for (const scrollHeight of [1_050, 1_200, 1_475]) {
    const grown = observe(current, metrics(450, scrollHeight), { now: 1_000 })
    assert.equal(grown.scrollTop, 450)
    assert.equal(grown.state.locked, false)
    assert.equal(grown.decision.readerMoved, false)
    current = grown.state
  }
  const shortOf = observe(current, metrics(1_075 - LOCK_THRESHOLD - 1, 1_475), { now: 1_000 })
  assert.equal(shortOf.state.locked, false, 'short of the threshold stays unlocked')
  const returned = observe(shortOf.state, metrics(1_075 - LOCK_THRESHOLD, 1_475), { now: 1_000 })
  assert.equal(returned.state.locked, true)
  assert.equal(returned.scrollTop, 1_075, 'and it pins the exact bottom')
  assert.equal(observe(returned.state, metrics(1_075, 1_700), { now: 1_000 }).scrollTop, 1_300)
})

test('an unlocked transcript clamped to its bottom by the layout locks again', () => {
  const unlocked = observe(withInput(opened()), metrics(300), { now: 1 }).state
  assert.equal(observe(unlocked, metrics(150, 550), { now: 1_000 }).state.locked, true)
})

test('a move up never locks short of the bottom, even when the transcript overflows by less than the threshold', () => {
  // An older section revealed in a transcript 28 px taller than its viewport: at its bottom (28) and then moved to the
  // top (0), still within the threshold of the bottom. Moving up is leaving it, not returning: no lock, nothing released.
  const atBottom = { ...observe(opened(), metrics(28, 728, 700)).state, locked: false }
  const top = observe(atBottom, metrics(0, 728, 700), { now: 1_000 })
  assert.equal(top.state.locked, false)
  assert.equal(top.scrollTop, 0)
  // Moving back down to within the threshold is returning, and locks as before.
  assert.equal(observe(top.state, metrics(28 - LOCK_THRESHOLD + 5, 728, 700), { now: 1_000 }).state.locked, true)
})

test('an unlocked transcript stays unlocked through layout that does not move it, even near its bottom', () => {
  // Load older history on a transcript that fits its viewport: nothing has scrolled.
  const unlocked = { ...opened(), locked: false }
  assert.equal(observe(unlocked, metrics(600, 1_400)).state.locked, false)
})

test('a remounted or re-shown scroller goes back to the bottom, or to the reader position, never to the top', () => {
  const locked = observe(opened(), metrics(0), { restored: true })
  assert.equal(locked.scrollTop, 600)
  assert.equal(locked.state.locked, true)
  const unlocked = observe(withInput(opened()), metrics(300), { now: 1 }).state
  const restored = observe(unlocked, metrics(0), { restored: true, now: 1_000 })
  assert.equal(restored.scrollTop, 300)
  assert.equal(restored.state.locked, false)
  assert.equal(restored.decision.readerMoved, false)
})

test('a sent turn locks an unlocked transcript at once and follows later growth', () => {
  const unlocked = observe(withInput(opened()), metrics(250), { now: 1 }).state
  const viewport = { scrollTop: 250 }
  const submitted = applyChatScroll(lockChatScroll(unlocked, 'conversation-a', metrics(250, 1_400)), viewport)
  assert.equal(viewport.scrollTop, 1_000)
  assert.equal(submitted.locked, true)
  assert.equal(submitted.intentUntil, -Infinity, 'the input that scrolled away is over')
  assert.equal(observe(submitted, metrics(1_000, 1_650)).scrollTop, 1_250)
})

test('switching or reloading a conversation opens it locked at its bottom', () => {
  const unlocked = observe(withInput(opened()), metrics(300), { now: 1 }).state
  const switched = observe(unlocked, metrics(300, 900), { key: 'conversation-b', now: 2 })
  assert.equal(switched.scrollTop, 500)
  assert.equal(switched.state.locked, true)
  assert.equal(switched.state.intentUntil, -Infinity)
  const reloaded = observe(switched.state, metrics(500, 1_100), { key: 'conversation-b:reload-1' })
  assert.equal(reloaded.scrollTop, 700)
  assert.equal(reloaded.state.locked, true)
})

test('only keys that scroll up begin an input', () => {
  for (const key of ['ArrowUp', 'PageUp', 'Home']) assert.equal(scrollsUp(key, false), true, key)
  assert.equal(scrollsUp(' ', true), true)
  for (const key of ['ArrowDown', 'PageDown', 'End', ' ', 'a']) assert.equal(scrollsUp(key, false), false, key)
})
