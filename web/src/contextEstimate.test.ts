import assert from 'node:assert/strict'
import test from 'node:test'
import {
  candidateMessageLabel,
  composerContextStatus,
  contextEstimateDurableSubjectMatches,
  contextEstimateIdentityMatches,
  contextEstimateSubjectMatches,
  formatContextPercentage,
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

test('durable context identity remains valid across draft edits but rejects stale conversations and revisions', () => {
  const identity: ContextEstimateIdentity = {
    sequence: 4,
    conversationId: 'conversation-a',
    candidateMessage: 'old draft',
    durableRevision: 'message-2:run-3',
  }
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-a', 'message-2:run-3'), true)
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-b', 'message-2:run-3'), false)
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-a', 'message-3:run-3'), false)
  assert.equal(contextEstimateDurableSubjectMatches(null, 'conversation-a', 'message-2:run-3'), false)
})

test('context estimate percentage formats boundary values without hiding over-capacity usage', () => {
  assert.equal(formatContextPercentage(0, 131072), '0%')
  assert.equal(formatContextPercentage(1, 131072), '<0.1%')
  assert.equal(formatContextPercentage(3459, 131072), '2.6%')
  assert.equal(formatContextPercentage(131072, 131072), '100%')
  assert.equal(formatContextPercentage(140000, 131072), '106.8%')
  assert.equal(formatContextPercentage(1999, 2000), '100.0%')
  assert.equal(formatContextPercentage(2001, 2000), '100.1%')
  assert.equal(formatContextPercentage(4000, 2000), '200.0%')
  assert.equal(formatContextPercentage(10, 0), '0%')
})

test('current context formatting uses the durable total rather than the draft-inclusive total', () => {
  const estimate = { contextMaximum: 8192, promptTokens: 1234, currentPromptTokens: 1200, candidateMessageTokens: 34, availableTokens: 6958 }
  assert.equal(formatCurrentContextEstimate(estimate), 'Stored context 1,200 / 8,192 tokens (14.6%)')
})

test('composer status combines readiness, durable occupancy, queue exclusion, and estimate states', () => {
  const estimate = { contextMaximum: 131072, promptTokens: 3500, currentPromptTokens: 3459, candidateMessageTokens: 41, availableTokens: 127572 }
  assert.equal(
    composerContextStatus(estimate, true, 'pending', 0, null),
    'Ready · Stored context 3,459 / 131,072 tokens (2.6%)',
  )
  assert.equal(
    composerContextStatus(estimate, true, 'pending', 2, null),
    '2 queued · Stored context 3,459 / 131,072 tokens (2.6%); queued turns excluded',
  )
  assert.equal(
    composerContextStatus(estimate, true, 'pending', 1, 'network error'),
    '1 queued · send failed: network error · Stored context 3,459 / 131,072 tokens (2.6%); queued turns excluded',
  )
  assert.equal(composerContextStatus(null, false, 'loading', 0, null), 'Ready · Stored context loading…')
  assert.equal(composerContextStatus(null, false, 'unavailable', 0, null), 'Ready · Stored context unavailable')
  assert.equal(composerContextStatus(null, false, 'pending', 0, null), 'Ready · Stored context pending…')
  assert.equal(
    composerContextStatus(null, false, 'pending', 2, null),
    '2 queued · Stored context pending; queued turns excluded',
  )
  assert.equal(
    composerContextStatus(estimate, false, 'unavailable', 0, null),
    'Ready · Stored context unavailable',
  )
})

test('draft token label appears only for an accepted estimate of the current nonblank draft', () => {
  const estimate = { contextMaximum: 8192, promptTokens: 1234, currentPromptTokens: 1200, candidateMessageTokens: 34, availableTokens: 6958 }
  assert.equal(candidateMessageLabel(true, true, estimate), 'New user message (34 tokens)')
  assert.equal(candidateMessageLabel(true, false, estimate), 'New user message')
  assert.equal(candidateMessageLabel(false, true, estimate), 'New user message')
  assert.equal(candidateMessageLabel(true, true, null), 'New user message')
})

test('scope selection invalidates pending and displayed estimates without changing the conversation', () => {
  const identity: ContextEstimateIdentity = {
    sequence: 4, conversationId: 'conversation-a', candidateMessage: 'hello',
    durableRevision: 'unchanged', resumeRunId: 'ordinary-run',
  }
  assert.equal(contextEstimateIdentityMatches(identity, { ...identity, resumeRunId: 'isolated-run' }), false)
  assert.equal(contextEstimateSubjectMatches(identity, 'conversation-a', 'hello', 'unchanged', 'isolated-run'), false)
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-a', 'unchanged', 'isolated-run'), false)
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-a', 'unchanged', 'ordinary-run'), true)
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-a', 'unchanged'), false)
})
