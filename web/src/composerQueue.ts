export type ObservedRun = {
  id: string
  status: 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled'
}

export type QueuedTurn = {
  id: string
  content: string
  phase: 'pending' | 'dispatching' | 'waiting-for-terminal' | 'failed'
  retryAfterRunId?: string | null
  error?: string
}

export type DispatchObservation = {
  activeRun: boolean
  startingRun: boolean
  latestRun: ObservedRun | null
}

export function hasActiveRun(runs: ObservedRun[]): boolean {
  return runs.some((run) => run.status === 'queued' || run.status === 'running')
}

export function appendQueuedTurn(queue: QueuedTurn[], turn: QueuedTurn): QueuedTurn[] {
  return [...queue, turn]
}

export function updateQueuedTurn(
  queue: QueuedTurn[],
  turnId: string,
  update: (turn: QueuedTurn) => QueuedTurn,
): QueuedTurn[] {
  return queue.map((turn) => turn.id === turnId ? update(turn) : turn)
}

export function removeDispatchedHead(queue: QueuedTurn[], turnId: string): QueuedTurn[] {
  return queue[0]?.id === turnId ? queue.slice(1) : queue
}

export function removeFailedHead(queue: QueuedTurn[], turnId: string): QueuedTurn[] {
  const head = queue[0]
  return head?.id === turnId && head.phase === 'failed' ? queue.slice(1) : queue
}

export function removeLocalQueuedTurn(queue: QueuedTurn[], turnId: string): QueuedTurn[] {
  const index = queue.findIndex((turn) => turn.id === turnId)
  if (index < 0 || queue[index].phase === 'dispatching') return queue
  return [...queue.slice(0, index), ...queue.slice(index + 1)]
}

export function queuedTurnPreview(content: string, maxLength = 120): string {
  const normalized = content.replace(/\s+/g, ' ').trim()
  return normalized.length <= maxLength ? normalized : `${normalized.slice(0, maxLength - 1)}…`
}

export function dispatchableHead(
  queue: QueuedTurn[],
  observation: DispatchObservation,
): QueuedTurn | null {
  const head = queue[0]
  if (!head || observation.activeRun || observation.startingRun) return null
  if (head.phase === 'pending') return head
  if (head.phase !== 'waiting-for-terminal') return null

  const latest = observation.latestRun
  if (!latest || !head.retryAfterRunId || latest.id !== head.retryAfterRunId) return null
  return latest.status === 'succeeded' || latest.status === 'failed' || latest.status === 'cancelled'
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
  startingRun: boolean,
  queuedCount: number,
): 'Send' | 'Queue' {
  return activeRun || startingRun || queuedCount > 0 ? 'Queue' : 'Send'
}
