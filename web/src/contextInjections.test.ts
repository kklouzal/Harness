import assert from 'node:assert/strict'
import test from 'node:test'
import { decodeContextInjectionPage, injectionCarrierText, inputSpanLabel, placeInjections, readContextInjections, type ContextInjection } from './contextInjections.ts'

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
  assert.match(inputSpanLabel('user_steering'), /while it worked/)
  assert.match(inputSpanLabel('internal_wake'), /Harness’s message/)
})

test('a read follows the pages and takes the input spans from the last one, keeping held spans when it stops before it', async () => {
  const row = (sequence: number) => ({ id: `ci-${sequence}`, sequence, runId: null, providerRequest: 1, kind: 'prefix', label: 'L',
    carrier: 'user_prefix', anchorKind: 'none', anchorId: null, position: 'before', content: 'c', contentChars: 1, createdAt: '2026-01-01T00:00:00Z' })
  const span = { messageId: 'm', origin: 'internal_wake', content: 'Wake' }
  const pages = new Map<number, unknown>([
    [0, { injections: [row(1), row(2)], inputSpans: [], nextSequence: 2 }],
    [2, { injections: [row(3)], inputSpans: [span], nextSequence: null }],
  ])
  const afters: number[] = []
  const read = async (after: number) => { afters.push(after); return pages.get(after) }
  const whole = await readContextInjections(read, { injections: [], inputSpans: [], cursor: 0 })
  assert.deepEqual(afters, [0, 2])
  assert.deepEqual(whole.injections.map((item) => item.id), ['ci-1', 'ci-2', 'ci-3'])
  assert.deepEqual(whole.inputSpans, [span])
  assert.equal(whole.cursor, 3)
  assert.equal(whole.more, false)
  // Ten full pages and more to come: the read stops at its bound with the spans it held, and says so.
  let next = 100
  const endless = async () => ({ injections: [row(++next)], inputSpans: [], nextSequence: next })
  const capped = await readContextInjections(endless, { injections: [], inputSpans: [span], cursor: 100 })
  assert.equal(capped.injections.length, 10)
  assert.deepEqual(capped.inputSpans, [span])
  assert.equal(capped.cursor, 110)
  assert.equal(capped.more, true)
})

test('Show Injections says when it is still reading and when nothing is recorded', async () => {
  const { injectionsStatusText } = await import('./contextInjections.ts')
  assert.equal(injectionsStatusText({ injections: [], inputSpans: [], error: null, loading: true }), 'Reading injections…')
  assert.match(injectionsStatusText({ injections: [], inputSpans: [], error: null })!, /^No injections are recorded for this conversation\./)
  assert.equal(injectionsStatusText({ injections: [], inputSpans: [], error: 'offline' }), null)
  assert.equal(injectionsStatusText({ injections: [], inputSpans: [{ messageId: 'm', origin: 'wake', content: 'x' } as never], error: null }), null)
})
