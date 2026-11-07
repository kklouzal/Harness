import type { ProviderDraft } from './providerRegistry.ts'

export type ProviderDiscoverySource = Readonly<Omit<ProviderDraft, 'configuration' | 'credential'>> & {
  readonly configuration: Readonly<ProviderDraft['configuration']>
  readonly credential: Readonly<ProviderDraft['credential']>
}

/** The draft a discovery was sent for, including its credential: a changed credential makes the result stale. */
export function captureProviderDiscoverySource(draft: ProviderDraft): ProviderDiscoverySource {
  return { ...draft, configuration: { ...draft.configuration },
    credential: { ...draft.credential, headers: draft.credential.headers.map((header) => ({ ...header })) } }
}

function credentialMatches(source: ProviderDiscoverySource['credential'], draft: ProviderDraft['credential']): boolean {
  return source.kind === draft.kind && source.action === draft.action && source.username === draft.username
    && source.password === draft.password && source.token === draft.token && source.headers.length === draft.headers.length
    && source.headers.every((header, index) => header.name === draft.headers[index]?.name && header.value === draft.headers[index]?.value)
}

export function providerDiscoverySourceMatches(source: ProviderDiscoverySource, draft: ProviderDraft): boolean {
  if (source.name !== draft.name || source.type !== draft.type || source.model !== draft.model
      || source.requestTimeoutSeconds !== draft.requestTimeoutSeconds || source.enabled !== draft.enabled
      || !credentialMatches(source.credential, draft.credential)) return false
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
