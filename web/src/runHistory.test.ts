import assert from 'node:assert/strict'
import test from 'node:test'
import {
  conversationUsageRefreshKey,
  formatConversationUsage,
  formatUsage,
  inspectedRunId,
  reconcileRunSelection,
  toolRequestIdentityMatches,
  type ToolRequestIdentity,
  usageDisplayIdentityMatches,
  usageRequestIdentityMatches,
} from './runHistory.ts'

test('latest-follow mode resolves to the latest run as runs arrive', () => {
  assert.equal(inspectedRunId(null, ['one']), 'one')
  assert.equal(inspectedRunId(null, ['one', 'two']), 'two')
})

test('conversation provider usage formats known, unknown, and zero history honestly', () => {
  assert.equal(formatConversationUsage({ knownRuns: 2, unknownRuns: 1, promptTokens: 1234, completionTokens: 56, totalTokens: 1290 }),
    'Provider usage · 1,234 in + 56 out = 1,290 tokens · 1 terminal run with unknown usage')
  assert.equal(formatConversationUsage({ knownRuns: 0, unknownRuns: 0, promptTokens: 0, completionTokens: 0, totalTokens: 0 }),
    'Provider usage · no known provider token totals · 0 terminal runs with unknown usage')
})

test('conversation usage refresh key changes only with durable terminal-run state', () => {
  const active = { id: 'a', status: 'running', promptTokens: null, completionTokens: null, totalTokens: null }
  assert.equal(conversationUsageRefreshKey([active]), '')
  assert.equal(conversationUsageRefreshKey([{ ...active, status: 'queued' }]), '')
  assert.equal(conversationUsageRefreshKey([{ ...active, status: 'failed' }]), 'a:failed:unknown:unknown:unknown')
})

test('conversation usage identity rejects stale lifecycle and refresh results', () => {
  const identity = { sequence: 1, agentId: 'agent', conversationId: 'conversation', reload: 2, refreshKey: 'terminal' }
  assert.equal(usageRequestIdentityMatches(identity, { ...identity }), true)
  assert.equal(usageRequestIdentityMatches(identity, { ...identity, conversationId: 'other' }), false)
  assert.equal(usageRequestIdentityMatches(identity, { ...identity, reload: 3 }), false)
  assert.equal(usageRequestIdentityMatches(identity, { ...identity, refreshKey: 'new' }), false)
})

test('conversation usage display requires the accepted response to match the current identity exactly', () => {
  const accepted = { sequence: 1, agentId: 'agent', conversationId: 'conversation', reload: 2, refreshKey: 'terminal' }
  const current = { agentId: 'agent', conversationId: 'conversation', reload: 2, refreshKey: 'terminal' }
  assert.equal(usageDisplayIdentityMatches(accepted, current), true)
  assert.equal(usageDisplayIdentityMatches(accepted, { ...current, agentId: 'other' }), false)
  assert.equal(usageDisplayIdentityMatches(accepted, { ...current, conversationId: 'other' }), false)
  assert.equal(usageDisplayIdentityMatches(accepted, { ...current, reload: 3 }), false)
  assert.equal(usageDisplayIdentityMatches(accepted, { ...current, refreshKey: 'new' }), false)
  assert.equal(usageDisplayIdentityMatches(null, current), false)
  assert.equal(usageDisplayIdentityMatches(accepted, null), false)
})

test('historical selection is preserved while present and falls back when absent', () => {
  assert.equal(reconcileRunSelection('one', ['one', 'two']), 'one')
  assert.equal(inspectedRunId('one', ['one', 'two']), 'one')
  assert.equal(reconcileRunSelection('one', ['two', 'three']), null)
  assert.equal(inspectedRunId('one', ['two', 'three']), 'three')
})

test('usage remains unknown unless every persisted total is known', () => {
  assert.equal(formatUsage(null, null, null), 'usage unknown')
  assert.equal(formatUsage(1234, null, 1234), 'usage unknown')
  assert.equal(formatUsage(1234, 56, 1290), 'usage 1,234 in + 56 out = 1,290 tokens')
})

test('tool request identity rejects stale selection and lifecycle results', () => {
  const identity: ToolRequestIdentity = {
    sequence: 3, agentId: 'agent', conversationId: 'conversation', reload: 2, runId: 'run',
  }
  assert.equal(toolRequestIdentityMatches(identity, { ...identity }), true)
  assert.equal(toolRequestIdentityMatches(identity, { ...identity, runId: 'other' }), false)
  assert.equal(toolRequestIdentityMatches(identity, { ...identity, reload: 3 }), false)
  assert.equal(toolRequestIdentityMatches(identity, null), false)
})
