import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeContextInjectionPage, injectionCarrierText, inputSpanLabel, placeInjections, type ContextInjection } from './contextInjections.ts'

const injection = (overrides: Partial<ContextInjection> = {}): ContextInjection => ({
  id: 'i1', runId: 'r1', providerRequest: 1, kind: 'prefix', label: 'Harness context status', carrier: 'user_prefix',
  anchorKind: 'message', anchorId: 'm1', position: 'before', content: 'text', contentChars: 4, createdAt: '2026-01-01T00:00:00Z', ...overrides,
})
const wire = (overrides: Partial<ContextInjection> = {}) => ({ sequence: 7, ...injection(overrides) })

test('a page decodes its rows and reports the cursor of the last row', () => {
  const page = decodeContextInjectionPage({ injections: [wire()], inputSpans: [{ messageId: 'm1', origin: 'internal_wake', content: 'x' }], nextSequence: null })
  assert.equal(page.lastSequence, 7)
  assert.equal(page.injections[0]!.label, 'Harness context status')
  assert.equal(page.inputSpans[0]!.origin, 'internal_wake')
  assert.equal(decodeContextInjectionPage({ injections: [], inputSpans: [], nextSequence: null }).lastSequence, 0)
})

test('a malformed page is a read failure, never an empty list', () => {
  for (const malformed of [null, {}, { injections: [], inputSpans: [] }, { injections: [{ id: 'x' }], inputSpans: [], nextSequence: null },
    { injections: [wire({ position: 'inside' as 'before' })], inputSpans: [], nextSequence: null },
    { injections: [], inputSpans: [{ messageId: 1 }], nextSequence: null }])
    assert.throws(() => decodeContextInjectionPage(malformed))
})

test('injections are placed at their message or tool row, and nothing is dropped', () => {
  const rows = [{ key: 'message:m1', kind: 'message' }, { key: 'tool-group:r:t', kind: 'tool-group', tools: [{ id: 't1' }, { id: 't2' }] }, { key: 'reasoning:x', kind: 'reasoning' }]
  const placement = placeInjections(rows, [
    injection({ id: 'a' }),
    injection({ id: 'b', position: 'after' }),
    injection({ id: 'c', anchorKind: 'tool', anchorId: 't2', position: 'after' }),
    injection({ id: 'older', anchorId: 'not-loaded' }),
    injection({ id: 'free', anchorKind: 'none', anchorId: null }),
  ], [{ messageId: 'm1', origin: 'internal_wake', content: 'x' }, { messageId: 'not-loaded', origin: 'internal_wake', content: 'y' }])
  assert.deepEqual(placement.before.get('message:m1')!.map((item) => item.id), ['a'])
  assert.deepEqual(placement.after.get('message:m1')!.map((item) => item.id), ['b'])
  assert.deepEqual(placement.after.get('tool-group:r:t')!.map((item) => item.id), ['c'])
  assert.deepEqual(placement.unplaced.map((item) => item.id), ['older', 'free'])
  assert.equal(placement.spans.get('message:m1')!.length, 1)
})

test('where text went is worded, and an unknown carrier stays visible', () => {
  assert.equal(injectionCarrierText('user_prefix'), 'added before this message')
  assert.equal(injectionCarrierText('future_carrier'), 'future_carrier')
  assert.match(inputSpanLabel('wake_turn'), /whole message/)
  assert.match(inputSpanLabel('user_steering'), /steering/)
  assert.match(inputSpanLabel('internal_wake'), /by Harness/)
})
