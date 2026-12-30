// The Wiki page each agent was last shown at, so returning to an agent returns to its page. An entry is only a hint:
// it is validated against the agent's pages and otherwise the Wiki opens on its default.

export type AgentPlaces = Readonly<Record<string, { readonly wikiPage: string }>>

/** Returns `places` itself when nothing changes. */
export function rememberWikiPage(places: AgentPlaces, agentId: string, wikiPage: string): AgentPlaces {
  return places[agentId]?.wikiPage === wikiPage ? places : { ...places, [agentId]: { wikiPage } }
}

/** Drops deleted agents' places. Returns `places` itself when nothing changes. */
export function retainAgentPlaces(places: AgentPlaces, agentIds: readonly string[]): AgentPlaces {
  const kept = Object.entries(places).filter(([agentId]) => agentIds.includes(agentId))
  return kept.length === Object.keys(places).length ? places : Object.fromEntries(kept)
}

/** A malformed entry is no entry, as for the other optional navigation identifiers. */
export function readAgentPlaces(value: unknown): AgentPlaces {
  if (!value || typeof value !== 'object' || Array.isArray(value)) return {}
  return Object.fromEntries(Object.entries(value).flatMap(([agentId, place]) => {
    const wikiPage: unknown = place && typeof place === 'object' ? (place as Record<string, unknown>).wikiPage : null
    return typeof wikiPage === 'string' && wikiPage.length > 0 ? [[agentId, { wikiPage }]] : []
  }))
}
