import assert from 'node:assert/strict'
import test from 'node:test'
import { createListMover, decodeListPlaces, hasOwnOrder, inListOrder, withMoves, type ListMove, type ListMoves } from './listOrder.ts'
import { dropBelow, stepBelow } from './listReorder.ts'

const id = (row: { id: string }) => row.id
const row = (name: string, extra: { position?: number | null; createdAt?: string; lastActivityAt?: string } = {}) => ({ id: name, ...extra })

test('in the person’s own order a row stands at its place, and a new one at its creation, whatever was active since', () => {
  const list = [
    row('second', { position: Date.parse('2026-05-01T00:00:00Z') * 1_000, lastActivityAt: '2026-06-09T00:00:00Z' }),
    row('first', { position: Date.parse('2026-05-01T00:00:00Z') * 1_000 + 1, lastActivityAt: '2026-01-01T00:00:00Z' }),
    row('created here', { createdAt: '2026-05-02T00:00:00Z' }),
    row('undated'),
  ]
  assert.equal(hasOwnOrder(list), true)
  assert.deepEqual(inListOrder(list, true, id).map(id), ['created here', 'first', 'second', 'undated'])
  assert.equal(hasOwnOrder([row('a', { position: null }), row('b')]), false)
})

test('moves that are not saved yet show at once, one after the other; a move beside a row that is gone changes nothing', () => {
  const list = ['a', 'b', 'c', 'd'].map((name) => row(name))
  const after = (...moves: ListMove[]) => withMoves(list, moves, id).map(id).join('')
  assert.equal(after(), 'abcd')
  assert.equal(after({ id: 'd', after: null }), 'dabc')
  assert.equal(after({ id: 'a', after: 'c' }, { id: 'b', after: 'a' }), 'cabd')
  assert.equal(after({ id: 'a', after: 'gone' }, { id: 'gone', after: null }, { id: 'c', after: 'a' }), 'acbd')
  assert.equal(list.map(id).join(''), 'abcd')
})

test('a row that is let go lies below the last one whose middle it passed, and nowhere else than before is no move', () => {
  const rows = ['a', 'b', 'c', 'open'].map((name, index) => ({ id: name, middle: 10 + index * 20, extra: name === 'open' }))
  assert.equal(dropBelow(rows, 'c', 0), null)
  assert.equal(dropBelow(rows, 'c', 15), 'a')
  assert.equal(dropBelow(rows, 'a', 35), 'b')
  assert.equal(dropBelow(rows, 'a', 500), 'c', 'below the open chat from before the loaded pages lies nothing of the list')
  for (const y of [0, 25]) assert.equal(dropBelow(rows, 'a', y), undefined)
  for (const y of [35, 500]) assert.equal(dropBelow(rows, 'c', y), undefined)
  assert.equal(dropBelow(rows, 'open', 15), 'a', 'the open chat itself can go up into the list')
  assert.equal(dropBelow(rows, 'open', 500), undefined)
})

test('a step with the keyboard passes one row and ends at the ends', () => {
  assert.deepEqual(['a', 'b', 'c'].map((name) => stepBelow(['a', 'b', 'c'], name, -1)), [undefined, null, 'a'])
  assert.deepEqual(['a', 'b', 'c'].map((name) => stepBelow(['a', 'b', 'c'], name, 1)), ['b', 'c', undefined])
})

test('the places of an answer are numbers by row', () => {
  assert.deepEqual([...decodeListPlaces({ positions: { a: 3, b: -1 } })], [['a', 3], ['b', -1]])
  for (const invalid of [null, {}, { positions: null }, { positions: { a: '3' } }, { positions: { a: 1.5 } }])
    assert.throws(() => decodeListPlaces(invalid), /invalid order/)
})

/** A mover over a server that answers when the test says so. */
function setup() {
  const sent: Array<{ list: string; move: ListMove | null; answer: (positions?: Record<string, number>) => void; refuse: (text: string) => void }> = []
  const log: string[] = []
  let state!: ListMoves
  const settle = () => new Promise<void>((resolve) => setImmediate(resolve))
  const request = (list: string, move: ListMove | null) => new Promise<ReadonlyMap<string, number>>((resolve, reject) =>
    sent.push({ list, move, answer: (positions = {}) => resolve(new Map(Object.entries(positions))), refuse: (text) => reject(new Error(text)) }))
  const mover = createListMover({
    send: request,
    sort: async (list) => { await request(list, null) },
    placed: (list, positions) => { log.push(`${list} placed ${[...positions.keys()]} with ${state.moves[list]?.length} waiting`) },
    reread: (list) => { log.push(`${list} reread`) },
    publish: (next) => { state = next },
  })
  return { mover, sent, log, settle, state: () => state, waiting: (list: string) => (state.moves[list] ?? []).map((move) => `${move.id}>${move.after}`) }
}

test('moves of a list are sent one at a time, and each is shown until the list has its place', async () => {
  const { mover, sent, log, settle, waiting } = setup()
  mover.move('chats', { id: 'a', after: 'b' })
  mover.move('chats', { id: 'c', after: null })
  // The same row again before its move left: only where it ends is sent.
  mover.move('chats', { id: 'c', after: 'a' })
  mover.move('chats', { id: 'c', after: 'b' })
  mover.move('projects', { id: 'p', after: null })
  assert.deepEqual(sent.map(({ list, move }) => `${list} ${move!.id}`), ['chats a', 'projects p'])
  assert.deepEqual(waiting('chats'), ['a>b', 'c>b'])
  sent[0]!.answer({ a: 1 })
  await settle()
  assert.deepEqual(log, ['chats placed a with 2 waiting'])
  assert.deepEqual(waiting('chats'), ['c>b'])
  assert.deepEqual(sent[2]!.move, { id: 'c', after: 'b' })
  // One that is on its way is not taken back: the next follows it.
  mover.move('chats', { id: 'c', after: null })
  assert.deepEqual(waiting('chats'), ['c>b', 'c>null'])
  sent[2]!.answer({ c: 2 }); await settle(); sent[3]!.answer({ c: 3 }); await settle()
  assert.deepEqual(waiting('chats'), [])
  assert.deepEqual(waiting('projects'), ['p>null'])
})

test('a move that is refused puts the list back, with those that waited for it, says so and reads the list', async () => {
  const { mover, sent, log, settle, state, waiting } = setup()
  mover.move('chats', { id: 'a', after: 'b' })
  mover.move('chats', { id: 'c', after: 'a' })
  sent[0]!.refuse('The list has changed. Try again.')
  await settle()
  assert.deepEqual(waiting('chats'), [])
  assert.deepEqual(state().failure, { list: 'chats', text: 'The order was not saved. The list has changed. Try again.' })
  assert.deepEqual(log, ['chats reread'])
  assert.equal(sent.length, 1)
  mover.move('chats', { id: 'a', after: null })
  assert.equal(state().failure, null, 'the next try starts without the old message')
  assert.equal(sent.length, 2)
})

test('sorting by activity reads the list once it is done, and waits for no second press', async () => {
  const { mover, sent, log, settle, state } = setup()
  mover.sortByActivity('chats')
  mover.sortByActivity('chats')
  assert.equal(sent.length, 1)
  assert.equal(state().sorting, 'chats')
  sent[0]!.answer()
  await settle()
  assert.deepEqual([state().sorting, log], [null, ['chats reread']])
})
