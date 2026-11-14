import { isOneOf, isRecord } from './jsonValues.ts'
import { BINDING_SUMMARIZE_VALUES, bindingActiveMemoryAvailability, type BindingSummarize } from './activeMemory.ts'
import { decodeNodeAssignment, type NodeAssignment } from './nodes.ts'
export type ChannelConfigurationField = {
  key: string
  label: string
  kind: 'string' | 'httpUrl' | 'integer' | 'boolean' | 'secret'
  required: boolean
  helpText: string | null
  minimum: number | null
  maximum: number | null
  maximumLength: number | null
}

export type ChannelBindingFieldPresentation = {
  label: string
  helpText: string
  placeholder: string | null
  required: boolean
}

type ChannelBindingKindPresentation = {
  label: string
  helpText: string
  conversationId: ChannelBindingFieldPresentation
  scopeId: ChannelBindingFieldPresentation | null
  threadId: ChannelBindingFieldPresentation | null
  subconversations: {
    label: string
    helpText: string
  } | null
}

type ChannelBindingPresentation = {
  helpText: string
  displayName: ChannelBindingFieldPresentation
  allowedUsers: ChannelBindingFieldPresentation
  direct: ChannelBindingKindPresentation | null
  group: ChannelBindingKindPresentation | null
  discoverTopology: boolean
}

export type ChannelPluginDescriptor = {
  type: string
  displayName: string
  capabilityNames: string[]
  configurationFields: ChannelConfigurationField[]
  bindingPresentation: ChannelBindingPresentation | null
}

export type ChannelAccount = {
  id: string
  name: string
  type: string
  configuration: Record<string, unknown>
  authenticationState: 'notRequired' | 'unconfigured' | 'authenticated' | 'invalid'
  authenticationDisplayName: string | null
  voiceFollowTargetUserId: string | null
  enabled: boolean
  revision: number
  createdAt: string
  updatedAt: string
  bindingCount: number
}

type ChannelAllowedUser = {
  id: string
  nativeUserId: string
  displayName: string | null
  enabled: boolean
  createdAt: string
  updatedAt: string
}

type ChannelAuthentication = {
  accountId: string
  authenticated: boolean
  state: ChannelAccount['authenticationState']
  displayName: string | null
  enabled: boolean
  revision: number
}

export function applyChannelAuthentication(account: ChannelAccount, authentication: ChannelAuthentication): ChannelAccount {
  // A newer authentication response is only a partial account snapshot. Reload
  // the full account before advancing the revision used by configuration edits.
  if (account.id !== authentication.accountId || account.revision !== authentication.revision) return account
  return {
    ...account,
    authenticationState: authentication.state,
    authenticationDisplayName: authentication.displayName,
    enabled: authentication.enabled,
    revision: authentication.revision,
  }
}

export type ChannelRuntime = {
  accountId: string
  status: 'stopped' | 'starting' | 'ready' | 'reconnecting' | 'error'
  botId: string | null
  botDisplayName: string | null
  lastError: string | null
  connectedAt: string | null
  updatedAt: string | null
  pendingInbound: number
  failedInbound: number
  queuedOutbound: number
  failedOutbound: number
  indeterminateOutbound: number
  pendingMaintenance: number
  failedMaintenance: number
}

export type ChannelBinding = NodeAssignment & {
  id: string
  accountId: string
  accountName: string
  channelType: string
  agentId: string
  agentName: string
  conversationId: string
  providerId: string
  providerName: string
  selectedModel: string
  reasoningEffort: string | null
  displayName: string
  conversationKind: 'direct' | 'group'
  nativeScopeId: string | null
  nativeConversationId: string
  nativeThreadId: string | null
  routingMode: 'single' | 'subconversation'
  channelMode: 'text' | 'voice'
  requireAgentName: boolean
  // A multi-user channel: each inbound message reaches the model as "[user: NAME]: MESSAGE".
  // Group bindings only.
  multiUser: boolean
  // Voice turn coalescing: rapid utterances before the reply is heard become one combined turn.
  // Voice bindings only.
  voiceCoalescing: boolean
  // The voice stop words, in the Administrator's order (["stop"] unless the binding has its own); empty for text.
  voiceStopPhrases: string[]
  // True keeps tools on the binding's node; false makes it only the default.
  nodeRestricted: boolean
  showThinking: boolean
  showTokenUsage: boolean
  // A coding binding: every conversation it creates codes in this project.
  projectId: string | null
  projectName: string | null
  attachDiff: boolean
  enabled: boolean
  nativeAvailable: boolean
  nativeAvailabilityReason: string | null
  suspendedReason: 'owner_ineligible' | 'connection_deleted' | 'connection_identity_changed' | null
  nativeObservedAt: string | null
  /** The channel's visible name as the channel last listed it, and when it was read (both null when unknown). */
  nativeConversationName: string | null
  nativeConversationNameObservedAt: string | null
  revision: number
  createdAt: string
  updatedAt: string
  allowedUsers: ChannelAllowedUser[]
  /** Built-in tools an Administrator switched off for this binding; every other tool is on. */
  disabledTools: string[]
  /** Active memory for this binding; never on without memory_search, nor on a multi-user binding that does not allow memory lookups. */
  activeMemory: boolean
  /** Summarize with the model: the agent's setting, or this binding's override. */
  activeMemorySummarize: BindingSummarize
  /** A multi-user binding whose agent may look up its memory (memory_search, memory_get, memory_list); off by default. */
  allowMemoryLookups: boolean
  /**
   * A multi-user binding's Audience threshold (0 < value <= 1): a message that does not otherwise address the agent is
   * answered when the Audience model's top pick is the agent at or above it. Null is off; it acts only with requireAgentName.
   */
  audienceThreshold: number | null
}

/**
 * A binding's view of the connection's one voice session. The server reports the session only while the bot is in this
 * binding's room; `otherAdministrator` says only that it is in use in another Administrator's room, and `disconnected`
 * that it is not in this room. A join that took the bot out of another Administrator's room sets
 * `movedFromAnotherAdministrator`.
 */
export type ChannelVoiceSession = {
  status: 'connected' | 'disconnected' | 'otherAdministrator'
  scopeId: string | null
  conversationId: string | null
  joinedAt: string | null
  participants: {
    nativeUserId: string
    muted: boolean
    deafened: boolean
    serverMuted: boolean
    serverDeafened: boolean
    reconnecting: boolean
  }[]
  mediaReady: boolean
  mediaState: 'disconnected' | 'unavailable' | 'publishReady' | 'duplexReady'
  canListen: boolean
  canSpeak: boolean
  movedFromAnotherAdministrator: boolean
}

type ChannelConversationRotation = {
  bindingId: string
  agentId: string
  previousConversationId: string
  conversationId: string
  bindingRevision: number
  replayed: boolean
  createdAt: string
}

type AllowedUserDraft = {
  nativeUserId: string
  displayName: string | null
  enabled: boolean
}

const object = (value: unknown): Record<string, unknown> | null =>
  isRecord(value) ? value : null

const string = (value: unknown, maximum = 500): value is string =>
  typeof value === 'string' && value.length > 0 && value.length <= maximum

const nullableString = (value: unknown, maximum = 500): value is string | null =>
  value === null || string(value, maximum)

const timestamp = (value: unknown): value is string =>
  string(value, 100) && !Number.isNaN(Date.parse(value))

const integer = (value: unknown): value is number =>
  typeof value === 'number' && Number.isSafeInteger(value) && value >= 0

const decodeBindingFieldPresentation = (
  value: unknown,
): ChannelBindingFieldPresentation => {
  const field = object(value)
  if (!field || !string(field.label, 100) || !string(field.helpText, 1_000)
      || !nullableString(field.placeholder, 1_000)
      || typeof field.required !== 'boolean') {
    throw new Error('Channel adapter catalog is invalid.')
  }
  return {
    label: field.label,
    helpText: field.helpText,
    placeholder: field.placeholder,
    required: field.required,
  }
}

const decodeBindingKindPresentation = (
  value: unknown,
): ChannelBindingKindPresentation | null => {
  if (value === null) return null
  const kind = object(value)
  if (!kind || !string(kind.label, 100) || !string(kind.helpText, 1_000)
      || !('conversationId' in kind) || !('scopeId' in kind) || !('threadId' in kind)
      || !('subconversations' in kind)) {
    throw new Error('Channel adapter catalog is invalid.')
  }
  const subconversations = kind.subconversations === null
    ? null : object(kind.subconversations)
  if (kind.subconversations !== null && (subconversations === null
      || !string(subconversations.label, 100) || !string(subconversations.helpText, 1_000))) {
    throw new Error('Channel adapter catalog is invalid.')
  }
  return {
    label: kind.label,
    helpText: kind.helpText,
    conversationId: decodeBindingFieldPresentation(kind.conversationId),
    scopeId: kind.scopeId === null ? null : decodeBindingFieldPresentation(kind.scopeId),
    threadId: kind.threadId === null ? null : decodeBindingFieldPresentation(kind.threadId),
    subconversations: subconversations === null ? null : {
      label: subconversations.label as string,
      helpText: subconversations.helpText as string,
    },
  }
}

const decodeBindingPresentation = (
  value: unknown,
): ChannelBindingPresentation | null => {
  if (value === null) return null
  const presentation = object(value)
  if (!presentation || !string(presentation.helpText, 1_000)
      || !('displayName' in presentation) || !('allowedUsers' in presentation)
      || !('direct' in presentation) || !('group' in presentation)
      || typeof presentation.discoverTopology !== 'boolean') {
    throw new Error('Channel adapter catalog is invalid.')
  }
  return {
    helpText: presentation.helpText,
    displayName: decodeBindingFieldPresentation(presentation.displayName),
    allowedUsers: decodeBindingFieldPresentation(presentation.allowedUsers),
    direct: decodeBindingKindPresentation(presentation.direct),
    group: decodeBindingKindPresentation(presentation.group),
    discoverTopology: presentation.discoverTopology,
  }
}

export function decodeChannelPlugins(value: unknown): ChannelPluginDescriptor[] {
  if (!Array.isArray(value)) throw new Error('Channel adapter catalog is invalid.')
  const seen = new Set<string>()
  return value.map((candidate) => {
    const item = object(candidate)
    if (!item || !string(item.type, 100) || !string(item.displayName, 100)
        || seen.has(item.type) || !Array.isArray(item.capabilityNames)
        || !Array.isArray(item.configurationFields)
        || item.configurationFields.length > 100
        || !item.capabilityNames.every((name) => string(name, 100))) {
      throw new Error('Channel adapter catalog is invalid.')
    }
    seen.add(item.type)
    const fieldKeys = new Set<string>()
    const fields = item.configurationFields.map((candidateField) => {
      const field = object(candidateField)
      if (!field || !string(field.key, 100) || field.key !== field.key.trim()
          || !/^[a-z][A-Za-z0-9]{0,99}$/.test(field.key) || fieldKeys.has(field.key)
          || !string(field.label, 100)
          || !['string', 'httpUrl', 'integer', 'boolean', 'secret'].includes(String(field.kind))
          || typeof field.required !== 'boolean'
          || !nullableString(field.helpText, 500)
          || !(field.minimum === null || typeof field.minimum === 'number' && Number.isInteger(field.minimum))
          || !(field.maximum === null || typeof field.maximum === 'number' && Number.isInteger(field.maximum))
          || !(field.maximumLength === null || integer(field.maximumLength) && field.maximumLength > 0)) {
        throw new Error('Channel adapter catalog is invalid.')
      }
      fieldKeys.add(field.key)
      return {
        key: field.key,
        label: field.label,
        kind: field.kind as ChannelConfigurationField['kind'],
        required: field.required,
        helpText: field.helpText,
        minimum: field.minimum,
        maximum: field.maximum,
        maximumLength: field.maximumLength,
      }
    })
    return {
      type: item.type,
      displayName: item.displayName,
      capabilityNames: [...item.capabilityNames] as string[],
      configurationFields: fields,
      bindingPresentation: decodeBindingPresentation(item.bindingPresentation),
    }
  })
}

export function decodeChannelAccounts(value: unknown): ChannelAccount[] {
  if (!Array.isArray(value)) throw new Error('Channel accounts response is invalid.')
  return value.map((candidate) => {
    const item = object(candidate)
    const state = item?.authenticationState
    const configuration = object(item?.configuration)
    if (!item || !string(item.id, 100) || !string(item.name, 100)
        || !string(item.type, 100) || !configuration
        || !['notRequired', 'unconfigured', 'authenticated', 'invalid'].includes(String(state))
        || !nullableString(item.authenticationDisplayName)
        || !nullableString(item.voiceFollowTargetUserId)
        || typeof item.enabled !== 'boolean' || !integer(item.revision)
        || !timestamp(item.createdAt) || !timestamp(item.updatedAt)
        || !integer(item.bindingCount)) {
      throw new Error('Channel accounts response is invalid.')
    }
    return {
      id: item.id,
      name: item.name,
      type: item.type,
      configuration,
      authenticationState: state as ChannelAccount['authenticationState'],
      authenticationDisplayName: item.authenticationDisplayName,
      voiceFollowTargetUserId: item.voiceFollowTargetUserId,
      enabled: item.enabled,
      revision: item.revision,
      createdAt: item.createdAt,
      updatedAt: item.updatedAt,
      bindingCount: item.bindingCount,
    }
  })
}

export function decodeChannelAuthentication(value: unknown): ChannelAuthentication {
  const item = object(value)
  if (!item || !string(item.accountId, 100) || typeof item.authenticated !== 'boolean'
      || !['notRequired', 'unconfigured', 'authenticated', 'invalid'].includes(String(item.state))
      || !nullableString(item.displayName) || typeof item.enabled !== 'boolean'
      || !integer(item.revision)) {
    throw new Error('Channel authentication response is invalid.')
  }
  return {
    accountId: item.accountId,
    authenticated: item.authenticated,
    state: item.state as ChannelAccount['authenticationState'],
    displayName: item.displayName,
    enabled: item.enabled,
    revision: item.revision,
  }
}

export function decodeChannelRuntime(value: unknown): ChannelRuntime {
  const item = object(value)
  if (!item || !string(item.accountId, 100)
      || !['stopped', 'starting', 'ready', 'reconnecting', 'error'].includes(String(item.status))
      || !nullableString(item.botId) || !nullableString(item.botDisplayName)
      // The runtime row stores bridge-reported text bounded only by length; '' is possible.
      || !(item.lastError === null || typeof item.lastError === 'string' && item.lastError.length <= 1_000)
      || !(item.connectedAt === null || timestamp(item.connectedAt))
      || !(item.updatedAt === null || timestamp(item.updatedAt))
      || !integer(item.pendingInbound) || !integer(item.failedInbound)
      || !integer(item.queuedOutbound) || !integer(item.failedOutbound)
      || !integer(item.indeterminateOutbound)
      || !integer(item.pendingMaintenance) || !integer(item.failedMaintenance)) {
    throw new Error('Channel runtime response is invalid.')
  }
  return {
    accountId: item.accountId,
    status: item.status as ChannelRuntime['status'],
    botId: item.botId,
    botDisplayName: item.botDisplayName,
    lastError: item.lastError,
    connectedAt: item.connectedAt,
    updatedAt: item.updatedAt,
    pendingInbound: item.pendingInbound,
    failedInbound: item.failedInbound,
    queuedOutbound: item.queuedOutbound,
    failedOutbound: item.failedOutbound,
    indeterminateOutbound: item.indeterminateOutbound,
    pendingMaintenance: item.pendingMaintenance,
    failedMaintenance: item.failedMaintenance,
  }
}

export function decodeChannelBindings(value: unknown): ChannelBinding[] {
  if (!Array.isArray(value)) throw new Error('Channel bindings response is invalid.')
  return value.map((candidate) => {
    const item = object(candidate)
    if (!item || !string(item.id, 100) || !string(item.accountId, 100)
        || !string(item.accountName, 100) || !string(item.channelType, 100)
        || !string(item.agentId, 100) || !string(item.agentName, 100)
        || !string(item.conversationId, 100) || !string(item.displayName, 200)
        || !string(item.providerId, 100) || !string(item.providerName, 100)
        || !string(item.selectedModel, 500) || !nullableString(item.reasoningEffort, 100)
        || !['direct', 'group'].includes(String(item.conversationKind))
        || !nullableString(item.nativeScopeId) || !string(item.nativeConversationId)
        || !nullableString(item.nativeThreadId)
        || !['single', 'subconversation'].includes(String(item.routingMode))
        || !['text', 'voice'].includes(String(item.channelMode))
        || typeof item.requireAgentName !== 'boolean'
        || typeof item.multiUser !== 'boolean' || item.multiUser && item.conversationKind !== 'group'
        || typeof item.voiceCoalescing !== 'boolean' || item.voiceCoalescing && item.channelMode !== 'voice'
        || !Array.isArray(item.voiceStopPhrases) || item.voiceStopPhrases.length > MAX_VOICE_STOP_PHRASES
        || !item.voiceStopPhrases.every((phrase) => string(phrase, MAX_VOICE_STOP_PHRASE_CHARACTERS))
        || typeof item.nodeRestricted !== 'boolean'
        || typeof item.showThinking !== 'boolean'
        || typeof item.showTokenUsage !== 'boolean'
        || !nullableString(item.projectId, 100) || !nullableString(item.projectName, 100)
        || (item.projectId === null) !== (item.projectName === null)
        || typeof item.attachDiff !== 'boolean' || item.attachDiff && item.projectId === null
        || typeof item.enabled !== 'boolean'
        || typeof item.nativeAvailable !== 'boolean'
        || !nullableString(item.nativeAvailabilityReason, 100)
        || !(item.suspendedReason === undefined || item.suspendedReason === null
          || item.suspendedReason === 'owner_ineligible' || item.suspendedReason === 'connection_deleted'
          || item.suspendedReason === 'connection_identity_changed')
        || item.nativeObservedAt !== null && !timestamp(item.nativeObservedAt)
        || item.nativeConversationName !== undefined && !nullableString(item.nativeConversationName, 500)
        || item.nativeConversationNameObservedAt !== undefined && item.nativeConversationNameObservedAt !== null
          && !timestamp(item.nativeConversationNameObservedAt)
        || (item.nativeConversationName ?? null) === null !== ((item.nativeConversationNameObservedAt ?? null) === null)
        || !integer(item.revision) || !timestamp(item.createdAt)
        || !timestamp(item.updatedAt) || !Array.isArray(item.allowedUsers)
        || !Array.isArray(item.disabledTools) || !item.disabledTools.every((name) => string(name, 100))
        || typeof item.activeMemory !== 'boolean' || !isOneOf(BINDING_SUMMARIZE_VALUES, item.activeMemorySummarize)
        || typeof item.allowMemoryLookups !== 'boolean' || item.allowMemoryLookups && !item.multiUser
        || !validAudienceThreshold(item.audienceThreshold) || item.audienceThreshold !== null && !item.multiUser
        || item.activeMemory && !bindingActiveMemoryAvailability({ multiUser: item.multiUser, allowMemoryLookups: item.allowMemoryLookups,
          disabledTools: item.disabledTools as string[] }).available) {
      throw new Error('Channel bindings response is invalid.')
    }
    const userIds = new Set<string>()
    const allowedUsers = item.allowedUsers.map((candidateUser) => {
      const user = object(candidateUser)
      if (!user || !string(user.id, 100) || !string(user.nativeUserId)
          || userIds.has(user.nativeUserId) || !nullableString(user.displayName)
          || typeof user.enabled !== 'boolean' || !timestamp(user.createdAt)
          || !timestamp(user.updatedAt)) {
        throw new Error('Channel bindings response is invalid.')
      }
      userIds.add(user.nativeUserId)
      return {
        id: user.id,
        nativeUserId: user.nativeUserId,
        displayName: user.displayName,
        enabled: user.enabled,
        createdAt: user.createdAt,
        updatedAt: user.updatedAt,
      }
    })
    return {
      id: item.id,
      accountId: item.accountId,
      accountName: item.accountName,
      channelType: item.channelType,
      agentId: item.agentId,
      agentName: item.agentName,
      conversationId: item.conversationId,
      providerId: item.providerId,
      providerName: item.providerName,
      selectedModel: item.selectedModel,
      reasoningEffort: item.reasoningEffort,
      displayName: item.displayName,
      conversationKind: item.conversationKind as ChannelBinding['conversationKind'],
      nativeScopeId: item.nativeScopeId,
      nativeConversationId: item.nativeConversationId,
      nativeThreadId: item.nativeThreadId,
      routingMode: item.routingMode as ChannelBinding['routingMode'],
      channelMode: item.channelMode as ChannelBinding['channelMode'],
      requireAgentName: item.requireAgentName,
      multiUser: item.multiUser,
      nodeRestricted: item.nodeRestricted,
      ...decodeNodeAssignment(item),
      voiceCoalescing: item.voiceCoalescing,
      voiceStopPhrases: item.voiceStopPhrases as string[],
      showThinking: item.showThinking,
      showTokenUsage: item.showTokenUsage,
      projectId: item.projectId,
      projectName: item.projectName,
      attachDiff: item.attachDiff,
      enabled: item.enabled,
      nativeAvailable: item.nativeAvailable,
      nativeAvailabilityReason: item.nativeAvailabilityReason,
      suspendedReason: item.suspendedReason ?? null,
      nativeObservedAt: item.nativeObservedAt,
      nativeConversationName: (item.nativeConversationName ?? null) as string | null,
      nativeConversationNameObservedAt: (item.nativeConversationNameObservedAt ?? null) as string | null,
      revision: item.revision,
      createdAt: item.createdAt,
      updatedAt: item.updatedAt,
      allowedUsers,
      disabledTools: item.disabledTools as string[],
      activeMemory: item.activeMemory,
      activeMemorySummarize: item.activeMemorySummarize,
      allowMemoryLookups: item.allowMemoryLookups,
      audienceThreshold: item.audienceThreshold as number | null,
    }
  })
}

/** The percentage a new Audience threshold starts at: the high-precision setting the evaluation measured. */
export const DEFAULT_AUDIENCE_THRESHOLD_PERCENT = '98'

/**
 * The typed percentage as the fraction the API takes, or the reason it cannot be saved: a number from 0.1 to 100
 * (at most one decimal place is meaningful; more is kept as typed).
 */
export function audienceThresholdFromPercent(text: string): { value: number; error: null } | { value: null; error: string } {
  const trimmed = text.trim()
  const percent = /^\d+(\.\d+)?$/.test(trimmed) ? Number(trimmed) : Number.NaN
  if (!Number.isFinite(percent) || percent < 0.1 || percent > 100)
    return { value: null, error: 'The Audience threshold must be a percentage from 0.1 to 100.' }
  return { value: Math.round(percent * 1_000) / 100_000, error: null }
}

/** A stored threshold as the percentage the form shows (98, 92.5). */
export function audienceThresholdPercent(value: number): string {
  return String(Math.round(value * 100_000) / 1_000)
}

/** An Audience threshold as the API carries it: null (off) or a finite fraction in (0, 1]. */
export function validAudienceThreshold(value: unknown): value is number | null {
  return value === null || typeof value === 'number' && Number.isFinite(value) && value > 0 && value <= 1
}

/** A built-in tool an Administrator can switch off for a binding (GET /api/channel-bindings/tools). */
export type BindingTool = { name: string; group: string; label: string }

export function decodeBindingToolCatalog(value: unknown): BindingTool[] {
  const body = object(value)
  if (!body || !Array.isArray(body.tools)) throw new Error('The binding tool list is invalid.')
  const names = new Set<string>()
  return body.tools.map((candidate) => {
    const tool = object(candidate)
    if (!tool || !string(tool.name, 100) || names.has(tool.name) || !string(tool.group, 100) || !string(tool.label, 200))
      throw new Error('The binding tool list is invalid.')
    names.add(tool.name)
    return { name: tool.name, group: tool.group, label: tool.label }
  })
}

/** The catalog's groups, in the order the server lists them. */
export function groupBindingTools(tools: BindingTool[]): { group: string; tools: BindingTool[] }[] {
  const groups = new Map<string, BindingTool[]>()
  for (const tool of tools) groups.set(tool.group, [...groups.get(tool.group) ?? [], tool])
  return [...groups].map(([group, members]) => ({ group, tools: members }))
}

/** What a save sends: switched-off tools the catalog still knows, in catalog order. */
export const bindingDisabledTools = (disabled: readonly string[], tools: BindingTool[]): string[] =>
  tools.filter((tool) => disabled.includes(tool.name)).map((tool) => tool.name)

export function bindingToolsSummary(disabled: readonly string[], tools: BindingTool[] | null): string {
  if (tools === null) return disabled.length === 0 ? 'all on' : `${disabled.length} switched off`
  const on = tools.length - bindingDisabledTools(disabled, tools).length
  return `${on} of ${tools.length} tools on`
}

// The coding projects a binding can target (GET /api/projects), reduced to what
// the bindings workspace shows and pre-fills.
export type ChannelProjectOption = {
  id: string
  name: string
  ready: boolean
  defaultAgentId: string | null
  defaultProviderId: string | null
  defaultModel: string | null
}

export function decodeChannelProjects(value: unknown): ChannelProjectOption[] {
  if (!Array.isArray(value)) throw new Error('Projects response is invalid.')
  return value.map((candidate) => {
    const item = object(candidate)
    if (!item || !string(item.id, 100) || !string(item.name, 100)
        || !['creating', 'ready'].includes(String(item.state))
        || !nullableString(item.defaultAgentId, 100) || !nullableString(item.defaultProviderId, 100)
        || !nullableString(item.defaultModel, 500)) {
      throw new Error('Projects response is invalid.')
    }
    return {
      id: item.id,
      name: item.name,
      ready: item.state === 'ready',
      defaultAgentId: item.defaultAgentId,
      defaultProviderId: item.defaultProviderId,
      defaultModel: item.defaultModel,
    }
  })
}

// Choosing a project pre-fills the project's pinned agent and provider/model
// (the binding keeps its own explicit selection, which the user can still change).
export function projectBindingDefaults(
  project: ChannelProjectOption,
  agentIds: readonly string[],
  providers: readonly { id: string; model: string }[],
): { agentId?: string; providerId?: string; model?: string; reasoningEffort?: null } {
  const defaults: { agentId?: string; providerId?: string; model?: string; reasoningEffort?: null } = {}
  if (project.defaultAgentId !== null && agentIds.includes(project.defaultAgentId))
    defaults.agentId = project.defaultAgentId
  const provider = providers.find((item) => item.id === project.defaultProviderId)
  if (provider) {
    defaults.providerId = provider.id
    defaults.model = project.defaultModel ?? provider.model
    defaults.reasoningEffort = null
  }
  return defaults
}

export function decodeChannelVoiceSession(value: unknown): ChannelVoiceSession {
  const item = object(value)
  if (!item || !['connected', 'disconnected', 'otherAdministrator'].includes(String(item.status))
      || !nullableString(item.scopeId) || !nullableString(item.conversationId)
      || !(item.joinedAt === null || timestamp(item.joinedAt))
      || !(item.participants === null || Array.isArray(item.participants))
      || Array.isArray(item.participants) && item.participants.length > 10_000
      || typeof item.mediaReady !== 'boolean'
      || !['disconnected', 'unavailable', 'publishReady', 'duplexReady']
        .includes(String(item.mediaState))
      || typeof item.canListen !== 'boolean' || typeof item.canSpeak !== 'boolean'
      || typeof item.movedFromAnotherAdministrator !== 'boolean') {
    throw new Error('Channel voice-session response is invalid.')
  }
  const participants = (item.participants ?? []).map((candidate: unknown) => {
    const participant = object(candidate)
    if (!participant || !string(participant.nativeUserId)
        || typeof participant.muted !== 'boolean'
        || typeof participant.deafened !== 'boolean'
        || typeof participant.serverMuted !== 'boolean'
        || typeof participant.serverDeafened !== 'boolean'
        || typeof participant.reconnecting !== 'boolean') {
      throw new Error('Channel voice-session response is invalid.')
    }
    return {
      nativeUserId: participant.nativeUserId,
      muted: participant.muted,
      deafened: participant.deafened,
      serverMuted: participant.serverMuted,
      serverDeafened: participant.serverDeafened,
      reconnecting: participant.reconnecting,
    }
  })
  if (item.status === 'connected'
      && (item.scopeId === null || item.conversationId === null || item.joinedAt === null)) {
    throw new Error('Channel voice-session response is invalid.')
  }
  if (item.status === 'connected'
      && (item.mediaReady !== (item.canListen || item.canSpeak)
          || item.mediaState === 'unavailable' && (item.canListen || item.canSpeak)
          || item.mediaState === 'publishReady' && (!item.canSpeak || item.canListen)
          || item.mediaState === 'duplexReady' && (!item.canListen || !item.canSpeak)
          || item.mediaState === 'disconnected')) {
    throw new Error('Channel voice-session response is invalid.')
  }
  // Neither names a room nor carries a roster: another Administrator's room stays theirs.
  if (item.status !== 'connected'
      && (item.scopeId !== null || item.conversationId !== null || item.joinedAt !== null
          || participants.length > 0
          || item.mediaReady || item.mediaState !== 'disconnected'
          || item.canListen || item.canSpeak)) {
    throw new Error('Channel voice-session response is invalid.')
  }
  return {
    status: item.status as ChannelVoiceSession['status'],
    scopeId: item.scopeId,
    conversationId: item.conversationId,
    joinedAt: item.joinedAt,
    participants,
    mediaReady: item.mediaReady,
    mediaState: item.mediaState as ChannelVoiceSession['mediaState'],
    canListen: item.canListen,
    canSpeak: item.canSpeak,
    movedFromAnotherAdministrator: item.movedFromAnotherAdministrator,
  }
}

/** Whether the bot is in this binding's own room (the only session the server reports to it). */
export function bindingVoiceJoined(session: ChannelVoiceSession | null,
  binding: Pick<ChannelBinding, 'nativeScopeId' | 'nativeConversationId'>): session is ChannelVoiceSession {
  return session?.status === 'connected' && session.scopeId === binding.nativeScopeId
    && session.conversationId === binding.nativeConversationId
}

/** The voice-session line of a voice binding's details. */
export function bindingVoiceSummary(session: ChannelVoiceSession,
  binding: Pick<ChannelBinding, 'nativeScopeId' | 'nativeConversationId'>): string {
  if (session.status === 'otherAdministrator') return 'in use in another Administrator’s room'
  if (!bindingVoiceJoined(session, binding)) return 'not joined'
  const count = session.participants.length
  return `joined · ${count} participant${count === 1 ? '' : 's'} · ${session.canListen && session.canSpeak
    ? 'duplex media ready' : session.canSpeak ? 'speech output only; voice_listen not granted' : 'media unavailable'}`
}

export function decodeChannelConversationRotation(
  value: unknown,
): ChannelConversationRotation {
  const item = object(value)
  if (!item || !string(item.bindingId, 100) || !string(item.agentId, 100)
      || !string(item.previousConversationId, 100)
      || !string(item.conversationId, 100) || !integer(item.bindingRevision)
      || typeof item.replayed !== 'boolean' || !timestamp(item.createdAt)) {
    throw new Error('Channel conversation rotation response is invalid.')
  }
  return {
    bindingId: item.bindingId,
    agentId: item.agentId,
    previousConversationId: item.previousConversationId,
    conversationId: item.conversationId,
    bindingRevision: item.bindingRevision,
    replayed: item.replayed,
    createdAt: item.createdAt,
  }
}

export function parseAllowedUsers(value: string): AllowedUserDraft[] {
  const users: AllowedUserDraft[] = []
  const ids = new Set<string>()
  for (const [index, source] of value.split('\n').entries()) {
    const line = source.trim()
    if (!line) continue
    const separator = line.indexOf('|')
    const nativeUserId = (separator < 0 ? line : line.slice(0, separator)).trim()
    const displayName = separator < 0 ? null : line.slice(separator + 1).trim() || null
    if (!nativeUserId || nativeUserId.length > 500 || (displayName?.length ?? 0) > 500)
      throw new Error(`Allowed user line ${index + 1} is invalid.`)
    if (ids.has(nativeUserId))
      throw new Error(`Allowed user ID '${nativeUserId}' is repeated.`)
    ids.add(nativeUserId)
    users.push({ nativeUserId, displayName, enabled: true })
  }
  if (users.length > 1_000) throw new Error('No more than 1,000 allowed users may be configured.')
  return users
}

export function formatAllowedUsers(users: ChannelAllowedUser[]): string {
  return users.filter((user) => user.enabled).map((user) => user.displayName
    ? `${user.nativeUserId} | ${user.displayName}`
    : user.nativeUserId).join('\n')
}

export const accountAuthenticationReady = (account: ChannelAccount): boolean =>
  account.authenticationState === 'notRequired' || account.authenticationState === 'authenticated'

export const pluginSupportsInboundKind = (
  plugin: ChannelPluginDescriptor,
  kind: 'direct' | 'group',
): boolean => plugin.capabilityNames.includes('inboundText')
  && plugin.capabilityNames.includes(kind === 'direct'
    ? 'inboundDirectMessages'
    : 'inboundGroupMessages')

// Voice stop words (docs/channels.md#voice-stop-word). The server validates and normalizes them; this mirrors its rules
// and messages (ChannelVoiceStopWord) so the form refuses an entry before saving.
export const DEFAULT_VOICE_STOP_PHRASES: readonly string[] = ['stop']
export const MAX_VOICE_STOP_PHRASES = 16
export const MAX_VOICE_STOP_PHRASE_WORDS = 4
export const MAX_VOICE_STOP_PHRASE_CHARACTERS = 40
const STOP_PHRASE_FILLERS = ['hey', 'ok', 'okay', 'please', 'it', 'that', 'now', 'talking', 'playing']
const stopWordCharacter = /^[\p{L}\p{Nd}\p{Mn}\p{Mc}]$/u
// .NET's whitespace (Rune.IsWhiteSpace, string.Trim): Unicode White_Space, which has U+0085 and not U+FEFF, unlike JS \s.
const stopWhiteSpace = /^\p{White_Space}$/u
const trimStopWhiteSpace = (text: string) => text.replace(/^\p{White_Space}+|\p{White_Space}+$/gu, '')

/** Lower-case words as the server tokenizes transcripts: letters, digits and marks, apostrophes inside a word (as '). */
export function voiceStopTokens(text: string): string[] {
  const tokens: string[] = []
  let word = ''
  for (const character of text.normalize('NFC')) {
    if (stopWordCharacter.test(character)) word += character.toLowerCase()
    else if ((character === "'" || character === '\u2019') && word) word += "'"
    else if (word) {
      tokens.push(word.replace(/'+$/u, ''))
      word = ''
    }
  }
  if (word) tokens.push(word.replace(/'+$/u, ''))
  return tokens
}

const containsWords = (tokens: string[], words: string[]) => words.length > 0
  && tokens.some((_, index) => words.every((word, offset) => tokens[index + offset] === word))

/** The list to save, normalized and de-duplicated in order; throws the server's message for the first invalid entry. */
export function normalizeVoiceStopPhrases(entries: readonly string[], agentName: string): string[] {
  if (entries.length === 0) throw new Error('A voice binding needs at least one stop word.')
  if (entries.length > MAX_VOICE_STOP_PHRASES) throw new Error(`At most ${MAX_VOICE_STOP_PHRASES} stop words can be set.`)
  const name = voiceStopTokens(agentName)
  const phrases: string[] = []
  entries.forEach((entry, index) => {
    const number = index + 1
    const text = trimStopWhiteSpace(entry)
    if (!text) throw new Error(`Stop word ${number} is empty.`)
    const tooLong = `Stop word ${number} must be at most ${MAX_VOICE_STOP_PHRASE_CHARACTERS} characters.`
    if (text.length > MAX_VOICE_STOP_PHRASE_CHARACTERS * 4) throw new Error(tooLong)
    for (const character of text.normalize('NFC'))
      if (!stopWordCharacter.test(character) && !stopWhiteSpace.test(character) && character !== "'" && character !== '\u2019')
        throw new Error(`Stop word ${number} may contain only letters, digits, apostrophes and spaces.`)
    const words = voiceStopTokens(text)
    if (words.length === 0) throw new Error(`Stop word ${number} is empty.`)
    if (words.length > MAX_VOICE_STOP_PHRASE_WORDS) throw new Error(`Stop word ${number} must be at most ${MAX_VOICE_STOP_PHRASE_WORDS} words.`)
    if (words.every((word) => STOP_PHRASE_FILLERS.includes(word)))
      throw new Error(`Stop word ${number} needs a word other than ${STOP_PHRASE_FILLERS.slice(0, -1).join(', ')} and ${STOP_PHRASE_FILLERS.at(-1)}.`)
    const phrase = words.join(' ')
    if ([...phrase].length > MAX_VOICE_STOP_PHRASE_CHARACTERS) throw new Error(tooLong)
    if (!phrases.includes(phrase)) phrases.push(phrase)
  })
  // After every entry's own checks, as the server checks the name once it has read the agent.
  const named = entries.findIndex((entry) => containsWords(voiceStopTokens(entry), name))
  if (named >= 0) throw new Error(`Stop word ${named + 1} must not contain the agent\u2019s name.`)
  return phrases
}

/** One failed piece of work behind the Channels page's counts (GET /api/channel-accounts/{id}/failures). No message text. */
export type ChannelFailure = {
  id: string
  direction: 'inbound' | 'outbound'
  status: string
  reason: string | null
  detail: string | null
  at: string
  bindingName: string | null
}

export function decodeChannelFailures(value: unknown): { failures: ChannelFailure[]; limit: number; total: number } {
  const body = object(value)
  if (!body || !Array.isArray(body.failures) || body.failures.length > 500 || !integer(body.limit) || !integer(body.total)
      || body.total < body.failures.length)
    throw new Error('Channel failures are invalid.')
  return { limit: body.limit, total: body.total, failures: body.failures.map((entry): ChannelFailure => {
    const item = object(entry)
    if (!item || !string(item.id, 100) || (item.direction !== 'inbound' && item.direction !== 'outbound') || !string(item.status, 50)
        || !nullableString(item.reason, 100) || !(item.detail === null || typeof item.detail === 'string' && item.detail.length <= 1_000)
        || !timestamp(item.at) || !nullableString(item.bindingName, 200))
      throw new Error('Channel failures are invalid.')
    return { id: item.id, direction: item.direction, status: item.status, reason: item.reason, detail: item.detail || null, at: item.at,
      bindingName: item.bindingName }
  }) }
}

/** What happened, in words: a message Harness could not process, or a reply Cloak refused, that failed, or whose delivery is unknown. */
export const channelFailureSummary = (failure: ChannelFailure): string => failure.direction === 'inbound'
  ? `A message could not be processed${failure.reason ? ` (${failure.reason.replaceAll('_', ' ')})` : ''}`
  : failure.status === 'indeterminate' ? 'A reply may not have been delivered (no confirmation)'
    : failure.status === 'rejected' ? 'A reply was refused by the channel' : 'A reply could not be sent'

/** How current a binding's channel name is (`GET /api/channel-bindings/{id}/channel-name`). */
export type BindingChannelName = { name: string | null; observedAt: string | null; state: 'current' | 'offline' | 'unlisted' | 'none' }
/** A channel-name read in the page: its answer, still waiting, or failed. */
export type BindingChannelNameLookup = BindingChannelName | 'checking' | 'failed'

/** The server reads Cloak again when the stored name is this old; until then opening a binding asks nothing. */
export const BINDING_CHANNEL_NAME_FRESH_MS = 60 * 60_000

export function decodeBindingChannelName(value: unknown): BindingChannelName {
  const item = object(value)
  if (!item || !nullableString(item.name, 500) || !(item.observedAt === null || timestamp(item.observedAt))
      || (item.name === null) !== (item.observedAt === null)
      || !['current', 'offline', 'unlisted', 'none'].includes(String(item.state)))
    throw new Error('Channel name response is invalid.')
  return { name: item.name, observedAt: item.observedAt as string | null, state: item.state as BindingChannelName['state'] }
}

/** Whether opening this binding should ask the server for its channel name: a server channel with no name, or one an hour old. */
export function bindingChannelNameStale(binding: Pick<ChannelBinding, 'conversationKind' | 'nativeScopeId' | 'nativeConversationNameObservedAt'>,
  now: number): boolean {
  if (binding.conversationKind !== 'group' || binding.nativeScopeId === null) return false
  const observed = binding.nativeConversationNameObservedAt === null ? Number.NaN : Date.parse(binding.nativeConversationNameObservedAt)
  return !(now - observed < BINDING_CHANNEL_NAME_FRESH_MS)
}

/**
 * The page's read for this binding, while it still describes the stored name: a later save (which stores the name its
 * own lookup found, or none for another channel) replaces an answer read before it.
 */
export function channelNameLookupFor(binding: Pick<ChannelBinding, 'id' | 'nativeConversationNameObservedAt'>,
  read: { bindingId: string; lookup: BindingChannelNameLookup } | null): BindingChannelNameLookup | null {
  if (read?.bindingId !== binding.id) return null
  return typeof read.lookup === 'object' && read.lookup.observedAt !== binding.nativeConversationNameObservedAt ? null : read.lookup
}

/**
 * Where a saved binding is, for its detail. Visible names only, never IDs (the owner's rule): the channel's name as Cloak
 * last listed it, or why there is none now with the last known one; Cloak sends no server names, so the text says so.
 * The IDs stay in the binding's Edit form, the one place an Administrator needs them. `lookup` is this page's read of
 * the name (null when none was needed: the stored name is current).
 */
export function bindingPlaceText(binding: Pick<ChannelBinding, 'displayName' | 'conversationKind' | 'nativeScopeId' | 'nativeThreadId'
  | 'nativeConversationName'>, lookup: BindingChannelNameLookup | null = null): string {
  const unnamed = (what: string) => `“${binding.displayName}” in Harness; Cloak does not send ${what} here (Edit shows the IDs)`
  if (binding.conversationKind === 'direct') return unnamed('the direct-message channel’s name')
  const known = typeof lookup === 'object' && lookup !== null ? lookup.name : binding.nativeConversationName
  const place = (name: string) => binding.nativeThreadId ? `a thread in #${name}` : `#${name}`
  const lastKnown = known === null ? '' : `; last known: ${place(known)}`
  const state = lookup === null ? known === null ? 'none' : 'current' : typeof lookup === 'object' ? lookup.state : lookup
  switch (state) {
    case 'current': if (known !== null) return `${place(known)} (Cloak does not send the server’s name)`; break
    case 'checking': return known === null ? 'Reading the channel name from Cloak…' : `${place(known)} (checking Cloak for a newer name…)`
    case 'offline': return `Channel name not available while the Cloak account is offline${lastKnown}`
    case 'unlisted': return `Cloak does not list this channel for the bot${lastKnown}`
    case 'failed': return `The channel name could not be read${lastKnown}`
  }
  return unnamed(binding.nativeThreadId ? 'the server, channel and thread names' : 'the server and channel names')
}
