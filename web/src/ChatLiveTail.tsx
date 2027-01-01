import { memo, useState } from 'react'
import type { ConversationCompaction, MaintenanceFailure, Run } from './appTypes.ts'
import type { LiveToolCallStart } from './appState.ts'
import { MaintenanceFailureNotices } from './MaintenanceFailureNotices.tsx'
import { MessageBody, StreamingAssistantBody } from './messageBody.ts'
import { ArrivingPlainText } from './arrivingText.ts'
import { ConversationCompactionBubble, assistantInitial } from './AppPrimitives.tsx'
import { LiveToolCallGroup } from './LiveToolCallGroup.tsx'
import { McpUnhostedElicitations } from './McpElicitations.tsx'
import { DeviceUnhostedConfirmations } from './DeviceConfirmations.tsx'
import { ProviderWaitNotice } from './ProviderWaitNotice.tsx'
import type { WorkingScene } from './providerTelemetry.ts'
import { WorkingFigure } from './workingFigure.ts'
import { MessageSkills } from './MessageSkills.tsx'
import type { QueuedTurn } from './composerQueue.ts'
import { waitingText, type WaitingMessage, type WaitingMessages } from './pendingSteering.ts'

// Live-tail neighbours of the partial bubbles: their props change only with
// durable snapshots, so streamed deltas skip them.
const MaintenanceNotices = memo(MaintenanceFailureNotices)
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
  /** What the working agent is doing and the scene its figure plays (workingActivity), or null when their box is hidden. */
  providerActivity: string | null
  workingScene: WorkingScene | null
  /** The active run when it is paused for its provider (it carries `providerWait`); null otherwise. */
  pausedRun: Run | null
  /** The conversation's agent, which labels the streaming response; null shows the role. */
  assistantName: string | null
  /** The server's clock minus this page's (serverClock.ts), null while unknown: a paused run's times count against it. */
  serverClockOffset: number | null
  /** The message on its way to the server, which has not accepted it yet; null when none is. */
  sending: QueuedTurn | null
  /** Messages for the active run that the agent has not got yet. */
  waitingSteering: WaitingMessages
  /** Whether Harness hands them over between the run's steps (pendingSteering.ts); false for Codex and Claude Code runs. */
  stepwise?: boolean
  /** Puts one of them back in the queue; null where that is not offered. */
  takeBackSteering: ((entryId: string) => Promise<void>) | null
}

/** Live activity rendered after the durable transcript. Each streaming delta
 * re-renders only this subtree, and only the bubble whose text changed; the response's
 * complete markdown blocks are not parsed again (StreamingAssistantBody). */
export const ChatLiveTail = memo(function ChatLiveTail({
  partialReasoning, partialAssistant, expandReasoningBlocks, expandTools, toolCallStarts, pendingCompaction,
  latestFailedCompaction, maintenanceFailures, conversationId, providerActivity, workingScene, pausedRun, assistantName,
  serverClockOffset, sending, waitingSteering, stepwise = true, takeBackSteering,
}: ChatLiveTailProps) {
  return <>
    {sending && <Sending turn={sending} />}
    {partialReasoning !== null && <PartialReasoning content={partialReasoning} expand={expandReasoningBlocks} over={partialAssistant !== null || toolCallStarts.length > 0} />}
    {partialAssistant !== null && <PartialAssistant assistantName={assistantName} content={partialAssistant} />}
    {toolCallStarts.length > 0 && (
      <LiveToolCallGroup expandTools={expandTools} toolCalls={toolCallStarts} />
    )}
    {pendingCompaction && (
      <CompactionBubble compaction={pendingCompaction} />
    )}
    {!pendingCompaction && latestFailedCompaction && (
      <CompactionBubble compaction={latestFailedCompaction} />
    )}
    <MaintenanceNotices conversationId={conversationId} failures={maintenanceFailures} />
    {pausedRun?.providerWait && <ProviderWaitNotice providerName={pausedRun.providerName} serverClockOffset={serverClockOffset} wait={pausedRun.providerWait} />}
    {providerActivity !== null && workingScene !== null && <Working activity={providerActivity} name={assistantName ?? 'Assistant'} scene={workingScene} />}
    {/* MCP requests and device approvals whose tool call the transcript does not show (read from the conversation's live store). */}
    <McpUnhostedElicitations />
    <DeviceUnhostedConfirmations />
    {waitingSteering.unlisted > 0 && <p className="muted" role="status">{waitingSteering.unlisted} earlier {waitingSteering.unlisted === 1 ? 'message waits' : 'messages wait'} for the agent too.</p>}
    {waitingSteering.items.map((message) => <WaitingSteering key={message.requestId} message={message} paused={pausedRun !== null} stepwise={stepwise} takeBack={takeBackSteering} />)}
  </>
})

/** That the agent works, with what it does now. Only the headline is announced: the rest changes with every step, and the
 * transcript says it too. */
const Working = memo(function Working({ name, activity, scene }: { name: string; activity: string; scene: WorkingScene }) {
  const headline = scene === 'team' ? `${name} waits for subagents` : `${name} working…`
  return (
    <article className="provider-activity working" aria-label={scene === 'team' ? headline : `${name} working`}>
      <WorkingFigure scene={scene} />
      <div className="message-header" role="status"><strong>{headline}</strong></div>
      <p>{activity}</p>
    </article>
  )
})

/** As the message will stand there once the server has accepted it, "Sending…" in the place of its time. */
const Sending = memo(function Sending({ turn }: { turn: QueuedTurn }) {
  const files = turn.attachmentIds?.length ?? 0
  return (
    <article aria-label="user, sending" data-role="user" data-waiting="">
      <div className="message-header">
        <div className="message-label"><h3><strong>user</strong></h3></div>
        <span role="status">Sending…</span>
      </div>
      <MessageBody content={turn.content} kind="plain" />
      <MessageSkills skills={turn.skills} />
      {files > 0 && <p className="waiting-note">{files === 1 ? '1 file' : `${files} files`}</p>}
    </article>
  )
})

/** A message for the working agent, at the end of the transcript until the agent has it. */
const WaitingSteering = memo(function WaitingSteering({ message, paused, stepwise, takeBack }: {
  message: WaitingMessage
  paused: boolean
  stepwise: boolean
  takeBack: ((entryId: string) => Promise<void>) | null
}) {
  const [busy, setBusy] = useState(false)
  const { entryId } = message
  const author = message.sender ?? 'user'
  return (
    <article aria-label={`${author}, waiting for the agent`} data-role="user" data-waiting="">
      <div className="message-header">
        <div className="message-label"><h3><strong>{author}</strong></h3>{message.channel && <span>from a channel</span>}</div>
        {takeBack && entryId && <button className="message-edit" disabled={busy} onClick={() => {
          setBusy(true)
          void takeBack(entryId).finally(() => setBusy(false))
        }} title="Put this message back in the queue. The agent does not get it now." type="button">{busy ? 'Taking back…' : 'Take back'}</button>}
      </div>
      <MessageBody content={message.shortened ? `${message.content}…` : message.content} kind="plain" />
      <MessageSkills skills={message.skills} />
      <p className="waiting-note" role="status">{waitingText(paused, stepwise)}</p>
    </article>
  )
})

/** `over`: the model writes its answer or a call by now. */
const PartialReasoning = memo(function PartialReasoning({ content, expand, over }: { content: string; expand: boolean; over: boolean }) {
  return (
    <article className="reasoning-bubble partial-reasoning" aria-label={over ? 'Reasoning' : 'Reasoning in progress'}>
      <details open={expand ? true : undefined}>
        <summary>Reasoning {!over && <span>thinking…</span>}</summary>
        <ArrivingPlainText as="p" className="plain-message-body" text={content} />
      </details>
    </article>
  )
})

const PartialAssistant = memo(function PartialAssistant({ content, assistantName }: { content: string; assistantName: string | null }) {
  return (
    <article className="partial-assistant" aria-label={`${assistantName ?? 'Assistant'} is responding`}>
      <div className="message-header">
        <h3 aria-label={assistantName ?? 'assistant'}><strong data-initial={assistantInitial(assistantName)}>{assistantName ?? 'assistant'}</strong></h3>
        <span>responding…</span>
      </div>
      <StreamingAssistantBody content={content} />
    </article>
  )
})
