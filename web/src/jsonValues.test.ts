import assert from 'node:assert/strict'
import test from 'node:test'
import { isRecord } from './jsonValues.ts'

for (const value of [null, undefined, true, false, 0, 1, NaN, Infinity, '', 'text', [], [1], () => ({}), Symbol('key'), 1n]) {
  test(`rejects non-record ${typeof value}: ${String(value)}`, () => assert.equal(isRecord(value), false))
}

test('preserves the existing object shape contract, without inventing a plain-object restriction', () => {
  for (const value of [{}, { key: 1 }, Object.create(null), new Date(0), new Map(), Object.freeze({})]) {
    assert.equal(isRecord(value), true)
  }
})

test('shape checking never reads application properties', () => {
  const value = Object.defineProperty({}, 'secret', { get() { throw new Error('should not read') } })
  assert.equal(isRecord(value), true)
})
