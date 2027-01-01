import assert from 'node:assert/strict'
import test from 'node:test'
import {
  createConversationDirectory, decodeConversationDirectoryChange, stampConversationActivity,
  type ConversationDirectoryView,
} from './conversationDirectory.ts'
import { conversationIdsPath, conversationPagePath } from './conversationPaths.ts'
import { listedChats } from './chatSelection.ts'
import { hasOwnOrder, listPlace } from './listOrder.ts'

type Row = { id: string; title: string; projectId: string | null; parentConversationId?: string | null; cronJobId?: string | null; lastActivityAt?: string | null; position?: number | null }
const at = (minute: number) => new Date(Date.UTC(2026, 11, 1, 0, minute)).toISOString()
const chat = (id: string, minute: number, extra: Partial<Row> = {}): Row => ({ id, title: id, projectId: null, lastActivityAt: at(minute), ...extra })

/** A directory over a server that pages `rows` by activity, or by `position` once one has it, with a clock the test moves. */
function setup(rows: Row[], { needed = [] as string[], projects = {} as Record<string, { projectId: string; title: string }> } = {}) {
  const server = new Map(rows.map((row) => [row.id, row]))
  const reads: string[] = []
  let time = 0
  let timers: Array<{ id: number; due: number; callback: () => void }> = []
  let nextTimer = 1
  let view!: ConversationDirectoryView<Row>
  const calls = { deleted: [] as string[], projectsChanged: [] as Array<readonly string[] | null>, projectActivity: [] as string[], projectOrder: [] as string[] }
  const control = { fail: false, hold: null as Promise<void> | null, needed }
  const answer = async <T>(read: string, value: () => T, signal: AbortSignal): Promise<T> => {
    reads.push(read)
    // What the server read, before the answer travels.
    const result = value()
    if (control.hold) await control.hold
    if (signal.aborted) throw new Error('aborted')
    if (control.fail) throw new Error('offline')
    return result
  }
  const directory = createConversationDirectory<Row>({
    readPage: (before, limit, signal) => answer(`page ${before ?? 'first'} ${limit}`, () => {
      const own = hasOwnOrder([...server.values()])
      const place = (row: Row) => listPlace(row, own) ?? Number.NEGATIVE_INFINITY
      const chats = listedChats([...server.values()], null, null, own)
      const [at, below] = before?.split(' ') ?? []
      const rest = before === null ? chats : chats.filter((row) => place(row) < Number(at) || place(row) === Number(at) && row.id < below!)
      const conversations = rest.slice(0, limit).map((row) => ({ ...row, position: row.position ?? null }))
      return { conversations, nextCursor: limit < rest.length ? `${place(conversations.at(-1)!)} ${conversations.at(-1)!.id}` : null }
    }, signal),
    readIds: (ids, signal) => answer(`ids ${ids.join(',')}`, () => ids.flatMap((id) => server.get(id) ?? []), signal),
    needed: () => control.needed,
    inProject: (id) => projects[id] ?? null,
    publish: (next) => { view = next },
    deleted: (ids) => { calls.deleted.push(...ids) },
    projectsChanged: (ids) => { calls.projectsChanged.push(ids) },
    projectActivity: (projectId, when, started) => { calls.projectActivity.push(`${projectId} ${when} ${started}`) },
    projectOrderChanged: (list, placed) => { calls.projectOrder.push(`${list} ${placed ? `${placed.id} ${placed.position}` : 'all'}`) },
    timers: {
      now: () => time,
      set: (callback, milliseconds) => { timers.push({ id: nextTimer, due: time + milliseconds, callback }); return nextTimer++ },
      clear: (handle) => { timers = timers.filter(({ id }) => id !== handle) },
    },
  })
  const settle = () => new Promise<void>((resolve) => setImmediate(resolve))
  const advance = async (milliseconds: number) => {
    const end = time + milliseconds
    for (;;) {
      const next = timers.filter(({ due }) => due <= end).sort((left, right) => left.due - right.due)[0]
      if (!next) break
      time = next.due
      timers = timers.filter((timer) => timer !== next)
      next.callback()
      await settle()
    }
    time = end
    await settle()
  }
  return { directory, server, reads, calls, control, settle, advance, view: () => view,
    listed: (open: string | null = null) => listedChats(view.conversations, view.reachesBackTo, open, view.ownOrder).map(({ id }) => id) }
}
const many = (count: number, first = 0) => Array.from({ length: count }, (_, index) => chat(`chat-${first + index}`, 1_000 - first - index))

test('a conversations-changed event decodes to a change, and anything else to nothing', () => {
  assert.deepEqual(decodeConversationDirectoryChange('{"agentId":"a","conversationId":"c","change":"created"}'),
    { change: 'created', agentId: 'a', conversationId: 'c' })
  assert.deepEqual(decodeConversationDirectoryChange('{"agentId":"a","conversationId":"c","change":"deleted","extra":1}'),
    { change: 'deleted', agentId: 'a', conversationId: 'c' })
  assert.deepEqual(decodeConversationDirectoryChange('{"change":"resync"}'), { change: 'resync' })
  assert.deepEqual(decodeConversationDirectoryChange('{"conversationId":"c","change":"activity","at":"2026-11-11T12:00:00.5+00:00"}'),
    { change: 'activity', conversationId: 'c', at: '2026-11-11T12:00:00.5+00:00' })
  assert.deepEqual(decodeConversationDirectoryChange('{"change":"moved","list":"chats","itemId":"c","position":1767225600000001}'),
    { change: 'moved', list: 'chats', itemId: 'c', position: 1767225600000001 })
  assert.deepEqual(decodeConversationDirectoryChange('{"change":"reordered","list":"p1"}'), { change: 'reordered', list: 'p1' })
  for (const invalid of ['{"change":"moved","list":"chats","itemId":"c"}', '{"change":"moved","list":"chats","itemId":"c","position":1.5}', '{"change":"moved","itemId":"c","position":1}', '{"change":"reordered"}'])
    assert.equal(decodeConversationDirectoryChange(invalid), null)
  for (const invalid of [null, 5, '', 'not json', '[]', '{}', '{"change":"renamed","agentId":"a","conversationId":"c"}',
    '{"change":"changed","agentId":"a"}', '{"change":"changed","agentId":"","conversationId":"c"}', `{"change":"resync","pad":"${'x'.repeat(600)}"}`,
    '{"change":"activity","conversationId":"c"}', '{"change":"activity","conversationId":"c","at":"soon"}', '{"change":"activity","at":"2026-11-11T12:00:00Z"}'])
    assert.equal(decodeConversationDirectoryChange(invalid), null)
})

test('the read addresses name the page, the agent and the IDs', () => {
  assert.equal(conversationPagePath({ limit: 50 }), '/api/conversations?limit=50')
  assert.equal(conversationPagePath({ limit: 20, before: 'a+b', agentId: 'agent' }), '/api/conversations?limit=20&before=a%2Bb&agentId=agent')
  assert.equal(conversationIdsPath(['a', 'b']), '/api/conversations?ids=a,b')
})

test('a turn dates its row, and an unchanged list keeps its identity', () => {
  const list = [chat('c1', 11), chat('c2', 9), { ...chat('c3', 0), lastActivityAt: null }]
  const stamped = stampConversationActivity(list, 'c2', at(12))
  assert.equal(stamped[1]!.lastActivityAt, at(12))
  assert.equal(stamped[0], list[0])
  assert.equal(stampConversationActivity(list, 'c3', at(12))[2]!.lastActivityAt, at(12))
  assert.equal(stampConversationActivity(list, 'other', at(12)), list)
  assert.equal(stampConversationActivity(stamped, 'c2', at(12)), stamped)
})

test('chats load in pages; a conversation missing from a page is not deleted', async () => {
  const { directory, reads, calls, settle, view, listed } = setup(many(120), { needed: ['chat-110'] })
  directory.start()
  assert.equal(view().status, 'loading')
  await settle()
  assert.deepEqual(reads, ['page first 50', 'ids chat-110'])
  assert.equal(view().status, 'ready')
  // The one with a draft is held although no loaded page has it, and listed only while it is open.
  assert.equal(directory.find('chat-110')?.id, 'chat-110')
  assert.equal(listed().length, 50)
  assert.equal(listed('chat-110').at(-1), 'chat-110')
  await directory.loadOlder()
  assert.equal(listed().length, 100)
  assert.notEqual(view().reachesBackTo, null)
  await directory.loadOlder()
  assert.equal(listed().length, 120)
  assert.equal(view().reachesBackTo, null, 'every chat is loaded')
  await directory.loadOlder()
  assert.equal(reads.length, 4, 'there is no further page')
  assert.deepEqual(calls.deleted, [])
})

test('only the ID read or a deleted event means deleted', async () => {
  const { directory, server, calls, settle, view } = setup(many(60), { needed: ['gone'] })
  directory.start()
  await settle()
  // Somebody has a draft for it, and the server does not know it: missing, not deleted here.
  assert.deepEqual([...view().missing], ['gone'])
  assert.deepEqual(calls.deleted, [])
  server.delete('chat-3')
  directory.announce({ change: 'deleted', agentId: 'a', conversationId: 'chat-3' })
  assert.equal(directory.find('chat-3'), null)
  assert.deepEqual(calls.deleted, ['chat-3'])
  // Opening something unknown reads it once; the answer without it says it is missing.
  await directory.fetch(['never'])
  assert.equal(view().missing.has('never'), true)
})

test('a burst of changes is one read, and the next one waits a second', async () => {
  const { directory, server, reads, settle, advance, listed } = setup(many(5))
  directory.start()
  await settle()
  reads.length = 0
  for (let index = 0; index < 30; index++) {
    server.set(`new-${index}`, chat(`new-${index}`, 2_000 + index))
    directory.announce({ change: 'created', agentId: 'a', conversationId: `new-${index}` })
    directory.announce({ change: 'activity', conversationId: `new-${index}`, at: at(2_000 + index) })
  }
  await advance(150)
  assert.equal(reads.length, 1)
  assert.equal(listed().length, 35)
  server.set('later', chat('later', 3_000))
  directory.announce({ change: 'created', agentId: 'a', conversationId: 'later' })
  await advance(900)
  assert.equal(reads.length, 1)
  await advance(100)
  assert.equal(reads.length, 2)
  assert.equal(listed()[0], 'later')
  // A turn in a held chat needs no read at all.
  directory.announce({ change: 'activity', conversationId: 'chat-4', at: at(4_000) })
  await advance(5_000)
  assert.equal(reads.length, 2)
  assert.equal(listed()[0], 'chat-4')
})

test('subagents and scheduled jobs are looked at once and never listed', async () => {
  const { directory, server, reads, settle, advance, listed } = setup(many(2))
  directory.start()
  await settle()
  reads.length = 0
  server.set('child', chat('child', 2_000, { parentConversationId: 'chat-0' }))
  server.set('job', chat('job', 2_000, { cronJobId: 'cron' }))
  for (const id of ['child', 'job']) directory.announce({ change: 'created', agentId: 'a', conversationId: id })
  await advance(150)
  assert.deepEqual(reads, ['ids child,job'])
  for (let minute = 0; minute < 50; minute++) for (const id of ['child', 'job']) {
    directory.announce({ change: 'activity', conversationId: id, at: at(2_000 + minute) })
    directory.announce({ change: 'changed', agentId: 'a', conversationId: id })
    await advance(1_000)
  }
  assert.equal(reads.length, 1)
  assert.deepEqual(listed(), ['chat-0', 'chat-1'])
})

test('a turn elsewhere brings a chat from outside the loaded pages to the top', async () => {
  const { directory, server, reads, settle, advance, listed } = setup(many(80))
  directory.start()
  await settle()
  reads.length = 0
  server.set('chat-70', chat('chat-70', 5_000))
  directory.announce({ change: 'activity', conversationId: 'chat-70', at: at(5_000) })
  await advance(150)
  assert.deepEqual(reads, ['ids chat-70'])
  assert.equal(listed()[0], 'chat-70')
})

test('changes in a project reach the project, not Chats', async () => {
  const { directory, server, calls, settle, advance, listed } = setup(many(1),
    { projects: { known: { projectId: 'p1', title: 'known' } } })
  directory.start()
  await settle()
  directory.announce({ change: 'activity', conversationId: 'known', at: at(2_000) })
  assert.deepEqual(calls.projectActivity, [`p1 ${at(2_000)} known`], 'its list is loaded: no read')
  server.set('coding', chat('coding', 2_000, { projectId: 'p2' }))
  directory.announce({ change: 'created', agentId: 'a', conversationId: 'coding' })
  await advance(150)
  assert.deepEqual(calls.projectsChanged, [['p2']])
  assert.equal(directory.find('coding'), null)
  directory.announce({ change: 'deleted', agentId: 'a', conversationId: 'coding' })
  await advance(1_000)
  assert.deepEqual(calls.projectsChanged, [['p2'], ['p2']])
  assert.deepEqual(listed(), ['chat-0'])
})

test('after a reconnect the shown chats are read again; what left the pages is not deleted, what is gone is', async () => {
  const { directory, server, reads, calls, settle, listed } = setup(many(60), { needed: ['chat-55'] })
  directory.start()
  await settle()
  reads.length = 0
  server.delete('chat-2')
  // Seventy newer chats push most of the old ones out of the first page.
  for (const row of many(70)) server.set(`new-${row.id}`, { ...row, id: `new-${row.id}`, lastActivityAt: at(5_000 + Number(row.id.slice(5))) })
  directory.announce({ change: 'resync' })
  await settle(); await settle(); await settle()
  // The first page reaches back to chat-30: chat-2 should have been in it, chat-55 is needed.
  assert.deepEqual(reads, ['page first 100', 'ids chat-2,chat-55'])
  assert.deepEqual(calls.deleted, ['chat-2'])
  assert.equal(directory.find('chat-55')?.id, 'chat-55')
  assert.equal(directory.find('chat-45'), null, 'loads again with an older page')
  assert.equal(listed().length, 100)
  assert.deepEqual(calls.projectsChanged, [null])
})

test('an answer from before a deletion does not bring the conversation back', async () => {
  const { directory, server, control, settle, view, listed } = setup(many(3))
  let release!: () => void
  control.hold = new Promise((resolve) => { release = resolve })
  directory.start()
  server.delete('chat-1')
  directory.announce({ change: 'deleted', agentId: 'a', conversationId: 'chat-1' })
  release()
  await settle()
  assert.equal(view().status, 'ready')
  assert.deepEqual(listed(), ['chat-0', 'chat-2'])
})

test('a failed first page says so and can be read again; a failed background read keeps the list and is owed', async () => {
  const { directory, server, reads, control, settle, advance, view, listed } = setup(many(2))
  control.fail = true
  directory.start()
  await settle()
  assert.equal(view().status, 'failed')
  assert.equal(view().error, 'offline')
  control.fail = false
  directory.reload()
  await settle()
  assert.deepEqual(listed(), ['chat-0', 'chat-1'])
  control.fail = true
  for (const id of ['x', 'y']) server.set(id, chat(id, 2_000))
  directory.announce({ change: 'created', agentId: 'a', conversationId: 'x' })
  await advance(1_000)
  assert.deepEqual(listed(), ['chat-0', 'chat-1'])
  control.fail = false
  reads.length = 0
  directory.announce({ change: 'created', agentId: 'a', conversationId: 'y' })
  await advance(1_000)
  assert.deepEqual(reads, ['ids x,y'])
  assert.deepEqual(listed().slice(0, 2).sort(), ['x', 'y'])
})

test('a page that is closed reads nothing more', async () => {
  const { directory, reads, settle, advance } = setup(many(1))
  directory.start()
  await settle()
  directory.announce({ change: 'created', agentId: 'a', conversationId: 'z' })
  directory.stop()
  await advance(5_000)
  assert.deepEqual(reads, ['page first 50'])
})

/** The server writes the whole list out in its order, the highest place first, as the first move does. */
const writeOut = (server: Map<string, Row>, order: readonly string[]) => order.forEach((id, index) => { server.get(id)!.position = 1_000_000 - index * 1_000 })

test('the first move gives every chat of the list a place; the pages go on in that order', async () => {
  const { directory, server, reads, settle, view, listed } = setup(many(120))
  directory.start(); await settle()
  const order = [...server.keys()].filter((id) => id !== 'chat-0')
  order.splice(49, 0, 'chat-0')
  writeOut(server, order)
  directory.placeChats(new Map(order.map((id) => [id, server.get(id)!.position!])), 'chat-0')
  // At once, without a read: the row lies below the last loaded one.
  assert.equal(view().ownOrder, true)
  assert.deepEqual(listed(), order.slice(0, 50))
  await settle()
  // Then where the next page begins is asked for again, by place.
  assert.deepEqual(reads, ['page first 50', 'page first 100'])
  await directory.loadOlder()
  assert.deepEqual(listed(), order)
  assert.equal(view().reachesBackTo, null)
})

test('a move that this page made costs no read, also below the last chat of the loaded pages', async () => {
  const { directory, server, reads, calls, settle, view, listed } = setup(many(120))
  const order = [...server.keys()]
  writeOut(server, order)
  directory.start(); await settle()
  assert.equal(view().ownOrder, true)
  directory.placeChats(new Map([['chat-3', 950_500]]), 'chat-3')
  assert.deepEqual(listed(), [...order.slice(0, 3), ...order.slice(4, 50), 'chat-3'])
  assert.deepEqual(reads, ['page first 50'])
  assert.deepEqual(calls.projectsChanged, [])
})

test('a move elsewhere places the chat here; an order that began or ended elsewhere is read, and the projects are left alone', async () => {
  const { directory, server, reads, calls, settle, advance, view, listed } = setup(many(3))
  directory.start(); await settle()
  // This page missed that the list has an order.
  writeOut(server, ['chat-2', 'chat-0', 'chat-1'])
  directory.announce({ change: 'moved', list: 'chats', itemId: 'chat-2', position: 1_000_000 }); await settle()
  assert.deepEqual([listed(), reads.length], [['chat-2', 'chat-0', 'chat-1'], 2])
  directory.announce({ change: 'moved', list: 'chats', itemId: 'chat-1', position: 999_500 })
  assert.deepEqual([listed(), reads.length], [['chat-2', 'chat-1', 'chat-0'], 2])
  // One that is not loaded here is read by its ID.
  server.set('far', chat('far', 5, { position: 999_700 }))
  directory.announce({ change: 'moved', list: 'chats', itemId: 'far', position: 999_700 }); await advance(200)
  assert.deepEqual([listed(), reads.at(-1)], [['chat-2', 'far', 'chat-1', 'chat-0'], 'ids far'])
  for (const row of server.values()) delete row.position
  directory.announce({ change: 'reordered', list: 'chats' }); await settle()
  assert.deepEqual([view().ownOrder, listed()], [false, ['chat-0', 'chat-1', 'chat-2', 'far']])
  directory.announce({ change: 'moved', list: 'projects', itemId: 'p1', position: 7 })
  directory.announce({ change: 'reordered', list: 'p1' })
  assert.deepEqual(calls.projectOrder, ['projects p1 7', 'p1 all'])
  assert.deepEqual(calls.projectsChanged, [])
})

test('a move while a read is out wins over the older place in its answer', async () => {
  const { directory, server, control, settle, listed } = setup(many(3))
  writeOut(server, ['chat-0', 'chat-1', 'chat-2'])
  directory.start(); await settle()
  let answer!: () => void
  control.hold = new Promise((resolve) => { answer = resolve })
  directory.announce({ change: 'resync' }); await settle()
  directory.announce({ change: 'moved', list: 'chats', itemId: 'chat-2', position: 2_000_000 })
  directory.placeChats(new Map([['chat-1', 3_000_000]]), 'chat-1')
  answer(); await settle(); await settle()
  assert.deepEqual(listed(), ['chat-1', 'chat-2', 'chat-0'])
})

test('an older page in another order than the shown one is not put below it', async () => {
  const { directory, server, reads, settle, view, listed } = setup(many(120))
  directory.start(); await settle()
  const order = [...server.keys()].reverse()
  writeOut(server, order)
  await directory.loadOlder(); await settle()
  assert.deepEqual([view().ownOrder, listed()], [true, order.slice(0, 100)])
  assert.equal(reads.at(-1), 'page first 100')
})
