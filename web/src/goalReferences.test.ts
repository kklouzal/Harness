import assert from 'node:assert/strict'
import test from 'node:test'
import { validGoalReferences } from './goalReferences.ts'

test('accepts optional legacy metadata and bounds canonical relationship aliases', () => {
  assert.equal(validGoalReferences({ details: [] }), true)
  const value = { goalRef: 'g1', parentRef: 'g2', constraintRefs: ['d3'],
    details: [{ detailRef: 'd4', relatedGoalRef: 'g5' }] }
  assert.equal(validGoalReferences(value), true)
  for (const change of [{ goalRef: 'g0' }, { parentRef: 'd2' }, { constraintRefs: ['d3', 'd3'] },
    { constraintRefs: ['g3'] }, { goalRef: 'g' + '9'.repeat(20) }, { details: [{ relatedGoalRef: 'unknown' }] }, { details: [{ supportPending: 'true' }] }]) {
    assert.equal(validGoalReferences({ ...value, ...change }), false)
  }
})
