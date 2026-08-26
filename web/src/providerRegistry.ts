export type ProviderRecord = {
  id: string
  name: string
  type: 'llama.cpp' | 'vllm' | 'codex'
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
  type: 'llama.cpp' | 'vllm' | 'codex'
  baseUrl: string
  model: string
  requestTimeoutSeconds: string
  embeddingDimensions: string
  enabled: boolean
}

export type ProviderDraftErrors = Partial<Record<keyof ProviderDraft, string>>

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

export function decodeProviders(value: unknown): ProviderRecord[] {
  if (!Array.isArray(value)) throw new Error('Provider registry returned an invalid response.')
  const providers = value.map((item): ProviderRecord => {
    if (!item || typeof item !== 'object') throw new Error('Provider registry returned an invalid record.')
    const record = item as Record<string, unknown>
    const type = requireString(record.type, 'type')
    if (type !== 'llama.cpp' && type !== 'vllm' && type !== 'codex') {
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
    if (type === 'codex' && record.baseUrl !== null) {
      throw new Error('Provider base URL is invalid.')
    }
    if (type === 'codex' && embeddingDimensions !== null) {
      throw new Error('Provider embedding dimensions are invalid.')
    }
    if (typeof record.enabled !== 'boolean' || typeof record.isDefaultChat !== 'boolean'
        || typeof record.isDefaultCompaction !== 'boolean' || typeof isDefaultMemoryCurator !== 'boolean'
        || typeof isDefaultEmbedding !== 'boolean') {
      throw new Error('Provider state is invalid.')
    }
    return {
      id: requireString(record.id, 'id'),
      name: requireString(record.name, 'name'),
      type,
      baseUrl: type === 'codex' ? null : requireString(record.baseUrl, 'base URL'),
      model: requireString(record.model, 'model'),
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

export function validateProviderDraft(draft: ProviderDraft): ProviderDraftErrors {
  const errors: ProviderDraftErrors = {}
  const name = draft.name.trim()
  if (name.length < 1 || name.length > 100) errors.name = 'Enter 1–100 characters.'
  if (draft.type !== 'llama.cpp' && draft.type !== 'vllm' && draft.type !== 'codex') {
    errors.type = 'Choose llama.cpp, vLLM, or Codex.'
  }
  const model = draft.model.trim()
  if (model.length < 1 || model.length > 500) errors.model = 'Enter 1–500 characters.'
  const timeout = Number(draft.requestTimeoutSeconds)
  if (!Number.isInteger(timeout) || timeout < 1 || timeout > 600) {
    errors.requestTimeoutSeconds = 'Enter a whole number from 1 to 600.'
  }
  const dimensions = draft.embeddingDimensions.trim()
  if (draft.type === 'codex' && dimensions) {
    errors.embeddingDimensions = 'Codex does not support embedding dimensions.'
  } else if (dimensions && (!Number.isInteger(Number(dimensions)) || Number(dimensions) < 1 || Number(dimensions) > 4096)) {
    errors.embeddingDimensions = 'Leave empty or enter a whole number from 1 to 4096.'
  }
  if (draft.type === 'codex') {
    if (draft.baseUrl.trim()) errors.baseUrl = 'Codex uses the local app-server and cannot have a base URL.'
  } else {
    try {
      const url = new URL(draft.baseUrl.trim())
      if ((url.protocol !== 'http:' && url.protocol !== 'https:') || url.username || url.password
          || url.search || url.hash) throw new Error()
    } catch {
      errors.baseUrl = 'Enter an absolute HTTP(S) URL without credentials, query, or fragment.'
    }
  }
  return errors
}

export function providerRequest(draft: ProviderDraft, displayOrder: number) {
  const request: Record<string, unknown> = {
    name: draft.name.trim(),
    type: draft.type,
    baseUrl: draft.type === 'codex' ? null : draft.baseUrl.trim(),
    model: draft.model.trim(),
    requestTimeoutSeconds: Number(draft.requestTimeoutSeconds),
    enabled: draft.enabled,
    displayOrder,
  }
  if (draft.type !== 'codex' && draft.embeddingDimensions.trim()) {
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
