import type { Dispatch, SetStateAction } from 'react'
import { ApiError, api as defaultApi, jsonRequest, mergeOrdered } from './appApi.ts'
import {
  decodeAcceptedTurn,
  decodeConversationRuns,
  decodeQueueResponse,
  decodeRunsProviderMetrics,
  retainToolCallStartsForRun,
  type LiveToolCallStart,
} from './appState.ts'
import type { Message, Run } from './appTypes.ts'
import { historyListPath } from './conversationPaths.ts'
import { retainPartialAssistantForRun, type PartialAssistant } from './assistantDelta.ts'
import {
  dispatchableHead,
  removeDispatchedHead,
  shouldWaitForTerminalAfterConflict,
  transitionQueuedTurn,
  updateQueuedTurn,
  type QueuedTurn,
} from './composerQueue.ts'
import { createTurnRequest } from './composerSession.ts'
import { skillRefusalText } from './skillChips.ts'
import type { ProviderProgress } from './providerTelemetry.ts'
import { reconcileRuns } from './runStatus.ts'
import { queueableTurn, type ServerQueuedTurn } from './serverQueue.ts'

/** The chat owner's observation and state seams used by local turn dispatch. */
export type QueuedTurnDispatchEnvironment = {
  selectedConversationId: string | null
  loadingMessages: boolean
  activeRun: Run | null
  latestRun: Run | null
  runs: Run[]
  /** The conversation has history older than the loaded window, whose ended runs `runs` does not list. */
  olderRunsOmitted?: boolean
  queuedTurns: QueuedTurn[]
  /** A compaction of the conversation is pending: admission refuses turns until it ends. */
  pendingCompaction?: boolean
  /** The server queue accepted a message behind the active run: it is listed from the server from now on. */
  onQueued?: (conversationId: string, entry: ServerQueuedTurn) => void
  /** This turn goes to the server as the next turn; null: it is queued there instead. */
  onSending?: (turnId: string | null) => void
  /** An answer to this question was accepted: its card must not be offered again while attention state catches up. */
  onQuestionAnswered?: (questionExecutionId: string) => void
  /** Conversations with a dispatch in flight, including conflict recovery. */
  dispatchingConversationIdsRef: { readonly current: Set<string> }
  selectedConversationIdRef: { readonly current: string | null }
  api: typeof defaultApi
  forceMessagesScrollToBottom: () => void
  setQueuedTurnsByConversation: Dispatch<SetStateAction<Record<string, QueuedTurn[]>>>
  setMessages: Dispatch<SetStateAction<Message[]>>
  setRuns: Dispatch<SetStateAction<Run[]>>
  setPartialAssistant: Dispatch<SetStateAction<PartialAssistant | null>>
  setPartialReasoning: Dispatch<SetStateAction<PartialAssistant | null>>
  setToolCallStarts: Dispatch<SetStateAction<LiveToolCallStart[]>>
  setProviderProgress: Dispatch<SetStateAction<ProviderProgress | null>>
  setChannelError: (channel: 'mutation', error: string | null, scope?: { conversationId: string }) => void
}

export const STALE_QUESTION_ERROR = 'The question was already answered or dismissed. Retry sends this text as a new message; Delete drops it.'

/** A queued answer without its question: an ordinary message. */
function withoutQuestionBinding(turn: QueuedTurn): QueuedTurn {
  const { answerToQuestionId: _question, ...message } = turn
  return message
}

/** The chat owner's state seams that publish an admitted turn. */
type AcceptedTurnEnvironment = Pick<QueuedTurnDispatchEnvironment, 'forceMessagesScrollToBottom' | 'setMessages'
  | 'setRuns' | 'setPartialAssistant' | 'setPartialReasoning' | 'setToolCallStarts' | 'setProviderProgress' | 'setChannelError'>

/** Publishes a turn admission (`{ message, run }`) for the selected conversation. */
export function applyAcceptedTurn(environment: AcceptedTurnEnvironment, conversationId: string, value: unknown): void {
  const {
    forceMessagesScrollToBottom, setMessages, setRuns, setPartialAssistant, setPartialReasoning,
    setToolCallStarts, setProviderProgress, setChannelError,
  } = environment
  forceMessagesScrollToBottom()
  const { message: acceptedMessage, run: acceptedRun, problem } = decodeAcceptedTurn(value, conversationId)
  if (acceptedMessage) setMessages((current) => current.some((message) => message.id === acceptedMessage.id)
    ? current : mergeOrdered(current, [acceptedMessage]))
  if (acceptedRun) {
    // A fast provider can stream before this creation response returns. Preserve
    // live state for the validated run while discarding unrelated residue.
    setPartialAssistant((current) => retainPartialAssistantForRun(current, acceptedRun.id))
    setPartialReasoning((current) => retainPartialAssistantForRun(current, acceptedRun.id))
    setToolCallStarts((current) => retainToolCallStartsForRun(current, acceptedRun.id))
    setProviderProgress((current) => current?.runId === acceptedRun.id ? current : null)
    setRuns((current) => reconcileRuns(current, [acceptedRun]))
  }
  setChannelError('mutation', problem, problem === null ? undefined : { conversationId })
}

/**
 * Sends the selected conversation's dispatchable queue head at most once at a
 * time. The per-conversation guard stays held through asynchronous conflict
 * recovery, so a re-run of this check during that interval cannot send twice.
 * Run on each change of the selected conversation's queue or run observation.
 *
 * With no run active the head is sent as a turn (POST /turns). While one is active, it goes to POST /queue at once: the
 * server keeps a message and sends it when that run ends (or, if the run ended meanwhile, admits it there and then). A
 * message bound to a chosen context waits here for the run to end. Either request carries the turn's id as its request
 * ID, so a repeated one, on either route, resolves to the entry or turn the first one made. The answer to a question
 * always goes to /queue, which gives it to the working agent or admits it as a turn: only that route knows a repeated
 * answer that a run got, whose question is no longer open.
 */
export function dispatchQueuedHead(environment: QueuedTurnDispatchEnvironment): void {
  const {
    selectedConversationId, loadingMessages, activeRun, latestRun, runs, queuedTurns,
    dispatchingConversationIdsRef, selectedConversationIdRef, api, setQueuedTurnsByConversation, setRuns, setChannelError,
  } = environment
  const conversationId = selectedConversationId
  // A pending compaction refuses admissions (409); the queue waits for it like it waits for a run.
  if (!conversationId || loadingMessages || environment.pendingCompaction
      || dispatchingConversationIdsRef.current.has(conversationId)) return
  const observation = {
    activeRun: Boolean(activeRun),
    latestRun,
    runs,
    olderRunsOmitted: environment.olderRunsOmitted === true,
  }
  const turn = dispatchableHead(queuedTurns, observation)
  if (!turn) return

  dispatchingConversationIdsRef.current.add(conversationId)
  setQueuedTurnsByConversation((current) => ({
    ...current,
    [conversationId]: updateQueuedTurn(current[conversationId] ?? [], turn.id,
      (item) => transitionQueuedTurn(item, 'dispatching')),
  }))

  const queueable = queueableTurn(turn)
  const viaQueue = queueable && (Boolean(activeRun) || turn.answerToQuestionId !== undefined)
  environment.onSending?.(viaQueue ? null : turn.id)
  const send = (viaQueue: boolean): Promise<void> => api<unknown>(
    `/api/conversations/${encodeURIComponent(conversationId)}/${viaQueue ? 'queue' : 'turns'}`,
    jsonRequest(createTurnRequest(turn)),
  ).then((value) => {
    const queued = viaQueue ? decodeQueueResponse(value) : null
    setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: removeDispatchedHead(current[conversationId] ?? [], turn.id),
    }))
    if (turn.answerToQuestionId) environment.onQuestionAnswered?.(turn.answerToQuestionId)
    if (queued?.disposition === 'queued') environment.onQueued?.(conversationId, queued.entry)
    // The live state lists an answer for the working agent until the agent has it (`pendingSteering`).
    else if (queued?.disposition !== 'answered' && selectedConversationIdRef.current === conversationId)
      applyAcceptedTurn(environment, conversationId, queued ? queued.turn : value)
  }).catch((reason: unknown) => {
    // queue_unavailable: the work that is running is not the ordinary conversation's (a scheduled occurrence), so the
    // server cannot hold the message behind it; it waits here for that run's end, as every message did before.
    // queue_full: the server holds its bound of queued messages for this conversation. This one waits here the same
    // way: each run's end sends one of the server's, which makes room, and this one then joins in order. The bound is
    // backpressure, not a failure the person has to retry.
    const queueFull = reason instanceof ApiError && reason.status === 409 && reason.code === 'queue_full'
    const conflict = reason instanceof ApiError && reason.status === 409
      && (reason.code === 'conversation_busy' || reason.code === 'conversation_wake_pending' || reason.code === 'queue_unavailable' || queueFull)
    if (conflict) {
      const wakePending = reason.code === 'conversation_wake_pending'
      const conflictedRunId = latestRun?.id ?? null
      // The newest known run and any later, with every queued or running run (historyWindow.ts).
      return api<unknown>(historyListPath(conversationId, 'runs', latestRun ? { runId: latestRun.id, runSequence: null } : null))
        .then((value) => decodeConversationRuns(decodeRunsProviderMetrics(value), conversationId)).then((observedRuns) => {
        const observedLatest = observedRuns.at(-1) ?? null
        const disposition = shouldWaitForTerminalAfterConflict(observedRuns, observedLatest)
        if (selectedConversationIdRef.current === conversationId) {
          setRuns((current) => reconcileRuns(current, observedRuns))
        }
        // A run began before this page saw it: the message is queued behind it instead of waiting here.
        if (!viaQueue && queueable && !wakePending && disposition.wait) { environment.onSending?.(null); return send(true) }
        return void setQueuedTurnsByConversation((current) => ({
          ...current,
          [conversationId]: updateQueuedTurn(
            current[conversationId] ?? [],
            turn.id,
            (item) => wakePending
              ? {
                  ...transitionQueuedTurn(
                    item, 'waiting-for-terminal', conflictedRunId),
                  waitForInternalWake: true,
                }
              : transitionQueuedTurn(
                  item,
                  disposition.wait
                    ? 'waiting-for-terminal'
                    : (observedLatest?.id ?? null) !== conflictedRunId
                      ? 'pending'
                      : 'failed',
                  disposition.wait ? disposition.retryAfterRunId : undefined,
                  disposition.wait || (observedLatest?.id ?? null) !== conflictedRunId
                    ? undefined
                    // A full queue with nothing running is held (behind a stopped run): only the person can make room.
                    : queueFull ? reason.message
                      : 'The server rejected this turn because an active run was not visible yet. Retry after the run state updates.',
                ),
          ),
        }))
      }).catch((refreshReason: unknown) => {
        setQueuedTurnsByConversation((current) => ({
          ...current,
          [conversationId]: updateQueuedTurn(
            current[conversationId] ?? [],
            turn.id,
            (item) => transitionQueuedTurn(
              item,
              'failed',
              undefined,
              refreshReason instanceof Error
                ? `Could not refresh active run state: ${refreshReason.message}`
                : 'Could not refresh active run state.',
            ),
          ),
        }))
      })
    }
    // The question was answered or dismissed elsewhere: the binding can never be admitted again, so the
    // failed turn lets go of it and Retry (or Edit) sends the text as an ordinary message.
    const staleQuestion = reason instanceof ApiError && reason.status === 409 && reason.code === 'stale_question'
    setQueuedTurnsByConversation((current) => ({
      ...current,
      [conversationId]: updateQueuedTurn(current[conversationId] ?? [], turn.id,
        (item) => staleQuestion ? transitionQueuedTurn(
          withoutQuestionBinding(item), 'failed', undefined, STALE_QUESTION_ERROR)
          : transitionQueuedTurn(
          item,
          'failed',
          undefined,
          skillRefusalText(reason, turn.skills) ?? (reason instanceof Error
          ? reason.message
          : 'Could not send message and start assistant.'))),
    }))
    if (selectedConversationIdRef.current === conversationId) {
      setChannelError('mutation', null)
    }
    return undefined
  })
  void send(viaQueue).finally(() => {
    if (!dispatchingConversationIdsRef.current.has(conversationId)) return
    dispatchingConversationIdsRef.current.delete(conversationId)
  })
}
