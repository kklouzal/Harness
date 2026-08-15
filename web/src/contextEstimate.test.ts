import assert from 'node:assert/strict'
import test from 'node:test'
import {
  candidateMessageLabel,
  contextEstimateDurableSubjectMatches,
  contextEstimateIdentityMatches,
  contextEstimateSubjectMatches,
  contextEstimateText,
  formatCurrentContextEstimate,
  normalizeCandidateMessage,
  type ContextEstimateIdentity,
} from './contextEstimate.ts'

test('candidate normalization omits empty and whitespace-only drafts without changing meaningful text', () => {
  assert.equal(normalizeCandidateMessage(''), null)
  assert.equal(normalizeCandidateMessage('  \n\t'), null)
  assert.equal(normalizeCandidateMessage('  hello  '), '  hello  ')
})

test('request identity rejects stale selection, draft, durable state, and sequence', () => {
  const request: ContextEstimateIdentity = {
    sequence: 4,
    conversationId: 'conversation-a',
    candidateMessage: 'hello',
    durableRevision: 'message-2:run-3',
  }
  assert.equal(contextEstimateIdentityMatches(request, { ...request }), true)
  assert.equal(contextEstimateIdentityMatches(request, { ...request, sequence: 5 }), false)
  assert.equal(contextEstimateIdentityMatches(request, { ...request, conversationId: 'conversation-b' }), false)
  assert.equal(contextEstimateIdentityMatches(request, { ...request, candidateMessage: 'hello!' }), false)
  assert.equal(contextEstimateIdentityMatches(request, { ...request, durableRevision: 'message-3:run-3' }), false)
})

test('display identity immediately rejects stale selection, draft, and durable state', () => {
  const identity: ContextEstimateIdentity = {
    sequence: 4,
    conversationId: 'conversation-a',
    candidateMessage: 'hello',
    durableRevision: 'message-2:run-3',
  }
  assert.equal(contextEstimateSubjectMatches(identity, 'conversation-a', 'hello', 'message-2:run-3'), true)
  assert.equal(contextEstimateSubjectMatches({ ...identity, sequence: 3 }, 'conversation-a', 'hello', 'message-2:run-3'), true)
  assert.equal(contextEstimateSubjectMatches(identity, 'conversation-b', 'hello', 'message-2:run-3'), false)
  assert.equal(contextEstimateSubjectMatches(identity, 'conversation-a', 'hello!', 'message-2:run-3'), false)
  assert.equal(contextEstimateSubjectMatches(identity, 'conversation-a', 'hello', 'message-3:run-3'), false)
  assert.equal(contextEstimateSubjectMatches(null, 'conversation-a', 'hello', 'message-2:run-3'), false)
})

test('durable display remains valid while only the candidate draft changes', () => {
  const identity: ContextEstimateIdentity = {
    sequence: 4,
    conversationId: 'conversation-a',
    candidateMessage: 'old draft',
    durableRevision: 'message-2:run-3',
  }
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-a', 'message-2:run-3'), true)
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-b', 'message-2:run-3'), false)
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-a', 'message-3:run-3'), false)
})

test('durable context display never changes to draft-inclusive totals', () => {
  const estimate = { contextMaximum: 8192, promptTokens: 1234, currentPromptTokens: 1200, candidateMessageTokens: 34, availableTokens: 6958 }
  assert.equal(formatCurrentContextEstimate(estimate), 'Current: 1,200 / 8,192 prompt tokens · 6,992 raw available')
  assert.equal(contextEstimateText(estimate, 2), 'Current exact context paused: unsent queued turns are excluded')
  assert.equal(contextEstimateText(estimate, 0), 'Current: 1,200 / 8,192 prompt tokens · 6,992 raw available')
  assert.equal(contextEstimateText(null, 0), null)
})

test('draft token label appears only for a ready estimate of the current nonblank draft', () => {
  const estimate = { contextMaximum: 8192, promptTokens: 1234, currentPromptTokens: 1200, candidateMessageTokens: 34, availableTokens: 6958 }
  assert.equal(candidateMessageLabel(true, true, estimate), 'New user message (34 tokens)')
  assert.equal(candidateMessageLabel(true, false, estimate), 'New user message')
  assert.equal(candidateMessageLabel(false, true, estimate), 'New user message')
  assert.equal(candidateMessageLabel(true, true, null), 'New user message')
})
