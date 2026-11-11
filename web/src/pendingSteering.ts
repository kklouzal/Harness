import type { PendingSteering } from './appTypes.ts'

// Steering that Harness accepted and has not delivered yet (POST /api/runs/{id}/steer answered `pending`): it reaches
// the run after its current tool step, or becomes the next turn when the run ends first. The conversation's live
// state lists it (`pendingSteering`), so the notice survives a reload and shows in every tab; the tab that sent a
// request also remembers it locally, only until the next live state arrives.

export type LocalPendingSteering = { runId: string; preview: string }

/** Shown length of the newest request's text; the server sends up to 200 characters. */
export const PENDING_STEERING_PREVIEW_LENGTH = 80

function shortPreview(text: string): string {
  const line = text.replace(/\s+/g, ' ').trim()
  return line.length <= PENDING_STEERING_PREVIEW_LENGTH ? line : `${line.slice(0, PENDING_STEERING_PREVIEW_LENGTH - 1)}…`
}

/**
 * The notice above the composer for the active run, or null when nothing waits on it. The live state's list is
 * preferred (several requests: their count and the newest one's text); `local` bridges the moment between an accepted
 * request and the state that lists it.
 */
export function pendingSteeringNotice(
  server: PendingSteering | null, local: LocalPendingSteering | null, activeRunId: string | null, paused: boolean,
): string | null {
  if (activeRunId === null) return null
  const when = paused ? 'at its next tool step after the provider answers again' : 'after its current tool step'
  const tail = 'if the run finishes first,'
  const newestRequest = server && server.runId === activeRunId && server.count > 0 ? server.requests.at(-1) : undefined
  if (server && newestRequest) {
    const newest = shortPreview(newestRequest.preview)
    return server.count === 1
      ? `Steering “${newest}” reaches this run ${when}; ${tail} it becomes the next turn.`
      : `${server.count} steering messages (newest: “${newest}”) reach this run ${when}; ${tail} they become the next turn.`
  }
  return local && local.runId === activeRunId
    ? `Steering “${shortPreview(local.preview)}” reaches this run ${when}; ${tail} it becomes the next turn.`
    : null
}
