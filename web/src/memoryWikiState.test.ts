import assert from 'node:assert/strict'
import test from 'node:test'
import type { MemoryWikiPageSummary } from './appTypes.ts'
import { normalizeMemoryWikiQuery, reconcileMemoryWikiSelection } from './memoryWikiState.ts'

const page = (id: string): MemoryWikiPageSummary => ({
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

test('selection reconciliation preserves a valid selection and selects the first fallback', () => {
  assert.equal(reconcileMemoryWikiSelection('b', [page('a'), page('b')]), 'b')
  assert.equal(reconcileMemoryWikiSelection('missing', [page('a'), page('b')]), 'a')
  assert.equal(reconcileMemoryWikiSelection('missing', []), null)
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
