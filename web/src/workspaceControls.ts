import { useCallback, useLayoutEffect, useRef, type Dispatch, type RefObject, type SetStateAction } from 'react'
import type { Agent, Conversation, ProviderStatus, RuntimeSettings } from './appTypes.ts'
import type { ErrorChannel, ErrorScope, RequestGuard } from './appState.ts'
import type { ComposerSessionState, QueueEdit } from './composerSession.ts'
import type { QueuedTurn } from './composerQueue.ts'
import type { TurnEdit } from './turnEdit.ts'
import type { PendingAttachmentWork, UnsentNavigationRequest } from './unsentWork.ts'
import type { WorkspaceViewId } from './viewArchitecture.ts'

/**
 * Returns a function whose identity never changes and which invokes the
 * callback from the most recent commit. Invoke it only from event handlers,
 * effects and async continuations (never during render); it then observes the
 * same committed state that a handler attached during that commit would.
 */
export function useStableCallback<Args extends unknown[], Result>(
  callback: (...args: Args) => Result,
): (...args: Args) => Result {
  const latest = useRef(callback)
  useLayoutEffect(() => { latest.current = callback })
  return useCallback((...args: Args) => latest.current(...args), [])
}

/**
 * Shell-owned workspace state seams handed to the always-mounted view owners.
 * Every member is identity-stable for the shell's lifetime: refs are updated by the
 * shell after each commit, setters come from useState, and callbacks are stable,
 * so passing this object never re-renders a memoized owner.
 */
export type WorkspaceControls = Readonly<{
  selectedAgentIdRef: RefObject<string | null>
  selectedConversationIdRef: RefObject<string | null>
  agentsRef: RefObject<Agent[]>
  conversationsRef: RefObject<Conversation[]>
  composerSessionRef: RefObject<ComposerSessionState>
  explicitNavigationGenerationRef: RefObject<number>
  pendingUnsentNavigationRef: RefObject<UnsentNavigationRequest | null>
  unsentNavigationGenerationRef: RefObject<number>
  setAgents: Dispatch<SetStateAction<Agent[]>>
  setSelectedAgentId: Dispatch<SetStateAction<string | null>>
  setConversations: Dispatch<SetStateAction<Conversation[]>>
  setSelectedConversationId: Dispatch<SetStateAction<string | null>>
  setConversationListRevision: Dispatch<SetStateAction<number>>
  setComposerDrafts: Dispatch<SetStateAction<Record<string, string>>>
  setQueuedTurnsByConversation: Dispatch<SetStateAction<Record<string, QueuedTurn[]>>>
  setComposerConversations: Dispatch<SetStateAction<ComposerSessionState['conversations']>>
  setEditingQueuedTurn: Dispatch<SetStateAction<QueueEdit | null>>
  setEditingTurn: Dispatch<SetStateAction<TurnEdit | null>>
  setComposerSkills: Dispatch<SetStateAction<NonNullable<ComposerSessionState['skills']>>>
  /** Rereads the bounded attention page (after a dismissal the server also invalidates it). */
  invalidateAttention: () => void
  setPendingAttachmentWork: Dispatch<SetStateAction<PendingAttachmentWork | null>>
  setProviderStatus: Dispatch<SetStateAction<ProviderStatus | null>>
  setRuntimeSettings: Dispatch<SetStateAction<RuntimeSettings | null>>
  setChannelError: (channel: ErrorChannel, error: string | null, scope?: ErrorScope) => void
  acknowledgeContextControlChange: (editedProviderId?: string) => void
  tryAcquireAgentMutation: (agentId: string) => boolean
  releaseAgentMutation: (agentId: string) => void
  agentMutationsRef: RefObject<RequestGuard>
  selectView: (view: WorkspaceViewId) => void
  selectAgent: (agentId: string) => void
  selectConversation: (conversationId: string) => void
  openChannelConversation: (agentId: string, conversationId: string) => void
  /** Clears the chat owner's loaded conversation state (transcript, live and job
   * state) in the same commit as a shell selection change that invalidates it. */
  resetConversationState: () => void
  /** Drops the chat owner's displayed exact context estimate. */
  setContextEstimate: (value: null) => void
  /** Opens Settings → Rules filtered to one coding project; null for a User, who has no Settings. */
  openProjectRules: ((project: { id: string; name: string }) => void) | null
  /** Opens Memory Wiki → Memory status for one agent (a failed memory request in the attention summary). */
  openMemoryStatus: (agentId: string) => void
}>
