import { compareTimestamps } from './timestampOrder.ts'
export type SequencedMessage = {
  runId: string | null
  runSequence: number | null
  createdAt: string
}

export type SequencedTool = {
  runId: string
  runSequence: number
  providerTurnId?: string | null
  requestedAt: string
  startedAt?: string | null
}
export type SequencedReasoning = { runId: string; runSequence: number; createdAt: string }
export type SequencedRunError = {
  id: string
  status: 'queued' | 'running' | 'failed' | 'succeeded' | 'cancelled'
  createdAt: string
  completedAt: string | null
  error: string | null
}
export function hasTerminalRunError<T extends { status: string; error: string | null }>(
  run: T,
): run is T & { status: SequencedRunError['status'] } {
  return run.status === 'failed' ||
    ((run.status === 'succeeded' || run.status === 'cancelled') && run.error !== null)
}
export function hasRunDiagnostic<T extends { status: string; error: string | null; goalLedgerError?: string | null }>(
  run: T,
): run is T & { status: SequencedRunError['status'] } {
  return hasTerminalRunError(run) || Boolean(run.goalLedgerError)
}
export type SequencedCompaction = {
  id: string
  cutoffKind: 'ordinary_turn' | 'run' | 'provider_turn'
  cutoffSourceId: string
  createdAt: string
  active?: boolean
  activeKnown?: boolean
}

type TranscriptItem<Message, Tool> =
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
    const leftAt = left.kind === 'message' ? left.message.createdAt : left.tool.requestedAt
    const rightAt = right.kind === 'message' ? right.message.createdAt : right.tool.requestedAt
    return compareTimestamps(leftAt, rightAt)
  })
}

export function orderedTranscriptItemsWithReasoning<
  Message extends SequencedMessage,
  Tool extends SequencedTool,
  Reasoning extends SequencedReasoning,
  FailedRun extends SequencedRunError = SequencedRunError,
>(messages: Message[], tools: Tool[], reasoning: Reasoning[], failedRuns: FailedRun[] = []) {
  const items: Array<
    TranscriptItem<Message, Tool>
    | { kind: 'reasoning'; reasoning: Reasoning }
    | { kind: 'failure'; run: FailedRun }
  > = [
    ...orderedTranscriptItems(messages, tools),
    ...reasoning.map((item) => ({ kind: 'reasoning' as const, reasoning: item })),
    ...failedRuns.map((run) => ({ kind: 'failure' as const, run })),
  ]
  return items.sort((left, right) => {
    const runId = (item: (typeof items)[number]) => item.kind === 'failure'
      ? item.run.id
      : item.kind === 'message' ? item.message.runId : item.kind === 'tool' ? item.tool.runId : item.reasoning.runId
    const sequence = (item: (typeof items)[number]) => item.kind === 'failure'
      ? Number.MAX_SAFE_INTEGER
      : item.kind === 'message' ? item.message.runSequence : item.kind === 'tool' ? item.tool.runSequence : item.reasoning.runSequence
    const leftRunId = runId(left); const rightRunId = runId(right)
    const leftSequence = sequence(left); const rightSequence = sequence(right)
    if (leftRunId && leftRunId === rightRunId && leftSequence !== null && rightSequence !== null)
      return leftSequence - rightSequence
    const at = (item: (typeof items)[number]) => item.kind === 'failure'
      ? item.run.completedAt ?? item.run.createdAt
      : item.kind === 'tool' ? item.tool.requestedAt : item.kind === 'message' ? item.message.createdAt : item.reasoning.createdAt
    return compareTimestamps(at(left), at(right))
  })
}

export function insertCompactionBoundaries<
  Message extends SequencedMessage & { id: string },
  Tool extends SequencedTool & { id: string },
  Reasoning extends SequencedReasoning & { id: string },
  FailedRun extends SequencedRunError,
  Compaction extends SequencedCompaction,
>(
  items: Array<
    TranscriptItem<Message, Tool>
    | { kind: 'reasoning'; reasoning: Reasoning }
    | { kind: 'failure'; run: FailedRun }
  >,
  compactions: Compaction[],
): Array<
  TranscriptItem<Message, Tool>
  | { kind: 'reasoning'; reasoning: Reasoning }
  | { kind: 'failure'; run: FailedRun }
  | { kind: 'compaction'; compaction: Compaction }
> {
  const result: Array<
    TranscriptItem<Message, Tool>
    | { kind: 'reasoning'; reasoning: Reasoning }
    | { kind: 'failure'; run: FailedRun }
    | { kind: 'compaction'; compaction: Compaction }
  > = [...items]
  const runId = (item: (typeof result)[number]): string | null => item.kind === 'message'
    ? item.message.runId
    : item.kind === 'tool' ? item.tool.runId
      : item.kind === 'reasoning' ? item.reasoning.runId
        : item.kind === 'failure' ? item.run.id : null
  for (const compaction of [...compactions].sort((left, right) =>
    compareTimestamps(right.createdAt, left.createdAt) ||
    right.id.localeCompare(left.id))) {
    let anchor = -1
    for (let index = result.length - 1; index >= 0; index -= 1) {
      const item = result[index]
      if (!item) continue
      if (compaction.cutoffKind === 'run'
        ? runId(item) === compaction.cutoffSourceId
        : compaction.cutoffKind === 'provider_turn'
          ? item.kind === 'tool' && item.tool.providerTurnId === compaction.cutoffSourceId
          : item.kind === 'message' && item.message.id === compaction.cutoffSourceId) {
        anchor = index
        break
      }
    }
    if (anchor >= 0)
      result.splice(anchor + 1, 0, { kind: 'compaction', compaction })
    else if (compaction.active && compaction.activeKnown !== false)
      result.unshift({ kind: 'compaction', compaction })
  }
  return result
}
