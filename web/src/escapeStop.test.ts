import assert from 'node:assert/strict'
import test from 'node:test'
import { ESCAPE_CLOSED_MS, ESCAPE_STOPPED_MS, escapeAction, type EscapePress } from './escapeStop.ts'

// The main agent works and nothing else is going on: the press that stops. Every rule below takes it from there.
const working: EscapePress = {
  taken: false, focus: 'message', somethingOpen: false, editingMessage: false,
  sinceClosed: Number.POSITIVE_INFINITY, sinceStopped: Number.POSITIVE_INFINITY, sinceFollowed: Number.POSITIVE_INFINITY,
  subagent: null, running: true,
}
const action = (press: Partial<EscapePress>) => escapeAction({ ...working, ...press })

test('a held key, one with a modifier, one composing text and one already used are left alone', () => {
  assert.equal(action({ taken: true }), 'none')
  assert.equal(action({ taken: true, editingMessage: true }), 'none')
})

test('in a terminal the key belongs to the program', () => {
  assert.equal(action({ focus: 'terminal' }), 'none')
  assert.equal(action({ focus: 'terminal', editingMessage: true, subagent: 'running' }), 'none')
})

test('while something is open the key only closes it, wherever the focus is', () => {
  for (const focus of ['message', 'page', 'field'] as const) assert.equal(action({ somethingOpen: true, focus }), 'none')
  assert.equal(action({ somethingOpen: true, editingMessage: true }), 'none')
  assert.equal(action({ somethingOpen: true, subagent: 'running' }), 'none')
})

test('in any field but the message box the key does not stop', () => {
  assert.equal(action({ focus: 'field' }), 'none')
  assert.equal(action({ focus: 'field', subagent: 'running' }), 'none')
})

test('while a message is edited the key cancels the edit and the run goes on', () => {
  assert.equal(action({ editingMessage: true }), 'cancel-edit')
  assert.equal(action({ editingMessage: true, running: false }), 'cancel-edit')
  assert.equal(action({ editingMessage: true, subagent: 'running' }), 'cancel-edit')
})

test('right after closing something, or after a stop, a second press does nothing', () => {
  assert.equal(action({ sinceClosed: ESCAPE_CLOSED_MS - 1 }), 'none')
  assert.equal(action({ sinceClosed: ESCAPE_CLOSED_MS }), 'stop')
  assert.equal(action({ sinceStopped: ESCAPE_STOPPED_MS - 1 }), 'none')
  assert.equal(action({ sinceStopped: ESCAPE_STOPPED_MS }), 'stop')
  assert.equal(action({ subagent: 'running', sinceStopped: ESCAPE_STOPPED_MS - 1 }), 'none')
})

test('the response that follows a stopped one is safe until it was shown for a moment', () => {
  assert.equal(action({ sinceStopped: 60_000, sinceFollowed: ESCAPE_STOPPED_MS - 1 }), 'none')
  assert.equal(action({ sinceStopped: 60_000, sinceFollowed: -5 }), 'none', 'the key went down before the page showed it')
  assert.equal(action({ sinceStopped: 60_000, sinceFollowed: ESCAPE_STOPPED_MS }), 'stop')
})

test('with a subagent shown the key stops that subagent and never the main run', () => {
  assert.equal(action({ subagent: 'running' }), 'stop-subagent')
  assert.equal(action({ subagent: 'running', running: false }), 'stop-subagent')
  assert.equal(action({ subagent: 'idle' }), 'none')
})

test('otherwise the key stops the response, from the message box and from the page', () => {
  assert.equal(action({}), 'stop')
  assert.equal(action({ focus: 'page' }), 'stop')
})

test('with nothing running the key does nothing', () => {
  assert.equal(action({ running: false }), 'none')
  assert.equal(action({ running: false, focus: 'page' }), 'none')
})
