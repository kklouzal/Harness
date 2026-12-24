import assert from 'node:assert/strict'
import test from 'node:test'
import { toolResultSummary } from './toolResultSummary.ts'

const json = (value: unknown) => JSON.stringify(value)

test('memory_search says what was searched and what was found, in the current and older result shapes', () => {
  assert.deepEqual(toolResultSummary('memory_search', json({ query: 'lisbon   hotel', limit: 4 }),
    json({ results: [{ id: 'memory:1', snippet: 'Stayed at Hotel Alfama\nin 2024.' }, { id: 'memory:2', snippet: 'Prefers trains.' }] })), {
    headline: 'Searched memory for “lisbon hotel”: 2 results.',
    items: ['Stayed at Hotel Alfama in 2024.', 'Prefers trains.'], note: null,
  })
  // An older row: full content, a title and a path, scores the summary does not need; arguments not stored as JSON.
  assert.deepEqual(toolResultSummary('memory_search', 'memory_search', json({ results: [
    { id: 'x', title: 'Travel', path: 'people/owner/travel.md', content: 'Likes Lisbon.', score: 0.71, source: 'wiki' }] })), {
    headline: 'Searched memory: 1 result.', items: ['Travel (people/owner/travel.md): Likes Lisbon.'], note: null,
  })
  assert.deepEqual(toolResultSummary('memory_search', json({ query: 'q' }), json({ results: [], note: 'Conversation-history recall was unavailable.' })), {
    headline: 'Searched memory for “q”: nothing found.', items: [], note: 'Conversation-history recall was unavailable.',
  })
  // Long snippets are cut and at most twelve are listed; the headline still counts them all.
  const many = toolResultSummary('memory_search', null, json({ results: Array.from({ length: 20 }, (_, index) => ({ id: String(index), snippet: 'x'.repeat(500) })) }))!
  assert.equal(many.headline, 'Searched memory: 20 results.')
  assert.equal(many.items.length, 12)
  assert.equal(many.items[0]!.length, 240)
})

test('memory_get, memory_list and memory_edit are told in words', () => {
  assert.deepEqual(toolResultSummary('memory_get', json({ id: 'memory:1' }), json({ found: false, memory: null })),
    { headline: 'Looked up a memory entry: not found.', items: [], note: null })
  assert.deepEqual(toolResultSummary('memory_get', null, json({ found: true, memory: { id: 'memory:1', content: 'Owner likes Lisbon.' },
    receipt: { id: 'memory:1', action: 'remember', curation_status: 'curated', outcome: 'applied',
      pages: ['people/owner/travel.md', { id: 'memory:2', title: 'Trips', path: 'trips', snippet: 'Lisbon in May.' }], recall_suppressed: false } })), {
    headline: 'Read a memory entry.',
    items: ['Owner likes Lisbon.', 'Request: remember Curation: curated. Outcome: applied.', 'Page: people/owner/travel.md', 'Page: Trips (trips): Lisbon in May.'], note: null,
  })
  assert.deepEqual(toolResultSummary('memory_list', '{}', json({ memories: [
    { id: 'memory:1', title: 'Travel', path: 'people/owner/travel.md', snippet: 'Likes Lisbon.', updated_at: '2026-11-01T00:00:00Z', curation_status: 'pending' }] })), {
    headline: 'Listed recent memory: 1 entry.', items: ['Travel (people/owner/travel.md): Likes Lisbon. · pending'], note: null,
  })
  assert.deepEqual(toolResultSummary('memory_edit', json({ action: 'remember', content: 'Owner prefers aisle seats.' }),
    json({ queued: true, action: 'remember', saved: true, searchable_now: true, curation_status: 'pending', id: 'memory:9' })), {
    headline: 'Remember request saved and searchable now. Curation: pending.', items: ['Owner prefers aisle seats.'], note: null,
  })
  const forget = toolResultSummary('memory_edit', null, json({ queued: true, action: 'forget', applied: false, searchable_now: false,
    curation_status: 'pending', id: 'memory:9', note: 'Nothing has changed yet: the forget request is applied by curation.' }))!
  assert.equal(forget.headline, 'Forget request queued; nothing has changed until curation applies it. Curation: pending.')
  assert.equal(forget.note, 'Nothing has changed yet: the forget request is applied by curation.')
})

test('anything it does not understand has no summary, so the raw result is shown alone', () => {
  assert.equal(toolResultSummary('exec', 'ls', 'file.txt'), null)
  assert.equal(toolResultSummary(null, null, '{}'), null)
  assert.equal(toolResultSummary('memory_search', null, 'not json'), null)
  assert.equal(toolResultSummary('memory_search', null, json({ error: 'refused' })), null)
  assert.equal(toolResultSummary('memory_search', null, json([1, 2])), null)
  assert.equal(toolResultSummary('memory_search', null, ''), null)
  assert.equal(toolResultSummary('memory_edit', null, json({ something: 'else' })), null)
  assert.equal(toolResultSummary('memory_get', null, json({ unrelated: true })), null)
  assert.equal(toolResultSummary('memory_future_tool', null, json({ results: [] })), null)
  // Odd entries are skipped, never rendered as "undefined".
  assert.deepEqual(toolResultSummary('memory_list', null, json({ memories: [null, 5, {}, { title: 'Only a title' }] })),
    { headline: 'Listed recent memory: 4 entries.', items: ['Only a title'], note: null })
})
