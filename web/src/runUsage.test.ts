import assert from 'node:assert/strict'
import test from 'node:test'
import {
  conversationUsageRefreshKey,
  formatConversationUsage,
  formatUsage,
  usageDisplayIdentityMatches,
  usageRequestIdentityMatches,
} from './runUsage.ts'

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

test('usage remains unknown unless every persisted total is known', () => {
  assert.equal(formatUsage(null, null, null), 'usage unknown')
  assert.equal(formatUsage(1234, null, 1234), 'usage unknown')
  assert.equal(formatUsage(1234, 56, 1290), 'usage 1,234 in + 56 out = 1,290 tokens')
})
