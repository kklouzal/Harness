import assert from 'node:assert/strict'
import test from 'node:test'
import { messageUsageLabel } from './messageUsage.ts'

const runs = [{ id: 'run-a', promptTokens: 3459, completionTokens: 1115 }]

test('maps provider prompt usage to the triggering user message with the semantic UI wording', () => {
  assert.equal(messageUsageLabel({ role: 'user', runId: 'run-a' }, runs), '3,459 TOKENS IN')
})

test('maps provider completion usage to the assistant message with the semantic UI wording', () => {
  assert.equal(messageUsageLabel({ role: 'assistant', runId: 'run-a' }, runs), '1,115 TOKENS OUT')
})

test('omits unknown, unlinked, and stale usage', () => {
  assert.equal(messageUsageLabel({ role: 'user', runId: null }, runs), null)
  assert.equal(messageUsageLabel({ role: 'user', runId: 'missing' }, runs), null)
  assert.equal(messageUsageLabel({ role: 'user', runId: 'run-a' }, [{ ...runs[0], promptTokens: null }]), null)
  assert.equal(messageUsageLabel({ role: 'assistant', runId: 'run-a' }, [{ ...runs[0], completionTokens: null }]), null)
})
