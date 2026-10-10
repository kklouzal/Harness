import assert from 'node:assert/strict'
import test from 'node:test'
import { maintenanceFailureLabel } from './wikiMaintenanceLabels.ts'

test('stored maintenance and curation categories are worded', () => {
  assert.equal(maintenanceFailureLabel('context_unavailable'), 'provider could not measure or admit the context')
  assert.equal(maintenanceFailureLabel('provider_timeout'), 'provider timed out')
  assert.equal(maintenanceFailureLabel('invalid_provider_response'), 'provider returned an invalid response')
})

test('unknown categories stay visible and inherited object keys are not labels', () => {
  assert.equal(maintenanceFailureLabel('future_category'), 'future category')
  assert.equal(maintenanceFailureLabel('constructor'), 'constructor')
  assert.equal(maintenanceFailureLabel('toString'), 'toString')
})
