import assert from 'node:assert/strict'
import test from 'node:test'
import { railWidthAt, readRailWidth, steppedRailWidth, usualRailWidth, writeRailWidth } from './railWidth.ts'

const limits = { least: 200, most: 500 }
const storage = () => {
  const kept = new Map<string, string>()
  return { kept, area: () => ({ getItem: (key: string) => kept.get(key) ?? null, setItem: (key: string, value: string) => { kept.set(key, value) }, removeItem: (key: string) => { kept.delete(key) } }) }
}

test('the width is kept in this browser, and the usual one is no entry', () => {
  const { kept, area } = storage()
  assert.deepEqual(readRailWidth(area), usualRailWidth)
  for (const chosen of [{ width: 320, shut: false }, { width: 320, shut: true }, { width: null, shut: true }]) {
    writeRailWidth(area, chosen)
    assert.deepEqual(readRailWidth(area), chosen)
  }
  writeRailWidth(area, usualRailWidth)
  assert.equal(kept.size, 0)
  for (const broken of ['{', '5', '{"width":"wide"}', '{"width":-4,"shut":1}']) {
    kept.set('harness:rail', broken)
    assert.deepEqual(readRailWidth(area), usualRailWidth)
  }
  const blocked = () => { throw new Error('blocked') }
  assert.deepEqual(readRailWidth(blocked), usualRailWidth)
  writeRailWidth(blocked, { width: 300, shut: false })
})

test('the edge stops at the narrowest and the widest, and far beyond the narrowest the list is shut', () => {
  const before = { width: 320, shut: false }
  assert.deepEqual(railWidthAt(300.4, limits, before), { width: 300, shut: false })
  assert.deepEqual(railWidthAt(900, limits, before), { width: 500, shut: false })
  assert.deepEqual(railWidthAt(100, limits, before), { width: 200, shut: false })
  assert.deepEqual(railWidthAt(99, limits, before), { width: 320, shut: true }, 'it opens again with the width it had')
})

test('the keys change the width in steps, shut the list below the narrowest and open it again', () => {
  const now = { width: null, shut: false }, shut = { width: 320, shut: true }
  assert.deepEqual(steppedRailWidth('ArrowRight', now, 273.6, limits), { width: 290, shut: false })
  assert.deepEqual(steppedRailWidth('ArrowLeft', now, 210, limits), { width: 200, shut: false })
  assert.deepEqual(steppedRailWidth('ArrowLeft', { width: 200, shut: false }, 200, limits), { width: 200, shut: true })
  assert.deepEqual(steppedRailWidth('ArrowLeft', shut, 0, limits), shut)
  assert.deepEqual(steppedRailWidth('ArrowRight', shut, 0, limits), { width: 320, shut: false })
  assert.deepEqual(steppedRailWidth('Enter', shut, 0, limits), { width: 320, shut: false })
  assert.deepEqual(steppedRailWidth('Enter', now, 273, limits), { width: null, shut: true })
  assert.deepEqual(steppedRailWidth('Home', now, 273, limits), { width: 200, shut: false })
  assert.deepEqual(steppedRailWidth('End', now, 273, limits), { width: 500, shut: false })
  assert.equal(steppedRailWidth('ArrowUp', now, 273, limits), null)
})
