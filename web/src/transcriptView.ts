import { createElement, type ReactNode } from 'react'
import { insertCompactionBoundaries, orderedTranscriptItemsWithReasoning, type SequencedCompaction, type SequencedRunError, type SequencedMessage, type SequencedReasoning, type SequencedTool } from './transcript.ts'

export type TranscriptRow<Message, Tool, Reasoning, FailedRun, Compaction> =
  | { kind: 'message'; key: string; message: Message }
  | { kind: 'tool-group'; key: string; tools: Tool[] }
  | { kind: 'reasoning'; key: string; reasoning: Reasoning }
  | { kind: 'failure'; key: string; run: FailedRun }
  | { kind: 'compaction'; key: string; compaction: Compaction }

export function prepareTranscript<
  Message extends SequencedMessage & { id: string },
  Tool extends SequencedTool & { id: string },
  Reasoning extends SequencedReasoning & { id: string },
  FailedRun extends SequencedRunError = SequencedRunError,
  Compaction extends SequencedCompaction = SequencedCompaction,
>(
  messages: Message[],
  tools: Tool[],
  reasoning: Reasoning[] = [],
  failedRuns: FailedRun[] = [],
  compactions: Compaction[] = [],
): TranscriptRow<Message, Tool, Reasoning, FailedRun, Compaction>[] {
  const items = insertCompactionBoundaries(
    orderedTranscriptItemsWithReasoning(messages, tools, reasoning, failedRuns),
    compactions,
  )
  const groupKey = (tool: Tool) => tool.providerTurnId
    ? `${tool.runId}:${tool.providerTurnId}`
    : `${tool.runId}:execution:${tool.id}`
  const toolGroups = new Map<string, Tool[]>()
  for (const item of items) {
    if (item.kind !== 'tool') continue
    const key = groupKey(item.tool)
    const group = toolGroups.get(key)
    if (group) group.push(item.tool)
    else toolGroups.set(key, [item.tool])
  }
  const renderedGroups = new Set<string>()

  const rows: TranscriptRow<Message, Tool, Reasoning, FailedRun, Compaction>[] = []
  for (const item of items) {
    if (item.kind === 'tool') {
      const key = groupKey(item.tool)
      if (renderedGroups.has(key)) continue
      renderedGroups.add(key)
      rows.push({ kind: 'tool-group', key: `tool-group:${key}`, tools: toolGroups.get(key)! })
    } else {
      const id = item.kind === 'message' ? item.message.id
        : item.kind === 'reasoning' ? item.reasoning.id
          : item.kind === 'failure' ? item.run.id : item.compaction.id
      rows.push({ ...item, key: `${item.kind}:${id}` })
    }
  }
  return rows
}

/** Render only the prepared rows supplied; omitted history never constructs rich content. */
export function renderTranscript<Message, Tool, Reasoning, FailedRun, Compaction>(
  rows: TranscriptRow<Message, Tool, Reasoning, FailedRun, Compaction>[],
  renderMessage: (message: Message) => ReactNode,
  renderToolGroup: (tools: Tool[]) => ReactNode,
  renderReasoning: (reasoning: Reasoning) => ReactNode = () => null,
  renderFailure: (run: FailedRun) => ReactNode = () => null,
  renderCompaction: (compaction: Compaction) => ReactNode = () => null,
): ReactNode {
  return createElement(
    'div',
    { className: 'chat-history', 'data-transcript-history': true, role: 'log' },
    rows.map((row) => createElement(
      'div',
      { key: row.key, 'data-transcript-key': row.key },
      row.kind === 'message' ? renderMessage(row.message)
        : row.kind === 'tool-group' ? renderToolGroup(row.tools)
          : row.kind === 'reasoning' ? renderReasoning(row.reasoning)
            : row.kind === 'failure' ? renderFailure(row.run) : renderCompaction(row.compaction),
    )),
  )
}

export function transcriptNodes<
  Message extends SequencedMessage & { id: string },
  Tool extends SequencedTool & { id: string },
  Reasoning extends SequencedReasoning & { id: string },
  FailedRun extends SequencedRunError = SequencedRunError,
  Compaction extends SequencedCompaction = SequencedCompaction,
>(
  messages: Message[],
  tools: Tool[],
  renderMessage: (message: Message) => ReactNode,
  renderToolGroup: (tools: Tool[]) => ReactNode,
  reasoning: Reasoning[] = [],
  renderReasoning: (reasoning: Reasoning) => ReactNode = () => null,
  failedRuns: FailedRun[] = [],
  renderFailure: (run: FailedRun) => ReactNode = () => null,
  compactions: Compaction[] = [],
  renderCompaction: (compaction: Compaction) => ReactNode = () => null,
): ReactNode {
  return renderTranscript(
    prepareTranscript(messages, tools, reasoning, failedRuns, compactions),
    renderMessage, renderToolGroup, renderReasoning, renderFailure, renderCompaction,
  )
}
