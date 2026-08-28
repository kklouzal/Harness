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
  renderTool: (tool: Tool) => ReactNode,
  reasoning: Reasoning[] = [],
  renderReasoning: (reasoning: Reasoning) => ReactNode = () => null,
  failedRuns: FailedRun[] = [],
  renderFailure: (run: FailedRun) => ReactNode = () => null,
  compactions: Compaction[] = [],
  renderCompaction: (compaction: Compaction) => ReactNode = () => null,
): ReactNode {
  return createElement(
    'div',
    { className: 'chat-history', 'data-transcript-history': true, role: 'log' },
    insertCompactionBoundaries(
      orderedTranscriptItemsWithReasoning(messages, tools, reasoning, failedRuns),
      compactions,
    ).map((item) => item.kind === 'message'
      ? createElement(Fragment, { key: `message:${item.message.id}` }, renderMessage(item.message))
      : item.kind === 'tool'
        ? createElement(Fragment, { key: `tool:${item.tool.id}` }, renderTool(item.tool))
        : item.kind === 'reasoning'
          ? createElement(Fragment, { key: `reasoning:${item.reasoning.id}` }, renderReasoning(item.reasoning))
          : item.kind === 'failure'
            ? createElement(Fragment, { key: `failure:${item.run.id}` }, renderFailure(item.run))
            : createElement(Fragment, { key: `compaction:${item.compaction.id}` }, renderCompaction(item.compaction))),
  )
}
