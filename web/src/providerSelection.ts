import { isServerTrimmed } from './jsonValues.ts'
type ProviderModel = {
  id: string
  name: string | null
  displayName: string | null
  description: string | null
  contextMaximum: number | null
  supportedReasoningEfforts: string[] | null
  defaultReasoningEffort: string | null
  inputModalities: string[] | null
  isDefault: boolean | null
}

export type ProviderModelCatalog = {
  providerId: string
  providerType: string
  availability: 'available' | 'unavailable'
  error: string | null
  models: ProviderModel[]
}

export type ConversationProviderSelection = {
  providerId: string
  model: string
  reasoningEffort: string | null
}

export type ProviderSelectionRequestIdentity = {
  generation: number
  conversationId: string
  providerId: string
}

const nullableString = (value: unknown, field: string, maximum = 500): string | null => {
  if (value === null) return null
  if (typeof value !== 'string' || value.length === 0 || value.length > maximum
      || !isServerTrimmed(value)) throw new Error(`Provider model ${field} is invalid.`)
  return value
}

const nullableStringArray = (value: unknown, field: string): string[] | null => {
  if (value === null) return null
  if (!Array.isArray(value) || value.length > 100
      || value.some((item) => typeof item !== 'string' || item.length === 0
        || item.length > 100 || !isServerTrimmed(item))
      || new Set(value).size !== value.length) {
    throw new Error(`Provider model ${field} is invalid.`)
  }
  return [...value]
}

export function decodeProviderModelCatalog(value: unknown): ProviderModelCatalog {
  if (!value || typeof value !== 'object') throw new Error('Provider model catalog returned an invalid response.')
  const record = value as Record<string, unknown>
  if (typeof record.providerId !== 'string' || record.providerId.length === 0) {
    throw new Error('Provider model catalog provider ID is invalid.')
  }
  if (typeof record.providerType !== 'string'
      || record.providerType.length === 0
      || record.providerType.length > 100
      || !isServerTrimmed(record.providerType)) {
    throw new Error('Provider model catalog type is invalid.')
  }
  if (record.availability !== 'available' && record.availability !== 'unavailable') {
    throw new Error('Provider model catalog availability is invalid.')
  }
  const error = nullableString(record.error, 'error', 1_000)
  if (!Array.isArray(record.models) || record.models.length > 1_000) {
    throw new Error('Provider model catalog models are invalid.')
  }
  const ids = new Set<string>()
  const models = record.models.map((item): ProviderModel => {
    if (!item || typeof item !== 'object') throw new Error('Provider model catalog returned an invalid model.')
    const model = item as Record<string, unknown>
    if (typeof model.id !== 'string' || model.id.length === 0
        || model.id.length > 500 || !isServerTrimmed(model.id) || ids.has(model.id)) {
      throw new Error('Provider model catalog model ID is invalid.')
    }
    ids.add(model.id)
    const contextMaximum = model.contextMaximum
    if (contextMaximum !== null && (!Number.isSafeInteger(contextMaximum) || (contextMaximum as number) < 1)) {
      throw new Error('Provider model context maximum is invalid.')
    }
    const isDefault = model.isDefault
    if (isDefault !== null && typeof isDefault !== 'boolean') {
      throw new Error('Provider model default state is invalid.')
    }
    const supportedReasoningEfforts = nullableStringArray(
      model.supportedReasoningEfforts,
      'reasoning efforts',
    )
    const defaultReasoningEffort = nullableString(model.defaultReasoningEffort, 'default reasoning effort')
    if (defaultReasoningEffort !== null
        && !supportedReasoningEfforts?.includes(defaultReasoningEffort)) {
      throw new Error('Provider model default reasoning effort is not supported.')
    }
    return {
      id: model.id,
      name: nullableString(model.name, 'name'),
      displayName: nullableString(model.displayName, 'display name'),
      description: nullableString(model.description, 'description', 10_000),
      contextMaximum: contextMaximum as number | null,
      supportedReasoningEfforts,
      defaultReasoningEffort,
      inputModalities: nullableStringArray(model.inputModalities, 'input modalities'),
      isDefault: isDefault as boolean | null,
    }
  })
  if (record.availability === 'unavailable' && models.length > 0) {
    throw new Error('Unavailable provider model catalog contains models.')
  }
  if (models.filter((model) => model.isDefault === true).length > 1) {
    throw new Error('Provider model catalog contains multiple default models.')
  }
  return {
    providerId: record.providerId,
    providerType: record.providerType,
    availability: record.availability,
    error,
    models,
  }
}

export function deriveProviderSelection(
  catalog: ProviderModelCatalog,
  current: ConversationProviderSelection | null,
): ConversationProviderSelection | null {
  if (catalog.availability !== 'available' || catalog.models.length === 0) return null
  const currentModel = current && catalog.models.find((model) => model.id === current.model)
  const model = currentModel
    ?? catalog.models.find((item) => item.isDefault === true)
    ?? catalog.models[0]
  if (!model) return null
  const efforts = model.supportedReasoningEfforts
  const reasoningEffort = currentModel && current
    && (current.reasoningEffort === null || efforts?.includes(current.reasoningEffort))
    ? current.reasoningEffort
    : model.defaultReasoningEffort ?? null
  return { providerId: catalog.providerId, model: model.id, reasoningEffort }
}

export function selectionForModel(
  catalog: ProviderModelCatalog,
  modelId: string,
): ConversationProviderSelection | null {
  const model = catalog.models.find((item) => item.id === modelId)
  if (catalog.availability !== 'available' || !model) return null
  return {
    providerId: catalog.providerId,
    model: model.id,
    reasoningEffort: model.defaultReasoningEffort ?? null,
  }
}

export function providerSelectionRequest(selection: ConversationProviderSelection) {
  return {
    providerId: selection.providerId,
    model: selection.model,
    reasoningEffort: selection.reasoningEffort,
  }
}

export function providerSelectionRequestIsCurrent(
  request: ProviderSelectionRequestIdentity,
  current: ProviderSelectionRequestIdentity | null,
  selectedConversationId: string | null,
): boolean {
  return current !== null
    && request.generation === current.generation
    && request.conversationId === current.conversationId
    && request.providerId === current.providerId
    && request.conversationId === selectedConversationId
}

export function providerModelLabel(model: ProviderModel): string {
  return model.displayName ?? model.name ?? model.id
}
