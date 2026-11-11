import assert from 'node:assert/strict'
import test from 'node:test'
import { goalHistoryPath, goalHistoryStates, loadGoalHistoryPage } from './goalHistory.ts'

const scopeId = '10000000-0000-0000-0000-000000000001'
const goalId = '10000000-0000-0000-0000-000000000002'
const page = { scopeId, goals: [{ id: goalId, outcome: 'Keep evidence', state: 'satisfied', details: [] }], nextCursor: null }

test('goal pages retain run scope selectors and encode opaque cursor data', () => {
  const url = new URL(goalHistoryPath('conversation', 'run', '+cursor=/'), 'http://harness.test')
  assert.equal(url.searchParams.get('runId'), 'run')
  assert.equal(url.searchParams.get('after'), '+cursor=/')
  assert.equal(url.searchParams.get('limit'), '25')
  assert.equal(url.searchParams.has('state'), false)
})

test('a state filter is sent only when it narrows the list', () => {
  const state = (value?: 'all' | 'satisfied') => new URL(goalHistoryPath('conversation', undefined, null, value), 'http://harness.test').searchParams.get('state')
  assert.equal(state(), null)
  assert.equal(state('all'), null)
  assert.equal(state('satisfied'), 'satisfied')
  assert.deepEqual([...goalHistoryStates], ['all', 'active', 'paused', 'satisfied', 'cancelled'])
})

test('goal page loading validates scope and rejects a stale response after cancellation', async () => {
  const controller = new AbortController()
  assert.deepEqual(await loadGoalHistoryPage('/goals', scopeId, controller.signal, async () => page), page)
  await assert.rejects(loadGoalHistoryPage('/goals', 'another-scope', controller.signal, async () => page), /changed scope/)
  await assert.rejects(loadGoalHistoryPage('/goals', scopeId, controller.signal,
    async () => ({ ...page, goals: [page.goals[0], page.goals[0]] })), /invalid page/)
  let resolve!: (value: unknown) => void
  const pending = loadGoalHistoryPage('/goals', scopeId, controller.signal,
    () => new Promise((done) => { resolve = done }))
  controller.abort()
  resolve(page)
  await assert.rejects(pending, { name: 'AbortError' })
})

test('history rejects cycles but accepts a partial parent chain without inventing goals', async () => {
  const id = (n: number) => `10000000-0000-0000-0000-${n.toString().padStart(12, '0')}`
  const goal = (n: number, parentId?: string) => ({
    id: id(n), parentId, outcome: 'Retain history', state: 'satisfied', details: [],
  })
  const signal = new AbortController().signal
  for (const goals of [[goal(2, id(2))], [goal(2, id(3)), goal(3, id(2))]])
    await assert.rejects(loadGoalHistoryPage('/goals', scopeId, signal, async () => ({ ...page, goals })), /cyclic hierarchy/)
  const partial = { ...page, goals: [goal(2, id(3)), goal(3, id(4))] }
  assert.equal(await loadGoalHistoryPage('/goals', scopeId, signal, async () => partial), partial)
})
