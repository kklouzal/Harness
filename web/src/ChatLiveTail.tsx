import { memo } from 'react'
import type { ConversationCompaction, ConversationGoalLedger, MaintenanceFailure, Run } from './appTypes.ts'
import type { LiveToolCallStart } from './appState.ts'
import { goalDeliveryLabel } from './goalGuidance.ts'
import { GoalHistory } from './GoalHistoryPanel.ts'
import { goalLedgerFailureConsequence, goalLedgerStatusLabel } from './goalLedgerStatus.ts'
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
  toolCallStarts: LiveToolCallStart[]
  pendingCompaction: ConversationCompaction | null
  completedCompactionForActiveRun: ConversationCompaction | null
  latestFailedCompaction: ConversationCompaction | null
  maintenanceFailures: MaintenanceFailure[]
  /** Assistant-working status text, or null when the indicator is hidden. */
  providerActivity: string | null
  /** The active run when it is paused for its provider (it carries `providerWait`); null otherwise. */
  pausedRun: Run | null
  /** The conversation's agent, which labels the streaming response; null shows the role. */
  assistantName: string | null
}

/** Live activity rendered after the durable transcript. Each streaming delta
 * re-renders only this subtree, and only the bubble whose text changed; the response's
 * complete markdown blocks are not parsed again (StreamingAssistantBody). */
export const ChatLiveTail = memo(function ChatLiveTail({
  partialReasoning, partialAssistant, expandReasoningBlocks, toolCallStarts, pendingCompaction,
  completedCompactionForActiveRun, latestFailedCompaction, maintenanceFailures, providerActivity, pausedRun, assistantName,
}: ChatLiveTailProps) {
  return <>
    {partialReasoning !== null && <PartialReasoning content={partialReasoning} expand={expandReasoningBlocks} />}
    {partialAssistant !== null && <PartialAssistant assistantName={assistantName} content={partialAssistant} />}
    {toolCallStarts.length > 0 && (
      <ToolCallsStarted toolCalls={toolCallStarts} />
    )}
    {pendingCompaction && (
      <CompactionBubble compaction={pendingCompaction} />
    )}
    {!pendingCompaction && completedCompactionForActiveRun && (
      <CompactionBubble compaction={completedCompactionForActiveRun} />
    )}
    {!pendingCompaction && latestFailedCompaction && (
      <CompactionBubble compaction={latestFailedCompaction} />
    )}
    <MaintenanceNotices failures={maintenanceFailures} />
    {pausedRun?.providerWait && <ProviderWaitNotice providerName={pausedRun.providerName} wait={pausedRun.providerWait} />}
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
      <div className="message-header"><strong data-initial={assistantInitial(assistantName)}>{assistantName ?? 'assistant'}</strong><span>responding…</span></div>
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
  return (
    <details className={`goal-ledger-inspector ${goalLedger.status}`}>
      <summary>
        <span><strong>Goal ledger</strong><small>{goalLedger.ledger?.focus ?? 'No successful ledger yet'}</small></span>
        <span>{goalLedgerStatusLabel(goalLedger)}</span>
      </summary>
      <div className="goal-ledger-inspector-body">
        <div className="goal-ledger-meta">
          <span>{goalLedger.isolated ? 'Occurrence-local' : 'Conversation ledger'}</span>
          {goalLedger.revision !== null && <span>Saved revision {goalLedger.revision}</span>}
          {goalLedger.processedThroughCreatedAt && <span>Source message through {formatDateTime(goalLedger.processedThroughCreatedAt)}</span>}
          {goalLedger.providerName && <span>{goalLedger.providerName} · {goalLedger.providerModel}</span>}
        </div>
        {goalLedger.error && <p className="error" role="status">{goalLedger.error} {goalLedgerFailureConsequence(goalLedger)}</p>}
        {goalLedger.catchUpPending && !goalLedger.failureHeld && <p role="status">Accepted goal state is available while remaining evidence is processed at safe boundaries and during idle catch-up.</p>}
        {goalLedger.failureHeld && <p role="status">Pending evidence is preserved. A relevant provider, runtime, prompt, or schema change will release it for another observation.</p>}
        {goalLedger.status === 'succeeded' && goalLedger.revision !== goalLedger.attemptRevision && <p role="status">The saved observation needs refresh before it can guide a new response.</p>}
        {goalLedger.delivery && <p className="goal-ledger-meta" role="status">
          {goalDeliveryLabel(goalLedger.delivery)}{' '}
          Retained guidance: {goalLedger.delivery.retainedBytes.toLocaleString()} bytes.{' '}
          Routine allowance used: {goalLedger.delivery.routineUsed.toLocaleString()} {goalLedger.delivery.unit === 'tokens' ? 'measured marginal tokens' : 'UTF-8 safety bytes (not exact tokens)'}.
        </p>}
        {goalLedger.ledger && <GoalLedgerTree ledger={goalLedger.ledger} />}
        {goalLedger.ledger?.scopeId && <GoalHistory key={goalLedger.ledger.scopeId}
          conversationId={conversationId} scopeId={goalLedger.ledger.scopeId} />}
      </div>
    </details>
  )
})
