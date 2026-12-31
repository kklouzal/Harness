import assert from 'node:assert/strict'
import test from 'node:test'
import { readFileSync } from 'node:fs'
import {
  answerMessage,
  answersExcess,
  composeAnswers,
  EMPTY_ENTRY,
  openQuestionTools,
  projectedQuestionExecutionIds,
  questionAnswer,
  questionTerminalMessageIds,
} from './askUser.ts'
import { COMPOSER_MAX_LENGTH } from './appState.ts'
import type { Run, ToolExecution, UserQuestion } from './appTypes.ts'
import { readQuestionDraft, removeQuestionDraft, writeQuestionDraft } from './questionDrafts.ts'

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
  completedAt: '2026-01-01T00:00:02Z', questions: [question],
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
    tool({ id: 'tool-b', providerToolName: 'exec', questions: undefined, runSequence: 2 }),
  ], [run()])], [])
  assert.deepEqual([...projectedQuestionExecutionIds([
    asked,
    tool({ id: 'tool-b', status: 'malformed_arguments', questions: undefined, runSequence: 2 }),
  ], [run()])], ['tool-a'])
  assert.deepEqual([...projectedQuestionExecutionIds([
    tool({ status: 'execution_failed' }),
  ], [run()])], [])
  assert.deepEqual([...projectedQuestionExecutionIds([asked], [run({ status: 'running' })])], [])
})

test('every open call is shown, oldest first, from the loaded history or its receipt', () => {
  const old = tool({ id: 'tool-old', runId: 'run-old' }), shown = tool()
  const loaded = [shown, tool({ id: 'tool-b', runId: 'run-b', questions: undefined })]
  assert.deepEqual(openQuestionTools(['tool-old', 'tool-a'], loaded, [old]), [old, shown])
  // One that is neither loaded nor received yet is left out, as is a call that did not succeed.
  assert.deepEqual(openQuestionTools(['tool-old', 'tool-a'], loaded, []), [shown])
  assert.deepEqual(openQuestionTools(['tool-a'], [tool({ status: 'running' })], []), [])
  assert.deepEqual(openQuestionTools([], loaded, [old]), [])
})

test('an answer is a choice, the own words, or several choices with words added', () => {
  const chosen = (...choices: string[]) => ({ ...EMPTY_ENTRY, choices })
  assert.equal(questionAnswer(question, EMPTY_ENTRY), null)
  assert.equal(questionAnswer(question, chosen('2')), 'Production')
  assert.equal(questionAnswer(question, chosen('missing')), null)
  // Where one choice is allowed, words are the answer only when they were chosen as such.
  assert.equal(questionAnswer(question, { choices: ['2'], text: 'elsewhere', own: false }), 'Production')
  assert.equal(questionAnswer(question, { choices: [], text: '  A canary environment  ', own: true }), 'A canary environment')
  assert.equal(questionAnswer(question, { choices: [], text: ' ', own: true }), null)

  const multiple = { ...question, allowMultiple: true }
  assert.equal(questionAnswer(multiple, chosen('3', '1')), 'Staging; Both')
  assert.equal(questionAnswer(multiple, { ...chosen('1'), text: 'after lunch' }), 'Staging; also: after lunch')
  assert.equal(questionAnswer(multiple, { ...EMPTY_ENTRY, text: 'none of them' }), 'none of them')
  assert.equal(questionAnswer({ ...question, choices: [] }, { ...EMPTY_ENTRY, text: 'Ada' }), 'Ada')
})

test('one question answered at once is answered in the bare words; otherwise the message names the questions', () => {
  const entry = { ...EMPTY_ENTRY, choices: ['1'] }
  const multiple = { ...question, allowMultiple: true }
  assert.equal(answerMessage([question], [entry], true), 'Staging')
  assert.equal(answerMessage([multiple], [{ ...entry, choices: ['1', '2'], text: 'soon' }], true), 'Selected options: Staging; Production; also: soon')
  assert.equal(answerMessage([multiple], [{ ...EMPTY_ENTRY, text: 'neither' }], true), 'neither')
  assert.equal(answerMessage([question], [entry], false), 'Q: Where should this deploy?\nA: Staging')
  assert.equal(answerMessage([question, { ...question, prompt: 'And then?' }], [entry, EMPTY_ENTRY], true),
    'Q1: Where should this deploy?\nA1: Staging\nQ2: And then?\nA2: (skipped)')
  // Nothing answered is no message, and one that is too long is refused rather than cut.
  assert.equal(answerMessage([question], [EMPTY_ENTRY], true), null)
  const long = { choices: [], text: 'x'.repeat(COMPOSER_MAX_LENGTH), own: true }
  assert.equal(answerMessage([question], [long], true)?.length, COMPOSER_MAX_LENGTH)
  assert.equal(answerMessage([question, question], [long, entry], true), null)
  // "A1: " before the long answer, then "\nA2: Staging".
  assert.equal(answersExcess([long.text, 'Staging']), 4 + '\nA2: Staging'.length)
})

test('the web and the server compose the same answers', () => {
  const cases = JSON.parse(readFileSync(new URL('../../tests/Harness.Server.Tests/Fixtures/user-question-answers.json', import.meta.url), 'utf8')) as
    { name: string; prompts: string[]; answers: (string | null)[]; text: string | null; maximum?: number }[]
  assert.ok(cases.length > 0)
  for (const { name, prompts, answers, text, maximum } of cases) assert.equal(composeAnswers(prompts, answers, maximum), text, name)
})

test('what was entered is kept per call, limited to what the questions allow, and the oldest calls are let go', () => {
  const values = new Map<string, string>()
  const storage = { getItem: (key: string) => values.get(key) ?? null, setItem: (key: string, value: string) => { values.set(key, value) },
    removeItem: (key: string) => { values.delete(key) } }
  const questions = [question, { ...question, id: 'question-b', allowMultiple: true }]
  const empty = { step: 0, entries: [EMPTY_ENTRY, EMPTY_ENTRY] }
  assert.deepEqual(readQuestionDraft(storage, 'call', questions), empty)
  const draft = { step: 2, entries: [{ choices: [], text: 'mine', own: true }, { choices: ['1', '3'], text: '', own: false }] }
  writeQuestionDraft(storage, 'call', draft)
  assert.deepEqual(readQuestionDraft(storage, 'call', questions), draft)
  assert.deepEqual(readQuestionDraft(storage, 'other', questions), empty)
  // Something else in its place: only what fits is used.
  writeQuestionDraft(storage, 'call', { step: 9, entries: [{ choices: ['1', '2', 'gone'], text: 3, own: 'yes' }] } as unknown as typeof draft)
  assert.deepEqual(readQuestionDraft(storage, 'call', questions), { step: 0, entries: [{ choices: ['1'], text: '', own: false }, EMPTY_ENTRY] })
  removeQuestionDraft(storage, 'call')
  assert.deepEqual(readQuestionDraft(storage, 'call', questions), empty)
  for (let index = 0; index < 45; index += 1) writeQuestionDraft(storage, `call-${index}`, draft)
  assert.deepEqual(readQuestionDraft(storage, 'call-4', questions), empty)
  assert.deepEqual(readQuestionDraft(storage, 'call-5', questions), draft)
  // Blocked storage keeps nothing and breaks nothing.
  const blocked = { ...storage, getItem: () => { throw new Error('blocked') }, setItem: () => { throw new Error('blocked') } }
  writeQuestionDraft(blocked, 'call', draft)
  assert.deepEqual(readQuestionDraft(blocked, 'call', questions), empty)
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
