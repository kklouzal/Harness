import assert from 'node:assert/strict'
import test from 'node:test'
import {
  formatUsage,
  inspectedRunId,
  reconcileRunSelection,
  toolRequestIdentityMatches,
  type ToolRequestIdentity,
} from './runHistory.ts'

test('latest-follow mode resolves to the latest run as runs arrive', () => {
  assert.equal(inspectedRunId(null, ['one']), 'one')
  assert.equal(inspectedRunId(null, ['one', 'two']), 'two')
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
