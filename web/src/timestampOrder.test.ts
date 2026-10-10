import assert from 'node:assert/strict'
import test from 'node:test'
import { compareTimestamps } from './timestampOrder.ts'
import { mergeOrdered } from './appApi.ts'
import { reconcileRuns } from './runStatus.ts'
import { orderedTranscriptItemsWithReasoning } from './transcript.ts'

for (const [earlier, later] of [
  ['2026-09-09T10:00:00Z', '2026-09-09T10:00:00.01Z'],
  ['2026-09-09T10:00:00.12Z', '2026-09-09T10:00:00.123Z'],
  ['2026-09-09T10:00:00.0000001Z', '2026-09-09T10:00:00.0000002Z'],
  ['2026-09-09T10:00:00.9999999Z', '2026-09-09T10:00:01Z'],
  ['2026-09-09T10:00:00.1230001+00:00', '2026-09-09T03:00:00.1230002-07:00'],
]) test(`preserves chronological precision: ${earlier}`, () => {
  assert.equal(compareTimestamps(earlier, later), -1)
  assert.equal(compareTimestamps(later, earlier), 1)
})

test('equal instants stay equal despite fractional padding or UTC offset', () => {
  assert.equal(compareTimestamps('2026-09-09T10:00:00.1Z', '2026-09-09T03:00:00.1000000-07:00'), 0)
  assert.equal(compareTimestamps('2026-09-09T10:00:00Z', '2026-09-09T10:00:00.000000Z'), 0)
})

test('invalid timestamps have deterministic ordering rather than NaN comparisons', () => {
  assert.equal(compareTimestamps('invalid', 'invalid'), 0)
  assert.equal(compareTimestamps('invalid', '2026-09-09T10:00:00Z'), 1)
  assert.equal(compareTimestamps('2026-09-09T10:00:00Z', 'invalid'), -1)
  assert.equal(compareTimestamps('a', 'z'), -1)
})

test('precision ordering agrees with exact fractional integers across 1,000 pairs', () => {
  let seed = 103
  const next = () => (seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0) % 1_000_000_000
  const stamp = (n: number) => `2026-09-09T10:00:00.${String(n).padStart(9, '0').replace(/0+$/, '') || '0'}Z`
  for (let index = 0; index < 1_000; index += 1) {
    const left = next(); const right = next()
    assert.equal(compareTimestamps(stamp(left), stamp(right)), left < right ? -1 : left > right ? 1 : 0)
  }
})

test('merged history and latest run selection use timestamp values, not their spelling', () => {
  const early = { id: 'z', createdAt: '2026-09-09T10:00:00Z', status: 'succeeded' as const }
  const late = { id: 'a', createdAt: '2026-09-09T10:00:00.01Z', status: 'running' as const }
  assert.deepEqual(mergeOrdered([late], [early]).map((x) => x.id), ['z', 'a'])
  assert.deepEqual(reconcileRuns([late], [early]).map((x) => x.id), ['z', 'a'])
})

test('cross-run transcript ordering retains sub-millisecond chronology', () => {
  const late = { id: 'a', runId: 'run-a', runSequence: 0, createdAt: '2026-09-09T10:00:00.0000002Z' }
  const early = { id: 'z', runId: 'run-b', runSequence: 0, createdAt: '2026-09-09T10:00:00.0000001Z' }
  const result = orderedTranscriptItemsWithReasoning([late, early], [])
  assert.equal(result[0].kind, 'message')
  assert.equal(result[0].kind === 'message' && result[0].message.id, 'z')
})

test('keyed timestamp sort matches pairwise ordering, is stable, and supports descending order', async () => {
  const { sortByTimestampThenId, timestampKey, compareTimestampKeys } = await import('./timestampOrder.ts')
  const rows = [
    { id: 'b', at: '2026-09-09T10:00:00.0000002Z' },
    { id: 'a', at: '2026-09-09T03:00:00.0000002-07:00' },
    { id: 'c', at: 'invalid' },
    { id: 'd', at: '2026-09-09T10:00:00.0000001Z' },
    { id: 'B', at: '2026-09-09T10:00:00.0000002Z' },
  ]
  const ascending = sortByTimestampThenId(rows, (row) => row.at, (row) => row.id).map((row) => row.id)
  // Code-unit ID order is locale independent ('B' < 'a' < 'b'); invalid text sorts last.
  assert.deepEqual(ascending, ['d', 'B', 'a', 'b', 'c'])
  assert.deepEqual(sortByTimestampThenId(rows, (row) => row.at, (row) => row.id, true).map((row) => row.id), [...ascending].reverse())
  for (const left of rows) for (const right of rows)
    assert.equal(compareTimestampKeys(timestampKey(left.at), timestampKey(right.at)), compareTimestamps(left.at, right.at))
})

test('timestamp parsing memo stays correct past its bound', async () => {
  const { timestampKey } = await import('./timestampOrder.ts')
  for (let index = 0; index < 70_000; index += 1) {
    const text = new Date(Date.UTC(2026, 0, 1) + index * 1000).toISOString()
    assert.equal(timestampKey(text).milliseconds, Date.parse(text))
  }
  assert.ok(Number.isNaN(timestampKey('not a timestamp').milliseconds))
})
