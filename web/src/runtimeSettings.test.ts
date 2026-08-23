import assert from 'node:assert/strict'
import test from 'node:test'
import {
  reservePercentage,
  tokensFromPercentage,
  validateExecTimeoutSeconds,
  validateReservedCompletionTokens,
} from './runtimeSettings.ts'

test('reserve conversion follows live provider context', () => {
  assert.equal(reservePercentage(4096, 131072), 3.125)
  assert.equal(tokensFromPercentage(3.125, 131072), 4096)
  assert.equal(reservePercentage(4096, null), null)
})

test('exec timeout validation uses distinct safe bounds', () => {
  assert.match(validateExecTimeoutSeconds(0, 'foreground')!, /whole seconds/)
  assert.equal(validateExecTimeoutSeconds(86_400, 'foreground'), null)
  assert.match(validateExecTimeoutSeconds(86_401, 'foreground')!, /86,400/)
  assert.equal(validateExecTimeoutSeconds(604_800, 'background'), null)
  assert.match(validateExecTimeoutSeconds(604_801, 'background')!, /604,800/)
})

test('reserve validation rejects server bounds and impossible live values', () => {
  assert.match(validateReservedCompletionTokens(0, 100)!, /whole-token/)
  assert.match(validateReservedCompletionTokens(100, 100)!, /less than/)
  assert.match(validateReservedCompletionTokens(131073, null)!, /whole-token/)
  assert.equal(validateReservedCompletionTokens(99, 100), null)
})
