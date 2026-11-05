import type { ProviderRuntime, ProviderStatus, RegistryProviderStatus } from './appTypes.ts'
import { hasServerText, isRecord, isServerTrimmed } from './jsonValues.ts'
// Mirrors the server's HarnessProviderLimits.MaxRequestTimeoutSeconds.
export const MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS = 900
export type ProviderRecord = {
  id: string
  name: string
  type: string
  /** Fixed by kind: `personal` is Codex or Claude Code, private to this account; everything else is a shared instance service. */
  scope: 'instance' | 'personal'
  baseUrl: string | null
  model: string
  requestTimeoutSeconds: number
  enabled: boolean
  displayOrder: number
  embeddingDimensions: number | null
  configuration: Record<string, ProviderConfigurationValue>
  isDefaultChat: boolean
  isDefaultCompaction: boolean
  isDefaultMemoryCurator: boolean
  isDefaultEmbedding: boolean
  isDefaultSpeechToText: boolean
  isDefaultTextToSpeech: boolean
  isDefaultImageGeneration: boolean
  isDefaultGoalLedger: boolean
  isDefaultSkillLearning: boolean
}

export type ProviderDraft = {
  name: string
  type: string
  model: string
  requestTimeoutSeconds: string
  configuration: Record<string, string | boolean>
  enabled: boolean
}

export type ProviderDraftErrors = Partial<Record<'name' | 'type' | 'model' | 'requestTimeoutSeconds', string>> & {
  configuration?: Record<string, string>
}

type ProviderConfigurationValue = string | number | boolean

type ProviderConfigurationFieldDescriptor = {
  key: string
  label: string
  kind: 'string' | 'httpUrl' | 'integer' | 'boolean'
  required: boolean
  helpText: string | null
  minimum: number | null
  maximum: number | null
  maximumLength: number | null
  projectionName: 'baseUrl' | 'embeddingDimensions' | null
}

export type ProviderPluginDescriptor = {
  type: string
  displayName: string
  capabilities: number
  capabilityNames: string[]
  supportedPurposes: ProviderPurpose[]
  configurationFields: ProviderConfigurationFieldDescriptor[]
}

type ProviderPurpose = 'chat' | 'goalLedger' | 'skillLearning' | 'compaction' | 'memoryCurator' | 'embedding'
  | 'speechToText' | 'textToSpeech' | 'imageGeneration'
type ProviderCapabilityName =
  | 'health'
  | 'authentication'
  | 'interactiveAuthentication'

function nullableInteger(value: unknown, field: string): number | null {
  if (value === null) return null
  if (!Number.isSafeInteger(value)) throw new Error(`Provider plugin ${field} is invalid.`)
  return value as number
}

function decodeConfigurationFields(value: unknown[]): ProviderConfigurationFieldDescriptor[] {
  if (value.length > 100) {
    throw new Error('Provider plugin configuration field limit was exceeded.')
  }
  const keys = new Set<string>()
  const projections = new Set<string>()
  return value.map((item): ProviderConfigurationFieldDescriptor => {
    if (!item || typeof item !== 'object') {
      throw new Error('Provider plugin configuration field is invalid.')
    }
    const field = item as Record<string, unknown>
    const key = requireBoundedString(field.key, 'configuration key', 100)
    const label = requireBoundedString(field.label, 'configuration label', 100)
    if (!/^[a-z][A-Za-z0-9]*$/.test(key) || keys.has(key)
        || !['string', 'httpUrl', 'integer', 'boolean'].includes(String(field.kind))
        || typeof field.required !== 'boolean'
        || (field.helpText !== null && typeof field.helpText !== 'string')
        || (typeof field.helpText === 'string'
          && (!hasServerText(field.helpText) || !isServerTrimmed(field.helpText)
            || field.helpText.length > 500))
        || !['baseUrl', 'embeddingDimensions', null].includes(field.projectionName as never)) {
      throw new Error('Provider plugin configuration field is invalid.')
    }
    const minimum = nullableInteger(field.minimum, 'configuration minimum')
    const maximum = nullableInteger(field.maximum, 'configuration maximum')
    const maximumLength = nullableInteger(field.maximumLength, 'configuration maximum length')
    const kind = field.kind as ProviderConfigurationFieldDescriptor['kind']
    const projectionName = field.projectionName as ProviderConfigurationFieldDescriptor['projectionName']
    if (minimum !== null && maximum !== null && minimum > maximum
        || maximumLength !== null && (maximumLength < 1 || maximumLength > 65536)
        || kind === 'httpUrl' && maximumLength !== null && maximumLength > 2000
        || (kind === 'string' || kind === 'httpUrl') && (minimum !== null || maximum !== null)
        || kind === 'integer' && maximumLength !== null
        || kind === 'boolean' && (minimum !== null || maximum !== null || maximumLength !== null)
        || projectionName === 'baseUrl' && kind !== 'httpUrl'
        || projectionName === 'embeddingDimensions' && kind !== 'integer') {
      throw new Error('Provider plugin configuration bounds are invalid.')
    }
    if (projectionName !== null && projections.has(projectionName)) {
      throw new Error('Provider plugin configuration projection is duplicated.')
    }
    keys.add(key)
    if (projectionName !== null) projections.add(projectionName)
    return {
      key,
      label,
      kind,
      required: field.required,
      helpText: field.helpText as string | null,
      minimum,
      maximum,
      maximumLength,
      projectionName,
    }
  })
}

export function decodeProviderPlugins(value: unknown): ProviderPluginDescriptor[] {
  if (!Array.isArray(value)) throw new Error('Provider plugin catalog returned an invalid response.')
  const plugins = value.map((item): ProviderPluginDescriptor => {
    if (!item || typeof item !== 'object') throw new Error('Provider plugin catalog returned an invalid descriptor.')
    const record = item as Record<string, unknown>
    if (!Number.isInteger(record.capabilities) || (record.capabilities as number) < 0
        || !Array.isArray(record.capabilityNames)
        || !Array.isArray(record.supportedPurposes)
        || !Array.isArray(record.configurationFields)) {
      throw new Error('Provider plugin catalog returned an invalid descriptor.')
    }
    return {
      type: requireBoundedString(record.type, 'plugin type', 100),
      displayName: requireBoundedString(record.displayName, 'plugin display name', 100),
      capabilities: record.capabilities as number,
      capabilityNames: uniqueBoundedStrings(record.capabilityNames, 'capability name'),
      supportedPurposes: decodePurposes(record.supportedPurposes),
      configurationFields: decodeConfigurationFields(record.configurationFields),
    }
  })
  if (new Set(plugins.map((plugin) => plugin.type)).size !== plugins.length) {
    throw new Error('Provider plugin catalog returned duplicate types.')
  }
  return plugins
}

export function providerSupports(
  plugin: ProviderPluginDescriptor | undefined,
  capability: ProviderCapabilityName,
): boolean {
  return plugin?.capabilityNames.includes(capability) ?? false
}

export function providerSupportsPurpose(
  plugin: ProviderPluginDescriptor | undefined,
  purpose: ProviderPurpose,
): boolean {
  return plugin?.supportedPurposes.includes(purpose) ?? false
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

/** Default-role selection routes: PUT `/api/providers/default-<role>/<id>` selects; DELETE
 * `/api/providers/default-<role>` clears roles that have no implicit fallback requirement. */
export type DefaultProviderRole = 'chat' | 'compaction' | 'embedding' | 'goal-ledger' | 'image-generation'
  | 'memory-curator' | 'skill-learning' | 'speech-to-text' | 'text-to-speech'

export function defaultProviderPath(role: DefaultProviderRole, providerId?: string): string {
  // The instance's Chat default; a person's own preference is a separate route (Account).
  const path = role === 'chat' ? '/api/admin/providers/default-chat' : `/api/providers/default-${role}`
  return providerId ? `${path}/${encodeURIComponent(providerId)}` : path
}

const requireString = (value: unknown, field: string) => {
  if (typeof value !== 'string' || value.length === 0) throw new Error(`Provider ${field} is invalid.`)
  return value
}

const requireBoundedString = (value: unknown, field: string, maximum: number) => {
  const text = requireString(value, field)
  if (!isServerTrimmed(text) || text.length > maximum) throw new Error(`Provider ${field} is invalid.`)
  return text
}

const requireHttpBaseUrl = (value: unknown, maximumLength = 2000) => {
  const text = requireBoundedString(value, 'base URL', 2000)
  try {
    const url = new URL(text)
    if ((url.protocol !== 'http:' && url.protocol !== 'https:') || url.username || url.password
        || url.search || url.hash || url.href.length > maximumLength) throw new Error()
  } catch {
    throw new Error('Provider base URL is invalid.')
  }
  return text
}

function decodeProviderConfiguration(
  value: unknown,
  plugin: ProviderPluginDescriptor,
): Record<string, ProviderConfigurationValue> {
  if (!isRecord(value)) throw new Error('Provider configuration is invalid.')
  const fields = new Map(plugin.configurationFields.map((field) => [field.key, field]))
  if (Object.keys(value).some((key) => !fields.has(key))) {
    throw new Error('Provider configuration contains an unsupported field.')
  }
  const result: Record<string, ProviderConfigurationValue> = {}
  for (const field of plugin.configurationFields) {
    const raw = value[field.key]
    if (raw === undefined || raw === null) {
      if (field.required) throw new Error(`Provider configuration ${field.label} is required.`)
      continue
    }
    if (field.kind === 'httpUrl') {
      result[field.key] = requireHttpBaseUrl(raw, field.maximumLength ?? 2000)
    }
    else if (field.kind === 'string') {
      const text = requireBoundedString(raw, field.label, field.maximumLength ?? 4096)
      result[field.key] = text
    } else if (field.kind === 'integer') {
      if (!Number.isSafeInteger(raw)
          || (field.minimum !== null && (raw as number) < field.minimum)
          || (field.maximum !== null && (raw as number) > field.maximum)) {
        throw new Error(`Provider configuration ${field.label} is invalid.`)
      }
      result[field.key] = raw as number
    } else {
      if (typeof raw !== 'boolean') throw new Error(`Provider configuration ${field.label} is invalid.`)
      result[field.key] = raw
    }
  }
  return result
}


export const isNativeProviderKind = (type: string): boolean => type === 'codex' || type === 'claude-code'

/**
 * GET /api/providers: what this account may consume. A shared service comes without endpoint or configuration, so the
 * record carries empty ones; only the caller's own native rows have configuration, limited to their plugin's fields.
 */
export function decodeVisibleProviders(value: unknown, plugins: ProviderPluginDescriptor[]): ProviderRecord[] {
  if (!Array.isArray(value)) throw new Error('Provider registry returned an invalid response.')
  const providers = value.map((item): ProviderRecord => {
    if (!item || typeof item !== 'object') throw new Error('Provider registry returned an invalid record.')
    const record = item as Record<string, unknown>
    const type = requireString(record.type, 'type')
    const plugin = plugins.find((candidate) => candidate.type === type)
    if (!plugin) throw new Error('Provider registry returned an unsupported type.')
    if (record.scope !== 'instance' && record.scope !== 'personal') throw new Error('Provider scope is invalid.')
    const flags = ['enabled', 'isDefaultChat', 'isDefaultCompaction', 'isDefaultMemoryCurator', 'isDefaultEmbedding', 'isDefaultSpeechToText',
      'isDefaultTextToSpeech', 'isDefaultImageGeneration', 'isDefaultGoalLedger', 'isDefaultSkillLearning'] as const
    if (flags.some((flag) => typeof record[flag] !== 'boolean')) throw new Error('Provider state is invalid.')
    if (!Number.isInteger(record.requestTimeoutSeconds) || (record.requestTimeoutSeconds as number) < 1
        || (record.requestTimeoutSeconds as number) > MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS) throw new Error('Provider timeout is invalid.')
    if (!Number.isInteger(record.displayOrder) || (record.displayOrder as number) < 0) throw new Error('Provider order is invalid.')
    return {
      id: requireString(record.id, 'id'),
      name: requireBoundedString(record.name, 'name', 100),
      type,
      scope: record.scope,
      baseUrl: null,
      model: requireBoundedString(record.model, 'model', 500),
      requestTimeoutSeconds: record.requestTimeoutSeconds as number,
      enabled: record.enabled as boolean,
      displayOrder: record.displayOrder as number,
      embeddingDimensions: (record.embeddingDimensions ?? null) as number | null,
      configuration: record.scope === 'personal' && record.configuration ? decodeProviderConfiguration(record.configuration, plugin) : {},
      isDefaultChat: record.isDefaultChat as boolean,
      isDefaultCompaction: record.isDefaultCompaction as boolean,
      isDefaultMemoryCurator: record.isDefaultMemoryCurator as boolean,
      isDefaultEmbedding: record.isDefaultEmbedding as boolean,
      isDefaultSpeechToText: record.isDefaultSpeechToText as boolean,
      isDefaultTextToSpeech: record.isDefaultTextToSpeech as boolean,
      isDefaultImageGeneration: record.isDefaultImageGeneration as boolean,
      isDefaultGoalLedger: record.isDefaultGoalLedger as boolean,
      isDefaultSkillLearning: record.isDefaultSkillLearning as boolean,
    }
  })
  if (new Set(providers.map((provider) => provider.id)).size !== providers.length) throw new Error('Provider registry returned duplicate IDs.')
  return providers
}

/** GET /api/admin/providers: the shared catalog with full detail, for Settings. */
export function decodeSharedProviderCatalog(
  value: unknown,
  plugins: ProviderPluginDescriptor[],
): { providers: ProviderRecord[]; unavailableDefaultRoles: string[] } {
  if (!value || typeof value !== 'object') throw new Error('Provider registry returned an invalid response.')
  const record = value as Record<string, unknown>
  const roles = record.unavailableDefaultRoles
  if (!Array.isArray(roles) || !roles.every((role) => typeof role === 'string')) throw new Error('Provider registry returned an invalid response.')
  return { providers: decodeProviders(record.providers, plugins), unavailableDefaultRoles: roles as string[] }
}

export function decodeProviders(
  value: unknown,
  plugins: ProviderPluginDescriptor[],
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
        || (requestTimeoutSeconds as number) > MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS) {
      throw new Error('Provider timeout is invalid.')
    }
    if (!Number.isInteger(displayOrder) || (displayOrder as number) < 0) {
      throw new Error('Provider order is invalid.')
    }
    const embeddingDimensions = record.embeddingDimensions ?? null
    const configuration = decodeProviderConfiguration(record.configuration, plugin)
    const isDefaultMemoryCurator = record.isDefaultMemoryCurator
    const isDefaultEmbedding = record.isDefaultEmbedding ?? false
    const isDefaultSpeechToText = record.isDefaultSpeechToText ?? false
    const isDefaultTextToSpeech = record.isDefaultTextToSpeech ?? false
    const isDefaultImageGeneration = record.isDefaultImageGeneration ?? false
    const isDefaultGoalLedger = record.isDefaultGoalLedger ?? false
    const isDefaultSkillLearning = record.isDefaultSkillLearning ?? false
    if (embeddingDimensions !== null && (!Number.isInteger(embeddingDimensions)
        || (embeddingDimensions as number) < 1 || (embeddingDimensions as number) > 4096)) {
      throw new Error('Provider embedding dimensions are invalid.')
    }
    const baseUrlField = plugin.configurationFields.find((field) => field.projectionName === 'baseUrl')
    const dimensionsField = plugin.configurationFields.find(
      (field) => field.projectionName === 'embeddingDimensions',
    )
    const configuredBaseUrl = baseUrlField ? configuration[baseUrlField.key] ?? null : null
    const configuredDimensions = dimensionsField ? configuration[dimensionsField.key] ?? null : null
    if ((configuredBaseUrl ?? null) !== (record.baseUrl ?? null)) {
      throw new Error('Provider base URL is invalid.')
    }
    if ((configuredDimensions ?? null) !== embeddingDimensions) {
      throw new Error('Provider embedding dimensions are invalid.')
    }
    if (typeof record.enabled !== 'boolean' || typeof record.isDefaultChat !== 'boolean'
        || typeof record.isDefaultCompaction !== 'boolean' || typeof isDefaultMemoryCurator !== 'boolean'
        || typeof isDefaultEmbedding !== 'boolean'
        || typeof isDefaultSpeechToText !== 'boolean'
        || typeof isDefaultTextToSpeech !== 'boolean'
        || typeof isDefaultImageGeneration !== 'boolean'
        || typeof isDefaultGoalLedger !== 'boolean'
        || typeof isDefaultSkillLearning !== 'boolean') {
      throw new Error('Provider state is invalid.')
    }
    return {
      id: requireString(record.id, 'id'),
      name: requireBoundedString(record.name, 'name', 100),
      type,
      scope: 'instance',
      baseUrl: record.baseUrl === null ? null : requireHttpBaseUrl(record.baseUrl),
      model: requireBoundedString(record.model, 'model', 500),
      requestTimeoutSeconds: requestTimeoutSeconds as number,
      enabled: record.enabled,
      displayOrder: displayOrder as number,
      embeddingDimensions: embeddingDimensions as number | null,
      configuration,
      isDefaultChat: record.isDefaultChat,
      isDefaultCompaction: record.isDefaultCompaction,
      isDefaultMemoryCurator,
      isDefaultEmbedding,
      isDefaultSpeechToText,
      isDefaultTextToSpeech,
      isDefaultImageGeneration,
      isDefaultGoalLedger,
      isDefaultSkillLearning,
    }
  })
  if (new Set(providers.map((provider) => provider.id)).size !== providers.length) {
    throw new Error('Provider registry returned duplicate IDs.')
  }
  return providers.sort((left, right) => left.displayOrder - right.displayOrder || left.id.localeCompare(right.id))
}

export function providerDraft(
  provider: ProviderRecord | undefined,
  plugins: ProviderPluginDescriptor[],
): ProviderDraft {
  return provider ? {
    name: provider.name,
    type: provider.type,
    model: providerModelValue(provider.type, provider.model),
    requestTimeoutSeconds: String(provider.requestTimeoutSeconds),
    configuration: Object.fromEntries(Object.entries(provider.configuration)
      .map(([key, value]) => [key, typeof value === 'boolean' ? value : String(value)])),
    enabled: provider.enabled,
  } : {
    name: '',
    type: plugins[0]?.type ?? '',
    model: providerModelValue(plugins[0]?.type ?? '', ''),
    requestTimeoutSeconds: '120',
    configuration: Object.fromEntries((plugins[0]?.configurationFields ?? [])
      .filter((field) => field.kind === 'boolean')
      .map((field) => [field.key, false])),
    enabled: true,
  }
}

export function providerModelValue(type: string, model: string): string {
  return type === 'automatic1111' ? 'last-generation' : model.trim()
}

export function validateProviderDraft(
  draft: ProviderDraft,
  plugins: ProviderPluginDescriptor[],
): ProviderDraftErrors {
  const errors: ProviderDraftErrors = {}
  const name = draft.name.trim()
  if (name.length < 1 || name.length > 100) errors.name = 'Enter 1–100 characters.'
  const plugin = plugins.find((item) => item.type === draft.type)
  if (!plugin) errors.type = 'Choose an available provider plugin.'
  const model = providerModelValue(draft.type, draft.model)
  if (model.length < 1 || model.length > 500) errors.model = 'Enter 1–500 characters.'
  const timeout = Number(draft.requestTimeoutSeconds)
  if (!Number.isInteger(timeout) || timeout < 1 || timeout > MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS) {
    errors.requestTimeoutSeconds = `Enter a whole number from 1 to ${MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS}.`
  }
  if (plugin) {
    const configurationErrors: Record<string, string> = {}
    for (const field of plugin.configurationFields) {
      const value = draft.configuration[field.key]
      if (field.kind === 'boolean') {
        if (value === undefined && field.required) {
          configurationErrors[field.key] = `${field.label} is required.`
        } else if (value !== undefined && typeof value !== 'boolean') {
          configurationErrors[field.key] = 'Choose an enabled or disabled value.'
        }
        continue
      }
      const text = typeof value === 'string' ? value.trim() : ''
      if (!text) {
        if (field.required) configurationErrors[field.key] = `${field.label} is required.`
        continue
      }
      if (field.kind === 'integer') {
        const number = Number(text)
        if (!Number.isSafeInteger(number)
            || field.minimum !== null && number < field.minimum
            || field.maximum !== null && number > field.maximum) {
          configurationErrors[field.key] = `Enter a whole number${field.minimum === null ? '' : ` of at least ${field.minimum}`}${field.maximum === null ? '' : ` and at most ${field.maximum}`}.`
        }
      } else if (field.kind === 'httpUrl') {
        try {
          if (text.length > 2000) throw new Error()
          const url = new URL(text)
          if ((url.protocol !== 'http:' && url.protocol !== 'https:') || url.username || url.password
              || url.search || url.hash
              || url.href.length > (field.maximumLength ?? 2000)) throw new Error()
        } catch {
          configurationErrors[field.key] = 'Enter an absolute HTTP(S) URL without credentials, query, or fragment.'
        }
      } else if (text.length > (field.maximumLength ?? 4096)) {
        configurationErrors[field.key] = `Enter at most ${field.maximumLength ?? 4096} characters.`
      }
    }
    if (Object.keys(configurationErrors).length > 0) errors.configuration = configurationErrors
  }
  return errors
}

export function providerRequest(
  draft: ProviderDraft,
  displayOrder: number,
  plugins: ProviderPluginDescriptor[],
) {
  const plugin = plugins.find((item) => item.type === draft.type)
  const request: Record<string, unknown> = {
    name: draft.name.trim(),
    type: draft.type,
    model: providerModelValue(draft.type, draft.model),
    requestTimeoutSeconds: Number(draft.requestTimeoutSeconds),
    enabled: draft.enabled,
    displayOrder,
  }
  const configuration: Record<string, ProviderConfigurationValue> = {}
  for (const field of plugin?.configurationFields ?? []) {
    const value = draft.configuration[field.key]
    if (field.kind === 'boolean') {
      if (typeof value === 'boolean') configuration[field.key] = value
      continue
    }
    const text = typeof value === 'string' ? value.trim() : ''
    if (!text) continue
    configuration[field.key] = field.kind === 'integer' ? Number(text) : text
  }
  request.configuration = configuration
  return request
}

function uniqueBoundedStrings(value: unknown[], label: string): string[] {
  const strings = value.map((item) => requireBoundedString(item, label, 100))
  if (new Set(strings).size !== strings.length) {
    throw new Error(`Provider plugin catalog returned duplicate ${label}s.`)
  }
  return strings
}

function decodePurposes(value: unknown[]): ProviderPurpose[] {
  const allowed = new Set<ProviderPurpose>([
    'chat', 'goalLedger', 'skillLearning', 'compaction', 'memoryCurator', 'embedding', 'speechToText', 'textToSpeech',
    'imageGeneration',
  ])
  const purposes = uniqueBoundedStrings(value, 'supported purpose')
  if (purposes.some((purpose) => !allowed.has(purpose as ProviderPurpose))) {
    throw new Error('Provider plugin catalog returned an invalid supported purpose.')
  }
  return purposes as ProviderPurpose[]
}

export function reorderedProviderIds(providers: ProviderRecord[], providerId: string, direction: -1 | 1): string[] | null {
  const ids = providers.map((provider) => provider.id)
  const index = ids.indexOf(providerId)
  const destination = index + direction
  if (index < 0 || destination < 0 || destination >= ids.length) return null
  const selected = ids[index]
  const adjacent = ids[destination]
  if (selected === undefined || adjacent === undefined) return null
  ids[index] = adjacent
  ids[destination] = selected
  return ids
}

const contextStatuses = new Set(['available', 'unavailable', 'inconsistent'])
const compatibilityStatuses = new Set(['compatible', 'incompatible', 'unavailable'])
// A native provider's status read is passive: what the last check learned, never a live probe.
const healthStatuses = new Set(['reachable', 'unavailable', 'unknown', 'signed_in', 'sign_in_required'])
const positiveInteger = (value: unknown): value is number => typeof value === 'number' && Number.isSafeInteger(value) && value > 0

const runtimeStatuses = new Set(['available', 'unsupported', 'unavailable', 'invalid'])
const runtimeTextFields = ['serverVersion', 'backend', 'instanceId', 'backgroundDeferral'] as const
const runtimeCountFields = ['lanes', 'requestsInFlight', 'requestsRunning', 'requestsWaiting',
  'kvFreeTokensEstimate', 'prefixCacheEntries', 'prefixCacheCapacity', 'prefixCacheTokens'] as const
const nullableCount = (value: unknown): value is number | null =>
  value === null || (typeof value === 'number' && Number.isSafeInteger(value) && value >= 0)
const nullableTimestamp = (value: unknown): value is string | null =>
  value === null || (typeof value === 'string' && !Number.isNaN(Date.parse(value)))

/** The optional `providerRuntime` object; absent (older server) and null both mean none. */
function decodeProviderRuntime(value: unknown): ProviderRuntime | null {
  if (value === undefined || value === null) return null
  if (!isRecord(value) || !runtimeStatuses.has(value.status as string)
      || typeof value.observedAt !== 'string' || Number.isNaN(Date.parse(value.observedAt))
      || !nullableTimestamp(value.startedAt ?? null)
      || !runtimeTextFields.every((key) => (value[key] ?? null) === null || typeof value[key] === 'string')
      || !runtimeCountFields.every((key) => nullableCount(value[key] ?? null))
      || !((value.heldForMemory ?? null) === null || typeof value.heldForMemory === 'boolean')
      || !((value.kvUsageRatio ?? null) === null
        || (typeof value.kvUsageRatio === 'number' && Number.isFinite(value.kvUsageRatio) && value.kvUsageRatio >= 0)))
    throw new Error('Provider status returned an invalid runtime view.')
  const text = (key: typeof runtimeTextFields[number]) => (value[key] ?? null) as string | null
  const count = (key: typeof runtimeCountFields[number]) => (value[key] ?? null) as number | null
  return {
    status: value.status as ProviderRuntime['status'], observedAt: value.observedAt,
    serverVersion: text('serverVersion'), backend: text('backend'), instanceId: text('instanceId'),
    startedAt: (value.startedAt ?? null) as string | null,
    lanes: count('lanes'), requestsInFlight: count('requestsInFlight'), requestsRunning: count('requestsRunning'),
    requestsWaiting: count('requestsWaiting'), heldForMemory: (value.heldForMemory ?? null) as boolean | null,
    kvUsageRatio: (value.kvUsageRatio ?? null) as number | null, kvFreeTokensEstimate: count('kvFreeTokensEstimate'),
    prefixCacheEntries: count('prefixCacheEntries'), prefixCacheCapacity: count('prefixCacheCapacity'),
    prefixCacheTokens: count('prefixCacheTokens'), backgroundDeferral: text('backgroundDeferral'),
  }
}

/** Default chat provider summary (GET /api/provider/status): plugin type, model,
 * health and the validated context metadata (or "unavailable" when absent). */
export function decodeProviderStatus(value: unknown): ProviderStatus {
  if (!isRecord(value) || typeof value.provider !== 'string' || !value.provider || typeof value.model !== 'string'
      || !healthStatuses.has(value.status as string)
      || !(value.contextMaximum === null || positiveInteger(value.contextMaximum))
      || typeof value.contextCapabilityStatus !== 'string' || !(value.contextCapabilityStatus === 'unavailable'
        || contextStatuses.has(value.contextCapabilityStatus))
      || (value.contextCapabilityStatus === 'available') !== (value.contextMaximum !== null)
      || typeof value.compatibilityStatus !== 'string' || !compatibilityStatuses.has(value.compatibilityStatus)
      || !positiveInteger(value.reservedCompletionTokens)
      || typeof value.exactPromptCountingStatus !== 'string' || !value.exactPromptCountingStatus)
    throw new Error('Provider status returned an invalid response.')
  return {
    provider: value.provider, model: value.model, status: value.status as ProviderStatus['status'],
    contextMaximum: value.contextMaximum, contextCapabilityStatus: value.contextCapabilityStatus,
    compatibilityStatus: value.compatibilityStatus, reservedCompletionTokens: value.reservedCompletionTokens,
    exactPromptCountingStatus: value.exactPromptCountingStatus,
    providerRuntime: decodeProviderRuntime(value.providerRuntime),
  }
}

/** One registered provider's health (GET /api/providers/{id}/status); the
 * response must name the provider that was asked about. */
export function decodeRegistryProviderStatus(value: unknown, providerId: string): RegistryProviderStatus {
  if (!isRecord(value) || value.providerId !== providerId || !healthStatuses.has(value.status as string))
    throw new Error('Provider status returned an invalid response.')
  const metadata = value.metadata
  if (metadata === null) return { providerId, status: value.status as RegistryProviderStatus['status'], metadata: null }
  const capability = isRecord(metadata) ? metadata.capability : null
  const compatibility = isRecord(metadata) ? metadata.compatibility : null
  if (!isRecord(capability) || !contextStatuses.has(capability.status as string)
      || !(capability.contextMaximum === null || positiveInteger(capability.contextMaximum))
      || (capability.status === 'available') !== (capability.contextMaximum !== null)
      || !isRecord(compatibility) || !compatibilityStatuses.has(compatibility.status as string)
      || !(compatibility.detail === null || typeof compatibility.detail === 'string'))
    throw new Error('Provider status returned invalid context metadata.')
  return {
    providerId, status: value.status as RegistryProviderStatus['status'],
    metadata: {
      capability: { status: capability.status as string, contextMaximum: capability.contextMaximum },
      compatibility: { status: compatibility.status as string, detail: compatibility.detail },
    },
  }
}
