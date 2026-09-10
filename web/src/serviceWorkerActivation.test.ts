import assert from 'node:assert/strict'
import test from 'node:test'
import { waitForActiveWorker } from './notifications.ts'

class Worker extends EventTarget {
  state: ServiceWorkerState = 'installing'
  change(state: ServiceWorkerState) { this.state = state; this.dispatchEvent(new Event('statechange')) }
}
class Registration extends EventTarget {
  active: Worker | null = null
  waiting: Worker | null = null
  installing: Worker | null = new Worker()
  view() { return this as unknown as ServiceWorkerRegistration }
}

test('new worker registration waits until that registration has an active worker', async () => {
  const registration = new Registration()
  let settled = false
  const promise = waitForActiveWorker(registration.view()).then(() => { settled = true })
  await Promise.resolve()
  assert.equal(settled, false)
  const worker = registration.installing!
  worker.change('installed')
  assert.equal(settled, false)
  registration.active = worker
  registration.installing = null
  worker.change('activating')
  await promise
  assert.equal(settled, true)
})

test('an existing active worker avoids waiting for its replacement', async () => {
  const registration = new Registration()
  registration.active = new Worker(); registration.active.state = 'activated'
  await waitForActiveWorker(registration.view())
  assert.equal(registration.installing!.state, 'installing')
})

test('failed activation rejects and cleans event listeners', async () => {
  const registration = new Registration()
  const removed: string[] = []
  const remove = registration.removeEventListener.bind(registration)
  registration.removeEventListener = (...args) => { removed.push(args[0]); remove(...args) }
  const promise = waitForActiveWorker(registration.view())
  registration.installing!.change('redundant')
  await assert.rejects(promise, /failed to activate/)
  assert.deepEqual(removed, ['updatefound'])
})

test('activation wait is bounded even when the registration never advances', async () => {
  await assert.rejects(waitForActiveWorker(new Registration().view(), 1), /did not become active/)
})

test('an updatefound event can supply the worker that becomes active', async () => {
  const registration = new Registration(); registration.installing = null
  const promise = waitForActiveWorker(registration.view())
  registration.installing = new Worker(); registration.dispatchEvent(new Event('updatefound'))
  registration.active = registration.installing; registration.installing = null
  registration.active.change('activated')
  await promise
})
