import { type ReactNode, useEffect, useRef, useState } from 'react'
import {
  isRecentToolCompletion,
  isTerminalToolStatus,
  toolBubblePresentation,
  toolGroupPresentation,
  type LiveToolCallStart,
} from './appState.ts'
import { MessageBody } from './messageBody.ts'
import type { Attachment, ConversationCompaction, ToolExecution } from './appTypes.ts'
import { workspaceClasses, type WorkspaceViewId } from './viewArchitecture.ts'

function compactTokenCount(value: number): string {
  return new Intl.NumberFormat(undefined, { notation: 'compact', maximumFractionDigits: 1 })
    .format(value)
}

export function compactByteCount(bytes: number): string {
  if (bytes < 1_024) return `${bytes.toLocaleString()} B`
  if (bytes < 1_048_576) return `${(bytes / 1_024).toFixed(bytes < 10_240 ? 1 : 0)} KiB`
  if (bytes < 1_073_741_824) return `${(bytes / 1_048_576).toFixed(1)} MiB`
  return `${(bytes / 1_073_741_824).toFixed(2)} GiB`
}

function compactionUsage(
  usage: number | null,
  maximum: number | null,
  unit: ConversationCompaction['contextUsageUnit'],
): string {
  if (usage === null) return 'usage unavailable'
  const formatted = unit === 'tokens'
    ? `${compactTokenCount(usage)} tokens`
    : `${compactByteCount(usage)} transcript data`
  if (maximum === null) return formatted
  const percentage = usage / maximum * 100
  const formattedMaximum = unit === 'tokens'
    ? `${compactTokenCount(maximum)} tokens`
    : compactByteCount(maximum)
  return `${formatted} / ${formattedMaximum} (${percentage.toFixed(1)}%)`
}

function compactionDuration(compaction: ConversationCompaction): string | null {
  if (!compaction.completedAt) return null
  const milliseconds = Date.parse(compaction.completedAt) - Date.parse(compaction.createdAt)
  if (!Number.isFinite(milliseconds) || milliseconds < 0) return null
  return milliseconds < 1_000
    ? `${milliseconds} ms`
    : `${(milliseconds / 1_000).toFixed(milliseconds < 10_000 ? 1 : 0)} s`
}

export function ConversationCompactionBubble({
  compaction,
  boundary = false,
}: {
  compaction: ConversationCompaction
  boundary?: boolean
}) {
  const duration = compactionDuration(compaction)
  const before = compactionUsage(
    compaction.contextUsageBefore,
    compaction.contextUsageMaximum,
    compaction.contextUsageUnit,
  )
  const after = compactionUsage(
    compaction.contextUsageAfter,
    compaction.contextUsageMaximum,
    compaction.contextUsageUnit,
  )
  const usageSummary = compaction.contextUsageAfter === null
    ? `${before} · current estimate refreshes after compaction`
    : `${before} → ${after}`
  if (compaction.status === 'pending') {
    return (
      <article className="compaction-bubble compaction-pending" aria-label="Context summarization in progress" role="status">
        <div className="message-header"><strong>Summarizing context…</strong><span>{before}</span></div>
        <p>Condensing {compaction.sourceUnitCount} older conversation {compaction.sourceUnitCount === 1 ? 'segment' : 'segments'} with {compaction.providerName}.</p>
      </article>
    )
  }
  if (compaction.status === 'failed') {
    return (
      <article className="compaction-bubble compaction-failed" aria-label="Context summarization failed" role="alert">
        <div className="message-header">
          <strong>Context summarization failed</strong>
          <span>{before}{duration ? ` · ${duration}` : ''}</span>
        </div>
        <p>{compaction.error ?? 'Verbatim context was retained.'}</p>
      </article>
    )
  }
  if (!boundary) {
    return (
      <article className="compaction-bubble compaction-complete" aria-label="Context summarization completed" role="status">
        <div className="message-header">
          <strong>Context summarized</strong>
          <span>{usageSummary}{duration ? ` · ${duration}` : ''}</span>
        </div>
        <p>{compaction.sourceUnitCount} older conversation {compaction.sourceUnitCount === 1 ? 'segment was' : 'segments were'} condensed. The inspectable context boundary is now shown in the history.</p>
      </article>
    )
  }
  return (
    <article className={`compaction-bubble compaction-complete${compaction.active ? ' active' : ''}`} aria-label="Conversation context boundary">
      <details>
        <summary>
          <strong>{compaction.active ? 'Current context boundary' : 'Earlier context summarization'}</strong>
          <span>{usageSummary}{duration ? ` · ${duration}` : ''}</span>
        </summary>
        <p className="compaction-explanation">
          {compaction.active
            ? 'Older model-context messages and tool interactions above this line are represented by the summary below. Newer context below remains verbatim.'
            : 'At this point, older model-context messages and tool interactions above were replaced by this summary. A later compaction incorporated it into the current boundary; context below this marker was still verbatim at the time.'}
        </p>
        {compaction.archiveContent && <div className="compaction-summary">
          <strong>Archive summary</strong>
          <MessageBody content={compaction.archiveContent} kind="plain" />
        </div>}
        {compaction.recentContent && <div className="compaction-summary">
          <strong>Recent summary</strong>
          <MessageBody content={compaction.recentContent} kind="plain" />
        </div>}
        <p className="compaction-meta">
          {compaction.sourceUnitCount} {compaction.sourceUnitCount === 1 ? 'segment' : 'segments'} condensed · {compaction.providerName} · {compaction.providerModel}
        </p>
      </details>
    </article>
  )
}

export function WorkspaceFrame({
  view,
  labelledBy,
  rail,
  children,
}: {
  view: WorkspaceViewId
  labelledBy: string
  rail: ReactNode
  children: ReactNode
}) {
  return (
    <section
      aria-labelledby={labelledBy}
      className={workspaceClasses.frame}
      data-view={view}
    >
      {rail}
      {children}
    </section>
  )
}

export function WorkspaceHeader({
  title,
  titleId,
  eyebrow,
  meta,
  actions,
}: {
  title: ReactNode
  titleId?: string
  eyebrow?: ReactNode
  meta?: ReactNode
  actions?: ReactNode
}) {
  return (
    <header className={workspaceClasses.header}>
      <div className="workspace-heading-copy">
        {eyebrow && <p className="eyebrow">{eyebrow}</p>}
        <h2 id={titleId}>{title}</h2>
        {meta && <p className="workspace-header-meta">{meta}</p>}
      </div>
      {actions && <div className={workspaceClasses.toolbar}>{actions}</div>}
    </header>
  )
}

function ToolBubble({ tool }: { tool: ToolExecution }) {
  const presentation = toolBubblePresentation(tool)
  const [open, setOpen] = useState(
    presentation.open || isRecentToolCompletion(tool.completedAt, Date.now()),
  )
  const previousStatus = useRef(tool.status)

  useEffect(() => {
    if (!isTerminalToolStatus(previousStatus.current) && isTerminalToolStatus(tool.status)) {
      setOpen(true)
    }
    previousStatus.current = tool.status
  }, [tool.status])

  return (
    <article className="tool-bubble" aria-label={presentation.ariaLabel}>
      <details open={open} onToggle={(event) => setOpen(event.currentTarget.open)}>
        <summary>{presentation.summary}</summary>
        {presentation.phaseNote && <p className="tool-phase-note">{presentation.phaseNote}</p>}
        {tool.stdout && <pre><strong>{tool.providerToolName === 'exec_interactive' ? 'terminal output' : 'stdout'}</strong>{'\n'}{tool.stdout}</pre>}
        {tool.stderr && <pre><strong>stderr</strong>{'\n'}{tool.stderr}</pre>}
        {tool.error && <p className="tool-error">{tool.error}</p>}
      </details>
    </article>
  )
}

export function ToolGroupBubble({ tools }: { tools: ToolExecution[] }) {
  const presentation = toolGroupPresentation(tools)
  const latestCompletion = tools.reduce<string | null>((latest, tool) => {
    if (!tool.completedAt) return latest
    return latest === null || Date.parse(tool.completedAt) > Date.parse(latest)
      ? tool.completedAt
      : latest
  }, null)
  const [open, setOpen] = useState(
    presentation.processing || presentation.hasErrors
      || isRecentToolCompletion(latestCompletion, Date.now()),
  )
  const wasProcessing = useRef(presentation.processing)

  useEffect(() => {
    if (wasProcessing.current && !presentation.processing) setOpen(true)
    wasProcessing.current = presentation.processing
  }, [presentation.processing])

  return (
    <article
      className={`tool-group${presentation.hasErrors ? ' tool-group-error' : ''}`}
      aria-label={presentation.ariaLabel}
    >
      <details open={open} onToggle={(event) => setOpen(event.currentTarget.open)}>
        <summary>{presentation.summary}</summary>
        <div className="tool-group-children">
          {tools.map((tool) => <ToolBubble key={tool.id} tool={tool} />)}
        </div>
      </details>
    </article>
  )
}

export function ToolCallStartedGroupBubble({ toolCalls }: { toolCalls: LiveToolCallStart[] }) {
  const requests = `${toolCalls.length} tool request${toolCalls.length === 1 ? '' : 's'}`
  return (
    <article className="tool-group tool-group-composing" aria-label={`Provider composing ${requests}`}>
      <details open>
        <summary>Provider composing {requests}…</summary>
        <div className="tool-group-children">
          {toolCalls.map((toolCall) => (
            <article
              className="tool-bubble tool-call-started"
              aria-label={`${toolCall.name} tool request being composed by provider`}
              key={`${toolCall.runId}:${toolCall.providerCallId}`}
            >
              <p><code>{toolCall.name}</code> · composing…</p>
            </article>
          ))}
        </div>
      </details>
    </article>
  )
}

export function AttachmentInlineMedia({ attachment }: { attachment: Attachment }) {
  const [failed, setFailed] = useState(false)
  if (!attachment.previewable || failed) return null
  const source = `/api/attachments/${attachment.id}/preview`
  if (attachment.kind === 'image') {
    return <img
      alt={attachment.fileName}
      className="attachment-image"
      loading="lazy"
      onError={() => setFailed(true)}
      src={source}
    />
  }
  if (attachment.kind === 'video') {
    return <video
      aria-label={attachment.fileName}
      className="attachment-video"
      controls
      onError={() => setFailed(true)}
      playsInline
      preload="metadata"
      src={source}
    />
  }
  if (attachment.kind === 'audio') {
    return <audio
      aria-label={attachment.fileName}
      className="attachment-audio"
      controls
      onError={() => setFailed(true)}
      preload="metadata"
      src={source}
    />
  }
  return null
}

export function attachmentKindLabel(kind: Attachment['kind']): string {
  return {
    file: 'File',
    image: 'Image',
    video: 'Video',
    audio: 'Audio',
  }[kind]
}
