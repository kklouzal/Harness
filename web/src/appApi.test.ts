import assert from 'node:assert/strict'
import test from 'node:test'
import { AcknowledgedResponseError, ApiError, api, createRequestId } from './appApi.ts'

// One idempotency-key generator serves queued turns and channel mutations.
test('request IDs prefer randomUUID when available', () => {
  assert.equal(createRequestId({ randomUUID: () => 'preferred-id' }), 'preferred-id')
})

test('request IDs outside a secure context are cryptographically random UUID v4 values', () => {
  // Plain-HTTP LAN origins have no randomUUID; getRandomValues is available in every context.
  const insecure = { getRandomValues: (array: Uint8Array<ArrayBuffer>) => globalThis.crypto.getRandomValues(array) }
  const first = createRequestId(insecure)
  const second = createRequestId(insecure)
  assert.match(first, /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/)
  assert.notEqual(first, second)
  const fixed = createRequestId({ getRandomValues: (array: Uint8Array<ArrayBuffer>) => array.fill(0xff) })
  assert.equal(fixed, 'ffffffff-ffff-4fff-bfff-ffffffffffff')
  assert.throws(() => createRequestId(null), /Web Crypto is unavailable/)
})

test('unreadable successful JSON retains acknowledgement status without becoming a non2xx ApiError', async t => {
  t.mock.method(globalThis, 'fetch', async () => new Response('{', { status: 201 }))
  let acknowledgements = 0
  await assert.rejects(api('/fixture', { method: 'POST' }, () => { acknowledgements++ }), error => {
    assert.ok(error instanceof AcknowledgedResponseError)
    assert.equal(error instanceof ApiError, false)
    assert.equal(error.status, 201)
    assert.ok(error.cause instanceof SyntaxError)
    assert.equal(error.message, 'The server acknowledged the request, but its response could not be read.')
    return true
  })
  assert.equal(acknowledgements, 1)
})

test('an accepted request with no body resolves, and one with a body is still read', async t => {
  const fetches = [new Response(null, { status: 202 }), new Response('{"state":"deleting"}', { status: 202 }), new Response('{', { status: 202 })]
  t.mock.method(globalThis, 'fetch', async () => fetches.shift()!)
  assert.equal(await api('/fixture', { method: 'DELETE' }), undefined)
  assert.deepEqual(await api('/fixture', { method: 'DELETE' }), { state: 'deleting' })
  await assert.rejects(api('/fixture', { method: 'DELETE' }), error => error instanceof AcknowledgedResponseError && error.status === 202)
})

test('successful GET body failure describes HTTP acknowledgement without claiming a write', async t => {
  t.mock.method(globalThis, 'fetch', async () => new Response('{', { status: 200 }))
  await assert.rejects(api('/fixture'), error => error instanceof AcknowledgedResponseError && error.status === 200)
})

test('a failed body stream after successful headers preserves its original cause and received status', async t => {
  const cause = new DOMException('Fixture stream was cancelled.', 'AbortError')
  t.mock.method(globalThis, 'fetch', async () => new Response(new ReadableStream({ start(controller) { controller.error(cause) } }), { status: 201 }))
  await assert.rejects(api('/fixture'), error => error instanceof AcknowledgedResponseError && error.status === 201 && error.cause === cause)
})

test('failure before any HTTP response remains the original unknown-outcome fetch error', async t => {
  const cause = new TypeError('Controlled fetch failure.')
  t.mock.method(globalThis, 'fetch', async () => { throw cause })
  let acknowledgements = 0
  await assert.rejects(api('/fixture', { method: 'POST' }, () => { acknowledgements++ }), error => error === cause)
  assert.equal(acknowledgements, 0)
})

test('malformed rejection bodies remain ApiError with the actual non2xx status', async t => {
  t.mock.method(globalThis, 'fetch', async () => new Response('{', { status: 409, statusText: 'Conflict' }))
  let acknowledgements = 0
  await assert.rejects(api('/fixture', undefined, () => { acknowledgements++ }), error => {
    assert.ok(error instanceof ApiError)
    assert.equal(error.status, 409)
    assert.equal(error.code, null)
    assert.equal(error.message, '409 Conflict')
    return true
  })
  assert.equal(acknowledgements, 0)
})

test('204 acknowledges exactly once and reads no JSON body', async t => {
  const response = new Response(null, { status: 204 })
  t.mock.method(response, 'json', async () => { throw new Error('204 body must not be read.') })
  t.mock.method(globalThis, 'fetch', async () => response)
  let acknowledgements = 0
  assert.equal(await api('/fixture', undefined, () => { acknowledgements++ }), undefined)
  assert.equal(acknowledgements, 1)
})

test('caller acknowledgement callback failures are not mislabeled as response body failures', async t => {
  t.mock.method(globalThis, 'fetch', async () => Response.json({ id: 'fixture' }, { status: 201 }))
  const cause = new Error('Controlled bookkeeping failure.')
  await assert.rejects(api('/fixture', undefined, () => { throw cause }), error => error === cause)
})

test('successful JSON remains unmodified for operation-specific decoding', async t => {
  t.mock.method(globalThis, 'fetch', async () => Response.json({ unexpectedDto: true }, { status: 201 }))
  let acknowledgements = 0
  assert.deepEqual(await api('/fixture', undefined, () => { acknowledgements++ }), { unexpectedDto: true })
  assert.equal(acknowledgements, 1)
})

test('acknowledgement metadata preserves an authoritative Location for both invalid DTOs and unreadable bodies', async t => {
  const location = '/api/cron-jobs/10000000-0000-4000-8000-000000000001'
  const observed: unknown[] = []
  t.mock.method(globalThis, 'fetch', async () => Response.json({ invalidDto: true }, { status: 201, headers: { Location: location } }))
  assert.deepEqual(await api('/fixture', undefined, receipt => observed.push(receipt)), { invalidDto: true })
  assert.deepEqual(observed, [{ status: 201, location }])
  t.mock.method(globalThis, 'fetch', async () => new Response('{', { status: 201, headers: { Location: location } }))
  await assert.rejects(api('/fixture', undefined, receipt => observed.push(receipt)), error =>
    error instanceof AcknowledgedResponseError && error.location === location)
  assert.deepEqual(observed, [{ status: 201, location }, { status: 201, location }])
})
