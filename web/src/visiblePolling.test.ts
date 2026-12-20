import assert from 'node:assert/strict'
import test from 'node:test'
import { pollWhileVisible, statusPollDelay, type PollingEnvironment } from './visiblePolling.ts'

function fakeEnvironment(hidden = false) {
  const timers = new Map<number, { callback: () => void; milliseconds: number }>()
  const target = new EventTarget()
  let next = 0
  const document = {
    hidden,
    addEventListener: target.addEventListener.bind(target),
    removeEventListener: target.removeEventListener.bind(target),
  }
  const environment: PollingEnvironment = {
    document: document as unknown as PollingEnvironment['document'],
    setTimeout: (callback, milliseconds) => { timers.set(++next, { callback, milliseconds }); return next },
    clearTimeout: (handle) => { timers.delete(handle) },
  }
  return {
    environment, timers,
    setHidden(value: boolean) { document.hidden = value; target.dispatchEvent(new Event('visibilitychange')) },
    fire() {
      const [handle, timer] = [...timers][0]!
      timers.delete(handle)
      timer.callback()
    },
  }
}
const settle = () => new Promise<void>((resolve) => setImmediate(resolve))

test('refreshes at once, then after each settled refresh with the delay chosen at that time', async () => {
  const fake = fakeEnvironment()
  const controller = new AbortController()
  let refreshes = 0, delay = 5_000
  pollWhileVisible(async () => { refreshes++ }, () => delay, controller.signal, fake.environment)
  await settle()
  assert.equal(refreshes, 1)
  assert.deepEqual([...fake.timers.values()].map((timer) => timer.milliseconds), [5_000])
  delay = 30_000
  fake.fire()
  await settle()
  assert.equal(refreshes, 2)
  assert.deepEqual([...fake.timers.values()].map((timer) => timer.milliseconds), [30_000])
  controller.abort()
  assert.equal(fake.timers.size, 0)
})

test('hidden documents schedule nothing and refresh once when shown again', async () => {
  const fake = fakeEnvironment()
  const controller = new AbortController()
  let refreshes = 0
  pollWhileVisible(async () => { refreshes++ }, () => 5_000, controller.signal, fake.environment)
  await settle()
  fake.setHidden(true)
  assert.equal(fake.timers.size, 0)
  fake.setHidden(true)
  await settle()
  assert.equal(refreshes, 1)
  fake.setHidden(false)
  await settle()
  assert.equal(refreshes, 2)
  assert.equal(fake.timers.size, 1)
  controller.abort()
  fake.setHidden(false)
  await settle()
  assert.equal(refreshes, 2)
})

test('a view mounted while hidden waits for visibility, and refreshes never overlap', async () => {
  const fake = fakeEnvironment(true)
  const controller = new AbortController()
  let refreshes = 0, release = () => {}
  pollWhileVisible(() => { refreshes++; return new Promise<void>((resolve) => { release = resolve }) }, () => 5_000, controller.signal, fake.environment)
  await settle()
  assert.equal(refreshes, 0)
  fake.setHidden(false)
  fake.setHidden(true)
  fake.setHidden(false)
  await settle()
  assert.equal(refreshes, 1)
  assert.equal(fake.timers.size, 0)
  release()
  await settle()
  assert.equal(fake.timers.size, 1)
  controller.abort()
})

test('status delay is fast while active and otherwise waits for the next due time within bounds', () => {
  const now = 1_000_000
  assert.equal(statusPollDelay({ active: true, nextDueAt: now + 3_600_000, now, activeMs: 10_000, idleMs: 60_000 }), 10_000)
  assert.equal(statusPollDelay({ active: false, now, activeMs: 10_000, idleMs: 60_000 }), 60_000)
  assert.equal(statusPollDelay({ active: false, nextDueAt: now + 20_000, now, activeMs: 10_000, idleMs: 60_000 }), 21_000)
  assert.equal(statusPollDelay({ active: false, nextDueAt: now - 5_000, now, activeMs: 10_000, idleMs: 60_000 }), 10_000)
  assert.equal(statusPollDelay({ active: false, nextDueAt: now + 3_600_000, now, activeMs: 10_000, idleMs: 60_000 }), 60_000)
  assert.equal(statusPollDelay({ active: false, nextDueAt: Number.NaN, now, activeMs: 10_000, idleMs: 60_000 }), 60_000)
})

test('reschedule rearms the waiting timer with the delay wanted now, and does nothing while hidden, reading or stopped', async () => {
  const fake = fakeEnvironment()
  const controller = new AbortController()
  let refreshes = 0, delay = 60_000
  const poll = pollWhileVisible(async () => { refreshes++ }, () => delay, controller.signal, fake.environment)
  await settle()
  assert.deepEqual([...fake.timers.values()].map((timer) => timer.milliseconds), [60_000])
  // The caller's own action made the next read urgent: the idle timer is replaced, with no extra read.
  delay = 10_000
  poll.reschedule()
  assert.deepEqual([...fake.timers.values()].map((timer) => timer.milliseconds), [10_000])
  assert.equal(refreshes, 1)
  fake.fire()
  await settle()
  assert.equal(refreshes, 2)
  controller.abort()
  poll.reschedule()
  assert.equal(fake.timers.size, 0)
})

test('Retry reads immediately once, replaces the timer and respects in-flight, hidden and stopped polls', async () => {
  const fake = fakeEnvironment()
  const controller = new AbortController()
  let reads = 0
  let release!: () => void
  const poll = pollWhileVisible(async () => {
    if (++reads === 2) await new Promise<void>(resolve => { release = resolve })
  }, () => 5000, controller.signal, fake.environment)
  await settle()
  const retry = poll.refreshNow()
  await poll.refreshNow()
  assert.equal(reads, 2)
  assert.equal(fake.timers.size, 0)
  release()
  await retry
  assert.equal(fake.timers.size, 1)
  fake.setHidden(true)
  await poll.refreshNow()
  assert.equal(reads, 2)
  fake.setHidden(false)
  await settle()
  assert.equal(reads, 3)
  controller.abort()
  await poll.refreshNow()
  assert.equal(reads, 3)
  assert.equal(fake.timers.size, 0)
})
