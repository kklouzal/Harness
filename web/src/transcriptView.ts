import { createElement, Fragment, type ReactNode } from 'react'
import { insertCompactionBoundaries, orderedTranscriptItemsWithReasoning, type SequencedCompaction, type SequencedFailedRun, type SequencedMessage, type SequencedReasoning, type SequencedTool } from './transcript.ts'

export function transcriptNodes<
  Message extends SequencedMessage & { id: string },
  Tool extends SequencedTool & { id: string },
  Reasoning extends SequencedReasoning & { id: string },
  FailedRun extends SequencedFailedRun = SequencedFailedRun,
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

  return createElement(
    'div',
    { className: 'chat-history', 'data-transcript-history': true, role: 'log' },
    items.map((item) => item.kind === 'message'
      ? createElement(Fragment, { key: `message:${item.message.id}` }, renderMessage(item.message))
      : item.kind === 'tool'
        ? (() => {
            const key = groupKey(item.tool)
            if (renderedGroups.has(key)) return null
            renderedGroups.add(key)
            return createElement(
              Fragment,
              { key: `tool-group:${key}` },
              renderToolGroup(toolGroups.get(key) ?? [item.tool]),
            )
          })()
        : item.kind === 'reasoning'
          ? createElement(Fragment, { key: `reasoning:${item.reasoning.id}` }, renderReasoning(item.reasoning))
          : item.kind === 'failure'
            ? createElement(Fragment, { key: `failure:${item.run.id}` }, renderFailure(item.run))
            : createElement(Fragment, { key: `compaction:${item.compaction.id}` }, renderCompaction(item.compaction))),
  )
}
