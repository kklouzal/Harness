import type { Agent, Conversation, ExecutionScopes } from './appTypes.ts'
import { hasServerText, isRecord, isUuid } from './jsonValues.ts'
import { isAgentBackgroundAfter, isAgentGender, isAgentStepLimit } from './agentView.ts'
import { SUBAGENTS_AUTOMATIC, isSubagentNumber } from './subagentNumber.ts'

// Workspace entity DTOs (FeatureEndpoints AgentResponse/ConversationResponse). Identifiers are server GUIDs; like the other
// row decoders they are accepted as non-empty strings and always URL-encoded.

const id = (value: unknown): value is string => typeof value === 'string' && value.length > 0
const text = (value: unknown): value is string => typeof value === 'string' && hasServerText(value)

function decodeList<T>(value: unknown, decode: (item: unknown) => T, identify: (item: T) => string, label: string): T[] {
  if (!Array.isArray(value)) throw new Error(`${label} returned an invalid response.`)
  const items = value.map(decode)
  if (new Set(items.map(identify)).size !== items.length) throw new Error(`${label} returned duplicate entries.`)
  return items
}

/** An agent as returned by list, create and update (owner-scoped). */
export function decodeAgent(value: unknown): Agent {
  if (!isRecord(value) || !id(value.id) || !id(value.ownerUserId) || !text(value.name)
      || typeof value.systemPrompt !== 'string'
      || !(value.stepLimit === undefined || value.stepLimit === null || isAgentStepLimit(value.stepLimit))
      || !(value.backgroundAfterSeconds === undefined || value.backgroundAfterSeconds === null || isAgentBackgroundAfter(value.backgroundAfterSeconds))
      || !(value.subagentNumber === undefined || isSubagentNumber(value.subagentNumber))
      || !(value.gender === undefined || value.gender === null || isAgentGender(value.gender)))
    throw new Error('Agent data is invalid.')
  return {
    id: value.id, ownerUserId: value.ownerUserId, name: value.name, systemPrompt: value.systemPrompt,
    stepLimit: value.stepLimit ?? null, backgroundAfterSeconds: value.backgroundAfterSeconds ?? null,
    subagentNumber: value.subagentNumber ?? SUBAGENTS_AUTOMATIC, gender: value.gender ?? null,
  }
}

export function decodeAgents(value: unknown): Agent[] {
  return decodeList(value, decodeAgent, (agent) => agent.id, 'Agent list')
}

/** A conversation; `agentId`, when given, is the agent the response must name. */
export function decodeConversation(value: unknown, agentId?: string): Conversation {
  if (!isRecord(value) || !id(value.id) || !id(value.ownerUserId) || !id(value.agentId)
      || (agentId !== undefined && value.agentId !== agentId) || !text(value.title) || !id(value.providerId)
      || !text(value.providerName) || !text(value.selectedModel)
      || !(value.reasoningEffort === null || text(value.reasoningEffort))
      // Required: a missing project would list a coding conversation among the chats.
      || !(value.projectId === null || id(value.projectId))
      // Required: a missing parent would list a subagent child in the rail. A child never has a project.
      || !(value.parentConversationId === null || id(value.parentConversationId) && value.parentConversationId !== value.id
        && value.projectId === null)
      || ![value.lastActivityAt, value.createdAt].every((time) => time === undefined || time === null
        || typeof time === 'string' && !Number.isNaN(Date.parse(time)))
      || !(value.branchedFrom === undefined || value.branchedFrom === null
        || isRecord(value.branchedFrom) && id(value.branchedFrom.id) && text(value.branchedFrom.title))
      || !(value.channelChatter === undefined || typeof value.channelChatter === 'boolean')
      || !(value.cronJobId === undefined || value.cronJobId === null || id(value.cronJobId)))
    throw new Error('Conversation data is invalid.')
  return {
    id: value.id, ownerUserId: value.ownerUserId, agentId: value.agentId, title: value.title,
    providerId: value.providerId, providerName: value.providerName, selectedModel: value.selectedModel,
    reasoningEffort: value.reasoningEffort, projectId: value.projectId, parentConversationId: value.parentConversationId,
    ...(typeof value.lastActivityAt === 'string' ? { lastActivityAt: value.lastActivityAt } : {}),
    ...(typeof value.createdAt === 'string' ? { createdAt: value.createdAt } : {}),
    // Always set, so a merged list row (conversationDirectory.ts) loses what the server no longer sends.
    channelChatter: value.channelChatter === true,
    branchedFrom: isRecord(value.branchedFrom) ? { id: value.branchedFrom.id as string, title: value.branchedFrom.title as string } : null,
    ...(id(value.cronJobId) ? { cronJobId: value.cronJobId } : {}),
  }
}

/** An answer of `GET /api/conversations`; `agentId`, when given, is the agent every row must belong to. */
export function decodeConversationPage(value: unknown, agentId?: string): { conversations: Conversation[]; nextCursor: string | null } {
  if (!isRecord(value) || !(value.nextCursor === null || id(value.nextCursor))) throw new Error('Conversation list returned an invalid response.')
  return {
    conversations: decodeList(value.conversations, (item) => {
      const position = (item as { position?: unknown } | null)?.position
      if (!(position === undefined || Number.isSafeInteger(position))) throw new Error('Conversation list returned an invalid response.')
      // Always set, so a held row loses its place once the list has none.
      return { ...decodeConversation(item, agentId), position: position as number | undefined ?? null }
    }, (conversation) => conversation.id, 'Conversation list'),
    nextCursor: value.nextCursor,
  }
}

/** ExecutionScopeEndpoints selects at most 101 canonical scope selectors. Keep
 * this endpoint's bound and identities; never infer an ordinary-context default
 * from a malformed or missing response. */
export function decodeExecutionScopes(value: unknown, conversationId: string): ExecutionScopes {
  if (!isRecord(value) || typeof value.selectionRequired !== 'boolean'
      || !Array.isArray(value.scopes) || value.scopes.length > 101)
    throw new Error('Conversation context choices returned invalid data.')
  const seen = new Set<string>()
  const scopes = value.scopes.map((scope): ExecutionScopes['scopes'][number] => {
    if (!isRecord(scope) || !isUuid(scope.resumeRunId)
        || typeof scope.createdAt !== 'string' || scope.createdAt.length > 33 || !Number.isFinite(Date.parse(scope.createdAt))
        || !(scope.kind === 'ordinary' || scope.kind === 'isolated')
        || seen.has(scope.resumeRunId.toLowerCase()))
      throw new Error('Conversation context choices returned invalid data.')
    seen.add(scope.resumeRunId.toLowerCase())
    return { resumeRunId: scope.resumeRunId, createdAt: scope.createdAt, kind: scope.kind }
  })
  return { conversationId, selectionRequired: value.selectionRequired, scopes }
}
