import { lazy, memo, useEffect, useImperativeHandle, useLayoutEffect, useRef, useState, type Dispatch, type FormEvent, type Ref, type RefObject, type SetStateAction } from 'react'
import { readStorageGovernanceStatus } from './storageGovernance.ts'
import { decodeHttpsAutomationStatus, httpsConfigurationBody } from './httpsAutomation.ts'
import { providerDiscoverySourceMatches, type ProviderDiscoverySource } from './providerDiscovery.ts'
import {
  reservePercentage,
  tokensFromPercentage,
  validateExecTimeoutSeconds,
  validateInteractiveSessionLimit,
  validateReservedCompletionTokens,
  validateGoalLedgerMaxTokens,
  validateDeviceCaptureRetentionDays,
  validateSummaryTargetCharacters,
} from './runtimeSettings.ts'
import {
  providerDraft,
  decodeRegistryProviderStatus,
  providerStatusRequestIsCurrent,
  providerSupports,
  statusDescribesProvider,
  validateProviderDraft,
  withoutProviderCredentialSecrets,
  type ProviderDraft,
  type ProviderDraftErrors,
  type ProviderRecord,
  type ProviderPluginDescriptor,
  type ProviderStatusRequestIdentity,
} from './providerRegistry.ts'
import type { ProviderModelCatalog } from './providerSelection.ts'
import type { ProviderDeletionPreview } from './providerDeletion.ts'
import { createProviderRegistryActions, createRuntimeSettingsActions } from './settingsActions.ts'
import type { SettingsRegistryId, SettingsSectionId } from './workspaceNavigation.ts'
import { api, jsonRequest } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import type {
  Agent,
  GoalLedgerDeploymentStatus,
  HttpsAutomationStatus,
  ProviderOutage,
  ProviderStatus,
  RegistryProviderStatus,
  RuntimeSettings,
  StorageGovernanceStatus,
} from './appTypes.ts'
import { LazyView } from './ViewLoading.tsx'
import { useSkillModeSetting } from './SkillModeSettings.tsx'
import { useStableCallback, type WorkspaceControls } from './workspaceControls.ts'
import { useDiscardConfirmation, useLeaveGuard, useSessionDraft } from './DiscardChangesDialog.tsx'
import { SettingsDirtyContext } from './settingsDirty.ts'
import { focusableByScript, focusIfDropped, keepingFocus } from './focusRestore.ts'

const SettingsPanel = lazy(() => import('./SettingsPanel.tsx').then((module) => ({ default: module.SettingsPanel })))

type SettingsSection = SettingsSectionId
type SettingsRegistry = SettingsRegistryId

const SETTINGS_SECTION_PRESENTATION: Record<SettingsSection, { title: string; description: string }> = {
  connections: {
    title: 'Connections',
    description: 'Default providers and browser trust (HTTPS).',
  },
  accounts: {
    title: 'Accounts',
    description: 'Who can sign in to this Harness. Metadata and administrative actions only: nothing here shows an account’s private content.',
  },
  channels: {
    title: 'Channels',
    description: 'External accounts, authentication, and default-deny routing.',
  },
  mcp: {
    title: 'MCP servers',
    description: 'Remote MCP servers whose tools your agents can use.',
  },
  runtime: {
    title: 'Runtime',
    description: 'Context allocation, native command limits and subagent limits.',
  },
  'web-search': {
    title: 'Web Search',
    description: 'Instance-wide Brave search, protected credentials, and access defaults.',
  },
  ebay: {
    title: 'eBay',
    description: 'Instance-wide eBay listing search for agents, its encrypted keyset and marketplace.',
  },
  commands: {
    title: 'Commands',
    description: 'Shared slash-command templates for every account\'s conversations.',
  },
  'language-packs': {
    title: 'Language packs',
    description: 'Language servers, formatters and toolchains installed onto the shared tools volume.',
  },
  storage: {
    title: 'Storage',
    description: 'What Harness stores, and when it removes old data by itself.',
  },
  rules: {
    title: 'Rules',
    description: 'Deny rules for tools, shell commands and paths, by scope.',
  },
  feedback: {
    title: 'Feedback',
    description: 'What every account sent with the Feedback button, to triage.',
  },
}

export type SettingsWorkspaceHandle = {
  /** Reload runtime, HTTPS and storage status when the Settings view is opened. */
  open(): void
  /** Show Settings → Rules limited to the global rules and one project's rules. */
  openProjectRules(project: RulesProjectFilter): void
  /** Show one Settings section, closing any open provider (the "Go to" palette, Back and Forward). False when the
   * shown form holds unsaved edits: the switch then waits for the answer to "Discard unsaved changes?". */
  openSection(section: SettingsSection): boolean
}

export type RulesProjectFilter = { id: string; name: string }

type SettingsWorkspaceProps = {
  /** Whether the Settings view is shown. Hidden, the owner keeps provider drafts
   * while its live status requests and polling stop. */
  active: boolean
  channelBindingsActive: boolean
  controls: WorkspaceControls
  agents: Agent[]
  agentListState: 'loading' | 'failed' | 'ready'
  providers: ProviderRecord[]
  /** Instance default roles whose former provider is gone and that have no fallback until one is chosen. */
  unavailableDefaultRoles: string[]
  /** Shared providers that are down now (GET /api/provider-outages); read again when Settings opens. */
  providerOutages: ProviderOutage[] | 'unavailable' | null
  refreshProviderOutages: () => void
  providerPlugins: ProviderPluginDescriptor[]
  providersLoading: boolean
  /** The latest read of the provider list failed: an empty list is unknown, not empty. */
  providersReadFailed: boolean
  setProvidersLoading: Dispatch<SetStateAction<boolean>>
  providerLoadGenerationRef: RefObject<number>
  loadProviders: (signal?: AbortSignal) => Promise<boolean>
  providerError: string | null
  setProviderError: Dispatch<SetStateAction<string | null>>
  providerStatus: ProviderStatus | null
  runtimeSettings: RuntimeSettings | null
  settingsSection: SettingsSection
  setSettingsSection: Dispatch<SetStateAction<SettingsSection>>
  settingsRegistry: SettingsRegistry
  setSettingsRegistry: Dispatch<SetStateAction<SettingsRegistry>>
  selectedSettingsProviderId: string | null
  setSelectedSettingsProviderId: Dispatch<SetStateAction<string | null>>
  selectedSettingsProviderIdRef: RefObject<string | null>
  ref?: Ref<SettingsWorkspaceHandle>
}

/** Owner of settings drafts, shared provider registry edits, HTTPS and storage
 * state. The view itself is a lazily loaded SettingsPanel. */
export const SettingsWorkspace = memo(function SettingsWorkspace(props: SettingsWorkspaceProps) {
  const settings = useSettingsController(props)
  const visible = props.active || props.channelBindingsActive
  const [visited, setVisited] = useState(visible)
  const initialized = useRef(false)
  useEffect(() => { if (visible) setVisited(true) }, [visible])
  const open = useStableCallback(() => {
    initialized.current = true
    void settings.loadRuntimeSettings()
    void settings.loadHttpsAutomation()
  })
  const openProjectRules = useStableCallback((project: RulesProjectFilter) => settings.openProjectRules(project))
  const openSection = useStableCallback((section: SettingsSection) => settings.openExternalSection(section))
  useImperativeHandle(props.ref, () => ({ open, openProjectRules, openSection }), [open, openProjectRules, openSection])
  // Which shared providers are down now, for their cards: read each time Settings is shown, and only when there is a
  // provider to mark.
  const hasProviders = props.providers.length > 0
  const { refreshProviderOutages } = props
  useEffect(() => { if (props.active && hasProviders) refreshProviderOutages() }, [props.active, hasProviders, refreshProviderOutages])
  useEffect(() => {
    // A direct/restored Settings route has no navigation click to call open().
    // Normal navigation already initializes synchronously through that handle.
    if (props.active && !initialized.current) open()
  }, [props.active, open])
  if (!visited && !visible) return null
  // Keep the shared channel owner mounted across both configuration surfaces.
  // The wrapper also hides a retained lazy-load failure outside these pages.
  return <div className="configuration-workspaces" hidden={!visible}>
    <SettingsDirtyContext.Provider value={settings.reportUnsavedChanges}>
      <LazyView label={props.channelBindingsActive ? 'Channel Bindings' : 'Settings'}>
        <SettingsPanel active={props.active} bindingsActive={props.channelBindingsActive} settings={settings} />
      </LazyView>
    </SettingsDirtyContext.Provider>
    {settings.discardDialog}
  </div>
})

export type SettingsController = ReturnType<typeof useSettingsController>

function useSettingsController({
  active, controls, agents, agentListState, providers, unavailableDefaultRoles, providerOutages, refreshProviderOutages, providerPlugins, providersLoading, providersReadFailed, setProvidersLoading,
  providerLoadGenerationRef, loadProviders, providerError, setProviderError, providerStatus: shellProviderStatus, runtimeSettings,
  settingsSection, setSettingsSection, settingsRegistry, setSettingsRegistry, selectedSettingsProviderId,
  setSelectedSettingsProviderId, selectedSettingsProviderIdRef,
}: SettingsWorkspaceProps) {
  const {
    selectedAgentIdRef, setConversations, setContextEstimate, setProviderStatus, setRuntimeSettings,
    acknowledgeContextControlChange, openChannelConversation,
  } = controls
  const [rulesProjectFilter, setRulesProjectFilter] = useState<RulesProjectFilter | null>(null)
  // The server checks the headroom against the context window of the instance's Chat default, which is not this
  // Administrator's own provider when they have a personal preference. Runtime reads that window once it is shown;
  // until the answer (or when it fails) the shell's status stands in, which is the same provider for most accounts.
  const instanceDefaultChat = providers.find((provider) => provider.isDefaultChat) ?? null
  // The shell's status already describes the instance default when it names the same provider and model: no second read.
  const shellIsInstanceDefault = statusDescribesProvider(shellProviderStatus, instanceDefaultChat)
  const instanceDefaultChatId = shellIsInstanceDefault ? null : instanceDefaultChat?.id ?? null
  const [instanceWindow, setInstanceWindow] = useState<{ providerId: string; maximum: number | null } | null>(null)
  useEffect(() => {
    if (!active || settingsSection !== 'runtime' || instanceDefaultChatId === null) return
    const controller = new AbortController()
    api<unknown>(`/api/providers/${encodeURIComponent(instanceDefaultChatId)}/status`, { signal: controller.signal })
      .then((value) => {
        if (controller.signal.aborted) return
        const status = decodeRegistryProviderStatus(value, instanceDefaultChatId)
        setInstanceWindow({ providerId: instanceDefaultChatId, maximum: status.metadata?.capability.contextMaximum ?? null })
      })
      .catch(() => undefined)
    return () => controller.abort()
  }, [active, settingsSection, instanceDefaultChatId])
  const headroomMaximum = instanceDefaultChatId !== null && instanceWindow?.providerId === instanceDefaultChatId
    ? instanceWindow.maximum : shellProviderStatus?.contextMaximum ?? null
  /** The shell's provider status with the window the headroom is checked against. */
  const providerStatus = shellProviderStatus === null && headroomMaximum === null ? null
    : { ...shellProviderStatus, contextMaximum: headroomMaximum } as ProviderStatus
  // Owned here, not by the runtime form, which unmounts while Settings reloads or shows another section.
  const skillMode = useSkillModeSetting(acknowledgeContextControlChange)
  const [settingsTokens, setSettingsTokens] = useState('')
  const [settingsPercentage, setSettingsPercentage] = useState('')
  const [settingsForegroundExecSeconds, setSettingsForegroundExecSeconds] = useState('')
  const [settingsBackgroundExecSeconds, setSettingsBackgroundExecSeconds] = useState('')
  const [settingsInteractiveSessionLimit, setSettingsInteractiveSessionLimit] = useState('')
  const [settingsArchiveSummaryCharacters, setSettingsArchiveSummaryCharacters] = useState('')
  const [settingsRecentSummaryCharacters, setSettingsRecentSummaryCharacters] = useState('')
  const [settingsGoalLedgerMaxTokens, setSettingsGoalLedgerMaxTokens] = useState('')
  const [settingsDeviceCaptureRetentionDays, setSettingsDeviceCaptureRetentionDays] = useState('')
  const [settingsGoalLedgerMode, setSettingsGoalLedgerMode] = useState<GoalLedgerDeploymentStatus['mode']>('disabled')
  const [settingsGoalLedgerEnableThinking, setSettingsGoalLedgerEnableThinking] = useState(false)
  const [settingsCompactionEnableThinking, setSettingsCompactionEnableThinking] = useState(false)
  const [settingsGoalLedgerPromptCaching, setSettingsGoalLedgerPromptCaching] = useState(false)
  const [settingsCompactionPromptCaching, setSettingsCompactionPromptCaching] = useState(false)
  const [settingsMemoryPromptCaching, setSettingsMemoryPromptCaching] = useState(false)
  const [settingsSkillLearningPromptCaching, setSettingsSkillLearningPromptCaching] = useState(false)
  const [settingsLoading, setSettingsLoading] = useState(false)
  const [settingsSaving, setSettingsSaving] = useState(false)
  const settingsRequestGenerationRef = useRef(0)
  const settingsWritePendingRef = useRef(false)
  const settingsDraftGenerationRef = useRef(0)
  const settingsDraftPopulatedGenerationRef = useRef(0)
  const [settingsError, setSettingsError] = useState<string | null>(null)
  const [settingsStatus, setSettingsStatus] = useState<string | null>(null)
  const [httpsAutomation, setHttpsAutomation] = useState<HttpsAutomationStatus | null>(null)
  const [httpsHostname, setHttpsHostname] = useState('')
  const [httpsCompanionHostname, setHttpsCompanionHostname] = useState('')
  const hostnameEdited = httpsHostname !== (httpsAutomation?.hostname ?? '')
  const companionEdited = httpsCompanionHostname !== (httpsAutomation?.companion?.hostname ?? '')
  function discardHttpsDraft() {
    setHttpsHostname(httpsAutomation?.hostname ?? '')
    setHttpsCompanionHostname(httpsAutomation?.companion?.hostname ?? '')
    setHttpsError(null)
    setHttpsNotice(null)
  }
  const [httpsLoading, setHttpsLoading] = useState(false)
  const [httpsSaving, setHttpsSaving] = useState(false)
  const [httpsError, setHttpsError] = useState<string | null>(null)
  const [httpsNotice, setHttpsNotice] = useState<string | null>(null)
  const httpsReadGenerationRef = useRef(0)
  const httpsReadAbortRef = useRef<AbortController | null>(null)
  const httpsWritePendingRef = useRef(false)
  const httpsMountedRef = useRef(true)
  const [storageStatus, setStorageStatus] = useState<StorageGovernanceStatus | null>(null)
  const [storageLoading, setStorageLoading] = useState(false)
  const [storageError, setStorageError] = useState<string | null>(null)
  const storageRequestGenerationRef = useRef(0)
  const storageAbortRef = useRef<AbortController | null>(null)
  const activeRef = useRef(active)
  const [providerMutation, setProviderMutation] = useState<string | null>(null)
  const [providerRemovalReview, setProviderRemovalReview] = useState<ProviderDeletionPreview | null>(null)
  const [goalLedgerDeploymentError, setGoalLedgerDeploymentError] = useState<string | null>(null)
  const providerMutationPendingRef = useRef(false)
  const providerEditorGenerationRef = useRef(0)
  const [providerNotice, setProviderNotice] = useState<string | null>(null)
  const [providerFormMode, setProviderFormMode] = useState<'closed' | 'add' | 'edit'>('closed')
  const [editingProviderId, setEditingProviderId] = useState<string | null>(null)
  const [providerForm, setProviderForm] = useState<ProviderDraft>(() => providerDraft(undefined, []))
  const providerFormRef = useRef(providerForm)
  const providerDiscoveryRequestRef = useRef<{ generation: number; source: ProviderDiscoverySource } | null>(null)
  const providerDiscoveryAbortRef = useRef<AbortController | null>(null)
  const [providerFormErrors, setProviderFormErrors] = useState<ProviderDraftErrors>({})
  const [providerModelCatalog, setProviderModelCatalog] = useState<ProviderModelCatalog | null>(null)
  const [providerModelCatalogLoading, setProviderModelCatalogLoading] = useState(false)
  const [providerDiscoveryConnectionStatus, setProviderDiscoveryConnectionStatus] = useState<string | null>(null)
  const providerFormReturnFocusRef = useRef<HTMLElement | null>(null)
  const [goalLedgerDeployment, setGoalLedgerDeployment] = useState<GoalLedgerDeploymentStatus | null>(null)
  const [registryProviderStatus, setRegistryProviderStatus] = useState<RegistryProviderStatus | null>(null)
  const [registryStatusLoading, setRegistryStatusLoading] = useState(false)
  const [registryStatusRefreshRevision, setRegistryStatusRefreshRevision] = useState(0)
  const registryStatusRequestGenerationRef = useRef(0)
  const registryStatusRequestRef = useRef<ProviderStatusRequestIdentity | null>(null)
  const registryStatusAbortRef = useRef<AbortController | null>(null)
  const outageRereadRef = useRef<number | null>(null)
  useEffect(() => () => { if (outageRereadRef.current !== null) window.clearTimeout(outageRereadRef.current) }, [])
  useEffect(() => {
    if (!active && outageRereadRef.current !== null) { window.clearTimeout(outageRereadRef.current); outageRereadRef.current = null }
  }, [active])

  const selectedRegistryProvider = providers.find((provider) => provider.id === selectedSettingsProviderId) ?? null
  const settingsSectionPresentation = SETTINGS_SECTION_PRESENTATION[settingsSection]
  const selectedRegistryPlugin = providerPlugins.find(
    (plugin) => plugin.type === selectedRegistryProvider?.type,
  )
  const providerFormPlugin = providerPlugins.find((plugin) => plugin.type === providerForm.type)
  const selectedProviderFormModel = providerModelCatalog?.models.find((model) => model.id === providerForm.model) ?? null
  /** The saved provider the form edits; undefined while adding one. */
  const editingProvider = providerFormMode === 'edit' ? providers.find((provider) => provider.id === editingProviderId) : undefined
  const visibleProviderFormErrors = Object.keys(providerFormErrors).length > 0
    ? validateProviderDraft(providerForm, providerPlugins, editingProvider)
    : providerFormErrors
  const settingsTokenError = validateReservedCompletionTokens(
    Number(settingsTokens), providerStatus?.contextMaximum ?? null)
  const settingsForegroundError = validateExecTimeoutSeconds(
    Number(settingsForegroundExecSeconds), 'foreground')
  const settingsBackgroundError = validateExecTimeoutSeconds(
    Number(settingsBackgroundExecSeconds), 'background')
  const settingsInteractiveError = validateInteractiveSessionLimit(
    Number(settingsInteractiveSessionLimit))
  const settingsArchiveError = validateSummaryTargetCharacters(
    Number(settingsArchiveSummaryCharacters), 'archive')
  const settingsRecentError = validateSummaryTargetCharacters(
    Number(settingsRecentSummaryCharacters), 'recent')
    ?? (Number(settingsRecentSummaryCharacters) < Number(settingsArchiveSummaryCharacters)
      ? 'The recent summary target must be greater than or equal to the archive target.'
      : null)
  const settingsGoalLedgerError = validateGoalLedgerMaxTokens(Number(settingsGoalLedgerMaxTokens))
  const settingsDeviceCaptureError = runtimeSettings?.deviceCaptureRetentionDays === undefined ? null
    : validateDeviceCaptureRetentionDays(settingsDeviceCaptureRetentionDays.trim() === '' ? Number.NaN : Number(settingsDeviceCaptureRetentionDays))
  /** Whether the runtime form differs from the saved settings it was filled from. */
  const settingsDirty = runtimeSettings !== null && (
    settingsTokens !== String(runtimeSettings.reservedCompletionTokens)
    || settingsForegroundExecSeconds !== String(runtimeSettings.foregroundExecTimeoutSeconds)
    || settingsBackgroundExecSeconds !== String(runtimeSettings.backgroundExecTimeoutSeconds)
    || settingsInteractiveSessionLimit !== String(runtimeSettings.interactiveSessionLimit)
    || settingsArchiveSummaryCharacters !== String(runtimeSettings.archiveSummaryTargetCharacters)
    || settingsRecentSummaryCharacters !== String(runtimeSettings.recentSummaryTargetCharacters)
    || settingsGoalLedgerMaxTokens !== String(runtimeSettings.goalLedgerMaxTokens)
    || runtimeSettings.deviceCaptureRetentionDays !== undefined && settingsDeviceCaptureRetentionDays !== String(runtimeSettings.deviceCaptureRetentionDays)
    || settingsGoalLedgerMode !== runtimeSettings.goalLedgerMode
    || settingsGoalLedgerEnableThinking !== runtimeSettings.goalLedgerEnableThinking
    || settingsCompactionEnableThinking !== runtimeSettings.compactionEnableThinking
    || settingsGoalLedgerPromptCaching !== runtimeSettings.goalLedgerPromptCaching
    || settingsCompactionPromptCaching !== runtimeSettings.compactionPromptCaching
    || settingsMemoryPromptCaching !== runtimeSettings.memoryPromptCaching
    || settingsSkillLearningPromptCaching !== runtimeSettings.skillLearningPromptCaching)
  const settingsValidation = settingsTokenError
    ?? settingsForegroundError
    ?? settingsBackgroundError
    ?? settingsInteractiveError
    ?? settingsArchiveError
    ?? settingsRecentError
    ?? settingsGoalLedgerError
    ?? settingsDeviceCaptureError
  const settingsValidationTarget = settingsTokenError
    ? 'settings-reserve-tokens'
    : settingsForegroundError
      ? 'settings-foreground-exec-seconds'
      : settingsBackgroundError
        ? 'settings-background-exec-seconds'
        : settingsInteractiveError
          ? 'settings-interactive-session-limit'
          : settingsArchiveError
            ? 'settings-archive-summary-characters'
            : settingsRecentError
              ? 'settings-recent-summary-characters'
              : settingsGoalLedgerError
                ? 'settings-goal-ledger-max-tokens'
                : settingsDeviceCaptureError
                  ? 'settings-device-capture-retention-days'
                  : null

  useLayoutEffect(() => {
    providerFormRef.current = providerForm
    activeRef.current = active
  })

  useEffect(() => {
    const request = providerDiscoveryRequestRef.current
    if (request && (providerFormMode === 'closed' || request.generation !== providerEditorGenerationRef.current
        || !providerDiscoverySourceMatches(request.source, providerForm))) {
      providerDiscoveryAbortRef.current?.abort()
      providerDiscoveryAbortRef.current = null
      providerDiscoveryRequestRef.current = null
      setProviderModelCatalogLoading(false)
    }
  }, [providerForm, providerFormMode])

  useEffect(() => () => {
    providerDiscoveryAbortRef.current?.abort()
    providerDiscoveryRequestRef.current = null
    storageAbortRef.current?.abort()
  }, [])

  useEffect(() => {
    if (!active || !selectedSettingsProviderId
        || !providerSupports(selectedRegistryPlugin, 'health')) {
      registryStatusAbortRef.current?.abort()
      registryStatusAbortRef.current = null
      registryStatusRequestRef.current = null
      setRegistryProviderStatus(null)
      setRegistryStatusLoading(false)
      return
    }
    const request = {
      generation: ++registryStatusRequestGenerationRef.current,
      providerId: selectedSettingsProviderId,
    }
    const controller = new AbortController()
    registryStatusRequestRef.current = request
    registryStatusAbortRef.current = controller
    setRegistryStatusLoading(true)
    setRegistryProviderStatus(null)
    setProviderError(null)
    api<unknown>(`/api/providers/${encodeURIComponent(selectedSettingsProviderId)}/status`, { signal: controller.signal })
      .then((value) => {
        if (!providerStatusRequestIsCurrent(
          request,
          registryStatusRequestRef.current,
          selectedSettingsProviderIdRef.current,
        )) return
        // Rejects a response for another provider as well as a malformed one.
        setRegistryProviderStatus(decodeRegistryProviderStatus(value, request.providerId))
        // A provider listed as down that answers now: the server probes its outage at once, so read the list again shortly.
        if (Array.isArray(providerOutages) && providerOutages.some((outage) => outage.providerId === request.providerId)) {
          // One pending re-read at a time, dropped when Settings goes away.
          if (outageRereadRef.current !== null) window.clearTimeout(outageRereadRef.current)
          outageRereadRef.current = window.setTimeout(() => { outageRereadRef.current = null; refreshProviderOutages() }, 2000)
        }
      })
      .catch((error) => {
        if (controller.signal.aborted || !providerStatusRequestIsCurrent(
          request,
          registryStatusRequestRef.current,
          selectedSettingsProviderIdRef.current,
        )) return
        setProviderError(error instanceof Error ? error.message : 'Provider status could not be loaded.')
      })
      .finally(() => {
        if (!providerStatusRequestIsCurrent(
          request,
          registryStatusRequestRef.current,
          selectedSettingsProviderIdRef.current,
        )) return
        setRegistryStatusLoading(false)
      })
    return () => {
      controller.abort()
      if (registryStatusRequestRef.current?.generation === request.generation) {
        registryStatusRequestRef.current = null
      }
      if (registryStatusAbortRef.current === controller) registryStatusAbortRef.current = null
    }
  }, [active, selectedSettingsProviderId, selectedRegistryPlugin?.capabilities, registryStatusRefreshRevision])

  async function loadHttpsAutomation() {
    if (httpsWritePendingRef.current || !httpsMountedRef.current) return
    httpsReadAbortRef.current?.abort()
    const controller = new AbortController()
    httpsReadAbortRef.current = controller
    const isCurrent = latestRequestGuard(httpsReadGenerationRef, controller.signal)
    setHttpsLoading(true)
    setHttpsError(null)
    try {
      const loaded = decodeHttpsAutomationStatus(await api<unknown>('/api/https', { signal: controller.signal }))
      if (!httpsMountedRef.current || !isCurrent()) return
      setHttpsAutomation(loaded)
      setHttpsNotice(null)
      // Each field follows server changes until edited. An edit invalidates an in-flight read.
      if (!httpsAutomation || !hostnameEdited) setHttpsHostname(loaded.hostname ?? '')
      if (!httpsAutomation || !companionEdited) setHttpsCompanionHostname(loaded.companion?.hostname ?? '')
    } catch (error) {
      if (httpsMountedRef.current && isCurrent())
        setHttpsError(error instanceof Error ? error.message : 'Automatic HTTPS status could not be loaded.')
    } finally {
      if (httpsMountedRef.current && isCurrent()) {
        httpsReadAbortRef.current = null
        setHttpsLoading(false)
      }
    }
  }

  function invalidateHttpsRead() {
    httpsReadGenerationRef.current += 1
    httpsReadAbortRef.current?.abort()
    httpsReadAbortRef.current = null
    setHttpsLoading(false)
  }

  useEffect(() => {
    httpsMountedRef.current = true
    return () => {
      httpsMountedRef.current = false
      httpsReadGenerationRef.current += 1
      httpsReadAbortRef.current?.abort()
      httpsReadAbortRef.current = null
    }
  }, [])

  async function configureHttps(event: FormEvent) {
    event.preventDefault()
    if (httpsWritePendingRef.current || !httpsMountedRef.current) return
    const hostname = httpsHostname.trim()
    if (!hostname) { setHttpsError('Enter a DNS hostname.'); return }
    httpsWritePendingRef.current = true
    invalidateHttpsRead()
    setHttpsSaving(true)
    setHttpsError(null)
    setHttpsNotice(null)
    let acknowledged = false
    try {
      const value = await api<unknown>('/api/https', jsonRequest(httpsConfigurationBody(hostname, httpsCompanionHostname, httpsAutomation), 'PUT'), () => {
        acknowledged = true
        if (httpsMountedRef.current) {
          invalidateHttpsRead()
          setHttpsAutomation(null)
          setHttpsNotice('HTTPS configuration request acknowledged. Current configuration and certificate readiness are unverified until status is loaded.')
        }
      })
      if (!httpsMountedRef.current) return
      const updated = decodeHttpsAutomationStatus(value)
      setHttpsAutomation(updated)
      setHttpsHostname(updated.hostname ?? hostname)
      setHttpsCompanionHostname(updated.companion?.hostname ?? '')
      setHttpsNotice(updated.state === 'ready'
        ? 'Managed HTTPS is ready.'
        : 'Hostname saved. cert-manager is issuing the certificate; refresh status shortly.')
    } catch (error) {
      if (httpsMountedRef.current) setHttpsError(acknowledged
        ? 'HTTPS configuration request was acknowledged, but returned status is invalid or unavailable. Refresh status; do not repeat the change automatically.'
        : error instanceof Error ? error.message : 'Automatic HTTPS could not be configured.')
    } finally {
      httpsWritePendingRef.current = false
      if (httpsMountedRef.current) setHttpsSaving(false)
    }
  }

  async function disableHttps() {
    if (httpsWritePendingRef.current || !httpsMountedRef.current) return
    httpsWritePendingRef.current = true
    invalidateHttpsRead()
    setHttpsSaving(true)
    setHttpsError(null)
    setHttpsNotice(null)
    let acknowledged = false
    try {
      const value = await api<unknown>('/api/https', { method: 'DELETE' }, () => {
        acknowledged = true
        if (httpsMountedRef.current) {
          invalidateHttpsRead()
          setHttpsAutomation(null)
          setHttpsNotice('HTTPS disable request acknowledged. Current configuration is unverified until status is loaded.')
        }
      })
      if (!httpsMountedRef.current) return
      const updated = decodeHttpsAutomationStatus(value)
      setHttpsAutomation(updated)
      setHttpsHostname('')
      setHttpsCompanionHostname('')
      setHttpsNotice('Managed HTTPS is disabled. The private CA was retained for trust continuity.')
    } catch (error) {
      if (httpsMountedRef.current) setHttpsError(acknowledged
        ? 'HTTPS disable request was acknowledged, but returned status is invalid or unavailable. Refresh status; do not repeat the change automatically.'
        : error instanceof Error ? error.message : 'Automatic HTTPS could not be disabled.')
    } finally {
      httpsWritePendingRef.current = false
      if (httpsMountedRef.current) setHttpsSaving(false)
    }
  }

  async function loadStorageStatus() {
    storageAbortRef.current?.abort()
    const controller = new AbortController()
    storageAbortRef.current = controller
    const current = latestRequestGuard(storageRequestGenerationRef, controller.signal)
    setStorageLoading(true)
    setStorageError(null)
    try {
      const status = readStorageGovernanceStatus(await api<unknown>('/api/storage', { signal: controller.signal }))
      if (current()) setStorageStatus(status)
    } catch (error) {
      if (!current()) return
      setStorageStatus(null)
      setStorageError(error instanceof Error ? error.message : 'Storage status could not be loaded.')
    } finally {
      if (current()) setStorageLoading(false)
    }
  }

  useEffect(() => {
    if (settingsTokens === '') return
    const percentage = reservePercentage(Number(settingsTokens), headroomMaximum)
    setSettingsPercentage(percentage === null ? '' : percentage.toFixed(2).replace(/\.?0+$/, ''))
    // Only a change of the window: typing in either field keeps the other in step itself.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [headroomMaximum])

  function updateSettingsPercentage(value: string) {
    setSettingsPercentage(value)
    setSettingsError(null)
    setSettingsStatus(null)
    const percentage = Number(value)
    const maximum = providerStatus?.contextMaximum
    if (maximum && Number.isFinite(percentage)) setSettingsTokens(String(tokensFromPercentage(percentage, maximum)))
  }

  const { loadRuntimeSettings, saveRuntimeSettings } = createRuntimeSettingsActions({
    runtimeSettings, providerStatus, settingsSaving, settingsValidation, settingsValidationTarget, settingsTokens,
    settingsForegroundExecSeconds, settingsBackgroundExecSeconds, settingsInteractiveSessionLimit,
    settingsArchiveSummaryCharacters, settingsRecentSummaryCharacters, settingsGoalLedgerMaxTokens, settingsDeviceCaptureRetentionDays,
    settingsGoalLedgerMode, settingsGoalLedgerEnableThinking, settingsCompactionEnableThinking,
    settingsGoalLedgerPromptCaching, settingsCompactionPromptCaching, settingsMemoryPromptCaching,
    settingsSkillLearningPromptCaching, settingsRequestGenerationRef, settingsWritePendingRef, settingsDraftGenerationRef,
    settingsDraftPopulatedGenerationRef, setRuntimeSettings,
    setGoalLedgerDeployment, setProviderStatus, setSettingsLoading, setSettingsSaving, setSettingsError,
    setSettingsStatus, setSettingsPercentage, setSettingsTokens, setSettingsForegroundExecSeconds,
    setSettingsBackgroundExecSeconds, setSettingsInteractiveSessionLimit, setSettingsArchiveSummaryCharacters,
    setSettingsRecentSummaryCharacters, setSettingsGoalLedgerMaxTokens, setSettingsDeviceCaptureRetentionDays, setSettingsGoalLedgerMode,
    setSettingsGoalLedgerEnableThinking, setSettingsCompactionEnableThinking, setSettingsGoalLedgerPromptCaching,
    setSettingsCompactionPromptCaching, setSettingsMemoryPromptCaching, setSettingsSkillLearningPromptCaching,
    setGoalLedgerDeploymentError, acknowledgeContextControlChange, api, window, document,
  })
  const {
    openProviderForm, closeProviderForm, saveProvider, discoverProviderModels, mutateProvider,
    reviewProviderRemoval, removeReviewedProvider, reorderProvider,
  } = createProviderRegistryActions({
    providers, providerPlugins, providerMutation, providerFormMode, editingProviderId, providerForm,
    providerModelCatalogLoading, providerRemovalReview, providerFormRef, providerDiscoveryRequestRef, providerDiscoveryAbortRef,
    providerMutationPendingRef, providerLoadGenerationRef, providerEditorGenerationRef, providerFormReturnFocusRef,
    selectedSettingsProviderIdRef, selectedAgentIdRef, setProvidersLoading, setProviderError, setProviderNotice,
    setProviderMutation, setProviderForm, setProviderFormErrors, setProviderFormMode, setEditingProviderId,
    setProviderModelCatalog, setProviderModelCatalogLoading, setProviderDiscoveryConnectionStatus,
    setSelectedSettingsProviderId, setSettingsRegistry, setRegistryProviderStatus,
    setRegistryStatusLoading, setGoalLedgerDeployment, setGoalLedgerDeploymentError, setProviderStatus,
    setProviderRemovalReview, setConversations,
    setContextEstimate, acknowledgeContextControlChange, refreshRegistryProviderStatus, loadProviders, api,
    window, document, HTMLElement,
  })

  // A provider error scrolls itself into view at the top of the page; returning the focus must not scroll away from it.
  const atProviderResult = { preventScroll: true }
  // Saving and discarding leave both runtime buttons disabled: the focus stays with them and the result above them.
  const focusRuntimeActions = () => focusIfDropped(() => focusableByScript(document.getElementById('runtime-actions')))

  /** Drops unsaved runtime edits and shows the current saved values, which also resolves a revision conflict. */
  function discardRuntimeSettingsDraft() {
    settingsDraftPopulatedGenerationRef.current = settingsDraftGenerationRef.current
    setSettingsError(null)
    setSettingsStatus(null)
    void loadRuntimeSettings().finally(focusRuntimeActions)
  }

  function refreshRegistryProviderStatus(providerId: string) {
    registryStatusAbortRef.current?.abort()
    registryStatusAbortRef.current = null
    registryStatusRequestRef.current = null
    selectedSettingsProviderIdRef.current = providerId
    setSelectedSettingsProviderId(providerId)
    setRegistryStatusLoading(true)
    setRegistryProviderStatus(null)
    setProviderError(null)
    setRegistryStatusRefreshRevision((current) => current + 1)
  }

  // Forms that would lose edits when their section unmounts report here (settingsDirty.ts). The runtime form is not
  // among them: its draft is owned here and survives a section switch.
  const unsavedFormsRef = useRef(new Set<string>())
  const reportUnsavedChanges = useStableCallback((key: string, dirty: boolean) => {
    if (dirty) unsavedFormsRef.current.add(key)
    else unsavedFormsRef.current.delete(key)
  })
  // A provider just added stays open for editing before the list read supplies its record (showCreatedProvider). The
  // form then still holds what was typed, which the server may have normalized (a base URL's trailing slash): once the
  // record arrives, an untouched form takes the saved values, so it is not reported as holding unsaved changes.
  const createdFormRef = useRef<{ id: string; form: ProviderDraft } | null>(null)
  useEffect(() => {
    if (providerFormMode !== 'edit' || editingProviderId === null) { createdFormRef.current = null; return }
    if (!editingProvider) {
      if (createdFormRef.current?.id !== editingProviderId) createdFormRef.current = { id: editingProviderId, form: providerForm }
      return
    }
    const created = createdFormRef.current
    createdFormRef.current = null
    if (created?.id === editingProviderId && created.form === providerForm) setProviderForm(providerDraft(editingProvider, providerPlugins))
  }, [providerFormMode, editingProviderId, editingProvider, providerForm, providerPlugins])
  /** The provider form differs from the provider it was opened for (or, when adding, has anything typed). */
  const providerFormDirty = providerFormMode === 'edit'
    ? editingProvider !== undefined && JSON.stringify(providerForm) !== JSON.stringify(providerDraft(editingProvider, providerPlugins))
    : providerFormMode === 'add' && JSON.stringify(providerForm) !== JSON.stringify(providerDraft(undefined, providerPlugins))
  // Role changes and reordering share the mutation lane but never submit a form.
  const providerFormSaving = providerFormMode === 'add' && providerMutation === 'add'
    || providerFormMode === 'edit' && providerMutation === `edit:${editingProviderId}`
  const hasUnsavedChanges = () => unsavedFormsRef.current.size > 0 || providerFormDirty && !providerFormSaving
  const { confirmDiscard, dialog: discardDialog, dismiss: dismissDiscard } = useDiscardConfirmation()
  // Leaving Settings unmounts the shown section, so the forms that reported go with it: the shell asks once, in place
  // of a section-switch question still open here. The provider and runtime drafts are owned here and survive the visit.
  useLeaveGuard(() => unsavedFormsRef.current.size > 0, dismissDiscard)
  useSessionDraft('Settings', () => hasUnsavedChanges() || settingsDirty || hostnameEdited || companionEdited)
  /** Runs a switch that unmounts the shown form, after asking when that form holds unsaved edits; false when it asked. */
  const leavingForm = (proceed: () => void): boolean => {
    const asking = hasUnsavedChanges()
    // Each reporter removes itself on unmount. Never clear reports belonging
    // to forms retained across a registry or project-filter change.
    confirmDiscard(asking, proceed)
    return !asking
  }

  // External navigation (Go to, a route or a setup link) has no rail click
  // to reveal the destination on phones. Wait for any discard decision.
  const [sectionRevision, setSectionRevision] = useState(0)
  function showingSection(section: SettingsSection) {
    return settingsSection === section && providerFormMode === 'closed' && selectedSettingsProviderId === null
  }

  function openExternalSection(section: SettingsSection, project: RulesProjectFilter | null = null) {
    if (showingSection(section) && rulesProjectFilter?.id === project?.id) {
      if (!project) openSettingsSection(section)
      setSectionRevision(value => value + 1)
      return true
    }
    return leavingForm(() => {
      openSettingsSection(section)
      if (project) setRulesProjectFilter(project)
      setSectionRevision(value => value + 1)
    })
  }

  function openProjectRules(project: RulesProjectFilter) {
    openExternalSection('rules', project)
  }

  function openSettingsSection(section: SettingsSection) {
    if (section === 'connections') setSettingsRegistry('providers')
    else if (section === 'channels' || section === 'mcp') setSettingsRegistry(section)
    setRulesProjectFilter(null)
    providerEditorGenerationRef.current += 1
    providerFormReturnFocusRef.current = null
    registryStatusAbortRef.current?.abort()
    registryStatusAbortRef.current = null
    registryStatusRequestRef.current = null
    selectedSettingsProviderIdRef.current = null
    setSelectedSettingsProviderId(null)
    setRegistryProviderStatus(null)
    setRegistryStatusLoading(false)
    setProviderFormMode('closed')
    setEditingProviderId(null)
    setProviderForm(withoutProviderCredentialSecrets)
    setProviderFormErrors({})
    setProviderError(null)
    setProviderNotice(null)
    setProviderRemovalReview(null)
    setSettingsSection(section)
  }

  function openSettingsRegistry(registry: SettingsRegistry) {
    // The visible provider list must match the Connections destination.
    if (registry !== 'providers') openSettingsSection(registry)
    else if (settingsSection === 'channels' || settingsSection === 'mcp') openSettingsSection('connections')
    else setSettingsRegistry('providers')
  }

  return {
    rulesProjectFilter,
    clearRulesProjectFilter: () => setRulesProjectFilter(null),
    openProjectRules,
    sectionRevision,
    openExternalSection,
    loadRuntimeSettings,
    loadProviders,
    loadStorageStatus,
    skillMode,
    acknowledgeContextControlChange,
    agents,
    agentListState,
    closeProviderForm,
    configureHttps: keepingFocus(configureHttps),
    removeReviewedProvider: keepingFocus(removeReviewedProvider, atProviderResult),
    reviewProviderRemoval,
    cancelProviderRemoval: () => setProviderRemovalReview(null),
    providerRemovalReview,
    goalLedgerDeploymentError,
    disableHttps: keepingFocus(disableHttps),
    discoverProviderModels,
    editingProvider,
    goalLedgerDeployment,
    httpsAutomation,
    discardHttpsDraft,
    httpsDirty: hostnameEdited || companionEdited,
    httpsCompanionHostname,
    httpsError,
    httpsHostname,
    httpsLoading,
    httpsNotice,
    httpsSaving,
    invalidateHttpsRead,
    loadHttpsAutomation,
    mutateProvider: keepingFocus(mutateProvider, atProviderResult),
    openChannelConversation,
    // The panel's switches ask before dropping a form's edits; the unguarded ones stay internal.
    openProviderForm: (provider?: ProviderRecord) => {
      if (providerFormMode === 'add' && !provider || providerFormMode === 'edit' && provider?.id === editingProviderId) {
        document.getElementById('provider-name')?.focus()
        return true
      }
      return leavingForm(() => openProviderForm(provider))
    },
    openSettingsRegistry: (registry: SettingsRegistry, onOpened?: () => void) => {
      if (registry === 'providers' ? settingsSection !== 'mcp' && settingsSection !== 'channels' : showingSection(registry)) {
        setSettingsRegistry(registry)
        onOpened?.()
        return true
      }
      return leavingForm(() => {
        openSettingsRegistry(registry)
        onOpened?.()
      })
    },
    openSettingsSection: (section: SettingsSection, onOpened?: () => void) => {
      if (!onOpened && showingSection(section) && !rulesProjectFilter) {
        openSettingsSection(section)
        return true
      }
      return leavingForm(() => {
        openSettingsSection(section)
        onOpened?.()
      })
    },
    closeProviderFormAsking: () => leavingForm(closeProviderForm),
    reportUnsavedChanges,
    discardDialog,
    providerDiscoveryConnectionStatus,
    providerError,
    providerForm,
    providerFormSaving,
    providerFormMode,
    providerFormPlugin,
    providerModelCatalog,
    providerModelCatalogLoading,
    providerMutation,
    providerNotice,
    providerPlugins,
    providerStatus,
    providers,
    unavailableDefaultRoles,
    providerOutages: Array.isArray(providerOutages) ? providerOutages : [],
    providersLoading,
    providersReadFailed,
    refreshRegistryProviderStatus,
    registryProviderStatus,
    registryStatusLoading,
    reorderProvider: keepingFocus(reorderProvider, atProviderResult),
    runtimeSettings,
    saveProvider: keepingFocus(saveProvider, atProviderResult),
    saveRuntimeSettings: (event: FormEvent) => { void saveRuntimeSettings(event).finally(focusRuntimeActions) },
    selectedProviderFormModel,
    selectedRegistryProvider,
    selectedSettingsProviderId,
    setHttpsCompanionHostname,
    setHttpsHostname,
    setHttpsNotice,
    setProviderDiscoveryConnectionStatus,
    setProviderForm,
    setProviderModelCatalog,
    setSettingsArchiveSummaryCharacters,
    setSettingsBackgroundExecSeconds,
    setSettingsCompactionEnableThinking,
    setSettingsCompactionPromptCaching,
    setSettingsError,
    setSettingsForegroundExecSeconds,
    setSettingsGoalLedgerEnableThinking,
    setSettingsGoalLedgerMaxTokens,
    setSettingsDeviceCaptureRetentionDays,
    settingsDeviceCaptureRetentionDays,
    settingsDeviceCaptureError,
    setSettingsGoalLedgerMode,
    setSettingsGoalLedgerPromptCaching,
    setSettingsInteractiveSessionLimit,
    setSettingsMemoryPromptCaching,
    setSettingsPercentage,
    setSettingsRecentSummaryCharacters,
    setSettingsSkillLearningPromptCaching,
    setSettingsStatus,
    setSettingsTokens,
    settingsArchiveError,
    settingsArchiveSummaryCharacters,
    settingsBackgroundError,
    settingsBackgroundExecSeconds,
    settingsCompactionEnableThinking,
    settingsCompactionPromptCaching,
    settingsError,
    settingsForegroundError,
    settingsForegroundExecSeconds,
    settingsGoalLedgerEnableThinking,
    settingsGoalLedgerError,
    settingsGoalLedgerMaxTokens,
    settingsGoalLedgerMode,
    settingsGoalLedgerPromptCaching,
    settingsInteractiveError,
    settingsInteractiveSessionLimit,
    settingsLoading,
    settingsMemoryPromptCaching,
    settingsPercentage,
    settingsRecentError,
    settingsRecentSummaryCharacters,
    settingsRegistry,
    settingsSaving,
    settingsSection,
    settingsSectionPresentation,
    settingsSkillLearningPromptCaching,
    settingsStatus,
    settingsTokenError,
    settingsTokens,
    markRuntimeSettingsDraftChanged: () => { settingsDraftGenerationRef.current += 1 },
    settingsDirty,
    discardRuntimeSettingsDraft,
    storageError,
    storageLoading,
    storageStatus,
    updateSettingsPercentage,
    visibleProviderFormErrors,
  }
}
