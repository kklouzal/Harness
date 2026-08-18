import { createElement, Fragment, type ReactNode } from 'react'
import { orderedTranscriptItemsWithReasoning, type SequencedFailedRun, type SequencedMessage, type SequencedReasoning, type SequencedTool } from './transcript.ts'

export function transcriptNodes<
  Message extends SequencedMessage & { id: string },
  Tool extends SequencedTool & { id: string },
  Reasoning extends SequencedReasoning & { id: string },
  FailedRun extends SequencedFailedRun = SequencedFailedRun,
>(
  messages: Message[],
  tools: Tool[],
  renderMessage: (message: Message) => ReactNode,
  renderTool: (tool: Tool) => ReactNode,
  reasoning: Reasoning[] = [],
  renderReasoning: (reasoning: Reasoning) => ReactNode = () => null,
  failedRuns: FailedRun[] = [],
  renderFailure: (run: FailedRun) => ReactNode = () => null,
): ReactNode {
  return createElement(
    'div',
    { className: 'chat-history', 'data-transcript-history': true, role: 'log' },
    orderedTranscriptItemsWithReasoning(messages, tools, reasoning, failedRuns).map((item) => item.kind === 'message'
      ? createElement(Fragment, { key: `message:${item.message.id}` }, renderMessage(item.message))
      : item.kind === 'tool'
        ? createElement(Fragment, { key: `tool:${item.tool.id}` }, renderTool(item.tool))
        : item.kind === 'reasoning'
          ? createElement(Fragment, { key: `reasoning:${item.reasoning.id}` }, renderReasoning(item.reasoning))
          : createElement(Fragment, { key: `failure:${item.run.id}` }, renderFailure(item.run))),
  )
}
