import type { Message, Run, ToolExecution, UserQuestion } from './appTypes.ts'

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
    .filter((tool) => succeededRuns.has(tool.runId) && tool.question !== null)
    .map((tool) => tool.id))
}

export function activeQuestionExecutionId(
  tools: readonly ToolExecution[],
  runs: readonly Run[],
  messages: readonly Pick<Message, 'role' | 'runId' | 'createdAt'>[] = [],
): string | null {
  const latestRun = runs.reduce<Run | null>((latest, run) => {
    if (!latest) return run
    const createdDifference = Date.parse(run.createdAt) - Date.parse(latest.createdAt)
    return createdDifference > 0 || createdDifference === 0 && run.id.localeCompare(latest.id) > 0
      ? run
      : latest
  }, null)
  if (!latestRun || latestRun.status !== 'succeeded') return null

  const lastTool = tools.reduce<ToolExecution | null>((latest, tool) => {
    if (tool.runId !== latestRun.id || tool.status !== 'succeeded') return latest
    return !latest || isLaterTool(tool, latest) ? tool : latest
  }, null)
  if (lastTool === null || lastTool.question === null) return null
  const runCreatedAt = Date.parse(latestRun.createdAt)
  const hasLaterStandaloneAnswer = messages.some((message) =>
    message.role === 'user' && message.runId !== latestRun.id &&
    Date.parse(message.createdAt) > runCreatedAt)
  return hasLaterStandaloneAnswer ? null : lastTool.id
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
    if (!presentedQuestionIds.has(tool.id) || tool.question === null) continue
    const terminal = terminalByRun.get(tool.runId)
    if (terminal) result.set(tool.id, terminal.id)
  }
  return result
}

export function userQuestionAnswer(
  question: UserQuestion,
  selectedIds: readonly string[],
  customResponse: string,
): string | null {
  const custom = customResponse.trim()
  if (custom) {
    return question.allowCustomResponse && selectedIds.length === 0 ? custom : null
  }
  const uniqueIds = [...new Set(selectedIds)]
  if (uniqueIds.length === 0 || !question.allowMultiple && uniqueIds.length !== 1) return null
  const choices = uniqueIds.map((id) => question.choices.find((choice) => choice.id === id))
  if (choices.some((choice) => choice === undefined)) return null
  const labels = choices.map((choice) => choice!.label)
  return question.allowMultiple ? `Selected options: ${labels.join('; ')}` : labels[0]!
}
