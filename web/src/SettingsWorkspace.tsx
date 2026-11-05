import { lazy, memo, useEffect, useImperativeHandle, useLayoutEffect, useRef, useState, type Dispatch, type FormEvent, type Ref, type RefObject, type SetStateAction } from 'react'
import { readStorageGovernanceStatus } from './storageGovernance.ts'
import { decodeHttpsAutomationStatus, httpsConfigurationBody } from './httpsAutomation.ts'
import { providerDiscoverySourceMatches, type ProviderDiscoverySource } from './providerDiscovery.ts'
import {
  tokensFromPercentage,
  validateExecTimeoutSeconds,
  validateInteractiveSessionLimit,
  validateReservedCompletionTokens,
  validateGoalLedgerMaxTokens,
  validateSummaryTargetCharacters,
} from './runtimeSettings.ts'
import {
  providerDraft,
  decodeRegistryProviderStatus,
  providerStatusRequestIsCurrent,
  providerSupports,
  validateProviderDraft,
  type ProviderDraft,
  type ProviderDraftErrors,
  type ProviderRecord,
  type ProviderPluginDescriptor,
  type ProviderStatusRequestIdentity,
} from './providerRegistry.ts'
import type { ProviderModelCatalog } from './providerSelection.ts'
import type { ProviderDeletionPreview } from './providerDeletion.ts'
import { createProviderRegistryActions, createRuntimeSettingsActions } from './settingsActions.ts'
import { useProviderSignIn } from './useProviderSignIn.ts'
import type { SettingsRegistryId, SettingsSectionId } from './workspaceNavigation.ts'
import { api, jsonRequest } from './appApi.ts'
import { latestRequestGuard } from './appState.ts'
import type {
  Agent,
  GoalLedgerDeploymentStatus,
  HttpsAutomationStatus,
  ProviderStatus,
  RegistryProviderStatus,
  RuntimeSettings,
  StorageGovernanceStatus,
} from './appTypes.ts'
import { LazyView } from './ViewLoading.tsx'
import { useSkillModeSetting } from './SkillModeSettings.tsx'
import { useStableCallback, type WorkspaceControls } from './workspaceControls.ts'

const SettingsPanel = lazy(() => import('./SettingsPanel.tsx').then((module) => ({ default: module.SettingsPanel })))

type SettingsSection = SettingsSectionId
type SettingsRegistry = SettingsRegistryId

const SETTINGS_SECTION_PRESENTATION: Record<SettingsSection, { title: string; description: string }> = {
  connections: {
    title: 'Connections',
    description: 'Provider accounts and browser trust.',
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
    description: 'Context allocation and native command limits.',
  },
  'web-search': {
    title: 'Web Search',
    description: 'Owner-wide Brave search, protected credentials, and access defaults.',
  },
  commands: {
    title: 'Commands',
    description: 'Owner-wide slash-command templates for every conversation.',
  },
  'language-packs': {
    title: 'Language packs',
    description: 'Language servers, formatters and toolchains installed onto the shared tools volume.',
  },
  storage: {
    title: 'Storage',
    description: 'Durable data usage and housekeeping policy.',
  },
  rules: {
    title: 'Rules',
    description: 'Deny rules for tools, shell commands and paths, by scope.',
  },
}

export type SettingsWorkspaceHandle = {
  /** Reload runtime, HTTPS and storage status when the Settings view is opened. */
  open(): void
  /** Show Settings → Rules limited to the global rules and one project's rules. */
  openProjectRules(project: RulesProjectFilter): void
}

export type RulesProjectFilter = { id: string; name: string }

type SettingsWorkspaceProps = {
  /** Whether the Settings view is shown. Hidden, the owner keeps provider drafts
   * and sign-in state while its live status requests and polling stop. */
  active: boolean
  channelBindingsActive: boolean
  controls: WorkspaceControls
  agents: Agent[]
  providers: ProviderRecord[]
  providerPlugins: ProviderPluginDescriptor[]
  providersLoading: boolean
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

/** Owner of settings drafts, provider registry edits, sign-in, HTTPS, storage and
 * notification state. The view itself is a lazily loaded SettingsPanel. */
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
    void settings.loadStorageStatus()
  })
  const openProjectRules = useStableCallback((project: RulesProjectFilter) => settings.openProjectRules(project))
  useImperativeHandle(props.ref, () => ({ open, openProjectRules }), [open, openProjectRules])
  useEffect(() => {
    // A direct/restored Settings route has no navigation click to call open().
    // Normal navigation already initializes synchronously through that handle.
    if (props.active && !initialized.current) open()
  }, [props.active, open])
  if (!visited && !visible) return null
  // Keep the shared channel owner mounted across both configuration surfaces.
  // The wrapper also hides a retained lazy-load failure outside these pages.
  return <div className="configuration-workspaces" hidden={!visible}>
    <LazyView label={props.channelBindingsActive ? 'Channel Bindings' : 'Settings'}>
      <SettingsPanel active={props.active} bindingsActive={props.channelBindingsActive} settings={settings} />
    </LazyView>
  </div>
})

export type SettingsController = ReturnType<typeof useSettingsController>

function useSettingsController({
  active, controls, agents, providers, providerPlugins, providersLoading, setProvidersLoading,
  providerLoadGenerationRef, loadProviders, providerError, setProviderError, providerStatus, runtimeSettings,
  settingsSection, setSettingsSection, settingsRegistry, setSettingsRegistry, selectedSettingsProviderId,
  setSelectedSettingsProviderId, selectedSettingsProviderIdRef,
}: SettingsWorkspaceProps) {
  const {
    selectedAgentIdRef, setConversations, setContextEstimate, setProviderStatus, setRuntimeSettings,
    acknowledgeContextControlChange, openChannelConversation,
  } = controls
  const [rulesProjectFilter, setRulesProjectFilter] = useState<RulesProjectFilter | null>(null)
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
  const [authenticationPluginType, setAuthenticationPluginType] = useState<string | null>(null)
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

  const selectedRegistryProvider = providers.find((provider) => provider.id === selectedSettingsProviderId) ?? null
  const settingsSectionPresentation = SETTINGS_SECTION_PRESENTATION[settingsSection]
  const selectedRegistryPlugin = providerPlugins.find(
    (plugin) => plugin.type === selectedRegistryProvider?.type,
  )
  const authenticationPlugins = providerPlugins.filter((plugin) =>
    providerSupports(plugin, 'interactiveAuthentication'))
  const providerFormPlugin = providerPlugins.find((plugin) => plugin.type === providerForm.type)
  const authenticationScopedToProvider = providerFormMode !== 'closed' || selectedRegistryProvider !== null
  const scopedAuthenticationPlugin = providerFormMode !== 'closed' ? providerFormPlugin : selectedRegistryPlugin
  const authenticationPlugin = authenticationScopedToProvider
    ? authenticationPlugins.find((plugin) => plugin.type === scopedAuthenticationPlugin?.type)
    : authenticationPlugins.find((plugin) => plugin.type === authenticationPluginType) ?? authenticationPlugins[0]
  const {
    providerAccount, providerAccountError, providerAccountLoading, providerLogin, providerLoginCancelling, providerLoginError, providerLoginStarting,
    cancelProviderLogin, providerAuthorizationCode, providerAuthorizationCodeError, providerAuthorizationCodeInputRef, providerCodeSubmission,
    pasteProviderAuthorizationCode, setProviderAuthorizationCode, setProviderAccountRevision, startProviderLogin, submitProviderAuthorizationCode,
  } = useProviderSignIn({ active, authenticationPlugin, readAccountOnActivate: true, loadProviders, setProviderError })
  const selectedProviderFormModel = providerModelCatalog?.models.find((model) => model.id === providerForm.model) ?? null
  const visibleProviderFormErrors = Object.keys(providerFormErrors).length > 0
    ? validateProviderDraft(providerForm, providerPlugins)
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
  const settingsValidation = settingsTokenError
    ?? settingsForegroundError
    ?? settingsBackgroundError
    ?? settingsInteractiveError
    ?? settingsArchiveError
    ?? settingsRecentError
    ?? settingsGoalLedgerError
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
      if (loaded.hostname) setHttpsHostname(loaded.hostname)
      setHttpsCompanionHostname(loaded.companion?.hostname ?? '')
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
    settingsArchiveSummaryCharacters, settingsRecentSummaryCharacters, settingsGoalLedgerMaxTokens,
    settingsGoalLedgerMode, settingsGoalLedgerEnableThinking, settingsCompactionEnableThinking,
    settingsGoalLedgerPromptCaching, settingsCompactionPromptCaching, settingsMemoryPromptCaching,
    settingsSkillLearningPromptCaching, settingsRequestGenerationRef, settingsWritePendingRef, settingsDraftGenerationRef,
    settingsDraftPopulatedGenerationRef, setRuntimeSettings,
    setGoalLedgerDeployment, setProviderStatus, setSettingsLoading, setSettingsSaving, setSettingsError,
    setSettingsStatus, setSettingsPercentage, setSettingsTokens, setSettingsForegroundExecSeconds,
    setSettingsBackgroundExecSeconds, setSettingsInteractiveSessionLimit, setSettingsArchiveSummaryCharacters,
    setSettingsRecentSummaryCharacters, setSettingsGoalLedgerMaxTokens, setSettingsGoalLedgerMode,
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
    setSelectedSettingsProviderId, setSettingsRegistry, setAuthenticationPluginType, setRegistryProviderStatus,
    setRegistryStatusLoading, setGoalLedgerDeployment, setGoalLedgerDeploymentError, setProviderStatus,
    setProviderRemovalReview, setConversations,
    setContextEstimate, acknowledgeContextControlChange, refreshRegistryProviderStatus, loadProviders, api,
    window, document, HTMLElement,
  })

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

  function openProjectRules(project: RulesProjectFilter) {
    openSettingsSection('rules')
    setRulesProjectFilter(project)
  }

  function openSettingsSection(section: SettingsSection) {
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
    setProviderFormErrors({})
    setProviderError(null)
    setProviderNotice(null)
    setProviderRemovalReview(null)
    setSettingsSection(section)
  }

  function openSettingsRegistry(registry: SettingsRegistry) {
    setSettingsRegistry(registry)
    // Channels and MCP servers each have their own detail section; Providers show in Connections.
    if (registry === 'channels' || registry === 'mcp') {
      openSettingsSection(registry)
    } else if (settingsSection === 'channels' || settingsSection === 'mcp') {
      openSettingsSection('connections')
    }
  }

  return {
    rulesProjectFilter,
    clearRulesProjectFilter: () => setRulesProjectFilter(null),
    openProjectRules,
    loadRuntimeSettings,
    loadStorageStatus,
    skillMode,
    acknowledgeContextControlChange,
    agents,
    authenticationPlugin,
    authenticationPlugins,
    authenticationScopedToProvider,
    closeProviderForm,
    configureHttps,
    removeReviewedProvider,
    reviewProviderRemoval,
    cancelProviderRemoval: () => setProviderRemovalReview(null),
    providerRemovalReview,
    goalLedgerDeploymentError,
    disableHttps,
    discoverProviderModels,
    goalLedgerDeployment,
    httpsAutomation,
    httpsCompanionHostname,
    httpsError,
    httpsHostname,
    httpsLoading,
    httpsNotice,
    httpsSaving,
    invalidateHttpsRead,
    loadHttpsAutomation,
    mutateProvider,
    openChannelConversation,
    openProviderForm,
    openSettingsRegistry,
    openSettingsSection,
    providerAccount,
    providerAuthorizationCode,
    providerAuthorizationCodeError,
    providerAuthorizationCodeInputRef,
    providerCodeSubmission,
    providerAccountError,
    providerAccountLoading,
    providerDiscoveryConnectionStatus,
    providerError,
    providerForm,
    providerFormMode,
    providerFormPlugin,
    providerLogin,
    providerLoginCancelling,
    providerLoginError,
    providerLoginStarting,
    providerModelCatalog,
    providerModelCatalogLoading,
    providerMutation,
    providerNotice,
    providerPlugins,
    providerStatus,
    providers,
    providersLoading,
    refreshRegistryProviderStatus,
    registryProviderStatus,
    registryStatusLoading,
    reorderProvider,
    cancelProviderLogin,
    runtimeSettings,
    saveProvider,
    saveRuntimeSettings,
    selectedProviderFormModel,
    selectedRegistryProvider,
    selectedSettingsProviderId,
    setAuthenticationPluginType,
    setHttpsCompanionHostname,
    setHttpsHostname,
    setHttpsNotice,
    setProviderAccountRevision,
    setProviderAuthorizationCode,
    pasteProviderAuthorizationCode,
    submitProviderAuthorizationCode,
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
    startProviderLogin,
    storageError,
    storageLoading,
    storageStatus,
    updateSettingsPercentage,
    visibleProviderFormErrors,
  }
}
