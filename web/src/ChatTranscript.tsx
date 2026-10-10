import { memo } from 'react'
import type { ConversationCompaction, Message, ReasoningMessage, Run, ToolExecution } from './appTypes.ts'
import { MessageBody } from './messageBody.ts'
import { messageUsageLabel } from './messageUsage.ts'
import { hasTerminalRunError } from './transcript.ts'
import { renderTranscript, type TranscriptRow } from './transcriptView.ts'
import {
  AttachmentInlineMedia,
  ConversationCompactionBubble,
  ToolGroupBubble,
  UserQuestionCard,
  attachmentKindLabel,
  compactByteCount,
} from './AppPrimitives.tsx'

export type ChatTranscriptRow = TranscriptRow<Message, ToolExecution, ReasoningMessage, Run, ConversationCompaction>
export type QuestionTool = ToolExecution & { question: NonNullable<ToolExecution['question']> }

type ChatTranscriptProps = {
  rows: ChatTranscriptRow[]
  runs: Run[]
  questionByTerminalMessageId: ReadonlyMap<string, QuestionTool>
  activeQuestionId: string | null
  queuedQuestionIds: ReadonlySet<string>
  deferredQuestionIds: ReadonlySet<string>
  presentedQuestionIds: ReadonlySet<string>
  expandReasoningBlocks: boolean
  answerQuestion: (executionId: string, content: string) => boolean
  dismissQuestion: (executionId: string) => void
}

/**
 * The durable transcript window. Its props change only with durable history,
 * question state or the reasoning toggle, so streaming deltas, live activity and
 * composer edits in the chat owner skip this subtree entirely.
 */
export const ChatTranscript = memo(function ChatTranscript({
  rows, runs, questionByTerminalMessageId, activeQuestionId, queuedQuestionIds, deferredQuestionIds,
  presentedQuestionIds, expandReasoningBlocks, answerQuestion, dismissQuestion,
}: ChatTranscriptProps) {
  return renderTranscript(
    rows,
    (message) => {
      const usage = messageUsageLabel(message, runs)
      const questionTool = questionByTerminalMessageId.get(message.id)
      return questionTool ? (
        <UserQuestionCard
          contextLabel={usage}
          interaction={questionTool.id === activeQuestionId
            ? 'active'
            : queuedQuestionIds.has(questionTool.id) ? 'queued' : 'closed'}
          onAnswer={answerQuestion}
          onDismiss={dismissQuestion}
          timestamp={message.createdAt}
          tool={questionTool}
        />
      ) : <TranscriptMessage message={message} usage={usage} />
    },
    (tools) => (
      <ToolGroupBubble
        activeQuestionId={activeQuestionId}
        deferredQuestionIds={deferredQuestionIds}
        onQuestionAnswer={answerQuestion}
        presentedQuestionIds={presentedQuestionIds}
        queuedQuestionIds={queuedQuestionIds}
        tools={tools}
      />
    ),
    (reasoning) => <TranscriptReasoning content={reasoning.content} expand={expandReasoningBlocks} />,
    // Historical failures are not live alerts; the current run's failure is
    // announced once by the run-status line above the transcript.
    (run) => (
      <article className="run-failure">
        {hasTerminalRunError(run) && <>
        <div className="message-header">
          <strong>{run.status === 'failed' ? 'Run failed' : 'Run cleanup issue'}</strong>
          {run.completedAt && <time dateTime={run.completedAt}>{new Date(run.completedAt).toLocaleString()}</time>}
        </div>
        <p className="plain-message-body">{run.error ?? 'The run failed before it completed.'}</p>
        </>}
        {run.goalLedgerError && <>
          <strong>Goal analysis unavailable</strong>
          <p className="plain-message-body">{run.goalLedgerError}</p>
          <p className="plain-message-body">Goal guidance was unavailable at this boundary; conversation work can continue.</p>
        </>}
      </article>
    ),
    (compaction) => (
      <ConversationCompactionBubble compaction={compaction} boundary />
    ),
  )
})

/**
 * One durable message. SSE snapshots replace message objects with equal
 * decoded copies, so equality is by rendered value rather than identity; an
 * unchanged message never re-parses its markdown.
 */
const TranscriptMessage = memo(function TranscriptMessage({ message, usage }: { message: Message; usage: string | null }) {
  return (
    <article>
      <div className="message-header">
        <span className="message-label"><strong>{message.role}</strong>{usage && <span>{usage}</span>}</span>
        <time dateTime={message.createdAt}>{new Date(message.createdAt).toLocaleString()}</time>
      </div>
      <MessageBody content={message.content} kind={message.role === 'assistant' ? 'assistant' : 'plain'} />
      {(message.attachments?.length ?? 0) > 0 && (
        <ul className="message-attachments" aria-label="Message files">
          {message.attachments!.map((attachment) => (
            <li key={attachment.id}>
              <div className="attachment-item-main">
                <AttachmentInlineMedia attachment={attachment} />
                <span>
                  <strong>{attachment.fileName}</strong>
                  <small>{attachmentKindLabel(attachment.kind)} · {attachment.mediaType ?? 'type unknown'} · {compactByteCount(attachment.byteLength)} · {attachment.workspacePath}</small>
                </span>
              </div>
              <a
                aria-label={`Download ${attachment.fileName}`}
                download={attachment.fileName}
                href={`/api/attachments/${encodeURIComponent(attachment.id)}/content`}
              >
                Download
              </a>
            </li>
          ))}
        </ul>
      )}
    </article>
  )
}, (previous, next) => previous.usage === next.usage && renderedMessageEqual(previous.message, next.message))

/** Toggling expansion re-renders only reasoning rows, never message markdown. */
const TranscriptReasoning = memo(function TranscriptReasoning({ content, expand }: { content: string; expand: boolean }) {
  return (
    <article className="reasoning-bubble">
      <details open={expand ? true : undefined}>
        <summary>Reasoning</summary>
        <MessageBody content={content} kind="plain" />
      </details>
    </article>
  )
})

/** Exported for tests: every Message field that TranscriptMessage renders. */
export function renderedMessageEqual(left: Message, right: Message): boolean {
  if (left === right) return true
  if (left.id !== right.id || left.role !== right.role || left.content !== right.content
      || left.createdAt !== right.createdAt) return false
  const leftAttachments = left.attachments ?? [], rightAttachments = right.attachments ?? []
  if (leftAttachments.length !== rightAttachments.length) return false
  return leftAttachments.every((attachment, index) =>
    JSON.stringify(attachment) === JSON.stringify(rightAttachments[index]))
}
