import type { ProviderDraft } from './providerRegistry.ts'

export type ProviderDiscoverySource = Readonly<Omit<ProviderDraft, 'configuration'>> & {
  readonly configuration: Readonly<ProviderDraft['configuration']>
}

export function captureProviderDiscoverySource(draft: ProviderDraft): ProviderDiscoverySource {
  return { ...draft, configuration: { ...draft.configuration } }
}

export function providerDiscoverySourceMatches(source: ProviderDiscoverySource, draft: ProviderDraft): boolean {
  if (source.name !== draft.name || source.type !== draft.type || source.model !== draft.model
      || source.requestTimeoutSeconds !== draft.requestTimeoutSeconds || source.enabled !== draft.enabled) return false
  const keys = Object.keys(source.configuration)
  return keys.length === Object.keys(draft.configuration).length
    && keys.every((key) => Object.hasOwn(draft.configuration, key) && source.configuration[key] === draft.configuration[key])
}

export function providerDiscoveryRequestIsCurrent(
  request: { generation: number; source: ProviderDiscoverySource },
  current: typeof request | null,
  editorGeneration: number,
  draft: ProviderDraft,
  signal: AbortSignal,
): boolean {
  return !signal.aborted && current === request && request.generation === editorGeneration
    && providerDiscoverySourceMatches(request.source, draft)
}
