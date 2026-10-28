import assert from 'node:assert/strict'
import test from 'node:test'
import {
  activeQuestionExecutionId,
  earlierPendingQuestion,
  projectedQuestionExecutionIds,
  questionTerminalMessageIds,
  userQuestionAnswer,
} from './askUser.ts'
import type { Run, ToolExecution, UserQuestion } from './appTypes.ts'

const question: UserQuestion = {
  id: 'question-a',
  prompt: 'Where should this deploy?',
  choices: [
    { id: '1', label: 'Staging', description: 'Verify before release.' },
    { id: '2', label: 'Production', description: null },
    { id: '3', label: 'Both', description: null },
  ],
  allowMultiple: false,
  allowCustomResponse: true,
}

const tool = (overrides: Partial<ToolExecution> = {}): ToolExecution => ({
  id: 'tool-a', ownerUserId: 'owner-a', agentId: 'agent-a',
  conversationId: 'conversation-a', runId: 'run-a', sequence: 1, runSequence: 1,
  providerCallId: 'call-a', providerTurnId: 'turn-a', providerToolName: 'ask_user',
  command: null, status: 'succeeded', stdout: '', stderr: '', error: null, exitCode: null,
  requestedAt: '2026-01-01T00:00:01Z', startedAt: '2026-01-01T00:00:01Z',
  completedAt: '2026-01-01T00:00:02Z', question,
  ...overrides,
})

const run = (overrides: Partial<Run> = {}): Run => ({
  id: 'run-a', ownerUserId: 'owner-a', conversationId: 'conversation-a', status: 'succeeded',
  createdAt: '2026-01-01T00:00:00Z', startedAt: '2026-01-01T00:00:00Z',
  completedAt: '2026-01-01T00:00:03Z', error: null, promptTokens: 1, completionTokens: 1,
  totalTokens: 2, cachedPromptTokens: null, cacheWritePromptTokens: null, providerMetrics: null,
  providerId: 'provider-a', providerName: 'Provider A', providerModel: 'model-a',
  providerReasoningEffort: null,
  ...overrides,
})

test('only the latest successful tool may project an ask_user question', () => {
  const asked = tool()
  assert.deepEqual([...projectedQuestionExecutionIds([asked], [run()])], ['tool-a'])
  assert.deepEqual([...projectedQuestionExecutionIds([
    asked,
    tool({ id: 'tool-b', providerToolName: 'exec', question: null, runSequence: 2 }),
  ], [run()])], [])
  assert.deepEqual([...projectedQuestionExecutionIds([
    asked,
    tool({ id: 'tool-b', status: 'malformed_arguments', question: null, runSequence: 2 }),
  ], [run()])], ['tool-a'])
  assert.deepEqual([...projectedQuestionExecutionIds([
    tool({ status: 'execution_failed' }),
  ], [run()])], [])
  assert.deepEqual([...projectedQuestionExecutionIds([asked], [run({ status: 'running' })])], [])
})

test('durable pending state keeps a question active across later runs', () => {
  assert.equal(activeQuestionExecutionId([tool()], 'tool-a'), 'tool-a')
  assert.equal(activeQuestionExecutionId([tool()], null), null)
  assert.equal(activeQuestionExecutionId([tool({ status: 'running' })], 'tool-a'), null)
  assert.equal(activeQuestionExecutionId([
    tool(),
    tool({ id: 'tool-b', runId: 'run-b', question: null }),
  ], 'tool-a'), 'tool-a')
  assert.equal(activeQuestionExecutionId([tool()], 'missing'), null)
})

test('a pending question outside the loaded history comes from its exact receipt', () => {
  const earlier = tool({ id: 'tool-old', runId: 'run-old' })
  const loaded = [tool({ id: 'tool-b', runId: 'run-b', question: null })]
  assert.equal(earlierPendingQuestion(loaded, 'tool-old', earlier), earlier)
  // The loaded transcript shows it itself; another or no receipt shows nothing.
  assert.equal(earlierPendingQuestion([...loaded, earlier], 'tool-old', earlier), null)
  assert.equal(earlierPendingQuestion(loaded, 'tool-other', earlier), null)
  assert.equal(earlierPendingQuestion(loaded, 'tool-old', null), null)
  assert.equal(earlierPendingQuestion(loaded, null, earlier), null)
  assert.equal(earlierPendingQuestion(loaded, 'tool-old', tool({ id: 'tool-old', question: null })), null)
  // Answering works through the same active-question rule once the receipt is included.
  assert.equal(activeQuestionExecutionId([...loaded, earlier], 'tool-old'), 'tool-old')
})

test('question answers are readable ordinary user messages', () => {
  assert.equal(userQuestionAnswer(question, ['2'], ''), 'Production')
  assert.equal(userQuestionAnswer(question, [], '  A canary environment  '), 'A canary environment')
  assert.equal(userQuestionAnswer(question, ['missing'], ''), null)
  assert.equal(userQuestionAnswer(question, ['1'], 'custom'), null)

  const multiple = { ...question, allowMultiple: true }
  assert.equal(userQuestionAnswer(multiple, ['1', '2'], ''), 'Selected options: Staging; Production')
  assert.equal(userQuestionAnswer(multiple, ['1', '1'], ''), 'Selected options: Staging')
})

test('question cards follow the terminal assistant message for their run', () => {
  const presented = projectedQuestionExecutionIds([tool()], [run()])
  const placements = questionTerminalMessageIds([tool()], presented, [
    { id: 'user', role: 'user', runId: 'run-a', runSequence: 0 },
    { id: 'preamble', role: 'assistant', runId: 'run-a', runSequence: 1 },
    { id: 'terminal', role: 'assistant', runId: 'run-a', runSequence: 3 },
  ])
  assert.equal(placements.get('tool-a'), 'terminal')
  assert.equal(questionTerminalMessageIds([tool()], presented, []).size, 0)
})
