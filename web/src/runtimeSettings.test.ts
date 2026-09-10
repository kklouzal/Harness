import assert from 'node:assert/strict'
import test from 'node:test'
import {
  reservePercentage,
  tokensFromPercentage,
  validateExecTimeoutSeconds,
  validateInteractiveSessionLimit,
  validateReservedCompletionTokens,
  validateGoalLedgerMaxTokens,
  validateSummaryTargetCharacters,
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

test('interactive terminal limit uses the server bounds', () => {
  assert.match(validateInteractiveSessionLimit(0)!, /from 1 to 8/)
  assert.equal(validateInteractiveSessionLimit(3), null)
  assert.equal(validateInteractiveSessionLimit(8), null)
  assert.match(validateInteractiveSessionLimit(9)!, /from 1 to 8/)
})

test('reserve validation rejects server bounds and impossible live values', () => {
  assert.match(validateReservedCompletionTokens(0, 100)!, /whole-token/)
  assert.match(validateReservedCompletionTokens(100, 100)!, /less than/)
  assert.match(validateReservedCompletionTokens(131073, null)!, /whole-token/)
  assert.equal(validateReservedCompletionTokens(99, 100), null)
})

test('summary character targets use the durable server bounds', () => {
  assert.match(validateSummaryTargetCharacters(511, 'archive')!, /512/)
  assert.equal(validateSummaryTargetCharacters(4_096, 'archive'), null)
  assert.equal(validateSummaryTargetCharacters(8_192, 'recent'), null)
  assert.match(validateSummaryTargetCharacters(32_769, 'recent')!, /32,768/)
})

test('goal ledger token budget accepts only bounded whole tokens', () => {
  for (const value of [1, 16384, 131072]) assert.equal(validateGoalLedgerMaxTokens(value), null)
  for (const value of [0, -1, 131073, 1.5, Number.NaN, Number.POSITIVE_INFINITY]) {
    assert.match(validateGoalLedgerMaxTokens(value)!, /whole number/)
  }
})
