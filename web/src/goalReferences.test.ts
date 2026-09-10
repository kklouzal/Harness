import assert from 'node:assert/strict'
import test from 'node:test'
import { hasGoalParentCycle, validGoalReferences } from './goalReferences.ts'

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

// Structural validation must allow truncated working views, but not cycles.
test('goal parent validation accepts roots, shared ancestors and out-of-view parents', () => {
  assert.equal(hasGoalParentCycle(new Map()), false)
  assert.equal(hasGoalParentCycle(new Map([
    ['root', null], ['a', 'root'], ['b', 'a'], ['c', 'a'], ['partial', 'not-in-view'],
  ])), false)
  assert.equal(hasGoalParentCycle(new Map([['legacy', undefined]])), false)
})

test('goal parent validation detects direct and disconnected cycles', () => {
  assert.equal(hasGoalParentCycle(new Map([['self', 'self']])), true)
  assert.equal(hasGoalParentCycle(new Map([
    ['root', null], ['leaf', 'root'], ['x', 'y'], ['y', 'x'],
  ])), true)
  assert.equal(hasGoalParentCycle(new Map([['before', 'x'], ['x', 'y'], ['y', 'z'], ['z', 'x']])), true)
})

test('shared ancestor traversal is bounded and does not mutate the input', () => {
  class CountedParents extends Map<string, string | null> {
    reads = 0
    override get(id: string) { this.reads++; return super.get(id) }
  }
  const parents = new CountedParents()
  // Child-first order exposes repeated traversal in a per-root implementation.
  for (let index = 0; index < 4000; index++)
    parents.set(`g${index}`, index === 3999 ? null : `g${index + 1}`)
  const before = [...parents]
  assert.equal(hasGoalParentCycle(parents), false)
  assert.equal(parents.reads, parents.size)
  assert.deepEqual([...parents], before)
})

test('cycle detection agrees with an independent per-node walk on every four-node graph', () => {
  const nodes = ['a', 'b', 'c', 'd']
  const targets = [null, undefined, 'outside', ...nodes]
  const reference = (parents: ReadonlyMap<string, string | null | undefined>) => {
    for (const start of parents.keys()) {
      const path = new Set<string>()
      let current: string | null | undefined = start
      while (current && parents.has(current)) {
        if (path.has(current)) return true
        path.add(current)
        current = parents.get(current)
      }
    }
    return false
  }
  for (let code = 0; code < targets.length ** nodes.length; code++) {
    let remaining = code
    const parents = new Map(nodes.map((node) => {
      const target = targets[remaining % targets.length]
      remaining = Math.floor(remaining / targets.length)
      return [node, target] as const
    }))
    assert.equal(hasGoalParentCycle(parents), reference(parents), JSON.stringify([...parents]))
  }
})

test('shared metadata validation preserves legacy shapes and does not mutate values', () => {
  const details = Object.freeze([Object.freeze({ detailRef: 'd1', relatedGoalRef: 'g2', supportPending: true })])
  const goal = Object.freeze({ goalRef: 'g1', constraintRefs: Object.freeze(['d3']), details })
  assert.equal(validGoalReferences(goal), true)
  for (const detail of [null, undefined, [], 'not a record', 42, true])
    assert.equal(validGoalReferences({ details: [detail] }), false)
  assert.equal(validGoalReferences({ constraintRefs: ['d1', undefined], details: [] }), false)
  assert.equal(validGoalReferences({ constraintRefs: Array.from({ length: 1025 }, (_, i) => `d${i + 1}`), details: [] }), false)
})
