import type { PendingSteering, SkillChip } from './appTypes.ts'

// Messages for the working agent that it has not got yet: steering that Harness accepted (POST /api/runs/{id}/steer
// answered `pending`), an answer to an open question, and channel messages that wait behind the run. They reach the agent
// after its current step, or become the next turn when the run ends first, and are messages of the transcript from then on. The conversation's live state
// lists them (`pendingSteering`), so they survive a reload and show in every tab; the tab that sent one also remembers it
// locally, only until the next live state arrives.

export type LocalPendingSteering = { runId: string; requestId: string; content: string; skills?: SkillChip[] }

export type WaitingMessage = {
  requestId: string
  content: string
  /** Only the start of the text is here. */
  shortened: boolean
  /** The entry that Take back names; null for a channel's message and until the live state lists a message just sent. */
  entryId: string | null
  channel: boolean
  sender: string | null
  skills: SkillChip[]
}

export type WaitingMessages = { items: WaitingMessage[]; /** Older ones that the live state only counts. */ unlisted: number }

const NONE: WaitingMessages = { items: [], unlisted: 0 }

/** What waits for the active run, oldest first. The live state's list is preferred; `local` bridges the moment between an
 * accepted message and the state that lists it. */
export function waitingMessages(server: PendingSteering | null, local: LocalPendingSteering | null, activeRunId: string | null): WaitingMessages {
  if (activeRunId === null) return NONE
  const listed = server?.runId === activeRunId ? server : null
  const items = (listed?.requests ?? []).map((request): WaitingMessage => ({
    requestId: request.requestId, content: request.preview, shortened: request.shortened, entryId: request.channel ? null : request.id,
    channel: request.channel === true, sender: request.sender ?? null, skills: request.skills ?? [],
  }))
  if (local?.runId === activeRunId && !items.some((item) => item.requestId === local.requestId))
    items.push({ requestId: local.requestId, content: local.content, shortened: false, entryId: null, channel: false, sender: null, skills: local.skills ?? [] })
  return items.length === 0 ? NONE : { items, unlisted: Math.max(0, (listed?.count ?? 0) - (listed?.requests.length ?? 0)) }
}

/** The list without a message that was taken back. */
export function withoutWaiting(pending: PendingSteering, entryId: string): PendingSteering | null {
  const requests = pending.requests.filter((request) => request.id !== entryId)
  return requests.length === pending.requests.length ? pending
    : requests.length === 0 ? null : { ...pending, count: pending.count - 1, requests }
}

/** When the agent gets what waits. `stepwise`: Harness runs the provider's tools and hands messages over between them;
 * a provider that runs its own gets them as the next turn. */
export const waitingText = (paused: boolean, stepwise: boolean): string => paused
  ? 'Waiting. The agent gets this once its provider answers again.'
  : stepwise ? 'Waiting. The agent gets this after its current step. If it finishes first, this starts the next turn.'
    : 'Waiting. The agent gets this as its next turn when it finishes.'
