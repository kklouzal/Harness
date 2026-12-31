import type { Message, Run, ToolExecution, UserQuestion } from './appTypes.ts'
import { COMPOSER_MAX_LENGTH } from './appState.ts'

function isLaterTool(left: ToolExecution, right: ToolExecution): boolean {
  return left.runSequence > right.runSequence ||
    left.runSequence === right.runSequence && left.id.localeCompare(right.id) > 0
}

export function projectedQuestionExecutionIds(
  tools: readonly ToolExecution[],
  runs: readonly Pick<Run, 'id' | 'status'>[],
): ReadonlySet<string> {
  const succeededRuns = new Set(runs
    .filter((run) => run.status === 'succeeded')
    .map((run) => run.id))
  const lastByRun = new Map<string, ToolExecution>()
  for (const tool of tools) {
    if (tool.status !== 'succeeded') continue
    const current = lastByRun.get(tool.runId)
    if (!current || isLaterTool(tool, current)) lastByRun.set(tool.runId, tool)
  }
  return new Set([...lastByRun.values()]
    .filter((tool) => succeededRuns.has(tool.runId) && tool.questions !== undefined)
    .map((tool) => tool.id))
}

/** One ask_user call's tool: the execution and its questions. */
export type QuestionTool = ToolExecution & { questions: UserQuestion[] }

/**
 * The open calls the page shows for answering, oldest first as the server named them (`openIds`): from the loaded
 * history, or from the exact receipts for a call whose run is not loaded. A call neither has yet is left out.
 */
export function openQuestionTools(
  openIds: readonly string[],
  tools: readonly ToolExecution[],
  receipts: readonly ToolExecution[],
): QuestionTool[] {
  return openIds.flatMap((id) => {
    const tool = tools.find((candidate) => candidate.id === id) ?? receipts.find((candidate) => candidate.id === id)
    return tool?.status === 'succeeded' && tool.questions !== undefined ? [tool as QuestionTool] : []
  })
}

export function questionTerminalMessageIds(
  tools: readonly ToolExecution[],
  presentedQuestionIds: ReadonlySet<string>,
  messages: readonly Pick<Message, 'id' | 'role' | 'runId' | 'runSequence'>[],
): ReadonlyMap<string, string> {
  const terminalByRun = new Map<string, Pick<Message, 'id' | 'runSequence'>>()
  for (const message of messages) {
    if (message.role !== 'assistant' || message.runId === null || message.runSequence === null)
      continue
    const current = terminalByRun.get(message.runId)
    if (!current || current.runSequence === null || message.runSequence > current.runSequence)
      terminalByRun.set(message.runId, message)
  }
  const result = new Map<string, string>()
  for (const tool of tools) {
    if (!presentedQuestionIds.has(tool.id) || tool.questions === undefined) continue
    const terminal = terminalByRun.get(tool.runId)
    if (terminal) result.set(tool.id, terminal.id)
  }
  return result
}

/** The question cards that replace their run's terminal message, and the tool rows they defer. */
export function questionCards(
  tools: readonly ToolExecution[],
  terminalMessageIds: ReadonlyMap<string, string>,
): { questionByTerminalMessageId: ReadonlyMap<string, QuestionTool>; deferredQuestionIds: ReadonlySet<string> } {
  const questions = new Map<string, QuestionTool>()
  const deferred = new Set<string>()
  for (const tool of tools) {
    const terminalMessageId = terminalMessageIds.get(tool.id)
    if (!terminalMessageId || tool.questions === undefined) continue
    questions.set(terminalMessageId, tool as QuestionTool)
    deferred.add(tool.id)
  }
  return { questionByTerminalMessageId: questions, deferredQuestionIds: deferred }
}

/** What was entered for one question. `own`: where one choice is allowed, the typed text is the answer instead of it. */
export type QuestionEntry = { choices: string[]; text: string; own: boolean }
export const EMPTY_ENTRY: QuestionEntry = { choices: [], text: '', own: false }

/** What a skipped question's answer reads (UserQuestionAnswers.Skipped on the server). */
const SKIPPED = '(skipped)'
// A question is repeated for the reader, not for the record: the call has it in full.
const PROMPT_CHARACTERS = [200, 120, 60, 0]

const chosenLabels = (question: UserQuestion, entry: QuestionEntry): string[] => question.choices
  .filter((choice) => entry.choices.includes(choice.id)).map((choice) => choice.label)

/** One question's answer in words: the chosen labels, the typed text, or both; null while there is none. */
export function questionAnswer(question: UserQuestion, entry: QuestionEntry): string | null {
  const typed = entry.text.trim() || null
  if (question.choices.length === 0) return typed
  if (!question.allowMultiple) return entry.own ? typed : chosenLabels(question, entry)[0] ?? null
  const labels = chosenLabels(question, entry)
  return labels.length === 0 ? typed : labels.join('; ') + (typed === null ? '' : `; also: ${typed}`)
}

function oneLine(text: string, maximum: number): string {
  const line = text.replace(/\s+/g, ' ').trim()
  if (line.length <= maximum) return line
  // Never half of a character that takes two UTF-16 units.
  const end = (line.charCodeAt(maximum - 2) & 0xfc00) === 0xd800 ? maximum - 2 : maximum - 1
  return `${line.slice(0, end)}…`
}

const pairs = (prompts: readonly string[], answers: readonly (string | null)[], characters: number): string =>
  prompts.map((prompt, index) => {
    const number = prompts.length === 1 ? '' : index + 1
    return `${characters > 0 ? `Q${number}: ${oneLine(prompt, characters)}\n` : ''}A${number}: ${(answers[index] ?? SKIPPED).replaceAll('\n', '\n  ')}`
  }).join('\n')

/** Pairs each question with its answer, as UserQuestionAnswers.Compose on the server does (one fixture tests both). */
export function composeAnswers(prompts: readonly string[], answers: readonly (string | null)[], maximum = COMPOSER_MAX_LENGTH): string | null {
  for (const characters of PROMPT_CHARACTERS) {
    const text = pairs(prompts, answers, characters)
    if (text.length <= maximum) return text
  }
  return null
}

/** How many characters the answers alone are over what one message holds. */
export const answersExcess = (answers: readonly (string | null)[]): number =>
  Math.max(1, pairs(answers.map(() => ''), answers, 0).length - COMPOSER_MAX_LENGTH)

/**
 * The message that answers a call; null while nothing is answered, or when the answers are too long for one message.
 * A single question answered directly after it was asked (`direct`) is answered in the bare words; otherwise the
 * message names what each answer is for.
 */
export function answerMessage(questions: readonly UserQuestion[], entries: readonly QuestionEntry[], direct: boolean): string | null {
  const answers = questions.map((question, index) => questionAnswer(question, entries[index] ?? EMPTY_ENTRY))
  if (answers.every((answer) => answer === null)) return null
  if (questions.length > 1 || !direct) return composeAnswers(questions.map((question) => question.prompt), answers)
  const chosen = questions[0]!.allowMultiple && (entries[0]?.choices.length ?? 0) > 0
  const message = `${chosen ? 'Selected options: ' : ''}${answers[0]}`
  return message.length <= COMPOSER_MAX_LENGTH ? message : null
}
