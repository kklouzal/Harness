import { memo, useCallback, useEffect, useMemo, useState, useSyncExternalStore } from 'react'
import type { ConversationCompaction, Message, ReasoningMessage, Run, ToolExecution } from './appTypes.ts'
import { utf8ByteLength, type ReasoningContentLoader } from './reasoningContent.ts'
import { MessageBody } from './messageBody.ts'
import { messageUsageLabel } from './messageUsage.ts'
import { hasTerminalRunError } from './transcript.ts'
import { renderTranscript, type TranscriptElementCache, type TranscriptRow } from './transcriptView.ts'
import { renderedMessageEqual } from './transcriptMessageEquality.ts'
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
  /** Reads reasoning text when a row without it opens; stable for the conversation's lifetime. */
  reasoningContent: ReasoningContentLoader | null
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
  presentedQuestionIds, expandReasoningBlocks, reasoningContent, answerQuestion, dismissQuestion,
}: ChatTranscriptProps) {
  const runsById = useMemo(() => new Map(runs.map((run) => [run.id, run])), [runs])
  // Every prop except `rows` is a renderer input: row elements are reused only while all
  // of them are unchanged, so moving the history window re-renders only rows it adds.
  const elements = useMemo((): TranscriptElementCache => new Map(), [
    runsById, questionByTerminalMessageId, activeQuestionId, queuedQuestionIds, deferredQuestionIds,
    presentedQuestionIds, expandReasoningBlocks, reasoningContent, answerQuestion, dismissQuestion,
  ])
  return renderTranscript(
    rows,
    (message) => {
      const usage = messageUsageLabel(message, runsById)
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
    (reasoning) => (
      <TranscriptReasoning
        content={reasoning.content}
        contentBytes={reasoning.contentBytes}
        expand={expandReasoningBlocks}
        id={reasoning.id}
        loader={reasoningContent}
      />
    ),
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
    elements,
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

const noSubscription = () => () => {}

/** The loader state of a row's text while it is wanted; undefined otherwise. */
function useReasoningContent(loader: ReasoningContentLoader | null, id: string | null) {
  const subscribe = useCallback(
    (listener: () => void) => loader && id !== null ? loader.subscribe(id, listener) : noSubscription(),
    [loader, id],
  )
  return useSyncExternalStore(subscribe, () => loader && id !== null ? loader.get(id) : undefined)
}

/**
 * One durable reasoning row. Text that arrived with the row renders directly; otherwise it
 * is read through the conversation's loader only once the row is open (by the user or by
 * "Expand Reasoning Blocks"), so collapsed history holds sizes, not text. Toggling
 * expansion re-renders only reasoning rows, never message markdown.
 */
const TranscriptReasoning = memo(function TranscriptReasoning({ id, content, contentBytes, expand, loader }: {
  id: string
  content: string | undefined
  contentBytes: number | undefined
  expand: boolean
  loader: ReasoningContentLoader | null
}) {
  const [userOpen, setUserOpen] = useState(false)
  const open = expand || userOpen
  const wanted = open && content === undefined ? id : null
  const state = useReasoningContent(loader, wanted)
  useEffect(() => {
    if (wanted !== null) loader?.request(wanted)
  }, [loader, wanted])
  const text = content ?? (state?.status === 'loaded' ? state.content : undefined)
  const loading = wanted !== null && (state === undefined || state.status === 'loading')
  return (
    <article className="reasoning-bubble" aria-busy={loading || undefined}>
      <details open={expand ? true : undefined} onToggle={(event) => setUserOpen(event.currentTarget.open)}>
        <summary>Reasoning <span>{compactByteCount(contentBytes ?? utf8ByteLength(content ?? ''))}</span></summary>
        {open && (text !== undefined ? <MessageBody content={text} kind="plain" />
          : state?.status === 'missing' ? <p className="reasoning-status">This reasoning is no longer available.</p>
            : state?.status === 'failed' ? (
              <p className="reasoning-status">
                Could not load this reasoning ({state.error}).{' '}
                <button aria-label="Retry loading reasoning" className="secondary-button" onClick={() => loader?.retry(id)} type="button">Retry</button>
              </p>
            ) : <p className="reasoning-status">Loading reasoning…</p>)}
      </details>
    </article>
  )
})
