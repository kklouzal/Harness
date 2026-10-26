import assert from 'node:assert/strict'
import test from 'node:test'
import { ApiError } from './appApi.ts'
import { SETTLING_RETRIES, SETTLING_RETRY_DELAY_MS, isSettlingRefusal, retryWhileSettling } from './settlingRetry.ts'

const settling = () => new ApiError('Cannot rewind while the last turn is still settling; retry in a moment.', 409, 'turn_settling')

test('the default retry is bounded: five more attempts, half a second apart', () => {
  assert.equal(SETTLING_RETRIES, 5)
  assert.equal(SETTLING_RETRY_DELAY_MS, 500)
  assert.equal(isSettlingRefusal(settling()), true)
  assert.equal(isSettlingRefusal(new ApiError('busy', 409, 'conversation_busy')), false)
  assert.equal(isSettlingRefusal(new ApiError('settling', 503, 'turn_settling')), false)
  assert.equal(isSettlingRefusal(new Error('turn_settling')), false)
})

test('a settling refusal is retried until the request is accepted', async () => {
  let sent = 0
  const result = await retryWhileSettling(async () => {
    sent++
    if (sent < 3) throw settling()
    return 'rewound'
  }, new AbortController().signal, 5, 1)
  assert.equal(result, 'rewound')
  assert.equal(sent, 3)
})

test('the last settling refusal is shown after the bounded retries', async () => {
  let sent = 0
  await assert.rejects(retryWhileSettling(async () => { sent++; throw settling() }, new AbortController().signal, 5, 1),
    (failure: unknown) => failure instanceof ApiError && failure.code === 'turn_settling')
  assert.equal(sent, 6)
})

test('other failures are not retried', async () => {
  let sent = 0
  await assert.rejects(retryWhileSettling(async () => { sent++; throw new ApiError('no rewind', 409) },
    new AbortController().signal, 5, 1), /no rewind/)
  assert.equal(sent, 1)
})

test('aborting stops the retries during the wait without sending again', async () => {
  const controller = new AbortController()
  let sent = 0
  const pending = retryWhileSettling(async () => { sent++; throw settling() }, controller.signal, 5, 60_000)
  await new Promise((resolve) => setTimeout(resolve, 5))
  controller.abort()
  await assert.rejects(pending, (failure: unknown) => failure instanceof ApiError && failure.code === 'turn_settling')
  assert.equal(sent, 1)
  let late = 0
  await assert.rejects(retryWhileSettling(async () => { late++; throw settling() }, controller.signal, 5, 1))
  assert.equal(late, 1)
})
