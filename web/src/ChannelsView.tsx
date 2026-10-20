import { FormEvent, ReactNode, useEffect, useId, useMemo, useRef, useState } from 'react'
import { createRequestId, jsonRequest } from './appApi.ts'
import {
  accountAuthenticationReady,
  applyChannelAuthentication,
  decodeChannelAuthentication,
  decodeChannelAccounts,
  decodeChannelBindings,
  decodeChannelConversationRotation,
  decodeChannelPlugins,
  decodeChannelRuntime,
  decodeChannelVoiceSession,
  formatAllowedUsers,
  parseAllowedUsers,
  pluginSupportsInboundKind,
  type ChannelAccount,
  type ChannelBinding,
  type ChannelBindingFieldPresentation,
  type ChannelConfigurationField,
  type ChannelPluginDescriptor,
  type ChannelRuntime,
  type ChannelVoiceSession,
} from './channelManagement.ts'
import {
  decodeProviderModelCatalog,
  deriveProviderSelection,
  providerModelLabel,
  selectionForModel,
  type ProviderModelCatalog,
} from './providerSelection.ts'
import {
  providerSupportsPurpose,
  type ProviderPluginDescriptor,
  type ProviderRecord,
} from './providerRegistry.ts'
import {
  ConfirmButton,
  WorkspaceEmptyState,
  WorkspaceSurfaceHeader,
} from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { captureEditRevision, latestRequestGuard, type EditRevision } from './appState.ts'
import { pollWhileVisible, statusPollDelay } from './visiblePolling.ts'

type AgentOption = { id: string; name: string }
type Request = <T>(path: string, init?: RequestInit) => Promise<T>

type AccountDraft = {
  name: string
  type: string
  values: Record<string, string | boolean>
}

type BindingDraft = {
  displayName: string
  conversationKind: 'direct' | 'group'
  nativeScopeId: string
  nativeConversationId: string
  nativeThreadId: string
  routingMode: 'single' | 'subconversation'
  channelMode: 'text' | 'voice'
  requireAgentName: boolean
  agentId: string
  providerId: string
  model: string
  reasoningEffort: string | null
  showThinking: boolean
  showTokenUsage: boolean
  allowedUsers: string
  enabled: boolean
}

const defaultProvider = (
  providers: ProviderRecord[],
  providerPlugins: ProviderPluginDescriptor[],
): ProviderRecord | undefined => providers.find((provider) => {
  const plugin = providerPlugins.find((item) => item.type === provider.type)
  return provider.enabled && provider.isDefaultChat
    && providerSupportsPurpose(plugin, 'chat')
}) ?? providers.find((provider) => {
  const plugin = providerPlugins.find((item) => item.type === provider.type)
  return provider.enabled && providerSupportsPurpose(plugin, 'chat')
})

const emptyBinding = (
  agents: AgentOption[],
  providers: ProviderRecord[],
  providerPlugins: ProviderPluginDescriptor[],
): BindingDraft => {
  const provider = defaultProvider(providers, providerPlugins)
  return {
    displayName: '',
    conversationKind: 'group',
    nativeScopeId: '',
    nativeConversationId: '',
    nativeThreadId: '',
    routingMode: 'single',
    channelMode: 'text',
    requireAgentName: false,
    agentId: agents[0]?.id ?? '',
    providerId: provider?.id ?? '',
    model: provider?.model ?? '',
    reasoningEffort: null,
    showThinking: true,
    showTokenUsage: true,
    allowedUsers: '',
    enabled: true,
  }
}

// Runtime and voice status are polled (no push channel exists): quickly while
// an adapter is changing state or has queued work, slowly while it is settled.
const CHANNEL_ACTIVE_POLL_MS = 5_000
const CHANNEL_IDLE_POLL_MS = 30_000

const runtimeSettled = (runtime: ChannelRuntime | null): boolean => runtime !== null
  && (runtime.status === 'ready' || runtime.status === 'stopped')
  && runtime.pendingInbound === 0 && runtime.queuedOutbound === 0 && runtime.pendingMaintenance === 0

const authenticationLabels: Record<ChannelAccount['authenticationState'], string> = {
  notRequired: 'No sign-in required',
  unconfigured: 'Not authenticated',
  authenticated: 'Authenticated',
  invalid: 'Authentication invalid',
}

const bindingFieldLabel = (field: ChannelBindingFieldPresentation): string =>
  `${field.label}${field.required ? '' : ' (optional)'}`

const accountValues = (
  plugin: ChannelPluginDescriptor | undefined,
  source: Record<string, unknown> = {},
  secrets = false,
): Record<string, string | boolean> => Object.fromEntries(
  (plugin?.configurationFields ?? [])
    .filter((field) => (field.kind === 'secret') === secrets)
    .map((field) => [field.key, field.kind === 'boolean'
      ? source[field.key] === true
      : typeof source[field.key] === 'string' || typeof source[field.key] === 'number'
        ? String(source[field.key])
        : '']),
)

const configurationPayload = (
  fields: ChannelConfigurationField[],
  values: Record<string, string | boolean>,
): Record<string, unknown> => {
  const entries: [string, unknown][] = []
  for (const field of fields.filter((candidate) => candidate.kind !== 'secret')) {
    const value = values[field.key]
    if (field.kind === 'boolean') entries.push([field.key, value === true])
    else if (typeof value === 'string' && value !== '')
      entries.push([field.key, field.kind === 'integer' ? Number(value) : value])
  }
  return Object.fromEntries(entries)
}

const credentialPayload = (
  fields: ChannelConfigurationField[],
  values: Record<string, string | boolean>,
): Record<string, string> => Object.fromEntries(fields
  .filter((field) => field.kind === 'secret')
  .flatMap((field) => typeof values[field.key] === 'string' && values[field.key] !== ''
    ? [[field.key, values[field.key] as string]]
    : []))

function ConfigurationFields({
  fields,
  values,
  onChange,
}: {
  fields: ChannelConfigurationField[]
  values: Record<string, string | boolean>
  onChange: (key: string, value: string | boolean) => void
}) {
  // The wrapping label keeps the whole row clickable; explicit references keep
  // help text out of the accessible name and expose it as a description.
  const id = useId()
  return fields.map((field, index) => <label key={field.key}>
    <span id={`${id}-${index}-label`}>{field.label}{field.required ? ' *' : ''}</span>
    {field.kind === 'boolean'
      ? <input aria-describedby={field.helpText ? `${id}-${index}-help` : undefined} aria-labelledby={`${id}-${index}-label`} checked={values[field.key] === true} onChange={(event) => onChange(field.key, event.target.checked)} type="checkbox" />
      : <input
          aria-describedby={field.helpText ? `${id}-${index}-help` : undefined}
          aria-labelledby={`${id}-${index}-label`}
          autoComplete={field.kind === 'secret' ? 'new-password' : 'off'}
          maxLength={field.maximumLength ?? undefined}
          min={field.minimum ?? undefined}
          max={field.maximum ?? undefined}
          onChange={(event) => onChange(field.key, event.target.value)}
          required={field.required}
          type={field.kind === 'secret' ? 'password' : field.kind === 'integer' ? 'number' : field.kind === 'httpUrl' ? 'url' : 'text'}
          value={String(values[field.key] ?? '')}
        />}
    {field.helpText && <small id={`${id}-${index}-help`}>{field.helpText}</small>}
  </label>)
}

export function ChannelSettings({
  active,
  agents,
  children,
  onSelectAccount,
  providers,
  providerPlugins,
  request,
  onOpenConversation,
}: {
  active: boolean
  agents: AgentOption[]
  children: (view: {
    accountCount: number
    actions: ReactNode
    detail: ReactNode
    description: string
    rail: ReactNode
    title: string
  }) => ReactNode
  onSelectAccount: () => void
  providers: ProviderRecord[]
  providerPlugins: ProviderPluginDescriptor[]
  request: Request
  onOpenConversation: (agentId: string, conversationId: string) => void
}) {
  const [plugins, setPlugins] = useState<ChannelPluginDescriptor[]>([])
  const [accounts, setAccounts] = useState<ChannelAccount[]>([])
  const [bindings, setBindings] = useState<ChannelBinding[]>([])
  const [selectedAccountId, setSelectedAccountId] = useState<string | null>(null)
  const [loading, setLoading] = useState(false)
  const [mutation, setMutation] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [runtime, setRuntime] = useState<ChannelRuntime | null>(null)
  // Poll failures are reported where the polled status is shown and clear on the
  // next successful read; they never replace a mutation's error or notice.
  const [runtimeError, setRuntimeError] = useState<string | null>(null)
  const [voiceSession, setVoiceSession] = useState<ChannelVoiceSession | null>(null)
  const [voiceError, setVoiceError] = useState<string | null>(null)
  const [showAccountForm, setShowAccountForm] = useState(false)
  const [expandedAccountIds, setExpandedAccountIds] = useState<string[]>([])
  const [accountDraft, setAccountDraft] = useState<AccountDraft>({ name: '', type: '', values: {} })
  const [credentialValues, setCredentialValues] = useState<Record<string, string | boolean>>({})
  const [voiceFollowTargetUserId, setVoiceFollowTargetUserId] = useState('')
  const [bindingEditRevision, setBindingEditRevision] = useState<EditRevision | null>(null)
  const editingBindingId = bindingEditRevision?.id ?? null
  const [pendingBindingId, setPendingBindingId] = useState<string | null>(null)
  const [showBindingForm, setShowBindingForm] = useState(false)
  const bindingReturnFocusRef = useRef<HTMLElement | null>(null)
  const bindingEditorGenerationRef = useRef(0)
  const [bindingDraft, setBindingDraft] = useState<BindingDraft>(() =>
    emptyBinding(agents, providers, providerPlugins))
  const [providerCatalog, setProviderCatalog] = useState<ProviderModelCatalog | null>(null)
  const [providerCatalogLoading, setProviderCatalogLoading] = useState(false)
  const [providerCatalogError, setProviderCatalogError] = useState<string | null>(null)
  const loadGenerationRef = useRef(0)

  async function load(signal?: AbortSignal) {
    const isCurrent = latestRequestGuard(loadGenerationRef, signal)
    setLoading(true)
    setError(null)
    try {
      const init = signal ? { signal } : undefined
      const [pluginValue, accountValue, bindingValue] = await Promise.all([
        request<unknown>('/api/channel-plugins', init),
        request<unknown>('/api/channel-accounts', init),
        request<unknown>('/api/channel-bindings', init),
      ])
      if (!isCurrent()) return
      const nextPlugins = decodeChannelPlugins(pluginValue)
      const nextAccounts = decodeChannelAccounts(accountValue)
      const nextBindings = decodeChannelBindings(bindingValue)
      setPlugins(nextPlugins)
      setAccounts((current) => {
        const byId = new Map(current.map((account) => [account.id, account]))
        return nextAccounts.map((account) => {
          const existing = byId.get(account.id)
          return existing && existing.revision > account.revision ? existing : account
        })
      })
      setBindings(nextBindings)
      setSelectedAccountId((current) => nextAccounts.some((account) => account.id === current)
        ? current
        : nextAccounts[0]?.id ?? null)
      if (!accountDraft.type && nextPlugins[0]) {
        setAccountDraft({
          name: '',
          type: nextPlugins[0].type,
          values: accountValues(nextPlugins[0]),
        })
      }
    } catch (reason) {
      if (isCurrent())
        setError(reason instanceof Error ? reason.message : 'Channels could not be loaded.')
    } finally {
      if (isCurrent()) setLoading(false)
    }
  }

  useEffect(() => {
    if (!active) return
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [active])

  useEffect(() => {
    setExpandedAccountIds((current) => {
      const next = current.filter((id) => accounts.some((account) => account.id === id))
      return next.length === current.length ? current : next
    })
  }, [accounts])

  const selectedAccount = accounts.find((account) => account.id === selectedAccountId) ?? null
  const selectedPlugin = plugins.find((plugin) => plugin.type === selectedAccount?.type)
  const bindingsByAccount = useMemo(() => {
    const grouped = new Map<string, ChannelBinding[]>()
    for (const binding of bindings) {
      const accountBindings = grouped.get(binding.accountId)
      if (accountBindings) accountBindings.push(binding)
      else grouped.set(binding.accountId, [binding])
    }
    return grouped
  }, [bindings])
  const selectedBindings = selectedAccountId
    ? bindingsByAccount.get(selectedAccountId) ?? []
    : []
  const voiceBindingId = selectedBindings.find((binding) => binding.channelMode === 'voice')?.id ?? null
  const voiceConnected = voiceSession?.status === 'connected'
  const draftPlugin = plugins.find((plugin) => plugin.type === accountDraft.type)
  const supportsAuthentication = selectedPlugin?.capabilityNames.includes('authentication') === true
  const credentialFields = selectedPlugin?.configurationFields.filter((field) => field.kind === 'secret') ?? []
  const supportedKinds = useMemo(() => selectedPlugin
    ? (['direct', 'group'] as const).filter((kind) =>
      (pluginSupportsInboundKind(selectedPlugin, kind)
        || kind === 'group' && selectedPlugin.capabilityNames.includes('voiceControl'))
      && selectedPlugin.bindingPresentation?.[kind] != null)
    : [], [selectedPlugin])
  const bindingPresentation = selectedPlugin?.bindingPresentation ?? null
  const activeBindingKind = bindingPresentation?.[bindingDraft.conversationKind] ?? null
  const supportsTextForActiveKind = selectedPlugin
    ? pluginSupportsInboundKind(selectedPlugin, bindingDraft.conversationKind) : false
  const supportsSubconversations = supportsTextForActiveKind
    && activeBindingKind?.subconversations != null
  const supportsVoice = selectedPlugin?.capabilityNames.includes('voiceControl') === true
  const supportsRichResponses = selectedPlugin?.capabilityNames
    .includes('outboundRichMessages') === true
  const eligibleProviders = useMemo(() => providers.filter((provider) => {
    const plugin = providerPlugins.find((item) => item.type === provider.type)
    return provider.enabled && providerSupportsPurpose(plugin, 'chat')
  }), [providerPlugins, providers])
  const selectedProviderModel = providerCatalog?.providerId === bindingDraft.providerId
    && providerCatalog.availability === 'available'
    ? providerCatalog.models.find((model) => model.id === bindingDraft.model) ?? null
    : null
  const selectedReasoningEfforts = selectedProviderModel?.supportedReasoningEfforts ?? null
  const providerSelectionReady = Boolean(
    bindingDraft.providerId
    && selectedProviderModel
    && (bindingDraft.reasoningEffort === null
      || selectedReasoningEfforts?.includes(bindingDraft.reasoningEffort)))
  const canBind = Boolean(selectedAccount?.enabled
    && accountAuthenticationReady(selectedAccount)
    && selectedPlugin
    && bindingPresentation
    && eligibleProviders.length > 0
    && supportedKinds.length > 0)

  useEffect(() => {
    bindingEditorGenerationRef.current += 1
    setCredentialValues(accountValues(selectedPlugin, {}, true))
    setRuntime(null)
    setRuntimeError(null)
    setVoiceSession(null)
    setVoiceError(null)
    setShowBindingForm(false)
    setBindingEditRevision(null)
    setBindingDraft(emptyBinding(agents, providers, providerPlugins))
  }, [selectedAccountId, selectedPlugin?.type])

  useEffect(() => {
    if (!pendingBindingId) return
    const binding = bindings.find((candidate) => candidate.id === pendingBindingId)
    if (!binding) { setPendingBindingId(null); return }
    if (binding.accountId !== selectedAccountId) return
    setPendingBindingId(null)
    openEditBinding(binding)
  }, [bindings, pendingBindingId, selectedAccountId])

  useEffect(() => {
    setVoiceFollowTargetUserId(selectedAccount?.voiceFollowTargetUserId ?? '')
  }, [selectedAccountId, selectedAccount?.voiceFollowTargetUserId])

  useEffect(() => {
    if (!showBindingForm || !bindingDraft.providerId) {
      setProviderCatalog(null)
      setProviderCatalogLoading(false)
      setProviderCatalogError(null)
      return
    }
    const providerId = bindingDraft.providerId
    const model = bindingDraft.model
    const controller = new AbortController()
    setProviderCatalog(null)
    setProviderCatalogLoading(true)
    setProviderCatalogError(null)
    void request<unknown>(
      `/api/providers/${encodeURIComponent(providerId)}/models${model ? `?model=${encodeURIComponent(model)}` : ''}`,
      { signal: controller.signal },
    ).then(decodeProviderModelCatalog).then((catalog) => {
      if (controller.signal.aborted || catalog.providerId !== providerId) return
      setProviderCatalog(catalog)
      if (catalog.availability !== 'available') {
        setProviderCatalogError(catalog.error ?? 'Provider models are unavailable.')
        return
      }
      setBindingDraft((current) => {
        if (current.providerId !== providerId || current.model !== model) return current
        const selection = deriveProviderSelection(catalog, {
          providerId,
          model: current.model,
          reasoningEffort: current.reasoningEffort,
        })
        return selection ? { ...current, ...selection } : current
      })
    }).catch((reason) => {
      if (!controller.signal.aborted) {
        setProviderCatalogError(reason instanceof Error
          ? reason.message
          : 'Provider models could not be loaded.')
      }
    }).finally(() => {
      if (!controller.signal.aborted) setProviderCatalogLoading(false)
    })
    return () => controller.abort()
  }, [showBindingForm, bindingDraft.providerId, bindingDraft.model, request])

  useEffect(() => {
    if (!active || !selectedAccountId) return
    const controller = new AbortController()
    let latest: ChannelRuntime | null = null
    const refresh = async () => {
      try {
        const value = decodeChannelRuntime(await request<unknown>(
          `/api/channel-accounts/${encodeURIComponent(selectedAccountId)}/runtime`,
          { signal: controller.signal },
        ))
        if (!controller.signal.aborted && value.accountId === selectedAccountId) {
          latest = value
          setRuntime(value)
          setRuntimeError(null)
        }
      } catch (reason) {
        latest = null
        if (!controller.signal.aborted) setRuntimeError(reason instanceof Error
          ? reason.message
          : 'Channel runtime status could not be refreshed.')
      }
    }
    pollWhileVisible(refresh, () => statusPollDelay({ active: !runtimeSettled(latest), now: Date.now(),
      activeMs: CHANNEL_ACTIVE_POLL_MS, idleMs: CHANNEL_IDLE_POLL_MS }), controller.signal)
    return () => controller.abort()
  }, [active, request, selectedAccountId, selectedAccount?.revision])

  useEffect(() => {
    if (!active || !voiceBindingId) { setVoiceSession(null); setVoiceError(null); return }
    const controller = new AbortController()
    const refresh = async () => {
      try {
        const value = decodeChannelVoiceSession(await request<unknown>(
          `/api/channel-bindings/${encodeURIComponent(voiceBindingId)}/voice`,
          { signal: controller.signal },
        ))
        if (!controller.signal.aborted) {
          setVoiceSession(value)
          setVoiceError(null)
        }
      } catch (reason) {
        if (!controller.signal.aborted) setVoiceError(reason instanceof Error
          ? reason.message : 'Voice session status could not be refreshed.')
      }
    }
    // A join/leave (from a poll or a control) restarts polling at the new cadence.
    pollWhileVisible(refresh, () => statusPollDelay({ active: voiceConnected, now: Date.now(),
      activeMs: CHANNEL_ACTIVE_POLL_MS, idleMs: CHANNEL_IDLE_POLL_MS }), controller.signal)
    return () => controller.abort()
  }, [active, request, voiceBindingId, voiceConnected])

  useEffect(() => {
    // Reading authentication probes the adapter. Probe once per selected account
    // and activation, not on every list reload that rebuilds plugin descriptors.
    if (!active || !selectedAccountId || !supportsAuthentication) return
    const controller = new AbortController()
    void request<unknown>(
      `/api/channel-accounts/${encodeURIComponent(selectedAccountId)}/authentication`,
      { signal: controller.signal },
    )
      .then(decodeChannelAuthentication)
      .then(async (authentication) => {
        if (controller.signal.aborted || authentication.accountId !== selectedAccountId) return
        if (authentication.revision > (selectedAccount?.revision ?? -1)) {
          await load(controller.signal)
          return
        }
        setAccounts((current) => current.map((account) => applyChannelAuthentication(account, authentication)))
      })
      .catch((reason) => {
        if (!controller.signal.aborted) setError(reason instanceof Error
          ? reason.message
          : 'Channel authentication status could not be refreshed.')
      })
    return () => controller.abort()
  }, [active, request, selectedAccountId, supportsAuthentication])

  async function mutate(action: () => Promise<void>, success: string) {
    if (mutation) return
    loadGenerationRef.current += 1
    setMutation(true)
    setError(null)
    setNotice(null)
    try {
      await action()
      await load()
      setNotice(success)
    } catch (reason) {
      const message = reason instanceof Error
        ? reason.message
        : 'Channel configuration could not be saved.'
      await load()
      setError(message)
    } finally {
      setMutation(false)
    }
  }

  function selectDraftPlugin(type: string) {
    const plugin = plugins.find((candidate) => candidate.type === type)
    setAccountDraft({ ...accountDraft, type, values: accountValues(plugin) })
  }

  function saveAccount(event: FormEvent) {
    event.preventDefault()
    if (!draftPlugin) return
    void mutate(async () => {
      const created = decodeChannelAccounts([await request<unknown>('/api/channel-accounts', jsonRequest({
        name: accountDraft.name,
        type: accountDraft.type,
        configuration: configurationPayload(draftPlugin.configurationFields, accountDraft.values),
      }, 'POST'))])[0]
      if (!created) throw new Error('Channel account creation returned no account.')
      setSelectedAccountId(created.id)
      onSelectAccount()
      setShowAccountForm(false)
      window.requestAnimationFrame(() => document.getElementById('channel-account-toggle')?.focus())
      setAccountDraft({ name: '', type: draftPlugin.type, values: accountValues(draftPlugin) })
    }, draftPlugin.capabilityNames.includes('authentication')
      ? 'Channel account created. Configure authentication before enabling it.'
      : 'Channel account created. Enable it before adding routing.')
  }

  function configureAuthentication(event: FormEvent) {
    event.preventDefault()
    if (!selectedAccount || !selectedPlugin) return
    void mutate(async () => {
      await request(`/api/channel-accounts/${encodeURIComponent(selectedAccount.id)}/authentication`, jsonRequest({
        credentials: credentialPayload(selectedPlugin.configurationFields, credentialValues),
      }, 'PUT'))
    }, 'Channel authentication verified. You may now enable the account.')
      .finally(() => setCredentialValues(accountValues(selectedPlugin, {}, true)))
  }

  function setAccountEnabled(enabled: boolean) {
    if (!selectedAccount || !selectedPlugin) return
    void mutate(async () => {
      await request(`/api/channel-accounts/${encodeURIComponent(selectedAccount.id)}`, jsonRequest({
        name: selectedAccount.name,
        configuration: selectedAccount.configuration,
        enabled,
        expectedRevision: selectedAccount.revision,
      }, 'PUT'))
    }, enabled ? 'Channel account enabled.' : 'Channel account disabled.')
  }

  function clearAuthentication() {
    if (!selectedAccount) return
    void mutate(async () => {
      await request(`/api/channel-accounts/${encodeURIComponent(selectedAccount.id)}/authentication`, {
        method: 'DELETE',
      })
    }, 'Channel authentication cleared and account disabled.')
  }

  function saveVoiceFollowTarget(event: FormEvent) {
    event.preventDefault()
    if (!selectedAccount || selectedAccount.type !== 'cloak') return
    const userId = voiceFollowTargetUserId.trim() || null
    void mutate(async () => {
      await request(
        `/api/channel-accounts/${encodeURIComponent(selectedAccount.id)}/voice-follow-target`,
        jsonRequest({ userId, expectedRevision: selectedAccount.revision }, 'PUT'))
    }, userId
      ? 'Cloak voice follow target saved.'
      : 'Cloak voice following disabled.')
  }

  function deleteAccount() {
    if (!selectedAccount) return
    void mutate(async () => {
      await request(`/api/channel-accounts/${encodeURIComponent(selectedAccount.id)}`, { method: 'DELETE' })
      setSelectedAccountId(null)
    }, 'Channel account and its routing bindings deleted.')
  }

  function openNewBinding() {
    bindingEditorGenerationRef.current += 1
    bindingReturnFocusRef.current = document.activeElement instanceof HTMLElement
      ? document.activeElement
      : null
    const conversationKind = supportedKinds[0] ?? 'group'
    const startsAsVoice = conversationKind === 'group' && supportsVoice
      && selectedPlugin != null
      && !pluginSupportsInboundKind(selectedPlugin, conversationKind)
    setBindingEditRevision(null)
    setBindingDraft({
      ...emptyBinding(agents, providers, providerPlugins),
      conversationKind,
      channelMode: startsAsVoice ? 'voice' : 'text',
    })
    setShowBindingForm(true)
    window.requestAnimationFrame(() => document.getElementById('channel-binding-name')?.focus())
  }

  function openEditBinding(binding: ChannelBinding) {
    bindingEditorGenerationRef.current += 1
    bindingReturnFocusRef.current = document.activeElement instanceof HTMLElement
      ? document.activeElement
      : null
    setBindingEditRevision(captureEditRevision(binding))
    setBindingDraft({
      displayName: binding.displayName,
      conversationKind: binding.conversationKind,
      nativeScopeId: binding.nativeScopeId ?? '',
      nativeConversationId: binding.nativeConversationId,
      nativeThreadId: binding.nativeThreadId ?? '',
      routingMode: binding.routingMode,
      channelMode: binding.channelMode,
      requireAgentName: binding.requireAgentName,
      agentId: binding.agentId,
      providerId: binding.providerId,
      model: binding.selectedModel,
      reasoningEffort: binding.reasoningEffort,
      showThinking: binding.showThinking,
      showTokenUsage: binding.showTokenUsage,
      allowedUsers: formatAllowedUsers(binding.allowedUsers),
      enabled: binding.enabled,
    })
    setShowBindingForm(true)
    window.requestAnimationFrame(() => document.getElementById('channel-binding-name')?.focus())
  }

  function closeBindingForm() {
    bindingEditorGenerationRef.current += 1
    const returnFocus = bindingReturnFocusRef.current
    bindingReturnFocusRef.current = null
    setShowBindingForm(false)
    setBindingEditRevision(null)
    window.requestAnimationFrame(() => {
      if (returnFocus?.isConnected) returnFocus.focus()
    })
  }

  function setBindingConversationKind(conversationKind: 'direct' | 'group') {
    const kind = bindingPresentation?.[conversationKind]
    const supportsText = selectedPlugin
      ? pluginSupportsInboundKind(selectedPlugin, conversationKind) : false
    const channelMode = conversationKind === 'group' && !supportsText && supportsVoice
      ? 'voice' : 'text'
    setBindingDraft({
      ...bindingDraft,
      conversationKind,
      routingMode: conversationKind === 'group' && kind?.subconversations
        ? bindingDraft.routingMode : 'single',
      channelMode,
      requireAgentName: channelMode === 'voice' && bindingDraft.requireAgentName,
      nativeScopeId: kind?.scopeId ? bindingDraft.nativeScopeId : '',
      nativeConversationId: '',
      nativeThreadId: kind?.threadId ? bindingDraft.nativeThreadId : '',
    })
  }

  function setChannelFormat(value: 'text' | 'forum' | 'voice') {
    setBindingDraft({
      ...bindingDraft,
      conversationKind: value === 'voice' ? 'group' : bindingDraft.conversationKind,
      channelMode: value === 'voice' ? 'voice' : 'text',
      requireAgentName: value === 'voice' && bindingDraft.requireAgentName,
      routingMode: value === 'forum' ? 'subconversation' : 'single',
      nativeThreadId: '',
    })
  }

  function setBindingProvider(providerId: string) {
    const provider = eligibleProviders.find((item) => item.id === providerId)
    if (!provider) return
    setBindingDraft({
      ...bindingDraft,
      providerId: provider.id,
      model: provider.model,
      reasoningEffort: null,
    })
  }

  function setBindingModel(modelId: string) {
    if (!providerCatalog) return
    const selection = selectionForModel(providerCatalog, modelId)
    if (selection) setBindingDraft({ ...bindingDraft, ...selection })
  }

  function saveBinding(event: FormEvent) {
    event.preventDefault()
    if (!selectedAccount) return
    const editing = bindingEditRevision
    const editorGeneration = bindingEditorGenerationRef.current
    let allowedUsers
    try {
      allowedUsers = parseAllowedUsers(bindingDraft.allowedUsers)
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Allowed users are invalid.')
      return
    }
    void mutate(async () => {
      const body = {
        accountId: selectedAccount.id,
        agentId: bindingDraft.agentId,
        displayName: bindingDraft.displayName,
        conversationKind: bindingDraft.conversationKind,
        nativeScopeId: bindingDraft.nativeScopeId || null,
        nativeConversationId: bindingDraft.nativeConversationId,
        nativeThreadId: bindingDraft.nativeThreadId || null,
        ...(bindingPresentation?.discoverTopology ? {} : {
          routingMode: bindingDraft.routingMode,
          channelMode: bindingDraft.channelMode,
        }),
        enabled: bindingDraft.enabled,
        allowedUsers,
        providerId: bindingDraft.providerId,
        model: bindingDraft.model,
        reasoningEffort: bindingDraft.reasoningEffort,
        showThinking: bindingDraft.showThinking,
        showTokenUsage: bindingDraft.showTokenUsage,
        requireAgentName: bindingDraft.channelMode === 'voice' && bindingDraft.requireAgentName,
        expectedRevision: editing?.revision ?? null,
      }
      await request(editing
        ? `/api/channel-bindings/${encodeURIComponent(editing.id)}`
        : '/api/channel-bindings', jsonRequest(body, editing ? 'PUT' : 'POST'))
      if (editorGeneration === bindingEditorGenerationRef.current) closeBindingForm()
    }, editing ? 'Channel binding updated.' : 'Channel binding created.')
  }

  function deleteBinding(binding: ChannelBinding) {
    void mutate(async () => {
      await request(`/api/channel-bindings/${encodeURIComponent(binding.id)}`, { method: 'DELETE' })
    }, 'Channel binding removed; its Harness transcripts were preserved.')
  }

  function controlVoice(binding: ChannelBinding, operation: 'join' | 'leave') {
    void mutate(async () => {
      const value = await request<unknown>(
        `/api/channel-bindings/${encodeURIComponent(binding.id)}/voice/${operation}`,
        { method: 'POST' },
      )
      setVoiceSession(decodeChannelVoiceSession(value))
    }, operation === 'join'
      ? 'Joined the voice channel.'
      : 'Left the voice channel.')
  }

  function startFreshConversation(binding: ChannelBinding) {
    void mutate(async () => {
      const rotation = decodeChannelConversationRotation(await request<unknown>(
        `/api/channel-bindings/${encodeURIComponent(binding.id)}/conversation`,
        jsonRequest({
          requestId: createRequestId(),
          expectedRevision: binding.revision,
        }, 'POST'),
      ))
      if (rotation.bindingId !== binding.id || rotation.agentId !== binding.agentId)
        throw new Error('Fresh channel conversation returned an unexpected binding.')
    }, 'Fresh Harness conversation started. The previous transcript remains available in Chat.')
  }

  const toggleAccountForm = () => {
    const opening = !showAccountForm
    setShowAccountForm(opening)
    window.requestAnimationFrame(() => document.getElementById(opening
      ? 'channel-account-name'
      : 'channel-account-toggle')?.focus())
  }

  const rail = <>
    <button aria-controls="channel-account-panel" aria-expanded={showAccountForm} className="rail-action" disabled={plugins.length === 0 || mutation} id="channel-account-toggle" onClick={toggleAccountForm} type="button">
      <span className="rail-action-icon" aria-hidden="true">+</span>
      <span><strong>Add account</strong><small>Connect an adapter identity</small></span>
      <span className="row-arrow" aria-hidden="true">{showAccountForm ? '−' : '›'}</span>
    </button>
    <div className="rail-form" hidden={!showAccountForm} id="channel-account-panel">
      {draftPlugin && <form className={workspaceClasses.form} onSubmit={saveAccount}>
        <label><span>Name</span><input id="channel-account-name" maxLength={100} onChange={(event) => setAccountDraft({ ...accountDraft, name: event.target.value })} required value={accountDraft.name} /></label>
        <label><span>Adapter</span><select onChange={(event) => selectDraftPlugin(event.target.value)} value={accountDraft.type}>{plugins.map((plugin) => <option key={plugin.type} value={plugin.type}>{plugin.displayName}</option>)}</select></label>
        <ConfigurationFields fields={draftPlugin.configurationFields.filter((field) => field.kind !== 'secret')} values={accountDraft.values} onChange={(key, value) => setAccountDraft({ ...accountDraft, values: { ...accountDraft.values, [key]: value } })} />
        <button disabled={mutation} type="submit">Create account</button>
      </form>}
    </div>
    <div className="provider-rail-list settings-registry-list" aria-busy={loading}>
      {loading && accounts.length === 0 && <p className="muted" role="status">Loading channel accounts…</p>}
      {accounts.map((account) => {
        const accountBindings = bindingsByAccount.get(account.id) ?? []
        const expanded = expandedAccountIds.includes(account.id)
        const bindingsId = `channel-account-bindings-${account.id}`
        return <article className={`provider-rail-card channel-account-card ${account.id === selectedAccountId ? 'selected' : ''}`} key={account.id}>
          <div className="channel-account-card-heading">
            <button aria-current={account.id === selectedAccountId ? 'true' : undefined} className="provider-card-select" disabled={mutation} onClick={() => {
              setSelectedAccountId(account.id)
              onSelectAccount()
            }} type="button">
              <span><strong>{account.name}</strong><small>{plugins.find((plugin) => plugin.type === account.type)?.displayName ?? account.type} · {authenticationLabels[account.authenticationState]}</small></span>
              <span className={`status-chip ${account.enabled ? 'reachable' : 'unavailable'}`}>{account.enabled ? 'enabled' : 'disabled'}</span>
            </button>
            <button aria-controls={bindingsId} aria-expanded={expanded} aria-label={`Bindings for ${account.name}`} className="channel-account-disclosure" onClick={() => setExpandedAccountIds((current) => current.includes(account.id)
              ? current.filter((id) => id !== account.id)
              : [...current, account.id])} type="button">
              <span className="row-arrow" aria-hidden="true">›</span>
            </button>
          </div>
          <div className="provider-badges">
            <span>{account.bindingCount} {account.bindingCount === 1 ? 'binding' : 'bindings'}</span>
          </div>
          <div className="channel-account-bindings" hidden={!expanded} id={bindingsId}>
            {accountBindings.map((binding) => <button aria-label={`Edit binding ${binding.displayName}`} disabled={mutation} key={binding.id} onClick={() => {
              if (account.id === selectedAccountId) openEditBinding(binding)
              else {
                setPendingBindingId(binding.id)
                setSelectedAccountId(account.id)
              }
              onSelectAccount()
            }} type="button">
              <span><strong>{binding.displayName}</strong><small>{binding.channelMode === 'voice' ? 'Voice' : binding.routingMode === 'subconversation' ? 'Sub-conversations' : binding.conversationKind === 'group' ? 'Group' : 'Direct'} · {binding.agentName}</small></span>
              <span className={`status-chip ${binding.enabled && binding.nativeAvailable ? 'reachable' : 'unavailable'}`}>{binding.enabled ? binding.nativeAvailable ? 'ready' : 'unavailable' : 'disabled'}</span>
            </button>)}
            {accountBindings.length === 0 && <p className="muted">No bindings yet.</p>}
          </div>
        </article>
      })}
      {!loading && plugins.length === 0 && <p className="muted">No channel adapters installed.</p>}
      {!loading && plugins.length > 0 && accounts.length === 0 && <p className="muted">No channel accounts registered.</p>}
    </div>
  </>

  const actions = selectedAccount ? <>
    <button aria-label={`${selectedAccount.enabled ? 'Disable' : 'Enable'} ${selectedAccount.name}`} disabled={mutation || !selectedAccount.enabled && !accountAuthenticationReady(selectedAccount)} onClick={() => setAccountEnabled(!selectedAccount.enabled)} type="button">{selectedAccount.enabled ? 'Disable' : 'Enable'}</button>
    <ConfirmButton className="danger" confirmLabel="Confirm delete" disabled={mutation} label={`Delete ${selectedAccount.name}`}
      message={`Delete channel account “${selectedAccount.name}”? Its bindings will be removed, but canonical Harness conversations and transcripts will be preserved.`}
      onConfirm={deleteAccount}>Delete</ConfirmButton>
  </> : null

  const detail = <>
    {error && <p className="error workspace-feedback" role="alert">{error}</p>}
    {notice && <p className="workspace-success workspace-feedback" role="status">{notice}</p>}
    {loading && !selectedAccount && <WorkspaceEmptyState description="Fetching configured adapters and their routing state." headingLevel="h3" title="Loading channel accounts…" />}
    {!selectedAccount && !loading && <WorkspaceEmptyState description="Channel traffic remains denied until an account and exact routing binding are configured." headingLevel="h3" title="No channel account selected" />}
    {selectedAccount && <section aria-label={`${selectedAccount.name} channel account settings`} className="channel-settings-selected-account channels-body">
          {supportsAuthentication && <section aria-labelledby="channel-auth-title" className={`${workspaceClasses.surface} channel-auth-card`}>
            <WorkspaceSurfaceHeader description="Credentials are write-only and are handed directly to the adapter; Harness configuration responses never return them." headingLevel="h3" title="Authentication" titleId="channel-auth-title" />
            {credentialFields.length > 0 && <form className={workspaceClasses.form} onSubmit={configureAuthentication}>
              <ConfigurationFields fields={credentialFields} values={credentialValues} onChange={(key, value) => setCredentialValues({ ...credentialValues, [key]: value })} />
              {selectedAccount.enabled && <small>Disable the account before replacing credentials so only one adapter process can use its durable identity.</small>}
              <div className={workspaceClasses.toolbar}>
                {selectedAccount.authenticationState === 'authenticated' && <ConfirmButton className="danger" confirmLabel="Confirm clear" disabled={mutation}
                  message={`Clear authentication for “${selectedAccount.name}”? The account will be disabled immediately.`}
                  onConfirm={clearAuthentication}>Clear authentication</ConfirmButton>}
                <button disabled={mutation || selectedAccount.enabled} type="submit">{selectedAccount.authenticationState === 'authenticated' ? 'Replace credentials' : 'Authenticate'}</button>
              </div>
            </form>}
          </section>}

          {selectedAccount.type === 'cloak' && <section aria-labelledby="channel-voice-follow-title" className={`${workspaceClasses.surface} channel-voice-follow-card`}>
            <WorkspaceSurfaceHeader description="When this Cloak user enters an enabled configured voice channel, the bot follows them there. The target does not need to be an allowed speaker." headingLevel="h3" title="Voice follow target" titleId="channel-voice-follow-title" />
            <form className={workspaceClasses.form} onSubmit={saveVoiceFollowTarget}>
              <label><span id="channel-voice-follow-label">Cloak user ID</span><input aria-describedby="channel-voice-follow-help" aria-labelledby="channel-voice-follow-label" maxLength={500} placeholder="cloak-user-id" value={voiceFollowTargetUserId} onChange={(event) => setVoiceFollowTargetUserId(event.target.value)} /><small id="channel-voice-follow-help">Enter one exact Cloak user ID. Voice channel bindings limit where the bot may follow; each binding’s allowed speakers independently control whose audio can reach STT and Harness.</small></label>
              <div className={workspaceClasses.toolbar}>
                <button disabled={mutation || voiceFollowTargetUserId.trim() === (selectedAccount.voiceFollowTargetUserId ?? '')} type="submit">{voiceFollowTargetUserId.trim() ? 'Save target' : 'Disable following'}</button>
              </div>
            </form>
          </section>}

          <section aria-labelledby="channel-runtime-title" className={`${workspaceClasses.surface} channel-runtime-card`}>
            <WorkspaceSurfaceHeader description={runtime
              ? `${runtime.status}${runtime.botDisplayName ? ` · ${runtime.botDisplayName}` : ''}`
              : runtimeError ? 'Runtime status unavailable' : 'Loading runtime status…'} headingLevel="h3" title="Adapter runtime" titleId="channel-runtime-title" />
            {runtimeError && <p className="error" role="status">{runtime ? 'Runtime status could not be refreshed; showing the last reading. ' : ''}{runtimeError}</p>}
            {runtime && <dl>
              <div><dt>Inbound waiting / failed</dt><dd>{runtime.pendingInbound} / {runtime.failedInbound}</dd></div>
              <div><dt>Outbound waiting / failed</dt><dd>{runtime.queuedOutbound} / {runtime.failedOutbound}</dd></div>
              <div><dt>Delivery unknown</dt><dd>{runtime.indeterminateOutbound}</dd></div>
              <div><dt>Maintenance waiting / failed</dt><dd>{runtime.pendingMaintenance} / {runtime.failedMaintenance}</dd></div>
            </dl>}
            {runtime?.lastError && <p className="error" role="status">{runtime.lastError}</p>}
            {runtime && <small>“Delivery unknown” means the provider did not confirm persistence. These sends are not automatically retried because that could duplicate a message. Confirmed sends do not imply that a person has read them.</small>}
          </section>

          <section aria-labelledby="channel-bindings-title" className={workspaceClasses.surface}>
            <WorkspaceSurfaceHeader
              actions={<button aria-controls="channel-binding-panel" aria-expanded={showBindingForm} disabled={!canBind || agents.length === 0 || mutation} onClick={openNewBinding} type="button">Add binding</button>}
              description={bindingPresentation?.helpText ?? 'Only an exact native address and an enabled native user ID are admitted. Names are labels only.'}
              headingLevel="h3"
              title="Channel bindings"
              titleId="channel-bindings-title"
            />
            {!selectedAccount.enabled || !accountAuthenticationReady(selectedAccount)
              ? <p className="muted">Authenticate and enable this account before adding routing.</p>
              : eligibleProviders.length === 0
                ? <p className="muted">Configure and enable a chat-capable provider before adding routing.</p>
                : !canBind && <p className="muted">This adapter cannot accept inbound conversation bindings.</p>}
            <div hidden={!showBindingForm} id="channel-binding-panel">
            {bindingPresentation && activeBindingKind && <form className={`${workspaceClasses.form} channel-binding-form`} onSubmit={saveBinding}>
              <label><span>{bindingFieldLabel(bindingPresentation.displayName)}</span><input aria-describedby="channel-binding-name-help" aria-label={bindingFieldLabel(bindingPresentation.displayName)} id="channel-binding-name" maxLength={200} placeholder={bindingPresentation.displayName.placeholder ?? undefined} required={bindingPresentation.displayName.required} value={bindingDraft.displayName} onChange={(event) => setBindingDraft({ ...bindingDraft, displayName: event.target.value })} /><small id="channel-binding-name-help">{bindingPresentation.displayName.helpText}</small></label>
              <label><span>Agent</span><select aria-describedby="channel-binding-agent-help" aria-label="Agent" required value={bindingDraft.agentId} onChange={(event) => setBindingDraft({ ...bindingDraft, agentId: event.target.value })}>{agents.map((agent) => <option key={agent.id} value={agent.id}>{agent.name}</option>)}</select><small id="channel-binding-agent-help">Changing this later starts a fresh canonical conversation for the new agent.</small></label>
              <label><span>Provider</span><select aria-describedby={providerCatalogError ? 'channel-binding-provider-help channel-binding-provider-error' : 'channel-binding-provider-help'} aria-invalid={Boolean(providerCatalogError)} aria-label="Provider" required value={bindingDraft.providerId} onChange={(event) => setBindingProvider(event.target.value)}>{!eligibleProviders.some((provider) => provider.id === bindingDraft.providerId) && bindingDraft.providerId && <option value={bindingDraft.providerId}>{providers.find((provider) => provider.id === bindingDraft.providerId)?.name ?? 'Saved provider'} (unavailable)</option>}{eligibleProviders.map((provider) => <option key={provider.id} value={provider.id}>{provider.name}</option>)}</select><small id="channel-binding-provider-help">{bindingDraft.routingMode === 'subconversation' ? 'Default provider for newly observed sub-conversations. Existing child conversations keep their own selection.' : 'The canonical Harness conversation owns this selection.'}</small></label>
              <label><span>Model</span><select aria-describedby={providerCatalogError ? 'channel-binding-model-help channel-binding-provider-error' : 'channel-binding-model-help'} aria-invalid={Boolean(providerCatalogError)} aria-label="Model" disabled={providerCatalogLoading || providerCatalog?.availability !== 'available'} required value={bindingDraft.model} onChange={(event) => setBindingModel(event.target.value)}>{bindingDraft.model && !selectedProviderModel && <option value={bindingDraft.model}>{bindingDraft.model}{providerCatalogLoading ? ' (loading…)' : ' (unavailable)'}</option>}{providerCatalog?.availability === 'available' && providerCatalog.models.map((model) => <option key={model.id} value={model.id}>{providerModelLabel(model)}</option>)}</select><small id="channel-binding-model-help">Model availability is verified with the selected provider.</small></label>
              <label><span>Thinking</span><select aria-describedby="channel-binding-thinking-help" aria-label="Thinking" disabled={providerCatalogLoading || !selectedProviderModel || selectedReasoningEfforts === null || selectedReasoningEfforts.length === 0} value={bindingDraft.reasoningEffort ?? ''} onChange={(event) => setBindingDraft({ ...bindingDraft, reasoningEffort: event.target.value || null })}>{selectedReasoningEfforts === null ? <option value="">Effort selection unavailable</option> : <option value="">Provider default</option>}{bindingDraft.reasoningEffort !== null && !selectedReasoningEfforts?.includes(bindingDraft.reasoningEffort) && <option value={bindingDraft.reasoningEffort}>{bindingDraft.reasoningEffort} (unavailable)</option>}{selectedReasoningEfforts?.map((effort) => <option key={effort} value={effort}>{effort}</option>)}</select><small id="channel-binding-thinking-help">{bindingDraft.routingMode === 'subconversation' ? 'Default thinking level for newly observed sub-conversations; /think changes only the current child conversation.' : 'Starting fresh inherits the active conversation’s latest provider, model, and thinking selection.'}</small></label>
              {providerCatalogError && <p className="error channel-provider-selection-error" id="channel-binding-provider-error" role="alert">{providerCatalogError}</p>}
              <label><span>Conversation type</span><select aria-describedby="channel-binding-kind-help" aria-label="Conversation type" value={bindingDraft.conversationKind} onChange={(event) => setBindingConversationKind(event.target.value as 'direct' | 'group')}>{supportedKinds.map((kind) => <option key={kind} value={kind}>{bindingPresentation[kind]?.label ?? kind}</option>)}</select><small id="channel-binding-kind-help">{activeBindingKind.helpText}</small></label>
              {bindingDraft.conversationKind === 'group' && bindingPresentation.discoverTopology && <p className="muted">The channel format is verified with {selectedPlugin?.displayName ?? 'the adapter'} when you save. The adapter’s capability notes describe the behavior and any provider limitations for that format.</p>}
              {bindingDraft.conversationKind === 'group' && !bindingPresentation.discoverTopology && (supportsSubconversations || supportsVoice) && <label><span>Channel format</span><select aria-describedby="channel-binding-format-help" aria-label="Channel format" value={bindingDraft.channelMode === 'voice' ? 'voice' : bindingDraft.routingMode === 'subconversation' ? 'forum' : 'text'} onChange={(event) => setChannelFormat(event.target.value as 'text' | 'forum' | 'voice')}>{supportsTextForActiveKind && <option value="text">Text channel — one conversation</option>}{supportsSubconversations && <option value="forum">{activeBindingKind.subconversations!.label}</option>}{supportsVoice && <option value="voice">Voice channel — full duplex</option>}</select><small id="channel-binding-format-help">{bindingDraft.channelMode === 'voice' ? 'Voice controls and provider-neutral audio orchestration use this channel.' : bindingDraft.routingMode === 'subconversation' ? activeBindingKind.subconversations!.helpText : 'All allowed messages in this channel share one active Harness conversation.'}</small></label>}
              {activeBindingKind.scopeId && <label><span>{bindingFieldLabel(activeBindingKind.scopeId)}</span><input aria-describedby="channel-binding-scope-help" aria-label={bindingFieldLabel(activeBindingKind.scopeId)} maxLength={500} placeholder={activeBindingKind.scopeId.placeholder ?? undefined} required={activeBindingKind.scopeId.required} value={bindingDraft.nativeScopeId} onChange={(event) => setBindingDraft({ ...bindingDraft, nativeScopeId: event.target.value })} /><small id="channel-binding-scope-help">{activeBindingKind.scopeId.helpText}</small></label>}
              <label><span>{bindingFieldLabel(activeBindingKind.conversationId)}</span><input aria-describedby="channel-binding-conversation-help" aria-label={bindingFieldLabel(activeBindingKind.conversationId)} maxLength={500} placeholder={activeBindingKind.conversationId.placeholder ?? undefined} required={activeBindingKind.conversationId.required} value={bindingDraft.nativeConversationId} onChange={(event) => setBindingDraft({ ...bindingDraft, nativeConversationId: event.target.value })} /><small id="channel-binding-conversation-help">{activeBindingKind.conversationId.helpText}</small></label>
              {activeBindingKind.threadId && <label><span>{bindingFieldLabel(activeBindingKind.threadId)}</span><input aria-describedby="channel-binding-thread-help" aria-label={bindingFieldLabel(activeBindingKind.threadId)} maxLength={500} placeholder={activeBindingKind.threadId.placeholder ?? undefined} required={activeBindingKind.threadId.required} value={bindingDraft.nativeThreadId} onChange={(event) => setBindingDraft({ ...bindingDraft, nativeThreadId: event.target.value })} /><small id="channel-binding-thread-help">{activeBindingKind.threadId.helpText}</small></label>}
              <label className="channel-users-field"><span>{bindingDraft.channelMode === 'voice' ? 'Allowed speakers' : bindingFieldLabel(bindingPresentation.allowedUsers)}</span><textarea aria-describedby="channel-binding-users-help" aria-label={bindingDraft.channelMode === 'voice' ? 'Allowed speakers' : bindingFieldLabel(bindingPresentation.allowedUsers)} required={bindingPresentation.allowedUsers.required} rows={6} value={bindingDraft.allowedUsers} onChange={(event) => setBindingDraft({ ...bindingDraft, allowedUsers: event.target.value })} placeholder={bindingPresentation.allowedUsers.placeholder ?? undefined} /><small id="channel-binding-users-help">{bindingDraft.channelMode === 'voice' ? 'Exact Cloak user IDs authorized before any received utterance can use STT.' : bindingPresentation.allowedUsers.helpText}</small></label>
              {bindingDraft.channelMode === 'voice' && <label className="checkbox-label"><input aria-describedby="channel-binding-agent-name-help" aria-label="Only respond when agent name is spoken" checked={bindingDraft.requireAgentName} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, requireAgentName: event.target.checked })} /><span>Only respond when agent name is spoken<small id="channel-binding-agent-name-help">Authorized speech is still transcribed. The agent responds only when its configured name appears in the transcript, using a case-insensitive whole-name match.</small></span></label>}
              {bindingDraft.channelMode === 'text' && supportsRichResponses && <>
                <label className="checkbox-label"><input aria-describedby="channel-binding-thinking-embed-help" aria-label="Thinking embed" checked={bindingDraft.showThinking} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, showThinking: event.target.checked })} /><span>Thinking embed<small id="channel-binding-thinking-embed-help">Include the agent’s thinking excerpt in rich responses. Canonical reasoning remains stored when this is off.</small></span></label>
                <label className="checkbox-label"><input aria-describedby="channel-binding-usage-embed-help" aria-label="Token usage embed" checked={bindingDraft.showTokenUsage} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, showTokenUsage: event.target.checked })} /><span>Token usage embed<small id="channel-binding-usage-embed-help">Include context and token utilization at the bottom of rich responses.</small></span></label>
              </>}
              <label className="checkbox-label"><input checked={bindingDraft.enabled} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, enabled: event.target.checked })} /><span>Binding enabled</span></label>
              <div className={workspaceClasses.toolbar}><button disabled={mutation || supportedKinds.length === 0 || providerCatalogLoading || !providerSelectionReady} type="submit">{editingBindingId ? 'Save binding' : 'Create binding'}</button><button onClick={closeBindingForm} type="button">Cancel</button></div>
            </form>}
            </div>
            <div className="channel-binding-list">
              {selectedBindings.map((binding) => {
                const kind = bindingPresentation?.[binding.conversationKind]
                const address = [
                  binding.nativeScopeId && kind?.scopeId ? `${kind.scopeId.label}: ${binding.nativeScopeId}` : null,
                  `${kind?.conversationId.label ?? 'Native conversation ID'}: ${binding.nativeConversationId}`,
                  binding.nativeThreadId && kind?.threadId ? `${kind.threadId.label}: ${binding.nativeThreadId}` : null,
                ].filter(Boolean).join(' · ')
                return <article className="channel-binding" key={binding.id}>
                  <div><strong>{binding.displayName}</strong><small>{binding.channelMode === 'voice' ? 'Voice channel' : binding.routingMode === 'subconversation' ? kind?.subconversations?.label ?? 'One conversation per sub-conversation' : binding.conversationKind === 'group' ? 'Text channel — one conversation' : kind?.label ?? binding.conversationKind} · {binding.agentName} · {binding.enabled ? binding.nativeAvailable ? 'enabled' : `native route unavailable${binding.nativeAvailabilityReason ? ` (${binding.nativeAvailabilityReason.replaceAll('_', ' ')})` : ''}` : 'disabled'}</small></div>
                  <dl><div><dt>{selectedPlugin?.displayName ?? 'Native'} address</dt><dd>{address}</dd></div><div><dt>{binding.channelMode === 'voice' ? 'Allowed speakers' : 'Allowed users'}</dt><dd>{binding.allowedUsers.filter((user) => user.enabled).length}</dd></div>{binding.channelMode === 'voice' && <div><dt>Voice trigger</dt><dd>{binding.requireAgentName ? `Only when ${binding.agentName} is spoken` : 'All authorized speech'}</dd></div>}<div><dt>{binding.routingMode === 'subconversation' ? 'New-child defaults' : 'Provider'}</dt><dd>{binding.providerName} · {binding.selectedModel} · {binding.reasoningEffort ?? 'provider-default thinking'}</dd></div>{binding.channelMode === 'text' && supportsRichResponses && <div><dt>Rich response details</dt><dd>{binding.showThinking ? 'thinking on' : 'thinking off'} · {binding.showTokenUsage ? 'token usage on' : 'token usage off'}</dd></div>}<div><dt>{binding.routingMode === 'subconversation' ? 'Defaults template' : binding.channelMode === 'voice' ? 'Voice transcript' : 'Harness conversation'}</dt><dd>{binding.conversationId}</dd></div>{binding.channelMode === 'voice' && <div><dt>Voice session</dt><dd>{voiceSession === null ? voiceError ? 'status unavailable' : 'checking…' : voiceSession.status === 'connected' && voiceSession.scopeId === binding.nativeScopeId && voiceSession.conversationId === binding.nativeConversationId ? `joined · ${voiceSession.participants.length} participant${voiceSession.participants.length === 1 ? '' : 's'} · ${voiceSession.canListen && voiceSession.canSpeak ? 'duplex media ready' : voiceSession.canSpeak ? 'speech output only; voice_listen not granted' : 'media unavailable'}` : voiceSession.status === 'connected' ? 'another voice channel is joined' : 'not joined'}</dd></div>}</dl>
                  <div className={workspaceClasses.toolbar}>
                    <button aria-label={`${binding.routingMode === 'subconversation' ? 'Open defaults for' : binding.channelMode === 'voice' ? 'Open voice transcript for' : 'Open chat for'} ${binding.displayName}`} disabled={mutation} onClick={() => onOpenConversation(binding.agentId, binding.conversationId)} type="button">{binding.routingMode === 'subconversation' ? 'Open defaults' : binding.channelMode === 'voice' ? 'Open voice transcript' : 'Open chat'}</button>
                    {binding.channelMode === 'text' && binding.routingMode === 'single' && <ConfirmButton confirmLabel="Confirm fresh start" disabled={mutation} label={`Start fresh conversation for ${binding.displayName}`}
                      message={`Start a fresh Harness conversation for “${binding.displayName}”? The current conversation and transcript will be preserved.`}
                      onConfirm={() => startFreshConversation(binding)}>Start fresh</ConfirmButton>}
                    {binding.channelMode === 'voice' && (voiceSession?.status === 'connected' && voiceSession.scopeId === binding.nativeScopeId && voiceSession.conversationId === binding.nativeConversationId
                      ? <button disabled={mutation} onClick={() => controlVoice(binding, 'leave')} type="button">Leave voice</button>
                      : <><button disabled={mutation || !binding.enabled || !binding.nativeAvailable || runtime?.status !== 'ready'} onClick={() => controlVoice(binding, 'join')} type="button">Join voice</button>{voiceSession?.status === 'connected' && <button disabled={mutation} onClick={() => controlVoice(binding, 'leave')} type="button">Leave current voice</button>}</>)}
                    <button aria-label={`Edit ${binding.displayName}`} disabled={mutation} onClick={() => openEditBinding(binding)} type="button">Edit</button>
                    <ConfirmButton className="danger" confirmLabel="Confirm remove" disabled={mutation} label={`Remove ${binding.displayName}`}
                      message={`Remove routing for “${binding.displayName}”? Its Harness conversations and transcripts will be preserved.`}
                      onConfirm={() => deleteBinding(binding)}>Remove</ConfirmButton>
                  </div>
                </article>
              })}
              {selectedBindings.length === 0 && <p className="muted">No external channels or conversations are bound to this account.</p>}
            </div>
            {selectedBindings.some((binding) => binding.routingMode === 'subconversation') && <p className="muted">Child conversations are created when the first allowed message is observed, appear in Web Chat under the selected agent, and are rotated independently with the channel adapter’s new-conversation command. “Open defaults” shows the template used only for new child conversations.</p>}
            {voiceError && <p className="error" role="status">Voice session status could not be refreshed: {voiceError}</p>}
            {selectedBindings.some((binding) => binding.channelMode === 'voice') && <p className="muted">Harness can publish encrypted TTS audio and, when Cloak grants <code>voice_listen</code>, transcribe only configured allowed speakers. A default speech-to-text and text-to-speech provider must be configured for full duplex conversation.</p>}
          </section>

          <section aria-labelledby="channel-history-policy-title" className={`${workspaceClasses.surface} channel-history-policy`}>
            <WorkspaceSurfaceHeader headingLevel="h3" title="Transcript and history policy" titleId="channel-history-policy-title" />
            <p>Only newly observed messages from enabled allowed users may become canonical Harness user messages. Adapters do not implicitly import or search the provider’s full channel history. A future history capability must be separately enabled, bounded, and audited.</p>
          </section>
      </section>}
  </>

  return children({
    accountCount: accounts.length,
    actions,
    detail,
    description: selectedAccount
      ? selectedAccount.authenticationDisplayName ?? authenticationLabels[selectedAccount.authenticationState]
      : loading ? 'Fetching configured adapter identities.' : 'External accounts and default-deny routing.',
    rail,
    title: selectedAccount?.name ?? 'Channel accounts',
  })
}
