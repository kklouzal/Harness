import assert from 'node:assert/strict'
import test from 'node:test'
import {
  contextEstimateIdentityMatches,
  contextEstimateSubjectMatches,
  contextEstimateText,
  formatContextEstimate,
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

test('queued turns suppress exact display until they drain', () => {
  const estimate = { contextMaximum: 8192, promptTokens: 1234, currentPromptTokens: 1200, candidateMessageTokens: 34, availableTokens: 6958 }
  assert.equal(formatContextEstimate(estimate), '1,234 / 8,192 prompt tokens · 6,958 raw available')
  assert.equal(contextEstimateText(estimate, 2, true), 'Exact estimate paused: unsent queued turns are excluded')
  assert.equal(contextEstimateText(estimate, 0, true), 'With draft: 1,234 / 8,192 prompt tokens · 6,958 raw available')
  assert.equal(contextEstimateText(estimate, 0, false), 'Current: 1,234 / 8,192 prompt tokens · 6,958 raw available')
  assert.equal(contextEstimateText(null, 0, false), null)
})
