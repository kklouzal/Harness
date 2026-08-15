import assert from 'node:assert/strict'
import test from 'node:test'
import {
  createChatScrollState,
  layoutChatScroll,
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

test('locked content growth follows the new full bottom', () => {
  const initial = layout(createChatScrollState(), metrics(600))
  const afterGrowth = layout(initial.state, metrics(600, 1_200))
  assert.equal(afterGrowth.scrollTop, 800)
  assert.equal(afterGrowth.state.lastScrollTop, 800)
  assert.equal(afterGrowth.state.bottomLocked, true)
})

test('a programmatic move to a shorter full bottom is not mistaken for user scrolling up', () => {
  const initial = layout(createChatScrollState(), metrics(600))
  const afterShrink = layout(initial.state, metrics(500, 900))
  const programmaticScrollEvent = updateChatScrollFromUser(afterShrink.state, metrics(500, 900))
  assert.equal(afterShrink.scrollTop, 500)
  assert.equal(programmaticScrollEvent.bottomLocked, true)
})

test('unlocked content growth preserves the user position', () => {
  const initial = layout(createChatScrollState(), metrics(600))
  const unlocked = updateChatScrollFromUser(initial.state, metrics(450))
  const afterGrowth = layout(unlocked, metrics(475, 1_200))
  assert.equal(afterGrowth.scrollTop, 450)
  assert.equal(afterGrowth.state.lastScrollTop, 450)
  assert.equal(afterGrowth.state.bottomLocked, false)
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
