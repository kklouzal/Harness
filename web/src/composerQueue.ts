import type { SkillChip } from './appTypes.ts'
type ObservedRun = {
  id: string
  status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled'
}

export type QueuedTurn = {
  id: string
  content: string
  attachmentIds?: string[]
  /** Skills attached to the message, sent with it (at most three). */
  skills?: SkillChip[]
  answerToQuestionId?: string
  resumeRunId?: string
  phase: 'pending' | 'editing' | 'dispatching' | 'waiting-for-terminal' | 'failed'
  retryAfterRunId?: string | null
  steerRunId?: string
  waitForInternalWake?: boolean
  error?: string
  /** The server entry and version that editing and deletion must still match. */
  serverEntryId?: string
  /** A server-origin steer also keeps this precondition in its persisted local shadow. */
  queueVersion?: string
  /** Set only in the composer's list: a change of that entry is on its way to the server. */
  busyLabel?: string
}

type DispatchObservation = {
  activeRun: boolean
  latestRun: ObservedRun | null
  runs: readonly ObservedRun[]
  /** `runs` starts at the loaded history window, so runs older than it are missing. A queued or running run never is,
   * however old (docs/api.md, "History windows"). */
  olderRunsOmitted?: boolean
}

export function hasActiveRun(runs: ObservedRun[]): boolean {
  return runs.some((run) => run.status === 'queued' || run.status === 'running')
}

export function appendQueuedTurn(queue: QueuedTurn[], turn: QueuedTurn): QueuedTurn[] {
  return [...queue, turn]
}

/** An answer to an open question goes ahead of the messages this tab still holds: the agent waits for it, they do not. */
export function insertAnswer(queue: QueuedTurn[], answer: QueuedTurn): QueuedTurn[] {
  const index = queue.findIndex((turn) => turn.phase !== 'dispatching')
  return index < 0 ? [...queue, answer] : [...queue.slice(0, index), answer, ...queue.slice(index)]
}

export function updateQueuedTurn(
  queue: QueuedTurn[],
  turnId: string,
  update: (turn: QueuedTurn) => QueuedTurn,
): QueuedTurn[] {
  return queue.map((turn) => turn.id === turnId ? update(turn) : turn)
}

export function transitionQueuedTurn(
  turn: QueuedTurn,
  phase: QueuedTurn['phase'],
  retryAfterRunId?: string | null,
  error?: string,
  steerRunId?: string,
): QueuedTurn {
  const result: QueuedTurn = { ...turn, phase }
  delete result.retryAfterRunId
  delete result.steerRunId
  if (!steerRunId) delete result.queueVersion
  delete result.waitForInternalWake
  delete result.error
  if (retryAfterRunId !== undefined) result.retryAfterRunId = retryAfterRunId
  if (error !== undefined) result.error = error
  if (steerRunId !== undefined) result.steerRunId = steerRunId
  if (phase === 'waiting-for-terminal' && turn.waitForInternalWake)
    result.waitForInternalWake = true
  return result
}

// Editing is a UI-only phase. The persisted row retains the fields that identify
// its prior state, so a reload can still make Cancel edit restore it safely.
export function restoreEditingQueuedTurn(turn: QueuedTurn): QueuedTurn {
  if (turn.phase !== 'editing') return turn
  if (turn.waitForInternalWake)
    return transitionQueuedTurn(
      turn, 'waiting-for-terminal', turn.retryAfterRunId)
  if (turn.retryAfterRunId)
    return transitionQueuedTurn(turn, 'waiting-for-terminal', turn.retryAfterRunId)
  if (turn.error)
    return transitionQueuedTurn(turn, 'failed', undefined, turn.error)
  return transitionQueuedTurn(turn, 'pending')
}

export function removeDispatchedHead(queue: QueuedTurn[], turnId: string): QueuedTurn[] {
  return queue[0]?.id === turnId ? queue.slice(1) : queue
}

export function removeLocalQueuedTurn(queue: QueuedTurn[], turnId: string): QueuedTurn[] {
  const index = queue.findIndex((turn) => turn.id === turnId)
  const turn = queue[index]
  if (!turn || turn.phase === 'dispatching') return queue
  return [...queue.slice(0, index), ...queue.slice(index + 1)]
}

export function queuedTurnPreview(content: string, maxLength = 120): string {
  const normalized = content.replace(/\s+/g, ' ').trim()
  if (!normalized) return 'Files attached'
  return normalized.length <= maxLength ? normalized : `${normalized.slice(0, maxLength - 1)}…`
}

export function dispatchableHead(
  queue: QueuedTurn[],
  observation: DispatchObservation,
): QueuedTurn | null {
  const head = queue[0]
  if (!head || head.queueVersion || head.steerRunId) return null
  // The server takes a message or an answer while a run is active (serverQueue.ts); one that continues a chosen
  // context waits for its end.
  if (head.phase === 'pending' && !head.resumeRunId) return head
  if (observation.activeRun) return null
  if (head.phase === 'pending') return head
  if (head.phase !== 'waiting-for-terminal') return null

  const latest = observation.latestRun
  if (!latest) return null
  if (head.waitForInternalWake) {
    if (latest.id === head.retryAfterRunId) return null
    return latest.status === 'succeeded' || latest.status === 'failed'
      || latest.status === 'cancelled' ? head : null
  }
  const awaitedRun = observation.runs.find((run) => run.id === head.retryAfterRunId)
  // Not listed although older runs are left out: the awaited run is one of those, so it ended (a later turn of another
  // tab or channel moved the window past it while this conversation was not shown).
  if (!awaitedRun) return observation.olderRunsOmitted && head.retryAfterRunId ? head : null
  return awaitedRun.status === 'succeeded' || awaitedRun.status === 'failed' || awaitedRun.status === 'cancelled'
    ? head
    : null
}

export function shouldWaitForTerminalAfterConflict(
  runs: ObservedRun[],
  latestRun: ObservedRun | null,
): { wait: boolean; retryAfterRunId: string | null } {
  return hasActiveRun(runs)
    ? { wait: true, retryAfterRunId: latestRun?.id ?? null }
    : { wait: false, retryAfterRunId: null }
}

export function composerActionLabel(
  activeRun: boolean,
  queuedCount: number,
): 'Send' | 'Queue' {
  return activeRun || queuedCount > 0 ? 'Queue' : 'Send'
}
