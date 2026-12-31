import { createContext, Fragment, memo, type FormEvent, type MouseEvent, type ReactNode, useCallback, useContext, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, useSyncExternalStore } from 'react'
import {
  isRecentToolCompletion,
  isTerminalToolStatus,
  toolBubblePresentation,
  toolGroupPresentation,
  type LiveToolCallStart,
} from './appState.ts'
import { KeyboardScrollable, MessageBody } from './messageBody.ts'
import { userQuestionAnswer } from './askUser.ts'
import { MediaThumbnail } from './mediaThumbnail.ts'
import { ToolMediaPreview } from './toolMediaPreview.ts'
import { GeneratedToolAudio } from './generatedToolImage.ts'
import type { Attachment, ConversationCompaction, ToolExecution } from './appTypes.ts'
import { workspaceClasses, type WorkspaceViewId } from './viewArchitecture.ts'
import { useStableCallback } from './workspaceControls.ts'
import type { ContentLoader, ContentState } from './contentLoader.ts'
import type { ToolOutput } from './toolOutput.ts'
import type { CompactionText } from './compactionText.ts'
import { sessionResourceUrl } from './sessionTransport.ts'
import { FileDiffView, ToolCallDetails } from './ToolCallDetails.tsx'
import { BackgroundCommand } from './BackgroundCommand.tsx'
import { McpReceiptResourceLinks, type McpResourceLinkActions } from './McpResourceLinks.tsx'
import { fileToolDiff } from './fileToolDiff.ts'
import { toolResultSummary } from './toolResultSummary.ts'
import { viewRouteHash } from './viewRoute.ts'
import { Icon } from './icons.tsx'
import { compactByteCount, compactElapsed } from './byteCount.ts'
import { SubagentLink, type SubagentLinks } from './SubagentLink.tsx'
import { isSubagentTool } from './subagents.ts'
import { mcpProgressText, type McpToolProgress } from './mcp.ts'
import { useMcpToolProgress } from './mcpLiveActivity.ts'
import { McpToolElicitations } from './McpElicitations.tsx'
import { DeviceToolConfirmations } from './DeviceConfirmations.tsx'
import { formatDateTime } from './dateTime.ts'

const noSubscription = () => () => {}

/** A content loader's state for `id` while it is wanted (id non-null); undefined otherwise.
 * Only the subscribing row re-renders when that ID's state changes. */
export function useLoadedContent<T>(loader: ContentLoader<T> | null | undefined, id: string | null): ContentState<T> | undefined {
  const subscribe = useCallback(
    (listener: () => void) => loader && id !== null ? loader.subscribe(id, listener) : noSubscription(),
    [loader, id],
  )
  return useSyncExternalStore(subscribe, () => loader && id !== null ? loader.get(id) : undefined)
}

/** Status line inside an opened row whose content is read on demand. */
export function LoadedContentStatus({ state, noun, retry }: {
  state: ContentState<unknown> | undefined
  noun: string
  retry: () => void
}) {
  if (state?.status === 'missing') return <p className="content-status">This {noun} is no longer available.</p>
  if (state?.status === 'failed') return (
    <p className="content-status">
      Could not load this {noun} ({state.error}).{' '}
      <button aria-label={`Retry loading ${noun}`} className="secondary-button" onClick={retry} type="button">Retry</button>
    </p>
  )
  return <p className="content-status">Loading {noun}…</p>
}

// One formatter per module: constructing Intl.NumberFormat per call dominated
// boundary rendering when many compaction rows are mounted.
const compactTokenFormat = new Intl.NumberFormat(undefined, { notation: 'compact', maximumFractionDigits: 1 })

function compactTokenCount(value: number): string {
  return compactTokenFormat.format(value)
}

/** The avatar letter (data-initial) shared by streaming and durable assistant turns. */
export function assistantInitial(assistantName: string | null): string {
  return (assistantName?.trim().charAt(0) || 'A').toUpperCase()
}

/** Token records measure the model context window. Byte records measure Harness's own
 * transcript transport bound, not the window, so they say so instead of borrowing its form. */
function compactionUsage(
  usage: number | null,
  maximum: number | null,
  unit: ConversationCompaction['contextUsageUnit'],
): string {
  if (usage === null) return 'usage unavailable'
  const percentage = maximum === null ? '' : ` (${(usage / maximum * 100).toFixed(1)}%)`
  if (unit === 'tokens') return maximum === null
    ? `${compactTokenCount(usage)} tokens`
    : `${compactTokenCount(usage)} tokens / ${compactTokenCount(maximum)} tokens${percentage}`
  return maximum === null
    ? `${compactByteCount(usage)} of transcript data`
    : `${compactByteCount(usage)} of the ${compactByteCount(maximum)} transcript limit${percentage}`
}

/** What a summary changed: the size before and after it. */
function compactionReduction({ contextUsageBefore: before, contextUsageAfter: after, contextUsageMaximum: maximum, contextUsageUnit: unit }: ConversationCompaction): string | null {
  if (before === null) return null
  if (after === null) return compactionUsage(before, maximum, unit)
  const share = maximum === null ? '' : ` (${(before / maximum * 100).toFixed(0)}% → ${(after / maximum * 100).toFixed(0)}%)`
  return unit === 'tokens' ? `${compactTokenCount(before)} → ${compactTokenCount(after)} tokens${share}`
    : `${compactByteCount(before)} → ${compactByteCount(after)}${share}`
}

/**
 * One time that the agent's context was summarized or cleared. Finished ones are dividers of the transcript, at the place
 * where it happened; the text of a summary is read when its divider is opened.
 */
export function ConversationCompactionBubble({ compaction, text = null }: {
  compaction: ConversationCompaction
  text?: ContentLoader<CompactionText> | null
}) {
  const [open, setOpen] = useState(false)
  const wanted = open && (compaction.summaryBytes ?? 0) > 0 ? compaction.id : null
  const state = useLoadedContent(text, wanted)
  useEffect(() => {
    if (wanted !== null) text?.request(wanted)
  }, [text, wanted])
  const duration = compaction.completedAt ? compactElapsed(compaction.createdAt, compaction.completedAt) : null
  if (compaction.status !== 'succeeded') {
    const before = compactionUsage(compaction.contextUsageBefore, compaction.contextUsageMaximum, compaction.contextUsageUnit)
    if (compaction.status === 'pending') return (
      <article className="compaction-bubble compaction-pending" aria-label="Context summarization in progress">
        {/* Live-region roles are not permitted on article; they wrap its content. */}
        <div role="status">
          <div className="message-header"><strong>Summarizing context…</strong><span>{before}</span></div>
          <p>Condensing {compaction.sourceUnitCount} older conversation {compaction.sourceUnitCount === 1 ? 'segment' : 'segments'} with {compaction.providerName}.</p>
        </div>
      </article>
    )
    return (
      <article className="compaction-bubble compaction-failed" aria-label="Context summarization failed">
        <div role="alert">
          <div className="message-header">
            <strong>Context summarization failed</strong>
            <span>{before}{duration ? ` · ${duration}` : ''}</span>
          </div>
          <p>{compaction.error ?? 'Verbatim context was retained.'}</p>
        </div>
      </article>
    )
  }
  const inUse = compaction.active && compaction.activeKnown !== false
  const className = `compaction-bubble compaction-complete${inUse ? ' active' : ''}`
  const time = <time dateTime={compaction.createdAt}>{formatDateTime(compaction.createdAt)}</time>
  if (compaction.sourceUsage === 0 && compaction.summaryBytes === 0) return (
    <article className={className} aria-label="Conversation context cleared">
      <div className="message-header"><strong>Context cleared</strong><span>{time}</span></div>
      <p>The agent starts here without the earlier conversation. You can still read it above.</p>
    </article>
  )
  const results = compaction.cutoffKind === 'tool_results'
  const count = compaction.sourceUnitCount
  const reduction = compactionReduction(compaction)
  const loaded = state?.status === 'loaded' ? state.value : null
  return (
    <article className={className} aria-label={results ? 'Tool results summarized' : 'Context summarized'}>
      <details onToggle={(event) => setOpen(event.currentTarget.open)}>
        <summary>
          <strong>{results ? `${count} tool ${count === 1 ? 'result' : 'results'} summarized` : 'Context summarized'}</strong>
          <span>{reduction ? `${reduction} · ` : ''}{time}</span>
        </summary>
        <p className="compaction-explanation">{results
          ? 'To save space, the agent works with these short versions of older tool results. The full results stay in this history.'
          : `Here the older part of the conversation was replaced by a summary for the agent. The full messages stay in this history.${
            compaction.activeKnown === false ? '' : inUse ? ' The agent works with this summary now.' : ' A later summary or a cleared context has replaced it.'}`}</p>
        {compaction.summaryBytes === 0 ? <p className="content-status">The text of this summary was removed.</p>
          : open && !loaded && <LoadedContentStatus noun="summary" retry={() => text?.retry(compaction.id)} state={state} />}
        {loaded && <>
          {loaded.archiveContent && <div className="compaction-summary">
            <strong>{loaded.recentContent ? 'Summary of the older part' : 'Summary'}</strong>
            <MessageBody content={loaded.archiveContent} kind="plain" />
          </div>}
          {loaded.recentContent && <div className="compaction-summary">
            <strong>{loaded.archiveContent ? 'Summary of the more recent part' : 'Summary'}</strong>
            <MessageBody content={loaded.recentContent} kind="plain" />
          </div>}
          {loaded.toolResults.map((result) => <div className="compaction-summary" key={result.toolExecutionId}>
            <strong>{result.toolName}</strong>
            <MessageBody content={result.summary} kind="plain" />
          </div>)}
        </>}
        {!results && <p className="compaction-meta">
          {count} {count === 1 ? 'segment' : 'segments'} condensed{duration ? ` in ${duration}` : ''} · {compaction.providerName} · {compaction.providerModel}
        </p>}
      </details>
    </article>
  )
}

/** How long nothing must stay selected before a phone is shown the rail: longer than a selection's hand-over between renders. */
const SELECTION_EMPTY_SETTLE_MS = 150

/**
 * A view's rail beside its content. On phones (styles.css) only one pane is shown at a
 * time: the content, with a back control naming the rail, until that control reveals the
 * rail; choosing a rail item or submitting a rail form shows the content again, and the
 * same control (now "Hide …") always does, since a rail may offer nothing to choose
 * (Skill Library controls, an empty directory). Wider layouts show both panes and ignore
 * the pane state, which then never changes.
 */
export function WorkspaceFrame({
  view,
  labelledBy,
  rail,
  railLabel,
  paneActions,
  feedback,
  contentRevision = 0,
  selectionEmpty = false,
  children,
}: {
  view: WorkspaceViewId
  labelledBy: string
  rail: ReactNode
  /** Names the rail on the phone back control, such as "Conversations". */
  railLabel: string
  /** Frequent actions from the rail that should remain at hand when it is hidden on a phone. */
  paneActions?: ReactNode
  /** A result of working in either pane stays visible when a narrow screen hides the other pane. */
  feedback?: ReactNode
  /** Changing it shows the content pane, for a rail action that finishes outside the rail (a dialog). */
  contentRevision?: number
  /**
   * True while the content pane only says that nothing is selected. A phone then starts on the rail, where the
   * choice is, and returns to it when the selection goes away (the open item was deleted). A selection that is
   * only absent for a moment (an agent switch, a list reloading) does not move the pane.
   */
  selectionEmpty?: boolean
  children: ReactNode
}) {
  // An explicit destination supersedes even a list switch queued by an earlier render.
  // Keep the choice with the revision it belongs to, so both change together.
  const [choice, setChoice] = useState<{ pane: 'rail' | 'content'; revision: number }>(
    () => ({ pane: selectionEmpty ? 'rail' : 'content', revision: contentRevision }))
  const pane = choice.revision === contentRevision ? choice.pane : 'content'
  const setPane = (next: 'rail' | 'content') => setChoice({ pane: next, revision: contentRevision })
  // Only a selection that goes away after the frame is shown moves the pane, once it has stayed away; the first
  // render already chose the pane, and a pane the user chooses meanwhile (the pane switch, a rail item) is their
  // choice, which a pending move must not undo.
  const wasEmpty = useRef(selectionEmpty)
  const settling = useRef<number | null>(null)
  const cancelSettling = () => {
    if (settling.current !== null) window.clearTimeout(settling.current)
    settling.current = null
  }
  useEffect(() => {
    const lostSelection = !wasEmpty.current && selectionEmpty
    wasEmpty.current = selectionEmpty
    if (!lostSelection) return
    settling.current = window.setTimeout(() => {
      settling.current = null
      setChoice({ pane: 'rail', revision: contentRevision })
    }, SELECTION_EMPTY_SETTLE_MS)
    return cancelSettling
  }, [selectionEmpty, contentRevision])
  const back = useRef<HTMLButtonElement>(null)
  const frame = useRef<HTMLElement>(null)
  const showContent = (target: EventTarget) => {
    if (pane !== 'rail' || !(target instanceof Element) || !target.closest(`.${workspaceClasses.rail}`)) return
    cancelSettling()
    setPane('content')
    // The activated rail control is about to be hidden; keep focus in the shown pane.
    window.requestAnimationFrame(() => {
      back.current?.focus()
      // The press also opened a modal dialog (a discard question, a confirmation): the page behind it takes no focus
      // now, and on closing the dialog hands focus back to the rail control, which is hidden and cannot take it. Once
      // the dialog has closed with focus nowhere, it comes here, as after any other rail choice.
      const dialog = document.activeElement === back.current ? null : document.querySelector<HTMLDialogElement>('dialog[open]')
      dialog?.addEventListener('close', () => window.requestAnimationFrame(() => {
        if (document.activeElement === null || document.activeElement === document.body) back.current?.focus()
      }), { once: true })
    })
  }
  return (
    <section
      aria-labelledby={labelledBy}
      className={workspaceClasses.frame}
      data-pane={pane}
      data-view={view}
      onClick={(event) => { if ((event.target as Element).closest?.(railSelectionSelector)) showContent(event.target) }}
      onSubmit={(event) => showContent(event.target)}
      ref={frame}
    >
      {/* First in the frame so it leads either pane; it stays shown, so focus stays on it. */}
      <div className="workspace-pane-switch">
        <button onClick={() => {
          cancelSettling()
          if (pane === 'rail') {
            setPane('content')
            return
          }
          setPane('rail')
          window.requestAnimationFrame(() => {
            const shownRail = frame.current?.querySelector(`:scope > .${workspaceClasses.rail}`)
            if (!shownRail || document.activeElement !== back.current) return
            const selected = shownRail.querySelector<HTMLElement>('[aria-current="true"]:not(:disabled)')
            if (selected?.getClientRects().length) selected.focus()
            if (document.activeElement === back.current) {
              for (const target of shownRail.querySelectorAll<HTMLElement>('button:not(:disabled), a[href], summary, select:not(:disabled)')) {
                if (!target.getClientRects().length) continue
                target.focus()
                if (document.activeElement === target) break
              }
            }
          })
        }} ref={back} type="button">
          {pane === 'rail'
            ? <><span>Hide {railLabel}</span><Icon className="pane-switch-hide" name="chevronDown" /></>
            : <><Icon name="back" /><span>{railLabel}</span></>}
        </button>
        {pane === 'content' && paneActions && <div className="workspace-pane-actions">{paneActions}</div>}
      </div>
      {feedback && <KeyboardScrollable as="div" className="workspace-notices" label="Workspace messages">{feedback}</KeyboardScrollable>}
      {rail}
      {children}
    </section>
  )
}

/** Rail controls that open an item in the content pane (rather than acting within the rail). */
const railSelectionSelector = [
  `.${workspaceClasses.row}`, '.provider-card-select', '.wiki-topic-page button', '.settings-navigation button',
  '.rail-action:not([aria-expanded], [aria-haspopup])',
].join(', ')

function workspaceClassName(base: string, className?: string): string {
  return className ? `${base} ${className}` : base
}

export function WorkspaceRail({
  labelledBy,
  label,
  className,
  children,
}: {
  labelledBy?: string
  label?: string
  className?: string
  children: ReactNode
}) {
  return (
    <aside
      aria-label={label}
      aria-labelledby={labelledBy}
      className={workspaceClassName(
        `${workspaceClasses.pane} ${workspaceClasses.rail}`,
        className,
      )}
    >
      {children}
    </aside>
  )
}

export function WorkspaceContent({
  labelledBy,
  label,
  className,
  children,
}: {
  labelledBy?: string
  label?: string
  className?: string
  children: ReactNode
}) {
  return (
    <section
      aria-label={label}
      aria-labelledby={labelledBy}
      className={workspaceClassName(
        `${workspaceClasses.pane} ${workspaceClasses.content}`,
        className,
      )}
    >
      {children}
    </section>
  )
}

export function WorkspaceBody({
  as = 'div',
  labelledBy,
  className,
  scrollFocusable = false,
  children,
}: {
  as?: 'article' | 'div'
  labelledBy?: string
  className?: string
  /** Make the scrolling body a tab stop; required when it has no focusable content. */
  scrollFocusable?: boolean
  children: ReactNode
}) {
  const Element = as
  return (
    <Element
      aria-labelledby={labelledBy}
      className={workspaceClassName(workspaceClasses.body, className)}
      tabIndex={scrollFocusable ? 0 : undefined}
    >
      {children}
    </Element>
  )
}

export function WorkspaceEmptyState({
  title,
  description,
  headingLevel = 'h2',
  announce = false,
  children,
}: {
  title?: ReactNode
  description?: ReactNode
  headingLevel?: 'h2' | 'h3'
  announce?: boolean
  children?: ReactNode
}) {
  const Heading = headingLevel
  return (
    <div className={workspaceClasses.empty} role={announce ? 'status' : undefined}>
      {title && <Heading>{title}</Heading>}
      {description && <p className="muted">{description}</p>}
      {children}
    </div>
  )
}

/**
 * A press this soon after arming answers nothing the user could have read: it is the rest of a
 * double-click (the usual OS double-click time) or, after `prepare`, a press landing as Confirm appears.
 */
const CONFIRM_ARMING_MS = 500

/**
 * Two-step confirmation for a destructive or costly action, kept inline instead of a blocking
 * browser dialog. The first activation arms the button in place (the same element keeps focus and
 * shows Confirm) beside a Cancel, without moving the layout around it; activating it again runs
 * `onConfirm`. Cancel, Escape, a press elsewhere or keyboard focus leaving disarms, as does the button becoming disabled. A
 * double-click never confirms. `message` is the Confirm button's tooltip and its screen-reader
 * description, so state anything the user must see before acting in the surrounding view instead.
 *
 * `prepare` lets arming depend on a read: the button arms only if it resolves true, and keyboard
 * focus returns to it either way. A press inside an ancestor marked `data-confirm-scope` (where that
 * read's result is shown) does not disarm.
 */
export function ConfirmButton({ children, confirmLabel, message, onConfirm, onCancel, prepare, disabled = false, className, label, title }: {
  children: ReactNode
  /** The Confirm button's accessible name; it must contain "Confirm", its visible text. */
  confirmLabel: string
  /** A function is read when arming, for text that changes too often to pass through a memoized owner. */
  message: string | (() => string)
  onConfirm: () => void
  onCancel?: () => void
  prepare?: () => Promise<boolean>
  disabled?: boolean
  className?: string
  /** Accessible name while idle, when the visible text alone is ambiguous. */
  label?: string | undefined
  /** Hover description of what the action does. */
  title?: string
}) {
  const [armed, setArmed] = useState(false)
  const [armedMessage, setArmedMessage] = useState('')
  const shownMessage = typeof message === 'string' ? message : armedMessage
  const messageId = useId()
  const button = useRef<HTMLButtonElement>(null)
  const wrapper = useRef<HTMLDivElement>(null)
  const armedAt = useRef(0)
  const pressing = useRef(false)
  const [preparing, setPreparing] = useState(false)
  const restoreFocus = useRef(false)
  if (armed && disabled) setArmed(false)
  // After the commit that re-enables the button: a read that disabled it dropped its focus.
  useLayoutEffect(() => {
    if (preparing || disabled || !restoreFocus.current) return
    restoreFocus.current = false
    if (document.activeElement === document.body) button.current?.focus()
  }, [preparing, disabled])
  const disarm = useStableCallback(() => {
    setArmed(false)
    onCancel?.()
  })
  useEffect(() => {
    if (!armed) return
    const pressedElsewhere = (event: PointerEvent) => {
      pressing.current = true
      const target = event.target as Element | null
      if (wrapper.current?.contains(target)) return
      if (target?.closest('[data-confirm-scope]')?.contains(wrapper.current)) return
      disarm()
    }
    // A focus change between a press and its release is the press's; any later one is the keyboard's.
    const released = () => { pressing.current = false }
    document.addEventListener('pointerdown', pressedElsewhere, true)
    for (const type of ['pointerup', 'pointercancel', 'keydown'] as const) document.addEventListener(type, released, true)
    return () => {
      pressing.current = false
      document.removeEventListener('pointerdown', pressedElsewhere, true)
      for (const type of ['pointerup', 'pointercancel', 'keydown'] as const) document.removeEventListener(type, released, true)
    }
  }, [armed, disarm])
  const justArmed = (event: MouseEvent<HTMLButtonElement>) => event.timeStamp - armedAt.current < CONFIRM_ARMING_MS
  const arm = () => {
    armedAt.current = performance.now()
    if (typeof message === 'function') setArmedMessage(message())
    setArmed(true)
  }
  return <>
    <div
      className="confirm-action"
      data-armed={armed ? 'true' : undefined}
      onKeyDown={(event) => {
        if (armed && event.key === 'Escape') {
          event.preventDefault()
          disarm()
          button.current?.focus()
        }
        // A held key auto-repeats the click; only a fresh press can confirm.
        else if (armed && event.repeat && (event.key === 'Enter' || event.key === ' ')) event.preventDefault()
      }}
      // Keyboard focus moving to another control disarms, as a press elsewhere does: coming back later, one Enter
      // must not confirm. A blur during a press is the press's (the listener above has judged it, and it may be
      // inside the confirm scope); one that names no next control is the window losing focus.
      onBlur={(event) => {
        const next = event.relatedTarget instanceof Element ? event.relatedTarget : null
        if (armed && next && !wrapper.current?.contains(next) && !pressing.current) disarm()
      }}
      ref={wrapper}
    >
      {/* Cancel is inserted before the armed button so that, in end-aligned
          toolbars, the armed button keeps its position under the pointer. */}
      {armed && <button className={className?.split(' ').filter((name) => !name.startsWith('danger')).join(' ') || undefined} onClick={(event) => {
        if (event.detail > 1 && justArmed(event)) return
        disarm()
        button.current?.focus()
      }} type="button">Cancel</button>}
      <button
        ref={button}
        aria-describedby={messageId}
        aria-label={armed ? confirmLabel : label}
        className={[className, armed ? 'confirm-action-confirm' : null].filter(Boolean).join(' ') || undefined}
        disabled={disabled}
        title={armed ? shownMessage : title}
        onClick={(event) => {
          if (armed) {
            if ((prepare || event.detail > 1) && justArmed(event)) return
            setArmed(false)
            onConfirm()
          } else if (!prepare) arm()
          else if (!preparing) {
            setPreparing(true)
            void prepare().then((ready) => { if (ready) arm() }).finally(() => {
              restoreFocus.current = true
              setPreparing(false)
            })
          }
        }}
        type="button"
      >{armed ? 'Confirm' : children}</button>
    </div>
    <span className="visually-hidden" id={messageId} role="status">{armed ? shownMessage : ''}</span>
  </>
}


/**
 * A modal dialog on the native <dialog> top layer: the page behind is inert, focus starts
 * inside and returns to the opener on close, and Escape or a press on the backdrop closes it
 * through `onClose` (the owner unmounts it). Phones show it as a full-height sheet.
 */
export function Dialog({ title, description, onClose, children, footer, size = 'medium', className, busy = false }: {
  title: ReactNode
  description?: ReactNode
  onClose: () => void
  children: ReactNode
  footer?: ReactNode
  size?: 'small' | 'medium' | 'large'
  className?: string
  /** While true, Escape and the backdrop do not close it (a request is settling). */
  busy?: boolean
}) {
  const dialog = useRef<HTMLDialogElement>(null)
  // A click targets the common ancestor of its press and release, so a drag from a field out
  // onto the backdrop clicks the dialog itself: only a press that began on the backdrop closes it.
  const backdropPress = useRef(false)
  const titleId = useId()
  const descriptionId = useId()
  useLayoutEffect(() => {
    const element = dialog.current
    if (!element) return
    const opener = document.activeElement instanceof HTMLElement ? document.activeElement : null
    if (!element.open) element.showModal()
    // React's autoFocus runs before the dialog opens; a marked field takes focus instead of Close.
    element.querySelector<HTMLElement>('[data-autofocus]')?.focus()
    return () => {
      if (element.open) element.close()
      // The page behind may have moved on (a transcript following its end); returning focus must not scroll it back.
      if (opener?.isConnected) opener.focus({ preventScroll: true })
    }
  }, [])
  return (
    <dialog
      aria-describedby={description ? descriptionId : undefined}
      aria-labelledby={titleId}
      className={workspaceClassName(`app-dialog app-dialog-${size}`, className)}
      onCancel={(event) => { event.preventDefault(); if (!busy) onClose() }}
      onPointerDown={(event) => { backdropPress.current = event.target === dialog.current }}
      onClick={(event) => {
        const backdrop = backdropPress.current && event.target === dialog.current
        backdropPress.current = false
        if (backdrop && !busy) onClose()
      }}
      ref={dialog}
    >
      <header className="app-dialog-header">
        <div>
          <h2 id={titleId}>{title}</h2>
          {description && <p id={descriptionId}>{description}</p>}
        </div>
        <button aria-label="Close dialog" className="icon-button" disabled={busy} onClick={onClose} type="button"><Icon name="close" /></button>
      </header>
      <div className="app-dialog-body">{children}</div>
      {footer && <footer className="app-dialog-footer">{footer}</footer>}
    </dialog>
  )
}

/** Mutually exclusive choices shown as one control; each option is a pressed/unpressed button. */
export function SegmentedControl<T extends string>({ label, options, value, onChange, disabled = false, className }: {
  label: string
  options: readonly { value: T; label: ReactNode; title?: string; disabled?: boolean }[]
  value: T
  onChange: (value: T) => void
  disabled?: boolean
  className?: string
}) {
  return (
    <div aria-label={label} className={workspaceClassName('segmented-control', className)} role="group">
      {options.map((option) => <button
        aria-pressed={option.value === value}
        data-value={option.value}
        disabled={disabled || option.disabled}
        key={option.value}
        onClick={() => { if (option.value !== value) onChange(option.value) }}
        title={option.title}
        type="button"
      >{option.label}</button>)}
    </div>
  )
}

/** A form's outcome after a submission: a failure is an alert, a success a status. */
export type FormStatusValue = { text: string; failed: boolean }

export function FormStatus({ status }: { status: FormStatusValue | null }) {
  if (!status) return null
  return status.failed ? <p className="error" role="alert">{status.text}</p> : <p className="workspace-success" role="status">{status.text}</p>
}

/**
 * Visible numeric badge whose spoken form is the complete label. A name on a
 * generic span is not read in document content, so the label is real text.
 */
export function CountBadge({ count, label }: { count: number; label: string }) {
  return (
    <span className="count-badge">
      <span aria-hidden="true">{count}</span>
      <span className="visually-hidden">{label}</span>
    </span>
  )
}

/** A view's own labelled agent choice; it never changes another view's agent. */
export function AgentSelector({ agents, id, loading, onSelect, selectedAgentId }: {
  agents: readonly { id: string; name: string }[]
  id: string
  loading: boolean
  onSelect: (agentId: string) => void
  selectedAgentId: string | null
}) {
  return (
    <div className="agent-selector">
      <label htmlFor={id}>Agent</label>
      <select disabled={loading || agents.length === 0} id={id} onChange={(event) => onSelect(event.target.value)} value={selectedAgentId ?? ''}>
        {!selectedAgentId && <option disabled value="">
          {loading ? 'Loading agents…' : agents.length === 0 ? 'No agents available' : 'Select an agent'}
        </option>}
        {agents.map((agent) => <option key={agent.id} value={agent.id}>{agent.name}</option>)}
      </select>
    </div>
  )
}

export function WorkspaceHeader({
  title,
  titleId,
  eyebrow,
  meta,
  actions,
  disclosure,
}: {
  title: ReactNode
  titleId?: string
  eyebrow?: ReactNode
  meta?: ReactNode
  actions?: ReactNode
  /** Lets the reader put the header's controls away, down to one row. styles.css says what stays. */
  disclosure?: { name: string; contents: string; open: boolean; setOpen: (open: boolean) => void } | undefined
}) {
  const toolbarId = useId()
  return (
    <header className={workspaceClasses.header} data-collapsed={disclosure && !disclosure.open || undefined}>
      <div className="workspace-heading-copy">
        {eyebrow && <p className="eyebrow">{eyebrow}</p>}
        <h2 id={titleId}>{title}</h2>
        {meta && <p className="workspace-header-meta">{meta}</p>}
      </div>
      {disclosure && <button aria-controls={toolbarId} aria-expanded={disclosure.open} aria-label={disclosure.name} className="header-disclosure"
        onClick={() => disclosure.setOpen(!disclosure.open)} title={`${disclosure.open ? 'Hide' : 'Show'} ${disclosure.contents}`} type="button"><Icon name="chevronDown" /></button>}
      {actions && <div className={workspaceClasses.toolbar} id={disclosure && toolbarId}>{actions}</div>}
    </header>
  )
}

export function WorkspaceSurfaceHeader({
  title,
  titleId,
  headingLevel = 'h3',
  description,
  meta,
  actions,
}: {
  title: ReactNode
  titleId?: string
  headingLevel?: 'h3' | 'h4'
  description?: ReactNode
  meta?: ReactNode
  actions?: ReactNode
}) {
  const Heading = headingLevel
  return (
    <header className={workspaceClasses.surfaceHeader}>
      <div>
        <Heading id={titleId}>{title}</Heading>
        {description && <small>{description}</small>}
      </div>
      {meta && <span>{meta}</span>}
      {actions && <div className={workspaceClasses.toolbar}>{actions}</div>}
    </header>
  )
}

function ToolBubble({ tool, groupOpen, outputLoader, mcpResourceLinks }: {
  tool: ToolExecution
  groupOpen: boolean
  outputLoader: ContentLoader<ToolOutput> | null | undefined
  mcpResourceLinks: McpResourceLinkActions | null
}) {
  const presentation = toolBubblePresentation(tool)
  const stdoutLabel = tool.providerToolName === 'exec_interactive' ? 'terminal output' : 'stdout'
  // MCP progress reports apply to the running call only; the store drops them once it finishes.
  const reported = useMcpToolProgress(tool.id)
  const progress = tool.status === 'running' ? reported : null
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

  // A succeeded row listed without output reads it once visible; empty output needs no read.
  const pending = tool.stdout === undefined && tool.stdoutBytes + tool.stderrBytes > 0
  const wanted = pending && groupOpen && open ? tool.id : null
  const loaded = useLoadedContent(outputLoader, wanted)
  useEffect(() => {
    if (wanted !== null) outputLoader?.request(wanted)
  }, [outputLoader, wanted])
  const output = tool.stdout !== undefined ? { stdout: tool.stdout, stderr: tool.stderr }
    : loaded?.status === 'loaded' ? loaded.value : null
  const diff = useMemo(() => output?.stdout ? fileToolDiff(tool.providerToolName, output.stdout) : null,
    [output?.stdout, tool.providerToolName])
  // A memory tool's result in words; the raw result stays below it.
  const summary = useMemo(() => tool.status === 'succeeded' && output?.stdout
    ? toolResultSummary(tool.providerToolName, tool.command, output.stdout) : null,
  [output?.stdout, tool.command, tool.providerToolName, tool.status])
  const stdoutPre = (stdout: string) => <KeyboardScrollable as="pre" contentKey={stdout.length} label={stdoutLabel}>
    <strong>{stdoutLabel}</strong>{'\n'}{stdout}</KeyboardScrollable>

  return (
    <article className="tool-bubble" aria-label={presentation.ariaLabel} aria-busy={wanted !== null && output === null
      && (loaded === undefined || loaded.status === 'loading') || undefined}>
      <details open={open} onToggle={(event) => setOpen(event.currentTarget.open)}>
        <summary>{presentation.summary}</summary>
        {presentation.phaseNote && <p className="tool-phase-note">{presentation.phaseNote}</p>}
        {groupOpen && open && <ToolMediaPreview tool={tool} expanded={true} receipt={output?.stdout} />}
        {diff && <FileDiffView diff={diff} />}
        {summary && <div className="tool-result-summary">
          <p>{summary.headline}</p>
          {summary.items.length > 0 && <ul>{summary.items.map((item, index) => <li key={index}>{item}</li>)}</ul>}
          {summary.note && <p className="tool-phase-note">{summary.note}</p>}
          <a href={viewRouteHash('memory-wiki')}>Open Memory Wiki</a> <small>(Memory status there shows the request queue and what curation did)</small>
        </div>}
        {output?.stdout && (diff || summary || tool.background
          ? <details className="tool-raw-result"><summary>Raw result</summary>{stdoutPre(output.stdout)}</details>
          : stdoutPre(output.stdout))}
        {output?.stderr && <KeyboardScrollable as="pre" contentKey={output.stderr.length} label="stderr"><strong>stderr</strong>{'\n'}{output.stderr}</KeyboardScrollable>}
        {mcpResourceLinks && output?.stdout && <McpReceiptResourceLinks actions={mcpResourceLinks} output={output.stdout} toolName={tool.providerToolName} />}
        {wanted !== null && output === null && (
          <LoadedContentStatus noun="output" retry={() => outputLoader?.retry(tool.id)} state={loaded} />
        )}
        {tool.error && <p className="tool-error">{tool.error}</p>}
        {groupOpen && open && <ToolCallDetails id={tool.id} />}
      </details>
      {progress && <ToolProgress progress={progress} />}
    </article>
  )
}

/** A running MCP or video call's latest progress: a bar when the total is known, otherwise the count, and nothing but the message
 * before there is anything to count. Not a live region: reports arrive up to four times a second. */
function ToolProgress({ progress }: { progress: McpToolProgress }) {
  const count = progress.total === null && progress.progress === 0 && progress.message ? null : mcpProgressText(progress)
  return <div className="tool-progress">
    {progress.total !== null && <progress aria-label={`Progress ${count ?? ''}`} max={progress.total} value={Math.min(progress.progress, progress.total)} />}
    <small>{count !== null && <span className="tool-progress-count">{count}</span>}{count !== null && progress.message && ' · '}{progress.message}</small>
  </div>
}

type QuestionInteractionState = 'active' | 'queued' | 'closed'

// A question can be rendered in a memoized tool group, a terminal message or
// above the composer. Update the card without rebuilding the transcript cache.
export const QuestionWaitingForSelection = createContext<string | null>(null)
/** The agent or subagent whose questions are shown, named on their cards; null when it is not known. */
export const QuestionAgentName = createContext<string | null>(null)

/**
 * A one-step answer a surface offers for one question, beside its choices: a coding conversation's
 * "Switch to Build" for a Plan-mode request (`ask_user` intent `request_build_mode`).
 */
export type QuestionAction = { questionId: string; label: string; detail: string; busy: boolean; run: () => void }

export function UserQuestionCard({
  tool,
  interaction,
  onAnswer,
  onDismiss,
  contextLabel,
  timestamp,
  action,
}: {
  tool: ToolExecution & { question: NonNullable<ToolExecution['question']> }
  interaction: QuestionInteractionState
  /** Shown while the question is active when it is meant for this question. */
  action?: QuestionAction | null | undefined
  onAnswer?: ((executionId: string, content: string) => boolean) | undefined
  onDismiss?: ((executionId: string) => Promise<void>) | undefined
  contextLabel?: string | null | undefined
  timestamp?: string | undefined
}) {
  const question = tool.question
  const [selectedIds, setSelectedIds] = useState<string[]>([])
  const [customResponse, setCustomResponse] = useState('')
  const [submitted, setSubmitted] = useState(false)
  const [dismissing, setDismissing] = useState(false)
  const custom = useRef<HTMLTextAreaElement>(null)
  const card = useRef<HTMLElement>(null)
  const promptId = useId()
  const state = submitted ? 'queued' : interaction
  const waitingForSelection = useContext(QuestionWaitingForSelection) === tool.id
  const agentName = useContext(QuestionAgentName)
  const heading = agentName ? `Question from ${agentName}` : 'Assistant question'
  const switchingMode = action?.questionId === tool.id && action.busy
  const busy = dismissing || waitingForSelection || switchingMode
  // Choosing an option replaces what would be sent, but does not erase a typed answer.
  const heldResponse = selectedIds.length > 0 && customResponse.trim().length > 0
  const answer = userQuestionAnswer(question, selectedIds, selectedIds.length ? '' : customResponse)

  useEffect(() => setSubmitted(false), [interaction])

  const submit = (event: FormEvent) => {
    event.preventDefault()
    if (state !== 'active' || busy || !answer || !onAnswer) return
    if (onAnswer(tool.id, answer)) {
      setSubmitted(true)
      // The focused submit control is removed once the response is queued.
      card.current?.focus()
    }
  }

  const selectChoice = (choiceId: string, checked: boolean) => {
    setSelectedIds((current) => question.allowMultiple
      ? checked ? [...current, choiceId] : current.filter((id) => id !== choiceId)
      : checked ? [choiceId] : [])
  }

  async function dismiss() {
    if (!onDismiss || busy || state !== 'active') return
    setDismissing(true)
    card.current?.focus()
    try { await onDismiss(tool.id) } finally { setDismissing(false) }
  }

  return (
    <article
      aria-label={heading}
      className={`ask-user-card ask-user-${state}`}
      ref={card}
      tabIndex={-1}
    >
      <form onSubmit={submit}>
        <div className="ask-user-header">
          <strong>{heading}</strong>
          <span>
            <span role="status">{state === 'closed' ? 'Closed' : state === 'queued' ? 'Response queued'
              : dismissing ? 'Dismissing…' : switchingMode ? 'Switching to Build…'
                : waitingForSelection ? 'Waiting for conversation settings…' : 'Awaiting your response'}</span>
            {contextLabel && <> · {contextLabel}</>}
            {timestamp && <> · <time dateTime={timestamp}>{formatDateTime(timestamp)}</time></>}
          </span>
        </div>
        <p className="ask-user-prompt" id={promptId}>{question.prompt}</p>
        <fieldset aria-describedby={promptId} disabled={state !== 'active' || busy}>
          <legend>{question.allowMultiple ? 'Select one or more options' : 'Select one option'}</legend>
          <div className="ask-user-choices">
            {question.choices.map((choice) => (
              <label className="ask-user-choice" key={choice.id}>
                <input
                  checked={selectedIds.includes(choice.id)}
                  name={`ask-user-${question.id}`}
                  onChange={(event) => selectChoice(choice.id, event.target.checked)}
                  type={question.allowMultiple ? 'checkbox' : 'radio'}
                  value={choice.id}
                />
                <span>
                  <strong>{choice.label}</strong>
                  {choice.description && <small>{choice.description}</small>}
                </span>
              </label>
            ))}
          </div>
          {question.allowCustomResponse && heldResponse && state === 'active' && (
            <button className="link-button" type="button" onClick={() => {
              setSelectedIds([])
              requestAnimationFrame(() => custom.current?.focus())
            }}>Use my typed response</button>
          )}
          {question.allowCustomResponse && !heldResponse && (
            <label className="ask-user-custom">
              <span>Or enter a custom response</span>
              <textarea
                maxLength={20_000}
                onChange={(event) => {
                  setSelectedIds([])
                  setCustomResponse(event.target.value)
                }}
                placeholder="Type your response…"
                ref={custom}
                rows={2}
                value={customResponse}
              />
            </label>
          )}
        </fieldset>
        {state === 'active' && action?.questionId === tool.id && (
          <div className="ask-user-actions ask-user-quick-action">
            {customResponse.trim()
              ? <ConfirmButton className="primary-button" confirmLabel="Confirm approval" disabled={busy}
                message="Approve the plan and switch to Build without sending your typed response?" onConfirm={action.run}>{action.label}</ConfirmButton>
              : <button className="primary-button" disabled={busy} onClick={action.run} type="button">
                {action.busy ? 'Switching…' : action.label}
              </button>}
            <small>{action.detail}</small>
          </div>
        )}
        {state === 'active' && (
          <div className="ask-user-actions">
            <button className="ask-user-submit" disabled={busy || !answer || !onAnswer} type="submit">
              Submit response
            </button>
            {onDismiss && (customResponse.trim()
              ? <ConfirmButton confirmLabel="Confirm dismissal" disabled={busy} message="Dismiss this question without sending your typed response? Queued messages can resume."
                onConfirm={() => void dismiss()}>Dismiss</ConfirmButton>
              : <button className="secondary-button" disabled={busy} onClick={() => void dismiss()} title="Close without answering and allow queued messages to continue" type="button">Dismiss</button>)}
          </div>
        )}
      </form>
    </article>
  )
}

/** Memoized: revealing older history re-renders the transcript window, whose existing
 * groups keep the same tools array and question state, so they skip re-rendering. */
export const ToolGroupBubble = memo(function ToolGroupBubble({
  tools,
  expandTools = false,
  presentedQuestionIds = new Set<string>(),
  activeQuestionId = null,
  queuedQuestionIds = new Set<string>(),
  deferredQuestionIds = new Set<string>(),
  onQuestionAnswer,
  outputLoader,
  questionAction = null,
  subagentLinks = null,
  mcpResourceLinks = null,
}: {
  tools: ToolExecution[]
  expandTools?: boolean
  presentedQuestionIds?: ReadonlySet<string>
  activeQuestionId?: string | null
  queuedQuestionIds?: ReadonlySet<string>
  deferredQuestionIds?: ReadonlySet<string>
  onQuestionAnswer?: (executionId: string, content: string) => boolean
  /** Reads output of rows listed without it; stable for the conversation's lifetime. */
  outputLoader?: ContentLoader<ToolOutput> | null
  questionAction?: QuestionAction | null
  /** "Open subagent" for the group's succeeded subagent controls (a parent transcript only). */
  subagentLinks?: SubagentLinks | null
  /** "Attach" on resource links of MCP tool receipts (the selected conversation's transcript only). */
  mcpResourceLinks?: McpResourceLinkActions | null
}) {
  const questions = tools.filter((tool): tool is ToolExecution & {
    question: NonNullable<ToolExecution['question']>
  } => presentedQuestionIds.has(tool.id) && !deferredQuestionIds.has(tool.id) &&
    tool.question !== null)
  const regularTools = tools.filter((tool) => !presentedQuestionIds.has(tool.id))
  const presentation = toolGroupPresentation(regularTools)
  const [open, setOpen] = useToolGroupDisclosure(expandTools)

  return (
    <Fragment>
      {regularTools.length > 0 && (
        <article
          className={`tool-group${presentation.hasErrors ? ' tool-group-error' : ''}`}
          aria-label={presentation.ariaLabel}
        >
          <details open={open} onToggle={(event) => setOpen(event.currentTarget.open)}>
            <summary>{presentation.summary}</summary>
            <div className="tool-group-children">
              {regularTools.map((tool) => <ToolBubble key={tool.id} tool={tool} groupOpen={open} mcpResourceLinks={mcpResourceLinks} outputLoader={outputLoader} />)}
            </div>
          </details>
          {regularTools.map((tool) => <BackgroundCommand key={tool.id} tool={tool} />)}
          {/* Outside the collapsible rows, so a collapsed group still offers its children. */}
          {subagentLinks && regularTools.some(isLinkedSubagentTool) && <div className="subagent-links">
            {regularTools.filter(isLinkedSubagentTool).map(tool => <SubagentLink key={tool.id} label={subagentLinkLabel(tool)}
              links={subagentLinks} selector={{ toolExecutionId: tool.id }} />)}
          </div>}
        </article>
      )}
      {/* A generate_audio clip plays at its call, between the text before and after it, outside the collapsible group. */}
      {regularTools.filter((tool) => tool.providerToolName === 'generate_audio').map((tool) => <GeneratedToolAudio key={tool.id} tool={tool} />)}
      {/* MCP requests for input and device approvals sit right after the tool call that asked, outside its collapsible group. */}
      {tools.map(tool => <McpToolElicitations key={tool.id} toolExecutionId={tool.id} />)}
      {tools.map(tool => <DeviceToolConfirmations key={tool.id} toolExecutionId={tool.id} />)}
      {questions.map((tool) => (
        <UserQuestionCard
          interaction={tool.id === activeQuestionId
            ? 'active'
            : queuedQuestionIds.has(tool.id) ? 'queued' : 'closed'}
          action={questionAction}
          key={tool.id}
          onAnswer={onQuestionAnswer}
          tool={tool}
        />
      ))}
    </Fragment>
  )
})

// A row links the members its receipt names (SubagentStore.ReceiptReferences), its output when loaded: a send's sent, a
// wait's of when it named members; a board post or read and an unnamed wait name none. A root sends, posts and waits with
// subagent, a member with team (whose other receipts name none).
const isWaitReceipt = (stdout: string) => stdout.startsWith('{"status":"waiting"')
const isLinkedSubagentTool = (tool: ToolExecution) => tool.status === 'succeeded' && isSubagentTool(tool.providerToolName)
  && (tool.stdout === undefined || (isWaitReceipt(tool.stdout) ? tool.stdout.includes('"of":')
    : tool.providerToolName === 'team' ? tool.stdout.includes('"sent"')
      : !tool.stdout.startsWith('{"posted"') && !tool.stdout.startsWith('{"posts"')))
const subagentLinkLabel = ({ providerToolName: name, stdout }: ToolExecution) =>
  (stdout !== undefined && isWaitReceipt(stdout)) || name === 'subagent_wait' ? 'Open awaited subagents'
    : name === 'team' || stdout?.startsWith('{"sent"') ? 'Open messaged subagents'
      : name === 'subagent' || name === 'subagent_create' ? 'Open subagent'
        : name === 'subagent_cancel' ? 'Open cancelled subagent' : 'Open checked subagents'

function useToolGroupDisclosure(expandTools: boolean) {
  const [open, setOpen] = useState(expandTools)
  useEffect(() => setOpen(expandTools), [expandTools])
  return [open, setOpen] as const
}

export function ToolCallStartedGroupBubble({ toolCalls, expandTools }: { toolCalls: LiveToolCallStart[]; expandTools: boolean }) {
  const [open, setOpen] = useToolGroupDisclosure(expandTools)
  const requests = `${toolCalls.length} tool request${toolCalls.length === 1 ? '' : 's'}`
  return (
    <article className="tool-group tool-group-composing" aria-label={`Provider composing ${requests}`}>
      <details open={open} onToggle={(event) => setOpen(event.currentTarget.open)}>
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
  const source = sessionResourceUrl(`/api/attachments/${encodeURIComponent(attachment.id)}/preview`)
  if (attachment.kind === 'image' || attachment.kind === 'video') {
    // The preview holds the file itself. Its /content route answers only once the file was sent.
    return <MediaThumbnail onError={() => setFailed(true)}
      media={{ kind: attachment.kind, name: attachment.fileName, fileName: attachment.fileName, source, download: source }} />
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

/** Outside the scroller so even a newly arrived approval or a tall answer form has no actions under this button. */
export function JumpToLatest({ following, jump }: { following: boolean; jump: () => void }) {
  if (following) return null
  return <div className="jump-to-latest"><button onClick={jump} type="button"><span>Jump to latest</span> <span aria-hidden="true">↓</span></button></div>
}
