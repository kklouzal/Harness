import assert from 'node:assert/strict'
import test from 'node:test'
import { isMaintenanceFailures } from './maintenanceFailures.ts'

const failure = { executionScopeId: 'scope-a', kind: 'conversation', state: 'failed', phase: 'measurement',
  providerId: 'provider-a', providerName: 'TensorFold', providerModel: 'model',
  diagnostic: 'Native prompt measurement was rejected; context was retained.', failureCount: 18,
  firstFailedAt: '2026-10-06T01:00:00.000001Z', lastFailedAt: '2026-10-06T01:00:00.000002Z', resolvedAt: null }

test('bounded failed and resolved diagnostics preserve precise timestamps and unknown provider', () => {
  assert.equal(isMaintenanceFailures([]), true)
  assert.equal(isMaintenanceFailures([failure]), true)
  assert.equal(isMaintenanceFailures([{ ...failure, kind: 'toolPair', providerId: null, providerName: null, providerModel: null }]), true)
  assert.equal(isMaintenanceFailures([{ ...failure, state: 'resolved', resolvedAt: '2026-10-06T01:00:00.000003Z' }]), true)
})

test('malformed, duplicate and impossible lifecycle diagnostics are rejected', () => {
  for (const invalid of [[failure, failure], [failure, { ...failure, kind: 'toolPair' }, { ...failure, kind: 'other' }],
    [{ ...failure, failureCount: 0 }], [{ ...failure, resolvedAt: failure.lastFailedAt }],
    [{ ...failure, state: 'resolved' }], [{ ...failure, state: 'resolved', resolvedAt: failure.firstFailedAt }],
    [{ ...failure, lastFailedAt: '2026-10-06T01:00:00.000000Z' }],
    [{ ...failure, diagnostic: 'x'.repeat(2049) }], [{ ...failure, phase: 'unknown' }]])
    assert.equal(isMaintenanceFailures(invalid), false)
})
