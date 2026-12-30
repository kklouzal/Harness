import assert from 'node:assert/strict'
import test from 'node:test'
import { messageUsageLabel } from './messageUsage.ts'

const runs = [{ id: 'run-a', promptTokens: 3459, completionTokens: 1115 }]

test('maps provider prompt usage to the triggering user message with the semantic UI wording', () => {
  assert.equal(messageUsageLabel({ role: 'user', runId: 'run-a' }, runs), '3,459 TOKENS IN')
  // Only once per turn: not again on what reached the agent while it worked.
  assert.equal(messageUsageLabel({ role: 'user', runId: 'run-a', delivered: { origin: 'user_steering', offset: 5 } }, runs), null)
})

test('maps provider completion usage to the assistant message with the semantic UI wording', () => {
  assert.equal(messageUsageLabel({ role: 'assistant', runId: 'run-a', completionTokens: 215 }, runs), '215 TOKENS OUT')
})

test('omits unknown, unlinked, and stale usage', () => {
  assert.equal(messageUsageLabel({ role: 'user', runId: null }, runs), null)
  assert.equal(messageUsageLabel({ role: 'user', runId: 'missing' }, runs), null)
  assert.equal(messageUsageLabel({ role: 'user', runId: 'run-a' }, [{ ...runs[0], promptTokens: null }]), null)
  assert.equal(messageUsageLabel({ role: 'assistant', runId: 'run-a' }, [{ ...runs[0], completionTokens: null }]), null)
})

test('assistant interval usage stays fixed as cumulative run usage grows', () => {
  const message = { role: 'assistant' as const, runId: 'run-a', completionTokens: 215 }
  assert.equal(messageUsageLabel(message, runs), '215 TOKENS OUT')
  assert.equal(messageUsageLabel(message, [{ ...runs[0], completionTokens: 2000 }]), '215 TOKENS OUT')
  assert.equal(messageUsageLabel(message, []), '215 TOKENS OUT')
  assert.equal(messageUsageLabel({ ...message, completionTokens: 0 }, runs), '0 TOKENS OUT')
})
test('legacy and unknown assistant usage never falls back to run totals', () => {
  assert.equal(messageUsageLabel({ role: 'assistant', runId: 'run-a' }, runs), null)
  assert.equal(messageUsageLabel({ role: 'assistant', runId: 'run-a', completionTokens: null }, runs), null)
})

test('a run index gives the same labels as the run list', () => {
  const indexed = new Map(runs.map((run) => [run.id, run]))
  for (const message of [
    { role: 'user' as const, runId: 'run-a' }, { role: 'user' as const, runId: 'missing' },
    { role: 'user' as const, runId: null }, { role: 'assistant' as const, runId: 'run-a', completionTokens: 7 },
  ]) assert.equal(messageUsageLabel(message, indexed), messageUsageLabel(message, runs))
})

test('a turn’s input shows how much of it was read from the prompt cache', () => {
  assert.equal(messageUsageLabel({ role: 'user', runId: 'run-a' }, [{ ...runs[0]!, promptTokens: 1_250_000, cachedPromptTokens: 1_100_000 }]),
    '1,250,000 TOKENS IN · 1,100,000 CACHED')
  assert.equal(messageUsageLabel({ role: 'user', runId: 'run-a' }, [{ ...runs[0]!, cachedPromptTokens: 0 }]), '3,459 TOKENS IN')
  assert.equal(messageUsageLabel({ role: 'user', runId: 'run-a' }, [{ ...runs[0]!, cachedPromptTokens: null }]), '3,459 TOKENS IN')
})
