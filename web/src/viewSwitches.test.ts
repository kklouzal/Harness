import assert from 'node:assert/strict'
import test from 'node:test'
import { readViewSwitch, writeViewSwitch } from './viewSwitches.ts'

test('a view switch is on until turned off, each on its own, and tolerates blocked storage', () => {
  const values = new Map<string, string>()
  const storage = { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => { values.set(key, value) } }
  assert.equal(readViewSwitch(storage, 'chat.show-usage.v1'), true, 'on by default')
  writeViewSwitch(storage, 'chat.show-usage.v1', false)
  assert.equal(readViewSwitch(storage, 'chat.show-usage.v1'), false)
  assert.equal(readViewSwitch(storage, 'chat.show-header-controls.v1'), true)
  writeViewSwitch(storage, 'chat.show-usage.v1', true)
  assert.equal(readViewSwitch(storage, 'chat.show-usage.v1'), true)
  assert.equal(readViewSwitch(storage, 'chat.show-task-ledger.v1'), false, 'the task ledger is one line until opened')
  writeViewSwitch(storage, 'chat.show-task-ledger.v1', true)
  assert.equal(readViewSwitch(storage, 'chat.show-task-ledger.v1'), true)
  assert.equal(readViewSwitch(storage, 'chat.show-subagents.v1'), true, 'the subagents are listed until closed')
  const blocked = { getItem: () => { throw new Error('blocked') }, setItem: () => { throw new Error('blocked') } }
  assert.equal(readViewSwitch(blocked, 'chat.show-usage.v1'), true)
  assert.equal(readViewSwitch(blocked, 'chat.show-task-ledger.v1'), false)
  assert.doesNotThrow(() => writeViewSwitch(blocked, 'chat.show-usage.v1', false))
})

test('on a phone the figures of the latest reply stay closed until they are asked for', (t) => {
  const values = new Map<string, string>()
  const storage = { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => { values.set(key, value) } }
  const before = globalThis.matchMedia
  t.after(() => { globalThis.matchMedia = before })
  globalThis.matchMedia = ((query: string) => ({ matches: query === '(max-width: 720px)' })) as typeof matchMedia
  assert.equal(readViewSwitch(storage, 'chat.show-usage.v1'), false)
  assert.equal(readViewSwitch(storage, 'chat.show-subagents.v1'), true)
  writeViewSwitch(storage, 'chat.show-usage.v1', true)
  assert.equal(readViewSwitch(storage, 'chat.show-usage.v1'), true)
})
