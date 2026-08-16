import assert from 'node:assert/strict'
import test from 'node:test'
import { reservePercentage, tokensFromPercentage, validateReservedCompletionTokens } from './runtimeSettings.ts'

test('reserve conversion follows live provider context', () => {
  assert.equal(reservePercentage(4096, 131072), 3.125)
  assert.equal(tokensFromPercentage(3.125, 131072), 4096)
  assert.equal(reservePercentage(4096, null), null)
})

test('reserve validation rejects server bounds and impossible live values', () => {
  assert.match(validateReservedCompletionTokens(0, 100)!, /whole-token/)
  assert.match(validateReservedCompletionTokens(100, 100)!, /less than/)
  assert.match(validateReservedCompletionTokens(131073, null)!, /whole-token/)
  assert.equal(validateReservedCompletionTokens(99, 100), null)
})
