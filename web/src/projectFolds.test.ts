import assert from 'node:assert/strict'
import test from 'node:test'
import { pruneProjectFolds, readProjectFolds, writeProjectFold } from './projectFolds.ts'

test('which projects are open is kept one choice at a time, so two tabs keep both, and projects that are gone are forgotten', () => {
  const kept = new Map<string, string>()
  const area = { getItem: (key: string) => kept.get(key) ?? null, setItem: (key: string, value: string) => { kept.set(key, value) }, removeItem: (key: string) => { kept.delete(key) } }
  assert.deepEqual(readProjectFolds(area), {})
  writeProjectFold(area, 'garden', true)
  writeProjectFold(area, 'boat', false)
  writeProjectFold(area, 'garden', false)
  writeProjectFold(area, 'radio', true)
  assert.deepEqual(readProjectFolds(area), { garden: false, boat: false, radio: true })
  pruneProjectFolds(area, ['radio', 'boat', 'new'])
  assert.deepEqual(readProjectFolds(area), { boat: false, radio: true })
  pruneProjectFolds(area, [])
  assert.equal(kept.size, 0)
  area.setItem('coding-rail.projects.v1', '["radio"]')
  assert.deepEqual(readProjectFolds(area), {})
  const blocked = { getItem: () => { throw new Error('blocked') }, setItem: () => { throw new Error('blocked') }, removeItem: () => { throw new Error('blocked') } }
  writeProjectFold(blocked, 'radio', true)
  assert.deepEqual(readProjectFolds(blocked), {})
})
