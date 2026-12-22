import type { Attachment, Message, Run, SkillChip } from './appTypes.ts'
import type { QueuedTurn } from './composerQueue.ts'
import { compareTimestamps } from './timestampOrder.ts'

// The conversation's message queue lives on the server (POST /api/conversations/{id}/queue): a message sent while a
// run is active waits there and becomes a turn of its own when that run ends, whether or not any tab is open. The
// conversation's live state lists the waiting messages (`queuedTurns`), so every tab and device shows the same queue
// and can edit or delete an entry. While the conversation waits for the person, the queue is held (`queueHold`): with
// a question open nothing is sent until it is answered or dismissed, and what a stopped run left behind (a deletion
// that was then refused) goes on after the next message. What a tab still holds itself is only what the server has not accepted yet (an
// upload in flight, a failed request, an answer bound to a question, a context choice): composerQueue.ts.

export const isQueueVersion = (value: unknown): value is string =>
  typeof value === 'string' && /^[0-9a-f]{64}$/.test(value)

export function serverQueuePath(conversationId: string, turn: QueuedTurn): string {
  if (!turn.serverEntryId || !isQueueVersion(turn.queueVersion))
    throw new Error('The queued message version is missing. Refresh before changing it.')
  return `/api/conversations/${encodeURIComponent(conversationId)}/queue/${encodeURIComponent(turn.serverEntryId)}?expectedQueueVersion=${turn.queueVersion}`
}

/** A message waiting on the server, as the live state and the queue routes give it. */
export type ServerQueuedTurn = {
  queueVersion: string
  id: string
  /** The sender's request ID: a replay of the same request resolves to this entry, or to the turn it became. */
  requestId: string
  /** The run it waits behind, or (held) the ended run it waited behind. */
  runId: string
  content: string
  attachments: Attachment[]
  createdAt: string
  /** The skills it carries; absent from an older server. */
  skills?: SkillChip[]
}

/** Why the queue is not being sent although no run is working (`queueHold` of the live state). */
export type QueueHold = 'question' | 'stopped'

/** POST /queue: the message waits behind the active run (or in a held queue), or (none was active, or it already was sent) is a turn. */
export type QueueResponse =
  | { disposition: 'queued'; entry: ServerQueuedTurn }
  | { disposition: 'turn'; turn: { message: Message; run: Run } | unknown }

/** A local turn the server queue takes: plain text and files. An answer to a question and a turn that continues a
 * chosen context are bound to state the queue does not carry, so they are sent as turns when no run is active. */
export function queueableTurn(turn: Pick<QueuedTurn, 'answerToQuestionId' | 'resumeRunId'>): boolean {
  return !turn.answerToQuestionId && !turn.resumeRunId
}

/**
 * The composer's list: the server's entries in the order they will be sent, then this tab's own. A local turn with a
 * server entry's request ID (the copy a steering attempt works on) stands in for that entry, at the entry's place.
 * `serverEntryId` marks the entries whose Edit and Delete act on the server.
 */
export function composeQueueList(
  server: readonly ServerQueuedTurn[],
  local: readonly QueuedTurn[],
  editingEntryId: string | null,
  busy: ReadonlyMap<string, string>,
): QueuedTurn[] {
  if (server.length === 0) return local as QueuedTurn[]
  const localById = new Map(local.map((turn) => [turn.id, turn]))
  const standingIn = new Set<string>()
  const listed = server.map((entry): QueuedTurn => {
    const copy = localById.get(entry.requestId)
    if (copy) {
      standingIn.add(copy.id)
      return copy
    }
    const busyLabel = busy.get(entry.id)
    return {
      id: entry.requestId,
      serverEntryId: entry.id,
      queueVersion: entry.queueVersion,
      content: entry.content,
      ...(entry.attachments.length ? { attachmentIds: entry.attachments.map((attachment) => attachment.id) } : {}),
      ...(entry.skills?.length ? { skills: entry.skills } : {}),
      phase: entry.id === editingEntryId ? 'editing' : 'pending',
      ...(busyLabel ? { busyLabel } : {}),
    }
  })
  return [...listed, ...local.filter((turn) => !standingIn.has(turn.id))]
}

/** A delayed edit receipt may precede a newer live replacement, deletion or promotion.
 * Never reinsert an edited entry or undo its transfer to another run. */
export function applyQueueEdit(queue: ServerQueuedTurn[], original: QueuedTurn, saved: ServerQueuedTurn): ServerQueuedTurn[] {
  const current = queue.find(item => item.id === original.serverEntryId)
  if (!current || current.requestId !== original.id || current.queueVersion !== original.queueVersion) return queue
  return queue.map(item => item === current ? { ...current, content: saved.content, queueVersion: saved.queueVersion } : item)
}

/** The queue after the server accepted, changed or removed one entry, until the next live state lists it. */
export function withServerEntry(queue: readonly ServerQueuedTurn[], entry: ServerQueuedTurn): ServerQueuedTurn[] {
  return queue.some((item) => item.id === entry.id)
    ? queue.map((item) => item.id === entry.id ? entry : item)
    : [...queue, entry].sort((left, right) => compareTimestamps(left.createdAt, right.createdAt))
}

/** Whether a newly read queue shows what the held one does, so an unchanged live state re-renders nothing. */
export function sameServerQueue(left: readonly ServerQueuedTurn[], right: readonly ServerQueuedTurn[]): boolean {
  return left.length === right.length && left.every((entry, index) => {
    const other = right[index]!
    return entry.id === other.id && entry.queueVersion === other.queueVersion
      && entry.skills?.length === other.skills?.length
      && (entry.skills ?? []).every((skill, position) => {
        const chip = other.skills![position]!
        return skill.id === chip.id && skill.title === chip.title && skill.origin === chip.origin
          && skill.attachable === chip.attachable && skill.bytes === chip.bytes
      })
      && entry.requestId === other.requestId && entry.runId === other.runId && entry.content === other.content
      && entry.attachments.length === other.attachments.length
      && entry.attachments.every((attachment, position) => attachment.id === other.attachments[position]!.id)
  })
}

/** Files the server's waiting messages hold: staged, not yet sent, and counted toward the conversation's unsent files. */
export function serverQueuedAttachmentCount(queue: readonly ServerQueuedTurn[]): number {
  return queue.reduce((count, entry) => count + entry.attachments.length, 0)
}

export const QUEUE_ENTRY_GONE = 'That queued message is no longer waiting: it was already sent, steered or deleted.'

/** Shown with the queue while a run is active: what Queue does, and how Steer differs. */
export const QUEUE_EXPLANATION = 'Messages saved on the server are sent one at a time, each as its own turn, when this work has finished, even if this page is closed. Stop ends the current run and leaves the queue in place.'
export const STEER_EXPLANATION = 'Steer puts the first one into the running work now instead.'

/** Shown with a held queue: why nothing is being sent, and what sends it. */
export function queueHoldExplanation(hold: QueueHold): string {
  return hold === 'question'
    ? 'Queued messages wait for your answer: they were sent before the agent asked its question, so they do not answer it. Answer or dismiss the question, and they are sent in order, each as its own turn.'
    : 'Queued messages are waiting: the work before them was stopped. They are sent in order after the next message you send (a message you edit and send again counts); delete the ones you no longer want. Clear context and Compact leave them queued.'
}

/** Why Clear context and Compact cannot be used right now, in the words of their tooltips; null when they can. A held
 * queue is not a reason: nothing is about to be sent, and both leave it as it is. */
export function idleContextActionBlocked(state: { working: boolean; compacting: boolean; queued: boolean }): string | null {
  if (state.working) return 'Not while the agent is working: wait for it, or stop it.'
  if (state.compacting) return 'Not while the context is being compacted.'
  if (state.queued) return 'Not while messages wait to be sent: they are sent first.'
  return null
}
