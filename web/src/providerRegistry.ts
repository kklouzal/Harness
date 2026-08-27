export type ProviderRecord = {
  id: string
  name: string
  type: string
  baseUrl: string | null
  model: string
  requestTimeoutSeconds: number
  enabled: boolean
  displayOrder: number
  embeddingDimensions: number | null
  isDefaultChat: boolean
  isDefaultCompaction: boolean
  isDefaultMemoryCurator: boolean
  isDefaultEmbedding: boolean
}

export type ProviderDraft = {
  name: string
  type: string
  baseUrl: string
  model: string
  requestTimeoutSeconds: string
  embeddingDimensions: string
  enabled: boolean
}

export type ProviderDraftErrors = Partial<Record<keyof ProviderDraft, string>>

export type ProviderPluginDescriptor = {
  type: string
  displayName: string
  capabilities: number
  requiresBaseUrl: boolean
  supportsEmbeddingDimensions: boolean
}

export const providerCapabilities = {
  chat: 1,
  tools: 1 << 2,
  nativeContinuation: 1 << 5,
  promptMetrics: 1 << 6,
  textCompletion: 1 << 7,
  embeddings: 1 << 8,
  health: 1 << 10,
  authentication: 1 << 11,
  deferredToolExecution: 1 << 12,
  inlineToolExecution: 1 << 13,
  interactiveAuthentication: 1 << 14,
} as const

const builtInPlugins: ProviderPluginDescriptor[] = [
  { type: 'llama.cpp', displayName: 'llama.cpp', capabilities: 1999 | providerCapabilities.deferredToolExecution, requiresBaseUrl: true, supportsEmbeddingDimensions: true },
  { type: 'vllm', displayName: 'vLLM', capabilities: 1999 | providerCapabilities.deferredToolExecution, requiresBaseUrl: true, supportsEmbeddingDimensions: true },
  { type: 'codex', displayName: 'Codex', capabilities: 1 | 2 | 4 | 16 | 32 | 512 | 1024 | 2048 | providerCapabilities.inlineToolExecution | providerCapabilities.interactiveAuthentication, requiresBaseUrl: false, supportsEmbeddingDimensions: false },
]

export function decodeProviderPlugins(value: unknown): ProviderPluginDescriptor[] {
  if (!Array.isArray(value)) throw new Error('Provider plugin catalog returned an invalid response.')
  const plugins = value.map((item): ProviderPluginDescriptor => {
    if (!item || typeof item !== 'object') throw new Error('Provider plugin catalog returned an invalid descriptor.')
    const record = item as Record<string, unknown>
    if (!Number.isInteger(record.capabilities) || (record.capabilities as number) < 0
        || typeof record.requiresBaseUrl !== 'boolean'
        || typeof record.supportsEmbeddingDimensions !== 'boolean') {
      throw new Error('Provider plugin catalog returned an invalid descriptor.')
    }
    return {
      type: requireBoundedString(record.type, 'plugin type', 100),
      displayName: requireBoundedString(record.displayName, 'plugin display name', 100),
      capabilities: record.capabilities as number,
      requiresBaseUrl: record.requiresBaseUrl,
      supportsEmbeddingDimensions: record.supportsEmbeddingDimensions,
    }
  })
  if (new Set(plugins.map((plugin) => plugin.type)).size !== plugins.length) {
    throw new Error('Provider plugin catalog returned duplicate types.')
  }
  return plugins
}

export function providerSupports(plugin: ProviderPluginDescriptor | undefined, capability: number): boolean {
  return plugin !== undefined && (plugin.capabilities & capability) === capability
}

export function providerSupportsPurpose(
  plugin: ProviderPluginDescriptor | undefined,
  purpose: 'chat' | 'compaction' | 'memoryCurator' | 'embedding',
): boolean {
  if (!plugin) return false
  switch (purpose) {
    case 'chat':
      return providerSupports(plugin, providerCapabilities.chat | providerCapabilities.tools)
        && (providerSupports(plugin, providerCapabilities.inlineToolExecution)
          || providerSupports(plugin, providerCapabilities.deferredToolExecution)
          && providerSupports(plugin, providerCapabilities.promptMetrics))
    case 'compaction':
      return providerSupports(
        plugin,
        providerCapabilities.promptMetrics | providerCapabilities.textCompletion,
      )
    case 'memoryCurator':
      return providerSupports(plugin, providerCapabilities.textCompletion)
    case 'embedding':
      return providerSupports(plugin, providerCapabilities.embeddings)
  }
}

export type ProviderStatusRequestIdentity = {
  generation: number
  providerId: string
}

export function providerStatusRequestIsCurrent(
  request: ProviderStatusRequestIdentity,
  currentRequest: ProviderStatusRequestIdentity | null,
  selectedProviderId: string | null,
): boolean {
  return currentRequest !== null
    && request.generation === currentRequest.generation
    && request.providerId === currentRequest.providerId
    && request.providerId === selectedProviderId
}

export function defaultMemoryCuratorProviderPath(providerId?: string): string {
  return providerId
    ? `/api/providers/default-memory-curator/${providerId}`
    : '/api/providers/default-memory-curator'
}

const requireString = (value: unknown, field: string) => {
  if (typeof value !== 'string' || value.length === 0) throw new Error(`Provider ${field} is invalid.`)
  return value
}

const requireBoundedString = (value: unknown, field: string, maximum: number) => {
  const text = requireString(value, field)
  if (text !== text.trim() || text.length > maximum) throw new Error(`Provider ${field} is invalid.`)
  return text
}

const requireHttpBaseUrl = (value: unknown) => {
  const text = requireBoundedString(value, 'base URL', 2000)
  try {
    const url = new URL(text)
    if ((url.protocol !== 'http:' && url.protocol !== 'https:') || url.username || url.password
        || url.search || url.hash) throw new Error()
  } catch {
    throw new Error('Provider base URL is invalid.')
  }
  return text
}

export function decodeProviders(
  value: unknown,
  plugins: ProviderPluginDescriptor[] = builtInPlugins,
): ProviderRecord[] {
  if (!Array.isArray(value)) throw new Error('Provider registry returned an invalid response.')
  const providers = value.map((item): ProviderRecord => {
    if (!item || typeof item !== 'object') throw new Error('Provider registry returned an invalid record.')
    const record = item as Record<string, unknown>
    const type = requireString(record.type, 'type')
    const plugin = plugins.find((item) => item.type === type)
    if (!plugin) {
      throw new Error('Provider registry returned an unsupported type.')
    }
    const requestTimeoutSeconds = record.requestTimeoutSeconds
    const displayOrder = record.displayOrder
    if (!Number.isInteger(requestTimeoutSeconds) || (requestTimeoutSeconds as number) < 1
        || (requestTimeoutSeconds as number) > 600) {
      throw new Error('Provider timeout is invalid.')
    }
    if (!Number.isInteger(displayOrder) || (displayOrder as number) < 0) {
      throw new Error('Provider order is invalid.')
    }
    const embeddingDimensions = record.embeddingDimensions ?? null
    const isDefaultMemoryCurator = record.isDefaultMemoryCurator
    const isDefaultEmbedding = record.isDefaultEmbedding ?? false
    if (embeddingDimensions !== null && (!Number.isInteger(embeddingDimensions)
        || (embeddingDimensions as number) < 1 || (embeddingDimensions as number) > 4096)) {
      throw new Error('Provider embedding dimensions are invalid.')
    }
    if (plugin.requiresBaseUrl && record.baseUrl === null
        || !plugin.requiresBaseUrl && record.baseUrl !== null) {
      throw new Error('Provider base URL is invalid.')
    }
    if (!plugin.supportsEmbeddingDimensions && embeddingDimensions !== null) {
      throw new Error('Provider embedding dimensions are invalid.')
    }
    if (typeof record.enabled !== 'boolean' || typeof record.isDefaultChat !== 'boolean'
        || typeof record.isDefaultCompaction !== 'boolean' || typeof isDefaultMemoryCurator !== 'boolean'
        || typeof isDefaultEmbedding !== 'boolean') {
      throw new Error('Provider state is invalid.')
    }
    return {
      id: requireString(record.id, 'id'),
      name: requireBoundedString(record.name, 'name', 100),
      type,
      baseUrl: record.baseUrl === null ? null : requireHttpBaseUrl(record.baseUrl),
      model: requireBoundedString(record.model, 'model', 500),
      requestTimeoutSeconds: requestTimeoutSeconds as number,
      enabled: record.enabled,
      displayOrder: displayOrder as number,
      embeddingDimensions: embeddingDimensions as number | null,
      isDefaultChat: record.isDefaultChat,
      isDefaultCompaction: record.isDefaultCompaction,
      isDefaultMemoryCurator,
      isDefaultEmbedding,
    }
  })
  if (new Set(providers.map((provider) => provider.id)).size !== providers.length) {
    throw new Error('Provider registry returned duplicate IDs.')
  }
  return providers.sort((left, right) => left.displayOrder - right.displayOrder || left.id.localeCompare(right.id))
}

export function providerDraft(provider?: ProviderRecord): ProviderDraft {
  return provider ? {
    name: provider.name,
    type: provider.type,
    baseUrl: provider.baseUrl ?? '',
    model: provider.model,
    requestTimeoutSeconds: String(provider.requestTimeoutSeconds),
    embeddingDimensions: provider.embeddingDimensions === null ? '' : String(provider.embeddingDimensions),
    enabled: provider.enabled,
  } : {
    name: '',
    type: 'llama.cpp',
    baseUrl: '',
    model: '',
    requestTimeoutSeconds: '120',
    embeddingDimensions: '',
    enabled: true,
  }
}

export function validateProviderDraft(
  draft: ProviderDraft,
  plugins: ProviderPluginDescriptor[] = builtInPlugins,
): ProviderDraftErrors {
  const errors: ProviderDraftErrors = {}
  const name = draft.name.trim()
  if (name.length < 1 || name.length > 100) errors.name = 'Enter 1–100 characters.'
  const plugin = plugins.find((item) => item.type === draft.type)
  if (!plugin) errors.type = 'Choose an available provider plugin.'
  const model = draft.model.trim()
  if (model.length < 1 || model.length > 500) errors.model = 'Enter 1–500 characters.'
  const timeout = Number(draft.requestTimeoutSeconds)
  if (!Number.isInteger(timeout) || timeout < 1 || timeout > 600) {
    errors.requestTimeoutSeconds = 'Enter a whole number from 1 to 600.'
  }
  const dimensions = draft.embeddingDimensions.trim()
  if (plugin && !plugin.supportsEmbeddingDimensions && dimensions) {
    errors.embeddingDimensions = `${plugin.displayName} does not support embedding dimensions.`
  } else if (dimensions && (!Number.isInteger(Number(dimensions)) || Number(dimensions) < 1 || Number(dimensions) > 4096)) {
    errors.embeddingDimensions = 'Leave empty or enter a whole number from 1 to 4096.'
  }
  if (plugin && !plugin.requiresBaseUrl) {
    if (draft.baseUrl.trim()) errors.baseUrl = plugin.type === 'codex'
      ? 'Codex uses the local app-server and cannot have a base URL.'
      : `${plugin.displayName} uses a provider-managed transport and cannot have a base URL.`
  } else if (plugin) {
    try {
      const baseUrl = draft.baseUrl.trim()
      if (baseUrl.length < 1 || baseUrl.length > 2000) throw new Error()
      const url = new URL(baseUrl)
      if ((url.protocol !== 'http:' && url.protocol !== 'https:') || url.username || url.password
          || url.search || url.hash) throw new Error()
    } catch {
      errors.baseUrl = 'Enter an absolute HTTP(S) URL of at most 2,000 characters without credentials, query, or fragment.'
    }
  }
  return errors
}

export function providerRequest(
  draft: ProviderDraft,
  displayOrder: number,
  plugins: ProviderPluginDescriptor[] = builtInPlugins,
) {
  const plugin = plugins.find((item) => item.type === draft.type)
  const request: Record<string, unknown> = {
    name: draft.name.trim(),
    type: draft.type,
    baseUrl: plugin?.requiresBaseUrl === false ? null : draft.baseUrl.trim(),
    model: draft.model.trim(),
    requestTimeoutSeconds: Number(draft.requestTimeoutSeconds),
    enabled: draft.enabled,
    displayOrder,
  }
  if (plugin?.supportsEmbeddingDimensions !== false && draft.embeddingDimensions.trim()) {
    request.embeddingDimensions = Number(draft.embeddingDimensions)
  }
  return request
}

export function reorderedProviderIds(providers: ProviderRecord[], providerId: string, direction: -1 | 1): string[] | null {
  const ids = providers.map((provider) => provider.id)
  const index = ids.indexOf(providerId)
  const destination = index + direction
  if (index < 0 || destination < 0 || destination >= ids.length) return null
  ;[ids[index], ids[destination]] = [ids[destination], ids[index]]
  return ids
}
