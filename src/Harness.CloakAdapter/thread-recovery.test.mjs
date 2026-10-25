import test from 'node:test'
import assert from 'node:assert/strict'
import { Client, Op } from '@cloak-software/bot-sdk'
import { readFile } from 'node:fs/promises'
import { createThreadRecoveryRuntime } from './thread-recovery.mjs'

const activity = (threadId = 'thread', milliseconds = 1_000) => ({ serverId: 'server', parentChannelId: 'parent',
  threadId, lastActiveAt: new Date(milliseconds) })
const gate = () => { let resolve; const promise = new Promise(done => { resolve = done }); return { promise, resolve } }
const message = (messageId, milliseconds = 1_000) => ({ messageId, createdAt: new Date(milliseconds) })

function fixture(options = {}) {
  const calls = [], messages = [], errors = []
  const runtime = createThreadRecoveryRuntime({ now: () => 1_000, allowed: () => true,
    fetchMessages: async (...args) => { calls.push(args); return [] },
    ingest: (...args) => messages.push(args), emitError: error => errors.push(error), ...options })
  runtime.initialReady()
  return { runtime, calls, messages, errors }
}

test('metadata storm retains one active read and one same-timestamp retry without per-event SDK work', async () => {
  const held = gate(), calls = [], received = []
  let active = 0, maximumActive = 0
  const { runtime, errors } = fixture({ fetchMessages: async (...args) => {
    calls.push(args); maximumActive = Math.max(maximumActive, ++active)
    if (calls.length === 1) await held.promise
    active--
    return [message('one')]
  }, ingest: item => received.push(item) })
  assert.equal(runtime.observe(activity()), true)
  for (let i = 0; i < 50_000; i++) assert.equal(runtime.observe(activity()), true)
  assert.equal(calls.length, 1)
  held.resolve()
  await runtime.settled()
  assert.equal(calls.length, 2)
  assert.equal(maximumActive, 1)
  assert.deepEqual(received.map(item => [item.messageId, item.threadId, item.threadParentId]),
    [['one', 'thread', 'parent'], ['one', 'thread', 'parent']])
  assert.equal(calls[0][2].signal instanceof AbortSignal, true)
  assert.deepEqual(errors, [])
  runtime.stop()
})

test('distinct timestamps and routes remain FIFO with bounded explicit overflow and fair active retry', async () => {
  const held = gate(), calls = [], received = []
  const { runtime, errors } = fixture({ maximumPending: 3, fetchMessages: async (_scope, _parent, options) => {
    calls.push([options.threadId, options.around.getTime()])
    if (calls.length === 1) await held.promise
    return [message(`${options.threadId}:${options.around.getTime()}`, options.around.getTime())]
  }, ingest: item => received.push(item.messageId) })
  runtime.observe(activity('one', 1_000))
  runtime.observe(activity('one', 1_001))
  runtime.observe(activity('two', 1_000))
  runtime.observe(activity('one', 1_000))
  for (let i = 0; i < 5_000; i++) assert.equal(runtime.observe(activity('overflow')), false)
  assert.equal(errors.length, 1)
  assert.match(errors[0], /bounded admission limit.*may have been missed/)
  held.resolve()
  await runtime.settled()
  assert.deepEqual(calls, [['one', 1_000], ['one', 1_001], ['two', 1_000], ['one', 1_000]])
  assert.deepEqual(received, ['one:1000', 'one:1001', 'two:1000', 'one:1000'])
  assert.equal(runtime.observe(activity('recovered-capacity')), true)
  await runtime.settled()
  runtime.stop()
})

test('configuration retirement aborts but retains actual old read until completion and fences publication', async () => {
  const held = gate(), calls = [], received = []
  const { runtime } = fixture({ fetchMessages: async (...args) => {
    calls.push(args)
    if (calls.length === 1) await held.promise
    return [message('result')]
  }, ingest: item => received.push(item) })
  runtime.observe(activity('old'))
  runtime.configurationChanged()
  assert.equal(calls[0][2].signal.aborted, true)
  runtime.observe(activity('new'))
  assert.equal(calls.length, 1)
  let joined = false
  const completion = runtime.settled().then(() => { joined = true })
  await Promise.resolve()
  assert.equal(joined, false)
  held.resolve()
  await completion
  assert.equal(calls.length, 2)
  assert.deepEqual(received.map(item => item.threadId), ['new'])
  runtime.stop()
})

test('disconnect/reconnect excludes old generations and leaves canceled I/O owned through stop', async () => {
  const held = gate(), calls = [], received = []
  const { runtime } = fixture({ fetchMessages: async (...args) => { calls.push(args); await held.promise; return [message('old')] },
    ingest: item => received.push(item) })
  runtime.observe(activity())
  runtime.observe(activity('queued'))
  runtime.disconnected()
  assert.equal(runtime.observe(activity('offline')), false)
  runtime.reconnected()
  runtime.observe(activity('new'))
  runtime.stop()
  let settled = false
  const completion = runtime.settled().then(() => { settled = true })
  await Promise.resolve()
  assert.equal(settled, false)
  assert.equal(calls[0][2].signal.aborted, true)
  held.resolve()
  await completion
  assert.equal(calls.length, 1)
  assert.deepEqual(received, [])
  assert.equal(runtime.observe(activity()), false)
})

test('a shared250ms wake coalesces system-message delays and is canceled when stopped', async () => {
  let clock = 1_000, sequence = 0
  const timers = new Map(), calls = []
  const { runtime } = fixture({ now: () => clock,
    setTimer: (callback, delay) => { const id = ++sequence; timers.set(id, { callback, delay }); return id },
    clearTimer: id => timers.delete(id), fetchMessages: async (...args) => { calls.push(args); return [] } })
  for (let i = 0; i < 10_000; i++) runtime.observe(activity(), 250)
  assert.equal(timers.size, 1)
  assert.equal(calls.length, 0)
  clock = 1_250
  const timer = [...timers.values()][0]
  timers.clear(); timer.callback()
  await runtime.settled()
  assert.equal(calls.length, 1)
  runtime.observe(activity('later'), 250)
  assert.equal(timers.size, 1)
  runtime.stop()
  await runtime.settled()
  assert.equal(timers.size, 0)
  assert.equal(calls.length, 1)
})

test('freshness and current authority prevent stale or unbound I/O and disclose queued expiry', async () => {
  let clock = 1_000, permitted = true
  const held = gate(), calls = [], received = []
  const { runtime, errors } = fixture({ now: () => clock, allowed: () => permitted,
    fetchMessages: async (...args) => { calls.push(args); await held.promise; return [message('expired')] },
    ingest: item => received.push(item) })
  assert.equal(runtime.observe(activity('stale', -60_000)), false)
  permitted = false
  assert.equal(runtime.observe(activity('unbound')), false)
  permitted = true
  runtime.observe(activity('held'))
  runtime.observe(activity('queued'))
  clock = 62_000
  held.resolve()
  await runtime.settled()
  assert.equal(calls.length, 1)
  assert.deepEqual(received, [])
  assert.equal(errors.length, 1)
  assert.match(errors[0], /expired.*may have been missed/)
  runtime.stop()
})

test('post-read route revocation discards results without accepting recovered messages', async () => {
  let permitted = true
  const held = gate(), received = []
  const { runtime } = fixture({ allowed: () => permitted,
    fetchMessages: async () => { await held.promise; return [message('revoked')] },
    ingest: item => received.push(item) })
  runtime.observe(activity())
  permitted = false
  held.resolve()
  await runtime.settled()
  assert.deepEqual(received, [])
  runtime.stop()
})

test('failed and malformed history reads report errors and release admission for subsequent work', async () => {
  let attempt = 0
  const { runtime, errors } = fixture({ maximumPending: 1, fetchMessages: async () => {
    if (++attempt === 1) throw new Error('history unavailable')
    return attempt === 2 ? Array(11).fill(message('bad')) : []
  } })
  runtime.observe(activity('failure'))
  await runtime.settled()
  runtime.observe(activity('malformed'))
  await runtime.settled()
  runtime.observe(activity('success'))
  await runtime.settled()
  assert.equal(attempt, 3)
  assert.deepEqual(errors.map(error => error.message), ['history unavailable', 'Cloak returned invalid thread recovery history.'])
  runtime.stop()
})

test('activity and timestamps are copied at admission, with malformed boundaries rejected before reads', async () => {
  const held = gate(), calls = []
  const { runtime } = fixture({ fetchMessages: async (...args) => { calls.push(args); await held.promise; return [] } })
  const queued = activity('retained', 1_001)
  runtime.observe(activity())
  runtime.observe(queued)
  queued.threadId = 'mutated'; queued.lastActiveAt.setTime(5_000)
  for (const invalid of [null, {}, activity('', 1_000), activity('bad\0'), activity('bad', NaN)])
    assert.equal(runtime.observe(invalid), false)
  assert.equal(runtime.observe(activity(), 251), false)
  held.resolve()
  await runtime.settled()
  assert.equal(calls[1][2].threadId, 'retained')
  assert.equal(calls[1][2].around.getTime(), 1_001)
  runtime.stop()
})

test('pinned SDK event/serialized-history integration keeps a roster refresh ahead of storm retries', async () => {
  assert.equal(JSON.parse(await readFile(new URL('./node_modules/@cloak-software/bot-sdk/package.json', import.meta.url))).version, '0.6.1')
  const held = gate(), entered = gate(), sequence = [], errors = []
  let historyReads = 0, selectedThread = null, rosterPending = false, isClosed = false
  const sdk = new Client({ token: 'fixture.payload.signature', internals: {
    transportFactory: () => ({
      connect: async () => {}, send: async () => {}, get isClosed() { return isClosed },
      close: async () => { isClosed = true },
      waitFor: () => { rosterPending = true; return { promise: Promise.resolve([]), cancel: () => {} } },
      request: async (frame, opcode) => {
        if (opcode === Op.UPDATE_CURRENT_SERVER) {
          if (rosterPending) { sequence.push('roster'); rosterPending = false }
          return 1
        }
        if (opcode === Op.UPDATE_CURRENT_TEXT_CHANNEL) return 1
        if (opcode === Op.ENTER_THREAD) { selectedThread = frame[3]; return [1, selectedThread] }
        assert.equal(opcode, Op.REQUEST_MORE_MESSAGES_FROM_CHANNEL)
        sequence.push('history')
        if (++historyReads === 1) { entered.resolve(); await held.promise }
        return [[-1], selectedThread]
      },
    }),
    keyManagerFactory: () => ({ flush: async () => {} }),
  } })
  sdk.on('error', error => errors.push(error))
  const { runtime } = fixture({ fetchMessages: (...args) => sdk.fetchMessages(...args), emitError: error => errors.push(error) })
  const observe = thread => runtime.observe(thread)
  sdk.on('threadUpdate', observe)
  try {
    sdk.emit('threadUpdate', activity())
    await entered.promise
    for (let index = 0; index < 50_000; index++) sdk.emit('threadUpdate', activity())
    assert.equal(historyReads, 1)
    const roster = sdk.refreshVoiceRoster('server')
    held.resolve()
    await Promise.all([roster, runtime.settled()])
    assert.deepEqual(sequence, ['history', 'roster', 'history'])
    assert.deepEqual(errors, [])
  } finally {
    held.resolve()
    runtime.stop()
    await runtime.settled()
    sdk.off('threadUpdate', observe)
    await sdk.destroy()
  }
})
