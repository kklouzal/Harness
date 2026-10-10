import assert from 'node:assert/strict'
import test from 'node:test'
import { createRequestId } from './appApi.ts'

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
