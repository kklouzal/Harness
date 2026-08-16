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
