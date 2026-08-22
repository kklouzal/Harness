import assert from 'node:assert/strict'
import test from 'node:test'
import {
  applyChatScrollLayout,
  createChatScrollState,
  forceChatScrollToBottom,
  layoutChatScroll,
  shouldForceChatScrollAfterSubmit,
  updateChatScrollFromUser,
  type ChatScrollMetrics,
  type ChatScrollState,
} from './chatScroll.ts'

const metrics = (
  scrollTop: number,
  scrollHeight = 1_000,
  clientHeight = 400,
): ChatScrollMetrics => ({ scrollTop, scrollHeight, clientHeight })

const layout = (
  state: ChatScrollState,
  scroll: ChatScrollMetrics,
  conversationKey = 'conversation-a',
) => layoutChatScroll(state, conversationKey, scroll)

test('starts at full bottom and manually returning there re-engages follow', () => {
  const initial = layout(createChatScrollState(), metrics(0))
  assert.equal(initial.scrollTop, 600)
  assert.equal(initial.state.bottomLocked, true)

  const unlocked = updateChatScrollFromUser(initial.state, metrics(599))
  assert.equal(unlocked.bottomLocked, false)
  const reengaged = updateChatScrollFromUser(unlocked, metrics(600))
  assert.equal(reengaged.bottomLocked, true)
})

test('any upward user movement disengages follow immediately', () => {
  const initial = layout(createChatScrollState(), metrics(600))
  const movedUpOnePixel = updateChatScrollFromUser(initial.state, metrics(599))
  assert.equal(movedUpOnePixel.bottomLocked, false)
})

test('downward movement short of full bottom does not re-engage follow', () => {
  const initial = layout(createChatScrollState(), metrics(600))
  const unlocked = updateChatScrollFromUser(initial.state, metrics(500))
  const stillUnlocked = updateChatScrollFromUser(unlocked, metrics(599))
  assert.equal(stillUnlocked.bottomLocked, false)
})

test('repeated locked content growth follows each new full bottom', () => {
  let current = layout(createChatScrollState(), metrics(0))
  assert.equal(current.scrollTop, 600)

  for (const scrollHeight of [1_050, 1_200, 1_475]) {
    current = layout(current.state, metrics(current.scrollTop!, scrollHeight))
    assert.equal(current.scrollTop, scrollHeight - 400)
    assert.equal(current.state.lastScrollTop, scrollHeight - 400)
    assert.equal(current.state.bottomLocked, true)
  }
})

test('refresh bootstrap ignores browser scroll races and settles locked at durable bottom', () => {
  let current = layout(createChatScrollState(), metrics(0, 400), 'none:0')
  assert.equal(current.scrollTop, 0)

  current = layout(current.state, metrics(0), 'conversation-a:0')
  assert.equal(current.scrollTop, 600)

  // Browser restoration/layout can move the loading placeholder after the key switched.
  current = layoutChatScroll(current.state, 'conversation-a:0', metrics(0), false)
  assert.equal(current.scrollTop, 600)
  assert.equal(current.state.bottomLocked, true)

  // Durable messages and later font/content layout must continue following exact bottom.
  current = layoutChatScroll(current.state, 'conversation-a:0', metrics(600, 3_000), false)
  assert.equal(current.scrollTop, 2_600)
  current = layoutChatScroll(current.state, 'conversation-a:0', metrics(2_400, 3_200), false)
  assert.equal(current.scrollTop, 2_800)
  assert.equal(current.state.lastScrollTop, 2_800)
  assert.equal(current.state.bottomLocked, true)
})

test('layout does not erase an upward user scroll that happened before its scroll event', () => {
  const initial = layout(createChatScrollState(), metrics(600))
  const beforeScrollEvent = layout(initial.state, metrics(450, 1_000))

  assert.equal(beforeScrollEvent.scrollTop, null)
  assert.equal(beforeScrollEvent.state.lastScrollTop, 450)
  assert.equal(beforeScrollEvent.state.bottomLocked, false)
})

test('applied locked layout records the browser-clamped scroll position', () => {
  const desired = layout(createChatScrollState(), metrics(0, 1_000, 400))
  const target = {
    value: 0,
    get scrollTop() { return this.value },
    set scrollTop(value: number) { this.value = Math.min(value, 525) },
  }

  const applied = applyChatScrollLayout(desired, target)
  assert.equal(target.scrollTop, 525)
  assert.equal(applied.lastScrollTop, 525)
  assert.equal(applied.bottomLocked, true)

  const userMovedUp = updateChatScrollFromUser(applied, metrics(500, 1_000, 400))
  assert.equal(userMovedUp.bottomLocked, false)
})

test('a programmatic move to a shorter full bottom is not mistaken for user scrolling up', () => {
  const initial = layout(createChatScrollState(), metrics(600))
  const afterShrink = layout(initial.state, metrics(500, 900))
  const programmaticScrollEvent = updateChatScrollFromUser(afterShrink.state, metrics(500, 900))
  assert.equal(afterShrink.scrollTop, 500)
  assert.equal(programmaticScrollEvent.bottomLocked, true)
})

test('repeated unlocked content growth preserves the user position', () => {
  const initial = layout(createChatScrollState(), metrics(600))
  let current = updateChatScrollFromUser(initial.state, metrics(450))

  for (const scrollHeight of [1_050, 1_200, 1_475]) {
    const afterGrowth = layout(current, metrics(450, scrollHeight))
    assert.equal(afterGrowth.scrollTop, 450)
    assert.equal(afterGrowth.state.lastScrollTop, 450)
    assert.equal(afterGrowth.state.bottomLocked, false)
    current = afterGrowth.state
  }
})

test('a valid send immediately forces an unlocked chat to full bottom and follows later growth', () => {
  const initial = layout(createChatScrollState(), metrics(600))
  const unlocked = updateChatScrollFromUser(initial.state, metrics(250))
  assert.equal(unlocked.bottomLocked, false)
  assert.equal(shouldForceChatScrollAfterSubmit('Send this'), true)

  const submitted = forceChatScrollToBottom(
    unlocked,
    'conversation-a',
    metrics(250, 1_400),
  )
  const viewport = { scrollTop: 250 }
  const submittedState = applyChatScrollLayout(submitted, viewport)
  assert.equal(viewport.scrollTop, 1_000)
  assert.equal(submittedState.lastScrollTop, 1_000)
  assert.equal(submittedState.bottomLocked, true)

  const afterStreamGrowth = layout(submittedState, metrics(viewport.scrollTop, 1_650))
  assert.equal(afterStreamGrowth.scrollTop, 1_250)
  assert.equal(afterStreamGrowth.state.lastScrollTop, 1_250)
  assert.equal(afterStreamGrowth.state.bottomLocked, true)
})

test('an empty submission does not request a force or change unlocked scroll state', () => {
  const initial = layout(createChatScrollState(), metrics(600))
  const unlocked = updateChatScrollFromUser(initial.state, metrics(250))

  assert.equal(shouldForceChatScrollAfterSubmit('  \n '), false)
  assert.equal(unlocked.bottomLocked, false)
  assert.equal(unlocked.lastScrollTop, 250)
})

test('switching or reloading a conversation resets follow and settles at its bottom', () => {
  const initial = layout(createChatScrollState(), metrics(600))
  const unlocked = updateChatScrollFromUser(initial.state, metrics(300))

  const switched = layout(unlocked, metrics(300, 900), 'conversation-b')
  assert.equal(switched.scrollTop, 500)
  assert.equal(switched.state.bottomLocked, true)

  const movedUp = updateChatScrollFromUser(switched.state, metrics(450, 900))
  const reloaded = layout(movedUp, metrics(450, 1_100), 'conversation-b:reload-1')
  assert.equal(reloaded.scrollTop, 700)
  assert.equal(reloaded.state.bottomLocked, true)
})
