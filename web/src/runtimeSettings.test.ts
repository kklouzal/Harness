import assert from 'node:assert/strict'
import test from 'node:test'
import {
  decodeRuntimeSettings,
  reservePercentage,
  tokensFromPercentage,
  validateExecTimeoutSeconds,
  validateInteractiveSessionLimit,
  validateReservedCompletionTokens,
  validateDeviceCaptureRetentionDays,
  validateSummaryTargetCharacters,
  validateTaskLedgerContinuations,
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

test('the lead is sent on a whole number of times from 0 to 20', () => {
  for (const times of [0, 3, 20]) assert.equal(validateTaskLedgerContinuations(times), null)
  for (const times of [-1, 21, 2.5, Number.NaN]) assert.match(validateTaskLedgerContinuations(times)!, /from 0 to 20/)
})

const storedSettings = { reservedCompletionTokens: 4096, foregroundExecTimeoutSeconds: 900, backgroundExecTimeoutSeconds: 3600,
  interactiveSessionLimit: 3, archiveSummaryTargetCharacters: 4096, recentSummaryTargetCharacters: 8192, revision: 7,
  taskLedgerEnabled: true, taskLedgerMaximumContinuations: 3, goalMaximumFollowUps: 50, compactionEnableThinking: true, compactionPromptCaching: true, memoryPromptCaching: false, skillLearningPromptCaching: true }

test('runtime settings decode values within the server write bounds', () => {
  assert.deepEqual(decodeRuntimeSettings({ ...storedSettings, extra: 1 }), storedSettings)
  for (const invalid of [{ interactiveSessionLimit: 9 },
    { reservedCompletionTokens: 0 }, { archiveSummaryTargetCharacters: 511 }, { revision: -1 }, { revision: 2 ** 53 },
    { memoryPromptCaching: 'true' }, { backgroundExecTimeoutSeconds: 604_801 },
    { taskLedgerEnabled: undefined }, { taskLedgerEnabled: 1 }, { taskLedgerMaximumContinuations: undefined },
    { taskLedgerMaximumContinuations: -1 }, { taskLedgerMaximumContinuations: 21 }, { taskLedgerMaximumContinuations: 2.5 },
    { goalMaximumFollowUps: undefined }, { goalMaximumFollowUps: 0 }, { goalMaximumFollowUps: 501 }, { goalMaximumFollowUps: 1.5 }])
    assert.throws(() => decodeRuntimeSettings({ ...storedSettings, ...invalid }), /Runtime settings returned an invalid response/, JSON.stringify(invalid))
})

test('device capture retention is read when the server reports it and validated as 1 to 365 whole days', () => {
  assert.equal(decodeRuntimeSettings({ ...storedSettings, deviceCaptureRetentionDays: 30 }).deviceCaptureRetentionDays, 30)
  // A server from before the setting sends none; the form then shows no field and a save omits it.
  assert.equal('deviceCaptureRetentionDays' in decodeRuntimeSettings(storedSettings), false)
  for (const invalid of [0, 366, 1.5, '7', null])
    assert.throws(() => decodeRuntimeSettings({ ...storedSettings, deviceCaptureRetentionDays: invalid }), /invalid response/, String(invalid))
  assert.equal(validateDeviceCaptureRetentionDays(1), null)
  assert.equal(validateDeviceCaptureRetentionDays(365), null)
  for (const invalid of [0, 366, 2.5, Number.NaN]) assert.match(validateDeviceCaptureRetentionDays(invalid)!, /1 to 365/)
})
