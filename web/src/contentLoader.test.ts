import assert from 'node:assert/strict'
import test from 'node:test'
import {
  MAX_CONTENT_READ_IDS,
  createContentLoader,
  decodeContentRows,
  utf8ByteLength,
  type ContentRowDecoder,
} from './contentLoader.ts'

type Read = { ids: string[]; signal: AbortSignal; resolve: (value: unknown) => void; reject: (reason: unknown) => void }

const decodeRow: ContentRowDecoder<string> = (row) =>
  typeof row.id === 'string' && typeof row.content === 'string' && row.content.length > 0 ? { id: row.id, value: row.content } : null

function harness(concurrency?: number) {
  const reads: Read[] = []
  const flushes: (() => void)[] = []
  const loader = createContentLoader({
    read: (ids, signal) => new Promise((resolve, reject) => { reads.push({ ids, signal, resolve, reject }) }),
    decodeRow,
    schedule: (flush) => { flushes.push(flush) },
    ...(concurrency === undefined ? {} : { concurrency }),
  })
  const tick = () => { for (const flush of flushes.splice(0)) flush() }
  const settle = () => new Promise((resolve) => setTimeout(resolve, 0))
  return { loader, reads, tick, settle }
}

const ids = (count: number, prefix = 'r') => Array.from({ length: count }, (_, index) => `${prefix}${index}`)
const reply = (requested: string[], skip = new Set<string>()) =>
  requested.filter((id) => !skip.has(id)).map((id) => ({ id, content: `text of ${id}` }))

test('IDs requested in one tick share one read; more than 32 split into bounded reads', async () => {
  const { loader, reads, tick } = harness(4)
  for (const id of ids(40)) loader.request(id)
  assert.equal(reads.length, 0)
  assert.deepEqual(loader.get('r0'), { status: 'loading' })
  tick()
  assert.deepEqual(reads.map((read) => read.ids.length), [MAX_CONTENT_READ_IDS, 8])
  assert.deepEqual(reads.flatMap((read) => read.ids), ids(40))
})

test('the default scheduler coalesces requests made in the same synchronous turn', async () => {
  const reads: string[][] = []
  const loader = createContentLoader({ read: async (requested) => { reads.push(requested); return reply(requested) }, decodeRow })
  loader.request('a'); loader.request('b'); loader.request('c')
  await new Promise((resolve) => setTimeout(resolve, 0))
  assert.deepEqual(reads, [['a', 'b', 'c']])
  assert.deepEqual(loader.get('b'), { status: 'loaded', value: 'text of b' })
})

test('at most the configured number of reads are in flight; later IDs join the next read', async () => {
  const { loader, reads, tick, settle } = harness(2)
  for (const id of ids(70)) loader.request(id)
  tick()
  assert.deepEqual(reads.map((read) => read.ids.length), [32, 32])
  loader.request('late-a'); loader.request('late-b')
  tick()
  assert.equal(reads.length, 2)
  reads[0]!.resolve(reply(reads[0]!.ids))
  await settle()
  assert.deepEqual(reads[2]!.ids, [...ids(70).slice(64), 'late-a', 'late-b'])
  assert.equal(reads.length, 3)
})

test('loaded and missing IDs are cached; duplicate and repeated requests never read again', async () => {
  const { loader, reads, tick, settle } = harness()
  loader.request('a'); loader.request('a'); loader.request('gone')
  tick()
  assert.deepEqual(reads[0]!.ids, ['a', 'gone'])
  reads[0]!.resolve(reply(['a', 'gone'], new Set(['gone'])))
  await settle()
  assert.deepEqual(loader.get('a'), { status: 'loaded', value: 'text of a' })
  assert.deepEqual(loader.get('gone'), { status: 'missing' })
  const loaded = loader.get('a')
  loader.request('a'); loader.request('gone'); loader.retry('a'); loader.retry('gone')
  tick()
  assert.equal(reads.length, 1)
  assert.equal(loader.get('a'), loaded) // stable snapshot for useSyncExternalStore
})

test('a failed read marks its IDs failed until an explicit retry reads them again', async () => {
  const { loader, reads, tick, settle } = harness()
  loader.request('a'); loader.request('b')
  tick()
  reads[0]!.reject(new Error('503 Service Unavailable'))
  await settle()
  assert.deepEqual(loader.get('a'), { status: 'failed', error: '503 Service Unavailable' })
  loader.request('a')
  tick()
  assert.equal(reads.length, 1)
  loader.retry('a')
  assert.deepEqual(loader.get('a'), { status: 'loading' })
  tick()
  assert.deepEqual(reads[1]!.ids, ['a'])
  reads[1]!.resolve(reply(['a']))
  await settle()
  assert.deepEqual(loader.get('a'), { status: 'loaded', value: 'text of a' })
  assert.equal(loader.get('b')?.status, 'failed')
})

test('a response naming unrequested, repeated or empty rows fails the whole read', async () => {
  for (const response of [
    [{ id: 'other', content: 'x' }],
    [{ id: 'a', content: 'x' }, { id: 'a', content: 'x' }],
    [{ id: 'a', content: '' }],
    [{ id: 'a' }],
    { id: 'a', content: 'x' },
    null,
  ]) {
    const { loader, reads, tick, settle } = harness()
    loader.request('a'); loader.request('b')
    tick()
    reads[0]!.resolve(response)
    await settle()
    assert.deepEqual(loader.get('a'), { status: 'failed', error: 'The server returned an invalid response.' }, JSON.stringify(response))
    assert.equal(loader.get('b')?.status, 'failed')
  }
})

test('dispose aborts reads in flight, drops queued IDs and ignores late results and requests', async () => {
  const { loader, reads, tick, settle } = harness(1)
  for (const id of ids(40)) loader.request(id)
  tick()
  assert.equal(reads.length, 1)
  loader.dispose()
  assert.equal(reads[0]!.signal.aborted, true)
  reads[0]!.resolve(reply(reads[0]!.ids))
  await settle()
  assert.deepEqual(loader.get('r0'), { status: 'loading' })
  loader.request('new'); loader.retry('r0')
  tick()
  await settle()
  assert.equal(reads.length, 1)
  assert.equal(loader.get('new'), undefined)
})

test('listeners are per ID and stop after unsubscribing', async () => {
  const { loader, reads, tick, settle } = harness()
  const calls: string[] = []
  const stopA = loader.subscribe('a', () => calls.push('a'))
  loader.subscribe('b', () => calls.push('b'))
  loader.request('a')
  assert.deepEqual(calls, ['a'])
  tick()
  stopA()
  reads[0]!.resolve(reply(['a']))
  await settle()
  assert.deepEqual(calls, ['a'])
  loader.request('b')
  assert.deepEqual(calls, ['a', 'b'])
})

test('content decoding accepts only requested IDs, each once, through the row decoder', () => {
  assert.deepEqual(decodeContentRows([], ['a'], decodeRow), new Map())
  assert.deepEqual(decodeContentRows([{ id: 'a', content: 'x' }], ['a', 'b'], decodeRow), new Map([['a', { value: 'x' }]]))
  assert.equal(decodeContentRows([{ id: 'a', content: 'x' }, { id: 'b', content: 'y' }], ['a'], decodeRow), null)
  assert.equal(decodeContentRows([{ id: 'a', content: '' }], ['a'], decodeRow), null)
  assert.equal(decodeContentRows(['a'], ['a'], decodeRow), null)
})

test('UTF-8 length matches the encoder for one- to four-byte sequences', () => {
  const encoder = new TextEncoder()
  for (const text of ['', 'plain', 'é café', '→ €', '\u{1F600}\u{10FFFF}', 'mixed é→\u{1F600} text'])
    assert.equal(utf8ByteLength(text), encoder.encode(text).length, text)
})
