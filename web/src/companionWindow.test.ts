import assert from 'node:assert/strict'
import { test } from 'node:test'
import { companionSearch, followCompanionWindow, inCompanionWindow } from './companionWindow.ts'

test('the address names the open conversation, and nothing without one', () => {
  assert.equal(inCompanionWindow, false)
  assert.equal(companionSearch('0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b11'), '?conversation=0b9d6c1e-3f52-4a77-9f6b-5a5f0c2f8b11')
  assert.equal(companionSearch(null), '')
})

test('the request of the window opens the conversation and is answered, until the page stops listening', () => {
  const page = new EventTarget()
  const opened: string[] = []
  const stop = followCompanionWindow(page, (id) => opened.push(id))
  const ask = (detail: unknown) => page.dispatchEvent(new CustomEvent('harness-open-conversation', { cancelable: true, detail }))
  assert.equal(ask('a'), false, 'handled: the companion does not load the address')
  assert.equal(ask({ id: 'b' }), true)
  stop()
  assert.equal(ask('c'), true)
  assert.deepEqual(opened, ['a'])
})
