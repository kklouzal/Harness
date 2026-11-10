import assert from 'node:assert/strict'
import test from 'node:test'
import { isOneOf, isRecord, isUuid } from './jsonValues.ts'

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

test('server text checks follow .NET Char.IsWhiteSpace rather than String.prototype.trim', async () => {
  const { hasServerText, isServerTrimmed } = await import('./jsonValues.ts')
  for (const space of ['\t', '\n', '\v', '\f', '\r', ' ', '\u0085', ' ', ' ', ' ', ' ', ' ', ' ', ' ', ' ', '　']) {
    assert.equal(isServerTrimmed(`${space}text`), false, JSON.stringify(space))
    assert.equal(isServerTrimmed(`text${space}`), false, JSON.stringify(space))
    assert.equal(isServerTrimmed(`te${space}xt`), true, JSON.stringify(space))
    assert.equal(hasServerText(space.repeat(3)), false, JSON.stringify(space))
  }
  // Not whitespace to .NET (Unicode Cf), although String.prototype.trim removes U+FEFF.
  for (const format of ['﻿', '᠎', '​']) {
    assert.equal(isServerTrimmed(`${format}text${format}`), true, JSON.stringify(format))
    assert.equal(hasServerText(format), true, JSON.stringify(format))
  }
  assert.equal(hasServerText(''), false)
  assert.equal(isServerTrimmed(''), true)
})

test('enum membership accepts only the listed strings', () => {
  const modes = ['plan', 'build'] as const
  assert.equal(isOneOf(modes, 'plan'), true)
  for (const value of ['Plan', 'plan ', '', 'toString', null, undefined, 0, ['plan'], { plan: true }]) assert.equal(isOneOf(modes, value), false)
})

test('a UUID is the canonical 8-4-4-4-12 hex form in either case, and nothing else', () => {
  for (const value of ['10000000-0000-4000-8000-000000000001', 'ABCDEF01-2345-6789-ABCD-EF0123456789', '00000000-0000-0000-0000-000000000000'])
    assert.equal(isUuid(value), true, value)
  for (const value of [null, undefined, 1, {}, '', '10000000000040008000000000000001', '{10000000-0000-4000-8000-000000000001}',
    ' 10000000-0000-4000-8000-000000000001', '10000000-0000-4000-8000-000000000001\n', '1000000-00000-4000-8000-000000000001',
    '10000000-0000-4000-8000-00000000000g'])
    assert.equal(isUuid(value), false, String(value))
})
