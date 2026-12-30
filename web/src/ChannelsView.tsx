import { FormEvent, ReactNode, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type SetStateAction } from 'react'
import { Icon } from './icons.tsx'
import { viewRouteHash } from './viewRoute.ts'
import { NodeSelectField } from './NodeControls.tsx'
import { BindingActiveMemoryField } from './BindingActiveMemoryField.tsx'
import { bindingActiveMemoryFields, bindingActiveMemorySummary, type BindingSummarize } from './activeMemory.ts'
import { bindingNodeSummary, nodeOptionLabel, nodeWriteField } from './nodes.ts'
import { AcknowledgedResponseError, createRequestId, jsonRequest } from './appApi.ts'
import {
  accountAuthenticationReady,
  applyChannelAuthentication,
  bindingDisabledTools,
  bindingChannelNameStale,
  channelNameLookupFor,
  bindingPlaceText,
  bindingToolsSummary,
  bindingVoiceJoined,
  bindingVoiceSummary,
  decodeBindingChannelName,
  decodeBindingToolCatalog,
  decodeChannelAuthentication,
  decodeChannelAccounts,
  decodeChannelBindings,
  channelFailureSummary,
  decodeChannelConversationRotation,
  decodeChannelFailures,
  decodeChannelPlugins,
  decodeChannelProjects,
  decodeChannelRuntime,
  decodeChannelVoiceSession,
  formatAllowedUsers,
  normalizeVoiceStopPhrases,
  parseAllowedUsers,
  DEFAULT_VOICE_STOP_PHRASES,
  pluginSupportsInboundKind,
  projectBindingDefaults,
  type BindingChannelNameLookup,
  type BindingTool,
  type ChannelAccount,
  type ChannelBinding,
  type ChannelBindingFieldPresentation,
  type ChannelConfigurationField,
  type ChannelFailure,
  type ChannelPluginDescriptor,
  type ChannelProjectOption,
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
  isEnabledChatProvider,
  type ProviderPluginDescriptor,
  type ProviderRecord,
} from './providerRegistry.ts'
import {
  ConfirmButton,
  WorkspaceEmptyState,
  WorkspaceSurfaceHeader,
} from './AppPrimitives.tsx'
import { workspaceClasses } from './viewArchitecture.ts'
import { ChannelMemberSearch } from './ChannelMemberSearch.tsx'
import { channelMemberLabel, type ChannelDirectoryUser } from './channelDiscovery.ts'
import { ChannelDirectoryPicker } from './ChannelDirectoryPicker.tsx'
import type { ChannelDirectoryEntry } from './channelDiscovery.ts'
import { BindingAccessPanel } from './BindingAccessPanel.tsx'
import { BindingVoiceActivity } from './BindingVoiceActivity.tsx'
import { BindingToolsField } from './BindingToolsField.tsx'
import { BindingStopWordsField } from './BindingStopWordsField.tsx'
import { captureEditRevision, latestRequestGuard, type EditRevision } from './appState.ts'
import { pollWhileVisible, statusPollDelay } from './visiblePolling.ts'
import { useReportUnsavedChanges } from './settingsDirty.ts'
import { useDiscardConfirmation, useSessionDraft } from './DiscardChangesDialog.tsx'
import { formatDateTime } from './dateTime.ts'
import { focusIfDropped, keepingFocus } from './focusRestore.ts'

type AgentOption = { id: string; name: string }
type Request = <T>(path: string, init?: RequestInit) => Promise<T>

type AccountDraft = {
  name: string
  type: string
  values: Record<string, string | boolean>
}

type BindingDraft = {
  displayName: string
  displayNameFromDirectory: boolean
  conversationKind: 'direct' | 'group'
  nativeScopeId: string
  nativeConversationId: string
  nativeThreadId: string
  routingMode: 'single' | 'subconversation'
  channelMode: 'text' | 'voice'
  /** The channel ID `channelMode` was learned from (the edited binding or a directory choice); null
   * when no channel determined it. Under discovered topology, another typed ID leaves it unknown. */
  channelModeSourceId: string | null
  requireAgentName: boolean
  multiUser: boolean
  /** Tools run on this node; null is Harness. */
  nodeId: string | null
  nodeRestricted: boolean
  voiceCoalescing: boolean
  /** The stop word entries as typed; saved only for a voice binding. */
  voiceStopPhrases: string[]
  agentId: string
  providerId: string
  model: string
  reasoningEffort: string | null
  showThinking: boolean
  showTokenUsage: boolean
  projectId: string
  attachDiff: boolean
  allowedUsers: string
  enabled: boolean
  /** Tools switched off for this binding. */
  disabledTools: string[]
  activeMemory: boolean
  activeMemorySummarize: BindingSummarize
  allowMemoryLookups: boolean
  sidechatEnabled: boolean
}

const defaultProvider = (
  providers: ProviderRecord[],
  providerPlugins: ProviderPluginDescriptor[],
): ProviderRecord | undefined => providers.find(provider => provider.isDefaultChat && isEnabledChatProvider(provider, providerPlugins))
  ?? providers.find(provider => isEnabledChatProvider(provider, providerPlugins))

const emptyBinding = (
  agents: AgentOption[],
  providers: ProviderRecord[],
  providerPlugins: ProviderPluginDescriptor[],
): BindingDraft => {
  const provider = defaultProvider(providers, providerPlugins)
  return {
    displayName: '',
    displayNameFromDirectory: false,
    conversationKind: 'group',
    nativeScopeId: '',
    nativeConversationId: '',
    nativeThreadId: '',
    routingMode: 'single',
    channelMode: 'text',
    channelModeSourceId: null,
    requireAgentName: false,
    multiUser: false,
    nodeId: null,
    nodeRestricted: true,
    // Saved only for a voice binding, where it is on by default.
    voiceCoalescing: true,
    voiceStopPhrases: [...DEFAULT_VOICE_STOP_PHRASES],
    agentId: agents[0]?.id ?? '',
    providerId: provider?.id ?? '',
    model: provider?.model ?? '',
    reasoningEffort: null,
    showThinking: true,
    showTokenUsage: true,
    projectId: '',
    attachDiff: false,
    allowedUsers: '',
    enabled: true,
    disabledTools: [],
    activeMemory: false,
    activeMemorySummarize: 'agent',
    allowMemoryLookups: false,
    sidechatEnabled: false,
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

/**
 * Focuses `target()` in the next frame (after the form it names has rendered) unless focus moved
 * since this was asked: a person (or assistive technology) already typing elsewhere keeps their
 * place instead of having keystrokes land in the field this deferred call picks.
 */
function focusNextFrame(target: () => HTMLElement | null | undefined) {
  const from = document.activeElement
  window.requestAnimationFrame(() => {
    const current = document.activeElement
    if (current === from || current === null || current === document.body) target()?.focus()
  })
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

export type ChannelSettingsView = {
  accountCount: number
  bindingCount: number
  feedback: ReactNode
  actions: ReactNode
  detail: ReactNode
  description: string
  rail: ReactNode
  title: string
}

export function ChannelSettings({
  active,
  bindingsActive,
  agents,
  agentListState,
  children,
  onSelectAccount,
  providers,
  providerPlugins,
  request,
  onOpenConversation,
}: {
  active: boolean
  bindingsActive: boolean
  agents: AgentOption[]
  agentListState: 'loading' | 'failed' | 'ready'
  children: (view: ChannelSettingsView) => ReactNode
  onSelectAccount: (proceed: () => void) => void
  providers: ProviderRecord[]
  providerPlugins: ProviderPluginDescriptor[]
  request: Request
  onOpenConversation: (agentId: string, conversationId: string) => void
}) {
  const accountsActive = active && !bindingsActive
  const accountsActiveRef = useRef(accountsActive)
  useLayoutEffect(() => { accountsActiveRef.current = accountsActive }, [accountsActive])
  const [plugins, setPlugins] = useState<ChannelPluginDescriptor[]>([])
  const [accounts, setAccounts] = useState<ChannelAccount[]>([])
  const [bindings, setBindings] = useState<ChannelBinding[]>([])
  const [projects, setProjects] = useState<ChannelProjectOption[]>([])
  const [projectsError, setProjectsError] = useState<string | null>(null)
  const [selectedBindingId, setSelectedBindingId] = useState<string | null>(null)
  const [bindingQuery, setBindingQuery] = useState('')
  const [pendingNewBinding, setPendingNewBinding] = useState(false)
  const [selectedAccountId, setSelectedAccountId] = useState<string | null>(null)
  const [loading, setLoading] = useState(false)
  const [mutation, setMutation] = useState(false)
  const mutationPendingRef = useRef(false)
  /** Where focus goes when the running write, whose success closed its form, ends: until then the target is disabled. */
  const focusAfterWriteRef = useRef<(() => HTMLElement | null | undefined) | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [runtime, setRuntime] = useState<ChannelRuntime | null>(null)
  // Poll failures are reported where the polled status is shown and clear on the
  // next successful read; they never replace a mutation's error or notice.
  const [runtimeError, setRuntimeError] = useState<string | null>(null)
  const runtimePoll = useRef<ReturnType<typeof pollWhileVisible> | null>(null)
  const voicePoll = useRef<ReturnType<typeof pollWhileVisible> | null>(null)
  const voiceReceipt = useRef(0)
  const [voiceState, setVoiceState] = useState<{ key: string; value: ChannelVoiceSession } | null>(null)
  const [voiceError, setVoiceError] = useState<string | null>(null)
  const [showAccountForm, setShowAccountForm] = useState(false)
  const [accountDraft, setAccountDraft] = useState<AccountDraft>({ name: '', type: '', values: {} })
  const accountDraftGenerationRef = useRef(0)
  const [credentialValues, setCredentialValues] = useState<Record<string, string | boolean>>({})
  // Draft identity distinguishes an in-flight submission from a newer edit, even
  // when the owner types the same text again while the save is pending.
  const [followDraft, setFollowDraft] = useState<{ value: string } | null>(null)
  const accountDetailGeneration = useRef(0)
  function editFollowTarget(value: string) {
    accountDetailGeneration.current++
    setFollowDraft({ value })
  }
  // The server whose members the follow-target search reads: one of those this account's bindings are in.
  const [voiceFollowScope, setVoiceFollowScope] = useState('')
  // The failed work behind the runtime card's counts, read when they are non-zero or change.
  const [failures, setFailures] = useState<{ accountId: string; items: ChannelFailure[]; total: number } | null>(null)
  // Bumped after a dismissal, so the list shows the failures that are left.
  const [failuresRevision, setFailuresRevision] = useState(0)
  const [failuresError, setFailuresError] = useState<string | null>(null)
  const [bindingEditRevision, setBindingEditRevision] = useState<EditRevision | null>(null)
  const [bindingWriteUnconfirmed, setBindingWriteUnconfirmed] = useState(false)
  const editingBindingId = bindingEditRevision?.id ?? null
  const editingBinding = bindings.find((binding) => binding.id === editingBindingId) ?? null
  const [showBindingForm, setShowBindingForm] = useState(false)
  // A null directory selection can mean an intentional creation draft, not an
  // empty/uninitialized directory. Async list refreshes must preserve that intent.
  const newBindingActiveRef = useRef(false)
  useLayoutEffect(() => {
    newBindingActiveRef.current = showBindingForm && editingBindingId === null || pendingNewBinding
  }, [showBindingForm, editingBindingId, pendingNewBinding])
  const bindingReturnFocusRef = useRef<HTMLElement | null>(null)
  const bindingEditorGenerationRef = useRef(0)
  const bindingDraftGenerationRef = useRef(0)
  const [bindingDraft, setBindingDraftState] = useState<BindingDraft>(() =>
    emptyBinding(agents, providers, providerPlugins))
  const bindingDraftRef = useRef(bindingDraft)
  // Whether the open editor holds user edits; opening, closing or resetting the editor clears it.
  const bindingDraftEditedRef = useRef(false)
  /** A `userEdit: false` write fills or adjusts the draft for the user (opening it, canonicalizing
   * its model selection) and does not make it dirty. */
  function setBindingDraft(value: SetStateAction<BindingDraft>, userEdit = true) {
    // All draft writes come through this owner. Resolve once before enqueueing
    // React state, so replayed state updaters cannot mutate the ownership epoch.
    const current = bindingDraftRef.current
    const next = typeof value === 'function' ? value(current) : value
    if (next === current) return
    bindingDraftRef.current = next
    bindingDraftGenerationRef.current += 1
    if (userEdit) bindingDraftEditedRef.current = true
    setBindingDraftState(next)
  }
  const { confirmDiscard, dialog: discardDialog } = useDiscardConfirmation()
  /** Runs `proceed`, which replaces the binding editor's draft, after the user agrees to lose unsaved edits. */
  const confirmBindingSwitch = (proceed: () => void) => confirmDiscard(showBindingForm && bindingDraftEditedRef.current, proceed)
  const [providerCatalog, setProviderCatalog] = useState<ProviderModelCatalog | null>(null)
  const [providerCatalogLoading, setProviderCatalogLoading] = useState(false)
  const [catalogAttempt, setCatalogAttempt] = useState(0)
  const [providerCatalogError, setProviderCatalogError] = useState<string | null>(null)
  const loadGenerationRef = useRef(0)
  // The switchable tools are fixed per server build: read once per mount, or again after a failed read's Retry.
  const [toolCatalog, setToolCatalog] = useState<BindingTool[] | null>(null)
  const [toolCatalogError, setToolCatalogError] = useState<string | null>(null)
  const [toolCatalogAttempt, setToolCatalogAttempt] = useState(0)

  function publishBindingSnapshot(loaded: ChannelBinding[]) {
    setBindings(current => {
      const byId = new Map(current.map(binding => [binding.id, binding]))
      return loaded.map(binding => {
        const observed = byId.get(binding.id)
        return observed && observed.revision > binding.revision ? observed : binding
      })
    })
  }

  async function load(signal?: AbortSignal): Promise<ChannelBinding[] | undefined> {
    const isCurrent = latestRequestGuard(loadGenerationRef, signal)
    setLoading(true)
    setError(null)
    try {
      const init = signal ? { signal } : undefined
      // Coding projects only feed the binding Project picker: their failure must not take
      // down channel management, so they load beside the channel records and fail alone.
      const projectLoad = request<unknown>('/api/projects', init).then(
        (value) => ({ projects: decodeChannelProjects(value), error: null }),
        (failure: unknown) => ({ projects: null, error: failure instanceof Error ? failure.message : 'Projects could not be loaded.' }))
      const [pluginValue, accountValue, bindingValue, projectResult] = await Promise.all([
        request<unknown>('/api/channel-plugins', init),
        request<unknown>('/api/channel-accounts', init),
        request<unknown>('/api/channel-bindings', init),
        projectLoad,
      ])
      if (!isCurrent()) return undefined
      const nextPlugins = decodeChannelPlugins(pluginValue)
      const nextAccounts = decodeChannelAccounts(accountValue)
      const nextBindings = decodeChannelBindings(bindingValue)
      if (projectResult.projects) setProjects(projectResult.projects)
      setProjectsError(projectResult.error)
      setPlugins(nextPlugins)
      setAccounts((current) => {
        const byId = new Map(current.map((account) => [account.id, account]))
        return nextAccounts.map((account) => {
          const existing = byId.get(account.id)
          return existing && existing.revision > account.revision ? existing : account
        })
      })
      publishBindingSnapshot(nextBindings)
      const preserveCreation = newBindingActiveRef.current
      setSelectedBindingId((current) => current === null && preserveCreation ? null
        : nextBindings.some((binding) => binding.id === current) ? current : nextBindings[0]?.id ?? null)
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
      return nextBindings
    } catch (reason) {
      if (isCurrent())
        setError(reason instanceof Error ? reason.message : 'Channels could not be loaded.')
      return undefined
    } finally {
      if (isCurrent()) setLoading(false)
    }
  }

  useEffect(() => {
    if (!active) return
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [active, bindingsActive])

  /** Refresh bindings, also for the open editor: its next save is then made against the binding as it is now, so a save
   * refused because the binding had changed (a /model or /new in the channel) can be repeated without losing the edits. */
  async function refreshBindings() {
    setNotice(null)
    const generation = bindingEditorGenerationRef.current
    const current = (await load())?.find((binding) => binding.id === bindingEditRevision?.id)
    if (!current || !bindingEditRevision || current.revision <= bindingEditRevision.revision
        || generation !== bindingEditorGenerationRef.current) return
    setBindingEditRevision(captureEditRevision(current))
    setNotice('This binding changed after you opened it. The form keeps what it shows; saving replaces the current settings, shown below it.')
  }

  useEffect(() => {
    if (!active || !bindingsActive || toolCatalog) return
    const controller = new AbortController()
    setToolCatalogError(null)
    void request<unknown>('/api/channel-bindings/tools', { signal: controller.signal }).then(decodeBindingToolCatalog).then((tools) => {
      if (!controller.signal.aborted) setToolCatalog(tools)
    }).catch((reason) => {
      if (!controller.signal.aborted) setToolCatalogError(reason instanceof Error ? reason.message : 'The tool list could not be read.')
    })
    return () => controller.abort()
  }, [active, bindingsActive, request, toolCatalogAttempt])

  const selectedBinding = bindings.find((binding) => binding.id === selectedBindingId) ?? null
  // The open binding's channel name, read only when the stored one is missing or an hour old (the server then reads Cloak once).
  const [channelName, setChannelName] = useState<{ bindingId: string; lookup: BindingChannelNameLookup } | null>(null)
  const channelNameBindingId = active && bindingsActive && selectedBinding && bindingChannelNameStale(selectedBinding, Date.now())
    ? selectedBinding.id : null
  // A save that moves the binding to another channel asks again.
  const channelNameAddress = selectedBinding ? `${selectedBinding.nativeScopeId ?? ''}\n${selectedBinding.nativeConversationId}` : ''
  useEffect(() => {
    if (!channelNameBindingId) return
    const controller = new AbortController()
    setChannelName({ bindingId: channelNameBindingId, lookup: 'checking' })
    void request<unknown>(`/api/channel-bindings/${encodeURIComponent(channelNameBindingId)}/channel-name`, { signal: controller.signal })
      .then(decodeBindingChannelName).then((lookup) => {
        if (controller.signal.aborted) return
        setChannelName({ bindingId: channelNameBindingId, lookup })
        // The list keeps what the server stored, so the binding is not read again within the hour and search finds it.
        setBindings((current) => current.map((binding) => binding.id === channelNameBindingId
          ? { ...binding, nativeConversationName: lookup.name, nativeConversationNameObservedAt: lookup.observedAt } : binding))
      }).catch(() => {
        if (!controller.signal.aborted) setChannelName({ bindingId: channelNameBindingId, lookup: 'failed' })
      })
    return () => controller.abort()
  }, [channelNameBindingId, channelNameAddress, request])
  const selectedAccount = accounts.find((account) => account.id === selectedAccountId) ?? null
  const selectedPlugin = plugins.find((plugin) => plugin.type === selectedAccount?.type)
  const savedTarget = selectedAccount?.voiceFollowTargetUserId ?? ''
  const voiceFollowTargetUserId = followDraft?.value ?? savedTarget
  const followEdited = voiceFollowTargetUserId.trim() !== savedTarget
  useReportUnsavedChanges('channel-account', accountsActive && (followEdited || Object.values(credentialValues).some(Boolean)))
  // Keep secret input only for this account and clear it before another owner paints.
  useLayoutEffect(() => {
    setCredentialValues({})
    setFollowDraft(null)
    setVoiceFollowScope('')
  }, [accountsActive, selectedAccountId, selectedPlugin?.type])
  const selectedBindings = selectedBinding ? [selectedBinding] : []
  // The servers this account's bindings are in, named by a binding there (Cloak sends no server names here).
  const followServers = useMemo(() => {
    const servers = new Map<string, string>()
    for (const binding of bindings)
      if (binding.accountId === selectedAccountId && binding.nativeScopeId && !servers.has(binding.nativeScopeId))
        servers.set(binding.nativeScopeId, `Server of “${binding.displayName}”`)
    return [...servers].map(([scopeId, label]) => ({ scopeId, label }))
  }, [bindings, selectedAccountId])
  const followScope = followServers.some((server) => server.scopeId === voiceFollowScope) ? voiceFollowScope : followServers[0]?.scopeId ?? ''
  // A followed person the owner has labelled on one of this account's bindings is shown by that name.
  const followTargetName = selectedAccount?.voiceFollowTargetUserId
    ? bindings.filter((binding) => binding.accountId === selectedAccountId).flatMap((binding) => binding.allowedUsers)
      .find((user) => user.nativeUserId === selectedAccount.voiceFollowTargetUserId && user.displayName)?.displayName ?? null
    : null
  const voiceBindingId = selectedBinding?.channelMode === 'voice' ? selectedBinding.id : null
  const voiceOwnerKey = JSON.stringify([selectedAccountId, selectedAccount?.revision, voiceBindingId])
  const voiceSession = voiceState?.key === voiceOwnerKey ? voiceState.value : null
  function setVoiceSession(value: ChannelVoiceSession | null) {
    setVoiceState(value ? { key: voiceOwnerKey, value } : null)
  }
  const voiceConnected = voiceSession?.status === 'connected'
  const draftPlugin = plugins.find((plugin) => plugin.type === accountDraft.type)
  useSessionDraft('Channel Bindings', () => showBindingForm && bindingDraftEditedRef.current)
  useSessionDraft('Settings', () => Boolean(accountDraft.name || (draftPlugin
    && JSON.stringify(accountDraft.values) !== JSON.stringify(accountValues(draftPlugin)))))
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
  const eligibleProviders = useMemo(() => providers.filter(provider => isEnabledChatProvider(provider, providerPlugins)),
    [providerPlugins, providers])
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
  // The defaults a voice binding speaks and listens with; a missing one leaves the room silent with no error anywhere else.
  const missingSpeechRoles = providers.length === 0 ? [] : [providers.some((provider) => provider.enabled && provider.isDefaultSpeechToText) ? null : 'speech-to-text',
    providers.some((provider) => provider.enabled && provider.isDefaultTextToSpeech) ? null : 'text-to-speech'].filter((role) => role !== null)
  const canBind = Boolean(selectedAccount?.enabled
    && accountAuthenticationReady(selectedAccount)
    && selectedPlugin
    && bindingPresentation
    && eligibleProviders.length > 0
    && supportedKinds.length > 0)

  useEffect(() => {
    bindingEditorGenerationRef.current += 1
    setRuntime(null)
    setRuntimeError(null)
    setVoiceSession(null)
    setVoiceError(null)
    setShowBindingForm(false)
    setBindingEditRevision(null)
    setBindingWriteUnconfirmed(false)
    setBindingDraft(emptyBinding(agents, providers, providerPlugins), false)
    bindingDraftEditedRef.current = false
  }, [selectedAccountId, selectedPlugin?.type])

  useEffect(() => {
    if (bindingsActive && selectedBinding && selectedBinding.accountId !== selectedAccountId)
      setSelectedAccountId(selectedBinding.accountId)
  }, [bindingsActive, selectedBindingId, selectedBinding?.accountId, selectedAccountId])

  useEffect(() => {
    if (!pendingNewBinding || !selectedAccount) return
    setPendingNewBinding(false)
    openNewBinding()
  }, [pendingNewBinding, selectedAccountId, selectedPlugin?.type])

  useEffect(() => {
    if (!active || !bindingsActive || !showBindingForm || !bindingDraft.providerId) {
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
      if (controller.signal.aborted) return
      if (catalog.providerId !== providerId) throw new Error('Provider model catalog returned for an unexpected provider.')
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
        return selection && (selection.providerId !== current.providerId || selection.model !== current.model
          || selection.reasoningEffort !== current.reasoningEffort) ? { ...current, ...selection } : current
      }, false)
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
  }, [active, bindingsActive, showBindingForm, bindingDraft.providerId, bindingDraft.model, request, catalogAttempt])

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
    runtimePoll.current = pollWhileVisible(refresh, () => statusPollDelay({ active: !runtimeSettled(latest), now: Date.now(),
      activeMs: CHANNEL_ACTIVE_POLL_MS, idleMs: CHANNEL_IDLE_POLL_MS }), controller.signal)
    return () => controller.abort()
  }, [active, request, selectedAccountId, selectedAccount?.revision])

  const failureCount = runtime && runtime.accountId === selectedAccountId
    ? runtime.failedInbound + runtime.failedOutbound + runtime.indeterminateOutbound : 0
  useEffect(() => {
    if (!accountsActive || !selectedAccountId || failureCount === 0) { setFailures(null); setFailuresError(null); return }
    const controller = new AbortController()
    void request<unknown>(`/api/channel-accounts/${encodeURIComponent(selectedAccountId)}/failures`, { signal: controller.signal })
      .then(decodeChannelFailures).then((value) => {
        if (controller.signal.aborted) return
        setFailures({ accountId: selectedAccountId, items: value.failures, total: value.total })
        setFailuresError(null)
      }).catch((reason) => {
        if (!controller.signal.aborted) setFailuresError(reason instanceof Error ? reason.message : 'The failures could not be read.')
      })
    return () => controller.abort()
  }, [accountsActive, request, selectedAccountId, failureCount, failuresRevision])

  useEffect(() => {
    if (!active || !bindingsActive || !voiceBindingId) { setVoiceSession(null); setVoiceError(null); return }
    const controller = new AbortController()
    const refresh = async () => {
      // An earlier status read must not overwrite a join or leave receipt.
      const receipt = voiceReceipt.current
      try {
        const value = decodeChannelVoiceSession(await request<unknown>(
          `/api/channel-bindings/${encodeURIComponent(voiceBindingId)}/voice`,
          { signal: controller.signal },
        ))
        if (!controller.signal.aborted && receipt === voiceReceipt.current) {
          setVoiceSession(value)
          setVoiceError(null)
        }
      } catch (reason) {
        if (!controller.signal.aborted && receipt === voiceReceipt.current) setVoiceError(reason instanceof Error
          ? reason.message : 'Voice session status could not be refreshed.')
      }
    }
    // A join/leave (from a poll or a control) restarts polling at the new cadence.
    voicePoll.current = pollWhileVisible(refresh, () => statusPollDelay({ active: voiceConnected, now: Date.now(),
      activeMs: CHANNEL_ACTIVE_POLL_MS, idleMs: CHANNEL_IDLE_POLL_MS }), controller.signal)
    return () => controller.abort()
  }, [active, bindingsActive, request, voiceBindingId, voiceConnected, voiceOwnerKey])

  useEffect(() => {
    // Reading authentication probes the adapter. Probe once per selected account
    // and activation, not on every list reload that rebuilds plugin descriptors.
    if (!accountsActive || !selectedAccountId || !supportsAuthentication) return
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
  }, [accountsActive, request, selectedAccountId, supportsAuthentication])

  const mutate = keepingFocus(async (action: () => Promise<void>, success: string) => {
    if (mutationPendingRef.current) return false
    mutationPendingRef.current = true
    loadGenerationRef.current += 1
    setMutation(true)
    setError(null)
    setNotice(null)
    try {
      await action()
      await load()
      setNotice(success)
      return true
    } catch (reason) {
      const message = reason instanceof Error
        ? reason.message
        : 'Channel configuration could not be saved.'
      await load()
      setError(message)
      return false
    } finally {
      mutationPendingRef.current = false
      setMutation(false)
      if (focusAfterWriteRef.current) focusIfDropped(focusAfterWriteRef.current)
      focusAfterWriteRef.current = null
    }
  })

  /** Focus for a form that opens or closes; a write that closes one gives focus on when it has ended. */
  function moveFocus(target: () => HTMLElement | null | undefined) {
    if (mutationPendingRef.current) focusAfterWriteRef.current = target
    else focusNextFrame(target)
  }

  function selectDraftPlugin(type: string) {
    const plugin = plugins.find((candidate) => candidate.type === type)
    setAccountDraft({ ...accountDraft, type, values: accountValues(plugin) })
  }

  function saveAccount(event: FormEvent) {
    event.preventDefault()
    if (!draftPlugin || mutation) return
    // A shared rail can submit while a different settings form has unsaved changes.
    // Do not send the creation until the owner accepts leaving that form.
    onSelectAccount(createAccount)
  }

  function createAccount() {
    if (!draftPlugin) return
    const draftGeneration = accountDraftGenerationRef.current
    const detailGeneration = accountDetailGeneration.current
    // Any prior detail draft was discarded through onSelectAccount. New edits
    // made during creation keep their current account even after the response.
    setCredentialValues({})
    setFollowDraft(null)
    const submittedName = accountDraft.name
    let retainedNewerDraft = false
    const consumeSubmittedDraft = () => {
      if (accountDraftGenerationRef.current !== draftGeneration) return false
      accountDraftGenerationRef.current += 1
      setShowAccountForm(false)
      setAccountDraft({ name: '', type: draftPlugin.type, values: accountValues(draftPlugin) })
      return true
    }
    void mutate(async () => {
      let received = false
      let created: ChannelAccount | undefined
      try {
        const value = await request<unknown>('/api/channel-accounts', jsonRequest({
          name: accountDraft.name,
          type: accountDraft.type,
          configuration: configurationPayload(draftPlugin.configurationFields, accountDraft.values),
        }, 'POST'))
        received = true
        // The accepted account selection must outlive any precommit core list
        // admitted during this write, before the outer refresh can start.
        loadGenerationRef.current += 1
        created = decodeChannelAccounts([value])[0]
        if (!created || created.type !== draftPlugin.type)
          throw new Error('Channel account creation returned no account for the submitted adapter.')
      } catch (cause) {
        if (!received && !(cause instanceof AcknowledgedResponseError)) throw cause
        if (!received) loadGenerationRef.current += 1
        const consumed = consumeSubmittedDraft()
        throw new Error(`Channel account creation for “${submittedName}” was acknowledged, but its returned account data is unavailable or invalid. Inspect the account list; do not repeat this creation.${consumed ? '' : ' Your newer account draft remains unsaved.'}`, { cause })
      }
      if (consumeSubmittedDraft()) {
        if (!accountsActiveRef.current || accountDetailGeneration.current !== detailGeneration) return
        setSelectedAccountId(created.id)
        const focusGeneration = accountDraftGenerationRef.current
        moveFocus(() => accountsActiveRef.current && accountDraftGenerationRef.current === focusGeneration
          ? document.getElementById('channel-account-toggle') : null)
      } else retainedNewerDraft = true
    }, draftPlugin.capabilityNames.includes('authentication')
      ? 'Channel account created. Configure authentication before enabling it.'
      : 'Channel account created. Enable it before adding routing.').then((saved) => {
      if (saved && retainedNewerDraft)
        setNotice(`Channel account “${submittedName}” created. Your newer account draft remains unsaved.`)
    })
  }

  function configureAuthentication(event: FormEvent) {
    event.preventDefault()
    if (!selectedAccount || !selectedPlugin || selectedAccount.enabled || mutationPendingRef.current) return
    void mutate(async () => {
      const init = jsonRequest({
        credentials: credentialPayload(selectedPlugin.configurationFields, credentialValues),
      }, 'PUT')
      // Consume only the admitted, serialized submission. Later typing belongs
      // to a new draft; completion must not clear it or another account's input.
      setCredentialValues(accountValues(selectedPlugin, {}, true))
      try {
        await request(`/api/channel-accounts/${encodeURIComponent(selectedAccount.id)}/authentication`, init)
      } catch (cause) {
        throw new Error(`Authentication for “${selectedAccount.name}” was not confirmed: ${cause instanceof Error ? cause.message : 'The request failed.'}`, { cause })
      }
    }, `Channel authentication verified for “${selectedAccount.name}”. You may now enable that account.`)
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
    if (!selectedAccount || selectedAccount.type !== 'cloak' || !followEdited) return
    const userId = voiceFollowTargetUserId.trim() || null
    void mutate(async () => {
      const response = await request<unknown>(
        `/api/channel-accounts/${encodeURIComponent(selectedAccount.id)}/voice-follow-target`,
        jsonRequest({ userId, expectedRevision: selectedAccount.revision }, 'PUT'))
      const [saved] = decodeChannelAccounts([response])
      if (!saved || saved.id !== selectedAccount.id || saved.type !== 'cloak'
          || saved.voiceFollowTargetUserId !== userId || saved.revision !== selectedAccount.revision + 1)
        throw new Error('The voice follow target could not be confirmed. Check the refreshed account before retrying.')
      setAccounts(current => current.map(account =>
        account.id === saved.id && account.revision <= saved.revision ? saved : account))
      setFollowDraft(current => current === followDraft ? null : current)
    }, userId
      ? 'Cloak voice follow target saved.'
      : 'Cloak voice following stopped.')
  }

  function dismissFailures() {
    if (!selectedAccount || !failures || failures.accountId !== selectedAccount.id || failures.items.length === 0) return
    const shown = failures.items
    void mutate(async () => {
      // Exactly the ones listed: what the Administrator has not been shown stays.
      await request(`/api/channel-accounts/${encodeURIComponent(selectedAccount.id)}/failures/dismiss`,
        jsonRequest({ ids: shown.map((failure) => failure.id) }, 'POST'))
      // The counts follow at the next runtime poll; take the dismissed ones out now and read what is left.
      const count = (match: (failure: ChannelFailure) => boolean) => shown.filter(match).length
      setRuntime((current) => current && current.accountId === selectedAccount.id ? { ...current,
        failedInbound: Math.max(0, current.failedInbound - count((failure) => failure.direction === 'inbound')),
        failedOutbound: Math.max(0, current.failedOutbound - count((failure) => failure.direction === 'outbound' && failure.status !== 'indeterminate')),
        indeterminateOutbound: Math.max(0, current.indeterminateOutbound - count((failure) => failure.status === 'indeterminate')) } : current)
      setFailuresRevision((revision) => revision + 1)
    }, `${shown.length === 1 ? '1 failure' : `${shown.length} failures`} dismissed. Nothing was retried or deleted.`)
  }

  function deleteAccount() {
    if (!selectedAccount) return
    void mutate(async () => {
      await request(`/api/channel-accounts/${encodeURIComponent(selectedAccount.id)}`, { method: 'DELETE' })
      setSelectedAccountId(null)
    }, 'Channel account and its routing bindings deleted.')
  }

  function openNewBinding() {
    setBindingWriteUnconfirmed(false)
    setSelectedBindingId(null)
    setBindingQuery('')
    bindingEditorGenerationRef.current += 1
    bindingReturnFocusRef.current = document.activeElement instanceof HTMLElement
      ? document.activeElement
      : null
    const conversationKind = supportedKinds.includes('group') ? 'group' : supportedKinds[0] ?? 'direct'
    const startsAsVoice = conversationKind === 'group' && supportsVoice
      && selectedPlugin != null
      && !pluginSupportsInboundKind(selectedPlugin, conversationKind)
    setBindingEditRevision(null)
    setBindingDraft({
      ...emptyBinding(agents, providers, providerPlugins),
      conversationKind,
      channelMode: startsAsVoice ? 'voice' : 'text',
    }, false)
    bindingDraftEditedRef.current = false
    setShowBindingForm(true)
    focusNextFrame(() => document.getElementById('channel-binding-name') ?? document.getElementById('channel-binding-account'))
  }

  function openEditBinding(binding: ChannelBinding) {
    setBindingWriteUnconfirmed(false)
    setSelectedBindingId(binding.id)
    bindingEditorGenerationRef.current += 1
    bindingReturnFocusRef.current = document.activeElement instanceof HTMLElement
      ? document.activeElement
      : null
    setBindingEditRevision(captureEditRevision(binding))
    setBindingDraft({
      displayName: binding.displayName,
      displayNameFromDirectory: false,
      conversationKind: binding.conversationKind,
      nativeScopeId: binding.nativeScopeId ?? '',
      nativeConversationId: binding.nativeConversationId,
      nativeThreadId: binding.nativeThreadId ?? '',
      routingMode: binding.routingMode,
      channelMode: binding.channelMode,
      channelModeSourceId: binding.nativeConversationId,
      requireAgentName: binding.requireAgentName,
      multiUser: binding.multiUser,
      nodeId: binding.nodeId,
      nodeRestricted: binding.nodeRestricted,
      voiceCoalescing: binding.channelMode === 'voice' ? binding.voiceCoalescing : true,
      voiceStopPhrases: binding.channelMode === 'voice' ? [...binding.voiceStopPhrases] : [...DEFAULT_VOICE_STOP_PHRASES],
      agentId: binding.agentId,
      providerId: binding.providerId,
      model: binding.selectedModel,
      reasoningEffort: binding.reasoningEffort,
      showThinking: binding.showThinking,
      showTokenUsage: binding.showTokenUsage,
      projectId: binding.projectId ?? '',
      attachDiff: binding.attachDiff,
      allowedUsers: formatAllowedUsers(binding.allowedUsers),
      enabled: binding.enabled,
      disabledTools: binding.disabledTools,
      activeMemory: binding.activeMemory,
      activeMemorySummarize: binding.activeMemorySummarize,
      allowMemoryLookups: binding.allowMemoryLookups,
      sidechatEnabled: binding.sidechatEnabled,
    }, false)
    bindingDraftEditedRef.current = false
    setShowBindingForm(true)
    focusNextFrame(() => document.getElementById('channel-binding-name') ?? document.getElementById('channel-binding-account'))
  }

  function closeBindingForm() {
    bindingDraftEditedRef.current = false
    setBindingWriteUnconfirmed(false)
    bindingEditorGenerationRef.current += 1
    const returnFocus = bindingReturnFocusRef.current
    bindingReturnFocusRef.current = null
    setShowBindingForm(false)
    setBindingEditRevision(null)
    setSelectedBindingId((current) => current ?? bindings[0]?.id ?? null)
    moveFocus(() => returnFocus?.isConnected ? returnFocus : null)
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
      channelModeSourceId: null,
      requireAgentName: conversationKind === 'group' && bindingDraft.requireAgentName,
      multiUser: conversationKind === 'group' && bindingDraft.multiUser,
      sidechatEnabled: conversationKind === 'group' && bindingDraft.sidechatEnabled,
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
      channelModeSourceId: null,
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

  function setBindingProject(projectId: string) {
    const project = projects.find((item) => item.id === projectId)
    setBindingDraft({
      ...bindingDraft,
      projectId,
      attachDiff: project !== undefined && bindingDraft.attachDiff,
      ...(project ? projectBindingDefaults(project, agents.map((agent) => agent.id), eligibleProviders) : {}),
    })
  }

  function setBindingModel(modelId: string) {
    if (!providerCatalog) return
    const selection = selectionForModel(providerCatalog, modelId)
    if (selection) setBindingDraft({ ...bindingDraft, ...selection })
  }

  function saveBinding(event: FormEvent) {
    event.preventDefault()
    if (!selectedAccount || !activeBindingKind || !canBind || !providerSelectionReady || providerCatalogLoading || bindingWriteUnconfirmed) return
    const editing = bindingEditRevision
    const editorGeneration = bindingEditorGenerationRef.current
    const draftGeneration = bindingDraftGenerationRef.current
    let allowedUsers
    try {
      const enabledUsers = parseAllowedUsers(bindingDraft.allowedUsers)
      const enabledIds = new Set(enabledUsers.map((user) => user.nativeUserId))
      allowedUsers = [
        ...(editingBindingId ? bindings.find((binding) => binding.id === editingBindingId)?.allowedUsers
          .filter((user) => !user.enabled && !enabledIds.has(user.nativeUserId)) ?? [] : []),
        ...enabledUsers,
      ]
      if (allowedUsers.length > 1_000) throw new Error('No more than 1,000 allowed users may be configured.')
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : 'Allowed users are invalid.')
      return
    }
    let recoveredReceipt = false
    const voiceUnverified = Boolean(bindingPresentation?.discoverTopology) && bindingDraft.channelMode === 'voice'
      && bindingDraft.channelModeSourceId !== null && bindingDraft.channelModeSourceId !== bindingDraft.nativeConversationId.trim()
    // The same rules and messages as the server's; a voice binding whose format is unverified leaves them to the server.
    let voiceStopPhrases: string[] | undefined
    if (bindingDraft.channelMode === 'voice' && !voiceUnverified) {
      try {
        voiceStopPhrases = normalizeVoiceStopPhrases(bindingDraft.voiceStopPhrases,
          agents.find((agent) => agent.id === bindingDraft.agentId)?.name ?? '')
      } catch (reason) {
        setError(reason instanceof Error ? reason.message : 'The stop words are invalid.')
        return
      }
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
        // The requirement is one setting for a server channel of either format (spoken name, or mention/name in text).
        requireAgentName: bindingDraft.conversationKind === 'group' && bindingDraft.requireAgentName,
        multiUser: bindingDraft.conversationKind === 'group' && bindingDraft.multiUser,
        allowMemoryLookups: bindingDraft.conversationKind === 'group' && bindingDraft.multiUser && bindingDraft.allowMemoryLookups,
        sidechatEnabled: bindingDraft.conversationKind === 'group' && bindingDraft.multiUser && bindingDraft.sidechatEnabled,
        ...nodeWriteField(bindingDraft.nodeId, editingBinding?.nodeId ?? null),
        nodeRestricted: bindingDraft.nodeRestricted,
        // When the adapter discovers the format, a draft not known to be voice (its channel ID was typed, not
        // chosen from the directory) omits the option: the server then applies its default, on for a binding
        // that is or becomes voice, instead of an explicit false the user never saw.
        ...(!voiceUnverified && (bindingDraft.channelMode === 'voice' || !bindingPresentation?.discoverTopology)
          ? { voiceCoalescing: bindingDraft.channelMode === 'voice' && bindingDraft.voiceCoalescing } : {}),
        ...(voiceStopPhrases ? { voiceStopPhrases } : {}),
        // Coding bindings are text channels or forums; a voice binding never targets a project.
        projectId: bindingDraft.channelMode === 'text' && bindingDraft.projectId || null,
        attachDiff: bindingDraft.channelMode === 'text' && Boolean(bindingDraft.projectId) && bindingDraft.attachDiff,
        // Without the tool list the editor showed no switches, so the server keeps the binding's set (none for a new one).
        ...(toolCatalog ? { disabledTools: bindingDisabledTools(bindingDraft.disabledTools, toolCatalog) } : {}),
        ...bindingActiveMemoryFields({ ...bindingDraft, multiUser: bindingDraft.conversationKind === 'group' && bindingDraft.multiUser,
          allowMemoryLookups: bindingDraft.conversationKind === 'group' && bindingDraft.multiUser && bindingDraft.allowMemoryLookups }),
        expectedRevision: editing?.revision ?? null,
      }
      const validateSavedBinding = (value: unknown) => {
        const saved = decodeChannelBindings([value])[0]
        if (!saved || saved.accountId !== selectedAccount.id
            || editing && saved.id !== editing.id)
          throw new Error('The binding was saved, but its returned identity or revision could not be confirmed.')
        if (saved.revision !== (editing ? editing.revision + 1 : 0))
          throw new Error('The binding changed after this write. Review the current server revision before saving this draft.')
        return saved
      }
      let received = false
      let savedBinding: ChannelBinding
      try {
        const value = await request<unknown>(editing
          ? `/api/channel-bindings/${encodeURIComponent(editing.id)}`
          : '/api/channel-bindings', jsonRequest(body, editing ? 'PUT' : 'POST'))
        received = true
        // A read admitted while this write awaited its receipt can still
        // contain precommit membership. Retire it before publishing the ID or
        // changing editor selection, not after the outer action's await.
        loadGenerationRef.current += 1
        savedBinding = validateSavedBinding(value)
      } catch (cause) {
        if (!received && !(cause instanceof AcknowledgedResponseError)) throw cause
        if (!received) loadGenerationRef.current += 1
        let confirmed: ChannelBinding | null = null
        let confirmationFailure: string | null = null
        if (editing) {
          try {
            const generation = ++loadGenerationRef.current
            const rows = decodeChannelBindings(await request<unknown>('/api/channel-bindings'))
            if (generation === loadGenerationRef.current) publishBindingSnapshot(rows)
            confirmed = validateSavedBinding(rows.find(binding => binding.id === editing.id))
          } catch (failure) {
            confirmationFailure = failure instanceof Error ? failure.message : 'The canonical binding could not be read.'
          }
        }
        if (!confirmed) {
          if (editorGeneration === bindingEditorGenerationRef.current) {
            if (!editing && draftGeneration === bindingDraftGenerationRef.current) closeBindingForm()
            else setBindingWriteUnconfirmed(true)
          }
          throw new Error(`Channel binding ${editing ? 'update' : 'creation'} was acknowledged, but its identity or current revision could not be verified. Inspect the refreshed binding list; do not repeat this write. Any newer draft is retained.${confirmationFailure ? ` Readback failed: ${confirmationFailure}` : ''}`, { cause })
        }
        savedBinding = confirmed
        recoveredReceipt = true
      }
      // Publish accepted resource state even when the editor has moved on.
      setBindings((current) => {
        const existing = current.find((binding) => binding.id === savedBinding.id)
        if (existing && existing.revision > savedBinding.revision) return current
        return existing ? current.map((binding) => binding.id === savedBinding.id ? savedBinding : binding) : [...current, savedBinding]
      })
      if (editorGeneration === bindingEditorGenerationRef.current) {
        setSelectedBindingId(savedBinding.id)
        if (draftGeneration === bindingDraftGenerationRef.current) closeBindingForm()
        // A creation with a newer draft becomes an edit of the accepted ID.
        // Keep that revision so the next explicit save cannot create a duplicate.
        else setBindingEditRevision(captureEditRevision(savedBinding))
      }
    }, editing ? 'Channel binding updated.' : 'Channel binding created.').then((saved) => {
      if (saved && editorGeneration === bindingEditorGenerationRef.current
          && draftGeneration !== bindingDraftGenerationRef.current)
        setNotice('Submitted binding settings saved. Newer edits remain unsaved.'
          + (recoveredReceipt ? ' The initial receipt was invalid or unreadable; the saved binding was reloaded.' : ''))
      else if (saved && recoveredReceipt)
        setNotice('Channel binding updated. The initial receipt was invalid or unreadable; the saved binding was reloaded.')
    })
  }

  function deleteBinding(binding: ChannelBinding) {
    void mutate(async () => {
      await request(`/api/channel-bindings/${encodeURIComponent(binding.id)}`, { method: 'DELETE' })
    }, 'Channel binding removed; its Harness transcripts were preserved.')
  }

  function controlVoice(binding: ChannelBinding, operation: 'join' | 'leave') {
    let moved = false
    void mutate(async () => {
      const value = decodeChannelVoiceSession(await request<unknown>(
        `/api/channel-bindings/${encodeURIComponent(binding.id)}/voice/${operation}`,
        { method: 'POST' },
      ))
      voiceReceipt.current++
      moved = value.movedFromAnotherAdministrator
      setVoiceSession(value)
      setVoiceError(null)
      if (operation === 'join' && !bindingVoiceJoined(value, binding))
        throw new Error('The bot is not in this voice channel. Refresh bindings to check its connection.')
      if (operation === 'leave' && bindingVoiceJoined(value, binding))
        throw new Error('The bot is still in this voice channel. Refresh bindings to check its connection.')
    }, operation === 'join'
      ? 'Joined the voice channel.'
      : 'Left the voice channel.').then((done) => {
      // The connection has one bot: joining here took it out of a room another Administrator bound.
      if (done && moved) setNotice('Joined the voice channel. The bot left another Administrator’s room to join it.')
    })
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
      // The rotation is a revision of the binding, not of its settings: an editor open on it stays current.
      setBindingEditRevision((current) => current?.id === binding.id && current.revision === binding.revision
        ? { id: binding.id, revision: rotation.bindingRevision } : current)
    }, 'Fresh Harness conversation started. The previous transcript remains available in Chat.')
  }

  const firstAccount = accounts.length === 0 && Boolean(draftPlugin)
  const toggleAccountForm = () => {
    if (firstAccount) {
      onSelectAccount(() => focusNextFrame(() => document.getElementById('channel-account-name')))
      return
    }
    const opening = !showAccountForm
    setShowAccountForm(opening)
    focusNextFrame(() => document.getElementById(opening ? 'channel-account-name' : 'channel-account-toggle'))
  }

  const createForm = draftPlugin && <form className={workspaceClasses.form} onChangeCapture={() => { accountDraftGenerationRef.current += 1 }} onSubmit={saveAccount}>
    <label><span>Name</span><input id="channel-account-name" maxLength={100} onChange={(event) => setAccountDraft({ ...accountDraft, name: event.target.value })} required value={accountDraft.name} /></label>
    <label><span>Adapter</span><select onChange={(event) => selectDraftPlugin(event.target.value)} value={accountDraft.type}>{plugins.map((plugin) => <option key={plugin.type} value={plugin.type}>{plugin.displayName}</option>)}</select></label>
    <ConfigurationFields fields={draftPlugin.configurationFields.filter((field) => field.kind !== 'secret')} values={accountDraft.values} onChange={(key, value) => setAccountDraft({ ...accountDraft, values: { ...accountDraft.values, [key]: value } })} />
    <button disabled={mutation} type="submit">Create account</button>
  </form>
  const accountRail = <>
    {!bindingsActive && <>
    <button aria-controls={firstAccount ? undefined : 'channel-account-panel'} aria-expanded={firstAccount ? undefined : showAccountForm} className="rail-action" disabled={plugins.length === 0 || mutation} id="channel-account-toggle" onClick={toggleAccountForm} type="button">
      <span className="rail-action-icon" aria-hidden="true"><Icon name="plus" /></span>
      <span><strong>Add account</strong><small>Connect an adapter identity</small></span>
      <span className="row-arrow" aria-hidden="true">{!firstAccount && showAccountForm ? '−' : '›'}</span>
    </button>
    {!firstAccount && <div className="rail-form" hidden={!showAccountForm} id="channel-account-panel">{createForm}</div>}
    </>}
    <div className="provider-rail-list settings-registry-list" aria-busy={loading}>
      {loading && accounts.length === 0 && <p className="muted" role="status">Loading channel accounts…</p>}
      {accounts.map((account) => {
        return <article className={`provider-rail-card channel-account-card ${account.id === selectedAccountId ? 'selected' : ''}`} key={account.id}>
          <div className="channel-account-card-heading">
            <button aria-current={account.id === selectedAccountId ? 'true' : undefined} className="provider-card-select" disabled={mutation} onClick={() => {
              const select = () => onSelectAccount(() => setSelectedAccountId(account.id))
              if (account.id === selectedAccountId) { if (!accountsActive) select() }
              else confirmBindingSwitch(select)
            }} type="button">
              <span><strong>{account.name}</strong><small>{plugins.find((plugin) => plugin.type === account.type)?.displayName ?? account.type} · {authenticationLabels[account.authenticationState]}</small></span>
              <span className={`status-chip ${account.enabled ? 'reachable' : 'unavailable'}`}>{account.enabled ? 'Enabled' : 'Disabled'}</span>
            </button>
          </div>
          <div className="provider-badges">
            <span>{account.bindingCount} {account.bindingCount === 1 ? 'binding' : 'bindings'}</span>
          </div>
        </article>
      })}
      {!loading && plugins.length === 0 && <p className="muted">No channel adapters installed.</p>}
      {!loading && plugins.length > 0 && accounts.length === 0 && <p className="muted">No channel accounts registered.</p>}
    </div>
  </>

  function selectBinding(binding: ChannelBinding) {
    if (mutation || binding.id === selectedBindingId) return
    confirmBindingSwitch(() => {
      // Focus belongs on the chosen row, not on the button that opened the form this closes.
      bindingReturnFocusRef.current = null
      closeBindingForm()
      setSelectedBindingId(binding.id)
      setSelectedAccountId(binding.accountId)
    })
  }

  function chooseDiscoveredChannel(channel: ChannelDirectoryEntry) {
    if (!channel.canBind) return
    setBindingDraft((current) => ({ ...current,
      nativeConversationId: channel.nativeConversationId, nativeThreadId: '', conversationKind: 'group',
      channelMode: channel.kind === 'voice' ? 'voice' : 'text',
      channelModeSourceId: channel.nativeConversationId,
      routingMode: channel.kind === 'forum' ? 'subconversation' : 'single',
      // Keep a user-entered label even when it happens to equal the previous channel name.
      ...(!current.displayName || current.displayNameFromDirectory
        ? { displayName: channel.name, displayNameFromDirectory: true } : {}),
    }))
  }

  /** Throws why a member cannot be added; the member search shows that beside the member. */
  function stageAllowedMember(user: ChannelDirectoryUser) {
    if (/[\r\n|]/.test(user.nativeUserId)) throw new Error('The selected member ID is invalid.')
    const users = parseAllowedUsers(bindingDraft.allowedUsers)
    if (users.some((entry) => entry.nativeUserId === user.nativeUserId)) return
    if (users.length >= 1_000) throw new Error('No more than 1,000 allowed users may be configured.')
    const label = (channelMemberLabel(user) ?? '').replace(/[\r\n]+/g, ' ')
    const line = label ? `${user.nativeUserId} | ${label}` : user.nativeUserId
    setBindingDraft((current) => ({ ...current, allowedUsers: [current.allowedUsers.trim(), line].filter(Boolean).join('\n') }))
  }

  const bindingKind = (binding: ChannelBinding) => binding.channelMode === 'voice' ? 'Voice' : binding.routingMode === 'subconversation' ? 'Forum' : 'Text'
  const bindingState = (binding: ChannelBinding) => binding.enabled ? binding.nativeAvailable ? 'Enabled' : 'Unavailable' : 'Disabled'
  const query = bindingQuery.trim().toLocaleLowerCase()
  const filteredBindings = bindings.filter((binding) => {
    return !query || [binding.displayName, binding.accountName, binding.agentName, binding.nativeConversationId,
      binding.nativeScopeId ?? '', binding.nativeConversationName ?? '', binding.channelType, binding.channelMode, bindingKind(binding), bindingState(binding), binding.projectName ?? ''].some((value) => value.toLocaleLowerCase().includes(query))
  })
  const bindingPrerequisite = !loading && !error && (accounts.length === 0 || agents.length === 0)
    ? accounts.length === 0
      ? <>Add an account in <a href={viewRouteHash('settings', 'channels')}>Settings → Channels</a> first.</>
      : agentListState === 'loading' ? 'Loading agents…'
      : agentListState === 'failed' ? 'The agent list could not be loaded. Check your connection and choose Retry loading agents.'
      : <>Create an agent in <a href={viewRouteHash('agents')}>Agents</a> first.</>
    : null
  const bindingRail = <>
    <button aria-label="Add binding" className="rail-action"
      aria-describedby={bindingPrerequisite ? 'binding-prerequisite' : undefined} disabled={mutation || accounts.length === 0 || agents.length === 0}
      onClick={() => confirmBindingSwitch(openNewBinding)} type="button"><span className="rail-action-icon" aria-hidden="true"><Icon name="plus" /></span>
      <span><strong>Add binding</strong><small>Connect a channel to an agent</small></span></button>
    {bindingPrerequisite && <p className="muted setup-hint" id="binding-prerequisite">{bindingPrerequisite}</p>}
    {(bindings.length > 0 || bindingQuery) && <div className="binding-directory-search"><label htmlFor="binding-search">Find a binding</label>
      <input id="binding-search" type="search" maxLength={500} value={bindingQuery} onChange={(event) => setBindingQuery(event.target.value)} placeholder="Name, agent, channel or status" /></div>}
    <div className={workspaceClasses.list} aria-label="Channel bindings" aria-busy={loading}>
      {loading && bindings.length === 0 && <p className="muted" role="status">Loading bindings…</p>}
      {filteredBindings.map((binding) => <button key={binding.id} type="button" className={workspaceClasses.row}
        disabled={mutation} aria-current={binding.id === selectedBindingId ? 'true' : undefined} onClick={() => selectBinding(binding)}>
        <span><strong>{binding.displayName}</strong><small>{plugins.find((plugin) => plugin.type === binding.channelType)?.displayName ?? binding.channelType} · {bindingKind(binding)} · {binding.agentName}{binding.projectName ? ` · ${binding.projectName}` : ''}</small><small>{binding.accountName}</small></span>
        <span className={`status-chip ${binding.enabled && binding.nativeAvailable ? 'reachable' : 'unavailable'}`}>{bindingState(binding)}</span>
      </button>)}
      {!loading && filteredBindings.length === 0 && <p className="muted" role="status">{query ? 'No matching bindings.' : 'No bindings yet.'}</p>}
    </div>
  </>
  const rail = bindingsActive ? bindingRail : accountRail

  const actions = bindingsActive ? <button type="button" disabled={loading || mutation} onClick={() => {
    void runtimePoll.current?.refreshNow()
    void voicePoll.current?.refreshNow()
    void keepingFocus(refreshBindings)()
  }}>Refresh bindings</button> : selectedAccount ? <>
    <button aria-label={`${selectedAccount.enabled ? 'Disable' : 'Enable'} ${selectedAccount.name}`} disabled={mutation || !selectedAccount.enabled && !accountAuthenticationReady(selectedAccount)} onClick={() => setAccountEnabled(!selectedAccount.enabled)} type="button">{selectedAccount.enabled ? 'Disable' : 'Enable'}</button>
    <ConfirmButton key={selectedAccount.id} className="danger" confirmLabel="Confirm delete" disabled={mutation} label={`Delete ${selectedAccount.name}`}
      message={`Delete channel account “${selectedAccount.name}”? Its bindings will be removed, but canonical Harness conversations and transcripts will be preserved.`}
      onConfirm={deleteAccount}>Delete</ConfirmButton>
  </> : null

  const feedback = (error || notice) && <>
    {error && <p className="error workspace-feedback" role="alert">{error}</p>}
    {notice && <p className="workspace-success workspace-feedback" role="status">{notice}</p>}
  </>
  const detail = <>
    {loading && !selectedAccount && !(accountsActive && firstAccount) && <WorkspaceEmptyState description="Fetching configured adapters and their routing state." headingLevel="h3" title="Loading channel accounts…" />}
    {accountsActive && firstAccount && <section className={workspaceClasses.surface} aria-labelledby="first-channel-account-title">
      <WorkspaceSurfaceHeader headingLevel="h3" title="Add your first channel account" titleId="first-channel-account-title"
        description="Choose an adapter and name this account. After you connect and enable it, use Channel Bindings to choose which agent can reply and who may talk to it." />
      {createForm}
    </section>}
    {!selectedAccount && !loading && !error && !(accountsActive && firstAccount) && <WorkspaceEmptyState
      description={bindingsActive ? bindingPrerequisite ?? 'Choose a binding or select Add binding from the list.'
        : plugins.length ? 'Select an account to manage its connection.' : 'No channel adapters are installed.'}
      headingLevel="h3" title={bindingsActive && accounts.length === 0 ? 'Connect a channel account' : 'No channel account selected'} />}
    {selectedAccount && <section aria-label={`${selectedAccount.name} ${bindingsActive ? 'channel bindings' : 'channel account settings'}`} className="channel-settings-selected-account channels-body">
          {!bindingsActive && <>
          {supportsAuthentication && <section aria-labelledby="channel-auth-title" className={`${workspaceClasses.surface} channel-auth-card`}>
            <WorkspaceSurfaceHeader description="Credentials are write-only and are handed directly to the adapter; Harness configuration responses never return them." headingLevel="h3" title="Authentication" titleId="channel-auth-title" />
            {credentialFields.length > 0 && <form className={workspaceClasses.form} onSubmit={configureAuthentication}>
              <ConfigurationFields fields={credentialFields} values={credentialValues} onChange={(key, value) => {
                accountDetailGeneration.current++
                setCredentialValues({ ...credentialValues, [key]: value })
              }} />
              {selectedAccount.enabled && <small>Disable the account before replacing credentials so only one adapter process can use its durable identity.</small>}
              <div className={workspaceClasses.toolbar}>
                {selectedAccount.authenticationState === 'authenticated' && <ConfirmButton key={selectedAccount.id} className="danger" confirmLabel="Confirm clear" disabled={mutation}
                  message={`Clear authentication for “${selectedAccount.name}”? The account will be disabled immediately.`}
                  onConfirm={clearAuthentication}>Clear authentication</ConfirmButton>}
                <button disabled={mutation || selectedAccount.enabled} type="submit">{selectedAccount.authenticationState === 'authenticated' ? 'Replace credentials' : 'Authenticate'}</button>
              </div>
            </form>}
          </section>}

          {selectedAccount.type === 'cloak' && <section aria-labelledby="channel-voice-follow-title" className={`${workspaceClasses.surface} channel-voice-follow-card`}>
            <WorkspaceSurfaceHeader description="When this Cloak user enters a voice channel that has an enabled binding, the bot joins it too." headingLevel="h3" title="Voice follow target" titleId="channel-voice-follow-title" />
            <form className={workspaceClasses.form} onSubmit={saveVoiceFollowTarget}>
              <label><span id="channel-voice-follow-label">Cloak user ID</span><input aria-describedby="channel-voice-follow-help" aria-labelledby="channel-voice-follow-label" maxLength={500} placeholder="cloak-user-id" value={voiceFollowTargetUserId} onChange={(event) => editFollowTarget(event.target.value)} /><small id="channel-voice-follow-help">One Cloak user ID; leave empty to stop following. The bot follows this person only into voice channels that have an enabled binding. Following does not let them talk to the agent: each binding’s allowed speakers decide that.</small></label>
              {followEdited && <p className="muted">The change to this target is unsaved.</p>}
              {followTargetName && <p className="muted">Following <strong>{followTargetName}</strong>.</p>}
              {followServers.length > 0 && selectedAccount.enabled && accountAuthenticationReady(selectedAccount) && <>
                {followServers.length > 1 && <label><span>Server to search</span><select aria-label="Server to search" value={followScope} onChange={(event) => setVoiceFollowScope(event.target.value)}>{followServers.map((server) => <option key={server.scopeId} value={server.scopeId}>{server.label}</option>)}</select></label>}
                <ChannelMemberSearch accountId={selectedAccount.id} accountRevision={selectedAccount.revision} scopeId={followScope} disabled={mutation}
                  active={accountsActive} request={request} onSelect={(user) => editFollowTarget(user.nativeUserId)}
                  action={{ label: 'Choose', done: (name) => `${name} chosen. Save target to follow them.`,
                    description: 'Find the person by the start of their username, display name or nickname instead of pasting an ID.' }} />
              </>}
              <div className={workspaceClasses.toolbar}>
                <button disabled={mutation || !followEdited} type="submit">{voiceFollowTargetUserId.trim() || !selectedAccount.voiceFollowTargetUserId ? 'Save target' : 'Stop following'}</button>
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
            {failuresError && <p className="error" role="status">The failures could not be listed: {failuresError}</p>}
            {failures && failures.accountId === selectedAccount.id && failures.items.length > 0 && <section aria-labelledby="channel-failures-title" className="channel-failures">
              <WorkspaceSurfaceHeader headingLevel="h4" title="What failed" titleId="channel-failures-title"
                description={`${failures.total > failures.items.length ? `The newest ${failures.items.length} of your ${failures.total} failures on this account; dismissing these shows the next ones` : 'Your failures on this account'}. Message text is not shown. Dismissing clears them from the counts; nothing is retried or deleted.`}
                actions={<button disabled={mutation} onClick={dismissFailures} type="button">{failures.total > failures.items.length ? `Dismiss these ${failures.items.length}` : failures.items.length === 1 ? 'Dismiss' : `Dismiss all ${failures.items.length}`}</button>} />
              <ul className="channel-failure-list">{failures.items.map((failure) => <li key={failure.id}>
                <span><strong>{channelFailureSummary(failure)}</strong><small>{failure.bindingName ?? 'No binding'} · <time dateTime={failure.at}>{formatDateTime(failure.at)}</time></small></span>
                {failure.detail && <small className="channel-failure-detail">{failure.detail}</small>}
              </li>)}</ul>
            </section>}
          </section>

          </>}
          {bindingsActive && <>
          <section aria-label="Channel binding" className={workspaceClasses.surface}>
            {/* The adapter's how-to belongs to the form; a saved binding's details need no heading above its own. */}
            {showBindingForm && <WorkspaceSurfaceHeader
              description={bindingPresentation?.helpText ?? 'A binding routes one exact channel to an agent; only the users you list can talk to it.'}
              headingLevel="h3"
              title={editingBindingId ? 'Edit binding' : 'New binding'}
            />}
            {!selectedAccount.enabled || !accountAuthenticationReady(selectedAccount)
              ? <p className="muted">Authenticate and enable this account in <a href={viewRouteHash('settings', 'channels')}>Settings → Channels</a> before adding routing.</p>
              : eligibleProviders.length === 0
                ? <p className="muted">Configure and enable a <a href={viewRouteHash('settings', 'connections')}>chat-capable provider</a> before adding routing.</p>
                : !canBind && <p className="muted">This adapter cannot accept inbound conversation bindings.</p>}
            {runtimeError && selectedAccount.enabled && <p className="error" role="status">The connection status could not be refreshed. Choose Refresh bindings to try again. {runtimeError}</p>}
            {runtime && runtime.status !== 'ready' && selectedAccount.enabled && <p className="error" role="status"><span>The “{selectedAccount.name}” account is not connected ({runtime.status}), so its bindings receive and send nothing until it is. See <a href={viewRouteHash('settings', 'channels')}>Settings → Channels</a>.</span></p>}
            {runtime?.lastError && <p className="error" role="status">{selectedAccount.name}: {runtime.lastError}</p>}
            <div hidden={!showBindingForm} id="channel-binding-panel">
            <form className={`${workspaceClasses.form} channel-binding-form`} onSubmit={saveBinding}>
              <label><span>Channel account</span><select aria-label="Channel account" id="channel-binding-account" disabled={mutation || editingBindingId !== null} value={selectedAccountId ?? ''} onChange={(event) => {
                const accountId = event.target.value
                confirmBindingSwitch(() => {
                  setPendingNewBinding(true)
                  setSelectedAccountId(accountId)
                })
              }}>{accounts.map((account) => <option key={account.id} value={account.id}>{account.name}</option>)}</select></label>
              {bindingPresentation && activeBindingKind && <>
              <label><span>{bindingFieldLabel(bindingPresentation.displayName)}</span><input aria-describedby="channel-binding-name-help" aria-label={bindingFieldLabel(bindingPresentation.displayName)} id="channel-binding-name" maxLength={200} placeholder={bindingPresentation.displayName.placeholder ?? undefined} required={bindingPresentation.displayName.required} value={bindingDraft.displayName} onChange={(event) => setBindingDraft({ ...bindingDraft, displayName: event.target.value, displayNameFromDirectory: false })} /><small id="channel-binding-name-help">{bindingPresentation.displayName.helpText}</small></label>
              {bindingDraft.channelMode === 'text' && <label><span>Project</span><select aria-describedby="channel-binding-project-help" aria-label="Project" value={bindingDraft.projectId} onChange={(event) => setBindingProject(event.target.value)}><option value="">No project (conversation binding)</option>{bindingDraft.projectId && !projects.some((project) => project.id === bindingDraft.projectId) && <option value={bindingDraft.projectId}>{bindings.find((binding) => binding.id === editingBindingId)?.projectName ?? 'Saved project'} (unavailable)</option>}{projects.map((project) => <option disabled={!project.ready} key={project.id} value={project.id}>{project.name}{project.ready ? '' : ' (being created)'}</option>)}</select><small id="channel-binding-project-help">{projectsError ? `Projects could not be loaded (${projectsError}); the list may be incomplete. ` : ''}{bindingDraft.projectId ? bindingDraft.routingMode === 'subconversation' ? 'Coding binding: each forum post is a coding conversation of this project with its own branch and worktree. Allowed users can use /plan, /build, /undo and /pr.' : 'Coding binding: the channel is one coding conversation of this project on its own branch; /new starts a fresh branch from the default branch. Allowed users can use /plan, /build, /undo and /pr.' : 'Choose a project to make this a coding binding. Changing the project later starts fresh conversations; earlier branches are kept.'}</small></label>}
              <label><span>Agent</span><select aria-describedby="channel-binding-agent-help" aria-label="Agent" required value={bindingDraft.agentId} onChange={(event) => setBindingDraft({ ...bindingDraft, agentId: event.target.value })}>{agents.map((agent) => <option key={agent.id} value={agent.id}>{agent.name}</option>)}</select><small id="channel-binding-agent-help">Changing the agent later starts a fresh conversation with the new agent.</small></label>
              <label><span>Provider</span><select aria-describedby={providerCatalogError ? 'channel-binding-provider-help channel-binding-provider-error' : 'channel-binding-provider-help'} aria-invalid={Boolean(providerCatalogError)} aria-label="Provider" id="channel-binding-provider" required value={bindingDraft.providerId} onChange={(event) => setBindingProvider(event.target.value)}>{!eligibleProviders.some((provider) => provider.id === bindingDraft.providerId) && bindingDraft.providerId && <option value={bindingDraft.providerId}>{providers.find((provider) => provider.id === bindingDraft.providerId)?.name ?? 'Saved provider'} (unavailable)</option>}{eligibleProviders.map((provider) => <option key={provider.id} value={provider.id}>{provider.name}</option>)}</select><small id="channel-binding-provider-help">{bindingDraft.routingMode === 'subconversation' ? 'The provider new forum posts start with. Existing posts keep their own selection.' : 'The provider this channel’s conversation uses.'}</small></label>
              <label><span>Model</span><select aria-describedby={providerCatalogError ? 'channel-binding-model-help channel-binding-provider-error' : 'channel-binding-model-help'} aria-invalid={Boolean(providerCatalogError)} aria-label="Model" disabled={providerCatalogLoading || providerCatalog?.availability !== 'available'} required value={bindingDraft.model} onChange={(event) => setBindingModel(event.target.value)}>{bindingDraft.model && !selectedProviderModel && <option value={bindingDraft.model}>{bindingDraft.model}{providerCatalogLoading ? ' (loading…)' : ' (unavailable)'}</option>}{providerCatalog?.availability === 'available' && providerCatalog.models.map((model) => <option key={model.id} value={model.id}>{providerModelLabel(model)}</option>)}</select><small id="channel-binding-model-help">/model in the channel changes it later.</small></label>
              <label><span>Thinking</span><select aria-describedby="channel-binding-thinking-help" aria-label="Thinking" disabled={providerCatalogLoading || !selectedProviderModel || selectedReasoningEfforts === null || selectedReasoningEfforts.length === 0} value={bindingDraft.reasoningEffort ?? ''} onChange={(event) => setBindingDraft({ ...bindingDraft, reasoningEffort: event.target.value || null })}>{selectedReasoningEfforts === null ? <option value="">Effort selection unavailable</option> : <option value="">Provider default</option>}{bindingDraft.reasoningEffort !== null && !selectedReasoningEfforts?.includes(bindingDraft.reasoningEffort) && <option value={bindingDraft.reasoningEffort}>{bindingDraft.reasoningEffort} (unavailable)</option>}{selectedReasoningEfforts?.map((effort) => <option key={effort} value={effort}>{effort}</option>)}</select><small id="channel-binding-thinking-help">{bindingDraft.routingMode === 'subconversation' ? 'The thinking level new forum posts start with; /think changes only the post it is sent in.' : '/think in the channel changes it later. A fresh conversation (/new) keeps the provider, model and thinking level in use.'}</small></label>
              {providerCatalogError && <div className="error channel-provider-selection-error" role="alert">
                <span id="channel-binding-provider-error">{providerCatalogError}</span>
                <button type="button" onClick={() => { document.getElementById('channel-binding-provider')?.focus(); setCatalogAttempt(value => value + 1) }}>Retry models</button>
              </div>}
              <label><span>Conversation type</span><select aria-describedby="channel-binding-kind-help" aria-label="Conversation type" value={bindingDraft.conversationKind} onChange={(event) => setBindingConversationKind(event.target.value as 'direct' | 'group')}>{supportedKinds.map((kind) => <option key={kind} value={kind}>{bindingPresentation[kind]?.label ?? kind}</option>)}</select><small id="channel-binding-kind-help">{activeBindingKind.helpText}</small></label>
              {bindingDraft.conversationKind === 'group' && !bindingPresentation.discoverTopology && (supportsSubconversations || supportsVoice) && <label><span>Channel format</span><select aria-describedby="channel-binding-format-help" aria-label="Channel format" value={bindingDraft.channelMode === 'voice' ? 'voice' : bindingDraft.routingMode === 'subconversation' ? 'forum' : 'text'} onChange={(event) => setChannelFormat(event.target.value as 'text' | 'forum' | 'voice')}>{supportsTextForActiveKind && <option value="text">Text channel — one conversation</option>}{supportsSubconversations && <option value="forum">{activeBindingKind.subconversations!.label}</option>}{supportsVoice && <option value="voice">Voice channel — full duplex</option>}</select><small id="channel-binding-format-help">{bindingDraft.channelMode === 'voice' ? 'The bot joins this voice channel, listens to the allowed speakers and answers aloud.' : bindingDraft.routingMode === 'subconversation' ? activeBindingKind.subconversations!.helpText : 'All allowed messages in this channel share one active Harness conversation.'}</small></label>}
              {activeBindingKind.scopeId && <label><span>{bindingFieldLabel(activeBindingKind.scopeId)}</span><input aria-describedby="channel-binding-scope-help" aria-label={bindingFieldLabel(activeBindingKind.scopeId)} maxLength={500} placeholder={activeBindingKind.scopeId.placeholder ?? undefined} required={activeBindingKind.scopeId.required} value={bindingDraft.nativeScopeId} onChange={(event) => setBindingDraft({ ...bindingDraft, nativeScopeId: event.target.value, nativeConversationId: '', nativeThreadId: '' })} /><small id="channel-binding-scope-help">{activeBindingKind.scopeId.helpText}</small></label>}
              {showBindingForm && selectedAccount.type === 'cloak' && bindingDraft.conversationKind === 'group' && <ChannelDirectoryPicker
                accountId={selectedAccount.id} accountRevision={selectedAccount.revision} scopeId={bindingDraft.nativeScopeId} selectedChannelId={bindingDraft.nativeConversationId}
                disabled={mutation} active={active && bindingsActive && selectedAccount.enabled && accountAuthenticationReady(selectedAccount)} request={request} onSelect={chooseDiscoveredChannel} />}
              <label><span>{bindingFieldLabel(activeBindingKind.conversationId)}</span><input aria-describedby="channel-binding-conversation-help" aria-label={bindingFieldLabel(activeBindingKind.conversationId)} maxLength={500} placeholder={activeBindingKind.conversationId.placeholder ?? undefined} required={activeBindingKind.conversationId.required} value={bindingDraft.nativeConversationId} onChange={(event) => setBindingDraft({ ...bindingDraft, nativeConversationId: event.target.value })} /><small id="channel-binding-conversation-help">{activeBindingKind.conversationId.helpText}</small></label>
              {activeBindingKind.threadId && <label><span>{bindingFieldLabel(activeBindingKind.threadId)}</span><input aria-describedby="channel-binding-thread-help" aria-label={bindingFieldLabel(activeBindingKind.threadId)} maxLength={500} placeholder={activeBindingKind.threadId.placeholder ?? undefined} required={activeBindingKind.threadId.required} value={bindingDraft.nativeThreadId} onChange={(event) => setBindingDraft({ ...bindingDraft, nativeThreadId: event.target.value })} /><small id="channel-binding-thread-help">{activeBindingKind.threadId.helpText}</small></label>}
              {showBindingForm && selectedAccount.type === 'cloak' && bindingDraft.nativeScopeId && <ChannelMemberSearch
                accountId={selectedAccount.id} accountRevision={selectedAccount.revision} scopeId={bindingDraft.nativeScopeId} channelId={bindingDraft.nativeConversationId.trim() || undefined}
                disabled={mutation} active={active && bindingsActive && selectedAccount.enabled && accountAuthenticationReady(selectedAccount)} request={request} onSelect={stageAllowedMember} />}
              <label className="channel-users-field"><span>{bindingDraft.channelMode === 'voice' ? 'Allowed speakers' : bindingFieldLabel(bindingPresentation.allowedUsers)}</span><textarea aria-describedby="channel-binding-users-help" aria-label={bindingDraft.channelMode === 'voice' ? 'Allowed speakers' : bindingFieldLabel(bindingPresentation.allowedUsers)} required={bindingPresentation.allowedUsers.required} rows={6} value={bindingDraft.allowedUsers} onChange={(event) => setBindingDraft({ ...bindingDraft, allowedUsers: event.target.value })} placeholder={bindingPresentation.allowedUsers.placeholder ?? undefined} /><small id="channel-binding-users-help">{bindingDraft.channelMode === 'voice' ? 'The people whose speech the agent answers: one user ID per line, optionally followed by “ | Name”. Other speech in the room may still be transcribed as live context.' : bindingPresentation.allowedUsers.helpText}</small></label>
              {bindingDraft.channelMode === 'voice' && <label className="checkbox-label"><input aria-describedby="channel-binding-agent-name-help" aria-label="Require the agent to be addressed" checked={bindingDraft.requireAgentName} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, requireAgentName: event.target.checked })} /><span>Require the agent to be addressed<small id="channel-binding-agent-name-help">Authorized speech is still transcribed. Name calls address the agent at the start, after a greeting such as “hey”, or after a comma at the end. Sidechat reply decisions can also admit speech when enabled.</small></span></label>}
              {bindingDraft.channelMode === 'text' && bindingDraft.conversationKind === 'group' && <label className="checkbox-label"><input aria-describedby="channel-binding-addressed-help" aria-label="Require the agent to be addressed" checked={bindingDraft.requireAgentName} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, requireAgentName: event.target.checked })} /><span>Require the agent to be addressed<small id="channel-binding-addressed-help">For a channel where people also talk to each other. Mentions of the bot, replies to its messages, and calls to the agent by name address it{agents.find((agent) => agent.id === bindingDraft.agentId)?.name ? ` (“${agents.find((agent) => agent.id === bindingDraft.agentId)!.name}”)` : ''} (at the start, after a greeting, or after a comma at the end; “tell Nova…” only talks about it). Sidechat reply decisions can also admit messages when enabled. Up to 20 recent unaddressed messages from allowed users are carried into the next addressed turn as context. Commands and answers to its questions always work.</small></span></label>}
              {bindingDraft.channelMode === 'voice' && <label className="checkbox-label"><input aria-describedby="channel-binding-voice-coalescing-help" aria-label="Combine rapid voice messages" checked={bindingDraft.voiceCoalescing} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, voiceCoalescing: event.target.checked })} /><span>Combine rapid voice messages<small id="channel-binding-voice-coalescing-help">When people speak to the agent in quick succession, before it starts answering, it stops and answers everything they said in one reply.</small></span></label>}
              {bindingDraft.channelMode === 'voice' && <BindingStopWordsField agentName={agents.find((agent) => agent.id === bindingDraft.agentId)?.name ?? ''} phrases={bindingDraft.voiceStopPhrases} onChange={(voiceStopPhrases) => setBindingDraft({ ...bindingDraft, voiceStopPhrases })} />}
              {bindingDraft.conversationKind === 'group' && <label className="checkbox-label"><input aria-describedby="channel-binding-multi-user-help" aria-label="Multi-user channel" checked={bindingDraft.multiUser} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, multiUser: event.target.checked, allowMemoryLookups: false, activeMemory: false, sidechatEnabled: false })} /><span>Multi-user channel<small id="channel-binding-multi-user-help">Several people share this channel: each message reaches the agent prefixed with its sender’s name, as “[user: NAME]: message”, and the agent is told how to read that prefix.</small></span></label>}
              {bindingDraft.conversationKind === 'group' && bindingDraft.multiUser && <label className="checkbox-label"><input aria-describedby="channel-binding-memory-lookups-help" aria-label="Allow memory lookups" checked={bindingDraft.allowMemoryLookups} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, allowMemoryLookups: event.target.checked, activeMemory: event.target.checked && bindingDraft.activeMemory })} /><span>Allow memory lookups<small id="channel-binding-memory-lookups-help">Off by default: here the agent cannot search or read its memory, so what it remembers from your private conversations, notes and Wiki is not revealed to the other people in this channel. It still remembers this channel for your private conversations. Turn on only if everyone here may see what the agent remembers; it also makes Active memory available below.</small></span></label>}
              {bindingDraft.conversationKind === 'group' && bindingDraft.multiUser && bindingDraft.requireAgentName && <label className="checkbox-label"><input aria-describedby="channel-binding-sidechat-help" aria-label="Sidechat reply decisions" checked={bindingDraft.sidechatEnabled} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, sidechatEnabled: event.target.checked })} /><span>Sidechat reply decisions<small id="channel-binding-sidechat-help">Sidechat uses recent conversation to decide whether to answer messages that don’t call the agent by name. Name calls still work, as do mentions and replies in text.</small></span></label>}
              <NodeSelectField assignment={editingBinding ?? { nodeId: null, node: null }} coding={bindingDraft.channelMode === 'text' && Boolean(bindingDraft.projectId)} id="channel-binding-node" multiUser={bindingDraft.conversationKind === 'group' && bindingDraft.multiUser} onChange={(nodeId) => setBindingDraft({ ...bindingDraft, nodeId })} onRestrictedChange={(nodeRestricted) => setBindingDraft({ ...bindingDraft, nodeRestricted })} request={request} restricted={bindingDraft.nodeRestricted} value={bindingDraft.nodeId} />
              {bindingDraft.channelMode === 'text' && supportsRichResponses && <>
                <label className="checkbox-label"><input aria-describedby="channel-binding-thinking-embed-help" aria-label="Show thinking in replies" checked={bindingDraft.showThinking} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, showThinking: event.target.checked })} /><span>Show thinking in replies<small id="channel-binding-thinking-embed-help">Adds an excerpt of the agent’s thinking to its replies in the channel. The full thinking stays in the Harness transcript either way.</small></span></label>
                <label className="checkbox-label"><input aria-describedby="channel-binding-usage-embed-help" aria-label="Show token usage in replies" checked={bindingDraft.showTokenUsage} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, showTokenUsage: event.target.checked })} /><span>Show token usage in replies<small id="channel-binding-usage-embed-help">Adds the context and token use of the turn at the bottom of its replies in the channel.</small></span></label>
              </>}
              {bindingDraft.channelMode === 'text' && bindingDraft.projectId && <label className="checkbox-label"><input aria-describedby="channel-binding-diff-help" aria-label="Attach diff" checked={bindingDraft.attachDiff} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, attachDiff: event.target.checked })} /><span>Attach diff<small id="channel-binding-diff-help">Replies after a turn that changed files always end with a short change summary. With this on they also carry the turn’s patch as a .diff file (cut at 256 KiB).</small></span></label>}
              <BindingToolsField key={editingBindingId ?? selectedAccountId} disabled={bindingDraft.disabledTools} error={toolCatalogError} onChange={(disabledTools) => setBindingDraft({ ...bindingDraft, disabledTools })} retry={() => setToolCatalogAttempt((attempt) => attempt + 1)} tools={toolCatalog} />
              <BindingActiveMemoryField activeMemory={bindingDraft.activeMemory} allowMemoryLookups={bindingDraft.conversationKind === 'group' && bindingDraft.multiUser && bindingDraft.allowMemoryLookups} disabledTools={bindingDraft.disabledTools} multiUser={bindingDraft.conversationKind === 'group' && bindingDraft.multiUser} onChange={(value) => setBindingDraft({ ...bindingDraft, ...value })} summarize={bindingDraft.activeMemorySummarize} />
              <label className="checkbox-label"><input checked={bindingDraft.enabled} type="checkbox" onChange={(event) => setBindingDraft({ ...bindingDraft, enabled: event.target.checked })} /><span>Binding enabled</span></label>
              </>}
              <div className={workspaceClasses.toolbar}><button disabled={!activeBindingKind || !canBind || mutation || bindingWriteUnconfirmed || supportedKinds.length === 0 || providerCatalogLoading || !providerSelectionReady} type="submit">{editingBindingId ? 'Save binding' : 'Create binding'}</button><button onClick={closeBindingForm} type="button">Cancel</button></div>
            </form>
            </div>
            <div className="channel-binding-list">
              {(selectedBinding && selectedBinding.accountId === selectedAccountId ? [selectedBinding] : []).map((binding) => {
                const kind = bindingPresentation?.[binding.conversationKind]
                return <article className="channel-binding" key={binding.id}>
                  <div><strong>{binding.displayName}</strong><small>{binding.channelMode === 'voice' ? 'Voice channel' : binding.routingMode === 'subconversation' ? kind?.subconversations?.label ?? 'One conversation per sub-conversation' : binding.conversationKind === 'group' ? 'Text channel — one conversation' : kind?.label ?? binding.conversationKind} · {binding.agentName} · {binding.enabled ? binding.nativeAvailable ? 'enabled' : `native route unavailable${binding.nativeAvailabilityReason ? ` (${binding.nativeAvailabilityReason.replaceAll('_', ' ')})` : ''}` : binding.suspendedReason ? `suspended (${binding.suspendedReason.replaceAll('_', ' ')}); re-enable to resume` : 'disabled'}</small></div>
                  <dl><div><dt>{selectedPlugin?.displayName ?? 'Native'} channel</dt><dd>{bindingPlaceText(binding, channelNameLookupFor(binding, channelName))}</dd></div><div><dt>{binding.channelMode === 'voice' ? 'Allowed speakers' : 'Allowed users'}</dt><dd>{binding.allowedUsers.filter((user) => user.enabled).length}</dd></div>{binding.projectName && <div><dt>Coding project</dt><dd>{binding.projectName} · {binding.routingMode === 'subconversation' ? 'a branch per post' : 'one branch; /new starts another'} · {binding.attachDiff ? 'diff attached' : 'summary only'}</dd></div>}{binding.conversationKind === 'group' && <div><dt>Multi-user channel</dt><dd>{binding.multiUser ? 'on · each message carries its sender’s name' : 'off'}</dd></div>}{binding.multiUser && <div><dt>Sidechat reply decisions</dt><dd>{binding.sidechatEnabled ? binding.requireAgentName ? 'on' : 'on · inactive while the agent answers every message' : 'off'}</dd></div>}{binding.multiUser && <div><dt>Memory lookups</dt><dd>{binding.allowMemoryLookups ? 'allowed · people here may learn what the agent remembers' : 'off · the agent cannot search or read its memory here'}</dd></div>}{binding.channelMode === 'voice' && <div><dt>Voice trigger</dt><dd>{binding.requireAgentName ? binding.sidechatEnabled ? `Name calls to ${binding.agentName} and Sidechat decisions` : `Only when ${binding.agentName} is called by name` : 'All authorized speech'}</dd></div>}{binding.channelMode === 'text' && binding.conversationKind === 'group' && <div><dt>Responds to</dt><dd>{binding.requireAgentName ? binding.sidechatEnabled ? 'Mentions, replies, name calls, and Sidechat decisions' : 'Mentions, replies, and name calls' : 'Every message from allowed users'}</dd></div>}{binding.channelMode === 'voice' && <div><dt>Rapid voice messages</dt><dd>{binding.voiceCoalescing ? 'combined into one reply' : 'answered one by one'}</dd></div>}{binding.channelMode === 'voice' && <div><dt>Stop words</dt><dd>{binding.voiceStopPhrases.map((phrase) => `“${phrase}”`).join(', ')}</dd></div>}<div><dt>Tools</dt><dd>{bindingToolsSummary(binding.disabledTools, toolCatalog)}</dd></div><div><dt>Active memory</dt><dd>{bindingActiveMemorySummary(binding)}</dd></div><div><dt>Tools run on</dt><dd>{bindingNodeSummary(binding.node ? nodeOptionLabel(binding.node) : 'Harness', binding.nodeRestricted, binding.projectId !== null, binding.node?.kind === 'device' ? nodeOptionLabel(binding.node) : null)}</dd></div><div><dt>{binding.routingMode === 'subconversation' ? 'New-child defaults' : 'Provider'}</dt><dd>{binding.providerName} · {binding.selectedModel} · {binding.reasoningEffort ?? 'provider-default thinking'}</dd></div>{binding.channelMode === 'text' && supportsRichResponses && <div><dt>Shown in replies</dt><dd>{binding.showThinking ? 'thinking' : 'no thinking'} · {binding.showTokenUsage ? 'token usage' : 'no token usage'}</dd></div>}{binding.channelMode === 'voice' && <div><dt>Voice session</dt><dd>{voiceSession === null ? voiceError ? 'status unavailable' : 'checking…' : bindingVoiceSummary(voiceSession, binding)}</dd></div>}</dl>
                  <div className={workspaceClasses.toolbar}>
                    <button aria-label={`${binding.routingMode === 'subconversation' ? 'Open defaults for' : binding.channelMode === 'voice' ? 'Open voice transcript for' : 'Open chat for'} ${binding.displayName}`} disabled={mutation} onClick={() => onOpenConversation(binding.agentId, binding.conversationId)} type="button">{binding.routingMode === 'subconversation' ? 'Open defaults' : binding.channelMode === 'voice' ? 'Open voice transcript' : 'Open chat'}</button>
                    {binding.routingMode === 'single' && <ConfirmButton confirmLabel="Confirm fresh start" disabled={mutation} label={`Start fresh conversation for ${binding.displayName}`}
                      message={`Start a fresh Harness conversation for “${binding.displayName}”? The current conversation and transcript will be preserved.`}
                      onConfirm={() => startFreshConversation(binding)}>Start fresh</ConfirmButton>}
                    {binding.channelMode === 'voice' && (bindingVoiceJoined(voiceSession, binding)
                      ? <button disabled={mutation} onClick={() => controlVoice(binding, 'leave')} type="button">Leave voice</button>
                      : <button disabled={mutation || !binding.enabled || !binding.nativeAvailable || runtime?.status !== 'ready'} onClick={() => controlVoice(binding, 'join')} type="button">Join voice</button>)}
                    <button aria-label={showBindingForm ? 'Back to editor' : `Edit ${binding.displayName}`} disabled={mutation} onClick={() => {
                      if (showBindingForm) document.getElementById('channel-binding-name')?.focus()
                      else openEditBinding(binding)
                    }} type="button">{showBindingForm ? 'Back to editor' : 'Edit'}</button>
                    <ConfirmButton className="danger" confirmLabel="Confirm remove" disabled={mutation} label={`Remove ${binding.displayName}`}
                      message={`Remove routing for “${binding.displayName}”? Its Harness conversations and transcripts will be preserved.`}
                      onConfirm={() => deleteBinding(binding)}>Remove</ConfirmButton>
                  </div>
                  <BindingAccessPanel key={binding.id} binding={binding} account={selectedAccount} active={active && bindingsActive}
                    editing={showBindingForm} mutation={mutation} request={request} pollMilliseconds={CHANNEL_ACTIVE_POLL_MS} voiceSession={voiceError ? null : voiceSession}
                    onSave={async (allowedUsers) => {
                      const saved = await mutate(async () => {
                        await request(`/api/channel-bindings/${encodeURIComponent(binding.id)}/allowed-users`, jsonRequest({ expectedRevision: binding.revision,
                          allowedUsers: allowedUsers.map(({ nativeUserId, displayName, enabled }) => ({ nativeUserId, displayName, enabled })) }, 'PUT'))
                      }, 'Binding access updated.')
                      if (!saved) throw new Error('Access update was not confirmed. Review the refreshed access before trying again.')
                    }} />
                  {binding.channelMode === 'voice' && <BindingVoiceActivity key={`activity-${binding.id}`} active={active && bindingsActive && !showBindingForm} agentName={binding.agentName} bindingId={binding.id} request={request} />}
                </article>
              })}
              {!selectedBinding && !showBindingForm && <p className="muted">Select a binding to see its details, or add a new one.</p>}
            </div>
            {selectedBindings.some((binding) => binding.routingMode === 'subconversation') && <p className="muted">Each forum post becomes its own conversation when its first allowed message arrives. It appears in Chat under this agent, and /new inside a post restarts only that post. “Open defaults” shows the settings new posts start with.</p>}
            {voiceError && <p className="error" role="status">Voice session status could not be refreshed: {voiceError}</p>}
            {selectedBindings.some((binding) => binding.channelMode === 'voice') && <>
              {missingSpeechRoles.length > 0 && <p className="error" role="status"><span>No default {missingSpeechRoles.join(' or ')} provider is set, so the agent cannot {missingSpeechRoles.length === 2 ? 'hear or answer in' : missingSpeechRoles[0] === 'speech-to-text' ? 'hear' : 'answer aloud in'} this voice channel. Choose {missingSpeechRoles.length === 2 ? 'them' : 'one'} in <a href={viewRouteHash('settings', 'connections')}>Settings → Connections</a>.</span></p>}
              <p className="muted">The agent hears the room through the default speech-to-text provider (when the Cloak server grants the bot <code>voice_listen</code>) and answers through the default text-to-speech provider. Only allowed speakers get an answer.</p>
            </>}
            <p className="muted">Only new messages from allowed users reach the agent. Harness never imports or searches a channel’s earlier history.</p>
          </section>
          </>}
      </section>}
  </>

  return <>{children({
    accountCount: accounts.length,
    bindingCount: bindings.length,
    feedback,
    actions,
    detail,
    description: selectedAccount
      ? selectedAccount.authenticationDisplayName ?? authenticationLabels[selectedAccount.authenticationState]
      : loading ? 'Fetching configured adapter identities.' : 'External accounts and default-deny routing.',
    rail,
    title: bindingsActive ? showBindingForm && !editingBindingId ? 'New binding' : selectedBinding?.displayName ?? 'Channel bindings' : selectedAccount?.name ?? 'Channel accounts',
  })}{discardDialog}</>
}
