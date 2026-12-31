import assert from 'node:assert/strict'
import test, { afterEach } from 'node:test'
import { EarlyReads, onMousePress } from './earlyReads.ts'
import type { SessionBinding } from './sessionTransport.ts'

const sessions: AbortController[] = []
afterEach(() => { for (const session of sessions.splice(0)) session.abort() })

function fixture() {
  const session = (userId: string) => {
    const abort = new AbortController()
    sessions.push(abort)
    return { abort, binding: { sessionContext: `context-${userId}`, userId, signal: abort.signal } as SessionBinding }
  }
  let current: SessionBinding | null = null
  const sent: { path: string; userId: string; init: RequestInit | undefined; answer: (value: unknown) => void; fail: (reason: Error) => void }[] = []
  const reads = new EarlyReads({ current: () => current }, (path, init, binding) => new Promise((answer, fail) => {
    sent.push({ path, userId: binding.userId, init, answer, fail })
  }))
  return { reads, sent, session, bind: (binding: SessionBinding | null) => { current = binding } }
}

test('a read begun early is sent once, and the view that asks takes its answer', async () => {
  const { reads, sent, session, bind } = fixture()
  bind(session('alice').binding)
  reads.begin('/a')
  reads.begin('/a')
  assert.equal(sent.length, 1)
  const taken = reads.read('/a')
  sent[0]!.answer('early')
  assert.equal(await taken, 'early')
  // It was that view's only: the next one asks anew, for what the server holds then.
  const next = reads.read('/a', { method: 'GET' })
  assert.equal(sent.length, 2)
  assert.deepEqual(sent[1]!.init, { method: 'GET' })
  sent[1]!.answer('later')
  assert.equal(await next, 'later')
})

test('an early read that failed is asked again by the view, which reports its own result', async () => {
  const { reads, sent, session, bind } = fixture()
  bind(session('alice').binding)
  reads.begin('/a')
  const taken = reads.read('/a')
  sent[0]!.fail(new Error('refused'))
  await new Promise((resolve) => setImmediate(resolve))
  assert.equal(sent.length, 2)
  sent[1]!.fail(new Error('still refused'))
  await assert.rejects(taken, /still refused/)
})

test('a read belongs to the session that began it', async () => {
  const { reads, sent, session, bind } = fixture()
  assert.equal(reads.begin('/a'), null, 'nobody is signed in')
  const alice = session('alice')
  bind(alice.binding)
  reads.begin('/a')
  alice.abort.abort()
  bind(session('bob').binding)
  const taken = reads.read('/a')
  assert.deepEqual(sent.map((request) => request.userId), ['alice', 'bob'])
  sent[0]!.answer('of alice')
  sent[1]!.answer('of bob')
  assert.equal(await taken, 'of bob')

  // The session changes while the answer is on its way: it is not used either.
  const { reads: other, sent: requests, bind: rebind } = fixture()
  rebind(session('alice').binding)
  other.begin('/a')
  const late = other.read('/a')
  rebind(session('bob').binding)
  requests[0]!.answer('of alice')
  await new Promise((resolve) => setImmediate(resolve))
  requests[1]!.answer('of bob')
  assert.equal(await late, 'of bob')
})

test('a view that was left does not get the answer it no longer waits for', async () => {
  const { reads, sent, session, bind } = fixture()
  bind(session('alice').binding)
  reads.begin('/a')
  const left = new AbortController()
  const taken = reads.read('/a', { signal: left.signal })
  left.abort()
  sent[0]!.answer('early')
  await assert.rejects(taken, { name: 'AbortError' })
})

test('an answer that nobody takes is not kept', async (context) => {
  context.mock.timers.enable({ apis: ['setTimeout'] })
  const { reads, sent, session, bind } = fixture()
  bind(session('alice').binding)
  reads.begin('/a')
  sent[0]!.answer('old')
  context.mock.timers.tick(30_000)
  void reads.read('/a')
  assert.equal(sent.length, 2)
  // A press opens nothing when it ends elsewhere: its answer is let go of much sooner.
  reads.begin('/b', 2_000)
  sent[2]!.answer('old')
  context.mock.timers.tick(2_000)
  void reads.read('/b')
  assert.equal(sent.length, 4)
})

test('only the press of a mouse’s main button counts: a touch may be the start of a scroll', () => {
  let presses = 0
  const press = onMousePress(() => { presses += 1 })
  press({ pointerType: 'touch', button: 0 })
  press({ pointerType: 'mouse', button: 2 })
  assert.equal(presses, 0)
  press({ pointerType: 'mouse', button: 0 })
  assert.equal(presses, 1)
})
