import assert from 'node:assert/strict'
import test from 'node:test'
import type { Message } from './appTypes.ts'
import type { QueuedTurn } from './composerQueue.ts'
import { hasArrived, sendingTurn } from './sendingMessage.ts'

const turn: QueuedTurn = { id: 't1', content: 'Hello', phase: 'dispatching' }
const message = (id: string, role: 'user' | 'assistant', content: string) => ({ id, role, content }) as Message

test('only a turn on its way is shown as sending: a refused or waiting one is back in the queue list', () => {
  const sending = { turnId: 't1', newestMessageId: 'm1' }
  assert.equal(sendingTurn(sending, [turn]), turn)
  for (const phase of ['pending', 'failed', 'waiting-for-terminal'] as const) assert.equal(sendingTurn(sending, [{ ...turn, phase }]), null)
  assert.equal(sendingTurn(sending, []), null, 'accepted')
  assert.equal(sendingTurn(null, [turn]), null, 'on its way to the server queue')
})

test('the accepted message can come with the live state before the server answers the request', () => {
  const sending = { turnId: 't1', newestMessageId: 'm2' }
  const before = [message('m1', 'user', 'Hello'), message('m2', 'assistant', 'Hi')]
  assert.equal(hasArrived(turn, sending, before), false, 'an equal message from before is another one')
  assert.equal(hasArrived(turn, sending, [...before, message('m3', 'assistant', 'Hello')]), false)
  assert.equal(hasArrived(turn, sending, [...before, message('m3', 'user', 'Hello')]), true)
  assert.equal(hasArrived(turn, sending, [message('m1', 'user', 'Hello')]), false, 'the row it was sent after is no longer held')
  assert.equal(hasArrived(turn, { turnId: 't1', newestMessageId: null }, [message('m1', 'user', 'Hello')]), true, 'the first message of a conversation')
})
