import assert from 'node:assert/strict'
import test from 'node:test'
import {
  beginMemoryWikiList,
  completeMemoryWikiList,
  failMemoryWikiList,
  normalizeMemoryWikiQuery,
  reconcileMemoryWikiSelection,
  resetMemoryWikiState,
  type MemoryWikiSummary,
} from './memoryWikiState.ts'

const page = (id: string): MemoryWikiSummary => ({
  id,
  path: `path/${id}`,
  title: `Page ${id}`,
  createdAt: '2026-01-01T00:00:00Z',
  updatedAt: '2026-01-01T00:00:00Z',
})

test('query normalization trims and enforces the API bound', () => {
  assert.equal(normalizeMemoryWikiQuery('  database  '), 'database')
  assert.equal(normalizeMemoryWikiQuery(`  ${'q'.repeat(220)}  `), 'q'.repeat(200))
})

test('agent switching resets pages, selection, loading, and errors', () => {
  const previous = completeMemoryWikiList(beginMemoryWikiList('agent-a'), 'agent-a', [page('a')])
  assert.equal(previous.selectedPageId, 'a')
  assert.deepEqual(resetMemoryWikiState('agent-b'), {
    agentId: 'agent-b', pages: [], selectedPageId: null, status: 'empty', error: null,
  })
})

test('selection reconciliation preserves a valid selection and selects the first fallback', () => {
  assert.equal(reconcileMemoryWikiSelection('b', [page('a'), page('b')]), 'b')
  assert.equal(reconcileMemoryWikiSelection('missing', [page('a'), page('b')]), 'a')
  assert.equal(reconcileMemoryWikiSelection('missing', []), null)
})

test('empty, success, and failure states cannot leak old page selection', () => {
  const loading = beginMemoryWikiList('agent-a')
  const ready = completeMemoryWikiList(loading, 'agent-a', [page('a')])
  assert.equal(ready.status, 'ready')
  assert.equal(ready.selectedPageId, 'a')

  const empty = completeMemoryWikiList(ready, 'agent-a', [])
  assert.equal(empty.status, 'ready')
  assert.equal(empty.selectedPageId, null)
  assert.deepEqual(empty.pages, [])

  const failed = failMemoryWikiList(ready, 'agent-a', 'unavailable')
  assert.equal(failed.status, 'error')
  assert.equal(failed.error, 'unavailable')
  assert.equal(failed.selectedPageId, null)
  assert.deepEqual(failed.pages, [])
})

test('stale completions and failures from another agent are ignored', () => {
  const current = beginMemoryWikiList('agent-b')
  assert.equal(completeMemoryWikiList(current, 'agent-a', [page('old')]), current)
  assert.equal(failMemoryWikiList(current, 'agent-a', 'old failure'), current)
})

test('query truncation follows the API scalar bound without splitting a surrogate pair', () => {
  const query = `${'a'.repeat(199)}😀tail`
  const normalized = normalizeMemoryWikiQuery(query)
  assert.equal(normalized, `${'a'.repeat(199)}😀`)
  assert.equal([...normalized].length, 200)
  assert.equal(new URLSearchParams({ query: normalized }).get('query'), normalized)
})

test('supplementary characters receive the same 200-character query allowance', () => {
  assert.equal(normalizeMemoryWikiQuery(`  ${'😀'.repeat(201)}  `), '😀'.repeat(200))
  assert.equal(normalizeMemoryWikiQuery('  😀 exact  '), '😀 exact')
})
