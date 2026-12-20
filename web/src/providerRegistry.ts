import type { ProviderRuntime, ProviderStatus, RegistryProviderStatus } from './appTypes.ts'
import {
  credentialHeaderMap, credentialHeadersError, emptyCredentialHeaders, MAX_CREDENTIAL_TOKEN, TRANSPORT_HEADERS, VISIBLE_ASCII,
  type CredentialAction, type CredentialHeaderDraft,
} from './httpCredential.ts'
import { hasServerText, isOneOf, isRecord, isServerTrimmed } from './jsonValues.ts'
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
  /** What this provider may be used for, on types that serve both conversations and embeddings; null for any other type. */
  useFor: ProviderUseFor | null
  isDefaultChat: boolean
  isDefaultCompaction: boolean
  isDefaultMemoryCurator: boolean
  isDefaultEmbedding: boolean
  isDefaultSpeechToText: boolean
  isDefaultTextToSpeech: boolean
  isDefaultImageGeneration: boolean
  isDefaultMusicGeneration: boolean
  isDefaultSoundEffectGeneration: boolean
  isDefaultReranking: boolean
  /** The instance's Feedback curation provider (an Administrator's shared view only). */
  isDefaultFeedbackCuration: boolean
  /** Whether its address is outside the local network (the server's FeedbackCurationProvider.LeavesNetwork); shared view only. */
  leavesNetwork: boolean
  isDefaultGoalLedger: boolean
  isDefaultSkillLearning: boolean
  /** The shared catalog's credential view; null in the consumer view (GET /api/providers), which does not report it. */
  credential: ProviderCredential | null
}

const providerCredentialKinds = ['none', 'basic', 'bearer', 'headers'] as const
export type ProviderCredentialKind = typeof providerCredentialKinds[number]
/** A shared HTTP provider's write-only credential: whether one is stored, its kind and, for basic, the username (null
 * when the server cannot decrypt the stored credential). Passwords, tokens and header names or values are never returned. */
export type ProviderCredential = { configured: boolean; kind: ProviderCredentialKind; username: string | null }

/** The Authentication section of the form. Secrets are write-only: the draft never holds a saved value. */
export type ProviderCredentialDraft = {
  /** The selected method; `none` with a stored credential removes it. */
  kind: ProviderCredentialKind
  /** Only meaningful while a credential of `kind` is stored. */
  action: CredentialAction
  username: string
  password: string
  token: string
  headers: CredentialHeaderDraft[]
}

export type ProviderDraft = {
  name: string
  type: string
  model: string
  requestTimeoutSeconds: string
  configuration: Record<string, string | boolean>
  enabled: boolean
  credential: ProviderCredentialDraft
}

export type ProviderDraftErrors = Partial<Record<'name' | 'type' | 'model' | 'requestTimeoutSeconds' | 'credential', string>> & {
  configuration?: Record<string, string>
}

// Provider credential bounds (the server's provider credential validation).
export const MAX_PROVIDER_USERNAME = 256
export const MAX_PROVIDER_PASSWORD = 4_096
/** C0 and C1 control characters. */
const CONTROL_CHARACTER = /[\u0000-\u001f\u007f-\u009f]/
const validUsername = (value: string) => value.length >= 1 && value.length <= MAX_PROVIDER_USERNAME
  && !CONTROL_CHARACTER.test(value) && !value.includes(':') && value === value.trim()
const transportHeaders = new Set(TRANSPORT_HEADERS)

type ProviderConfigurationValue = string | number | boolean

type ProviderConfigurationOption = { value: string; label: string }

export type ProviderConfigurationFieldDescriptor = {
  key: string
  label: string
  kind: 'string' | 'httpUrl' | 'integer' | 'boolean' | 'choice'
  required: boolean
  helpText: string | null
  minimum: number | null
  maximum: number | null
  maximumLength: number | null
  projectionName: 'baseUrl' | 'embeddingDimensions' | 'useFor' | null
  /** The allowed values of a `choice` field, in display order; null for every other kind. */
  options: ProviderConfigurationOption[] | null
}

const providerUseForValues = ['conversations', 'embeddings', 'both', 'reranking'] as const
/** The choices every type with the setting offers; a type that reranks (llama.cpp) adds the exclusive 'reranking'. */
const baseUseForValues = ['conversations', 'embeddings', 'both'] as const
/** A provider's Use for setting (the server's ProviderUsage). */
export type ProviderUseFor = typeof providerUseForValues[number]
/** The conversation family: chat and the background work that runs on a chat model. */
const conversationPurposes: readonly ProviderPurpose[] = ['chat', 'compaction', 'memoryCurator', 'goalLedger', 'skillLearning', 'feedbackCuration']

export type ProviderPluginDescriptor = {
  type: string
  displayName: string
  capabilities: number
  capabilityNames: string[]
  supportedPurposes: ProviderPurpose[]
  configurationFields: ProviderConfigurationFieldDescriptor[]
}

type ProviderPurpose = 'chat' | 'goalLedger' | 'skillLearning' | 'compaction' | 'memoryCurator' | 'embedding'
  | 'speechToText' | 'textToSpeech' | 'imageGeneration' | 'musicGeneration' | 'soundEffectGeneration' | 'reranking'
  | 'feedbackCuration'
type ProviderCapabilityName =
  | 'health'
  | 'authentication'
  | 'interactiveAuthentication'
  | 'modelCatalog'

function nullableInteger(value: unknown, field: string): number | null {
  if (value === null) return null
  if (!Number.isSafeInteger(value)) throw new Error(`Provider plugin ${field} is invalid.`)
  return value as number
}

function decodeConfigurationOptions(value: unknown, kind: unknown): ProviderConfigurationOption[] | null {
  if (kind !== 'choice') {
    if (value !== null && value !== undefined) throw new Error('Provider plugin configuration field is invalid.')
    return null
  }
  if (!Array.isArray(value) || value.length === 0 || value.length > 20) throw new Error('Provider plugin configuration choices are invalid.')
  const options = value.map((item): ProviderConfigurationOption => {
    if (!isRecord(item) || typeof item.value !== 'string' || !/^[a-z][A-Za-z0-9]{0,99}$/.test(item.value)) {
      throw new Error('Provider plugin configuration choices are invalid.')
    }
    return { value: item.value, label: requireBoundedString(item.label, 'configuration choice label', 100) }
  })
  if (new Set(options.map((option) => option.value)).size !== options.length) {
    throw new Error('Provider plugin configuration choices are invalid.')
  }
  return options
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
        || !['string', 'httpUrl', 'integer', 'boolean', 'choice'].includes(String(field.kind))
        || typeof field.required !== 'boolean'
        || (field.helpText !== null && typeof field.helpText !== 'string')
        || (typeof field.helpText === 'string'
          && (!hasServerText(field.helpText) || !isServerTrimmed(field.helpText)
            || field.helpText.length > 500))
        || !['baseUrl', 'embeddingDimensions', 'useFor', null].includes(field.projectionName as never)) {
      throw new Error('Provider plugin configuration field is invalid.')
    }
    const minimum = nullableInteger(field.minimum, 'configuration minimum')
    const maximum = nullableInteger(field.maximum, 'configuration maximum')
    const maximumLength = nullableInteger(field.maximumLength, 'configuration maximum length')
    const kind = field.kind as ProviderConfigurationFieldDescriptor['kind']
    const projectionName = field.projectionName as ProviderConfigurationFieldDescriptor['projectionName']
    const options = decodeConfigurationOptions(field.options, kind)
    if (minimum !== null && maximum !== null && minimum > maximum
        || maximumLength !== null && (maximumLength < 1 || maximumLength > 65536)
        || kind === 'httpUrl' && maximumLength !== null && maximumLength > 2000
        || (kind === 'string' || kind === 'httpUrl') && (minimum !== null || maximum !== null)
        || kind === 'integer' && maximumLength !== null
        || (kind === 'boolean' || kind === 'choice') && (minimum !== null || maximum !== null || maximumLength !== null)
        || projectionName === 'baseUrl' && kind !== 'httpUrl'
        || projectionName === 'embeddingDimensions' && kind !== 'integer'
        || projectionName === 'useFor' && (kind !== 'choice' || options === null
          || !baseUseForValues.every((value) => options.some((option) => option.value === value))
          || !options.every((option) => isOneOf(providerUseForValues, option.value)))) {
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
      options,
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
    const plugin: ProviderPluginDescriptor = {
      type: requireBoundedString(record.type, 'plugin type', 100),
      displayName: requireBoundedString(record.displayName, 'plugin display name', 100),
      capabilities: record.capabilities as number,
      capabilityNames: uniqueBoundedStrings(record.capabilityNames, 'capability name'),
      supportedPurposes: decodePurposes(record.supportedPurposes),
      configurationFields: decodeConfigurationFields(record.configurationFields),
    }
    // Use for offers Reranking exactly where the type reranks, as the server's descriptor validation requires.
    const options = useForField(plugin)?.options
    if (options && options.some((option) => option.value === 'reranking') !== plugin.supportedPurposes.includes('reranking')) {
      throw new Error('Provider plugin configuration bounds are invalid.')
    }
    return plugin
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

/**
 * Whether a provider serves a purpose, as the server's ProviderPluginDescriptor.Supports(purpose, useFor) decides: its
 * type must support the purpose and its Use for setting must include the purpose's family. Reranking is exclusive: it
 * serves reranking alone, and no other setting includes it. Pass the provider's `useFor`; null (a type without the
 * setting, or no provider yet) imposes nothing.
 */
export function providerSupportsPurpose(
  plugin: ProviderPluginDescriptor | undefined,
  purpose: ProviderPurpose,
  useFor: ProviderUseFor | null,
): boolean {
  if (!(plugin?.supportedPurposes.includes(purpose) ?? false)) return false
  if (useFor === 'reranking') return purpose === 'reranking'
  if (useFor !== null && purpose === 'reranking') return false
  if (useFor === 'conversations') return purpose !== 'embedding'
  if (useFor === 'embeddings') return !conversationPurposes.includes(purpose)
  return true
}

/** A visible provider can be offered to Chat, scheduled jobs and channel bindings on the same terms. */
export function isEnabledChatProvider(provider: ProviderRecord, plugins: readonly ProviderPluginDescriptor[]): boolean {
  return provider.enabled && providerSupportsPurpose(plugins.find(plugin => plugin.type === provider.type), 'chat', provider.useFor)
}

/**
 * Whether a provider takes chat prompts (the server's ProviderUsage.ServesConversations): one for Embeddings or Reranking
 * only runs no chat template, so its prompt-template compatibility and prompt metrics mean nothing and are not probed.
 * Null (a type without the setting) imposes nothing.
 */
export const providerServesConversations = (useFor: ProviderUseFor | null): boolean =>
  useFor === null || useFor === 'conversations' || useFor === 'both'

const useForField = (plugin: ProviderPluginDescriptor | undefined) =>
  plugin?.configurationFields.find((field) => field.projectionName === 'useFor')

/** A record's `useFor`: one of its type's Use for choices where the type offers the setting, null otherwise. */
function decodeUseFor(value: unknown, plugin: ProviderPluginDescriptor): ProviderUseFor | null {
  const field = useForField(plugin)
  if (!field) {
    if (value !== null && value !== undefined) throw new Error('Provider Use for setting is invalid.')
    return null
  }
  if (!isOneOf(providerUseForValues, value) || !field.options?.some((option) => option.value === value)) {
    throw new Error('Provider Use for setting is invalid.')
  }
  return value
}

/** A new draft's configuration for a plugin: switches off, and each choice on its first option. */
export function initialProviderConfiguration(plugin: ProviderPluginDescriptor | undefined): Record<string, string | boolean> {
  return Object.fromEntries((plugin?.configurationFields ?? []).flatMap((field): [string, string | boolean][] => {
    const first = field.kind === 'choice' ? field.options?.[0] : undefined
    return field.kind === 'boolean' ? [[field.key, false]] : first ? [[field.key, first.value]] : []
  }))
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
  | 'memory-curator' | 'skill-learning' | 'speech-to-text' | 'text-to-speech' | 'music-generation' | 'sound-effect-generation'
  | 'reranking' | 'feedback-curation'

export function defaultProviderPath(role: DefaultProviderRole, providerId?: string): string {
  // The instance's Chat default; a person's own preference is a separate route (Account).
  const path = role === 'chat' ? '/api/admin/providers/default-chat' : `/api/providers/default-${role}`
  return providerId ? `${path}/${encodeURIComponent(providerId)}` : path
}

type ProviderDefaultFlag = {
  [Key in keyof ProviderRecord]: ProviderRecord[Key] extends boolean ? Key extends `isDefault${string}` ? Key : never : never
}[keyof ProviderRecord]

/** One instance default role: where it is set, what it is called and what an unset role means. */
export type ProviderDefaultRoleDefinition = {
  role: DefaultProviderRole
  purpose: ProviderPurpose
  flag: ProviderDefaultFlag
  /** The function, as the roles overview names it. */
  label: string
  /** The badge on a provider that holds the role; the same words in the rail and on the provider's page. */
  badge: string
  /** What the role does without an explicit provider. */
  unset: string
  /** A missing explicit assignment that still delegates to another role. */
  fallbackLabel?: string
  /** False when the server offers no route to clear the role (embedding): it can only move to another provider. */
  clearable: boolean
}

/** The instance default roles in display order (docs/providers.md "Provider defaults"). */
export const providerDefaultRoles: readonly ProviderDefaultRoleDefinition[] = [
  { role: 'chat', purpose: 'chat', flag: 'isDefaultChat', label: 'New conversations', badge: 'Chat default', clearable: true,
    unset: 'No shared default: each account needs its own Chat preference.' },
  { role: 'compaction', purpose: 'compaction', flag: 'isDefaultCompaction', label: 'Compaction and summaries', badge: 'Compaction default', clearable: true,
    fallbackLabel: 'Use shared chat default', unset: 'Follows the shared chat default.' },
  { role: 'memory-curator', purpose: 'memoryCurator', flag: 'isDefaultMemoryCurator', label: 'Memory curation', badge: 'Memory curator default', clearable: true,
    fallbackLabel: 'Use compaction default', unset: 'Follows compaction, then the shared chat default.' },
  { role: 'goal-ledger', purpose: 'goalLedger', flag: 'isDefaultGoalLedger', label: 'Goal observation', badge: 'Goal ledger', clearable: true,
    unset: 'Off: goals are not observed.' },
  { role: 'skill-learning', purpose: 'skillLearning', flag: 'isDefaultSkillLearning', label: 'Skill learning', badge: 'Skill learning', clearable: true,
    unset: 'Off: no skills are learned.' },
  { role: 'feedback-curation', purpose: 'feedbackCuration', flag: 'isDefaultFeedbackCuration', label: 'Feedback curation', badge: 'Feedback curation', clearable: true,
    unset: 'Off: feedback is not curated.' },
  { role: 'embedding', purpose: 'embedding', flag: 'isDefaultEmbedding', label: 'Embeddings (memory search)', badge: 'Embedding default', clearable: false,
    unset: 'Off: memory search has no vectors.' },
  { role: 'reranking', purpose: 'reranking', flag: 'isDefaultReranking', label: 'Reranking (active memory)', badge: 'Reranking default', clearable: true,
    unset: 'Off: active memory decides on embeddings alone.' },
  { role: 'speech-to-text', purpose: 'speechToText', flag: 'isDefaultSpeechToText', label: 'Speech to text', badge: 'Speech-to-text default', clearable: true,
    unset: 'Off: no transcription.' },
  { role: 'text-to-speech', purpose: 'textToSpeech', flag: 'isDefaultTextToSpeech', label: 'Text to speech', badge: 'Text-to-speech default', clearable: true,
    unset: 'Off: no spoken replies.' },
  { role: 'image-generation', purpose: 'imageGeneration', flag: 'isDefaultImageGeneration', label: 'Image generation', badge: 'Image default', clearable: true,
    unset: 'Off: agents cannot generate images.' },
  { role: 'music-generation', purpose: 'musicGeneration', flag: 'isDefaultMusicGeneration', label: 'Music generation', badge: 'Music default', clearable: true,
    unset: 'Off: agents cannot generate music.' },
  { role: 'sound-effect-generation', purpose: 'soundEffectGeneration', flag: 'isDefaultSoundEffectGeneration', label: 'Sound effects', badge: 'Sound-effect default', clearable: true,
    fallbackLabel: 'Use music default if supported', unset: 'Uses the music default when its type can make sound effects.' },
]

/** A migrated unavailable role is blocked until explicitly reassigned or cleared.
 * An unset curator also depends on the compaction role being available. */
export function defaultRoleEmptyState(definition: ProviderDefaultRoleDefinition, unavailable: readonly string[]) {
  const blocked = unavailable.includes(providerDefaultRoleServerName(definition.role))
  const inheritedBlock = definition.role === 'memory-curator' && unavailable.includes('compaction')
  const unset = inheritedBlock ? 'Compaction is unavailable. Choose a curator or restore compaction.' : definition.unset
  return {
    blocked,
    label: blocked ? 'Unavailable' : definition.fallbackLabel ?? 'None',
    note: blocked ? 'Its former provider is no longer available. Nothing takes its place until you choose one.' : unset,
    warning: blocked || inheritedBlock,
    cleared: definition.fallbackLabel ? `${definition.label} default cleared. ${unset}` : `${definition.label}: no provider. ${unset}`,
  }
}

/** The badges of the default roles a provider holds, in the roles' display order. */
export const providerDefaultRoleBadges = (provider: ProviderRecord): string[] =>
  providerDefaultRoles.filter((definition) => provider[definition.flag]).map((definition) => definition.badge)

/** The server's name for a role in `unavailableDefaultRoles` (FeatureEndpoints.DefaultColumn). */
export const providerDefaultRoleServerName = (role: DefaultProviderRole): string => role.replaceAll('-', '_')

/**
 * Whether a provider can be chosen for a role, as the Set buttons decide: enabled, serving the role's purpose under its
 * Use for setting, and with its dimensions declared before it becomes the embedding default.
 */
export function providerEligibleForRole(
  provider: ProviderRecord,
  plugin: ProviderPluginDescriptor | undefined,
  definition: ProviderDefaultRoleDefinition,
): boolean {
  if (!provider.enabled || !providerSupportsPurpose(plugin, definition.purpose, provider.useFor)) return false
  return definition.role !== 'embedding' || provider.embeddingDimensions !== null
    || !plugin?.configurationFields.some((field) => field.projectionName === 'embeddingDimensions')
}

/**
 * The form's configuration fields in two groups: what every provider of the type needs (required fields and the ones
 * Harness projects: base URL, Use for, embedding dimensions) and the optional rest, shown under Advanced settings.
 */
export function providerFormFieldGroups(plugin: ProviderPluginDescriptor | undefined): {
  primary: ProviderConfigurationFieldDescriptor[]
  advanced: ProviderConfigurationFieldDescriptor[]
} {
  const fields = plugin?.configurationFields ?? []
  const primary = fields.filter((field) => field.required || field.projectionName !== null)
  return { primary, advanced: fields.filter((field) => !primary.includes(field)) }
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
    } else if (field.kind === 'choice') {
      if (typeof raw !== 'string' || !field.options?.some((option) => option.value === raw)) {
        throw new Error(`Provider configuration ${field.label} is invalid.`)
      }
      result[field.key] = raw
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

const baseUrlField = (plugin: ProviderPluginDescriptor | undefined) =>
  plugin?.configurationFields.find((field) => field.projectionName === 'baseUrl')

/** HTTP provider kinds (those with a base URL) take a credential; native kinds never do. */
export const providerTakesCredential = (plugin: ProviderPluginDescriptor | undefined): boolean => baseUrlField(plugin) !== undefined

function decodeProviderCredential(value: unknown, plugin: ProviderPluginDescriptor): ProviderCredential {
  if (!isRecord(value) || typeof value.configured !== 'boolean' || !isOneOf(providerCredentialKinds, value.kind)
      || value.configured !== (value.kind !== 'none') || (value.configured && !providerTakesCredential(plugin)))
    throw new Error('Provider credential is invalid.')
  const username = value.username ?? null
  // A basic credential the server cannot decrypt (no key, another key) comes without its username.
  if (value.kind === 'basic' ? username !== null && (typeof username !== 'string' || !validUsername(username)) : username !== null)
    throw new Error('Provider credential username is invalid.')
  return { configured: value.configured, kind: value.kind, username: username as string | null }
}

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
      useFor: decodeUseFor(record.useFor, plugin),
      isDefaultChat: record.isDefaultChat as boolean,
      isDefaultCompaction: record.isDefaultCompaction as boolean,
      isDefaultMemoryCurator: record.isDefaultMemoryCurator as boolean,
      isDefaultEmbedding: record.isDefaultEmbedding as boolean,
      isDefaultSpeechToText: record.isDefaultSpeechToText as boolean,
      isDefaultTextToSpeech: record.isDefaultTextToSpeech as boolean,
      isDefaultImageGeneration: record.isDefaultImageGeneration as boolean,
      isDefaultMusicGeneration: false,
      isDefaultSoundEffectGeneration: false,
      isDefaultReranking: false,
      isDefaultFeedbackCuration: false,
      leavesNetwork: false,
      isDefaultGoalLedger: record.isDefaultGoalLedger as boolean,
      isDefaultSkillLearning: record.isDefaultSkillLearning as boolean,
      credential: null,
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
    const isDefaultMusicGeneration = record.isDefaultMusicGeneration ?? false
    const isDefaultSoundEffectGeneration = record.isDefaultSoundEffectGeneration ?? false
    const isDefaultReranking = record.isDefaultReranking ?? false
    const isDefaultFeedbackCuration = record.isDefaultFeedbackCuration ?? false
    const leavesNetwork = record.leavesNetwork ?? false
    const isDefaultGoalLedger = record.isDefaultGoalLedger ?? false
    const isDefaultSkillLearning = record.isDefaultSkillLearning ?? false
    if (embeddingDimensions !== null && (!Number.isInteger(embeddingDimensions)
        || (embeddingDimensions as number) < 1 || (embeddingDimensions as number) > 4096)) {
      throw new Error('Provider embedding dimensions are invalid.')
    }
    const urlField = baseUrlField(plugin)
    const dimensionsField = plugin.configurationFields.find(
      (field) => field.projectionName === 'embeddingDimensions',
    )
    const configuredBaseUrl = urlField ? configuration[urlField.key] ?? null : null
    const configuredDimensions = dimensionsField ? configuration[dimensionsField.key] ?? null : null
    if ((configuredBaseUrl ?? null) !== (record.baseUrl ?? null)) {
      throw new Error('Provider base URL is invalid.')
    }
    const useFor = decodeUseFor(record.useFor, plugin)
    const configuredUseFor = useForField(plugin) ? configuration[useForField(plugin)!.key] ?? null : null
    if (configuredUseFor !== useFor) throw new Error('Provider Use for setting is invalid.')
    if ((configuredDimensions ?? null) !== embeddingDimensions) {
      throw new Error('Provider embedding dimensions are invalid.')
    }
    if (typeof record.enabled !== 'boolean' || typeof record.isDefaultChat !== 'boolean'
        || typeof record.isDefaultCompaction !== 'boolean' || typeof isDefaultMemoryCurator !== 'boolean'
        || typeof isDefaultEmbedding !== 'boolean'
        || typeof isDefaultSpeechToText !== 'boolean'
        || typeof isDefaultTextToSpeech !== 'boolean'
        || typeof isDefaultImageGeneration !== 'boolean'
        || typeof isDefaultMusicGeneration !== 'boolean'
        || typeof isDefaultSoundEffectGeneration !== 'boolean'
        || typeof isDefaultReranking !== 'boolean'
        || typeof isDefaultFeedbackCuration !== 'boolean'
        || typeof leavesNetwork !== 'boolean'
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
      useFor,
      isDefaultChat: record.isDefaultChat,
      isDefaultCompaction: record.isDefaultCompaction,
      isDefaultMemoryCurator,
      isDefaultEmbedding,
      isDefaultSpeechToText,
      isDefaultTextToSpeech,
      isDefaultImageGeneration,
      isDefaultMusicGeneration,
      isDefaultSoundEffectGeneration,
      isDefaultReranking,
      isDefaultFeedbackCuration,
      leavesNetwork,
      isDefaultGoalLedger,
      isDefaultSkillLearning,
      credential: decodeProviderCredential(record.credential, plugin),
    }
  })
  if (new Set(providers.map((provider) => provider.id)).size !== providers.length) {
    throw new Error('Provider registry returned duplicate IDs.')
  }
  return providers.sort((left, right) => left.displayOrder - right.displayOrder || left.id.localeCompare(right.id))
}

const emptyProviderCredentialDraft = (): ProviderCredentialDraft => ({
  kind: 'none', action: 'replace', username: '', password: '', token: '', headers: emptyCredentialHeaders(),
})

/**
 * The timeout a new provider starts with. A type that serves conversations starts at the maximum: a slow local model
 * can stay silent for minutes while it reads a long prompt, and a short limit fails turns that would have answered.
 * Every other type (speech, images, audio) keeps two minutes.
 */
export const defaultProviderTimeoutSeconds = (plugin: ProviderPluginDescriptor | undefined): string =>
  plugin?.supportedPurposes.includes('chat') ? String(MAX_PROVIDER_REQUEST_TIMEOUT_SECONDS) : '120'

export function providerDraft(
  provider: ProviderRecord | undefined,
  plugins: ProviderPluginDescriptor[],
): ProviderDraft {
  const stored = provider?.credential?.configured ? provider.credential : null
  return provider ? {
    name: provider.name,
    type: provider.type,
    model: providerModelValue(provider.type, provider.model),
    requestTimeoutSeconds: String(provider.requestTimeoutSeconds),
    configuration: Object.fromEntries(Object.entries(provider.configuration)
      .map(([key, value]) => [key, typeof value === 'boolean' ? value : String(value)])),
    enabled: provider.enabled,
    // The basic username is shown (it is returned so the Administrator recognises it); a replacement starts from it.
    credential: stored ? { ...emptyProviderCredentialDraft(), kind: stored.kind, action: 'keep', username: stored.username ?? '' }
      : emptyProviderCredentialDraft(),
  } : newProviderDraft(plugins)
}

/** An empty form. Its type is the first registrable one that can chat (the provider every installation needs first,
 * and the usual one to add), not the first in the list, which is an image generator. Native kinds (Codex, Claude Code)
 * are signed in to under Account, never registered here. */
function newProviderDraft(plugins: ProviderPluginDescriptor[]): ProviderDraft {
  const plugin = plugins.find((item) => item.supportedPurposes.includes('chat') && !isNativeProviderKind(item.type)) ?? plugins[0]
  return {
    name: '',
    type: plugin?.type ?? '',
    model: providerModelValue(plugin?.type ?? '', ''),
    requestTimeoutSeconds: defaultProviderTimeoutSeconds(plugin),
    configuration: initialProviderConfiguration(plugin),
    enabled: true,
    credential: emptyProviderCredentialDraft(),
  }
}

/** Whether the provider a draft describes would take chat prompts (providerSupportsPurpose, with the draft's Use for). */
export function providerDraftServesChat(draft: ProviderDraft, plugins: ProviderPluginDescriptor[]): boolean {
  const plugin = plugins.find((item) => item.type === draft.type)
  const field = useForField(plugin)
  const chosen = field ? draft.configuration[field.key] : null
  return providerSupportsPurpose(plugin, 'chat', typeof chosen === 'string' && chosen !== '' ? chosen as ProviderUseFor : null)
}

/** The draft without any typed secret (the username is not one); unchanged when nothing was typed. */
export function withoutProviderCredentialSecrets(draft: ProviderDraft): ProviderDraft {
  const credential = draft.credential
  if (!credential.password && !credential.token && credential.headers.every((header) => !header.value)) return draft
  return { ...draft, credential: { ...credential, password: '', token: '',
    headers: credential.headers.map((header) => ({ ...header, value: '' })) } }
}

const urlOrigin = (text: string) => {
  try { return new URL(text.trim()).origin } catch { return null }
}

/** The draft's base URL names another origin (scheme, host or port) than the saved one. A stored credential is never
 * sent to a new origin: it must then be replaced or removed. */
export function providerCredentialOriginChanged(
  draft: ProviderDraft,
  saved: ProviderRecord | undefined,
  plugins: ProviderPluginDescriptor[],
): boolean {
  const field = baseUrlField(plugins.find((item) => item.type === draft.type))
  if (!field || !saved?.baseUrl) return false
  const value = draft.configuration[field.key]
  return urlOrigin(typeof value === 'string' ? value : '') !== urlOrigin(saved.baseUrl)
}

/** The credential action this draft submits (`saved` is the provider being edited): a stored credential of another
 * kind, or one whose base URL origin changed, cannot be kept. Native kinds take none, so always keep. */
export function providerCredentialAction(
  draft: ProviderDraft,
  saved: ProviderRecord | undefined,
  plugins: ProviderPluginDescriptor[],
): CredentialAction {
  if (!providerTakesCredential(plugins.find((item) => item.type === draft.type))) return 'keep'
  const stored = saved?.credential?.configured === true ? saved.credential : null
  if (draft.credential.kind === 'none') return stored ? 'remove' : 'keep'
  if (!stored || stored.kind !== draft.credential.kind) return 'replace'
  if (draft.credential.action === 'keep' && providerCredentialOriginChanged(draft, saved, plugins)) return 'replace'
  return draft.credential.action
}

function providerCredentialError(draft: ProviderCredentialDraft): string | undefined {
  if (draft.kind === 'basic') {
    if (draft.username.length === 0) return 'Enter the username.'
    if (!validUsername(draft.username))
      return `The username is 1–${MAX_PROVIDER_USERNAME} characters, without control characters, a colon (:) or surrounding spaces.`
    if (draft.password.length === 0) return 'Enter the password.'
    if (draft.password.length > MAX_PROVIDER_PASSWORD || CONTROL_CHARACTER.test(draft.password))
      return `The password is 1–${MAX_PROVIDER_PASSWORD.toLocaleString('en-US')} characters, without line breaks or other control characters.`
  } else if (draft.kind === 'bearer') {
    if (draft.token.length === 0) return 'Enter the bearer token.'
    if (draft.token.length > MAX_CREDENTIAL_TOKEN || !VISIBLE_ASCII.test(draft.token))
      return `The token is 1–${MAX_CREDENTIAL_TOKEN.toLocaleString('en-US')} ASCII characters without spaces or line breaks.`
  } else if (draft.kind === 'headers') {
    return credentialHeadersError(draft.headers, (name) => transportHeaders.has(name), 'Harness')
  }
  return undefined
}

/** Harness appends /v1 to these base URLs itself; TensorFold splits its routes at /v1, so it keeps accepting it. */
const baseUrlEndsInVersion = (type: string, url: URL) => type !== 'tensorfold' && /\/v1\/?$/i.test(url.pathname)

/** Types whose model is fixed by the server they talk to, with what Settings says instead of a model field. */
export const fixedProviderModels: Readonly<Record<string, { model: string; summary: string; detail: string }>> = {
  automatic1111: { model: 'last-generation', summary: 'Last A1111 generation settings',
    detail: 'Reuses the last completed replayable text-to-image generation, including its checkpoint. Agents supply both prompts; Harness fixes output to one 1024×1024 image with a random seed.' },
  'stable-audio-music': { model: 'stable-audio-3-medium', summary: 'Stable Audio 3 Medium',
    detail: 'Music (1–380 s) and sound effects (1–30 s) from the Gradio server\'s generate endpoint, 8 steps. Clips are stored as Ogg Opus.' },
  'stable-audio-sound-effects': { model: 'stable-audio-3-small-sfx', summary: 'Stable Audio 3 Small SFX',
    detail: 'Sound effects (1–30 s) from the Gradio server\'s generate endpoint. Clips are stored as Ogg Opus.' },
}

export function providerModelValue(type: string, model: string): string {
  return fixedProviderModels[type]?.model ?? model.trim()
}

/** `saved` is the provider being edited (undefined while adding one). */
export function validateProviderDraft(
  draft: ProviderDraft,
  plugins: ProviderPluginDescriptor[],
  saved?: ProviderRecord,
): ProviderDraftErrors {
  const errors: ProviderDraftErrors = {}
  const name = draft.name.trim()
  if (name.length < 1 || name.length > 100) errors.name = 'Enter 1–100 characters.'
  const plugin = plugins.find((item) => item.type === draft.type)
  if (!plugin) errors.type = 'Choose an available provider plugin.'
  const model = providerModelValue(draft.type, draft.model)
  if (model.length < 1) errors.model = 'Enter the model’s name. Where Discover models is offered, it lists what the server has.'
  else if (model.length > 500) errors.model = 'Enter at most 500 characters.'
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
      } else if (field.kind === 'choice') {
        if (!field.options?.some((option) => option.value === text)) configurationErrors[field.key] = 'Choose one of the listed options.'
      } else if (field.kind === 'httpUrl') {
        try {
          if (text.length > 2000) throw new Error()
          const url = new URL(text)
          if ((url.protocol !== 'http:' && url.protocol !== 'https:') || url.username || url.password
              || url.search || url.hash
              || url.href.length > (field.maximumLength ?? 2000)) throw new Error()
          if (field.projectionName === 'baseUrl' && baseUrlEndsInVersion(draft.type, url)) {
            configurationErrors[field.key] = 'Enter the server address without /v1; Harness adds it.'
          }
        } catch {
          configurationErrors[field.key] = 'Enter an absolute HTTP(S) URL without credentials, query, or fragment.'
        }
      } else if (text.length > (field.maximumLength ?? 4096)) {
        configurationErrors[field.key] = `Enter at most ${field.maximumLength ?? 4096} characters.`
      }
    }
    if (Object.keys(configurationErrors).length > 0) errors.configuration = configurationErrors
    if (providerCredentialAction(draft, saved, plugins) === 'replace') {
      const credential = providerCredentialError(draft.credential)
      if (credential) errors.credential = credential
    }
  }
  return errors
}

/** The request's `credential`: keep and remove carry nothing else, replace carries exactly its kind's fields. A new
 * provider sends one only to store it; native kinds never send one. */
function providerCredentialRequest(
  draft: ProviderDraft,
  saved: ProviderRecord | undefined,
  plugins: ProviderPluginDescriptor[],
): Record<string, unknown> | null {
  if (!providerTakesCredential(plugins.find((item) => item.type === draft.type))) return null
  const action = providerCredentialAction(draft, saved, plugins)
  if (action !== 'replace') return saved ? { action } : null
  const { kind, username, password, token, headers } = draft.credential
  return kind === 'basic' ? { action, kind, username, password }
    : kind === 'bearer' ? { action, kind, token }
      : { action, kind, headers: credentialHeaderMap(headers) }
}

/** POST /api/providers, PUT /api/providers/{id} (`saved` is that provider) and the model-catalog probe. */
export function providerRequest(
  draft: ProviderDraft,
  displayOrder: number,
  plugins: ProviderPluginDescriptor[],
  saved?: ProviderRecord,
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
  const credential = providerCredentialRequest(draft, saved, plugins)
  if (credential) request.credential = credential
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
    'imageGeneration', 'musicGeneration', 'soundEffectGeneration', 'reranking', 'feedbackCuration',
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
const healthLabels: Record<RegistryProviderStatus['status'], string> = {
  reachable: 'Reachable', unavailable: 'Not reachable', unknown: 'Not checked',
  signed_in: 'Signed in when last checked', sign_in_required: 'Sign-in required when last checked',
}

/**
 * A provider's live status in words: reachability, the model's context window and, for a provider that takes chat
 * prompts, whether its prompt template works with Harness. `detail` is the server's reason when the template does not.
 */
export function registryProviderStatusText(
  status: RegistryProviderStatus,
  servesConversations: boolean,
): { summary: string; detail: string | null } {
  const parts = [healthLabels[status.status]]
  // The reason it cannot be reached comes first; a template's reason only matters once it answers.
  let detail: string | null = status.status === 'reachable' ? null : status.detail ?? null
  if (status.metadata) {
    const { capability, compatibility } = status.metadata
    parts.push(capability.contextMaximum !== null ? `context window ${capability.contextMaximum.toLocaleString('en-US')} tokens`
      : capability.status === 'inconsistent' ? 'context window reported inconsistently' : 'context window unknown')
    if (servesConversations) {
      parts.push(compatibility.status === 'compatible' ? 'prompt template compatible'
        : compatibility.status === 'incompatible' ? 'prompt template incompatible' : 'prompt template not verified')
      if (compatibility.status !== 'compatible') detail ??= compatibility.detail
    }
  }
  return { summary: parts.join(' · '), detail }
}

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
    provider: value.provider, providerId: typeof value.providerId === 'string' && value.providerId ? value.providerId : null,
    model: value.model, status: value.status as ProviderStatus['status'],
    contextMaximum: value.contextMaximum, contextCapabilityStatus: value.contextCapabilityStatus,
    compatibilityStatus: value.compatibilityStatus, reservedCompletionTokens: value.reservedCompletionTokens,
    exactPromptCountingStatus: value.exactPromptCountingStatus,
    providerRuntime: decodeProviderRuntime(value.providerRuntime),
  }
}

/** Whether the default provider status describes `provider` as registered: the same record (by id, since `provider`
 * in the status is the type) with the same model. */
export function statusDescribesProvider(status: ProviderStatus | null, provider: { id: string; model: string } | null): boolean {
  return status !== null && provider !== null && status.providerId === provider.id && status.model === provider.model
}

/** The default provider's name for the status menu, from the account's visible list by the status's id; the type the
 * status reports ("TensorFold") only while the list does not have it (not read yet, or an older server without the id). */
export function providerStatusName(status: ProviderStatus, providers: readonly { id: string; name: string }[]): string {
  return (status.providerId === null ? undefined : providers.find((provider) => provider.id === status.providerId)?.name) ?? status.provider
}

/** One registered provider's health (GET /api/providers/{id}/status); the
 * response must name the provider that was asked about. */
export function decodeRegistryProviderStatus(value: unknown, providerId: string): RegistryProviderStatus {
  if (!isRecord(value) || value.providerId !== providerId || !healthStatuses.has(value.status as string))
    throw new Error('Provider status returned an invalid response.')
  const metadata = value.metadata
  // One bounded line; a native answer and an older server send none.
  const reason = value.detail ?? null
  if (reason !== null && (typeof reason !== 'string' || reason.length === 0 || reason.length > 500 || /[\r\n]/.test(reason)))
    throw new Error('Provider status returned an invalid response.')
  if (metadata === null) return { providerId, status: value.status as RegistryProviderStatus['status'], detail: reason, metadata: null }
  const capability = isRecord(metadata) ? metadata.capability : null
  const compatibility = isRecord(metadata) ? metadata.compatibility : null
  if (!isRecord(capability) || !contextStatuses.has(capability.status as string)
      || !(capability.contextMaximum === null || positiveInteger(capability.contextMaximum))
      || (capability.status === 'available') !== (capability.contextMaximum !== null)
      || !isRecord(compatibility) || !compatibilityStatuses.has(compatibility.status as string)
      || !(compatibility.detail === null || typeof compatibility.detail === 'string'))
    throw new Error('Provider status returned invalid context metadata.')
  return {
    providerId, status: value.status as RegistryProviderStatus['status'], detail: reason,
    metadata: {
      capability: { status: capability.status as string, contextMaximum: capability.contextMaximum },
      compatibility: { status: compatibility.status as string, detail: compatibility.detail },
    },
  }
}
