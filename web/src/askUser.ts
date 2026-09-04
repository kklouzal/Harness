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
  pendingExecutionId: string | null,
): string | null {
  if (pendingExecutionId === null) return null
  const tool = tools.find((candidate) => candidate.id === pendingExecutionId)
  return tool?.status === 'succeeded' && tool.question !== null ? tool.id : null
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
