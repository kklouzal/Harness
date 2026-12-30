import { isServerTrimmed } from './jsonValues.ts'
type ProviderModel = {
  id: string
  name: string | null
  displayName: string | null
  description: string | null
  contextMaximum: number | null
  supportedReasoningEfforts: string[] | null
  reasoningEffortAliases: Readonly<Record<string, string>> | null
  defaultReasoningEffort: string | null
  inputModalities: string[] | null
  isDefault: boolean | null
  /** Each value is min(adapter/model limit, operator override, deployment ceiling). */
  mediaLimits: ModelMediaLimits | null
}

export type ModelMediaLimits = { imageBytes: number; videoBytes: number; audioBytes: number; sendableBytes: number; source: 'default' | 'adapter' | 'override' }
export type CatalogMediaLimits = {
  /** The most a model media file may be, whatever the model. */
  ceilingBytes: number
  /** The most any other file may be. */
  fileBytes: number
  maxFiles: number
  turnBytes: number
  /** What counts as model media: exactly what a tool can send to a model. */
  mediaTypes: string[]
}

export type ProviderModelCatalog = {
  providerId: string
  providerType: string
  availability: 'available' | 'unavailable'
  error: string | null
  models: ProviderModel[]
  media: CatalogMediaLimits | null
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

// Catalog identifiers and controls can become durable selection fields. Match
// the server's UTF-16 and NUL boundary without requiring newer String methods.
const validProviderText = (value: string, maximum: number): boolean =>
  value.length > 0 && value.length <= maximum && isServerTrimmed(value)
  && !value.includes('\0') && !/[\uD800-\uDFFF]/u.test(value)

const nullableString = (value: unknown, field: string, maximum = 500): string | null => {
  if (value === null) return null
  if (typeof value !== 'string' || !validProviderText(value, maximum)) throw new Error(`Provider model ${field} is invalid.`)
  return value
}

const nullableStringArray = (value: unknown, field: string): string[] | null => {
  if (value === null) return null
  if (!Array.isArray(value) || value.length > 100
      || value.some((item) => typeof item !== 'string' || !validProviderText(item, 100))
      || new Set(value).size !== value.length) {
    throw new Error(`Provider model ${field} is invalid.`)
  }
  return [...value]
}

const positiveInteger = (value: unknown): value is number => Number.isSafeInteger(value) && (value as number) > 0

function decodeCatalogMedia(value: unknown): CatalogMediaLimits | null {
  if (value === undefined || value === null) return null
  const media = value as Record<string, unknown>
  if (typeof value !== 'object' || !positiveInteger(media.ceilingBytes) || !positiveInteger(media.fileBytes) || !positiveInteger(media.maxFiles)
      || !positiveInteger(media.turnBytes) || !Array.isArray(media.mediaTypes) || !media.mediaTypes.every((type) => typeof type === 'string')) {
    throw new Error('Provider model catalog media limits are invalid.')
  }
  return { ceilingBytes: media.ceilingBytes, fileBytes: media.fileBytes, maxFiles: media.maxFiles, turnBytes: media.turnBytes,
    mediaTypes: media.mediaTypes as string[] }
}

function decodeModelMediaLimits(value: unknown): ModelMediaLimits | null {
  if (value === undefined || value === null) return null
  const limits = value as Record<string, unknown>
  if (typeof value !== 'object' || !positiveInteger(limits.imageBytes) || !positiveInteger(limits.videoBytes)
      || !positiveInteger(limits.audioBytes) || !positiveInteger(limits.sendableBytes) || limits.source !== 'default' && limits.source !== 'adapter' && limits.source !== 'override') {
    throw new Error('Provider model media limits are invalid.')
  }
  return { imageBytes: limits.imageBytes, videoBytes: limits.videoBytes, audioBytes: limits.audioBytes, sendableBytes: limits.sendableBytes, source: limits.source }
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
    if (typeof model.id !== 'string' || !validProviderText(model.id, 500) || ids.has(model.id)) {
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
    const rawAliases = model.reasoningEffortAliases
    let reasoningEffortAliases: Record<string, string> | null = null
    if (rawAliases !== undefined && rawAliases !== null) {
      if (typeof rawAliases !== 'object' || Array.isArray(rawAliases) || supportedReasoningEfforts === null) {
        throw new Error('Provider model reasoning aliases are invalid.')
      }
      const entries = Object.entries(rawAliases)
      if (entries.length > 100 || entries.some(([alias, canonical]) =>
        !validProviderText(alias, 100)
        || supportedReasoningEfforts?.includes(alias)
        || typeof canonical !== 'string' || !validProviderText(canonical, 100)
        || !supportedReasoningEfforts?.includes(canonical))) {
        throw new Error('Provider model reasoning aliases are invalid.')
      }
      reasoningEffortAliases = Object.fromEntries(entries)
    }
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
      reasoningEffortAliases,
      defaultReasoningEffort,
      inputModalities: nullableStringArray(model.inputModalities, 'input modalities'),
      isDefault: isDefault as boolean | null,
      mediaLimits: decodeModelMediaLimits(model.mediaLimits),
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
    media: decodeCatalogMedia(record.media),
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
  const currentEffort = canonicalReasoningEffort(currentModel, current?.reasoningEffort ?? null)
  const reasoningEffort = currentModel && current
    && (currentEffort === null || efforts?.includes(currentEffort))
    ? currentEffort
    : null
  return { providerId: catalog.providerId, model: model.id, reasoningEffort }
}

export function canonicalReasoningEffort(
  model: ProviderModel | null | undefined,
  effort: string | null,
): string | null {
  const aliases = model?.reasoningEffortAliases
  return effort !== null && aliases && Object.hasOwn(aliases, effort) ? aliases[effort]! : effort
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
    reasoningEffort: null,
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

/** Why the conversation header's selections cannot change now. Its MCP tools can, at any time (McpSelectionDialog). */
export const conversationSelectionLockedNote = 'The provider, model, thinking level and node are locked while work is queued or running.'
