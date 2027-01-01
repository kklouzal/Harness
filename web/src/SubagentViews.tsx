// The Chat page's subagent views (subagents.ts): the team tree under the composer, Main first, beside the team's
// read-only messages (TeamMessages.tsx), and the read-only transcript of a selected child conversation. The child's transcript has its own live state, read from the
// child conversation's own SSE stream and REST history, so the parent conversation's live state, queued turns and
// composer stay untouched while a child is shown.
import { formatTime } from './dateTime.ts'
import { memo, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent, type ReactNode, type RefObject } from 'react'
import { applyAssistantDelta, isAssistantDelta, visiblePartialText, type PartialAssistant } from './assistantDelta.ts'
import { createCompactionReader, latestFailedCompaction as findLatestFailedCompaction, mergeHistoricalCompactions } from './compactionHistory.ts'
import { createCompactionTextLoader, type CompactionText } from './compactionText.ts'
import { waitingMessages } from './pendingSteering.ts'
import { projectedQuestionExecutionIds, questionCards, questionTerminalMessageIds, type QuestionTool } from './askUser.ts'
import { ApiError, api, createRequestId, failureText, jsonRequest, mergeOrdered } from './appApi.ts'
import {
  applyToolCallPiece, applyToolCallStart, decodePendingQuestionReceipts, isConversationState, isToolCallStart, reconcileReadMembership,
  reconcileToolCallStarts, reconcileToolExecutions, settleToolCallStarts, snapshotNeedsHistoryReconciliation, type LiveToolCallStart,
} from './appState.ts'
import type { ConversationCompaction, ConversationState, MaintenanceFailure, Message, PendingSteering, ReasoningMessage, Run, ToolExecution } from './appTypes.ts'
import { ChatLiveTail } from './ChatLiveTail.tsx'
import { decodeServerTime, nextServerClockOffset } from './serverClock.ts'
import { liveOrKeptPartial, providerWaitHeadline } from './providerWait.ts'
import { ChatTranscript } from './ChatTranscript.tsx'
import { createContentLoader, type ContentLoader } from './contentLoader.ts'
import {
  historyFloorAfterRead, historyFloorOfSnapshot, historyRelease, readHistory, releasedHistoryFloor, withinHistoryWindow,
  type HistoryFloor,
} from './historyWindow.ts'
import { isProviderProgress, tokensPerSecondLabel, workingActivity, type ProviderProgress } from './providerTelemetry.ts'
import { decodeReasoningContentRow, mergeReasoningMessages, reasoningContentPath } from './reasoningContent.ts'
import { openReconnectingEventSource } from './reconnectingEventSource.ts'
import { sessionEventSource, streamRefusal } from './sessionEventStream.ts'
import { reconcileRuns } from './runStatus.ts'
import {
  childRunStatus, isLiveSubagent, isWorkingSubagent, subagentBranchLabel, subagentCounts, subagentEndReason, subagentStatusDescription, subagentStatusLabel, subagentTree, tokenCountLabel,
  teamBudgetLabel, waitingForLabel, type MainStatus, type Subagent, type SubagentStatus, type TeamTokenUse,
} from './subagents.ts'
import { stopConversation } from './conversationStop.ts'
import { TeamMessages } from './TeamMessages.tsx'
import { decodeToolOutputRow, toolOutputPath, type ToolOutput } from './toolOutput.ts'
import { hasRunDiagnostic } from './transcript.ts'
import { prepareTranscript } from './transcriptView.ts'
import { useChatHistory } from './useChatHistory.ts'
import { JumpToLatest } from './AppPrimitives.tsx'
import { OpenQuestions, useQuestionStorage } from './QuestionPicker.tsx'
import { removeQuestionDraft } from './questionDrafts.ts'
import { Icon } from './icons.tsx'
import { useContextInjections } from './contextInjections.ts'
import { isMcpToolProgress, type McpElicitation } from './mcp.ts'
import { McpLiveContext, createMcpLiveStore, hostedToolExecutionIds } from './mcpLiveActivity.ts'
import { LiveToolCallContext, createLiveToolCallStore, isToolCallPiece } from './liveToolCalls.ts'
import { AnswerClock } from './answerDeadline.ts'
import { BackgroundCommandContext, useTranscriptBackgroundCommands, withMovedCommandJobs } from './backgroundCommand.ts'
import { useStableCallback } from './workspaceControls.ts'

type ListEntry = {
  key: string; title: string; handle: string | null; status: MainStatus; rate: number | null
  tokens: { input: number; output: number } | null; retiresAt: string | null
  /** Null for Main; a member's tree level (1 at the top) and its parent as the tree shows it. */
  member: { subagent: Subagent; level: number; orphanOf: string | null } | null
  /** An isolated member's branch and its merge state (subagentBranchLabel). */
  branch: { name: string; label: string; unmerged: boolean } | null
}

const TEAM_TABS = [{ value: 'members', label: 'Members' }, { value: 'messages', label: 'Team messages' }] as const

/**
 * The conversation's team under the composer: Main, then its listed subagents as a tree (subagentTree: each member's own
 * members indented under it, newest first at each level). A toolbar of buttons in the tree's flat order (a vertical list on
 * wide screens, a horizontal strip on phones): Tab enters it at the shown entry, either arrow axis, Home and End move between
 * entries, and the shown one carries aria-current. Finished children are dimmed and keep their final status. A tab beside
 * it shows the team's board and messages instead (TeamMessages.tsx). Its heading closes the list: one line is left, which
 * says how many work, wait and are done, and keeps a button for what failed.
 */
export const SubagentList = memo(function SubagentList({ main, subagents, truncated, selectedConversationId, select, teamConversationId, teamOpen, teamRefreshKey, setTeamOpen, teamTokens = null, open, setOpen, stopAll, stoppingAll }: {
  /** Stops Main and every subagent at work; offered while one is. */
  stopAll: () => void
  stoppingAll: boolean
  open: boolean
  setOpen: (open: boolean) => void
  /** The team's token use against its budget this turn, when a budget is set. */
  teamTokens?: TeamTokenUse | null
  main: { status: MainStatus; rate: number | null }
  subagents: readonly Subagent[]
  truncated: boolean
  /** The shown child's conversation, or null when Main is shown. */
  selectedConversationId: string | null
  select: (subagent: Subagent | null) => void
  /** The team's root conversation, whether its messages are shown, and what rereads them (the snapshot's teamMessagesVersion). */
  teamConversationId: string
  teamOpen: boolean
  teamRefreshKey: unknown
  setTeamOpen: (open: boolean) => void
}) {
  const entries = useMemo((): ListEntry[] => [
    { key: 'main', title: 'Main', handle: null, status: main.status, rate: main.rate, tokens: null, retiresAt: null, member: null, branch: null },
    ...subagentTree(subagents).map(({ subagent: item, level, orphanOf }) => ({ key: item.id, title: item.title, handle: item.handle,
      status: item.status, rate: item.outputTokensPerSecond, tokens: { input: item.promptTokens, output: item.completionTokens },
      retiresAt: item.retiresAt, member: { subagent: item, level, orphanOf },
      branch: item.branch ? { name: item.branch, label: subagentBranchLabel(item)!, unmerged: Boolean(item.unmerged) } : null })),
  ], [main.rate, main.status, subagents])
  const tabsId = useId()
  const tab = teamOpen ? 'messages' : 'members'
  const moveTab = (event: KeyboardEvent<HTMLDivElement>) => {
    if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return
    event.preventDefault()
    const next = event.key === 'Home' ? 'members' : event.key === 'End' ? 'messages' : tab === 'members' ? 'messages' : 'members'
    setTeamOpen(next === 'messages')
    document.getElementById(`${tabsId}-${next}`)?.focus()
  }
  const selectedKey = selectedConversationId === null ? 'main'
    : subagents.find(item => item.conversationId === selectedConversationId)?.id ?? null
  const [focusKey, setFocusKey] = useState<string | null>(null)
  const tabKey = entries.some(entry => entry.key === focusKey) ? focusKey : selectedKey ?? 'main'
  const toolbar = useRef<HTMLDivElement>(null)
  const active = subagents.filter(item => isLiveSubagent(item.status)).length
  const counts = subagentCounts(subagents)
  const failed = subagents.filter(item => item.status === 'failed')
  // The listed members' provider tokens together (retired members leave the list; subagent status has the whole team's).
  const listedTokens = subagents.reduce((sum, item) => ({ input: sum.input + item.promptTokens, output: sum.output + item.completionTokens }),
    { input: 0, output: 0 })
  const budget = teamTokens ? teamBudgetLabel(teamTokens) : null
  const move = (event: KeyboardEvent<HTMLDivElement>) => {
    const index = entries.findIndex(entry => entry.key === tabKey)
    const next = event.key === 'ArrowDown' || event.key === 'ArrowRight' ? Math.min(entries.length - 1, index + 1)
      : event.key === 'ArrowUp' || event.key === 'ArrowLeft' ? Math.max(0, index - 1)
        : event.key === 'Home' ? 0 : event.key === 'End' ? entries.length - 1 : null
    if (next === null) return
    event.preventDefault()
    const key = entries[next]!.key
    setFocusKey(key)
    toolbar.current?.querySelector<HTMLButtonElement>(`[data-entry="${CSS.escape(key)}"]`)?.focus()
  }
  return (
    <section aria-labelledby="subagent-list-title" className="subagent-list" data-collapsed={!open || undefined}>
      <div className="subagent-list-header">
        <h3 id="subagent-list-title"><button aria-controls={open ? `${tabsId}-panel` : undefined} aria-expanded={open} className="subagent-list-toggle"
          onClick={() => setOpen(!open)} title={open ? 'Hide the list' : 'Show the list'} type="button"><Icon name="chevronRight" />Subagents{' '}
          {open || subagents.length === 0 ? <span>{active > 0 ? `${active} active` : 'none active'}</span>
            : <span className="subagent-counts">{counts.map(({ state, text }, index) => <span data-state={state} key={state}>
              {index > 0 && <span className="visually-hidden">, </span>}{text}</span>)}</span>}
          {subagents.length > 0 && <span className="subagent-list-total" title="Provider tokens of the listed subagents together: input / output">
            {' · '}{tokenCountLabel(listedTokens.input)} / {tokenCountLabel(listedTokens.output)} tok</span>}
          {budget && <span className={`subagent-list-budget${budget.exhausted ? ' exhausted' : ''}`}
            title={budget.exhausted ? 'The team token budget for this turn is used up: running subagents are stopped and no new ones start until your next message.'
              : 'Input plus output tokens of all subagents in this turn of the main conversation, against the team token budget (Settings, Subagents).'}>
            {' · '}{budget.text}{budget.exhausted && ' (used up)'}</span>}</button></h3>
        {!open && failed.length > 0 && <button className="subagent-failed" onClick={() => failed.length === 1 ? select(failed[0]!) : setOpen(true)}
          title={failed.map(item => `${item.handle}: ${item.error ?? item.title}`).join('\n')} type="button">
          {failed.length} failed<span>: {failed.map(item => item.handle).join(', ')}</span></button>}
        {subagents.some(isWorkingSubagent) && <button className="danger-button subagent-stop-all" disabled={stoppingAll} onClick={stopAll}
          title="Stops the main agent and all subagents that are still working (/stop all)" type="button">{stoppingAll ? 'Stopping…' : 'Stop all'}</button>}
        {open && <div aria-label="Team views" className="subagent-list-tabs" onKeyDown={moveTab} role="tablist">
          {TEAM_TABS.map(item => <button aria-controls={`${tabsId}-panel`} aria-selected={tab === item.value} id={`${tabsId}-${item.value}`}
            key={item.value} onClick={() => setTeamOpen(item.value === 'messages')} role="tab" tabIndex={tab === item.value ? 0 : -1}
            type="button">{item.label}</button>)}
        </div>}
      </div>
      {open && <div aria-labelledby={`${tabsId}-${tab}`} className="subagent-list-panel" id={`${tabsId}-panel`} role="tabpanel">
      {tab === 'messages' ? <TeamMessages conversationId={teamConversationId} refreshKey={teamRefreshKey} />
        : <div aria-label="Main and subagents" className="subagent-entries" onKeyDown={move} ref={toolbar} role="toolbar">
        {entries.map(entry => {
          const member = entry.member
          // An ended member's status carries why it stopped: the server's reason as its title, and in a few words when known.
          const description = subagentStatusDescription(entry.status, member?.subagent ?? null) ?? member?.subagent.error ?? undefined
          const endReason = member ? subagentEndReason(member.subagent) : null
          const parent = member?.subagent.parentHandle ?? null
          return <button
            aria-current={entry.key === selectedKey ? 'true' : undefined}
            className={`subagent-entry${member && !isLiveSubagent(entry.status) ? ' finished' : ''}`}
            data-entry={entry.key}
            data-level={member?.level}
            key={entry.key}
            onClick={() => { setFocusKey(entry.key); select(member?.subagent ?? null) }}
            onFocus={() => setFocusKey(entry.key)}
            tabIndex={entry.key === tabKey ? 0 : -1}
            type="button"
          >
            <span className="subagent-entry-title" title={entry.handle ? `${entry.handle}: ${entry.title}` : undefined}>
              {entry.handle && <span className="subagent-handle">{entry.handle}</span>}{entry.title}
              {/* The tree shows a listed parent by indentation; an orphan (its parent retired or not listed) names it. */}
              {parent !== null && <span className={`subagent-parent${member?.orphanOf ? ' orphan' : ''}`}> · under {parent}</span>}</span>
            <span className={`subagent-status ${entry.status}`} title={description}>{subagentStatusLabel(entry.status)}
              {member?.subagent.waitingFor && <span className="subagent-waiting-for"> · {waitingForLabel(member.subagent.waitingFor)}</span>}
              {endReason && <span className="subagent-waiting-for"> · {endReason}</span>}
              {entry.retiresAt && <span className="subagent-retires"> · retires {formatTime(entry.retiresAt)}</span>}
              {entry.branch && <span className={`subagent-branch${entry.branch.unmerged ? ' unmerged' : ''}`}
                title={`Own worktree on branch ${entry.branch.name}${entry.branch.unmerged ? '; not merged into the main branch yet' : ''}`}>
                {' · '}{entry.branch.label}</span>}</span>
            {entry.tokens ? <span className="subagent-usage" title="Provider tokens of all its activations: input / output">
              {tokenCountLabel(entry.tokens.input)} / {tokenCountLabel(entry.tokens.output)} tok</span>
              : <span aria-hidden="true" className="subagent-usage" />}
            <span className="subagent-rate" title="Output rate of the latest provider call (output phase average)">
              {entry.rate === null ? <><span aria-hidden="true">—</span><span className="visually-hidden">output rate unknown</span></>
                : tokensPerSecondLabel(entry.rate)}
            </span>
          </button>
        })}
      </div>}
      </div>}
      {open && truncated && tab === 'members' && <p className="subagent-list-note">Only the newest {subagents.length} subagents are listed; active ones are always included.</p>}
    </section>
  )
})

/** Whose read-only transcript is shown: a subagent's (the default), or another conversation the user only reads (a cron job's). */
export type TranscriptSubject = {
  /** The noun in loading and problem texts ("subagent"). */
  noun: string
  /** The banner's lead ("Viewing subagent:"), its region name and its button back. */
  viewing: string; bannerLabel: string; backLabel: string
  /** The transcript region's name. */
  transcriptLabel: string
  /** The banner's button that stops the shown conversation's agent, and what it does; absent when the view offers none. */
  stop?: { label: string; title: string; failure: string }
  /** Whether the conversation's pending question (ask_user) is answered and dismissed here: a scheduled job's, which no
   * other view shows. A subagent has no ask_user. */
  answers?: boolean
}
const SUBAGENT_SUBJECT: TranscriptSubject = { noun: 'subagent', viewing: 'Viewing subagent:', bannerLabel: 'Subagent view', backLabel: 'Back to Main',
  transcriptLabel: 'Subagent transcript',
  stop: { label: 'Stop subagent', title: 'Stops only this subagent. Subagents it started go on. The agent that gave it the work is told and can continue it later.',
    failure: 'The subagent could not be stopped.' } }

/** The banner above a shown child's transcript. */
function SubagentBanner({ subject, title, status, waiting, pausedFor, error, coding, branch, back, stop }: {
  /** Stops the shown conversation's agent, also with Escape where the view offers that; null when it does not work or the view offers no stop. */
  stop: { run: () => void; busy: boolean; error: string | null; onEscape: boolean } | null
  subject: TranscriptSubject; title: string; status: SubagentStatus | null
  /** What it waits for, from the list or a lookup; unknown when neither supplied it. */
  waiting: Pick<Subagent, 'parentHandle' | 'waitingFor'> | 'unknown'
  /** An isolated member's own branch (it works in its own worktree), or null. */
  branch: string | null
  /** What the child's run is paused for (docs/providers.md#provider-outages); null when not paused. */
  pausedFor: string | null
  error: string | null; coding: boolean; back: () => void
}) {
  const banner = useRef<HTMLDivElement>(null)
  // Opened from a transcript link, whose row this view replaced: keep the keyboard position here.
  useEffect(() => { if (document.activeElement === document.body) banner.current?.focus() }, [])
  return (
    <div aria-label={subject.bannerLabel} className="subagent-banner" ref={banner} role="region" tabIndex={-1}>
      <div className="subagent-banner-copy">
        <p><span>{subject.viewing}</span> <strong>{title}</strong>
          {pausedFor !== null
            ? <span className="subagent-status waiting">Paused · {pausedFor}</span>
            : status && <span className={`subagent-status ${status}`} title={subagentStatusDescription(status, waiting)}>{subagentStatusLabel(status)}</span>}</p>
        {coding && (branch
          ? <small>It works in its own worktree on <code>{branch}</code>, which the main conversation merges; the coding bar and inspector
            show the main conversation.</small>
          : <small>It works in this conversation’s worktree; the coding bar and inspector show the main conversation.</small>)}
        {error && <small className="subagent-banner-error">{error}</small>}
        {stop?.error && <small className="subagent-banner-error" role="alert">{stop.error}</small>}
      </div>
      {stop && subject.stop && <button aria-keyshortcuts={stop.onEscape ? 'Escape' : undefined} className="danger-button" disabled={stop.busy} onClick={stop.run} title={subject.stop.title} type="button">
        {stop.busy ? 'Stopping…' : <>{subject.stop.label}{stop.onEscape && <kbd aria-hidden="true" className="stop-key">Esc</kbd>}</>}</button>}
      <button className="secondary-button" onClick={back} type="button">{subject.backLabel}</button>
    </div>
  )
}

/** Shown in the composer's place: a child conversation never takes user input (the server refuses it). */
export function SubagentReadOnlyNote() {
  return <p className="subagent-read-only" role="note">
    Subagents take no messages from you. The main agent talks with them and relays; ask it, and it can continue a subagent.
  </p>
}

type ChildState = {
  messages: Message[]
  reasoningMessages: ReasoningMessage[]
  runs: Run[]
  toolExecutions: ToolExecution[]
  compactions: ConversationCompaction[]
  /** Summaries from before those that the live state lists (compactionHistory.ts). */
  olderCompactions: ConversationCompaction[]
  pendingSteering: PendingSteering | null
  maintenanceFailures: MaintenanceFailure[]
}
const emptyChild: ChildState = { messages: [], reasoningMessages: [], runs: [], toolExecutions: [], compactions: [], olderCompactions: [], pendingSteering: null, maintenanceFailures: [] }
const NO_ELICITATIONS: McpElicitation[] = []
const historyProblem = (noun: string) => `The ${noun}’s full history could not be loaded`

/**
 * A child conversation's transcript and live tail, as the main view renders them, without its controls. Its live
 * window comes from the child's conversation stream; its history (a window of it, older windows on scrolling up,
 * historyWindow.ts) is read only when that live window is partial, after a reconnect, or when the server invalidates it.
 */
export function SubagentTranscript({ showInjections, conversationId, details, coding, back, assistantName, expandReasoningBlocks, expandTools, active,
  subject = SUBAGENT_SUBJECT, summary = null, stopRef }: {
  /** Whose transcript this is, for its texts; a subagent's when omitted. */
  subject?: TranscriptSubject
  /** Shown under the banner, above the transcript (Cron's list of runs). */
  summary?: ReactNode
  /** Where Chat finds the stop for its Escape key: null while there is nothing to stop. */
  stopRef?: RefObject<(() => void) | null>
  conversationId: string
  /** From the parent's list or a lookup; a status of null is read from the child's own run. */
  details: { title: string; status: SubagentStatus | null; error: string | null; waiting: Pick<Subagent, 'parentHandle' | 'waitingFor'> | 'unknown'
    branch?: string | null }
  coding: boolean
  back: () => void
  /** Who writes here: the subagent's own name, or a cron job's agent. */
  assistantName: string | null
  expandReasoningBlocks: boolean
  expandTools: boolean
  showInjections: boolean
  active: boolean
}) {
  const [child, setChild] = useState<ChildState>(emptyChild)
  // The server's clock minus this page's, from this transcript's stream (serverClock.ts): a paused run's times count against it.
  const [serverClockOffset, setServerClockOffset] = useState<number | null>(null)
  // The committed rows, read by the stream's membership check and history reads (as ChatWorkspace's conversationRowsRef).
  const childRef = useRef(child)
  useLayoutEffect(() => { childRef.current = child }, [child])
  // A coalesced history read starts after the commit of the read before it, once the rows reference has caught up:
  // started earlier, it would take that read's rows as changed during it and keep a row it reports deleted.
  const historyFollowUpRef = useRef<(() => void) | null>(null)
  const [historyFollowUp, setHistoryFollowUp] = useState(0)
  useLayoutEffect(() => {
    const start = historyFollowUpRef.current
    historyFollowUpRef.current = null
    start?.()
  }, [historyFollowUp])
  // The held history window, as ChatWorkspace's: undefined until a read succeeds.
  const floorRef = useRef<HistoryFloor | undefined>(undefined)
  const [hasOlderHistory, setHasOlderHistory] = useState(false)
  const olderHistoryRef = useRef<((signal: AbortSignal) => Promise<void>) | null>(null)
  const [loaders, setLoaders] = useState<{ reasoning: ContentLoader<string>; output: ContentLoader<ToolOutput>; compaction: ContentLoader<CompactionText> } | null>(null)
  const [partialAssistant, setPartialAssistant] = useState<PartialAssistant | null>(null)
  const [partialReasoning, setPartialReasoning] = useState<PartialAssistant | null>(null)
  const [toolCallStarts, setToolCallStarts] = useState<LiveToolCallStart[]>([])
  const [providerProgress, setProviderProgress] = useState<ProviderProgress | null>(null)
  const [view, setView] = useState<{ loading: boolean; problem: string | null }>({ loading: true, problem: null })
  const [attempt, setAttempt] = useState(0)
  // The child's own MCP activity: its tool calls' progress and the requests for input they make (answered here).
  const [mcpLive] = useState(createMcpLiveStore)
  const [liveToolCalls] = useState(() => createLiveToolCallStore())
  const [mcpElicitations, setMcpElicitations] = useState<McpElicitation[]>(NO_ELICITATIONS)
  // A subagent's commands move to the background as the main agent's do; a Cron job's do not.
  const commands = useTranscriptBackgroundCommands(conversationId)

  const noun = subject.noun
  const HISTORY_PROBLEM = historyProblem(noun)
  useEffect(() => {
    setChild(emptyChild)
    floorRef.current = undefined
    setHasOlderHistory(false)
    setPartialAssistant(null); setPartialReasoning(null); setToolCallStarts([]); setProviderProgress(null)
    mcpLive.clearProgress(); liveToolCalls.clear(); setMcpElicitations(NO_ELICITATIONS)
    setView({ loading: true, problem: null })
    const controller = new AbortController()
    const reasoning = createContentLoader({
      read: (ids, signal) => api<unknown>(reasoningContentPath(conversationId, ids), { signal }),
      decodeRow: decodeReasoningContentRow,
    })
    const output = createContentLoader({
      read: (ids, signal) => api<unknown>(toolOutputPath(conversationId, ids), { signal }),
      decodeRow: decodeToolOutputRow,
    })
    const compaction = createCompactionTextLoader(conversationId)
    setLoaders({ reasoning, output, compaction })
    // Reads only what the live state leaves out: nothing until it says that it does.
    const compactionReader = createCompactionReader(conversationId)
    let compactionsComplete = true
    const olderCompactions = (floor: HistoryFloor, signal: AbortSignal) =>
      compactionsComplete ? Promise.resolve([]) : compactionReader.cover(floor?.createdAt ?? null, signal)
    const withOlder = (current: ChildState, older: ConversationCompaction[]) => older.length === 0 ? {}
      : { olderCompactions: mergeHistoricalCompactions(current.olderCompactions, older, null) }
    let stopped = false
    let receivedSnapshot = false
    let historyInFlight = false
    let historyRequested = false
    const path = `/api/conversations/${encodeURIComponent(conversationId)}`
    const stop = (problem: string) => {
      stopped = true
      stopEvents()
      controller.abort()
      setView({ loading: false, problem })
    }
    // Coalesced: at most one read in flight, and one more after it when requested meanwhile.
    const reconcileHistory = async () => {
      if (stopped) return
      if (historyInFlight) { historyRequested = true; return }
      historyInFlight = true
      const atStart = childRef.current
      const floorAtStart = floorRef.current
      const versions = {
        messages: new Map(atStart.messages.map(row => [row.id, row])),
        reasoning: new Map(atStart.reasoningMessages.map(row => [row.id, row])),
        runs: new Map(atStart.runs.map(row => [row.id, row])),
        tools: new Map(atStart.toolExecutions.map(row => [row.id, row])),
      }
      try {
        const { from, messages, reasoningMessages: reasoningRows, runs, toolExecutions: tools } = await readHistory(
          conversationId, floorAtStart === undefined ? {} : { from: floorAtStart }, controller.signal)
        const floor = historyFloorAfterRead(from, runs)
        const older = await olderCompactions(floor, controller.signal)
        if (stopped) return
        if (floorAtStart === undefined) {
          // A snapshot set the window meanwhile: these rows are another window's, so read the held one instead.
          if (floorRef.current !== undefined) { historyRequested = true; return }
          floorRef.current = floor
          setHasOlderHistory(floor !== null)
        }
        setChild(current => ({
          ...current,
          messages: reconcileReadMembership(mergeOrdered(current.messages, messages), current.messages, messages, versions.messages),
          reasoningMessages: reconcileReadMembership(mergeReasoningMessages(current.reasoningMessages, reasoningRows),
            current.reasoningMessages, reasoningRows, versions.reasoning),
          runs: reconcileReadMembership(reconcileRuns(current.runs, runs), current.runs, runs, versions.runs),
          toolExecutions: reconcileReadMembership(reconcileToolExecutions(current.toolExecutions, tools), current.toolExecutions, tools, versions.tools),
          ...withOlder(current, older),
        }))
        // A complete read replaces an earlier failed one's notice; other problems stay.
        setView(current => current.problem && !current.problem.startsWith(HISTORY_PROBLEM) ? current : { loading: false, problem: null })
      } catch (reason) {
        if (stopped || controller.signal.aborted) return
        setView({ loading: false, problem: `${HISTORY_PROBLEM} (${reason instanceof Error ? reason.message : 'request failed'}); showing its recent live window.` })
      } finally {
        historyInFlight = false
        if (historyRequested && !stopped) {
          historyRequested = false
          historyFollowUpRef.current = () => { void reconcileHistory() }
          setHistoryFollowUp(value => value + 1)
        }
      }
    }
    // The next older window, merged under the held one (see ChatWorkspace's).
    const loadOlderHistory = async (signal: AbortSignal) => {
      const floor = floorRef.current
      if (!floor || stopped) throw new Error('Older history is no longer available.')
      const read = new AbortController()
      const stopRead = () => read.abort()
      controller.signal.addEventListener('abort', stopRead, { once: true })
      signal.addEventListener('abort', stopRead, { once: true })
      try {
        const { from, messages, reasoningMessages: reasoningRows, runs, toolExecutions: tools } = await readHistory(
          conversationId, { before: floor }, read.signal)
        const next = historyFloorAfterRead(from, [...runs, { id: floor.runId, createdAt: floor.createdAt }])
        const older = await olderCompactions(next, read.signal)
        if (stopped || floorRef.current !== floor) return
        setChild(current => ({
          ...current,
          messages: mergeOrdered(current.messages, messages),
          reasoningMessages: mergeReasoningMessages(current.reasoningMessages, reasoningRows),
          runs: reconcileRuns(current.runs, runs),
          toolExecutions: reconcileToolExecutions(current.toolExecutions, tools),
          ...withOlder(current, older),
        }))
        floorRef.current = next
        setHasOlderHistory(next !== null)
      } finally {
        signal.removeEventListener('abort', stopRead)
        controller.signal.removeEventListener('abort', stopRead)
      }
    }
    olderHistoryRef.current = loadOlderHistory
    const parse = (event: Event): unknown => {
      try { return JSON.parse((event as MessageEvent).data) } catch { return null }
    }
    const stopEvents = openReconnectingEventSource(
      sessionEventSource(`${path}/events?includeOutput=false&liveWindow=true&targetedHistory=true`),
      (events) => {
        events.addEventListener('conversation-state', (event) => {
          const parsed = parse(event)
          if (stopped) return
          if (!isConversationState(parsed, conversationId)) { stop(`Live updates for this ${noun} returned an invalid response and were stopped.`); return }
          const snapshot = parsed as ConversationState
          const membershipChanged = snapshotNeedsHistoryReconciliation(childRef.current, snapshot)
          // The first snapshot sets the window (ChatWorkspace's applySnapshot): this view reads only for a partial one, and
          // a read of the newest window could leave out rows the snapshot put here, which it would then remove.
          if (floorRef.current === undefined) {
            const floor = historyFloorOfSnapshot(snapshot)
            if (floor !== undefined) {
              floorRef.current = floor
              setHasOlderHistory(floor !== null)
            }
          }
          compactionsComplete = snapshot.coverage?.compactionsComplete ?? true
          const held = withinHistoryWindow(floorRef.current ?? null, snapshot, childRef.current.runs)
          setChild(current => ({
            messages: mergeOrdered(current.messages, held.messages),
            reasoningMessages: mergeReasoningMessages(current.reasoningMessages, held.reasoningMessages),
            runs: reconcileRuns(current.runs, held.runs),
            toolExecutions: withMovedCommandJobs(reconcileToolExecutions(current.toolExecutions, held.toolExecutions), snapshot.execJobs),
            compactions: snapshot.compactions,
            olderCompactions: current.olderCompactions,
            pendingSteering: snapshot.pendingSteering ?? null,
            maintenanceFailures: snapshot.maintenanceFailures ?? [],
          }))
          setToolCallStarts(current => settleToolCallStarts(current, snapshot.toolExecutions, snapshot.runs))
          setProviderProgress(current => current && snapshot.runs.some(run => run.id === current.runId
            && (run.status === 'queued' || run.status === 'running')) ? current : null)
          setMcpElicitations(snapshot.mcpElicitations ?? NO_ELICITATIONS)
          mcpLive.retainProgress(snapshot.toolExecutions, snapshot.runs)
          const first = !receivedSnapshot
          receivedSnapshot = true
          if (snapshot.coverage?.historyComplete === false && first || membershipChanged) void reconcileHistory()
          else setView(current => current.problem ? current : { loading: false, problem: null })
        })
        events.addEventListener('conversation-history-invalidated', () => { if (!stopped) void reconcileHistory() })
        events.addEventListener('server-time', (event) => {
          const now = decodeServerTime((event as MessageEvent).data)
          if (now !== null && !stopped) setServerClockOffset((current) => nextServerClockOffset(current, now, Date.now()))
        })
        const delta = (event: Event, reset: boolean) => {
          const parsed = parse(event)
          if (stopped) return
          if (!isAssistantDelta(parsed, conversationId)) { setPartialAssistant(null); setPartialReasoning(null); return }
          setProviderProgress(current => current?.runId === parsed.runId ? null : current)
          if (parsed.reasoning) setPartialReasoning(partial => applyAssistantDelta(partial, parsed, reset))
          else setPartialAssistant(partial => applyAssistantDelta(partial, parsed, reset))
        }
        events.addEventListener('assistant-delta', event => delta(event, false))
        events.addEventListener('assistant-reset', event => delta(event, true))
        events.addEventListener('tool-call-started', (event) => {
          const parsed = parse(event)
          if (stopped || !isToolCallStart(parsed, conversationId)) return
          setProviderProgress(current => current?.runId === parsed.runId ? null : current)
          setToolCallStarts(current => applyToolCallStart(current, parsed))
        })
        events.addEventListener('tool-call-delta', (event) => {
          const parsed = parse(event)
          if (stopped || !isToolCallPiece(parsed, conversationId) || !liveToolCalls.apply(parsed)) return
          setProviderProgress(current => current?.runId === parsed.runId ? null : current)
          setToolCallStarts(current => applyToolCallPiece(current, parsed))
        })
        events.addEventListener('provider-progress', (event) => {
          const parsed = parse(event)
          if (stopped || !isProviderProgress(parsed, conversationId)) return
          if (parsed.reset) setProviderProgress(current => current?.runId === parsed.runId ? null : current)
          else setProviderProgress(parsed)
        })
        events.addEventListener('tool-progress', (event) => {
          const parsed = parse(event)
          if (stopped || !isMcpToolProgress(parsed, conversationId)) return
          mcpLive.applyProgress(parsed)
        })
      },
      () => {
        setPartialAssistant(null); setPartialReasoning(null); setToolCallStarts([]); setProviderProgress(null); mcpLive.clearProgress(); liveToolCalls.clear()
        setView(current => current.problem?.startsWith('Live updates disconnected') ? { ...current, problem: null } : current)
        // A reconnect may have missed any number of changes.
        if (receivedSnapshot) void reconcileHistory()
      },
      (event) => {
        if (stopped) return
        setPartialAssistant(null); setPartialReasoning(null)
        // 404: the conversation was deleted. Its stream can never open again, so the reconnects stop (as in ChatWorkspace).
        if (streamRefusal(event) === 404) {
          stop(`This ${noun}’s conversation no longer exists: it was deleted.`)
          return false
        }
        setView(current => ({ loading: current.loading, problem: 'Live updates disconnected; reconnecting in the background.' }))
        return undefined
      },
    )
    return () => {
      stopped = true
      stopEvents()
      controller.abort()
      reasoning.dispose()
      output.dispose()
      compaction.dispose()
      if (olderHistoryRef.current === loadOlderHistory) olderHistoryRef.current = null
    }
  }, [conversationId, attempt, liveToolCalls, mcpLive, noun, HISTORY_PROBLEM])

  const { messages, reasoningMessages, runs, toolExecutions, compactions, olderCompactions, maintenanceFailures } = child
  const successfulCompactions = useMemo(() => mergeHistoricalCompactions(compactions, olderCompactions, compactions)
    .filter(row => row.status === 'succeeded'), [compactions, olderCompactions])
  const rows = useMemo(() => prepareTranscript(messages, toolExecutions, reasoningMessages, runs.filter(hasRunDiagnostic),
    successfulCompactions, !hasOlderHistory), [hasOlderHistory, messages, reasoningMessages, runs, successfulCompactions, toolExecutions])
  // While the reader follows the newest rows, older windows are let go again (historyWindow.ts), so a repair reads about
  // one window however long the child runs. Checked once per change of the held rows or window.
  const releaseCheckedRef = useRef<{ held: ChildState; floor: HistoryFloor | undefined } | null>(null)
  const releaseOlderHistory = () => {
    const held = childRef.current
    if (releaseCheckedRef.current?.held === held && releaseCheckedRef.current.floor === floorRef.current) return
    releaseCheckedRef.current = { held, floor: floorRef.current }
    const floor = releasedHistoryFloor(floorRef.current, held)
    if (!floor) return
    const keep = historyRelease(floor, held.runs)
    floorRef.current = floor
    setHasOlderHistory(true)
    setChild(current => ({
      ...current,
      messages: current.messages.filter(keep.message),
      reasoningMessages: current.reasoningMessages.filter(keep.ofRun),
      runs: current.runs.filter(keep.run),
      toolExecutions: current.toolExecutions.filter(keep.ofRun),
    }))
  }
  const history = useChatHistory(rows, `subagent:${conversationId}:${attempt}`, hasOlderHistory, async (signal) => {
    if (!olderHistoryRef.current) throw new Error('Older history is no longer available.')
    await olderHistoryRef.current(signal)
  }, releaseOlderHistory)
  const mcpHostedTools = useMemo(() => hostedToolExecutionIds(rows), [rows])
  useLayoutEffect(() => { mcpLive.setElicitations(conversationId, mcpElicitations, mcpHostedTools) },
    [conversationId, mcpElicitations, mcpHostedTools, mcpLive])
  const presentedQuestionIds = useMemo(() => projectedQuestionExecutionIds(toolExecutions, runs), [runs, toolExecutions])
  const { questionByTerminalMessageId, deferredQuestionIds } = useMemo(() => questionCards(toolExecutions,
    questionTerminalMessageIds(toolExecutions, presentedQuestionIds, messages)), [messages, presentedQuestionIds, toolExecutions])
  const activeRun = runs.find(run => run.status === 'queued' || run.status === 'running') ?? null
  const injections = useContextInjections(conversationId, showInjections && active, `${rows.length}:${runs.length}:${activeRun?.id ?? ''}`, activeRun !== null)
  const reasoningRuns = useMemo(() => reasoningMessages.map(row => ({ role: 'assistant' as const, runId: row.runId })), [reasoningMessages])
  // A run paused for its provider keeps showing the reply received before the disconnect (liveOrKeptPartial).
  const pausedRun = activeRun?.providerWait ? activeRun : null
  const assistantText = liveOrKeptPartial(partialAssistant, visiblePartialText(partialAssistant, messages, runs),
    pausedRun?.id ?? null, pausedRun?.providerWait?.partialContent ?? null)
  const reasoningText = liveOrKeptPartial(partialReasoning, visiblePartialText(partialReasoning, reasoningRuns, runs),
    pausedRun?.id ?? null, pausedRun?.providerWait?.partialReasoning ?? null)
  const visibleToolCallStarts = useMemo(() => reconcileToolCallStarts(toolCallStarts, toolExecutions, runs), [runs, toolCallStarts, toolExecutions])
  const pendingCompaction = compactions.find(row => row.status === 'pending') ?? null
  const waitingSteering = useMemo(() => waitingMessages(child.pendingSteering, null, activeRun?.id ?? null), [activeRun?.id, child.pendingSteering])
  const latestRun = runs.at(-1) ?? null
  const latestFailedCompaction = findLatestFailedCompaction(compactions, activeRun?.id ?? null, latestRun?.id ?? null)
  const status = details.status ?? childRunStatus(latestRun)
  // Stop: cancels this conversation's active run (POST /api/runs/{id}/cancel), whose end arrives with the next snapshot. A
  // subagent that waits, or has no place to start yet, has no run (null): it is stopped as a conversation.
  const [stopRequest, setStopRequest] = useState<{ runId: string | null; error: string | null } | null>(null)
  const stopFailure = subject.stop?.failure ?? null
  const stopTarget = activeRun ? activeRun.id : details.status !== null && isWorkingSubagent({ status: details.status, error: details.error }) ? null : undefined
  const requestStop = () => {
    if (stopTarget === undefined) return
    setStopRequest({ runId: stopTarget, error: null })
    const settle = (error: string | null) => setStopRequest(current => current?.runId === stopTarget ? error === null ? null : { runId: stopTarget, error } : current)
    ;(stopTarget === null ? stopConversation(conversationId, null).then(() => settle(null))
      : api<unknown>(`/api/runs/${encodeURIComponent(stopTarget)}/cancel`, { method: 'POST' })).catch((reason: unknown) => {
      // Already ended: nothing left to stop, and the snapshot shows its outcome.
      if (stopTarget !== null && reason instanceof ApiError && reason.status === 409) return
      settle(failureText(reason, stopFailure ?? 'The run could not be stopped.'))
    })
  }
  // The conversation's open questions, answered or dismissed here when the subject allows it. They are read again
  // whenever the latest run changes, which is when one appears or is settled.
  const answers = subject.answers === true
  // readProblem and problem are separate: a later successful read clears a failed read's notice, never a failed send's.
  const [questions, setQuestions] = useState<{ open: QuestionTool[]; sent: ReadonlySet<string>; problem: string | null; readProblem: string | null }>(
    { open: [], sent: new Set(), problem: null, readProblem: null })
  const openQuestionIds = useMemo(() => new Set(questions.open.map(tool => tool.id)), [questions.open])
  const questionStorage = useQuestionStorage()
  const questionKey = answers ? `${latestRun?.id ?? ''}:${latestRun?.status ?? ''}:${attempt}` : null
  useEffect(() => {
    if (questionKey === null) return
    const controller = new AbortController()
    api<unknown>(`/api/conversations/${encodeURIComponent(conversationId)}/pending-question`, { signal: controller.signal })
      .then(value => setQuestions(current => ({ ...current, readProblem: null, open: decodePendingQuestionReceipts(value, conversationId) as QuestionTool[] })))
      .catch((reason: unknown) => {
        if (!controller.signal.aborted) setQuestions(current => ({ ...current, readProblem: failureText(reason, `The ${noun}’s open questions could not be read.`) }))
      })
    return () => controller.abort()
  }, [conversationId, noun, questionKey])
  const questionSettled = (executionId: string) => {
    removeQuestionDraft(questionStorage, executionId)
    setQuestions(current => ({ ...current, problem: null, open: current.open.filter(tool => tool.id !== executionId),
      sent: new Set([...current.sent].filter(id => id !== executionId)) }))
  }
  // The same answer sent again after a lost response is the same request, which the server resolves to the first one.
  const answerRequests = useRef(new Map<string, { content: string; requestId: string }>())
  const answerQuestion = useStableCallback((executionId: string, content: string) => {
    if (!openQuestionIds.has(executionId) || questions.sent.has(executionId)) return false
    setQuestions(current => ({ ...current, problem: null, sent: new Set(current.sent).add(executionId) }))
    const earlier = answerRequests.current.get(executionId)
    const request = earlier?.content === content ? earlier : { content, requestId: createRequestId() }
    answerRequests.current.set(executionId, request)
    // This route gives the answer to a run that can take it, or admits it as the next turn.
    api<unknown>(`/api/conversations/${encodeURIComponent(conversationId)}/queue`, jsonRequest({ ...request, answerToQuestionId: executionId }))
      .then(() => questionSettled(executionId))
      .catch((reason: unknown) => setQuestions(current => ({ ...current, problem: failureText(reason, 'The answer could not be sent.'),
        sent: new Set([...current.sent].filter(id => id !== executionId)) })))
    return true
  })
  const dismissQuestion = useStableCallback((executionId: string) =>
    api<unknown>(`/api/conversations/${encodeURIComponent(conversationId)}/pending-question/${encodeURIComponent(executionId)}`, { method: 'DELETE' })
      .then(() => questionSettled(executionId))
      .catch((reason: unknown) => {
        // Gone already (answered or dismissed elsewhere): the same end state.
        if (reason instanceof ApiError && reason.status === 404) questionSettled(executionId)
        else setQuestions(current => ({ ...current, problem: failureText(reason, 'The question could not be dismissed.') }))
      }))
  const stopOutcome = stopRequest !== null && stopRequest.runId === stopTarget ? stopRequest : null
  const stop = subject.stop && stopTarget !== undefined ? { run: requestStop, busy: stopOutcome !== null && stopOutcome.error === null,
    error: stopOutcome?.error ?? null, onEscape: stopRef !== undefined } : null
  const escapeStop = useStableCallback(() => { if (stop && !stop.busy) stop.run() })
  const stoppable = stop !== null
  useLayoutEffect(() => {
    if (!stopRef || !stoppable) return
    stopRef.current = escapeStop
    return () => { stopRef.current = null }
  }, [escapeStop, stopRef, stoppable])
  const toolsRunning = !activeRun ? 0 : toolExecutions.filter(tool => tool.runId === activeRun.id && (tool.status === 'pending' || tool.status === 'running')).length
  const working = workingActivity({ activeRun, providerProgress, thinking: reasoningText !== null, callsWritten: visibleToolCallStarts.length, toolsRunning,
    waitsForSubagents: details.status === 'waiting' && details.waiting !== 'unknown' && details.waiting.waitingFor === 'children',
    shownElsewhere: Boolean(pendingCompaction) || pausedRun !== null || (assistantText !== null && visibleToolCallStarts.length === 0 && toolsRunning === 0) })

  return <>
    <SubagentBanner stop={stop} subject={subject} back={back} branch={details.branch ?? null} coding={coding} error={details.error} waiting={details.waiting} pausedFor={pausedRun?.providerWait
      ? providerWaitHeadline(pausedRun.providerWait, pausedRun.providerName) : null} status={status}
      title={details.title} />
    {summary}
    {(questions.problem ?? questions.readProblem) && <div className="subagent-view-problem" role="alert"><p>{questions.problem ?? questions.readProblem}</p></div>}
    {view.problem && <div className="subagent-view-problem" role="status">
      <p>{view.problem}</p>
      {!view.problem.startsWith('Live updates disconnected') && <button className="secondary-button" onClick={() => setAttempt(value => value + 1)} type="button">Retry</button>}
    </div>}
    <AnswerClock value={serverClockOffset}><McpLiveContext.Provider value={mcpLive}><LiveToolCallContext.Provider value={liveToolCalls}><BackgroundCommandContext.Provider
      value={subject === SUBAGENT_SUBJECT ? commands : null}><div
      aria-label={subject.transcriptLabel}
      className="messages subagent-messages"
      ref={history.scrollerRef}
      role="region"
      tabIndex={-1}
    >
      <div ref={history.contentRef}>
        {hasOlderHistory && <div className="history-loader">
          <button disabled={history.loadingOlder} onClick={history.loadOlder} type="button">
            {history.loadingOlder ? 'Loading older history…' : 'Load older history'}</button>
          {history.olderError && <p role="alert">{history.olderError}</p>}
        </div>}
        {view.loading && messages.length === 0 && <p className="muted" role="status">Loading the {noun}’s transcript…</p>}
        {!view.loading && !view.problem && rows.length === 0 && !hasOlderHistory && <p className="muted">{noun === 'subagent'
          ? 'No messages yet. This subagent has not received its task or produced output.' : `No messages yet. This ${noun} has not run.`}</p>}
        <ChatTranscript
          assistantName={assistantName}
          branchFrom={null}
          deferredQuestionIds={deferredQuestionIds}
          editTurn={null}
          expandReasoningBlocks={expandReasoningBlocks}
          expandTools={expandTools}
          injections={showInjections ? injections : null}
          mcpResourceLinks={null}
          openQuestionIds={openQuestionIds}
          presentedQuestionIds={presentedQuestionIds}
          questionByTerminalMessageId={questionByTerminalMessageId}
          reasoningContent={loaders?.reasoning ?? null}
          rows={rows}
          runs={runs}
          subagentLinks={null}
          toolOutput={loaders?.output ?? null}
          compactionText={loaders?.compaction ?? null}
        />
        <ChatLiveTail
          assistantName={assistantName}
          expandReasoningBlocks={expandReasoningBlocks}
          expandTools={expandTools}
          latestFailedCompaction={latestFailedCompaction}
          maintenanceFailures={maintenanceFailures}
          conversationId={conversationId}
          partialAssistant={assistantText}
          partialReasoning={reasoningText}
          pausedRun={pausedRun}
          pendingCompaction={pendingCompaction}
          providerActivity={working?.text ?? null}
          workingScene={working?.scene ?? null}
          sending={null}
          serverClockOffset={serverClockOffset}
          takeBackSteering={null}
          toolCallStarts={visibleToolCallStarts}
          waitingSteering={waitingSteering}
        />
      </div>
    </div>
    <JumpToLatest following={history.following} jump={history.jumpToLatest} />
    </BackgroundCommandContext.Provider></LiveToolCallContext.Provider></McpLiveContext.Provider></AnswerClock>
    {answers && <OpenQuestions action={null} agentName={assistantName} directId={!activeRun && questions.open.length === 1 && questions.open[0]!.runId === latestRun?.id ? questions.open[0]!.id : null}
      locked={null} note={activeRun ? `This ${noun} is working. An answer it cannot take now is refused and stays here, so you can send it when the run ends.` : null} onAnswer={answerQuestion} onDismiss={dismissQuestion}
      sentIds={questions.sent} tools={questions.open} />}
  </>
}
