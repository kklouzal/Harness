import { createElement, Fragment, type ReactNode } from 'react'
import { orderedTranscriptItems, type SequencedMessage, type SequencedTool } from './transcript.ts'

export function transcriptNodes<
  Message extends SequencedMessage & { id: string },
  Tool extends SequencedTool & { id: string },
>(
  messages: Message[],
  tools: Tool[],
  renderMessage: (message: Message) => ReactNode,
  renderTool: (tool: Tool) => ReactNode,
): ReactNode {
  return createElement(
    'div',
    { className: 'chat-history', 'data-transcript-history': true, role: 'log' },
    orderedTranscriptItems(messages, tools).map((item) => item.kind === 'message'
      ? createElement(Fragment, { key: `message:${item.message.id}` }, renderMessage(item.message))
      : createElement(Fragment, { key: `tool:${item.tool.id}` }, renderTool(item.tool))),
  )
}
