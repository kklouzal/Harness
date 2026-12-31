import assert from 'node:assert/strict'
import test from 'node:test'
import {
  candidateMessageLabel,
  captureContextEstimateSource,
  composerContextStatus,
  contextEstimateDurableSubjectMatches,
  contextEstimateIdentityMatches,
  contextEstimateSubjectMatches,
  contextEstimateSourcesEqual,
  decodeContextEstimate,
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
    source: ['message-2:run-3'],
  }
  assert.equal(contextEstimateIdentityMatches(request, { ...request }), true)
  assert.equal(contextEstimateIdentityMatches(request, { ...request, sequence: 5 }), false)
  assert.equal(contextEstimateIdentityMatches(request, { ...request, conversationId: 'conversation-b' }), false)
  assert.equal(contextEstimateIdentityMatches(request, { ...request, candidateMessage: 'hello!' }), false)
  assert.equal(contextEstimateIdentityMatches(request, { ...request, source: ['message-3:run-3'] }), false)
})

test('display identity immediately rejects stale selection, draft, and durable state', () => {
  const identity: ContextEstimateIdentity = {
    sequence: 4,
    conversationId: 'conversation-a',
    candidateMessage: 'hello',
    source: ['message-2:run-3'],
  }
  assert.equal(contextEstimateSubjectMatches(identity, 'conversation-a', 'hello', ['message-2:run-3']), true)
  assert.equal(contextEstimateSubjectMatches({ ...identity, sequence: 3 }, 'conversation-a', 'hello', ['message-2:run-3']), true)
  assert.equal(contextEstimateSubjectMatches(identity, 'conversation-b', 'hello', ['message-2:run-3']), false)
  assert.equal(contextEstimateSubjectMatches(identity, 'conversation-a', 'hello!', ['message-2:run-3']), false)
  assert.equal(contextEstimateSubjectMatches(identity, 'conversation-a', 'hello', ['message-3:run-3']), false)
  assert.equal(contextEstimateSubjectMatches(null, 'conversation-a', 'hello', ['message-2:run-3']), false)
})

test('durable context identity remains valid across draft edits but rejects stale conversations and revisions', () => {
  const identity: ContextEstimateIdentity = {
    sequence: 4,
    conversationId: 'conversation-a',
    candidateMessage: 'old draft',
    source: ['message-2:run-3'],
  }
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-a', ['message-2:run-3']), true)
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-b', ['message-2:run-3']), false)
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-a', ['message-3:run-3']), false)
  assert.equal(contextEstimateDurableSubjectMatches(null, 'conversation-a', ['message-2:run-3']), false)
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
  assert.equal(formatCurrentContextEstimate(estimate), 'Context snapshot 1,200 / 8,192 tokens (14.6%)')
  assert.equal(formatCurrentContextEstimate({ ...estimate, estimated: true }), 'Context snapshot about 1,200 / 8,192 tokens (14.6%)')
})

test('composer status combines readiness, durable occupancy, queue exclusion, and estimate states', () => {
  const estimate = { contextMaximum: 131072, promptTokens: 3500, currentPromptTokens: 3459, candidateMessageTokens: 41, availableTokens: 127572 }
  assert.equal(
    composerContextStatus(estimate, true, 'pending', 0, null),
    'Ready · Context snapshot 3,459 / 131,072 tokens (2.6%)',
  )
  assert.equal(
    composerContextStatus(estimate, true, 'pending', 2, null),
    '2 queued · Context snapshot 3,459 / 131,072 tokens (2.6%); queued turns excluded',
  )
  assert.equal(
    composerContextStatus(estimate, true, 'pending', 1, 'network error'),
    '1 queued · send failed: network error · Context snapshot 3,459 / 131,072 tokens (2.6%); queued turns excluded',
  )
  assert.equal(composerContextStatus(null, false, 'loading', 0, null), 'Ready · Context loading…')
  assert.equal(composerContextStatus(null, false, 'unavailable', 0, null), 'Ready · Context unavailable')
  assert.equal(composerContextStatus(null, false, 'pending', 0, null), 'Ready · Context pending…')
  assert.equal(
    composerContextStatus(null, false, 'pending', 2, null),
    '2 queued · Context pending; queued turns excluded',
  )
  assert.equal(
    composerContextStatus(estimate, false, 'unavailable', 0, null),
    'Ready · Context unavailable',
  )
})

test('draft token label appears only for an accepted estimate of the current nonblank draft', () => {
  const estimate = { contextMaximum: 8192, promptTokens: 1234, currentPromptTokens: 1200, candidateMessageTokens: 34, availableTokens: 6958 }
  assert.equal(candidateMessageLabel(true, true, estimate), 'New user message (34 tokens)')
  assert.equal(candidateMessageLabel(true, true, { ...estimate, estimated: true }), 'New user message (about 34 tokens)')
  assert.equal(candidateMessageLabel(true, true, estimate, 'Edit sent message'), 'Edit sent message (34 tokens)')
  assert.equal(candidateMessageLabel(true, false, estimate, 'Edit queued message'), 'Edit queued message')
  assert.equal(candidateMessageLabel(true, false, estimate), 'New user message')
  assert.equal(candidateMessageLabel(false, true, estimate), 'New user message')
  assert.equal(candidateMessageLabel(true, true, null), 'New user message')
})

test('scope selection invalidates pending and displayed estimates without changing the conversation', () => {
  const identity: ContextEstimateIdentity = {
    sequence: 4, conversationId: 'conversation-a', candidateMessage: 'hello',
    source: ['unchanged'], resumeRunId: 'ordinary-run',
  }
  assert.equal(contextEstimateIdentityMatches(identity, { ...identity, resumeRunId: 'isolated-run' }), false)
  assert.equal(contextEstimateSubjectMatches(identity, 'conversation-a', 'hello', ['unchanged'], 'isolated-run'), false)
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-a', ['unchanged'], 'isolated-run'), false)
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-a', ['unchanged'], 'ordinary-run'), true)
  assert.equal(contextEstimateDurableSubjectMatches(identity, 'conversation-a', ['unchanged']), false)
})

function sourceInput(): Parameters<typeof captureContextEstimateSource>[0] {
  return {
    agent: { id: 'agent', ownerUserId: 'owner', name: 'agent name', systemPrompt: 'system source' },
    conversation: { id: 'conversation-a', ownerUserId: 'owner', agentId: 'agent', title: 'title', providerId: 'provider', providerName: 'name', selectedModel: 'model-a', reasoningEffort: null },
    provider: { id: 'provider', name: 'provider name', type: 'tensorfold', baseUrl: 'http://example/v1', model: 'default-model', requestTimeoutSeconds: 60,
      enabled: true, displayOrder: 0, embeddingDimensions: null, configuration: { baseUrl: 'http://example/v1', nativeFlag: false },
      isDefaultChat: true, isDefaultCompaction: false, isDefaultMemoryCurator: false, isDefaultEmbedding: false,
      isDefaultSpeechToText: false, isDefaultTextToSpeech: false, isDefaultImageGeneration: false, isDefaultSkillLearning: false },
    settings: null,
    messages: [{ id: 'message', conversationId: 'conversation-a', runId: null, runSequence: null, role: 'user', content: 'same ID original text', createdAt: '2026-10-06T12:00:00Z' }],
    tools: [{ id: 'tool', ownerUserId: 'owner', agentId: 'agent', conversationId: 'conversation-a', runId: 'run', sequence: 0,
      runSequence: 0, providerCallId: 'call', providerTurnId: 'turn', providerToolName: 'exec', command: 'echo fixture', status: 'succeeded',
      stdout: 'original output', stderr: '', error: null, exitCode: 0, requestedAt: '2026-10-06T12:00:00Z', startedAt: null,
      completedAt: '2026-10-06T12:00:01Z' }],
    runs: [], compactions: [],
  }
}

test('visible source comparison includes content, receipts, prompt and selected controls without hash collisions', () => {
  const input = sourceInput()
  const original = captureContextEstimateSource(input)
  assert.equal(contextEstimateSourcesEqual(original, captureContextEstimateSource(sourceInput())), true)
  const changes: Array<(input: ReturnType<typeof sourceInput>) => void> = [
    (value) => { value.acknowledgedControlRevision = 1 },
    (value) => { value.agent!.systemPrompt += ' changed' },
    (value) => { value.messages[0]!.content += ' changed' },
    (value) => { value.tools[0]!.stdout += ' changed' },
    (value) => { value.tools[0]!.providerTurnId = 'different-turn' },
    (value) => { value.conversation!.selectedModel = 'model-b' },
    (value) => { value.conversation!.reasoningEffort = 'high' },
    (value) => { value.provider!.configuration.nativeFlag = true },
  ]
  for (const change of changes) {
    const changed = sourceInput()
    change(changed)
    assert.equal(contextEstimateSourcesEqual(original, captureContextEstimateSource(changed)), false)
  }
  input.messages[0]!.content = 'mutated after capture'
  assert.equal(contextEstimateSourcesEqual(original, captureContextEstimateSource(sourceInput())), true)
  const presentationOnly = sourceInput()
  presentationOnly.agent!.name = 'renamed'
  presentationOnly.conversation!.title = 'renamed'
  presentationOnly.messages[0]!.completionTokens = 99
  assert.equal(contextEstimateSourcesEqual(original, captureContextEstimateSource(presentationOnly)), true)
})

test('a delayed response cannot be accepted as a changed source or draft snapshot', async () => {
  const input = sourceInput()
  const request: ContextEstimateIdentity = { sequence: 1, conversationId: 'conversation-a', candidateMessage: 'draft', source: captureContextEstimateSource(input) }
  let current = { ...request }
  let release!: () => void
  let accepted = false
  const delayed = new Promise<void>((resolve) => { release = resolve }).then(() => { accepted = contextEstimateIdentityMatches(request, current) })
  input.tools[0]!.stdout = 'new durable tool result'
  current = { ...current, sequence: 2, source: captureContextEstimateSource(input), candidateMessage: 'new draft' }
  assert.equal(contextEstimateDurableSubjectMatches(request, current.conversationId, current.source), false)
  release()
  await delayed
  assert.equal(accepted, false)
})

test('identical fresh objects preserve source identity and do not require new counting', () => {
  const first = captureContextEstimateSource(sourceInput())
  let countCalls = 1
  for (let i = 0; i < 10; i++)
    if (!contextEstimateSourcesEqual(first, captureContextEstimateSource(sourceInput()))) countCalls++
  assert.equal(countCalls, 1)
})

test('context estimate boundary preserves exact consistent counts and rejects coercion', () => {
  const valid = { contextMaximum: 100, promptTokens: 120, currentPromptTokens: 110, candidateMessageTokens: 10, availableTokens: 0 }
  assert.deepEqual(decodeContextEstimate({ ...valid, estimated: false }), valid)
  assert.deepEqual(decodeContextEstimate({ ...valid, estimated: true }), { ...valid, estimated: true })
  for (const invalid of [null, [], {}, { ...valid, estimated: 'yes' }, { ...valid, promptTokens: '120' }, { ...valid, currentPromptTokens: 1.5 },
    { ...valid, availableTokens: 1 }, { ...valid, candidateMessageTokens: 11 }, { ...valid, contextMaximum: 0 },
    { ...valid, promptTokens: Number.MAX_SAFE_INTEGER + 1 },
    { ...valid, contextMaximum: 2_147_483_648, availableTokens: 2_147_483_528 }]) assert.throws(() => decodeContextEstimate(invalid))
})

test('a tool row listed without its output has the same witness as the row with it; changed output does not', () => {
  const withOutput = sourceInput()
  withOutput.tools[0] = { ...withOutput.tools[0]!, stdout: 'café → \u{1F600} out', stderr: 'warn' }
  const { stdout: _stdout, stderr: _stderr, ...metadata } = withOutput.tools[0]!
  const listed = sourceInput()
  // The server's octet lengths for the same text ('caf\u00e9 ' 6, '\u2192 ' 4, '\u{1F600} ' 5, 'out' 3).
  listed.tools[0] = { ...metadata, stdoutBytes: 18, stderrBytes: 4 }
  assert.equal(contextEstimateSourcesEqual(captureContextEstimateSource(withOutput), captureContextEstimateSource(listed)), true)
  for (const changed of [{ stdoutBytes: 0, stderrBytes: 4 }, { stdoutBytes: 18, stderrBytes: 0 }]) {
    const other = sourceInput()
    other.tools[0] = { ...metadata, ...changed }
    assert.equal(contextEstimateSourcesEqual(captureContextEstimateSource(withOutput), captureContextEstimateSource(other)), false)
  }
  const blanked = sourceInput()
  blanked.tools[0] = { ...withOutput.tools[0]!, stdout: '', stderr: '' }
  assert.equal(contextEstimateSourcesEqual(captureContextEstimateSource(withOutput), captureContextEstimateSource(blanked)), false)
})

test('the composer status names what the conversation is doing instead of "Ready", and why an estimate is unavailable', () => {
  assert.equal(composerContextStatus(null, false, 'loading', 0, null, 'Working'), 'Working · Context loading…')
  assert.equal(composerContextStatus(null, false, 'pending', 2, null, 'Paused for the provider'),
    'Paused for the provider · 2 queued · Context pending; queued turns excluded')
  assert.equal(composerContextStatus(null, false, 'pending', 1, 'network error', 'Working'),
    '1 queued · send failed: network error · Context pending; queued turns excluded')
  assert.equal(composerContextStatus(null, false, 'unavailable', 0, null, null, 'The provider did not answer the token count.'),
    'Ready · Context unavailable: The provider did not answer the token count.')
})
