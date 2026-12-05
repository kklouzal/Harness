import assert from 'node:assert/strict'
import test from 'node:test'
import {
  CHATTER_LIVE_PAGES, CHATTER_MAX_HELD, LIVE_REASON_TEXT, ChatterRunner, channelChatterPath, decodeChannelChatterEvent, decodeChannelChatterPage,
  formatProbability, mergeChatter, placeChatter, readShowChatter, rosterText, transcriptRowTime, writeShowChatter,
  type ChannelChatterItem, type ChannelChatterPage, type ChatterQuery, type ChatterState,
} from './channelChatter.ts'

const at = (second: number) => new Date(Date.UTC(2026, 10, 14, 12, 0, second)).toISOString()
const score = (overrides: Record<string, unknown> = {}) => ({
  release: 'rc2.1', latencyMs: 12.3, error: null, agentProbability: 0.97, unclear: 0.02, toGroup: 0.01,
  top: { label: 'Claudia', isAgent: true, probability: 0.97 },
  people: [{ label: 'Claudia', isAgent: true, probability: 0.97 }, { label: 'Bob', isAgent: false, probability: 0.03 }],
  decisions: { live: 'respond', liveReason: 'call' },
  roster: { source: 'presence', present: 3, speakers: 1, crowded: false }, ...overrides,
})
const wire = (n: number, overrides: Record<string, unknown> = {}) => ({
  eventId: `e${String(n).padStart(4, '0')}`, occurredAt: at(n), channelMode: 'voice', speaker: 'Bob', text: `line ${n}`,
  state: 'dormant', messageId: null, score: score(), ...overrides,
})
const item = (n: number, overrides: Record<string, unknown> = {}) => decodeChannelChatterPage({ items: [wire(n, overrides)], hasMoreBefore: false }).items[0]!

test('a page decodes its items in time order', () => {
  const page = decodeChannelChatterPage({ items: [wire(3), wire(1), wire(2, { state: 'admitted', messageId: 'm2', score: null })], hasMoreBefore: true })
  assert.deepEqual(page.items.map((value) => value.eventId), ['e0001', 'e0002', 'e0003'])
  assert.equal(page.hasMoreBefore, true)
  assert.equal(page.items[1]!.messageId, 'm2')
  assert.equal(page.items[1]!.score, null)
  assert.equal(page.items[0]!.score!.top!.label, 'Claudia')
  // Pruned text, and a failed score without the model's values.
  const failed = decodeChannelChatterPage({ items: [wire(4, { text: null, score: score({ error: 'model failed to load', latencyMs: null,
    agentProbability: null, unclear: null, toGroup: null, top: null, people: [],
    decisions: { live: 'ignore', liveReason: 'none' } }) })], hasMoreBefore: false }).items[0]!
  assert.equal(failed.text, null)
  assert.equal(failed.score!.error, 'model failed to load')
  assert.deepEqual(failed.score!.decisions, { live: 'ignore', liveReason: 'none' })
  // Pruned: the text and the people's names are gone, the numbers and decisions stay (the server's shape).
  const pruned = decodeChannelChatterPage({ items: [wire(5, { text: null, score: score({ top: null, people: [] }) })], hasMoreBefore: false }).items[0]!
  assert.equal(pruned.score!.top, null)
  assert.equal(pruned.score!.agentProbability, 0.97)
})

test('a malformed page is a read failure, never an empty or partial list', () => {
  const malformed: unknown[] = [null, {}, { items: [] }, { items: {}, hasMoreBefore: false },
    { items: [wire(1), wire(1)], hasMoreBefore: false },
    { items: [{ ...wire(1), eventId: '' }], hasMoreBefore: false },
    { items: [{ ...wire(1), occurredAt: 'yesterday' }], hasMoreBefore: false },
    { items: [{ ...wire(1), channelMode: 'video' }], hasMoreBefore: false },
    { items: [{ ...wire(1), state: 'ignored' }], hasMoreBefore: false },
    { items: [{ ...wire(1), messageId: 'm1' }], hasMoreBefore: false },
    { items: [{ ...wire(1), speaker: null }], hasMoreBefore: false },
    { items: [{ ...wire(1), text: 3 }], hasMoreBefore: false },
    { items: [wire(1, { score: score({ agentProbability: 1.2 }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ agentProbability: null }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ top: null }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ people: [] }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ latencyMs: -1 }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ release: '' }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ people: Array.from({ length: 9 }, () => ({ label: 'x', isAgent: false, probability: 0.1 })) }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ people: [{ label: 'x', isAgent: 'no', probability: 0.1 }] }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ decisions: { live: 'maybe', liveReason: 'call' } }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ decisions: { live: 'respond' } }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ decisions: { live: 'respond', liveReason: 'guess' } }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ roster: undefined }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ roster: { source: 'guess', present: null, speakers: 1, crowded: false } }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ roster: { source: 'presence', present: null, speakers: 1, crowded: false } }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ roster: { source: 'recent_speakers', present: 2, speakers: 1, crowded: false } }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ roster: { source: 'activity', present: null, speakers: -1, crowded: false } }) })], hasMoreBefore: false },
    { items: [wire(1, { score: score({ roster: { source: 'activity', present: null, speakers: 1, crowded: 'yes' } }) })], hasMoreBefore: false },
  ]
  for (const value of malformed) assert.throws(() => decodeChannelChatterPage(value), /invalid response/, JSON.stringify(value))
})

test('the user event, the request path and the remembered toggle', () => {
  assert.deepEqual(decodeChannelChatterEvent('{"conversationId":"c","eventId":"e"}'), { conversationId: 'c', eventId: 'e' })
  for (const invalid of ['{', '{"conversationId":"c"}', '{"conversationId":"","eventId":"e"}', 'null']) assert.equal(decodeChannelChatterEvent(invalid), null)
  assert.equal(channelChatterPath('a/b', { after: '2026-11-14T12:00:00.000Z', before: null }),
    '/api/conversations/a%2Fb/channel-chatter?after=2026-11-14T12%3A00%3A00.000Z&limit=200')
  assert.equal(channelChatterPath('c', { after: null, before: 'x' }, 5), '/api/conversations/c/channel-chatter?before=x&limit=5')
  assert.equal(channelChatterPath('c', { after: null, before: 'x', beforeEventId: 'e1' }, 5),
    '/api/conversations/c/channel-chatter?before=x&beforeEventId=e1&limit=5')
  const values = new Map<string, string>()
  const storage = { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => { values.set(key, value) } }
  assert.equal(readShowChatter(storage), true, 'on by default')
  writeShowChatter(storage, false)
  assert.equal(readShowChatter(storage), false)
  const blocked = { getItem: () => { throw new Error('blocked') }, setItem: () => { throw new Error('blocked') } }
  assert.equal(readShowChatter(blocked), true)
  assert.doesNotThrow(() => writeShowChatter(blocked, false))
})

test('a merge replaces what the read covers and keeps unchanged items by identity', () => {
  const held = [item(1), item(2), item(3)]
  const merged = mergeChatter(held, [item(2), item(3, { text: 'edited' }), item(4)], (value) => value.occurredAt > at(1))
  assert.deepEqual(merged.map((value) => value.eventId), ['e0001', 'e0002', 'e0003', 'e0004'])
  assert.equal(merged[0], held[0])
  assert.equal(merged[1], held[1], 'an equal item keeps its identity')
  assert.equal(merged[2]!.text, 'edited')
  // An item the read covers but no longer lists is gone (deleted with its event).
  assert.deepEqual(mergeChatter(held, [item(3)], (value) => value.occurredAt > at(1)).map((value) => value.eventId), ['e0001', 'e0003'])
})

type Row = { key: string; kind: string; at: string | null }
const rows: Row[] = [
  { key: 'message:m1', kind: 'message', at: at(10) },
  { key: 'tool-group:t', kind: 'tool-group', at: at(20) },
  { key: 'message:m2', kind: 'message', at: at(15) }, // out of order: placed by the running maximum
  { key: 'message:m3', kind: 'message', at: at(30) },
]
const timeOf = (row: Row) => row.at

test('chatter is placed at its time among the rows; admitted items follow their message', () => {
  const items = [item(5), item(12), item(16), item(25, { state: 'carried' }), item(31), item(30, { state: 'admitted', messageId: 'm3' }),
    item(29, { state: 'admitted', messageId: 'not-loaded' }), item(32, { state: 'admitted', messageId: null })].sort((a, b) => a.occurredAt.localeCompare(b.occurredAt))
  const placement = placeChatter(rows, timeOf, items, false)
  const ids = (list: ChannelChatterItem[] | undefined) => (list ?? []).map((value) => value.eventId)
  assert.deepEqual(ids(placement.before.get('message:m1')), ['e0005'])
  assert.deepEqual(ids(placement.before.get('tool-group:t')), ['e0012', 'e0016'])
  assert.deepEqual(ids(placement.before.get('message:m2')), [])
  assert.deepEqual(ids(placement.before.get('message:m3')), ['e0025'])
  assert.deepEqual(ids(placement.after.get('message:m3')), ['e0030'])
  assert.deepEqual(ids(placement.trailing), ['e0031', 'e0032'], 'an admitted item without a message stands alone')
  assert.equal(placement.oldestShown?.eventId, 'e0005')
  assert.equal(placement.hiddenOlder, 0)
  // While older rows are hidden, chatter before the first shown row is too.
  const windowed = placeChatter(rows, timeOf, items, true)
  assert.equal(windowed.hiddenOlder, 1)
  assert.equal(windowed.oldestShown?.eventId, 'e0012')
  assert.equal(placeChatter([], timeOf, [item(1)], false).trailing.length, 1)
})

test('a transcript row is placed at its own time', () => {
  assert.equal(transcriptRowTime({ kind: 'message', message: { createdAt: 'm' } }), 'm')
  assert.equal(transcriptRowTime({ kind: 'tool-group', tools: [{ requestedAt: 't' }] }), 't')
  assert.equal(transcriptRowTime({ kind: 'failure', run: { createdAt: 'c', completedAt: null } }), 'c')
  assert.equal(transcriptRowTime({ kind: 'failure', run: { createdAt: 'c', completedAt: 'd' } }), 'd')
})

test('probabilities never round to certainty or to nothing', () => {
  assert.equal(formatProbability(0.97), '97%')
  assert.equal(formatProbability(0.9995), '99.9%')
  assert.equal(formatProbability(0.0004), '0.1%')
  assert.equal(formatProbability(0), '0%')
  assert.equal(formatProbability(1), '100%')
})

// ---- The runner against a fake server -------------------------------------------------------------------------------

/** The server's semantics over `all` (ascending): the newest `limit` items strictly between the bounds. */
function fakeServer(all: ChannelChatterItem[], limit = 200) {
  const reads: ChatterQuery[] = []
  let gate: Promise<void> | null = null
  let fail: string | null = null
  const read = async (query: ChatterQuery): Promise<ChannelChatterPage> => {
    reads.push(query)
    if (gate) await gate
    if (fail) throw new Error(fail)
    const range = all.filter((value) => (query.after === null || value.occurredAt > query.after) && (query.before === null
      || value.occurredAt < query.before || value.occurredAt === query.before && query.beforeEventId !== undefined && value.eventId < query.beforeEventId))
    return { items: range.slice(-limit), hasMoreBefore: range.length > limit }
  }
  return { reads, read, hold() { let open!: () => void; gate = new Promise((resolve) => { open = resolve }); return () => { gate = null; open() } },
    fail(text: string | null) { fail = text } }
}
const settle = () => new Promise((resolve) => setTimeout(resolve, 0))
function runner(server: ReturnType<typeof fakeServer>, floor: string | null) {
  const published: ChatterState[] = []
  const value = new ChatterRunner(server.read, (state) => published.push(state), floor)
  value.start()
  return { runner: value, published, ids: () => value.current.items.map((entry) => entry.eventId) }
}

test('the first read takes the newest page after the floor; Load earlier reads the page before it', async () => {
  const all = Array.from({ length: 50 }, (_, n) => item(n))
  const server = fakeServer(all, 20)
  const view = runner(server, at(5))
  await settle()
  assert.deepEqual(server.reads, [{ after: at(5), before: null }])
  assert.deepEqual(view.ids()[0], 'e0030')
  assert.equal(view.runner.current.complete, false)
  assert.equal(view.runner.current.loading, false)
  view.runner.loadEarlier()
  await settle()
  assert.deepEqual(server.reads[1], { after: at(5), before: at(30), beforeEventId: 'e0030' })
  assert.equal(view.ids()[0], 'e0010')
  view.runner.loadEarlier()
  await settle()
  assert.equal(view.ids()[0], 'e0006', 'nothing at or before the floor')
  assert.equal(view.runner.current.complete, true)
  view.runner.loadEarlier()
  await settle()
  assert.equal(server.reads.length, 3, 'a complete range reads nothing more')
})

test('live changes during a read become one refresh from just before the newest held item', async () => {
  const all = [item(1), item(2)]
  const server = fakeServer(all)
  const view = runner(server, null)
  await settle()
  const release = server.hold()
  all.push(item(3))
  view.runner.changed('e0003')
  await settle()
  all.push(item(4), item(5))
  view.runner.changed('e0004')
  view.runner.changed('e0005')
  release()
  await settle(); await settle()
  assert.deepEqual(server.reads.slice(1), [{ after: new Date(Date.parse(at(2)) - 1).toISOString(), before: null },
    // e0004 and e0005 changed while the read was out: read again from just before the first of them that is held.
    { after: new Date(Date.parse(at(4)) - 1).toISOString(), before: null }])
  assert.deepEqual(view.ids(), ['e0001', 'e0002', 'e0003', 'e0004', 'e0005'])
  const first = view.runner.current.items[0]
  // A held item scored later is read again from just before it; the others keep their identity.
  all[1] = item(2, { score: score({ agentProbability: 0.5 }) })
  view.runner.changed('e0002')
  await settle()
  assert.deepEqual(server.reads.at(-1), { after: new Date(Date.parse(at(2)) - 1).toISOString(), before: null })
  assert.equal(view.runner.current.items[1]!.score!.agentProbability, 0.5)
  assert.equal(view.runner.current.items[0], first)
  // An unchanged refresh publishes nothing.
  const count = view.published.length
  view.runner.changed(null)
  await settle()
  assert.equal(view.published.length, count)
})

test('after missed changes (a reconnect) a refresh rereads every held item, so an older one that changed is current', async () => {
  const all = [item(1), item(2), item(3)]
  const server = fakeServer(all)
  const view = runner(server, null)
  await settle()
  // The oldest held item was carried or scored while the stream was down: its change event was never seen.
  all[0] = item(1, { score: score({ agentProbability: 0.25 }) })
  view.runner.changed(null)
  await settle()
  assert.deepEqual(server.reads.at(-1), { after: new Date(Date.parse(at(1)) - 1).toISOString(), before: null })
  assert.equal(view.runner.current.items[0]!.score!.agentProbability, 0.25)
})

test('a reconnect with more held items than the bounded pages read keeps the older ones and refreshes the newer', async () => {
  const all = Array.from({ length: 2 * CHATTER_LIVE_PAGES + 4 }, (_, n) => item(n))
  const server = fakeServer(all, 2)
  const view = runner(server, null)
  await settle()
  while (!view.runner.current.complete) { view.runner.loadEarlier(); await settle() }
  assert.equal(view.ids().length, all.length)
  const newestHeld = all.length - 1
  all[newestHeld] = item(newestHeld, { score: score({ agentProbability: 0.25 }) })
  all.push(item(all.length))
  view.runner.changed(null)
  await settle()
  assert.equal(view.ids().length, all.length, 'nothing held is let go: the pages reached the newest held item')
  assert.equal(view.ids()[0], 'e0000')
  assert.equal(view.runner.current.complete, true)
  assert.equal(view.runner.current.items.at(-2)!.score!.agentProbability, 0.25)
})

test('a live gap the bounded pages do not close starts over from the newest items', async () => {
  const all = [item(0)]
  const server = fakeServer(all, 2)
  const view = runner(server, null)
  await settle()
  for (let n = 1; n <= 2 * CHATTER_LIVE_PAGES + 3; n++) all.push(item(n))
  view.runner.changed(null)
  await settle()
  assert.equal(view.ids().length, 2 * CHATTER_LIVE_PAGES)
  assert.equal(view.ids().includes('e0000'), false, 'the held item before the gap is let go')
  assert.equal(view.runner.current.complete, false)
})

test('live chatter keeps at most the held bound', async () => {
  const all: ChannelChatterItem[] = []
  const server = fakeServer(all, 600)
  const view = runner(server, null)
  await settle()
  for (let n = 0; n < CHATTER_MAX_HELD + 300; n++) {
    all.push(item(n))
    if (n % 500 === 499) { view.runner.changed(null); await settle() }
  }
  view.runner.changed(null)
  await settle()
  assert.equal(view.ids().length, CHATTER_MAX_HELD)
  assert.equal(view.ids().at(-1), all.at(-1)!.eventId)
  assert.equal(view.runner.current.complete, false)
})

test('the floor follows the transcript: up lets chatter go, down reads the newly covered range', async () => {
  const all = Array.from({ length: 10 }, (_, n) => item(n))
  const server = fakeServer(all)
  const view = runner(server, at(4))
  await settle()
  assert.deepEqual(view.ids(), ['e0005', 'e0006', 'e0007', 'e0008', 'e0009'])
  assert.equal(view.runner.current.complete, true)
  view.runner.setFloor(at(6))
  await settle()
  assert.deepEqual(view.ids(), ['e0007', 'e0008', 'e0009'])
  assert.equal(server.reads.length, 1)
  view.runner.setFloor(null)
  await settle()
  assert.deepEqual(server.reads.at(-1), { after: null, before: at(7), beforeEventId: 'e0007' })
  assert.equal(view.ids().length, 10)
  assert.equal(view.runner.current.complete, true)
})

test('a failed read keeps what is held and says so; Retry reads again', async () => {
  const all = [item(1)]
  const server = fakeServer(all)
  server.fail('Fixture outage')
  const view = runner(server, null)
  await settle()
  assert.equal(view.runner.current.error, 'Fixture outage')
  assert.equal(view.runner.current.loading, false)
  view.runner.changed('e0001')
  await settle()
  assert.equal(server.reads.length, 1, 'live changes wait for the first read')
  server.fail(null)
  view.runner.retry()
  await settle()
  assert.deepEqual(view.ids(), ['e0001'])
  assert.equal(view.runner.current.error, null)
  server.fail('Second outage')
  all.push(item(2))
  view.runner.changed('e0002')
  await settle()
  assert.deepEqual(view.ids(), ['e0001'])
  assert.equal(view.runner.current.error, 'Second outage')
  server.fail(null)
  view.runner.retry()
  await settle()
  assert.deepEqual(view.ids(), ['e0001', 'e0002'])
})

test('a disposed runner publishes nothing more', async () => {
  const server = fakeServer([item(1)])
  const release = server.hold()
  const view = runner(server, null)
  view.runner.dispose()
  release()
  await settle()
  assert.equal(view.published.filter((state) => state.items.length > 0).length, 0)
})

test('a message the Audience threshold admitted decodes with its live reason and label', () => {
  const admitted = item(6, { state: 'admitted', messageId: 'm6', score: score({
    decisions: { live: 'respond', liveReason: 'audience' } }) })
  assert.equal(admitted.score!.decisions.liveReason, 'audience')
  assert.equal(LIVE_REASON_TEXT.audience, 'Audience at or above threshold')
})

test('Sidechat admission is distinguished from the background Audience score', () => {
  const admitted = item(6, { state: 'admitted', messageId: 'm6', score: score({
    decisions: { live: 'respond', liveReason: 'sidechat' } }) })
  assert.equal(admitted.score!.decisions.liveReason, 'sidechat')
  assert.equal(LIVE_REASON_TEXT.sidechat, 'Sidechat voice admission')
})

test('a score carries where its people came from and whether the room was crowded', () => {
  assert.deepEqual(item(7).score!.roster, { source: 'presence', present: 3, speakers: 1, crowded: false })
  assert.equal(rosterText(item(7).score!.roster!), 'live, 3 present, 1 speaking')
  const crowded = item(8, { score: score({ roster: { source: 'recent_speakers', present: null, speakers: 9, crowded: true } }) }).score!.roster!
  assert.equal(rosterText(crowded), 'recent speakers, 9 speaking, crowded')
  assert.equal(rosterText({ source: 'activity', present: null, speakers: 0, crowded: false }), "week's writers, 0 speaking")
  // Scored before the roster was kept.
  assert.equal(item(9, { score: score({ roster: null }) }).score!.roster, null)
})
