import { useState } from 'react'
import { api, createRequestId, jsonRequest } from './appApi.ts'
import { commandExecutionPath, commandExecutionRequest } from './slashCommands.ts'
import { useStableCallback } from './workspaceControls.ts'

// Stopping without a run at hand (docs/execution.md#after-a-stop): /stop in a conversation ends that agent's own work, also a
// wait or a message that would have started it; "all" ends that of the subagents below it too. A run is stopped by its own id.

export const stopConversation = (conversationId: string, scope: 'all' | null): Promise<unknown> =>
  api<unknown>(commandExecutionPath(conversationId), jsonRequest(commandExecutionRequest({ name: 'stop', arguments: scope }, createRequestId())))

/** The subagent list's Stop all. What stopped shows in the list, with the next state of the conversation. */
export function useStopAll(conversationId: string | null, onFailure: (conversationId: string, reason: unknown) => void) {
  const [stopping, setStopping] = useState<string | null>(null)
  const stopAll = useStableCallback(() => {
    if (conversationId === null || stopping !== null) return
    setStopping(conversationId)
    stopConversation(conversationId, 'all').catch((reason: unknown) => onFailure(conversationId, reason)).finally(() => setStopping(null))
  })
  return { stopAll, stoppingAll: stopping !== null && stopping === conversationId }
}
