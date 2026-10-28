import type { Agent, Conversation, CurrentUser, ExecutionScopes } from './appTypes.ts'
import { hasServerText, isRecord } from './jsonValues.ts'
import { isAgentStepLimit } from './agentView.ts'

// Workspace entity DTOs (FeatureEndpoints AgentResponse/ConversationResponse,
// CurrentIdentity CurrentUser). Identifiers are server GUIDs; like the other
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
      || !(value.stepLimit === undefined || value.stepLimit === null || isAgentStepLimit(value.stepLimit)))
    throw new Error('Agent data is invalid.')
  return {
    id: value.id, ownerUserId: value.ownerUserId, name: value.name, systemPrompt: value.systemPrompt,
    stepLimit: value.stepLimit ?? null,
  }
}

export function decodeAgents(value: unknown): Agent[] {
  return decodeList(value, decodeAgent, (agent) => agent.id, 'Agent list')
}

/** A conversation; `agentId`, when given, is the owner the response must name. */
export function decodeConversation(value: unknown, agentId?: string): Conversation {
  if (!isRecord(value) || !id(value.id) || !id(value.ownerUserId) || !id(value.agentId)
      || (agentId !== undefined && value.agentId !== agentId) || !text(value.title) || !id(value.providerId)
      || !text(value.providerName) || !text(value.selectedModel)
      || !(value.reasoningEffort === null || text(value.reasoningEffort))
      // Required: a missing project would file a coding conversation under Chat mode.
      || !(value.projectId === null || id(value.projectId))
      // Required: a missing parent would list a subagent child in the rail. A child never has a project.
      || !(value.parentConversationId === null || id(value.parentConversationId) && value.parentConversationId !== value.id
        && value.projectId === null))
    throw new Error('Conversation data is invalid.')
  return {
    id: value.id, ownerUserId: value.ownerUserId, agentId: value.agentId, title: value.title,
    providerId: value.providerId, providerName: value.providerName, selectedModel: value.selectedModel,
    reasoningEffort: value.reasoningEffort, projectId: value.projectId, parentConversationId: value.parentConversationId,
  }
}

/** One agent's conversation list: every row must belong to that agent. */
export function decodeConversations(value: unknown, agentId: string): Conversation[] {
  return decodeList(value, (item) => decodeConversation(item, agentId), (conversation) => conversation.id, 'Conversation list')
}

export function decodeCurrentUser(value: unknown): CurrentUser {
  if (!isRecord(value) || !id(value.id) || !text(value.displayName)) throw new Error('Current user data is invalid.')
  return { id: value.id, displayName: value.displayName }
}

/** ExecutionScopeEndpoints selects at most 101 canonical scope selectors. Keep
 * this endpoint's bound and identities; never infer an ordinary-context default
 * from a malformed or missing response. */
export function decodeExecutionScopes(value: unknown, conversationId: string): ExecutionScopes {
  const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
  if (!isRecord(value) || typeof value.selectionRequired !== 'boolean'
      || !Array.isArray(value.scopes) || value.scopes.length > 101)
    throw new Error('Conversation context choices returned invalid data.')
  const seen = new Set<string>()
  const scopes = value.scopes.map((scope): ExecutionScopes['scopes'][number] => {
    if (!isRecord(scope) || typeof scope.resumeRunId !== 'string' || !uuid.test(scope.resumeRunId)
        || typeof scope.createdAt !== 'string' || scope.createdAt.length > 33 || !Number.isFinite(Date.parse(scope.createdAt))
        || !(scope.kind === 'ordinary' || scope.kind === 'isolated')
        || seen.has(scope.resumeRunId.toLowerCase()))
      throw new Error('Conversation context choices returned invalid data.')
    seen.add(scope.resumeRunId.toLowerCase())
    return { resumeRunId: scope.resumeRunId, createdAt: scope.createdAt, kind: scope.kind }
  })
  return { conversationId, selectionRequired: value.selectionRequired, scopes }
}
