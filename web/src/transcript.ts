export type SequencedMessage = {
  runId: string | null
  runSequence: number | null
  createdAt: string
}

export type SequencedTool = {
  runId: string
  runSequence: number
  startedAt: string
}
export type SequencedReasoning = { runId: string; runSequence: number; createdAt: string }

export type TranscriptItem<Message, Tool> =
  | { kind: 'message'; message: Message }
  | { kind: 'tool'; tool: Tool }

export function orderedTranscriptItems<
  Message extends SequencedMessage,
  Tool extends SequencedTool,
>(messages: Message[], tools: Tool[]): TranscriptItem<Message, Tool>[] {
  return [
    ...messages.map((message): TranscriptItem<Message, Tool> => ({ kind: 'message', message })),
    ...tools.map((tool): TranscriptItem<Message, Tool> => ({ kind: 'tool', tool })),
  ].sort((left, right) => {
    const leftRunId = left.kind === 'message' ? left.message.runId : left.tool.runId
    const rightRunId = right.kind === 'message' ? right.message.runId : right.tool.runId
    const leftSequence = left.kind === 'message' ? left.message.runSequence : left.tool.runSequence
    const rightSequence = right.kind === 'message' ? right.message.runSequence : right.tool.runSequence
    if (leftRunId !== null && leftRunId === rightRunId && leftSequence !== null && rightSequence !== null) {
      return leftSequence - rightSequence
    }
    const leftAt = left.kind === 'message' ? left.message.createdAt : left.tool.startedAt
    const rightAt = right.kind === 'message' ? right.message.createdAt : right.tool.startedAt
    return Date.parse(leftAt) - Date.parse(rightAt)
  })
}

export function orderedTranscriptItemsWithReasoning<
  Message extends SequencedMessage,
  Tool extends SequencedTool,
  Reasoning extends SequencedReasoning,
>(messages: Message[], tools: Tool[], reasoning: Reasoning[]) {
  const items: Array<TranscriptItem<Message, Tool> | { kind: 'reasoning'; reasoning: Reasoning }> = [
    ...orderedTranscriptItems(messages, tools),
    ...reasoning.map((item) => ({ kind: 'reasoning' as const, reasoning: item })),
  ]
  return items.sort((left, right) => {
    const value = (item: (typeof items)[number]) => item.kind === 'message' ? item.message : item.kind === 'tool' ? item.tool : item.reasoning
    const a = value(left); const b = value(right)
    if (a.runId && a.runId === b.runId && a.runSequence !== null && b.runSequence !== null)
      return a.runSequence - b.runSequence
    const at = (item: (typeof items)[number]) => item.kind === 'tool' ? item.tool.startedAt : item.kind === 'message' ? item.message.createdAt : item.reasoning.createdAt
    return Date.parse(at(left)) - Date.parse(at(right))
  })
}
