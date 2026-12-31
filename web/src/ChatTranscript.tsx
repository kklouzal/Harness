import { memo, useEffect, useMemo, useState } from 'react'
import { ContextInjectionCard, ContextInputSpanCard } from './ContextInjectionCards.tsx'
import { injectionsStatusText, placeInjections, type ContextInjectionState } from './contextInjections.ts'
import { COMPOSER_MAX_LENGTH } from './appState.ts'
import type { ConversationCompaction, Message, ReasoningMessage, Run, ToolExecution } from './appTypes.ts'
import { utf8ByteLength, type ContentLoader } from './contentLoader.ts'
import type { ToolOutput } from './toolOutput.ts'
import type { CompactionText } from './compactionText.ts'
import { MessageBody } from './messageBody.ts'
import { MessageSkills } from './MessageSkills.tsx'
import { messageUsageLabel } from './messageUsage.ts'
import { cronResultJobId, harnessNoticeLabel, hasTerminalRunError, isStepLimitedRun, terminalRunErrorTitle } from './transcript.ts'
import { openCronHistory } from './cronHistoryLink.ts'
import { isRewoundRow, renderTranscript, rewoundRunIds, type TranscriptElementCache, type TranscriptRow } from './transcriptView.ts'
import { renderedMessageEqual } from './transcriptMessageEquality.ts'
import { isEditableTurnMessage } from './turnEdit.ts'
import { isBranchableMessage } from './conversationBranch.ts'
import type { QuestionTool } from './askUser.ts'
import { SubagentLink, type SubagentLinks } from './SubagentLink.tsx'
import { sessionResourceUrl } from './sessionTransport.ts'
import type { McpResourceLinkActions } from './McpResourceLinks.tsx'
import { subagentReportIds } from './subagents.ts'
import {
  AttachmentInlineMedia,
  ConversationCompactionBubble,
  LoadedContentStatus,
  ToolGroupBubble,
  UserQuestionCard,
  type QuestionAction,
  assistantInitial,
  attachmentKindLabel,
  useLoadedContent,
} from './AppPrimitives.tsx'
import { compactByteCount } from './byteCount.ts'
import { formatDateTime } from './dateTime.ts'
import { CopyButton } from './CopyButton.ts'
import { placeChatter, transcriptRowTime, useChannelChatter, type ChatterSource } from './channelChatter.ts'
import { chatterInterleave } from './ChannelChatter.tsx'

type ChatTranscriptRow = TranscriptRow<Message, ToolExecution, ReasoningMessage, Run, ConversationCompaction>

type ChatTranscriptProps = {
  rows: ChatTranscriptRow[]
  runs: Run[]
  questionByTerminalMessageId: ReadonlyMap<string, QuestionTool>
  activeQuestionId: string | null
  queuedQuestionIds: ReadonlySet<string>
  deferredQuestionIds: ReadonlySet<string>
  presentedQuestionIds: ReadonlySet<string>
  expandReasoningBlocks: boolean
  expandTools: boolean
  /** The conversation's recorded injections while Show Injections is on; null while it is off. */
  injections?: ContextInjectionState | null
  /** Reads reasoning text when a row without it opens; stable for the conversation's lifetime. */
  reasoningContent: ContentLoader<string> | null
  /** Reads tool output when a row listed without it opens; stable for the conversation's lifetime. */
  toolOutput: ContentLoader<ToolOutput> | null
  /** Reads a summary's text when its divider opens; stable for the conversation's lifetime. */
  compactionText: ContentLoader<CompactionText> | null
  answerQuestion: (executionId: string, content: string) => boolean
  dismissQuestion: ((executionId: string) => Promise<void>) | undefined
  /** A one-step answer for one question (a coding conversation's Switch to Build); memoized by the owner. */
  questionAction: QuestionAction | null
  /** The conversation's agent, which labels assistant messages; null shows the role. */
  assistantName: string | null
  /** Edit and resend a turn's user message; null while editing is not possible (active work). */
  editTurn: ((message: Message) => void) | null
  /** Branch from a settled message into a new chat, done when that is open or refused; null where it is not possible. */
  branchFrom: ((message: Message) => Promise<void>) | null
  /** The turn that still runs or waits: its messages offer no Branch. */
  unsettledRunId?: string | null
  /** "Open subagent" on subagent controls and reports; null where none can be opened (a child's own transcript). */
  subagentLinks: SubagentLinks | null
  /** "Attach" on resource links of MCP tool receipts; null where nothing can be staged. */
  mcpResourceLinks: McpResourceLinkActions | null
  /** The conversation's channel chatter while Show channel chatter is on in a conversation that has it; null otherwise.
   * Read here, so a live item renders this transcript, not the chat owner. */
  chatter?: ChatterSource | null
  /** Older rows than `rows` exist and are not shown: chatter before the first row is not shown either. */
  olderRowsHidden?: boolean
}

/**
 * The durable transcript window. Its props change only with durable history,
 * question state or the reasoning toggle, so streaming deltas, live activity and
 * composer edits in the chat owner skip this subtree entirely.
 */
export const ChatTranscript = memo(function ChatTranscript({
  rows, runs, questionByTerminalMessageId, activeQuestionId, queuedQuestionIds, deferredQuestionIds,
  presentedQuestionIds, expandReasoningBlocks, expandTools, reasoningContent, toolOutput, compactionText, answerQuestion, dismissQuestion, questionAction, assistantName,
  editTurn, branchFrom, unsettledRunId = null, subagentLinks, mcpResourceLinks, injections = null, chatter = null, olderRowsHidden = false,
}: ChatTranscriptProps) {
  const chatterView = useChannelChatter(chatter)
  const chatterItems = chatterView?.items
  const chatterPlacement = useMemo(() => chatterItems ? placeChatter(rows, transcriptRowTime, chatterItems, olderRowsHidden) : null,
    [chatterItems, olderRowsHidden, rows])
  const runsById = useMemo(() => new Map(runs.map((run) => [run.id, run])), [runs])
  // The generate_audio clips this window plays at their calls (ToolGroupBubble): the messages they are published on do not
  // repeat them. Keyed by their ids, so only a newly finished call or a moved window changes it.
  const inlineClipKey = rows.flatMap((row) => row.kind === 'tool-group'
    ? row.tools.filter((tool) => tool.providerToolName === 'generate_audio' && tool.status === 'succeeded').map((tool) => tool.id)
    : []).join(',')
  const inlineClips = useMemo((): ReadonlySet<string> => new Set(inlineClipKey ? inlineClipKey.split(',') : []), [inlineClipKey])
  // Every prop except `rows` is a renderer input: row elements are reused only while all
  // of them are unchanged, so moving the history window re-renders only rows it adds.
  const placement = useMemo(() => injections ? placeInjections(rows, injections.injections, injections.inputSpans) : null, [injections, rows])
  const elements = useMemo((): TranscriptElementCache => new Map(), [
    placement,
    runsById, questionByTerminalMessageId, activeQuestionId, queuedQuestionIds, deferredQuestionIds,
    presentedQuestionIds, expandReasoningBlocks, expandTools, reasoningContent, toolOutput, compactionText, answerQuestion, dismissQuestion, questionAction, assistantName,
    editTurn, branchFrom, unsettledRunId, subagentLinks, mcpResourceLinks, inlineClips,
  ])
  const rewoundRuns = useMemo(() => rewoundRunIds(rows), [rows])
  const injectionsStatus = injections ? injectionsStatusText(injections) : null
  return renderTranscript(
    rows,
    (message) => {
      const usage = messageUsageLabel(message, runsById)
      const questionTool = questionByTerminalMessageId.get(message.id)
      return questionTool ? (
        <UserQuestionCard
          key={questionTool.id}
          action={questionAction}
          contextLabel={usage}
          interaction={questionTool.id === activeQuestionId
            ? 'active'
            : queuedQuestionIds.has(questionTool.id) ? 'queued' : 'closed'}
          onAnswer={answerQuestion}
          onDismiss={dismissQuestion}
          timestamp={message.createdAt}
          tool={questionTool}
        />
      ) : <TranscriptMessage assistantName={assistantName} inlineClips={inlineClips} message={message} usage={usage}
        notice={harnessNoticeLabel(message, message.runId === null ? null : runsById.get(message.runId))}
        onEdit={editTurn && isEditableTurnMessage(message) && message.content.length <= COMPOSER_MAX_LENGTH ? editTurn : null}
        onBranch={branchFrom && isBranchableMessage(message, unsettledRunId) ? branchFrom : null} subagentLinks={subagentLinks} />
    },
    (tools) => (
      <ToolGroupBubble
        activeQuestionId={activeQuestionId}
        deferredQuestionIds={deferredQuestionIds}
        expandTools={expandTools}
        mcpResourceLinks={mcpResourceLinks}
        onQuestionAnswer={answerQuestion}
        outputLoader={toolOutput}
        questionAction={questionAction}
        presentedQuestionIds={presentedQuestionIds}
        queuedQuestionIds={queuedQuestionIds}
        subagentLinks={subagentLinks}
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
          <strong>{terminalRunErrorTitle(run.status)}</strong>
          {run.completedAt && <time dateTime={run.completedAt}>{formatDateTime(run.completedAt)}</time>}
        </div>
        <p className="plain-message-body">{run.error ?? 'The run failed before it completed.'}</p>
        </>}
        {isStepLimitedRun(run) && <>
          <strong>Step limit reached</strong>
          <p className="plain-message-body">This run used the agent’s maximum number of provider calls. Its last reply was asked to summarize the status and next steps; tools in that reply did not run. Send a message to continue.</p>
        </>}
      </article>
    ),
    (compaction) => (
      <ConversationCompactionBubble compaction={compaction} text={compactionText} />
    ),
    elements,
    (row) => isRewoundRow(row, rewoundRuns),
    placement ? (key) => {
      const before = placement.before.get(key), after = placement.after.get(key), spans = placement.spans.get(key)
      if (!before && !after && !spans) return null
      return {
        before: before?.map((injection) => <ContextInjectionCard injection={injection} key={injection.id} />),
        after: <>
          {spans?.map((span, index) => <ContextInputSpanCard key={index} span={span} />)}
          {after?.map((injection) => <ContextInjectionCard injection={injection} key={injection.id} />)}
        </>,
      }
    } : undefined,
    injections && (injections.error || placement?.unplaced.length || injectionsStatus) ? <div className="context-injection-outside" data-transcript-key="injections:outside" key="injections:outside">
      {injections.error && <p className="error" role="alert">Injections could not be read: {injections.error}</p>}
      {injectionsStatus && <p role="status">{injectionsStatus}</p>}
      {placement && placement.unplaced.length > 0 && <details>
        <summary>{placement.unplaced.length} {placement.unplaced.length === 1 ? 'injection' : 'injections'} from earlier history or outside any loaded message</summary>
        {placement.unplaced.map((injection) => <ContextInjectionCard injection={injection} key={injection.id} />)}
      </details>}
    </div> : null,
    chatterPlacement && chatterView ? chatterInterleave(chatterPlacement, chatterView) : null,
  )
})

/** Under a scheduled job's result: its Run history in Cron (every run's full transcript). */
function CronHistoryLink({ jobId }: { jobId: string }) {
  const [state, setState] = useState<'idle' | 'opening' | 'gone'>('idle')
  return (
    <div className="subagent-link">
      <button className="secondary-button" disabled={state === 'opening'} type="button" onClick={() => {
        setState('opening')
        void openCronHistory(jobId).then((opened) => setState(opened ? 'idle' : 'gone'))
      }}>Open run history</button>
      {state === 'gone' && <small role="status">This job no longer exists, or its history could not be opened.</small>}
    </div>
  )
}

/** An input Harness wrote with more than this in it (whole subagent reports) shows its start until it is opened. */
const COLLAPSED_INPUT_CHARACTERS = 4_000
const INPUT_PREVIEW_CHARACTERS = 1_500

function LongInputBody({ content }: { content: string }) {
  const [expanded, setExpanded] = useState(false)
  return <>
    <MessageBody content={expanded ? content : `${content.slice(0, INPUT_PREVIEW_CHARACTERS)}…`} kind="plain" />
    <button aria-expanded={expanded} className="secondary-button message-expand" onClick={() => setExpanded((value) => !value)} type="button">
      {expanded ? 'Show less' : `Show all ${content.length.toLocaleString()} characters`}</button>
  </>
}

/** Copying a long history takes seconds. The button says so and stays, so the keyboard keeps its place when that fails. */
function BranchButton({ message, onBranch }: { message: Message; onBranch: (message: Message) => Promise<void> }) {
  const [branching, setBranching] = useState(false)
  const reply = message.role === 'assistant'
  return <button aria-disabled={branching || undefined} aria-label={branching ? undefined : reply ? 'Branch from this reply' : 'Branch from this message'}
    className="message-branch" type="button" onClick={async () => {
      if (branching) return
      setBranching(true)
      try { await onBranch(message) } finally { setBranching(false) }
    }} title={reply ? 'Continue from the end of this turn in a new chat. This one stays as it is.'
      : 'Go on from just before this message in a new chat, with its text ready to change. This one stays as it is.'}>{branching ? 'Branching…' : 'Branch'}</button>
}

/**
 * One durable message. SSE snapshots replace message objects with equal
 * decoded copies, so equality is by rendered value rather than identity; an
 * unchanged message never re-parses its markdown.
 */
const TranscriptMessage = memo(function TranscriptMessage({ message, usage, assistantName, onEdit, onBranch, subagentLinks, inlineClips, notice }: {
  message: Message
  /** Set when this is the opening message of a turn Harness started itself (transcript.ts harnessNoticeLabel): the
   * message is labelled as Harness's notice, not something the user typed, and offers no Edit or Branch. */
  notice: string | null
  /** Tool calls whose clip the transcript shows at the call: left out of this message's files. */
  inlineClips: ReadonlySet<string>
  usage: string | null
  assistantName: string | null
  onEdit: ((message: Message) => void) | null
  onBranch: ((message: Message) => Promise<void>) | null
  subagentLinks: SubagentLinks | null
}) {
  // A wake turn's input carries the reports of the subagents it resumes the parent for.
  const reports = useMemo(() => subagentLinks && message.role === 'user' ? subagentReportIds(message.content) : [],
    [message.content, message.role, subagentLinks])
  // A delivered cron result (a notice of a wake run, never a person's text that happens to open the same way) links to its job.
  const cronJobId = notice ? cronResultJobId(message) : null
  const attachments = useMemo(() => (message.attachments ?? []).filter((attachment) =>
    !attachment.sourceToolExecutionId || !inlineClips.has(attachment.sourceToolExecutionId)), [message.attachments, inlineClips])
  const author = notice ? `Harness · ${notice}` : message.role === 'assistant' && assistantName ? assistantName : message.role
  const time = formatDateTime(message.createdAt)
  return (
    <article data-origin={notice ? 'harness' : undefined} data-role={message.role}>
      <div className="message-header">
        <div className="message-label">
          <h3 aria-label={`${author}, ${time}`}><strong data-initial={message.role === 'assistant' ? assistantInitial(assistantName) : undefined}>{author}</strong></h3>
          {usage && <span>{usage}</span>}
        </div>
        <span className="message-actions">
        {message.content && <CopyButton className="message-copy" label={message.role === 'assistant' ? 'Copy reply as Markdown' : 'Copy message'} text={() => message.content} />}
        {onEdit && !notice && <button className="message-edit" onClick={() => onEdit(message)} type="button"
          title="Edit this message and send it again; it and everything after it are hidden.">Edit</button>}
        {onBranch && !notice && <BranchButton message={message} onBranch={onBranch} />}
        </span>
        <time dateTime={message.createdAt}>{time}</time>
      </div>
      {message.role === 'user' && (notice || reports.length > 0) && message.content.length > COLLAPSED_INPUT_CHARACTERS
        ? <LongInputBody content={message.content} />
        : <MessageBody content={message.content} kind={message.role === 'assistant' ? 'message' : 'plain'} />}
      {cronJobId && <CronHistoryLink jobId={cronJobId} />}
      {subagentLinks && reports.length > 0 && <SubagentLink label={reports.length === 1 ? 'Open subagent' : 'Open reporting subagents'}
        links={subagentLinks} selector={{ subagentIds: reports }} />}
      {message.role === 'user' && <MessageSkills skills={message.skills} />}
      {attachments.length > 0 && (
        <ul className="message-attachments" aria-label="Message files">
          {attachments.map((attachment) => (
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
                href={sessionResourceUrl(`/api/attachments/${encodeURIComponent(attachment.id)}/content`)}
              >
                Download
              </a>
            </li>
          ))}
        </ul>
      )}
    </article>
  )
}, (previous, next) => previous.usage === next.usage && previous.assistantName === next.assistantName
  && previous.notice === next.notice && previous.inlineClips === next.inlineClips
  && previous.onEdit === next.onEdit && previous.onBranch === next.onBranch && previous.subagentLinks === next.subagentLinks
  && renderedMessageEqual(previous.message, next.message))

/**
 * One durable reasoning row. Text that arrived with the row renders directly; otherwise it
 * is read through the conversation's loader only once the row is open (by the user or by
 * "Expand Reasoning"), so collapsed history holds sizes, not text. Toggling
 * expansion re-renders only reasoning rows, never message markdown.
 */
const TranscriptReasoning = memo(function TranscriptReasoning({ id, content, contentBytes, expand, loader }: {
  id: string
  content: string | undefined
  contentBytes: number | undefined
  expand: boolean
  loader: ContentLoader<string> | null
}) {
  const [userOpen, setUserOpen] = useState(false)
  const open = expand || userOpen
  const wanted = open && content === undefined ? id : null
  const state = useLoadedContent(loader, wanted)
  useEffect(() => {
    if (wanted !== null) loader?.request(wanted)
  }, [loader, wanted])
  const text = content ?? (state?.status === 'loaded' ? state.value : undefined)
  const loading = wanted !== null && (state === undefined || state.status === 'loading')
  return (
    <article className="reasoning-bubble" aria-busy={loading || undefined}>
      <details open={expand ? true : undefined} onToggle={(event) => setUserOpen(event.currentTarget.open)}>
        <summary>Reasoning <span>{compactByteCount(contentBytes ?? utf8ByteLength(content ?? ''))}</span></summary>
        {open && (text !== undefined ? <MessageBody content={text} kind="plain" />
          : <LoadedContentStatus noun="reasoning" retry={() => loader?.retry(id)} state={state} />)}
      </details>
    </article>
  )
})
