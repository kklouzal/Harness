import { memo, useState } from 'react'
import type { ConversationCompaction, ConversationGoalLedger, MaintenanceFailure, Run } from './appTypes.ts'
import type { LiveToolCallStart } from './appState.ts'
import { goalDeliveryLabel, goalDeliveryUsage } from './goalGuidance.ts'
import { GoalHistory } from './GoalHistoryPanel.ts'
import { goalLedgerCounts, goalLedgerFailureConsequence, goalLedgerNotices, goalLedgerStatusLabel } from './goalLedgerStatus.ts'
import { GoalLedgerTree } from './GoalLedgerTree.ts'
import { MaintenanceFailureNotices } from './MaintenanceFailureNotices.tsx'
import { MessageBody, StreamingAssistantBody } from './messageBody.ts'
import { ConversationCompactionBubble, ToolCallStartedGroupBubble, assistantInitial } from './AppPrimitives.tsx'
import { McpUnhostedElicitations } from './McpElicitations.tsx'
import { DeviceUnhostedConfirmations } from './DeviceConfirmations.tsx'
import { ProviderWaitNotice } from './ProviderWaitNotice.tsx'
import { formatDateTime } from './dateTime.ts'

// Live-tail neighbours of the partial bubbles: their props change only with
// durable snapshots, so streamed deltas skip them.
const MaintenanceNotices = memo(MaintenanceFailureNotices)
const ToolCallsStarted = memo(ToolCallStartedGroupBubble)
const CompactionBubble = memo(ConversationCompactionBubble)

type ChatLiveTailProps = {
  /** Visible in-progress reasoning text, or null when none is shown. */
  partialReasoning: string | null
  /** Visible in-progress assistant text, or null when none is shown. */
  partialAssistant: string | null
  expandReasoningBlocks: boolean
  expandTools: boolean
  toolCallStarts: LiveToolCallStart[]
  pendingCompaction: ConversationCompaction | null
  latestFailedCompaction: ConversationCompaction | null
  maintenanceFailures: MaintenanceFailure[]
  conversationId: string | null
  /** Assistant-working status text, or null when the indicator is hidden. */
  providerActivity: string | null
  /** The active run when it is paused for its provider (it carries `providerWait`); null otherwise. */
  pausedRun: Run | null
  /** The conversation's agent, which labels the streaming response; null shows the role. */
  assistantName: string | null
  /** The server's clock minus this page's (serverClock.ts), null while unknown: a paused run's times count against it. */
  serverClockOffset: number | null
}

/** Live activity rendered after the durable transcript. Each streaming delta
 * re-renders only this subtree, and only the bubble whose text changed; the response's
 * complete markdown blocks are not parsed again (StreamingAssistantBody). */
export const ChatLiveTail = memo(function ChatLiveTail({
  partialReasoning, partialAssistant, expandReasoningBlocks, expandTools, toolCallStarts, pendingCompaction,
  latestFailedCompaction, maintenanceFailures, conversationId, providerActivity, pausedRun, assistantName,
  serverClockOffset,
}: ChatLiveTailProps) {
  return <>
    {partialReasoning !== null && <PartialReasoning content={partialReasoning} expand={expandReasoningBlocks} />}
    {partialAssistant !== null && <PartialAssistant assistantName={assistantName} content={partialAssistant} />}
    {toolCallStarts.length > 0 && (
      <ToolCallsStarted expandTools={expandTools} toolCalls={toolCallStarts} />
    )}
    {pendingCompaction && (
      <CompactionBubble compaction={pendingCompaction} />
    )}
    {!pendingCompaction && latestFailedCompaction && (
      <CompactionBubble compaction={latestFailedCompaction} />
    )}
    <MaintenanceNotices conversationId={conversationId} failures={maintenanceFailures} />
    {pausedRun?.providerWait && <ProviderWaitNotice providerName={pausedRun.providerName} serverClockOffset={serverClockOffset} wait={pausedRun.providerWait} />}
    {providerActivity !== null && (
      <article className="provider-activity" aria-label="Assistant working" role="status">
        <div className="message-header"><strong>Assistant working…</strong></div>
        <p>{providerActivity}</p>
      </article>
    )}
    {/* MCP requests and device approvals whose tool call the transcript does not show (read from the conversation's live store). */}
    <McpUnhostedElicitations />
    <DeviceUnhostedConfirmations />
  </>
})

const PartialReasoning = memo(function PartialReasoning({ content, expand }: { content: string; expand: boolean }) {
  return (
    <article className="reasoning-bubble partial-reasoning" aria-label="Reasoning in progress">
      <details open={expand ? true : undefined}>
        <summary>Reasoning <span>thinking…</span></summary>
        <MessageBody content={content} kind="plain" />
      </details>
    </article>
  )
})

const PartialAssistant = memo(function PartialAssistant({ content, assistantName }: { content: string; assistantName: string | null }) {
  return (
    <article className="partial-assistant" aria-label="Assistant response in progress">
      <div className="message-header">
        <h3 aria-label={assistantName ?? 'assistant'}><strong data-initial={assistantInitial(assistantName)}>{assistantName ?? 'assistant'}</strong></h3>
        <span>responding…</span>
      </div>
      <StreamingAssistantBody content={content} />
    </article>
  )
})

/** The selected conversation's goal-ledger inspector; changes only with durable
 * snapshots, so live deltas never rebuild its goal tree or history panel. Goal
 * history requests no run selector: the server then resolves the same scope as
 * the snapshot (a running run first), whereas the newest run can belong to
 * another execution scope and fail the scope check. */
export const GoalLedgerInspector = memo(function GoalLedgerInspector({ goalLedger, conversationId }: {
  goalLedger: ConversationGoalLedger; conversationId: string
}) {
  const counts = goalLedger.ledger ? goalLedgerCounts(goalLedger.ledger.goals) : null
  const label = goalLedgerStatusLabel(goalLedger)
  const retryOnActivity = goalLedger.failureHeld && goalLedger.status === 'failed'
  const summary = retryOnActivity ? 'Retries after new activity' : goalLedger.ledger?.focus
  // Closed, the summary shows the current focus; open, the body shows it (on its goal, and as a sentence when that
  // says more), so the summary shows the counts instead of the same text a third time.
  const [open, setOpen] = useState(false)
  return (
    <details className={`goal-ledger-inspector ${goalLedger.status}`} onToggle={(event) => setOpen(event.currentTarget.open)} open={open}>
      <summary>
        <span><strong>Goal ledger</strong><small>{(open ? counts : summary) ?? (goalLedger.ledger ? 'No goals recorded yet' : 'No saved goals yet')}</small></span>
        <span>{label}</span>
      </summary>
      <div className="goal-ledger-inspector-body">
        <div className="goal-ledger-meta">
          <span>{goalLedger.isolated ? 'This scheduled occurrence only' : 'Whole conversation'}</span>
          {/* The summary's status already reads "saved revision N" unless something else is going on. */}
          {goalLedger.revision !== null && label !== `saved revision ${goalLedger.revision}` && <span>Saved revision {goalLedger.revision}</span>}
          {goalLedger.processedThroughCreatedAt && <span>Covers messages through {formatDateTime(goalLedger.processedThroughCreatedAt)}</span>}
          {goalLedger.providerName && <span>Observed by {goalLedger.providerName}{goalLedger.providerModel ? ` · ${goalLedger.providerModel}` : ''}</span>}
        </div>
        {goalLedgerNotices(goalLedger).map((notice) => <p key={notice} role="status">{notice}</p>)}
        {goalLedger.error && <p className="error" role="status">{goalLedger.error} {goalLedgerFailureConsequence(goalLedger)}</p>}
        {goalLedger.delivery && <p className="goal-ledger-meta" role="status">
          {goalDeliveryLabel(goalLedger.delivery)} {goalDeliveryUsage(goalLedger.delivery)}
        </p>}
        {goalLedger.ledger && <GoalLedgerTree ledger={goalLedger.ledger} />}
        {goalLedger.ledger?.scopeId && <GoalHistory key={goalLedger.ledger.scopeId}
          conversationId={conversationId} scopeId={goalLedger.ledger.scopeId} />}
      </div>
    </details>
  )
})
