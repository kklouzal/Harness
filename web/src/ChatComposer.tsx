import { memo, useEffect, useId, useLayoutEffect, useRef, useState, type ClipboardEvent, type Dispatch, type FormEvent, type KeyboardEvent, type SetStateAction } from 'react'
import type { Attachment, ExecutionScopes, Run, SkillChip } from './appTypes.ts'
import { MAX_UPLOAD_FILES } from './attachmentUploads.ts'
import { COMPOSER_MAX_LENGTH, composerLengthNote, composerPasteAttachesFiles, shouldSubmitComposerKey } from './appState.ts'
import { setComposerDraft } from './composerDrafts.ts'
import { composerActionLabel, queuedTurnPreview, type QueuedTurn } from './composerQueue.ts'
import { providerMetricsLabel } from './providerTelemetry.ts'
import { QUEUE_EXPLANATION, STEER_EXPLANATION, QUEUE_HOLD_EXPLANATION, idleContextActionBlocked, type QueueHold, type ServerQueuedTurn } from './serverQueue.ts'
import { KeyboardScrollable } from './messageBody.ts'
import { focusIfDropped } from './focusRestore.ts'
import { AttachmentInlineMedia, ConfirmButton, Dialog, attachmentKindLabel } from './AppPrimitives.tsx'
import { compactByteCount } from './byteCount.ts'
import { Icon } from './icons.tsx'
import { mcpServerInUse, type McpConversationSelection } from './mcp.ts'
import { useMcpArgumentMenu } from './McpCompletion.tsx'
import { useSlashCommandMenu } from './SlashCommandMenu.tsx'
import type { CommandCatalog } from './slashCommands.ts'
import { turnEditNotice, type TurnEdit } from './turnEdit.ts'
import { LazyView, splitView } from './ViewLoading.tsx'
import { SkillPicker } from './SkillPicker.tsx'
import { attachedSizeNote } from './skillChips.ts'
import { formatDateTime } from './dateTime.ts'

// The picker loads when it is first opened.
const McpResourcePicker = splitView(() => import('./McpResourcePicker.tsx').then(module => module.McpResourcePicker))

type ChatComposerProps = {
  selectedConversationId: string | null
  /** Slash-command listings for the autocomplete menu (shared with submission). */
  commandCatalog: CommandCatalog
  messageLabel: string
  /** The draft's exact size, once the server has measured it. */
  draftTokens: number | null
  messageContent: string
  executionScopes: ExecutionScopes | null
  executionScopesReady: boolean
  switchingProvider: boolean
  resumeRuns: Record<string, string>
  editedQueuedTurn: QueuedTurn | null
  queuedEditBusy: string | null
  queuedEditProblem: { message: string; latest?: ServerQueuedTurn } | null
  /** A sent user message being edited (edit and resend), or null. */
  editedTurn: TurnEdit | null
  sendingTurnEdit: boolean
  cancelTurnEdit: () => void
  queuedTurns: QueuedTurn[]
  /** The server's queue is held with nothing working: behind a stopped run. */
  queueHold: QueueHold | null
  /** Messages are about to be sent (not a held queue): Clear and Compact wait for them. */
  queueBlocksIdleActions: boolean
  /** A coding conversation's pending files-and-conversation rewind (its checkpoint number), which an edited message replaces. */
  editReplacesRewind: number | null
  failedQueuedTurn: QueuedTurn | null
  steeringQueuedTurnId: string | null
  /** The active run's provider takes no message mid-run (native Claude Code): steering stops the run and sends the
   * message as the next turn, so the action is named for what it does. */
  steerInterrupts: boolean
  stagedAttachments: Attachment[]
  /** Skills attached to the message being written (at most three), shown as pills above the box. */
  stagedSkills: SkillChip[]
  /** While a sent message is edited: the skills the edit left out and why (skillChips.editedTurnSkills), or null. */
  skillNote: string | null
  attachSkill: (skill: SkillChip) => void
  removeStagedSkill: (skillId: string) => void
  uploadingAttachments: boolean
  attachmentError: string | null
  /** The current upload limits, in words. */
  attachmentLimitsText: string
  /** What the selected model will do with staged files; selection can change after staging. */
  attachmentNotices: string[]
  /** This conversation's MCP selection as last read, or null: servers with resources offer "Attach MCP resource". */
  mcpSelection: McpConversationSelection | null
  /** Adds attachments the server staged from an MCP resource to this conversation's files. */
  stageMcpAttachments: (conversationId: string, attachments: Attachment[]) => void
  /** History is loading or empty, so there is no context to clear or compact. */
  contextEmpty: boolean
  /** Questions of the agent wait for an answer: Clear context says that it closes them. */
  questionsOpen: boolean
  /** The task ledger has open entries or rules: Clear context says that it empties it. */
  ledgerOpen: boolean
  contextStatus: string
  latestRun: Run | null
  activeRun: Run | null
  pendingCompaction: boolean
  expandReasoningBlocks: boolean
  expandTools: boolean
  setExpandTools: (value: boolean) => void
  showInjections: boolean
  clearingContext: boolean
  manualCompacting: boolean
  setComposerDrafts: Dispatch<SetStateAction<Record<string, string>>>
  setResumeRuns: Dispatch<SetStateAction<Record<string, string>>>
  setExpandReasoningBlocks: (value: boolean) => void
  setShowInjections: (value: boolean) => void
  /** Show channel chatter, or null where the conversation has none (not a multi-user channel conversation). */
  showChatter: boolean | null
  setShowChatter: (value: boolean) => void
  /** Show the latest run's token counts and timings under the message box. */
  showUsage: boolean
  setShowUsage: (value: boolean) => void
  postMessage: (event: FormEvent) => void
  cancelQueuedTurnEdit: (keepDraft?: boolean) => void
  uploadAttachments: (files: Iterable<File> | null) => void
  removeStagedAttachment: (attachmentId: string) => Promise<void>
  retryFailedQueuedTurn: () => void
  steerQueuedHead: (turn: QueuedTurn) => void
  beginQueuedTurnEdit: (turn: QueuedTurn) => void
  discardQueuedTurn: (turn: QueuedTurn) => void
  clearConversationContext: () => void
  compactConversation: () => void
}

/** The selected conversation's composer and its queue (the server's entries, then this tab's). Memoized so
 * streaming output re-renders only the live transcript tail, not this form. */
export const ChatComposer = memo(function ChatComposer({
  selectedConversationId, commandCatalog, messageLabel, draftTokens, messageContent, executionScopes, executionScopesReady, switchingProvider, resumeRuns, editedQueuedTurn,
  queuedEditBusy, queuedEditProblem,
  editedTurn, sendingTurnEdit, cancelTurnEdit, queuedTurns, queueHold, queueBlocksIdleActions, editReplacesRewind, failedQueuedTurn, steeringQueuedTurnId, steerInterrupts, stagedAttachments,
  stagedSkills, skillNote, attachSkill, removeStagedSkill, uploadingAttachments,
  attachmentError, attachmentLimitsText, attachmentNotices, mcpSelection, stageMcpAttachments, contextEmpty, questionsOpen, ledgerOpen, contextStatus, latestRun, activeRun, pendingCompaction,
  expandReasoningBlocks, expandTools, setExpandTools, showInjections, clearingContext, manualCompacting, setComposerDrafts, setResumeRuns,
  setExpandReasoningBlocks, setShowInjections, showChatter, setShowChatter, showUsage, setShowUsage, postMessage, cancelQueuedTurnEdit, uploadAttachments, removeStagedAttachment,
  retryFailedQueuedTurn, steerQueuedHead, beginQueuedTurnEdit, discardQueuedTurn, clearConversationContext,
  compactConversation,
}: ChatComposerProps) {
  const [discard, setDiscard] = useState<{ conversationId: string | null; turn: QueuedTurn; editOnly: boolean } | null>(null)
  const savingEdit = queuedEditBusy !== null || Boolean(editedTurn && sendingTurnEdit)
  const editedPosition = editedQueuedTurn ? queuedTurns.findIndex(turn => turn.id === editedQueuedTurn.id) + 1 : 0
  const latestQueued = queuedEditProblem?.latest
  const closeDiscard = () => setDiscard(null)
  const editingDiscarded = discard && editedQueuedTurn?.id === discard.turn.id
  useEffect(() => {
    if (discard && (discard.conversationId !== selectedConversationId
      || (!discard.editOnly && !discard.turn.serverEntryId && !queuedTurns.includes(discard.turn)))) closeDiscard()
  }, [discard, selectedConversationId, queuedTurns])
  // Why Clear context and Compact are unavailable right now, for their tooltips; null when nothing blocks them.
  const idleActionBlocked = switchingProvider ? 'Wait for the selection to finish saving.' : idleContextActionBlocked({ working: Boolean(activeRun), compacting: Boolean(pendingCompaction) || manualCompacting,
    queued: queueBlocksIdleActions })
  const slashMenu = useSlashCommandMenu({
    catalog: commandCatalog,
    conversationId: selectedConversationId,
    draft: messageContent,
    enabled: !editedQueuedTurn && !editedTurn,
    complete: (draft) => {
      const conversationId = selectedConversationId
      if (conversationId) setComposerDrafts((current) => setComposerDraft(current, conversationId, draft))
    },
  })
  // The caret decides which MCP prompt argument the argument menu helps with.
  const [caret, setCaret] = useState(0)
  const textarea = slashMenu.inputProps.ref
  // A chosen suggestion's caret, placed in the commit that renders its draft. A later frame would be too late: keys
  // typed in between would land at the end and the caret then jump back before them, splitting the text.
  // It applies only to the commit right after the choice (state updates of one event commit together), and only when
  // that commit shows the chosen draft in the same conversation; otherwise it is dropped, never kept for a later match.
  const pendingCaret = useRef<{ conversationId: string; draft: string; position: number } | null>(null)
  useLayoutEffect(() => {
    const pending = pendingCaret.current
    if (!pending) return
    pendingCaret.current = null
    const element = textarea.current
    if (element && pending.conversationId === selectedConversationId && element.value === pending.draft)
      element.setSelectionRange(pending.position, pending.position)
  })
  // The box grows with its text through CSS `field-sizing: content`. Browsers without it (Firefox, older Safari) would
  // keep two rows however long the message: there the height follows the content here, under the same CSS maximum.
  useLayoutEffect(() => {
    const element = textarea.current
    if (!element || typeof CSS !== 'undefined' && CSS.supports('field-sizing', 'content')) return
    element.style.height = 'auto'
    element.style.height = `${element.scrollHeight}px`
  }, [messageContent, textarea])
  const argumentMenu = useMcpArgumentMenu({
    catalog: commandCatalog,
    conversationId: selectedConversationId,
    draft: messageContent,
    caret,
    enabled: !editedQueuedTurn && !editedTurn,
    inputRef: textarea,
    complete: (draft, position) => {
      const conversationId = selectedConversationId
      if (!conversationId) return
      pendingCaret.current = { conversationId, draft, position }
      setComposerDrafts((current) => setComposerDraft(current, conversationId, draft))
      setCaret(position)
    },
  })
  const attachmentInput = useRef<HTMLInputElement>(null)
  const [fileLimitsFor, setFileLimitsFor] = useState<string | null>(null)
  const [resourcePickerFor, setResourcePickerFor] = useState<string | null>(null)
  const resourceServers = mcpSelection?.servers.filter((server) => mcpServerInUse(server) && server.capabilities?.resources === true) ?? []
  const waitingForContext = !executionScopes && !editedTurn && !editedQueuedTurn
  const lengthNote = composerLengthNote(messageContent.length)
  const attachDisabled = Boolean(editedQueuedTurn) || Boolean(editedTurn) || uploadingAttachments || stagedAttachments.length >= MAX_UPLOAD_FILES
  // Typing on a short phone screen, styles.css sets aside the channel chatter toggle, the composer's label, the pane switch and
  // the Runtime strip; More (shown only then) brings them back until focus leaves the composer.
  // Only the message box starts the typing layout. Focusing a button (Retry,
  // Context, Attach) must not move that button between press and release.
  const [layout, setLayout] = useState<'idle' | 'typing' | 'more'>('idle')
  const composing = layout !== 'idle'
  const moreShown = layout === 'more'
  const pressed = useRef(false)
  useEffect(() => {
    if (!composing) return
    // A press outside the composer can blur the box before the click lands.
    // Touch browsers also send this mouse pair, after their pointerup.
    const press = () => { pressed.current = true }
    const release = () => {
      if (!pressed.current) return
      pressed.current = false
      if (!textarea.current?.form?.contains(document.activeElement)) setLayout('idle')
    }
    document.addEventListener('mousedown', press, true)
    document.addEventListener('mouseup', release, true)
    document.addEventListener('dragend', release, true)
    window.addEventListener('blur', release)
    return () => {
      pressed.current = false
      document.removeEventListener('mousedown', press, true)
      document.removeEventListener('mouseup', release, true)
      document.removeEventListener('dragend', release, true)
      window.removeEventListener('blur', release)
    }
  }, [composing, textarea])
  const moreButton = useRef<HTMLButtonElement>(null)
  const cachedTokens = latestRun?.cachedPromptTokens ?? null
  const cacheWriteTokens = latestRun?.cacheWritePromptTokens ?? null
  const callMetrics = latestRun?.providerMetrics ? providerMetricsLabel(latestRun.providerMetrics) : ''
  const hasUsage = cachedTokens !== null || cacheWriteTokens !== null || callMetrics !== ''
  useLayoutEffect(() => {
    // Restoring the bars can push the control itself below a phone keyboard.
    // Keep Less and Send in reach without moving the caret or the transcript.
    if (moreShown) moreButton.current?.scrollIntoView({ block: 'nearest' })
  }, [moreShown])
  // The skill picker belongs to the conversation it was opened in. A queued message being edited keeps its skills.
  const [skillPickerFor, setSkillPickerFor] = useState<string | null>(null)
  const skillPickerOpen = skillPickerFor !== null && skillPickerFor === selectedConversationId && !editedQueuedTurn && !savingEdit
  const [displayOptionsFor, setDisplayOptionsFor] = useState<string | null>(null)
  const displayOptionsOpen = displayOptionsFor !== null && displayOptionsFor === selectedConversationId
  const displayOptionsId = useId()
  const displayButton = useRef<HTMLButtonElement>(null)
  const displayPanel = useRef<HTMLDivElement>(null)
  const closeDisplayOptions = () => {
    setDisplayOptionsFor(null)
    displayButton.current?.focus()
  }
  useEffect(() => {
    if (!displayOptionsOpen) return
    displayPanel.current?.querySelector('input')?.focus()
    const outside = (event: PointerEvent) => {
      if (event.target instanceof Node && !displayPanel.current?.contains(event.target)
        && !displayButton.current?.contains(event.target)) setDisplayOptionsFor(null)
    }
    document.addEventListener('pointerdown', outside)
    return () => document.removeEventListener('pointerdown', outside)
  }, [displayOptionsOpen])
  return (<>
    <form className="message-form" data-composing={composing || undefined} data-composer-more={moreShown || undefined} onSubmit={postMessage}
      onBlur={(event) => { if (!pressed.current && !event.currentTarget.contains(event.relatedTarget)) setLayout('idle') }}>
      {/* The placeholder and the edit banners say the same to the eye; the size of the draft stands in the status. */}
      <label className="visually-hidden" htmlFor="message">{messageLabel}</label>
      {executionScopes?.conversationId === selectedConversationId && executionScopes.scopes.some((scope) => scope.kind === 'isolated') && (
        <label>
          Context to continue
          <select value={resumeRuns[selectedConversationId!] ?? (executionScopes.selectionRequired ? '' : executionScopes.scopes.find((scope) => scope.kind === 'ordinary')?.resumeRunId ?? '')}
            onChange={(event) => setResumeRuns((current) => ({ ...current, [selectedConversationId!]: event.target.value }))}>
            {executionScopes.selectionRequired && <option value="">Choose a context</option>}
            {executionScopes.scopes.map((scope) => <option key={scope.resumeRunId} value={scope.resumeRunId}>
              {scope.kind === 'ordinary' ? 'Ordinary conversation' : `${formatDateTime(scope.createdAt)} · ${scope.resumeRunId.slice(0, 8)}`}
            </option>)}
          </select>
        </label>
      )}
      {editedQueuedTurn && (
        <div className="queue-edit-banner">
          <span role="status">{queuedEditBusy ? `${queuedEditBusy} queued message…`
            : queuedEditProblem?.message ?? `Editing queued message ${editedPosition}; saving keeps its queue position.`}</span>
          {latestQueued && <details className="queue-latest" key={latestQueued.queueVersion}>
            <summary>Review the current message</summary>
            <KeyboardScrollable as="div" className="queue-latest-content" label="Current queued message" contentKey={latestQueued.queueVersion}>
              <p>{latestQueued.content}</p>
              {latestQueued.attachments.map(file => <p key={file.id}>File · {file.fileName}</p>)}
              {latestQueued.skills?.map(skill => <p key={skill.id}>Skill · {skill.title}</p>)}
            </KeyboardScrollable>
          </details>}
          {queuedEditProblem && <button type="button" onClick={() => cancelQueuedTurnEdit(true)}
            title="Keep just your text. This does not send it or transfer queued files or skills.">Use text as draft</button>}
          <button disabled={savingEdit} onClick={() => setDiscard({ conversationId: selectedConversationId, turn: editedQueuedTurn, editOnly: true })}
            type="button">Cancel edit</button>
        </div>
      )}
      {editedTurn && (
        <div className="turn-edit-banner" role="status">
          <span>Editing your message from {formatDateTime(editedTurn.createdAt)}. {turnEditNotice(editedTurn, { heldMessages: queuedTurns.length, replacesRewind: editReplacesRewind })}</span>
          <button disabled={sendingTurnEdit} onClick={cancelTurnEdit} type="button">Cancel edit</button>
        </div>
      )}
      {stagedSkills.length > 0 && (
        <ul className="staged-skills" aria-label="Skills attached to this message">
          {stagedSkills.map((skill) => (
            <li key={skill.id} title={skill.origin === 'user' ? 'Your skill' : 'A learned skill'}>
              <span>Skill: {skill.title}</span>
              <button aria-label={`Remove skill ${skill.title}`} disabled={Boolean(editedQueuedTurn) || savingEdit} onClick={() => {
                removeStagedSkill(skill.id)
                textarea.current?.focus()
              }} type="button">×</button>
            </li>
          ))}
        </ul>
      )}
      {skillNote && <p className="attachment-notice" role="status">{skillNote}</p>}
      {attachedSizeNote(stagedSkills) && (
        <p className="attachment-notice skill-size-note" role="status">{attachedSizeNote(stagedSkills)}</p>
      )}
      <textarea
        {...slashMenu.inputProps}
        {...argumentMenu.suggestionProps}
        onFocus={() => { setLayout(current => current === 'idle' ? 'typing' : current); slashMenu.inputProps.onFocus(); argumentMenu.onFocus() }}
        onBlur={(event) => { slashMenu.inputProps.onBlur(event); argumentMenu.onBlur(event) }}
        onSelect={(event) => setCaret(event.currentTarget.selectionStart)}
        aria-describedby="message-queue-status"
        aria-keyshortcuts="Enter"
        id="message"
        readOnly={savingEdit}
        maxLength={COMPOSER_MAX_LENGTH}
        placeholder={editedTurn || editedQueuedTurn ? 'Edit your message' : 'Message or / for commands'}
        rows={1}
        value={messageContent}
        onChange={(event) => {
          const conversationId = selectedConversationId
          if (!conversationId) return
          setComposerDrafts((current) => setComposerDraft(current, conversationId, event.target.value))
          setCaret(event.target.selectionStart)
        }}
        onPaste={(event: ClipboardEvent<HTMLTextAreaElement>) => {
          const files = Array.from(event.clipboardData.files)
          if (!composerPasteAttachesFiles(event.clipboardData.types, files.length, event.clipboardData.getData('text/plain'))) return
          event.preventDefault()
          uploadAttachments(files)
        }}
        onKeyDown={(event: KeyboardEvent<HTMLTextAreaElement>) => {
          if (slashMenu.handleKeyDown(event) || argumentMenu.handleKeyDown(event)) return
          if (!shouldSubmitComposerKey(
            event.key,
            event.shiftKey,
            event.nativeEvent.isComposing,
            event.nativeEvent.keyCode,
          )) return
          event.preventDefault()
          event.currentTarget.form?.requestSubmit()
        }}
      />
      {slashMenu.menu}
      {argumentMenu.menu}
      <div className="attachment-controls">
        <input
          disabled={Boolean(editedQueuedTurn) || Boolean(editedTurn)}
          hidden
          multiple
          onChange={(event) => {
            uploadAttachments(event.target.files)
            // The files are taken (or refused). A kept value would make choosing the same file again change nothing.
            event.target.value = ''
          }}
          ref={attachmentInput}
          type="file"
        />
        <button
          disabled={attachDisabled}
          title={`Attach files, or drop them on the conversation · ${attachmentLimitsText}`}
          onClick={() => attachmentInput.current?.click()}
          type="button"
        >
          <Icon name="paperclip" /><span className="attach-label">{uploadingAttachments ? 'Uploading…' : 'Attach files'}</span>
        </button>
        {resourceServers.length > 0 && <button
          aria-haspopup="dialog"
          disabled={attachDisabled}
          title="Attach MCP resource"
          onClick={() => setResourcePickerFor(selectedConversationId)}
          type="button"
        >
          <Icon name="link" /><span className="attach-label">Attach MCP resource</span>
        </button>}
        <span><button type="button" className="file-limits" aria-haspopup="dialog"
          onClick={() => setFileLimitsFor(selectedConversationId)}>File limits</button></span>
      </div>
      {/* Each popup takes the focus of a press on its own text or space (tabIndex -1). Without that the press would focus the
          page's main area around it, which looks here as if the focus had left by keyboard. */}
      <div className="composer-skill-attach" onBlur={(event) => {
        if (event.relatedTarget && !event.currentTarget.contains(event.relatedTarget)) {
          setDisplayOptionsFor(null)
          setSkillPickerFor(null)
        }
      }}>
        <button aria-expanded={skillPickerOpen} aria-haspopup="dialog" aria-label="Attach a skill" className="composer-skill-button"
          data-skill-picker-toggle="" disabled={!selectedConversationId || Boolean(editedQueuedTurn) || savingEdit}
          onClick={() => { setDisplayOptionsFor(null); setSkillPickerFor(skillPickerOpen ? null : selectedConversationId) }}
          title={editedQueuedTurn ? 'A queued message keeps the skills it was queued with.' : 'Attach a skill from the Skill Library to this message'} type="button">
          <Icon name="sparkles" /><span className="composer-skill-label">Skills</span>{stagedSkills.length > 0 && <span className="count-badge">{stagedSkills.length}</span>}
        </button>
        {skillPickerOpen && <SkillPicker onChoose={attachSkill} onClose={() => setSkillPickerFor(null)}
          returnFocus={textarea} staged={stagedSkills} />}
        <button aria-controls={displayOptionsOpen ? displayOptionsId : undefined} aria-expanded={displayOptionsOpen}
          aria-haspopup="dialog" aria-label="Conversation display options" className="composer-skill-button"
          disabled={!selectedConversationId} ref={displayButton}
          onClick={() => { setSkillPickerFor(null); setDisplayOptionsFor(displayOptionsOpen ? null : selectedConversationId) }}
          title="Conversation display options" type="button"><Icon name="gear" /></button>
        {displayOptionsOpen && <div aria-label="Conversation display options" className="skill-picker composer-display-options"
          id={displayOptionsId} ref={displayPanel} role="dialog" tabIndex={-1} onKeyDown={(event) => {
            if (event.key !== 'Escape') return
            event.preventDefault()
            event.stopPropagation()
            closeDisplayOptions()
          }}>
          <div className="composer-popover-heading">
            <strong>Display options</strong>
            <button className="link-button" type="button" onClick={closeDisplayOptions}>Done</button>
          </div>
          <TranscriptViewToggles expandReasoningBlocks={expandReasoningBlocks} setExpandReasoningBlocks={setExpandReasoningBlocks}
            expandTools={expandTools} setExpandTools={setExpandTools} setShowInjections={setShowInjections} showInjections={showInjections} />
        </div>}
      </div>
      {stagedAttachments.length > 0 && (
        <ul className="staged-attachments" aria-label="Files ready to send">
          {stagedAttachments.map((attachment) => (
            <li key={attachment.id}>
              <div className="attachment-item-main">
                <AttachmentInlineMedia attachment={attachment} />
                <span>
                  <strong>{attachment.fileName}</strong>
                  <small>{attachmentKindLabel(attachment.kind)} · {attachment.mediaType ?? 'type unknown'} · {compactByteCount(attachment.byteLength)}</small>
                </span>
              </div>
              <button
                aria-label={`Remove ${attachment.fileName}`}
                className="icon-button"
                onClick={(event) => {
                  // The button goes with its file: focus moves to the next file's, or to the message box after the last.
                  const row = event.currentTarget.closest('li')
                  const next = (row?.nextElementSibling ?? row?.previousElementSibling)?.querySelector<HTMLElement>(':scope > button')
                  void removeStagedAttachment(attachment.id).then(() => focusIfDropped(() => next?.isConnected ? next : textarea.current))
                }}
                title="Remove"
                type="button"
              ><Icon name="close" /></button>
            </li>
          ))}
        </ul>
      )}
      {lengthNote && <p className="attachment-notice composer-length-note" role="status">{lengthNote}</p>}
      {attachmentNotices.length > 0 && <KeyboardScrollable as="div" className="attachment-notices" contentKey={attachmentNotices} label="Notices about the files">
        {attachmentNotices.map((notice, index) => <p className="attachment-notice" key={index} role="status">{notice}</p>)}
      </KeyboardScrollable>}
      {attachmentError && <p className="attachment-error" role="alert">{attachmentError}</p>}
      {/* With its usage hidden the status is one line, cut short if need be, except for the reason a queued message failed. */}
      <div className="queue-status" data-one-line={(hasUsage && !showUsage && !failedQueuedTurn) || undefined} id="message-queue-status">
        <div className="queue-status-text" id="message-queue-status-text">
          <span aria-atomic="true" aria-live="polite" className="composer-status-text" role="status"
            title="Exact measurement of a stored-context server snapshot; excludes the draft and transient runtime metadata. Observed changes invalidate it. Private skill delivery, other-tab changes and provider runtime changes may require a new snapshot. Output space is not reserved; not live usage or a compaction countdown.">
            {contextStatus}
          </span>
          {draftTokens !== null && <span className="draft-size">Draft · {draftTokens.toLocaleString()} tokens</span>}
          {showUsage && cachedTokens !== null && (
            <span className="cache-status" role="status">
              Prompt cache · {cachedTokens.toLocaleString()} cached token{cachedTokens === 1 ? '' : 's'}
            </span>
          )}
          {showUsage && cacheWriteTokens !== null && (
            <span className="cache-status">
              Prompt cache · {cacheWriteTokens.toLocaleString()} written token{cacheWriteTokens === 1 ? '' : 's'}
            </span>
          )}
          {showUsage && callMetrics && (
            <span className="provider-metrics-status" role="status"
              title="Counts and timings describe the latest provider call. TTFT is observed by Harness, from request dispatch to the first meaningful text, reasoning, or tool-call output. Phase averages are backend-computed for that same call; the input phase average excludes cached tokens.">
              {callMetrics}
            </span>
          )}
        </div>
        {hasUsage && <button aria-controls="message-queue-status-text" aria-expanded={showUsage} className="usage-toggle" onClick={() => setShowUsage(!showUsage)}
          title={showUsage ? 'Hide the token counts and speeds of the latest reply' : 'Show the token counts and speeds of the latest reply'} type="button">
          Usage<Icon name="chevronDown" />
        </button>}
      </div>
      {queuedTurns.length > 0 && activeRun && (
        <details className="queue-explanation" id="queue-explanation">
          <summary>{queuedTurns.some(turn => !turn.serverEntryId)
            ? 'Keep this tab open for unsent messages.'
            : 'Messages run in order. Stop keeps the queue.'}</summary>
          <p>{QUEUE_EXPLANATION}
            {activeRun.status === 'running' && !steerInterrupts ? ` ${STEER_EXPLANATION}` : ''}</p>
        </details>
      )}
      {queuedTurns.length > 0 && !activeRun && queueHold && (
        <p className="queue-explanation" id="queue-explanation" role="status">{QUEUE_HOLD_EXPLANATION}</p>
      )}
      {queuedTurns.length > 0 && (
        <ol aria-describedby={activeRun || queueHold ? 'queue-explanation' : undefined} aria-label="Queued turns" className="queued-turn-list">
          {queuedTurns.map((turn, index) => (
            <li className={turn.phase === 'editing' ? 'editing' : undefined} key={turn.queueVersion ? `${turn.id}:${turn.queueVersion}` : turn.id}>
              <span className="queued-turn-preview">
                {index + 1}. {queuedTurnPreview(turn.content)}{(turn.attachmentIds?.length ?? 0) > 0
                  ? ` · ${turn.attachmentIds!.length} file${turn.attachmentIds!.length === 1 ? '' : 's'}`
                  : ''}{(turn.skills?.length ?? 0) > 0
                  ? ` · ${turn.skills!.length} skill${turn.skills!.length === 1 ? '' : 's'}`
                  : ''}
              </span>
              <span className="queued-turn-phase">
                {turn.busyLabel ?? (steeringQueuedTurnId === turn.id
                  ? 'Steering'
                  : turn.phase === 'dispatching'
                    ? 'Sending'
                    : turn.phase === 'editing'
                      ? 'Editing'
                      : turn.phase === 'failed' ? 'Failed' : 'Waiting')}
              </span>
              {turn.phase !== 'dispatching' && !turn.busyLabel && (
                <span className="queued-turn-actions">
                  {turn.id === failedQueuedTurn?.id && (
                    <button aria-label={`Retry queued turn ${index + 1}`} className="queue-retry"
                      disabled={steeringQueuedTurnId === turn.id}
                      onClick={retryFailedQueuedTurn} type="button">Retry</button>
                  )}
                  {index === 0 && activeRun?.status === 'running'
                    && turn.phase !== 'editing' && !turn.steerRunId && !turn.answerToQuestionId && !turn.resumeRunId && (
                      <button
                        aria-label={steerInterrupts ? 'Stop the active run and send the first queued turn now' : 'Steer active run with first queued turn'}
                        className="queue-steer"
                        disabled={Boolean(steeringQueuedTurnId)
                          || (turn.attachmentIds?.length ?? 0) > 0}
                        onClick={() => steerQueuedHead(turn)}
                        title={(turn.attachmentIds?.length ?? 0) > 0
                          ? 'Queued messages with files run as normal turns so attachments are preserved.'
                          : steerInterrupts
                            ? 'This provider cannot take a message while it works: this stops the active run and sends the queued message as the next turn.'
                            : 'Steer: put this message into the work that is running now, instead of leaving it queued for a turn of its own. Providers whose tools Harness runs receive it after the current tool step; if the run finishes first, it becomes the next turn.'}
                        type="button"
                      >{steerInterrupts ? 'Interrupt' : 'Steer'}</button>
                    )}
                  {turn.phase !== 'editing' && !turn.steerRunId && (
                    <button
                      aria-label={`Edit queued turn ${index + 1}`}
                      className="queue-edit"
                      onClick={() => beginQueuedTurnEdit(turn)}
                      type="button"
                    >Edit</button>
                  )}
                  <button
                    aria-label={turn.steerRunId ? `Forget steering attempt ${index + 1}` : `Delete queued turn ${index + 1}`}
                    className="queue-discard"
                    disabled={Boolean(turn.phase === 'editing' && queuedEditProblem)}
                    onClick={() => setDiscard({ conversationId: selectedConversationId, turn, editOnly: false })}
                    type="button"
                  >{turn.steerRunId ? 'Forget' : 'Delete'}</button>
                </span>
              )}
              {turn.id === failedQueuedTurn?.id && turn.error && (
                <span className="queued-turn-error" role="alert">{turn.error}</span>
              )}
            </li>
          ))}
        </ol>
      )}
      <div className="composer-actions">
        {/* A press keeps the focus (and the on-screen keyboard) in the message box. */}
        <button aria-expanded={moreShown} className="composer-more" ref={moreButton} onClick={() => setLayout(moreShown ? 'typing' : 'more')}
          onMouseDown={(event) => event.preventDefault()} title={moreShown ? 'Hide extra controls while typing' : 'Show navigation, skills, display options, the task ledger and runtime'} type="button">
          {moreShown ? 'Less' : 'More'}
        </button>
        {showChatter !== null && <div className="composer-view-toggles"><label className="reasoning-expand-toggle"
          title="Show other channel messages and the agent’s reply decisions.">
          <input checked={showChatter} onChange={(event) => setShowChatter(event.target.checked)} type="checkbox" />
          Show channel chatter
        </label></div>}
        <ContextActions key={selectedConversationId} attachmentLimits={attachmentLimitsText}
          clear={clearConversationContext} compact={compactConversation} clearing={clearingContext} compacting={manualCompacting}
          blocked={idleActionBlocked ?? (contextEmpty ? 'Available once the conversation has loaded messages.' : null)}
          held={Boolean(queueHold && queuedTurns.length)} questionsOpen={questionsOpen} ledgerOpen={ledgerOpen} status={contextStatus} />
        <button aria-describedby={switchingProvider ? 'selection-pending' : waitingForContext ? 'conversation-context-status' : undefined}
          className="message-submit" disabled={switchingProvider || savingEdit || Boolean(queuedEditProblem) || (editedTurn
          ? sendingTurnEdit || Boolean(activeRun) || Boolean(pendingCompaction) || !messageContent.trim()
          : !executionScopesReady && !editedQueuedTurn || clearingContext || uploadingAttachments || (!messageContent.trim() && stagedAttachments.length === 0 && (editedQueuedTurn?.attachmentIds?.length ?? 0) === 0))} type="submit">
          <Icon name={waitingForContext || switchingProvider ? 'clock' : 'send'} />
          {editedTurn ? (sendingTurnEdit ? 'Sending…' : 'Rewind & send') : editedQueuedTurn ? queuedEditBusy ? `${queuedEditBusy}…` : 'Update' : composerActionLabel(Boolean(activeRun) || pendingCompaction || manualCompacting,
            // Behind a stopped run the next message is sent at once (and the held queue follows it).
            queueHold === 'stopped' ? queuedTurns.filter((turn) => !turn.serverEntryId).length : queuedTurns.length)}
        </button>
      </div>
    </form>
    {discard && discard.conversationId === selectedConversationId && <Dialog
      title={discard.editOnly ? 'Discard queued message edit?' : discard.turn.steerRunId ? 'Forget this steering attempt?' : 'Delete queued message?'}
      size="small" onClose={closeDiscard}
      footer={<>
        <button data-autofocus onClick={closeDiscard} type="button">{discard.editOnly ? 'Keep editing' : 'Cancel'}</button>
        <button className="danger-button" disabled={Boolean(editingDiscarded && savingEdit)}
          onClick={() => {
            closeDiscard()
            if (discard.editOnly) {
              if (discard.turn === editedQueuedTurn) cancelQueuedTurnEdit()
            } else discardQueuedTurn(discard.turn)
          }} type="button">{discard.editOnly ? 'Discard edit' : discard.turn.steerRunId ? 'Forget attempt' : 'Delete message'}</button>
      </>}>
      <p>{discard.editOnly ? 'Your edits will be lost. This does not change the queue.'
        : discard.turn.steerRunId ? 'This removes the local retry. It does not cancel delivery or remove a message from the server.'
        : `This removes the queued message${discard.turn.attachmentIds?.length ? ' and its attached files' : ''}${editingDiscarded ? ' and discards your edit' : ''}.`}</p>
      <p>{queuedTurnPreview(discard.editOnly ? messageContent : discard.turn.content, 240)}</p>
    </Dialog>}
    {fileLimitsFor && fileLimitsFor === selectedConversationId && <Dialog title="File limits" size="small" onClose={() => setFileLimitsFor(null)}>
      <p>{attachmentLimitsText}</p>
      <p>Choose Attach files, drop files anywhere on the conversation, or paste them into the message box.</p>
    </Dialog>}
    {/* Outside the message form: the picker's template form must not nest in it or submit it. */}
    {resourcePickerFor !== null && resourcePickerFor === selectedConversationId && resourceServers.length > 0 && <LazyView label="MCP resources"
      wrap={content => <Dialog className="mcp-resource-dialog" onClose={() => setResourcePickerFor(null)} size="large" title="Attach MCP resource">{content}</Dialog>}><McpResourcePicker
        conversationId={resourcePickerFor}
        onAttached={(attachments) => stageMcpAttachments(resourcePickerFor, attachments)}
        onClose={() => setResourcePickerFor(null)}
        servers={resourceServers}
      /></LazyView>}
  </>)
})

/** Display settings for the composer menu and the read-only subagent transcript. */
export function TranscriptViewToggles({ expandReasoningBlocks, expandTools, showInjections, setExpandReasoningBlocks, setExpandTools, setShowInjections }: {
  expandReasoningBlocks: boolean; expandTools: boolean; showInjections: boolean
  setExpandReasoningBlocks: (value: boolean) => void; setExpandTools: (value: boolean) => void; setShowInjections: (value: boolean) => void
}) {
  return <div className="composer-view-toggles">
    <label className="reasoning-expand-toggle">
      <input checked={expandReasoningBlocks} onChange={(event) => setExpandReasoningBlocks(event.target.checked)} type="checkbox" />
      Expand Reasoning
    </label>
    <label className="reasoning-expand-toggle" title="Show everything Harness adds to the model's input, where and when it was added.">
      <input checked={showInjections} onChange={(event) => setShowInjections(event.target.checked)} type="checkbox" />
      Show Injections
    </label>
    <label className="reasoning-expand-toggle">
      <input checked={expandTools} onChange={(event) => setExpandTools(event.target.checked)} type="checkbox" />
      Expand Tools
    </label>
  </div>
}

/** Phones group the infrequent context operations behind one control. The
 * same actions and confirmation apply at either width, scoped to this chat. */
function ContextActions({ clear, compact, clearing, compacting, blocked, held, questionsOpen, ledgerOpen, status, attachmentLimits }: {
  attachmentLimits: string
  clear: () => void
  compact: () => void
  clearing: boolean
  compacting: boolean
  blocked: string | null
  held: boolean
  questionsOpen: boolean
  ledgerOpen: boolean
  status: string
}) {
  const [open, setOpen] = useState(false)
  const disabled = blocked !== null || clearing || compacting
  const clearNote = `The transcript stays visible, but the next message starts with no prior conversation context.${questionsOpen ? ' The agent’s open questions close unanswered.' : ''}${ledgerOpen ? ' The Task Ledger is emptied.' : ''}`
  const compactNote = 'Summarize older conversation history using the current provider settings.'
  const heldNote = held ? ' Queued messages stay queued.' : ''
  const clearButton = <ConfirmButton className="manual-compaction" confirmLabel="Confirm clear" disabled={disabled}
    message={`Clear the model context for this conversation? ${clearNote}${heldNote}`}
    title={blocked ?? clearNote} onConfirm={() => { setOpen(false); clear() }}>
    {clearing ? 'Clearing…' : 'Clear context'}
  </ConfirmButton>
  const compactButton = <button className="manual-compaction" disabled={disabled}
    onClick={() => { setOpen(false); compact() }} title={blocked ?? compactNote} type="button">
    {compacting ? 'Compacting…' : 'Compact'}
  </button>
  return <>
    <button aria-haspopup="dialog" className="context-toggle" type="button" onClick={() => setOpen(true)}>
      <Icon name="context" />Context
    </button>
    {open
      ? <Dialog className="context-dialog" title="Conversation context" description={status} size="small" onClose={() => setOpen(false)}>
          {blocked && <p className="storage-warning" role="status">{blocked}</p>}
          {held && <p>{heldNote}</p>}
          <details className="context-file-limits"><summary>File limits</summary><p>{attachmentLimits}</p></details>
          <div className="context-operation">
            <p>{compactNote}</p>
            {compactButton}
          </div>
          <div className="context-operation">
            <p>{clearNote}</p>
            {clearButton}
          </div>
        </Dialog>
      : <div className="context-inline">{clearButton}{compactButton}</div>}
  </>
}
