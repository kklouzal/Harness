import type { Conversation, Message } from './appTypes.ts'
import { COMPOSER_MAX_LENGTH } from './appState.ts'
import { isRecord } from './jsonValues.ts'
import { decodeConversation } from './workspaceContracts.ts'

// Branch (POST /api/conversations/{id}/branch): a new chat that goes on from an earlier message; the original stays as it is.

/** A coding conversation's project cannot be branched with it, and a subagent's transcript belongs to the chat it works for. */
export const isBranchableConversation = (conversation: Pick<Conversation, 'projectId' | 'parentConversationId'>): boolean =>
  conversation.projectId === null && conversation.parentConversationId === null

/**
 * A message a chat can branch at: a person's (also one that reached the agent while it worked) or a reply, whose turn has
 * ended and that no rewind has hidden. `unsettledRunId` is the turn that still runs or waits. A person's message returns to
 * the composer, so one that the composer cannot hold is not offered.
 */
export const isBranchableMessage = (message: Message, unsettledRunId: string | null): boolean =>
  message.rewound !== true && (message.runId === null || message.runId !== unsettledRunId)
  && (message.role === 'assistant' || message.content.length <= COMPOSER_MAX_LENGTH)

export const branchPath = (conversationId: string) => `/api/conversations/${encodeURIComponent(conversationId)}/branch`

/** What the new chat's composer starts with: the text of the person's message it was branched at; null at a reply. */
export function decodeBranch(value: unknown, agentId: string): { conversation: Conversation; draft: string | null } {
  if (!isRecord(value) || !(value.draft === null || isRecord(value.draft) && typeof value.draft.content === 'string'))
    throw new Error('Branch data is invalid.')
  return { conversation: decodeConversation(value.conversation, agentId), draft: value.draft === null ? null : value.draft.content as string }
}
