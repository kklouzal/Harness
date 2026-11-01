import { conversationMode, type ChatModeSelections, type ModeConversation } from './chatSelection.ts'
import type { ChatMode } from './workspaceNavigation.ts'

// Where each agent's views last were, so returning to an agent returns to its place. Entries are
// only hints: every use validates against a fresh directory and falls back to that view's default.

export type AgentPlace = Readonly<Partial<Record<ChatMode | 'wikiPage', string>>>
export type AgentPlaces = Readonly<Record<string, AgentPlace>>

/** Returns `places` itself when nothing changes. */
export function rememberAgentPlace(places: AgentPlaces, agentId: string, key: keyof AgentPlace, id: string): AgentPlaces {
  return places[agentId]?.[key] === id ? places : { ...places, [agentId]: { ...places[agentId], [key]: id } }
}

/** Both Chat modes' settled selections; a mode with no open conversation leaves its place as it was. */
export function rememberModeSelections(places: AgentPlaces, selections: ChatModeSelections): AgentPlaces {
  let next = places
  for (const mode of ['conversation', 'coding'] as const) {
    const selection = selections[mode]
    if (selection?.conversationId) next = rememberAgentPlace(next, selection.agentId, mode, selection.conversationId)
  }
  return next
}

/** The agent's remembered conversation of `mode` while it is still listed there as a top-level conversation. */
export function rememberedConversationId(
  place: AgentPlace | undefined,
  conversations: readonly ModeConversation[],
  mode: ChatMode,
): string | null {
  const conversation = conversations.find((item) => item.id === place?.[mode])
  return conversation && !conversation.parentConversationId && conversationMode(conversation) === mode ? conversation.id : null
}

/** Drops deleted agents' places. Returns `places` itself when nothing changes. */
export function retainAgentPlaces(places: AgentPlaces, agentIds: readonly string[]): AgentPlaces {
  const kept = Object.entries(places).filter(([agentId]) => agentIds.includes(agentId))
  return kept.length === Object.keys(places).length ? places : Object.fromEntries(kept)
}

/** A malformed entry is no entry, as for the other optional navigation identifiers. */
export function readAgentPlaces(value: unknown): AgentPlaces {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return {}
  const places: Array<[string, AgentPlace]> = []
  for (const [agentId, place] of Object.entries(value)) {
    if (!place || typeof place !== 'object' || Array.isArray(place)) continue
    const ids = (['conversation', 'coding', 'wikiPage'] as const).flatMap((key) => {
      const id = (place as Record<string, unknown>)[key]
      return typeof id === 'string' && id.length > 0 ? [[key, id] as const] : []
    })
    if (ids.length > 0) places.push([agentId, Object.fromEntries(ids)])
  }
  return Object.fromEntries(places)
}
